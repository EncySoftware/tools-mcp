using System.Security.Cryptography;
using System.Text.Json;

namespace ToolsMcp;

public sealed record ProjectToolChange(string OperationId, string ToolId, string Identity, string Mode, double WidthMm,
    double DepthMm, string? Source = null, double BreakthroughMm = 0, double? InnerRadiusMm = null, bool NoInsideCorner = false);

internal sealed record ToolPlanRequest(string ProjectPath, string OperationUnits, ProjectToolChange[] Changes,
    string? PreviewId = null, bool Confirmed = false);

internal sealed record ToolBinding(string Id, string Identity, string Source, string Caption, string Type, string Magazine, int Position,
    double? DiameterMm, double? ReachMm, double? PointAngle, IReadOnlyList<string>? Adapters);

internal sealed record ToolChangeRow(ProjectToolChange Change, string OperationName, string GeometryStamp,
    ToolBinding? Before, ToolBinding? After, string? Problem);

internal sealed record ChangeOutcome(string OperationId, string Status, string? Detail = null);

internal static class ProjectToolChangePlan
{
    /// <summary>
    /// What ENCY changes besides the tool when it assigns one: a project tool list carries the feed, spindle speed,
    /// coolant and holder of the tool's other operation; a machine kit resets the operation's correctors to Auto.
    /// </summary>
    internal static string? SideEffects(IEnumerable<ToolChangeRow> rows)
    {
        var notes = Sources(rows).Select(s => s == "projectToolList"
            ? "from a project tool list ENCY copies the feed, spindle speed, coolant and holder of the tool's other operation"
            : "from a machine kit ENCY resets the operation's correctors to Auto").ToList();
        return notes.Count == 0 ? null : "Assigning changes more than the tool: " + string.Join("; ", notes) + ". Check them after applying.";
    }

    internal static string? SideEffectsRu(IEnumerable<ToolChangeRow> rows)
    {
        var notes = Sources(rows).Select(s => s == "projectToolList"
            ? "из списка инструментов проекта ENCY переносит подачу, обороты, СОЖ и держатель другой операции этого инструмента"
            : "из кита станка ENCY сбрасывает корректоры операции в Auto").ToList();
        return notes.Count == 0 ? null : "ENCY при замене меняет не только инструмент: " + string.Join("; ", notes) + ". Проверьте их после замены.";
    }

    private static IEnumerable<string> Sources(IEnumerable<ToolChangeRow> rows) =>
        rows.Select(r => r.After?.Source).OfType<string>().Where(s => s is "projectToolList" or "machineMagazine").Distinct().Order();

    internal static string? Validate(ToolPlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectPath) || request.OperationUnits is not ("metric" or "imperial") ||
            request.Changes is not {Length: >0}) return "Specify the project, units and at least one operation.";
        var ids = new HashSet<Guid>();
        foreach (var c in request.Changes) {
            if (c == null || !Guid.TryParse(c.OperationId,out var id) || !ids.Add(id)) return "Use distinct valid operation IDs.";
            if (string.IsNullOrWhiteSpace(c.ToolId) || string.IsNullOrWhiteSpace(c.Identity) ||
                c.Source is not (null or "projectToolList" or "machineMagazine")) return "Supply the installed tool ID and identity.";
            if (c.Mode is not ("slot" or "shoulder" or "tip" or "cylinder" or "through") || !double.IsFinite(c.WidthMm) ||
                !double.IsFinite(c.DepthMm) || c.WidthMm <= 0 || c.DepthMm <= 0 || !double.IsFinite(c.BreakthroughMm) ||
                c.BreakthroughMm < 0 || c.Mode != "through" && c.BreakthroughMm != 0)
                return "Invalid mode, dimensions or breakthrough.";
            bool mill = c.Mode is "slot" or "shoulder";
            if (mill && (c.InnerRadiusMm.HasValue == c.NoInsideCorner) ||
                !mill && (c.InnerRadiusMm.HasValue || c.NoInsideCorner) ||
                c.InnerRadiusMm is double r && (!double.IsFinite(r) || r < 0))
                return "For milling supply an inside radius or confirm noInsideCorner.";
        }
        return null;
    }

    internal const string CheckpointPrefix = "MCP_TOOL_OUTCOME ";

    internal static List<ChangeOutcome> NotApplied(ToolPlanRequest request) =>
        request.Changes.Select(c => new ChangeOutcome(c.OperationId,"notApplied")).ToList();

    internal static string Interrupted(ToolPlanRequest request,string stderr,string reason="")
    {
        var states=new Dictionary<string,ChangeOutcome>();
        foreach (string line in stderr.Split('\n')) {
            if (!line.StartsWith(CheckpointPrefix,StringComparison.Ordinal)) continue;
            try {
                var item=JsonSerializer.Deserialize<ChangeOutcome>(line[CheckpointPrefix.Length..],AuditOutput.Json);
                if (item!=null) states[item.OperationId]=item.Status=="starting"? item with {Status="stateUnknown"}:item;
            } catch(JsonException) { /* The worker may stop partway through its last checkpoint. */ }
        }
        var outcomes=request.Changes.Select(c=>states.GetValueOrDefault(c.OperationId) ?? new(c.OperationId,"notApplied"));
        string advice=states.Count == 0 ? "No tool assignment started." : "Re-read the project and preview remaining changes before retrying.";
        return JsonSerializer.Serialize(new{status=states.Count == 0 ? "notApplied" : "interrupted",outcomes,
            detail=reason.Length == 0 ? advice : reason+" "+advice},AuditOutput.Json);
    }

    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, AuditOutput.Json)));

    internal static string Fingerprint(int pid, ToolPlanRequest request, IReadOnlyList<ToolChangeRow> rows) =>
        Digest(new {pid, request.ProjectPath, request.OperationUnits, rows});

    internal static bool Same(ToolBinding? a, ToolBinding? b) => a != null && b != null &&
        a.Id == b.Id && a.Identity == b.Identity && a.Source == b.Source;

    internal static (string Status, List<ChangeOutcome> Outcomes) Apply(ToolPlanRequest request, int pid,
        IReadOnlyList<ToolChangeRow> rows, Func<ProjectToolChange,ToolChangeRow> reread, Action<ToolChangeRow> assign, Action<ChangeOutcome>? checkpoint=null, Func<bool>? approve=null)
    {
        if (!request.Confirmed || string.IsNullOrWhiteSpace(request.PreviewId)) return ("confirmationRequired", []);
        if (rows.Any(r=>r.Problem!=null) || Fingerprint(pid,request,rows) != request.PreviewId) return ("stalePreview", []);
        if (approve != null && !approve())
            return ("notApplied", NotApplied(request));
        var results = new List<ChangeOutcome>();
        void Record(ChangeOutcome outcome) { results.Add(outcome); checkpoint?.Invoke(outcome); }
        bool stop = false, changed = false;
        foreach (var row in rows) {
            string id=row.Change.OperationId;
            if (stop) { Record(new(id,"skipped")); continue; }
            bool attempted = false;
            try {
                var current = reread(row.Change);
                if (current.Problem != null || Digest(current) != Digest(row)) {
                    Record(new(id,"stale",current.Problem)); stop=true; continue;
                }
                if (Same(current.Before, current.After)) { Record(new(id,"unchanged")); continue; }
                checkpoint?.Invoke(new(id,"starting"));
                attempted=true;
                assign(current);
                var actual=reread(row.Change);
                if (actual.Problem != null || !Same(actual.Before,current.After) || Digest(actual.After) != Digest(current.After))
                    throw new InvalidOperationException("ENCY did not confirm the requested assignment.");
                Record(new(id,"applied")); changed=true;
            } catch(Exception e) {
                string status="failed";
                if (attempted) {
                    try {
                        var actual=reread(row.Change);
                        if (actual.Problem != null && actual.Before == null) status="stateUnknown";
                        else if (Same(actual.Before,row.After)) { status="appliedWithWarning"; changed=true; }
                        else if (actual.Before != null && !Same(actual.Before,row.Before) || actual.Before == null && row.Before != null)
                            status="changedUnexpectedly";
                    } catch {status="stateUnknown";}
                }
                Record(new(id,status,e.GetBaseException().Message)); stop=true;
            }
        }
        if (!stop) return ("complete",results);
        bool partial = changed || results.Any(r=>r.Status is "stateUnknown" or "changedUnexpectedly");
        return (partial ? "partial" : "stopped",results);
    }
}
