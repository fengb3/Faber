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
        if (tracking.Disposition == JobDisposition.EvidenceOnly)
            ObserveHints(status.Job, tracking.Expected);
        if (tracking.Disposition is JobDisposition.Rejected or JobDisposition.EvidenceOnly)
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

        return ObserveEnd(reading, details, tracking);
    }

    private static string Phase(PrintStatus status) => status.Job?.Phase switch
    {
        "idle" or "ended" when status.Active == false => status.Job.Phase,
        "running" or "paused" or "preparing" when status.Active == true => status.Job.Phase,
        _ => "unknown"
    };

    private JobReading ObserveEnd(JobReading reading, JobDetails? details, JobTracking tracking)
    {
        var next = ScopedEvidence(details);
        if (tracked is null || tracked.DeviceTaskId != reading.DeviceTaskId) return reading;
        if ((tracking.Expected is { } association && association.JobId != tracked.JobId)
            || (reading.Phase == "ended" && tracking.Disposition == JobDisposition.Unidentified))
        {
            Reset();
            return reading;
        }
        if (reading.Phase == "ended")
        {
            projectKey ??= tracking.Expected?.ProjectKey ?? details?.Constraints?.ProjectKey;
            lastNumberGap = tracking.Expected?.LastNumberGap ?? default;
            if (needsConfirmation && next is not ("cancel" or "fault" or "finish"))
            {
                MergeEvidence(next);
                return reading;
            }
            reading = ResolvePlateEvidence(reading, tracking.Expected, details?.EndHints);
            tracked = End(tracked, reading, next);
            needsConfirmation = false;
            return tracked;
        }
        // Unverified terminal deltas may contradict a later full report,
        // but can neither prove an end nor retire an active association.
        if (details?.EndHints is { Length: > 0 }) ObserveHints(details, tracking.Expected);
        else if (next is "partialStop" or "partialFinish") MergeEvidence(next);
        return reading;
    }

    private string? ScopedEvidence(JobDetails? details) =>
        tracked?.Plate is not null && details is { EndEvidence: "conflict", EndHints.Length: > 0,
            EndEvidenceWithoutHints: "stop" or "fault" or "cancel" or "finish" }
            ? details.EndEvidenceWithoutHints : details?.EndEvidence;

    private void ObserveHints(JobDetails? details, JobAssociation? association)
    {
        if (tracked?.JobId is null || details?.EndHints is null
            || (association is not null && tracked.JobId != association.JobId)) return;
        foreach (var hint in details.EndHints.Where(h => Matches(h, tracked, association)))
            MergeEvidence(hint.Evidence);
    }

    private JobReading ResolvePlateEvidence(JobReading reading, JobAssociation? association, JobEndHint[]? hints)
    {
        if (tracked is null || hints is null) return reading;
        foreach (var hint in hints)
        {
            if (!Matches(hint, tracked, association)) continue;
            // Only corroborate a cause with a full end in this very probe,
            // scoped to a positively identified plate. Otherwise it can only veto.
            var cause = hint.Evidence switch
            {
                "partialFault" => "fault",
                "partialCancel" => "cancel",
                _ => null
            };
            if (cause is not null && hint.ErrorCode.HasValue && hint.Plate.HasValue && hint.Plate == (tracked.Plate ?? association?.Plate)
                && !needsConfirmation && reading.State == "FAILED")
            {
                MergeEvidence(cause);
                if (reading.ErrorCode is null or 0) reading = reading with { ErrorCode = hint.ErrorCode };
            }
            else MergeEvidence(hint.Evidence);
        }
        return reading;
    }

    private bool Matches(JobEndHint hint, JobReading current, JobAssociation? association)
    {
        return hint.Evidence is "partialFault" or "partialCancel" or "partialStop" or "partialFinish" or "conflict"
            && hint.DeviceTaskId == current.DeviceTaskId
            && Compatible(hint.Title, current.JobName ?? association?.Name)
            && Compatible(hint.Plate, current.Plate ?? association?.Plate)
            && Compatible(hint.ProjectKey, projectKey ?? association?.ProjectKey);

        static bool Compatible<T>(T? a, T? b) => a is null || b is null || EqualityComparer<T>.Default.Equals(a, b);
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
            ("partialCancel", "cancel") or ("partialFault", "fault") => next,
            ("cancel", "partialCancel") or ("fault", "partialFault") => evidence,
            ("partialStop" or "stop", "partialCancel" or "partialFault") => next,
            ("partialCancel" or "partialFault", "partialStop" or "stop") => evidence,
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
