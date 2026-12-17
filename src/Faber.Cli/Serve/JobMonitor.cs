using Faber.Registry;
using Faber.Sdk;

namespace Faber.Serve;

internal sealed record JobObservation(PrintStatus Status, JobTracking Tracking)
{
    internal JobObservation(PrintStatus status, string? jobId)
        : this(status, new JobTracking(jobId, JobDisposition.Accepted)) { }

    internal bool SupersededBy(JobAssociation? current, JobAssociation? started = null) =>
        Tracking.Disposition == JobDisposition.Rejected ||
        !JobAssociation.SameObservation(Tracking.Expected ?? started, current);
}

internal sealed record JobReading(DateTime ObservedAt, string? JobId, string? DeviceTaskId, string? JobName,
    int? Plate, string? State, string Phase, string? Result, int? ErrorCode, int[]? SkippedObjectIds, DateTime? EndedAt)
{
    internal bool SameValues(JobReading? other) => other is not null
        && this with { ObservedAt = other.ObservedAt, SkippedObjectIds = other.SkippedObjectIds } == other
        && (SkippedObjectIds is null ? other.SkippedObjectIds is null
            : other.SkippedObjectIds is not null && SkippedObjectIds.AsSpan().SequenceEqual(other.SkippedObjectIds));
}

// Per registration and connection generation. A failed read hides the public reading but
// preserves the candidate for comparison with a fresh observation after reconnect.
internal sealed class JobMonitor
{
    private JobReading? tracked;
    private string? evidence;
    private string? projectKey;
    private DateTimeOffset lastNumberGap;
    private bool needsConfirmation;
    private int[]? verifiedSkips;

    internal JobReading Observe(JobObservation observation, DateTime time)
    {
        var (status, tracking) = observation;
        if (tracking.Disposition == JobDisposition.Rejected)
            return new(time, null, null, null, null, null, "unknown", null, null, null, null);

        var details = status.Job;
        if (details?.Constraints?.AfterIdle == true) Reset();
        var phase = Phase(status);
        if (phase == "idle")
        {
            Reset();
            return new(time, null, null, null, null, status.State, phase, null, null, null, null);
        }
        var device = string.IsNullOrWhiteSpace(status.DeviceTaskId) ? null : status.DeviceTaskId;
        var reading = new JobReading(time, status.Active == true && device is not null ? tracking.JobId : null,
            device, status.JobName, details?.Plate, status.State, phase, null, details?.ErrorCode,
            details?.SkippedObjectIds, null);
        if (tracking.Disposition == JobDisposition.Conflict || Conflicts(status, tracking))
        {
            Reset();
            return reading with { JobId = null };
        }
        var gap = tracking.Expected?.LastNumberGap ?? default;
        if (device is null || details?.Constraints?.NumberGap == true || gap > lastNumberGap)
        {
            verifiedSkips = null;
            needsConfirmation = tracked?.Phase == "ended";
        }
        if (device is null) return reading;
        if (phase is "running" or "paused" or "preparing")
        {
            var active = Active(reading, tracking.Expected);
            projectKey = details?.Constraints?.ProjectKey ?? tracking.Expected?.ProjectKey ?? projectKey;
            lastNumberGap = gap;
            return active;
        }

        return ObserveEnd(reading, details?.EndEvidence, tracking, details?.Constraints?.ProjectKey);
    }

    private static string Phase(PrintStatus status) => status.Job?.Phase switch
    {
        "idle" or "ended" when status.Active == false => status.Job.Phase,
        "running" or "paused" or "preparing" when status.Active == true => status.Job.Phase,
        _ => "unknown"
    };

    private JobReading ObserveEnd(JobReading reading, string? next, JobTracking tracking, string? currentKey)
    {
        if (tracked is null || tracked.DeviceTaskId != reading.DeviceTaskId) return reading;
        if ((tracking.Expected is { } association && association.JobId != tracked.JobId)
            || (reading.Phase == "ended" && tracking.Disposition == JobDisposition.Unidentified))
        {
            Reset();
            return reading;
        }
        if (reading.Phase == "ended")
        {
            projectKey ??= tracking.Expected?.ProjectKey ?? currentKey;
            lastNumberGap = tracking.Expected?.LastNumberGap ?? default;
            if (needsConfirmation && next is not ("cancel" or "fault" or "finish"))
            {
                MergeEvidence(next);
                return reading;
            }
            tracked = End(tracked, reading, next);
            needsConfirmation = false;
            return tracked;
        }
        // Unverified terminal deltas may contradict a later full report,
        // but can neither prove an end nor retire an active association.
        if (next is "partialStop" or "partialFinish") MergeEvidence(next);
        return reading;
    }

    private bool Conflicts(PrintStatus status, JobTracking tracking) =>
        tracked is not null && tracked.DeviceTaskId == status.DeviceTaskId
        && (tracking.Expected is null || tracking.Expected.JobId == tracked.JobId)
        && JobAssociation.Conflicts(tracked.JobName, tracked.Plate, projectKey, status);

    private void Reset()
    {
        tracked = null;
        projectKey = null;
        lastNumberGap = default;
        needsConfirmation = false;
        verifiedSkips = null;
        evidence = null;
    }

    private JobReading Active(JobReading reading, JobAssociation? association)
    {
        if (tracked?.DeviceTaskId != reading.DeviceTaskId || tracked?.JobId != reading.JobId)
            Reset();
        if (reading.JobId is null) return reading;

        evidence = null;
        needsConfirmation = false;
        verifiedSkips = reading.SkippedObjectIds ?? verifiedSkips;
        // A gap in the live display does not weaken previously verified constraints.
        tracked = reading with
        {
            JobName = reading.JobName ?? tracked?.JobName ?? association?.Name,
            Plate = reading.Plate ?? tracked?.Plate ?? association?.Plate
        };
        return reading;
    }

    private void MergeEvidence(string? next)
    {
        evidence = (evidence, next) switch
        {
            (_, null) => evidence,
            (null, _) => next,
            ("partialFinish", "finish") => next,
            ("finish", "partialFinish") => evidence,
            ("partialStop" or "stop", "stop" or "cancel" or "fault") => next,
            ("stop" or "cancel" or "fault", "stop" or "partialStop") => evidence,
            _ => evidence == next ? evidence : "conflict"
        };
    }

    private JobReading End(JobReading previous, JobReading current, string? next)
    {
        bool rechecked = previous.Phase == "ended";
        MergeEvidence(next);
        var result = evidence switch
        {
            "finish" => "completed",
            "cancel" => "terminated",
            "fault" => "failed",
            _ => rechecked && evidence is not null ? "endedUnknown" : null
        };
        if (current.SkippedObjectIds is { Length: > 0 } || verifiedSkips is null)
            verifiedSkips = current.SkippedObjectIds;
        return current with
        {
            JobId = previous.JobId,
            JobName = current.JobName ?? previous.JobName,
            Plate = current.Plate ?? previous.Plate,
            Result = result,
            ErrorCode = !needsConfirmation && rechecked && previous.ErrorCode is > 0 && current.ErrorCode is null or 0
                ? previous.ErrorCode : current.ErrorCode,
            SkippedObjectIds = verifiedSkips
        };
    }
}
