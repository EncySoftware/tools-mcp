using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace ToolsMcp;

public record ProjectPlanGeometry(string OperationId, string? Mode = null, double? WidthMm = null,
    double? DepthMm = null, double? InnerRadiusMm = null, bool? NoInsideCorner = null,
    double? BreakthroughMm = null, string? Magazine = null, double? BottomRadiusMm = null, double? PassDepthMm = null);

public sealed record ProjectSetupAnswer(string MachineOrSetup, string? Material=null, string? Spindle=null);

internal static class ProjectToolPlan
{
    internal static bool HasNonFiniteDimensions(params double?[] dimensions) =>
        dimensions.Any(d => d.HasValue && !double.IsFinite(d.Value));

    internal static List<PlanRow> Rows(AuditReport audit, IReadOnlyDictionary<string, ProjectPlanGeometry> overrides,
        IReadOnlyDictionary<string,ProjectSetupAnswer>? common=null)
    {
        static double Tolerance(double? mm) => ProjectToolAudit.ToleranceMm(mm);
        var rows = new List<PlanRow>();
        foreach (var op in audit.Operations)
        {
            overrides.TryGetValue(op.OperationId, out var input);
            var holes = op.Review.HoleGroups;
            var b = op.MillingGeometry ?? new OperationBrief(Material: op.Material);
            string scope = op.Machine ?? op.Setup ?? op.OperationId;
            // Do not copy NaN or infinity into a plan, even when reporting an invalid override.
            if (input != null && HasNonFiniteDimensions(input.WidthMm, input.DepthMm, input.InnerRadiusMm,
                input.BreakthroughMm, input.BottomRadiusMm, input.PassDepthMm))
            {
                rows.Add(new PlanRow(new(op.OperationId, b, scope)) { Error = "Invalid geometry override." });
                continue;
            }
            var issues = new List<string>();
            string? failure = op.Error;
            if (holes != null)
            {
                var diameters = holes.Select(h => h.DiameterMm).Distinct().ToArray();
                var modes = holes.Select(h => h.Bottom).Where(m => m != null).Distinct().ToArray();
                if (diameters.OfType<double>().Distinct().Count() > 1 || modes.Contains("through") && modes.Length > 1 ||
                    modes.Contains("tip") && modes.Contains("cylinder"))
                    failure = "Split the different job diameters or depth references before planning one assignment.";
                double? knownDiameter = diameters.Length == 1 ? diameters[0] : null;
                string? knownBottom = modes.Length == 1 && holes.All(h => h.Bottom != null) ? modes[0] : null;
                double? knownDepth = holes.Length > 0 && holes.All(h => h.DepthMm != null) ? holes.Max(h => h.DepthMm) : null;
                string? mode = input?.Mode ?? knownBottom;
                if (input?.WidthMm is double wd && diameters.OfType<double>().Any(d => Math.Abs(d - wd) > Tolerance(wd)) ||
                    input?.DepthMm is double dp && holes.Any(h => h.DepthMm > dp + Tolerance(dp) + h.DepthSlackMm) ||
                    input?.Mode != null && modes.Any(m => m == "blind" ? mode == "through" : m != mode))
                    failure = "Supplied geometry conflicts with known hole dimensions or depth reference.";
                b = b with
                {
                    Operation = "drilling",
                    Diameter = input?.WidthMm ?? knownDiameter,
                    Depth = input?.DepthMm ?? knownDepth,
                    Bottom = mode,
                    Breakthrough = input?.BreakthroughMm ?? 0
                };
                if (b.Diameter == null) issues.Add("diameter");
                if (b.Bottom is not ("through" or "tip" or "cylinder")) issues.Add("bottom");
            }
            else if (op.MillingGeometry != null)
            {
                if (input?.WidthMm > b.Width + Tolerance(b.Width) || input?.DepthMm + Tolerance(b.Depth) < b.Depth ||
                    input?.InnerRadiusMm > b.InnerRadius + Tolerance(b.InnerRadius) ||
                    input?.NoInsideCorner == true && b.InnerRadius != null ||
                    input?.BottomRadiusMm is double suppliedFloor && b.BottomRadius is double knownFloor && Math.Abs(suppliedFloor-knownFloor)>Tolerance(knownFloor) ||
                    input?.Mode != null && b.Operation is "shoulder" or "slot" or "pocket" && input.Mode != b.Operation)
                    failure = "Supplied geometry conflicts with the recognized milling feature.";
                b = b with
                {
                    Operation = input?.Mode ?? b.Operation,
                    Width = input?.WidthMm ?? b.Width,
                    WidthSource = input?.WidthMm.HasValue == true ? "user" : b.WidthSource,
                    Depth = input?.DepthMm ?? b.Depth,
                    InnerRadius = input?.InnerRadiusMm ?? b.InnerRadius,
                    NoInsideCorner = input?.NoInsideCorner ?? b.NoInsideCorner,
                    BottomRadius = input?.BottomRadiusMm ?? b.BottomRadius,
                    BottomRadiusSource = input?.BottomRadiusMm.HasValue==true ? "user" : b.BottomRadiusSource,
                    PassDepth = input?.PassDepthMm ?? b.PassDepth
                };
                if (b.Operation is not ("slot" or "shoulder" or "pocket")) issues.Add("operation");
                // a ball or toroidal cutter leaves a floor radius that a square end mill would lose without a word
                if (op.Review.Status == "unsupportedTool")
                    failure ??= "The assigned cutter is not a square end mill (ball or corner radius); it is not replaced by one automatically.";
                if (b.Operation=="pocket" && b.BottomRadius==null) issues.Add("bottomRadius");
                if (b.Width == null) issues.Add("width");
                if (b.InnerRadius == null && b.NoInsideCorner != true) issues.Add("innerRadiusOrNoCorner");
            }
            else failure ??= "Automatic project extraction is unavailable for this cycle. Use an explicit geometry request.";
            if (b.Depth == null) issues.Add("depth");
            if (input != null && (input.BreakthroughMm is < 0 ||
                input.BreakthroughMm is >0 && b.Bottom != "through" ||
                input.WidthMm is <= 0 || input.DepthMm is <= 0 || input.InnerRadiusMm is < 0 ||
                input.InnerRadiusMm != null && input.NoInsideCorner == true ||
                holes != null && (input.InnerRadiusMm != null || input.NoInsideCorner == true) ||
                input.BottomRadiusMm is double fr && (fr<0 || b.Operation!="pocket") ||
                input.PassDepthMm is double ap && (ap<=0 || ap>b.Depth + Tolerance(b.Depth) || b.Operation!="pocket") ||
                input.Mode != null && !(holes != null ? input.Mode is "through" or "tip" or "cylinder" : input.Mode is "slot" or "shoulder" or "pocket")))
                failure = "Invalid geometry override.";
            if(common!=null && common.TryGetValue(scope,out var shared))
                b=b with { Material=string.IsNullOrWhiteSpace(b.Material)?shared.Material:b.Material,
                    Spindle=string.IsNullOrWhiteSpace(b.Spindle)?shared.Spindle:b.Spindle };
            var row = new PlanRow(new(op.OperationId, b, scope)) { Error = failure,
                DiameterNote = b.Diameter == null ? holes?.Select(h => h.DiameterNote).FirstOrDefault(n => n != null) : null };
            rows.Add(row);
            row.Questions.AddRange(issues);
            if (failure != null || issues.Count > 0 || b.Operation=="pocket") continue;
            var magazine = input?.Magazine ?? op.AssignedTool?.Magazine;
            if (string.IsNullOrWhiteSpace(magazine))
            {
                // an operation with no tool yet names no magazine: one magazine needs no question, several do
                var magazines = audit.ProjectInventory.Where(t => t.Source == "machineMagazine" && !string.IsNullOrWhiteSpace(t.Magazine))
                    .Select(t => t.Magazine).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (magazines.Count == 1) magazine = magazines[0];
                else if (magazines.Count > 1) row.Questions.Add("magazine");
            }
            // Each hole counts with what its own levels leave open, as in the audit. A job without holes has the supplied sizes alone.
            var job = holes?.DefaultIfEmpty(new(null, null, null, false, 0)).Select(h => new HoleReading(b.Diameter,
                (input?.DepthMm ?? h.DepthMm) + (b.Breakthrough ?? 0), b.Bottom) { DepthSlackMm = h.DepthSlackMm }).ToArray();
            // as the search lists them: a drill of the hole's own diameter before the ones its makers rounded to it
            foreach (var tool in audit.ProjectInventory.OrderBy(t =>
                t.DiameterMm is double own && b.Diameter is double hole && Math.Abs(own - hole) > Tolerance(hole)))
            {
                if (string.IsNullOrWhiteSpace(tool.Identity) || tool.Source == "machineMagazine" &&
                    (string.IsNullOrWhiteSpace(magazine) || !string.Equals(magazine, tool.Magazine, StringComparison.OrdinalIgnoreCase))) continue;
                var fit = job == null ? ProjectToolAudit.Mill(b, tool) : ProjectToolAudit.Drill(job, tool);
                if (fit.Status != "fitsGeometry" || fit.RequiredReachMm is not { } needed) continue;
                var key = new PlanCandidate(tool.Source, tool.Id, tool.Identity, null, null, null, tool.Magazine, tool.Position);
                row.Hits.Add(new(key, tool.Name, tool.ReachMm, needed, "Verified job diameter/clearance and working reach.",
                    op.AssignedTool?.Id == tool.Id && op.AssignedTool.Source == tool.Source));
            }
        }
        return rows;
    }

    internal static string Result(AuditReport audit, IReadOnlyList<PlanRow> rows, bool includeCatalogue = false)
    {
        var plan = SharedToolPlan.Select(rows);
        var changes = rows.Where(r => r.Selected is { AlreadyAssigned: false, Key.Source: "machineMagazine" or "projectToolList" })
            .Select(r => new
            {
                r.Step.OperationId,
                toolId = r.Selected!.Key.ToolId,
                r.Selected.Key.Identity,
                r.Selected.Key.Source,
                mode = r.Step.Geometry.Bottom ?? r.Step.Geometry.Operation,
                widthMm = r.Step.Geometry.Diameter ?? r.Step.Geometry.Width,
                depthMm = r.Step.Geometry.Depth,
                breakthroughMm = r.Step.Geometry.Breakthrough ?? 0,
                innerRadiusMm = r.Step.Geometry.InnerRadius,
                noInsideCorner = r.Step.Geometry.NoInsideCorner ?? false
            });
        return JsonSerializer.Serialize(new
        {
            audit.ProjectPath,
            recognizedHoleGeometry=audit.Operations.Where(op=>op.RecognizedHoles?.Length>0)
                .Select(op=>new {op.OperationId,features=op.RecognizedHoles}),
            audit.ProcessId,
            audit.OperationUnits,
            audit.UnitsSource,
            includeCatalogue,
            plan,
            kitMillNote = rows.Any(r => r.Step.Geometry.Operation != "drilling" && r.Selected?.Key.Source == "machineMagazine")
                ? InstalledToolType.CheckSquare : null,
            installationRequired = rows.Where(r => r.Selected?.Key.Source is "catalogue" or "warehouseAssembly")
                .Select(r => new { r.Step.OperationId, componentId = r.Selected!.Key.ToolId, r.Selected.Key.AssemblyId,
                    r.Selected.Key.LibraryId, r.Selected.Key.InsertId, next = "Install the chosen tool or assembly and replan using its actual project identity." }),
            questions = rows.Where(r=>r.Error==null).SelectMany(r=>r.Questions
                .Select(field=>(r.Step.OperationId,r.Step.Machine,field,required:true))
                .Concat(includeCatalogue && string.IsNullOrWhiteSpace(r.Step.Geometry.Material)?
                    [(r.Step.OperationId,r.Step.Machine,"materialForCuttingData",false)]:[])
                .Concat(includeCatalogue && string.IsNullOrWhiteSpace(r.Step.Geometry.Spindle)?
                    [(r.Step.OperationId,r.Step.Machine,"spindleForHolderCheck",false)]:[]))
                .GroupBy(q=>(q.Machine,q.field,q.required))
                .Select(g=>new {machineOrSetup=g.Key.Machine,g.Key.field,g.Key.required,operations=g.Select(q=>q.OperationId).Distinct()}),
            previewInput = new { audit.ProjectPath, audit.ProcessId, audit.OperationUnits, changes }
        }, AuditOutput.Json);
    }
}

[SupportedOSPlatform("windows")]
public sealed partial class LocalEncyTools
{
    [McpServerTool(Name = "plan_project_tools", ReadOnly = true), Description(
        "Plan a common set of installed tools for the open project in operation order without changing the project. Use audit_project_tools to obtain IDs. " +
        "Optionally supply missing drilling or milling dimensions by operation ID (mm); mode tip/cylinder/through or slot/shoulder. " +
        "Only tools from the known or specified magazine are considered for magazine projects. " +
        "includeCatalogue adds matching personal assemblies and catalogue alternatives after sign-in. previewInput contains only installed replacements for preview_project_tool_changes.")]
    public async Task<string> PlanProjectTools(string operationUnits = "auto", int? processId = null, ProjectPlanGeometry[]? geometry = null,
        bool includeCatalogue = false, int pagesPerOperation = 1, ProjectSetupAnswer[]? setupAnswers = null)
    {
        if (pagesPerOperation is < 1 or > 10) return "ERROR: pagesPerOperation must be 1 to 10.";
        if (operationUnits is not ("auto" or "metric" or "imperial")) return "ERROR: specify auto, metric or imperial.";
        var raw = await Run("planning-audit", processId, [operationUnits]);
        if (raw.StartsWith("ERROR", StringComparison.Ordinal)) return raw;
        var audit = JsonSerializer.Deserialize<AuditReport>(raw, AuditOutput.Json)!;
        geometry ??= [];
        if (geometry.Any(o => o == null || !audit.Operations.Any(r => string.Equals(r.OperationId, o.OperationId, StringComparison.OrdinalIgnoreCase))) ||
            geometry.DistinctBy(o => o.OperationId, StringComparer.OrdinalIgnoreCase).Count() != geometry.Length)
            return "ERROR: each override must identify one distinct operation in the current project.";
        var answers=!string.IsNullOrWhiteSpace(audit.ProjectPath) && Path.IsPathFullyQualified(audit.ProjectPath)
            ? OperationAnswerStore.For(audit).Read(audit) : new Dictionary<string,ProjectPlanGeometry>(StringComparer.OrdinalIgnoreCase);
        foreach(var supplied in geometry) {
            answers.TryGetValue(supplied.OperationId,out var previous);
            answers[supplied.OperationId]=OperationAnswerStore.Merge(previous,supplied);
        }
        setupAnswers??=[];
        var scopes=audit.Operations.Select(op=>op.Machine??op.Setup??op.OperationId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(setupAnswers.Any(s=>s==null || !scopes.Contains(s.MachineOrSetup)) ||
            setupAnswers.DistinctBy(s=>s.MachineOrSetup,StringComparer.OrdinalIgnoreCase).Count()!=setupAnswers.Length)
            return "ERROR: each shared answer must name a distinct machineOrSetup from the project plan.";
        var rows = ProjectToolPlan.Rows(audit, answers,setupAnswers.ToDictionary(s=>s.MachineOrSetup,StringComparer.OrdinalIgnoreCase));
        foreach(var row in rows.Where(r=>r.Step.Geometry.WidthSource=="user" &&
                geometry.All(g=>!string.Equals(g.OperationId,r.Step.OperationId,StringComparison.OrdinalIgnoreCase)||g.WidthMm==null)))
            row.RememberedWidth=true;
        if (!includeCatalogue) return ProjectToolPlan.Result(audit, rows);
        return await Replies.WithToken(tokens, async token =>
        {
            await SharedToolPlan.AddCatalogue(rows.Where(r => r.Questions.Count == 0).ToList(), api, token, pagesPerOperation);
            return ProjectToolPlan.Result(audit, rows, true);
        });
    }
}
