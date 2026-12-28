using System.Text.Json;

namespace ToolsMcp;

/// <summary>
/// One change of the open project, as the person is asked about it; without an operation it is a package to import.
/// Stamp covers everything the window stands on. Now names the state before the write and Wanted the state after it,
/// null where only the write itself can tell. Target is the thing that is written, which has to stay the same meanwhile.
/// </summary>
internal sealed record PlannedWrite(string? OperationId, string Name, string Stamp, string Now, string? Wanted, string Target,
    string Text, string? Problem = null)
{
    /// <summary>The operation's speed, feed and coolant as they are now, where the change overwrites them.</summary>
    internal OperationSpeeds? Speeds { get; init; }
    internal bool LibraryChange { get; init; }

    internal ChangeOutcome Outcome(string status, string? detail = null) => OperationId == null
        ? new(null, status, detail) { Package = Name } : new(OperationId, status, detail) { Operation = Name };
}

/// <summary>What the project shows of a change: made, not made, or neither the one nor the other, and what there is to say about it.</summary>
internal sealed record Finding(bool? Made, string? Detail = null)
{
    /// <summary>Nothing in the project can tell whether it was made.</summary>
    public bool Open { get; init; }
}

/// <summary>What a worker talks through: the pipes to the server, and the window on the person's desktop with its language.</summary>
internal sealed record WorkerDesk(TextReader In, TextWriter Out, TextWriter Error, ApprovalWords Words,
    Func<int, ApprovalText, Func<bool>, bool> Ask)
{
    /// <summary>Tells the server at once, so that it still knows what happened if this worker is stopped.</summary>
    internal void Report(ChangeOutcome outcome) =>
        Error.WriteLine(ApprovedWrites.Checkpoint + JsonSerializer.Serialize(outcome, AuditOutput.Json));
}

internal static class ApprovedWrites
{
    internal const string Checkpoint = "MCP_TOOL_OUTCOME ";
    internal const string Ended = "The call ended before this was written.";
    internal const string Declined = "The person did not confirm this in the window. Nothing was written. Ask them before repeating it.";
    internal const string Neither = "The project is neither as it was before nor as requested.";
    internal const string UnitsNotSaid = "ENCY did not say the units of the project after the answer. Repeat the call.";
    internal const string Already = "The project already has it. Nothing was written.";
    internal const string Unsaved = "A project that has never been saved has no path, and nothing tells it from another new one. Ask the person to save it in ENCY first.";

    /// <summary>
    /// Makes the approved changes one by one: read again, compare with what the window showed, write, read back.
    /// Stops at the first one that cannot be made as it was shown.
    /// </summary>
    /// <param name="write">Makes the change and names the state it leaves, or null when it has checked that itself.</param>
    /// <param name="judge">What a reading after the write shows of it, given the state before.</param>
    /// <param name="ended">Whether the call has ended. From then on nothing more is begun.</param>
    /// <param name="atRest">Whether ENCY has finished with every call it was given. Where nobody can tell, a write that ended with an error stays open.</param>
    internal static (string Status, List<ChangeOutcome> Outcomes) Run(IReadOnlyList<PlannedWrite> rows,
        Func<PlannedWrite, PlannedWrite> reread, Func<PlannedWrite, string?> write, Func<PlannedWrite, string, Finding>? judge = null,
        Action<ChangeOutcome>? report = null, Func<bool>? ended = null, Func<bool>? atRest = null)
    {
        var results = new List<ChangeOutcome>();
        void Record(ChangeOutcome outcome) { results.Add(outcome); report?.Invoke(outcome); }
        bool stop = false, changed = false, cut = false;
        foreach (var row in rows) {
            if (cut) { Record(row.Outcome("notApplied", Ended)); continue; }
            if (stop) { Record(row.Outcome("skipped")); continue; }
            ChangeOutcome? begun = null;
            try {
                var current = reread(row);
                if (current.Problem != null || current.Stamp != row.Stamp) {
                    Record(row.Outcome("stale", Why(current) ?? "The project is no longer as the window showed it."));
                    stop = true; continue;
                }
                if (current.Now == current.Wanted) { Record(row.Outcome("unchanged")); continue; }
                cut = ended?.Invoke() == true;
                if (cut) { Record(row.Outcome("notApplied", Ended)); continue; }
                begun = row.Outcome("starting") with { Before = current.Now, Speeds = current.Speeds };
                report?.Invoke(begun);
                string? speeds = null;
                if (write(current) is { } wanted) {
                    var actual = reread(row);
                    if (actual.Now != wanted || actual.Target != current.Target)
                        throw new InvalidOperationException("ENCY did not confirm the requested change.");
                    speeds = current.Speeds?.Overwritten(actual.Speeds);
                }
                Record(row.Outcome("applied", speeds ?? current.Speeds?.Were())); changed = true;
            } catch (Exception e) {
                var outcome = row.Outcome("failed", LiveBatchWorker.Reason(e.GetBaseException().Message));
                if (begun != null) {
                    try {
                        bool quiet = atRest?.Invoke() == true; // asked before the reading, not after it
                        outcome = Judged(reread(row), begun, judge, quiet, outcome.Detail);
                    } catch { outcome = Unknown(begun, outcome.Detail); }
                }
                changed |= outcome.Status == "appliedWithWarning";
                Record(outcome); stop = true;
            }
        }
        if (!stop && !cut) return ("complete", results);
        bool partial = changed || results.Any(r => r.Status is "stateUnknown" or "changedUnexpectedly");
        return (partial ? "partial" : "stopped", results);
    }

    private static bool Unreadable(PlannedWrite now) => now.Problem != null && now.Now.Length == 0;

    // ENCY and Windows name files with their folders
    private static string? Why(PlannedWrite now) => now.Problem == null ? null : LiveBatchWorker.Reason(now.Problem);

    private static Finding ByState(PlannedWrite now, string before) =>
        now.Now == now.Wanted ? new(true) : now.Now == before ? new(false) : new(null, Neither);

    /// <summary>What became of a write that was not simply answered, by what the project shows after it.</summary>
    /// <param name="atRest">Whether ENCY had finished with its calls before the reading. If not, the change can still come.</param>
    /// <param name="error">What the write ended with; null when its worker was stopped.</param>
    private static ChangeOutcome Judged(PlannedWrite now, ChangeOutcome begun, Func<PlannedWrite, string, Finding>? judge, bool atRest, string? error)
    {
        if (Unreadable(now)) return Unknown(begun, error ?? Why(now));
        var found = (judge ?? ByState)(now, begun.Before!);
        var (made, detail) = found;
        string? speeds = made switch {
            true => detail == null ? begun.Speeds?.Overwritten(now.Speeds) : null, // a judge with something to say has spoken of them
            false when atRest => null, // they are still there
            _ => begun.Speeds?.Were() };
        ChangeOutcome Is(string status, params string?[] said) => Reported(begun, status, [error, speeds, detail, .. said]);
        if (!atRest) return Is("stateUnknown", made switch {
            true => "It is there now, but ENCY may still be working on it.",
            false => "It is not there now; ENCY may still be doing it.",
            null => "ENCY may still be working on it." });
        return made switch {
            true => Is(error == null ? "applied" : "appliedWithWarning"),
            // what a change that was not made has left behind is more than nothing
            false => Is(error == null && detail == null ? "notApplied" : "failed"),
            null => Is(error == null || found.Open ? "stateUnknown" : "changedUnexpectedly")
        };
    }

    /// <summary>A write that had begun, as the reply gives it: with a status of its own, and without what only the workers need.</summary>
    private static ChangeOutcome Reported(ChangeOutcome begun, string status, params string?[] said) => begun with { Status = status, Before = null, Speeds = null,
        // ENCY ends its own words without a full stop
        Detail = said.Where(s => !string.IsNullOrEmpty(s)).DefaultIfEmpty().Aggregate((text, next) => text + (text![^1] is '.' or '…' ? " " : ". ") + next) };

    private static string Key(ChangeOutcome outcome) => outcome.OperationId ?? outcome.Package ?? "";

    /// <summary>What the worker last said of each change, for a worker that ended without a reply.</summary>
    /// <param name="targets">What the command was to change, for a worker that never came to name it.</param>
    internal static List<ChangeOutcome> LastKnown(IReadOnlyList<ChangeOutcome> targets, string stderr)
    {
        var states = targets.ToDictionary(Key, t => t);
        foreach (string line in stderr.Split('\n')) {
            if (!line.StartsWith(Checkpoint, StringComparison.Ordinal)) continue;
            try {
                if (JsonSerializer.Deserialize<ChangeOutcome>(line[Checkpoint.Length..], AuditOutput.Json) is { } item) states[Key(item)] = item;
            } catch (JsonException) { /* The worker may stop partway through its last checkpoint. */ }
        }
        return targets.Select(t => states[Key(t)]).ToList();
    }

    /// <summary>Puts what a second reading found in the place of the writes that had begun.</summary>
    internal static List<ChangeOutcome> Settled(IReadOnlyList<ChangeOutcome> outcomes, IReadOnlyList<ChangeOutcome> read) =>
        outcomes.Select(o => o.Status != "starting" ? o : read.FirstOrDefault(r => Key(r) == Key(o)) ?? Unknown(o)).ToList();

    internal static ChangeOutcome Unknown(ChangeOutcome begun, string? why = null) => Reported(begun, "stateUnknown", why, begun.Speeds?.Were());

    /// <summary>What a later reading says of a write that had begun when its worker was stopped.</summary>
    /// <param name="atRest">Whether ENCY had finished with its calls before the reading.</param>
    internal static ChangeOutcome Settle(PlannedWrite now, ChangeOutcome begun, bool atRest, Func<PlannedWrite, string, Finding>? judge = null) =>
        begun.Before != null ? Judged(now, begun, judge, atRest, null) : Unknown(begun, Why(now));

    /// <summary>The reply for a worker that ended without one.</summary>
    internal static string Interrupted(IReadOnlyList<ChangeOutcome> outcomes, string reason, string status = "notApplied")
    {
        bool untouched = outcomes.All(o => o.Status == "notApplied");
        return JsonSerializer.Serialize(new { status = untouched ? status : "interrupted", outcomes,
            detail = reason + " " + (untouched ? "Nothing was written." : "Read the project again before repeating what is left.") }, AuditOutput.Json);
    }

    /// <summary>What to make of a single change that was not simply made.</summary>
    internal static string? Advice(string status) => status switch
    {
        "notApplied" => "Nothing was written.",
        "stale" => "Nothing was written. Read the project again before repeating this.",
        "failed" => "ENCY did not make the change.",
        "appliedWithWarning" => "The change is in the project, but ENCY reported a problem with it.",
        "stateUnknown" or "changedUnexpectedly" => "Look at the project in ENCY before repeating this.",
        _ => null
    };

    /// <summary>The reply of a command that makes a single change, when there is more to say than that it is done.</summary>
    internal static string Reply(string status, ChangeOutcome outcome, string? detail = null) =>
        JsonSerializer.Serialize(new { status, outcomes = new[] { outcome }, detail }, AuditOutput.Json);
}
