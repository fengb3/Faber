using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed partial class BambuReports
{
    // Before the first usable baseline, any end delta may be a late report.
    // Keep only normalized facts, never a packet or a cross-probe history.
    private readonly Dictionary<(string Task, int? Plate), EndCandidate> pendingEnds = [];
    private EndCandidate? pendingEnd;
    private bool ignoredOtherTask;
    private bool ignoredOtherPlate;
    private bool HasAmbiguousOwner => ignoredOtherTask || ignoredOtherPlate;

    private sealed class EndCandidate(string task, int? plate)
    {
        internal string Task { get; } = task;
        internal int? Plate { get; } = plate;
        internal string? Title { get; private set; }
        internal string? File { get; private set; }
        internal bool Changed { get; private set; }
        internal bool Stop { get; private set; }
        internal bool Finish { get; private set; }
        internal bool Fault { get; private set; }
        internal bool Cancel { get; private set; }
        internal int? Error { get; private set; }

        internal void LoseConfirmation() => Error = null;

        internal JobEndHint Hint()
        {
            string evidence = this switch
            {
                { Changed: true } or { Stop: true, Finish: true } or { Fault: true, Cancel: true }
                    or { Finish: true, Error: not null } => "conflict",
                { Finish: true } => "partialFinish",
                { Cancel: true } => "partialCancel",
                { Fault: true } => "partialFault",
                _ => "partialStop"
            };
            return new(Task, Plate, Title, ProjectKey(File), evidence, Error);
        }

        internal void Add(JsonElement print, string? state)
        {
            var title = ReadString(print, "subtask_name", null);
            var file = CanonicalFile(ReadString(print, "gcode_file", null));
            Changed |= (Title is not null && title is not null && Title != title)
                || (File is not null && file is not null && File != file);
            Title ??= title;
            File ??= file;
            Stop |= state == "FAILED";
            Finish |= state == "FINISH";
            int? code = ReadInt(print, "print_error", null);
            Fault |= IsJobFault(code);
            Cancel |= IsCancellation(code);
            if (IsJobFault(code) || IsCancellation(code)) Error = code;
        }
    }

    private JobDetails ScopeEnds(JobDetails details)
    {
        if (pendingEnd is not null)
            return details with { EndHints = pendingEnds.Values.Select(end => end.Hint()).ToArray() };
        if (pendingEnds.Count == 0 || details.Phase != "ended") return details;

        var relevant = pendingEnds.Values.Where(end => end.Task == observedTask
            && end.Plate.HasValue && (KnownPlate is null || end.Plate == KnownPlate))
            .Select(end => end.Hint()).ToArray();
        if (relevant.Length == 0) return details;

        // Keep the public driver conclusion conservative. Only a consumer with
        // independent plate evidence may exclude a contradictory candidate.
        bool conflict = relevant.Any(hint => hint.Evidence switch
        {
            "partialFinish" => details.EndEvidence != "finish",
            "partialStop" => details.EndEvidence == "finish",
            "partialFault" => details.EndEvidence is "finish" or "cancel",
            "partialCancel" => details.EndEvidence is "finish" or "fault",
            _ => true
        });
        return details with
        {
            EndHints = relevant,
            EndEvidence = conflict ? "conflict" : details.EndEvidence,
            EndEvidenceWithoutHints = conflict ? details.EndEvidence : null
        };
    }

    // Route a supplemental delta before testing for a project switch. Neither a
    // task number nor a plate on telemetry is a new active or complete report.
    private bool RouteEndDelta(JsonElement print, string? task, bool full)
    {
        if (!IncludeJob) return false;
        var state = ReadString(print, "gcode_state", null);
        // The task passed by MergeReadings may be inherited from Latest.
        // Resolve ambiguity before any route can merge or stage a reason.
        if (!full && task is not null && state is (null or "FAILED" or "FINISH")
            && HasAmbiguousDeltaOwner(print, task))
            return true;

        if (!full && state is null) return RouteJobSupplement(print, task);

        var plate = ReportPlate(print);
        if (provisionalIdentity && DifferentNumberOrPlate(task, plate)) ClearIdentity();
        if (!full && state is ("FAILED" or "FINISH") && DifferentNumberOrPlate(task, plate))
        {
            // A second late report cannot resolve the first one's ambiguity.
            ignoredOtherTask |= task != observedTask;
            ignoredOtherPlate |= task == observedTask;
            unconfirmedActive = sawActive && !sawStop && !sawFinish
                && observedTitle is null && KnownPlate is null && observedFile is null;
            return true;
        }

        ignoredOtherTask = false;
        ignoredOtherPlate = false;
        return false;
    }

    // A stop may arrive in a full report or as a state change to an
    // established active job. Either can still lack a confirmed plate.
    private bool HasEndBaseline => sawFullEnd || (hasJobBaseline && (sawStop || sawFinish));

    private bool RouteJobSupplement(JsonElement print, string? task)
    {
        if (!RouteTelemetry(print, task)) return false;

        // A foreign supplement can be routed without changing Latest, too.
        // Its next delta must not inherit the retained job's task number.
        if (task is not null && Latest?.DeviceTaskId is { } current && task != current)
            ignoredOtherTask = true;
        return true;
    }

    private bool RouteTelemetry(JsonElement print, string? task)
    {
        if (task is null && print.TryGetProperty("task_id", out _)) return false; // Explicit gap revokes proof.
        // Once a stop is established, a standalone identity correction
        // must still invalidate evidence from a different job.
        if (HasEndBaseline && !HasAmbiguousOwner && !HasSupplement(print)) return false;
        var reportedPlate = ReportPlate(print);
        if (reportedPlate is int scope && KnownPlate is null && (pendingEnds.Count == 0 || HasEndBaseline))
        {
            // No state or baseline links this plate to the job. Keep independent
            // readings, but never seed a later sparse report with its plate.
            if (HasEndBaseline && task is not null && task == observedTask)
                ReasonCandidate(print, task, scope)?.Add(print, null);
            return true;
        }
        return task is not null && RouteSupplement(print, task, reportedPlate);
    }

    private bool RouteSupplement(JsonElement print, string task, int? plate)
    {
        if (DifferentNumberOrPlate(task, plate))
        {
            // Telemetry may precede its matching end. Do not mistake the
            // accompanying number for a standalone identity correction.
            if (pendingEnds.Count == 0) return HasAmbiguousOwner || HasSupplement(print);
        }
        else
        {
            if (ProjectChanged(print, task)) return false;
            if (pendingEnds.Count == 0 || HasEndBaseline) return false;
        }

        SupplementTarget(print, task, plate)?.Add(print, null);
        return true;
    }

    private EndCandidate? SupplementTarget(JsonElement print, string task, int? plate)
    {
        if (plate is null)
        {
            // A scoped reason is not another end report. Only an unambiguous
            // end can take a supplement that does not specify its plate.
            var matches = pendingEnds.Values.Where(end => end.Task == task && (end.Stop || end.Finish))
                .Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        if (pendingEnds.TryGetValue((task, plate), out var exact)) return exact;
        return pendingEnds.ContainsKey((task, null)) ? ReasonCandidate(print, task, plate.Value) : null;
    }

    // Both a sparse delta and a sparse pushall need the same plate-scoped
    // evidence. Neither may bind to the first plate that sends telemetry.
    private EndCandidate? ReasonCandidate(JsonElement print, string task, int plate)
    {
        int? code = ReadInt(print, "print_error", null);
        return IsJobFault(code) || IsCancellation(code) ? CandidateFor(task, plate) : null;
    }

    // Neither a plate nor a plate-member path identifies a task. A different
    // plate of the same task, conversely, requires explicit plate evidence.
    private bool HasAmbiguousDeltaOwner(JsonElement print, string task) =>
        (ignoredOtherTask && !print.TryGetProperty("task_id", out _))
        || (ignoredOtherPlate && task == observedTask && ReportPlate(print) is null);

    private static bool HasSupplement(JsonElement print) =>
        ReportFields.Any(field => field is not ("gcode_state" or "task_id" or "plate_idx" or "gcode_file")
            && print.TryGetProperty(field, out _));

    private bool SelectEndEvidence(JsonElement print, string? task, bool full)
    {
        if (!IncludeJob) return false;
        var state = ReadString(print, "gcode_state", null);
        if (!full && !hasJobBaseline && !sawFullEnd && !verifiedStop.HasValue && task is not null
            && state is "FAILED" or "FINISH" && !ProjectChanged(print, task))
        {
            StageEnd(print, task, state);
            return true;
        }
        if (HasEndBaseline && !full && state is null && task is not null && !ProjectChanged(print, task))
            return false;
        return ResolveEnds(print, task, state);
    }

    private bool ResolveEnds(JsonElement print, string? task, string? state)
    {
        if (pendingEnds.Count == 0) return false;
        if (task is null && state != "IDLE" && JobActive(state) != true)
        {
            // A missing number cannot select the last candidate. Retain all
            // contradictions but revoke positive proof across the gap.
            foreach (var end in pendingEnds.Values) end.LoseConfirmation();
            pendingEnd = null;
            return true;
        }
        pendingEnd = null;
        if (task is not null && state is "FAILED" or "FINISH")
            ApplyEnds(task, ReportPlate(print) ?? KnownPlate);
        else
            pendingEnds.Clear();
        return true;
    }

    private void StageEnd(JsonElement print, string task, string state)
    {
        pendingEnd = CandidateFor(task, ReportPlate(print) ?? KnownPlate);
        pendingEnd.Add(print, state);
    }

    private EndCandidate CandidateFor(string task, int? plate)
    {
        if (!pendingEnds.TryGetValue((task, plate), out var candidate))
        {
            // Bound memory even if a peer sends a stream of distinct job numbers.
            if (pendingEnds.Count >= 32) throw new InvalidOperationException("本次观测的任务身份过多，无法核实。");
            candidate = new(task, plate);
            pendingEnds.Add((task, plate), candidate);
        }
        return candidate;
    }

    private void ApplyEnds(string task, int? plate)
    {
        // Resolve only the evidence selected by this report. Keep other
        // plates of the same task pending if the report itself lacks a plate.
        foreach (var candidate in pendingEnds.Values)
        {
            if (candidate.Task == task && plate is null && candidate.Plate.HasValue) continue;
            pendingEnds.Remove((candidate.Task, candidate.Plate));
            if (candidate.Task != task || (candidate.Plate.HasValue && candidate.Plate != plate))
                continue;
            interrupted |= candidate.Changed
                || (observedTitle is not null && candidate.Title is not null && observedTitle != candidate.Title)
                || (observedFile is not null && candidate.File is not null && observedFile != candidate.File);
            observedTask ??= task;
            observedTitle ??= candidate.Title;
            observedFile ??= candidate.File;
            observedPlate ??= candidate.Plate;
            sawStop |= candidate.Stop;
            sawFinish |= candidate.Finish;
            sawFault |= candidate.Fault;
            sawCancellation |= candidate.Cancel;
            terminalError = candidate.Error ?? terminalError;
        }
    }
}
