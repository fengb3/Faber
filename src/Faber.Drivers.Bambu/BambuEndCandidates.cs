using System.Text.Json;
using Faber.Sdk;

namespace Faber.Drivers.Bambu;

internal sealed partial class BambuReports
{
    // Before the first usable baseline, any end delta may be a late report.
    // Keep only normalized facts, never a packet or a cross-probe history.
    private readonly Dictionary<(string Task, int? Plate), EndCandidate> pendingEnds = [];
    private EndCandidate? pendingEnd;
    private string? ignoredEndTask;
    private JobEndHint[]? unresolvedEnds;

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
        if (unresolvedEnds is null || details.Phase != "ended") return details;

        var relevant = KnownPlate is { } plate ? unresolvedEnds.Where(h => h.Plate == plate).ToArray() : unresolvedEnds;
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
        if (full || state is not null)
        {
            // A number seen only on telemetry must not exclude a different
            // report. On the same number retain title and path constraints.
            if (provisionalIdentity && DifferentNumberOrPlate(task, ReportPlate(print))) ClearIdentity();
            ignoredEndTask = null;
            if (full || task is null || state is not ("FAILED" or "FINISH")) return false;
            var plate = ReportPlate(print);
            if (!DifferentNumberOrPlate(task, plate)) return false;

            ignoredEndTask = task;
            unconfirmedActive = sawActive && !sawStop && !sawFinish
                && observedTitle is null && KnownPlate is null && observedFile is null;
            return true;
        }

        if (task is null) return false; // Explicit number gap revokes positive proof.
        return RouteSupplement(print, task);
    }

    private bool RouteSupplement(JsonElement print, string task)
    {
        var plate = ReportPlate(print);
        if (DifferentNumberOrPlate(task, plate))
        {
            // Telemetry may precede its matching end. Do not mistake the
            // accompanying number for a standalone identity correction.
            if (pendingEnds.Count == 0) return ignoredEndTask is not null || HasSupplement(print);
        }
        else
        {
            if (ProjectChanged(print, task)) return false;
            if (MayFollowIgnoredEnd(print, task, plate)) return true;
            if (pendingEnds.Count == 0) return false;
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
        if (!pendingEnds.ContainsKey((task, null))) return null;

        // The end lacked a plate. Keep this reason separate until a full
        // report or the registered plate selects it. Never move the end
        // itself to the first plate that happens to send telemetry.
        int? code = ReadInt(print, "print_error", null);
        return IsJobFault(code) || IsCancellation(code) ? CandidateFor(task, plate) : null;
    }

    // Do not fill omitted fields from the current job after discarding a
    // different job's end. Its progress or reason may still be arriving.
    private bool MayFollowIgnoredEnd(JsonElement print, string task, int? plate) =>
        ignoredEndTask is { } late && (late == task ? plate is null : !print.TryGetProperty("task_id", out _));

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
        if (state == "IDLE" || JobActive(state) == true || task is null || ProjectChanged(print, task))
            unresolvedEnds = null;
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
        if (task is not null && state != "IDLE" && JobActive(state) != true)
            ApplyEnds(task, ReportPlate(print) ?? KnownPlate);
        pendingEnd = null;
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
        // A sparse full report cannot choose between plates. Pass the scoped
        // counterevidence to the monitor for comparison with its verified plate.
        if (plate is null && pendingEnds.Values.Any(c => c.Task == task && c.Plate.HasValue))
            unresolvedEnds = pendingEnds.Values.Where(c => c.Task == task && c.Plate.HasValue)
                .Select(c => c.Hint()).ToArray();
        foreach (var candidate in pendingEnds.Values)
        {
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
