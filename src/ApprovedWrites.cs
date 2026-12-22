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
    internal ChangeOutcome Outcome(string status, string? detail = null) => OperationId == null
        ? new(null, status, detail) { Package = Name } : new(OperationId, status, detail) { Operation = Name };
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
    internal const string Declined = "The person did not confirm this in the window. Nothing was written. Ask them before repeating it.";

    /// <summary>
    /// Makes the approved changes one by one: read again, compare with what the window showed, write, read back.
    /// Stops at the first one that cannot be made as it was shown.
    /// </summary>
    /// <param name="write">Makes the change and names the state it leaves, or null when it has checked that itself.</param>
    /// <param name="arrived">Whether a later reading shows the change: yes, no, or something else altogether.</param>
    internal static (string Status, List<ChangeOutcome> Outcomes) Run(IReadOnlyList<PlannedWrite> rows,
        Func<PlannedWrite, PlannedWrite> reread, Func<PlannedWrite, string?> write,
        Func<PlannedWrite, string, bool?>? arrived = null, Action<ChangeOutcome>? report = null)
    {
        var results = new List<ChangeOutcome>();
        void Record(ChangeOutcome outcome) { results.Add(outcome); report?.Invoke(outcome); }
        bool stop = false, changed = false;
        foreach (var row in rows) {
            if (stop) { Record(row.Outcome("skipped")); continue; }
            string? before = null;
            try {
                var current = reread(row);
                if (current.Problem != null || current.Stamp != row.Stamp) {
                    Record(row.Outcome("stale", current.Problem ?? "The project is no longer as the window showed it."));
                    stop = true; continue;
                }
                if (current.Now == current.Wanted) { Record(row.Outcome("unchanged")); continue; }
                report?.Invoke(row.Outcome("starting"));
                before = current.Now;
                if (write(current) is { } wanted) {
                    var actual = reread(row);
                    if (actual.Now != wanted || actual.Target != current.Target)
                        throw new InvalidOperationException("ENCY did not confirm the requested change.");
                }
                Record(row.Outcome("applied")); changed = true;
            } catch (Exception e) {
                string status = "failed";
                if (before != null) {
                    try {
                        var actual = reread(row);
                        status = Unreadable(actual) ? "stateUnknown" : (arrived ?? Arrived)(actual, before) switch {
                            true => "appliedWithWarning", false => "failed", null => "changedUnexpectedly" };
                    } catch { status = "stateUnknown"; }
                }
                changed |= status == "appliedWithWarning";
                Record(row.Outcome(status, LiveBatchWorker.Reason(e.GetBaseException().Message))); stop = true;
            }
        }
        if (!stop) return ("complete", results);
        bool partial = changed || results.Any(r => r.Status is "stateUnknown" or "changedUnexpectedly");
        return (partial ? "partial" : "stopped", results);
    }

    private static bool Unreadable(PlannedWrite now) => now.Problem != null && now.Now.Length == 0;

    private static bool? Arrived(PlannedWrite now, string before) => now.Now == now.Wanted ? true : now.Now == before ? false : null;

    /// <summary>The reply for a worker that ended without one, from what it had reported until then.</summary>
    /// <param name="targets">What the command was to change, for a worker that never came to name it.</param>
    internal static string Interrupted(IReadOnlyList<ChangeOutcome> targets, string stderr, string reason, string status = "notApplied")
    {
        static string Key(ChangeOutcome outcome) => outcome.OperationId ?? outcome.Package ?? "";
        var states = targets.ToDictionary(Key, t => t);
        foreach (string line in stderr.Split('\n')) {
            if (!line.StartsWith(Checkpoint, StringComparison.Ordinal)) continue;
            try {
                var item = JsonSerializer.Deserialize<ChangeOutcome>(line[Checkpoint.Length..], AuditOutput.Json);
                if (item != null) states[Key(item)] = item.Status == "starting" ? item with { Status = "stateUnknown" } : item;
            } catch (JsonException) { /* The worker may stop partway through its last checkpoint. */ }
        }
        var outcomes = targets.Select(t => states[Key(t)]).ToList();
        bool untouched = outcomes.All(o => o.Status == "notApplied");
        string advice = untouched ? "Nothing was written." : "Read the project again before repeating what is left.";
        return JsonSerializer.Serialize(new { status = untouched ? status : "interrupted", outcomes,
            detail = reason.Length == 0 ? advice : reason + " " + advice }, AuditOutput.Json);
    }

    /// <summary>What to make of a single change that was not simply made.</summary>
    internal static string? Advice(string status) => status switch
    {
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
