using System.Globalization;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Registry;

internal sealed record JobDefaults(string? Storage, JobSetting[] Options);
internal sealed record JobAssociation(string? DeviceId, string? JobId, DateTimeOffset ObservedAt, bool Active, string? Name, StartEvidence? Pending = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Plate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset LastNumberGap { get; init; }

    // Guard one displaced task, without assuming numeric ordering or keeping job history.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousDeviceId { get; init; }

    internal static string? Title(PrintStatus status) =>
        status.Job?.Constraints is { } identity ? identity.Title : status.JobName;

    internal static int? ReportedPlate(PrintStatus status) => status.Job?.Constraints?.Plate ?? status.Job?.Plate;

    internal static bool Conflicts(string? name, int? plate, string? projectKey, PrintStatus status) =>
        status.Job?.Constraints?.Interrupted == true
        || (name is not null && Title(status) is { } title && name != title)
        || (plate.HasValue && ReportedPlate(status) is int reported && plate.Value != reported)
        || (projectKey is not null && status.Job?.Constraints?.ProjectKey is { } key && projectKey != key)
        || (plate.HasValue && status.Job?.EndHints?.Any(hint =>
            hint.DeviceTaskId == status.DeviceTaskId && hint.Plate == plate
            && ((name is not null && hint.Title is not null && name != hint.Title)
                || (projectKey is not null && hint.ProjectKey is not null && projectKey != hint.ProjectKey))) == true);

    internal string? VisibleId(PrintStatus status) =>
        status.Active == true && Active && DeviceId is not null && DeviceId == status.DeviceTaskId
        && status.Job?.Constraints?.AfterIdle != true && !Conflicts(status) ? JobId : null;

    internal bool Conflicts(PrintStatus status) => Conflicts(Name, Plate, ProjectKey, status);

    internal static bool SameObservation(JobAssociation? previous, JobAssociation? current) =>
        previous is null ? current is null : current is not null && previous with { ObservedAt = current.ObservedAt } == current;
}

internal enum JobDisposition { Accepted, Unidentified, Rejected, Conflict, EvidenceOnly }

internal readonly record struct JobTracking(string? JobId, JobDisposition Disposition, JobAssociation? Expected = null);

internal sealed partial class PrinterRegistry
{
    internal static string NewJobId() => $"job-{Guid.NewGuid():N}";

    internal RegisteredPrinter SetDefaults(RegisteredPrinter printer, string? storage, JobSetting[] options, bool clear) =>
        WithLock(printers =>
        {
            var current = FindUnchangedConnection(printers, printer);
            var defaults = clear ? null : current.Defaults;
            var merged = JobCommands.Merge(defaults?.Options ?? [], options);
            var changed = current with { Defaults = new(storage ?? defaults?.Storage, merged) };
            printers[printers.IndexOf(current)] = changed;
            Save(printers);
            return changed;
        });

    internal FileStream LockSubmission(RegisteredPrinter printer)
    {
        Directory.CreateDirectory(directory);
        try
        {
            return new FileStream(Path.Combine(directory, $"send-{printer.Id:N}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException("无法锁定本机发送，请检查是否已有发送正在进行。", ex);
        }
    }

    internal void Accept(RegisteredPrinter printer, string jobId, JobResult result)
    {
        WithLock(printers =>
        {
            var current = FindUnchangedConnection(printers, printer);
            var next = new JobAssociation(result.DeviceTaskId, jobId, DateTimeOffset.UtcNow,
                true, result.Evidence?.Title, result.DeviceTaskId is null ? result.Evidence : null)
            {
                PreviousDeviceId = result.Evidence?.PreviousDeviceTaskId ?? current.Association?.DeviceId
            };
            printers[printers.IndexOf(current)] = current with { Association = next };
            Save(printers);
            return true;
        });
    }

    internal string? Track(RegisteredPrinter printer, PrintStatus status, string observedAt) =>
        Track(printer, status, observedAt, monitor: false).JobId;

    internal JobTracking Track(RegisteredPrinter printer, PrintStatus status, string observedAt, bool monitor,
        CancellationToken token = default)
    {
        if (!status.Active.HasValue && status.Job?.Constraints is not ({ Interrupted: true } or { NumberGap: true } or { AfterIdle: true }))
            return new(null, JobDisposition.Unidentified);
        if (status.Job?.Constraints?.ProjectKey is { } key && (key.Length != 64 || !key.All(char.IsAsciiHexDigitUpper)))
            throw new InvalidOperationException("驱动返回的工程摘要无效。");
        var time = DateTimeOffset.Parse(observedAt, CultureInfo.InvariantCulture);
        return WithLock(printers =>
        {
            var current = FindUnchangedConnection(printers, printer);
            if (monitor && !current.MatchesObservation(printer)) return new JobTracking(null, JobDisposition.Rejected);
            var decision = Observe(current, status, time);
            // Publication ignores timestamp-only changes. Independent CLI processes still
            // need the latest accepted observation time under the same writer lock.
            if (decision.Expected is { } next && next != current.Association)
            {
                token.ThrowIfCancellationRequested();
                printers[printers.IndexOf(current)] = current with { Association = next };
                Save(printers, token: token);
            }
            return decision;
        }, token);
    }

    private static JobTracking Accepted(JobAssociation next) =>
        new(next.Active ? next.JobId : null, JobDisposition.Accepted, next);

    private JobTracking Observe(RegisteredPrinter printer, PrintStatus status, DateTimeOffset time)
    {
        var before = printer.Association;
        var device = status.DeviceTaskId;
        if (before is not null && before.ObservedAt > time)
        {
            // An older CLI sample may display a matching active ID, but cannot change state.
            return new(before.VisibleId(status), JobDisposition.Rejected);
        }
        if (status.Job?.Constraints?.AfterIdle == true) return AfterIdle(printer, status, time);
        if (before is not null && Interrupted(before, status))
            return Conflict(before, time);
        if (status.Job is { EndHints.Length: > 1, EndEvidence: "partialStop" or "partialFinish" })
        {
            // No full report resolved this batch. The last raw progress may
            // belong to a different task. Only compare matching counterevidence.
            return new(null, JobDisposition.EvidenceOnly, before);
        }
        if (!status.Active.HasValue) return MissingNumber(before, time);
        if (Pending(before, status, time) is { } pending) return pending;
        if (status.Job?.Phase == "idle")
            return Accepted(new(null, null, time, false, null));
        if (string.IsNullOrWhiteSpace(device)) return MissingNumber(before, time);
        if (before?.DeviceId == device)
        {
            if (before is { Active: true, JobId: null } && status.Active == true && !before.Conflicts(status))
                return DifferentTask(printer, status, time, device);
            return Continue(before, status, time);
        }
        return DifferentTask(printer, status, time, device);
    }

    private JobTracking AfterIdle(RegisteredPrinter printer, PrintStatus status, DateTimeOffset time)
    {
        // Equivalent to accepting idle separately. Do not resurrect the old
        // association if a submitter holds the lock or an end follows idle.
        var idle = new JobAssociation(null, null, time, false, null);
        if (status.Active != true || string.IsNullOrWhiteSpace(status.DeviceTaskId)
            || status.Job is not { Phase: "running" or "paused" or "preparing", Constraints.Interrupted: false })
            return Accepted(idle);
        var fresh = DifferentTask(printer with { Association = idle }, status, time, status.DeviceTaskId);
        return fresh.Expected is null ? fresh with { Expected = idle } : fresh;
    }

    private static JobTracking? Pending(JobAssociation? before, PrintStatus status, DateTimeOffset time)
    {
        if (before?.Pending is { } proof && time - before.ObservedAt < TimeSpan.FromSeconds(30))
        {
            if (status.DeviceTaskId is null || status.DeviceTaskId == proof.PreviousDeviceTaskId) return new(null, JobDisposition.Rejected);
            if (status.Active == true && JobAssociation.Title(status) == proof.Title)
                return Accepted(before with
                {
                    DeviceId = status.DeviceTaskId, ObservedAt = time, Pending = null,
                    Plate = JobAssociation.ReportedPlate(status), ProjectKey = status.Job?.Constraints?.ProjectKey
                });
        }
        return null;
    }

    private static JobTracking MissingNumber(JobAssociation? before, DateTimeOffset time) =>
        new(null, JobDisposition.Unidentified, before?.DeviceId is null ? null : before with { ObservedAt = time, LastNumberGap = time });

    private static bool Interrupted(JobAssociation before, PrintStatus status) =>
        status.Job?.Constraints?.Interrupted == true && status.Job.Phase != "idle"
        && (status.DeviceTaskId == before.DeviceId || status.DeviceTaskId is null || status.Active != true || before.Pending is not null);

    private static JobTracking Conflict(JobAssociation before, DateTimeOffset time) =>
        new(null, JobDisposition.Conflict, new(before.DeviceId, null, time, false, null)
        {
            PreviousDeviceId = before.PreviousDeviceId
        });

    private static JobTracking Continue(JobAssociation before, PrintStatus status, DateTimeOffset time)
    {
        if (status.Job?.EndEvidence is "partialStop" or "partialFinish"
            && before.Plate.HasValue && JobAssociation.ReportedPlate(status) is int plate && before.Plate != plate)
            return new(null, JobDisposition.Rejected);
        if (before.Conflicts(status)) return Conflict(before, time);
        if (!before.Active && status.Active == true) return new(null, JobDisposition.Rejected);

        var next = before with
        {
            ObservedAt = time,
            Name = JobAssociation.Title(status) ?? before.Name,
            Plate = JobAssociation.ReportedPlate(status) ?? before.Plate,
            ProjectKey = status.Job?.Constraints?.ProjectKey ?? before.ProjectKey,
            LastNumberGap = status.Job?.Constraints?.NumberGap == true ? time : before.LastNumberGap
        };
        if (status.Job?.EndEvidence is "partialStop" or "partialFinish")
            return new(null, JobDisposition.Unidentified, next);
        // Keep the correlation key privately until idle or replacement. Another CLI may
        // have seen a reprint using the same device number between monitor samples.
        if (status.Active == false) next = next with { Active = false };
        return Accepted(next);
    }

    private JobTracking DifferentTask(RegisteredPrinter printer, PrintStatus status, DateTimeOffset time, string device)
    {
        var before = printer.Association;
        if (status.Active == false)
        {
            if (before?.DeviceId is not null) return new(null, JobDisposition.Rejected);
            return new(null, JobDisposition.Unidentified);
        }
        if (before?.PreviousDeviceId == device) return new(null, JobDisposition.Rejected);

        // The submitter owns assignment while a start receipt is in flight.
        try { using var idle = LockSubmission(printer); }
        catch (IOException) { return new(null, JobDisposition.Unidentified); }
        // A new active number displaces the old one even before its title arrives.
        // Bind an external ID only after a subsequent, consistent named observation.
        var name = JobAssociation.Title(status);
        bool identified = !string.IsNullOrWhiteSpace(name);
        bool continuing = before?.DeviceId == device;
        var next = new JobAssociation(device, identified ? NewJobId() : null, time, true, name)
        {
            Plate = JobAssociation.ReportedPlate(status) ?? (continuing ? before?.Plate : null),
            ProjectKey = status.Job?.Constraints?.ProjectKey ?? (continuing ? before?.ProjectKey : null),
            PreviousDeviceId = continuing ? before?.PreviousDeviceId : before?.DeviceId
        };
        return identified ? Accepted(next) : new(null, JobDisposition.Unidentified, next);
    }
}
