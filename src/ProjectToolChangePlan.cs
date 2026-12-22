using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToolsMcp;

public sealed record ProjectToolChange(string OperationId, string ToolId, string Identity, string Mode, double WidthMm,
    double DepthMm, string? Source = null, double BreakthroughMm = 0, double? InnerRadiusMm = null, bool NoInsideCorner = false);

internal sealed record ToolPlanRequest(string ProjectPath, string OperationUnits, ProjectToolChange[] Changes,
    string? PreviewId = null, bool Confirmed = false);

internal sealed record ToolBinding(string Id, string Identity, string Source, string Caption, string Type, string Magazine, int Position,
    double? DiameterMm, double? ReachMm, double? PointAngle, IReadOnlyList<string>? Adapters);

internal sealed record ToolChangeRow(ProjectToolChange Change, string OperationName, string GeometryStamp,
    ToolBinding? Before, ToolBinding? After, string? Problem)
{
    /// <summary>What ENCY overwrites in the operation. It is for the reply: neither the preview nor its ID has it.</summary>
    [JsonIgnore] public OperationSpeeds? Speeds { get; init; }
}

/// <summary>What became of one change: of an operation, or of a package that was to be imported.</summary>
internal sealed record ChangeOutcome([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperationId,
    string Status, string? Detail = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Operation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Package { get; init; }
    /// <summary>The state before a write that has begun. It goes from worker to worker, never into a reply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Before { get; init; }
    /// <summary>The operation's speeds before it, where the write overwrites them. They go the same way; a reply has them in its detail.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public OperationSpeeds? Speeds { get; init; }
}

internal static class ProjectToolChangePlan
{
    /// <summary>
    /// What ENCY changes besides the tool when it assigns one: with a tool of the project's list go the feed, spindle speed,
    /// coolant and holder that ENCY keeps with it; a machine kit resets the operation's correctors to Auto.
    /// </summary>
    internal static string? SideEffects(IEnumerable<ToolChangeRow> rows) => SideEffects(rows.Select(r => r.After?.Source));

    internal static string? SideEffects(IEnumerable<string?> sources)
    {
        var notes = Sources(sources).Select(s => s == "projectToolList"
            ? "from a project tool list ENCY copies the feed, spindle speed, coolant and holder it keeps with the tool "
                + "(for a tool that no operation uses they are often ENCY's defaults, 200 rpm and 200 mm/min or 5 in/min)"
            : "from a machine kit ENCY resets the operation's correctors to Auto").ToList();
        return notes.Count == 0 ? null : "Assigning changes more than the tool: " + string.Join("; ", notes) + ". Check them after applying.";
    }

    internal static string? SideEffectsRu(IEnumerable<string?> sources)
    {
        var notes = Sources(sources).Select(s => s == "projectToolList"
            ? "из списка инструментов проекта ENCY переносит подачу, обороты, СОЖ и держатель, которые хранит с инструментом "
                + "(если он не стоит ни в одной операции, это часто значения по умолчанию: 200 об/мин и 200 мм/мин или 5 in/min)"
            : "из кита станка ENCY сбрасывает корректоры операции в Auto").ToList();
        return notes.Count == 0 ? null : "ENCY при замене меняет не только инструмент: " + string.Join("; ", notes) + ". Проверьте их после замены.";
    }

    private static IEnumerable<string> Sources(IEnumerable<string?> sources) =>
        sources.OfType<string>().Where(s => s is "projectToolList" or "machineMagazine").Distinct().Order();

    internal static string? Validate(ToolPlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectPath)) return "Specify the project. " + ApprovedWrites.Unsaved;
        if (request.OperationUnits is not ("metric" or "imperial") || request.Changes is not {Length: >0})
            return "Specify the project, units and at least one operation.";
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

    internal static List<ChangeOutcome> NotApplied(ToolPlanRequest request) =>
        request.Changes.Select(c => new ChangeOutcome(c.OperationId,"notApplied")).ToList();

    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, AuditOutput.Json)));

    internal static string Fingerprint(int pid, ToolPlanRequest request, IReadOnlyList<ToolChangeRow> rows) =>
        Digest(new {pid, request.ProjectPath, request.OperationUnits, rows});

    internal static (string Status, List<ChangeOutcome> Outcomes) Apply(ToolPlanRequest request, int pid,
        IReadOnlyList<ToolChangeRow> rows, Func<ProjectToolChange,ToolChangeRow> reread, Action<ToolChangeRow> assign, Action<ChangeOutcome>? checkpoint=null, Func<bool>? approve=null, Func<bool>? ended=null, Func<bool>? atRest=null)
    {
        if (!request.Confirmed || string.IsNullOrWhiteSpace(request.PreviewId)) return ("confirmationRequired", []);
        if (rows.Any(r=>r.Problem!=null) || Fingerprint(pid,request,rows) != request.PreviewId) return ("stalePreview", []);
        if (approve != null && !approve())
            return ("notApplied", NotApplied(request));
        ToolChangeRow current = rows[0];
        return ApprovedWrites.Run(rows.Select(r => Planned(r)).ToList(), planned => {
            current = reread(rows.First(r => r.Change.OperationId == planned.OperationId).Change);
            return Planned(current);
        }, planned => { assign(current); return planned.Wanted; }, report: checkpoint, ended: ended, atRest: atRest);
    }

    /// <summary>A row of the plan as a change to ask about and to write.</summary>
    internal static PlannedWrite Planned(ToolChangeRow row, string text = "") => new(row.Change.OperationId, row.OperationName, Digest(row),
        row.Before == null ? "" : Digest(row.Before), row.After == null ? null : Digest(row.After), row.Problem == null ? Digest(row.After) : "", text, row.Problem) { Speeds = row.Speeds };
}
