using System.Text.Json.Serialization;

namespace ToolsMcp;

internal sealed record HoleReading(
    [property: JsonPropertyName("diameterMm")] double? DiameterMm,
    [property: JsonPropertyName("depthMm")] double? DepthMm,
    [property: JsonPropertyName("bottom")] string? Bottom,
    [property: JsonPropertyName("unresolved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Unresolved = false,
    [property: JsonPropertyName("recognized"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<RecognizedHole>? Recognized = null)
{
    /// <summary>How far off the depth can be: it is the distance between two levels, and each of them came with seven digits.</summary>
    [JsonIgnore] public double DepthSlackMm { get; init; }
    /// <summary>Why the diameter is unknown where ENCY has one: its template value, which a hole keeps until somebody sets it.</summary>
    [JsonPropertyName("diameterNote"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DiameterNote { get; init; }
}

internal sealed record AuditCutter(string Id, string Name, string Type, double? DiameterMm, double? ReachMm,
    double? PointAngleDegrees, string Magazine, int Position, string Source, IReadOnlyList<string>? Adapters = null, string? PointAngleState = null, string? Identity = null,
    string? MagazineCaption = null);

internal sealed record HoleGroup(double? DiameterMm, double? DepthMm, string? Bottom, bool Unresolved, int Count)
{
    /// <summary>That of the hole whose depth is known best. A plan is made from the written audit and allows for it too.</summary>
    [JsonPropertyName("depthUncertaintyMm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double DepthSlackMm { get; init; }
    [JsonPropertyName("diameterNote"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DiameterNote { get; init; }
}
internal sealed record AuditReason(string Code, double? ActualMm = null, double? RequiredMm = null);
internal sealed record GeometryReview(string Status, List<string> Missing, List<AuditReason> Reasons, HoleGroup[]? HoleGroups = null, double? RequiredReachMm = null);
internal sealed record ProjectAuditRow(string OperationId, string OperationName, string OperationType, string? Material,
    string? AssignedId, AuditCutter? AssignedTool, GeometryReview Review, OperationBrief? MillingGeometry = null, string? Machine = null, string? Setup = null, string? Error = null, RecognizedHole[]? RecognizedHoles = null);

internal sealed record AuditReport(int ProcessId, string ProjectPath, string OperationUnits, double AdditionalBreakthroughMm,
    List<ProjectAuditRow> Operations, List<AuditCutter> ProjectInventory, AuditQuestion[] Questions, AuditQuestion[]? CatalogueQuestions = null, bool? ProjectModified = null, string? UnitsSource = null, string? SelectedOperationId = null)
{
    /// <summary>Said once where the report finds a mill of the machine kit fit for its operation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KitMillNote => Operations.Any(r => r.MillingGeometry != null && r.Review.Status == "fitsGeometry" &&
        r.AssignedTool?.Source == "machineMagazine") ? InstalledToolType.CheckSquare : null;
}
internal sealed record AuditQuestion(string Field, string[] OperationIds);

internal static class ProjectToolAudit
{
    /// <summary>How far apart equal dimensions can be: after a conversion between inches and millimetres, and with seven digits left of them.</summary>
    internal static double ToleranceMm(double? mm) => Math.Max(1e-7, SevenDigits.Slack(mm ?? 0));

    internal static GeometryReview Drill(IReadOnlyList<HoleReading> holes, AuditCutter? cutter)
    {
        var missing = new HashSet<string>();
        var reasons = new List<AuditReason>();
        var groups = holes.GroupBy(h => new { h.DiameterMm, h.DepthMm, h.Bottom, h.Unresolved, h.DiameterNote })
            .Select(g => new HoleGroup(g.Key.DiameterMm, g.Key.DepthMm, g.Key.Bottom, g.Key.Unresolved, g.Count())
                { DepthSlackMm = g.Min(h => h.DepthSlackMm), DiameterNote = g.Key.DiameterNote }).ToArray();
        bool correctType = cutter != null && InstalledToolType.IsStandardDrill(cutter.Type);
        if (cutter == null) missing.Add("assignedTool");
        else if (!correctType) reasons.Add(new("requiresStandardDrill"));
        double? maxRequired = null;
        bool fullReachKnown = correctType && groups.Length > 0;
        if (groups.Length == 0) missing.Add("holes");
        foreach (var h in groups)
        {
            if (h.DiameterMm == null) missing.Add("diameter");
            if (h.DepthMm == null) missing.Add("depth");
            if (h.Bottom is not ("tip" or "through" or "cylinder")) missing.Add("bottom");
            if (!correctType) continue;
            if (cutter!.DiameterMm == null) missing.Add("toolDiameter");
            else if (h.DiameterMm is double d && !InstalledDrillPoint.IsHoleSize(cutter.DiameterMm.Value, d))
                reasons.Add(new("diameterMismatch", cutter.DiameterMm, d));
            if (cutter.ReachMm == null) missing.Add("workingReach");
            if (h.DepthMm is not double depth) { fullReachKnown = false; continue; }
            // Even when the depth reference is unknown, the tool must reach at least this far.
            double required = depth;
            if (h.Bottom is "through" or "cylinder") {
                if (!InstalledDrillPoint.ValidAngle(cutter.PointAngleDegrees)) {
                    missing.Add("pointAngle"); fullReachKnown = false;
                } else if (cutter.DiameterMm is double diameter && h.DiameterMm is double needed &&
                           InstalledDrillPoint.IsHoleSize(diameter, needed))
                    required = InstalledDrillPoint.RequiredDepth(diameter, depth, 0, cutter.PointAngleDegrees)!.Value;
                else fullReachKnown = false;
            } else if (h.Bottom != "tip") fullReachKnown = false;
            maxRequired = Math.Max(maxRequired ?? required, required);
            if (cutter.ReachMm + ToleranceMm(required) + h.DepthSlackMm < required) reasons.Add(new("insufficientReach", cutter.ReachMm, required));
        }
        return Result(missing, reasons, groups) with {RequiredReachMm = fullReachKnown ? maxRequired : null};
    }

    internal static GeometryReview Mill(OperationBrief b, AuditCutter? cutter)
    {
        var missing = new HashSet<string>();
        var reasons = new List<AuditReason>();
        if (b.Operation is not ("slot" or "shoulder" or "pocket")) missing.Add("millingStrategy");
        if (b.Width == null) missing.Add("width");
        if (b.InnerRadius == null && b.NoInsideCorner != true) missing.Add("innerRadiusOrNoCorner");
        if (b.Depth == null) missing.Add("depth");
        if (cutter == null) missing.Add("assignedTool");
        else if (b.Operation=="pocket") {
            if(b.BottomRadius==null)missing.Add("bottomRadius");
            missing.Add("installedCutterCornerRadius");
        }
        else if (!InstalledToolType.IsSquareEndMill(cutter.Type)) {
            // Pocket and contour operations can legitimately use a ball or toroidal cutter.
            // A square-end-mill search cannot assess such an assignment.
            return new("unsupportedTool", missing.Order().ToList(), [new("requiresDifferentMillingToolModel")]);
        } else {
            if (cutter.DiameterMm == null) missing.Add("toolDiameter");
            else {
                if (cutter.DiameterMm > b.Width + ToleranceMm(b.Width)) reasons.Add(new("exceedsWidth", cutter.DiameterMm, b.Width));
                if (cutter.DiameterMm > 2*b.InnerRadius + ToleranceMm(2*b.InnerRadius)) reasons.Add(new("exceedsCornerDiameter", cutter.DiameterMm, 2*b.InnerRadius));
            }
            if (cutter.ReachMm == null) missing.Add("workingReach");
            else if (cutter.ReachMm + ToleranceMm(b.Depth) < b.Depth) reasons.Add(new("insufficientReach", cutter.ReachMm, b.Depth));
        }
        return Result(missing, reasons) with {RequiredReachMm = b.Depth};
    }

    private static GeometryReview Result(HashSet<string> missing, List<AuditReason> reasons, HoleGroup[]? groups = null) =>
        new(reasons.Count > 0 ? "mismatch" : missing.Count > 0 ? "needsInput" : "fitsGeometry",
            missing.Order().ToList(), reasons.Distinct().ToList(), groups);

    internal static AuditQuestion[] Questions(IEnumerable<ProjectAuditRow> rows) =>
        rows.SelectMany(r => r.Review.Missing.Select(field => (Field:field, r.OperationId)))
            .GroupBy(q => q.Field).OrderBy(g => g.Key)
            .Select(g => new AuditQuestion(g.Key, g.Select(q => q.OperationId).Distinct().ToArray()))
            .ToArray();
}
