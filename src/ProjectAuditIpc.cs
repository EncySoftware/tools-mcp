using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ToolsMcp;

internal static partial class EncyIpc
{
    /// <summary>
    /// What ENCY starts a hole with: 10 in its template, of which it makes 0.4 (10 / 25) where it works in inches. A change of
    /// the project's units scales both: 10 mm becomes 0.3937 in, and 0.4 in becomes 10.16 mm.
    /// </summary>
    private static bool IsEncyDefault(double raw, double mm) =>
        new[] { raw - 10, mm - 10, mm - 10.16 }.Any(off => Math.Abs(off) < 1e-5);

    private static List<HoleReading> ReadHoles(Handle op, Handle project, AssemblyLoadContext runtime, double scale)
    {
        var job = op.Object("get_ModelFormerJobAssignment");
        var holeType = runtime.LoadFromAssemblyName(new AssemblyName("CAMIPC.ModelFormerTypes"))
            .GetType("CAMIPC.ModelFormerTypes.ICamIpcHoleModelItem", true)!;
        var holes = new List<HoleReading>();
        // the holes whose diameter may be only ENCY's own, and whether the model shows a hole of that size alone there
        var started = new List<(int Hole, double Raw, double Mm, bool Shown)>();
        for (int i = 0, count = job.Count("get_Count"); i < count; i++)
        {
            var item = job.Object("get_Item", i);
            var recognized=new List<RecognizedHole>();
            if (!holeType.IsInstanceOfType(item.Value)) {
                // A face assigned to an FBM drilling operation need not expose the hole model-item interface.
                // Keep model stages alongside the unresolved assignment rather than assuming its machining depth.
                FeatureGeometry(project,runtime,item.Text("get_Caption"),double.NaN,scale,false,recognized);
                holes.Add(new(null,null,null,true,recognized.Count>0?recognized:null));
                continue;
            }
            var hole = new Handle(item.Value, holeType);
            double Mm(string key) => SevenDigits.Metric(Convert.ToDouble(hole.Call(key, []).Value), scale);
            double d = Mm("get_Diameter"), topLevel = Mm("get_TopLevel"), bottomLevel = Mm("get_BottomLevel");
            bool levelsKnown = hole.Call("get_TopLevelMode", []).Value?.ToString() != "htlmDefault" &&
                hole.Call("get_BottomLevelMode", []).Value?.ToString() != "hblmDefault";
            var sizes = new List<double>();
            var shape = FeatureGeometry(project, runtime, item.Text("get_Caption"), d, scale, false,recognized,sizes);
            double raw = Convert.ToDouble(hole.Call("get_Diameter", []).Value);
            if (IsEncyDefault(raw, d)) {
                // ENCY does not tell on which step of a hole the operation works: a step of another diameter leaves this one
                // unproven, and the floor read with it
                bool alone = sizes.All(size => HoleSelections.SameDiameter(size, d));
                if (!alone) shape = null;
                started.Add((holes.Count, raw, d, alone && sizes.Count > 0));
            }
            string? bottom = shape?.Kind;
            if (bottom == "blind") bottom = hole.Call("get_DrillTipCompensation", []).Value?.ToString() switch {
                "hdtNone" => "tip", "hdtToolTip" => "cylinder", _ => "blind"
            };
            double? depth = levelsKnown ? PositiveMm(SevenDigits.Distance(topLevel, bottomLevel)) : null;
            holes.Add(new(PositiveMm(d), depth, bottom, Recognized:recognized.Count>0?recognized:null) {
                DepthSlackMm = depth == null ? 0 : SevenDigits.Slack(topLevel) + SevenDigits.Slack(bottomLevel) });
        }
        // drilling takes its size from the tool, so a hole taken from a face or a point keeps the diameter ENCY started it with:
        // such a size counts only where the model shows a hole of it, with no step of another, in every place that has it
        foreach (var (index, raw, mm, _) in started)
            if (started.Any(other => !other.Shown && HoleSelections.SameDiameter(other.Mm, mm)))
                holes[index] = holes[index] with { DiameterMm = null, DiameterNote =
                    $"ENCY has {raw.ToString("0.####", CultureInfo.InvariantCulture)} {(scale == 1 ? "mm" : "in")} here, which may be only its default" };
        // places of one hole give one number, the first one's: they are not two sizes to ask about or to plan for
        var diameters = new List<double>();
        for (int i = 0; i < holes.Count; i++)
        {
            if (holes[i].DiameterMm is not double mm) continue;
            int first = diameters.FindIndex(other => HoleSelections.SameDiameter(other, mm));
            if (first < 0) diameters.Add(mm);
            else holes[i] = holes[i] with { DiameterMm = diameters[first] };
        }
        return holes;
    }

    private sealed record MillGeometry(List<Shape?> Features, double? AvailableWidthMm, string? WidthSource)
    {
        // A single form-matched pass needs the same known floor radius on every assigned pocket.
        public double? BottomRadiusMm => Features.Count>0 && Features.All(s=>s?.Kind=="pocket" && s.BottomRadius.HasValue) &&
            Features.Select(s=>s!.BottomRadius).Distinct().Count()==1 ? Features[0]!.BottomRadius : null;
    }

    private static MillGeometry ReadMillGeometry(Handle op, Handle project, AssemblyLoadContext runtime, double scale)
    {
        var job = op.Object("get_ModelFormerJobAssignment");
        var features = new List<Shape?>();
        OpeningWidth? width = null;
        for (int i = 0, count = job.Count("get_Count"); i < count; i++) {
            var item = job.Object("get_Item", i);
            features.Add(FeatureGeometry(project,runtime,item.Text("get_Caption"),0,scale,true));
            // A second assigned item may be an island, an exclusion or another pocket.
            if (count == 1) width = ReadOpeningWidth(op,project,item,runtime,scale);
        }
        return new(features, width?.WidthMm, width?.Source);
    }

    private static double? PositiveMm(double value) => double.IsFinite(value) && value > 0 ? value : null;

    private sealed record OperationSnapshot(string Id, string Name, string Type, string? Machine, string? Setup,
        string? Material, string? NodeId, string? LegacyId, List<HoleReading>? Holes, OperationBrief? Mill, string? Error);

    private static bool ReadError(Exception e) =>
        e is TargetInvocationException or COMException or NotSupportedException or InvalidOperationException;

    private static T? Optional<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception e) when (ReadError(e)) { return null; }
    }

    private static Type? OperationAssemblyType(Handle project, AssemblyLoadContext runtime) =>
        project.Type.GetMethod("get_MachineTools") == null ? null :
            runtime.LoadFromAssemblyName(new AssemblyName("CAMIPC.ToolAssemblies"))
                .GetType("CAMIPC.ToolAssemblies.ICamIpcTechOperationWithToolAssembly");

    private static (string? NodeId,string? LegacyId) Assignment(Handle op,Handle xml,Type? assemblyType,bool strict=false)
    {
        string? Node() {
            if (assemblyType?.IsInstanceOfType(op.Value)!=true) return null;
            int n=new Handle(op.Value,assemblyType).Count("get_ToolNodeID");
            return n<0?null:n.ToString(CultureInfo.InvariantCulture);
        }
        string? Legacy() {
            var array=xml.Object("GetArray","ToolSection.Tools");
            return array.Count("get_TopItem")<0?null:array.Object("get_Itm",0).Text("GetCalculatedString","ToolID");
        }
        var node = strict ? Node() : Optional(Node);
        return (node, node!=null ? null : strict ? Legacy() : Optional(Legacy));
    }

    private static OperationSnapshot Snapshot(Handle op, Handle project, AssemblyLoadContext runtime, double scale,
        string? setup, Type? assemblyType, bool strictAssignments=false)
    {
        string id = op.Text("GetId"), name = op.Text("GetName");
        var xml = op.Object("get_XMLProp");
        string type = xml.Text("get_Name");
        string? machine = Optional(() => op.Object("get_Machine").Text("get_MachineCaption"));
        var (nodeId,legacyId)=Assignment(op,xml,assemblyType,strictAssignments);
        const string mat = "ConditionsSection.Workpiece.Material";
        string? material = Optional(() => xml.Count("get_PropExists", mat) != 0 ? xml.Text("GetString", mat) : null);
        var snapshot = new OperationSnapshot(id,name,type,machine,setup,material,nodeId,legacyId,null,null,null);
        try {
            if (SuitableCycle(xml,true)) {
                var geometry = ReadMillGeometry(op,project,runtime,scale);
                var context = new JsonObject { ["features"] = JsonSerializer.SerializeToNode(geometry.Features),
                    ["availableWidthMm"] = geometry.AvailableWidthMm, ["widthSource"] = geometry.WidthSource,
                    ["bottomRadiusMm"]=geometry.BottomRadiusMm,["bottomRadiusSource"]=geometry.BottomRadiusMm.HasValue?"recognizedPocketFeature":null };
                return snapshot with { Mill = OperationBrief.FromContext(context,null,null,null,0,null,null,material ?? "",null,0,20) };
            }
            return SuitableCycle(xml,false) ? snapshot with { Holes = ReadHoles(op,project,runtime,scale) } : snapshot;
        } catch (Exception e) when (ReadError(e)) {
            return snapshot with { Error = e.GetBaseException().Message };
        }
    }

    internal static AuditReport Audit(Handle project, AssemblyLoadContext runtime, string path, int pid, string units, bool forPlanning = false)
    {
        if (units is not ("auto" or "metric" or "imperial")) throw new ArgumentException("Specify auto, metric or imperial.");
        string? verified = units=="auto" ? null : units;
        var tech = project.Object("GetTechnologist");
        var enumType = tech.Type.GetMethod("GetOperations")!.GetParameters()[0].ParameterType;
        var iter = tech.Object("GetOperations", Enum.ToObject(enumType, 0));
        var assemblyType = OperationAssemblyType(project, runtime);

        var operations = new List<OperationSnapshot>();
        // a node with operations under it is a container and has no tool of its own, a part copy as much as a group
        OperationTree.Walk(() => iter.Count("MoveToChild") != 0, () => iter.Count("MoveToSibling") != 0,
            () => iter.Count("MoveToParent") != 0, setup => {
                var op = iter.Object("Current");
                bool group = op.Object("get_XMLProp").Text("get_Name").EndsWith("Group",StringComparison.OrdinalIgnoreCase);
                if(units=="auto" && !group){
                    var current=ResolveOperationUnits(tech,op,"auto",verifySelection:false);
                    if(verified!=null && current!=verified)throw new InvalidOperationException("Operations use different measurement systems. Inspect them individually.");
                    verified=current;
                }
                return (Snapshot: Snapshot(op, project, runtime, verified=="imperial"?25.4:1, setup, assemblyType), Group: group);
            },
            (node, setup) => node.Snapshot.Type == "TSTStageOpGroup" ? node.Snapshot.Name : setup,
            (node, parent) => { if (!node.Group && !parent) operations.Add(node.Snapshot); });

        if(verified==null)throw new InvalidOperationException("No operation declares units for the project inventory. Specify metric or imperial.");
        double scale=verified=="imperial"?25.4:1;
        var drillingDiameters = operations.Where(s => s.Holes != null).SelectMany(s => s.Holes!)
            .Where(h => h.Bottom is "through" or "cylinder" && h.DiameterMm.HasValue).Select(h => h.DiameterMm!.Value).Distinct().ToArray();
        bool NeedsDrillAngle(double d) => forPlanning || drillingDiameters.Any(required => InstalledDrillPoint.IsHoleSize(d, required));
        var inventory = Inventory(project,scale,NeedsDrillAngle,includeIncomplete:true);
        AuditCutter Describe(Installed t) => new(t.ID,t.Caption,t.Type,PositiveMm(t.DiameterMm),
            t.ReachVerified ? PositiveMm(t.ReachMm) : null,InstalledDrillPoint.ValidAngle(t.Angle) ? t.Angle : null,
            t.Magazine,t.Position,t.Node ? "machineMagazine" : "projectToolList",t.Adapters,
            !InstalledToolType.IsStandardDrill(t.Type) ? null : InstalledDrillPoint.ValidAngle(t.Angle) ? "known" :
                t.Node && !NeedsDrillAngle(t.DiameterMm) ? "notRead" : "unavailable", t.Identity, t.MagazineCaption);
        var rows = new List<ProjectAuditRow>();
        foreach (var s in operations) {
            var tool = AssignedTool(inventory, s.NodeId, s.LegacyId);
            var cutter = tool == null ? null : Describe(tool);
            GeometryReview review;
            if (s.Error != null) review = new("unavailable", ["operationGeometry"], [new("geometryReadFailed")]);
            else if (s.Holes != null) review = ProjectToolAudit.Drill(s.Holes,cutter);
            else if (s.Mill != null) review = ProjectToolAudit.Mill(s.Mill,cutter);
            else review = new("unsupportedOperation", [], []);
            string? assignedId = s.NodeId ?? s.LegacyId;
            if (cutter == null && !string.IsNullOrWhiteSpace(assignedId) && review.Missing.Remove("assignedTool")) {
                review.Missing.Add("assignedToolGeometry");
                review.Reasons.Add(new("assignedIdNotInInventory"));
            }
            var features=s.Holes?.SelectMany(h=>h.Recognized??[]).DistinctBy(h=>(h.AssignedNode,h.FeatureId)).ToArray();
            rows.Add(new(s.Id,s.Name,s.Type,s.Material,assignedId,cutter,review,s.Mill,s.Machine,s.Setup,s.Error,features?.Length>0?features:null));
        }
        var searchable = rows.Where(r => r.Review.Status is "fitsGeometry" or "needsInput" or "mismatch").ToList();
        var noMaterial = searchable.Where(r => string.IsNullOrWhiteSpace(r.Material)).Select(r=>r.OperationId).ToArray();
        var catalogueQuestions = new List<AuditQuestion>();
        if (noMaterial.Length > 0) catalogueQuestions.Add(new("workpieceMaterialForCuttingData",noMaterial));
        if (searchable.Count > 0) catalogueQuestions.Add(new("spindleInterfaceForHolderCheck",searchable.Select(r=>r.OperationId).ToArray()));
        bool? modified=null;
        try { modified=project.Count("GetIsModified")!=0; }
        catch(Exception e) when (ReadError(e)) { }
        return new AuditReport(pid,path,verified,0,rows,inventory.Select(Describe).ToList(),
            ProjectToolAudit.Questions(rows),catalogueQuestions.ToArray(),modified,units=="auto"?"verifiedOperationExports":"caller",Optional(()=>tech.Object("get_CurrentOperation").Text("GetId")));
    }
}
