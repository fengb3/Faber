using System.Globalization;
using System.Text.Json.Serialization;
using Faber.Sdk;

namespace Faber.Registry;

internal sealed record JobDefaults(string? Storage, JobSetting[] Options);
internal sealed record JobAssociation(string? DeviceId, string? JobId, DateTimeOffset ObservedAt, bool Active, string? Name, StartEvidence? Pending = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Plate { get; init; }

    // Guard one displaced task, without assuming numeric ordering or keeping job history.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousDeviceId { get; init; }

    internal static bool Conflicts(string? name, int? plate, PrintStatus status) =>
        (name is not null && status.JobName is not null && name != status.JobName)
        || (plate.HasValue && status.Job?.Plate is int reported && plate.Value != reported);

    internal string? VisibleId(PrintStatus status) =>
        status.Active == true && Active && DeviceId is not null && DeviceId == status.DeviceTaskId
        && !Conflicts(status) ? JobId : null;

    internal bool Conflicts(PrintStatus status) => Conflicts(Name, Plate, status);

    internal static bool SameObservation(JobAssociation? previous, JobAssociation? current) =>
        previous is null ? current is null : current is not null && previous with { ObservedAt = current.ObservedAt } == current;
}

internal enum JobDisposition { Accepted, Unidentified, Rejected, Conflict }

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
        if (!status.Active.HasValue) return new(null, JobDisposition.Unidentified);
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
        if (before?.Pending is { } proof && time - before.ObservedAt < TimeSpan.FromSeconds(30))
        {
            if (device is null || device == proof.PreviousDeviceTaskId) return new(null, JobDisposition.Rejected);
            if (status.Active == true && status.JobName == proof.Title)
                return Accepted(before with { DeviceId = device, ObservedAt = time, Pending = null, Plate = status.Job?.Plate });
        }
        if (status.Job?.Phase == "idle")
            return Accepted(new(null, null, time, false, null));
        if (string.IsNullOrWhiteSpace(device)) return new(null, JobDisposition.Unidentified);
        if (before?.DeviceId == device) return Continue(before, status, time);
        return DifferentTask(printer, status, time, device);
    }

    private static JobTracking Continue(JobAssociation before, PrintStatus status, DateTimeOffset time)
    {
        if (before.Conflicts(status))
            return new(null, JobDisposition.Conflict, new(before.DeviceId, null, time, false, null)
            {
                PreviousDeviceId = before.PreviousDeviceId
            });
        if (!before.Active && status.Active == true) return new(null, JobDisposition.Rejected);

        var next = before with
        {
            ObservedAt = time,
            Name = status.JobName ?? before.Name,
            Plate = status.Job?.Plate ?? before.Plate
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
        if (string.IsNullOrWhiteSpace(status.JobName)) return new(null, JobDisposition.Unidentified);

        // The submitter owns assignment while a start receipt is in flight.
        try { using var idle = LockSubmission(printer); }
        catch (IOException) { return new(null, JobDisposition.Unidentified); }
        return Accepted(new(device, NewJobId(), time, true, status.JobName)
        {
            Plate = status.Job?.Plate,
            PreviousDeviceId = before?.DeviceId
        });
    }
}
