using Faber.Sdk;

namespace Faber.Serve;

internal sealed record JobObservation(PrintStatus Status, string? JobId);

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

    internal JobReading Observe(JobObservation observation, DateTime time)
    {
        var (status, jobId) = observation;
        var details = status.Job;
        string phase = details?.Phase switch
        {
            "idle" or "ended" when status.Active == false => details.Phase,
            "running" or "paused" or "preparing" when status.Active == true => details.Phase,
            _ => "unknown"
        };
        var device = string.IsNullOrWhiteSpace(status.DeviceTaskId) ? null : status.DeviceTaskId;
        var reading = new JobReading(time, status.Active == true && device is not null ? jobId : null,
            device, status.JobName, details?.Plate, status.State, phase, null, details?.ErrorCode,
            details?.SkippedObjectIds, null);

        if (phase == "idle")
        {
            tracked = null;
            return new(time, null, null, null, null, status.State, phase, null, null, null, null);
        }
        if (tracked is not null && !Matches(tracked, reading)) tracked = null;
        if (phase == "ended" && tracked is not null)
        {
            tracked = End(tracked, reading, details!.EndEvidence);
            return tracked;
        }

        evidence = null;
        tracked = phase is "preparing" or "running" or "paused" && reading.JobId is not null ? reading : null;
        return reading;
    }

    private static bool Matches(JobReading previous, JobReading current) =>
        current.DeviceTaskId is not null && current.DeviceTaskId == previous.DeviceTaskId
        && (current.JobName is null || previous.JobName is null || current.JobName == previous.JobName)
        && (current.Plate is null || previous.Plate is null || current.Plate == previous.Plate);

    private void MergeEvidence(string? next)
    {
        // FAILED is a stop, not a cause. An explicit zero later must not erase
        // confirmed evidence. Contradictory terminal reports cannot prove success.
        if (next is "finish" or "cancel" or "fault" or "stop" or "conflict")
        {
            if (evidence is null || evidence == next) evidence = next;
            else if (evidence == "stop" && next is "cancel" or "fault") evidence = next;
            else if (next != "stop" || evidence == "finish") evidence = "conflict";
        }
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
        return current with
        {
            JobId = previous.JobId,
            JobName = current.JobName ?? previous.JobName,
            Plate = current.Plate ?? previous.Plate,
            Result = result,
            ErrorCode = rechecked && previous.ErrorCode is > 0 && current.ErrorCode is null or 0
                ? previous.ErrorCode : current.ErrorCode,
            SkippedObjectIds = current.SkippedObjectIds is { Length: > 0 }
                ? current.SkippedObjectIds : previous.SkippedObjectIds ?? current.SkippedObjectIds
        };
    }
}
