using System.Globalization;
using Faber.Sdk;

namespace Faber.Registry;

internal sealed record JobDefaults(string? Storage, JobSetting[] Options);
internal sealed record JobAssociation(string? DeviceId, string? JobId, DateTimeOffset ObservedAt, bool Active, string? Name, StartEvidence? Pending = null);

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
                true, result.Evidence?.Title, result.DeviceTaskId is null ? result.Evidence : null);
            printers[printers.IndexOf(current)] = current with { Association = next };
            Save(printers);
            return true;
        });
    }

    internal string? Track(RegisteredPrinter printer, PrintStatus status, string observedAt, bool monitor = false)
    {
        if (!status.Active.HasValue) return null;
        var time = DateTimeOffset.Parse(observedAt, CultureInfo.InvariantCulture);
        return WithLock(printers =>
        {
            var current = FindUnchangedConnection(printers, printer);
            var before = current.Association;
            if (monitor && (!current.MatchesObservation(printer) || UnrelatedEnd(before, status))) return null;
            if (before is not null && before.ObservedAt > time) return VisibleId(before, status);
            var next = Observe(current, status, time);
            // Don't rewrite the registry every two seconds while a monitored job is unchanged.
            if (monitor && next is not null && before is not null && next with { ObservedAt = before.ObservedAt } == before)
                return VisibleId(before, status);
            if (next == before) return VisibleId(next, status);
            printers[printers.IndexOf(current)] = current with { Association = next };
            Save(printers);
            return VisibleId(next, status);
        });
    }

    // A delayed end report from a previous print must not retire a newer CLI submission.
    private static bool UnrelatedEnd(JobAssociation? before, PrintStatus status) =>
        before is { Active: true, DeviceId: not null } && status.Job?.Phase == "ended"
        && (before.DeviceId != status.DeviceTaskId || NameChanged(before, status));

    private static string? VisibleId(JobAssociation? association, PrintStatus status) =>
        status.Active == true && association?.DeviceId is not null && association.DeviceId == status.DeviceTaskId
        && association.Active && !NameChanged(association, status) ? association.JobId : null;

    private static bool NameChanged(JobAssociation association, PrintStatus status) =>
        association.Name is not null && status.JobName is not null && association.Name != status.JobName;

    private JobAssociation? Observe(RegisteredPrinter printer, PrintStatus status, DateTimeOffset time)
    {
        var before = printer.Association;
        var device = status.DeviceTaskId;
        if (before?.Pending is { } proof && time - before.ObservedAt < TimeSpan.FromSeconds(30))
        {
            var pending = PendingObservation(before, status, time, proof);
            if (pending is not null) return pending;
        }
        if (status.Active != true)
        {
            var last = device ?? before?.DeviceId;
            return last is null ? null : new(last, null, time, false, null);
        }
        if (device is null) return before;
        if (before?.DeviceId == device)
        {
            if (!before.Active || NameChanged(before, status))
                return new(device, null, time, false, null);
            return before with { ObservedAt = time, Name = status.JobName ?? before.Name };
        }
        if (string.IsNullOrWhiteSpace(status.JobName)) return before;
        // The submitter owns assignment while a start receipt is in flight.
        try { using var idle = LockSubmission(printer); }
        catch (IOException) { return before; }
        return new(device, NewJobId(), time, true, status.JobName);
    }

    private static JobAssociation? PendingObservation(JobAssociation before, PrintStatus status, DateTimeOffset time, StartEvidence proof)
    {
        var device = status.DeviceTaskId;
        if (status.Active == true && status.JobName == proof.Title && device is not null && device != proof.PreviousDeviceTaskId)
            return new(device, before.JobId, time, true, status.JobName);
        if (device is null || device == proof.PreviousDeviceTaskId) return before;
        return null;
    }
}
