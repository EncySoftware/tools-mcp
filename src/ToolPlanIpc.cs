using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToolsMcp;

internal static partial class EncyIpc
{
    private static bool SameProjectPath(string? first,string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        Path.IsPathFullyQualified(first) && Path.IsPathFullyQualified(second) &&
        string.Equals(Path.GetFullPath(first),Path.GetFullPath(second),StringComparison.OrdinalIgnoreCase);

    private static ToolBinding Binding(Installed t) => new(t.ID,t.Identity,t.Node?"machineMagazine":"projectToolList",
        t.Caption,t.Type,t.Magazine,t.Position,PositiveMm(t.DiameterMm),t.ReachVerified ? PositiveMm(t.ReachMm) : null,
        InstalledDrillPoint.ValidAngle(t.Angle)?t.Angle:null,t.Adapters);

    private static string? GeometryConflict(ProjectToolChange c, OperationSnapshot s, ToolBinding target) =>
        s.Error != null ? "Could not verify the operation geometry: " + s.Error : GeometryConflict(c, s.Mill, s.Holes, target);

    internal static string? GeometryConflict(ProjectToolChange c, OperationBrief? milling, IReadOnlyList<HoleReading>? holes, ToolBinding target)
    {
        static double Tolerance(double? mm) => ProjectToolAudit.ToleranceMm(mm);
        bool mill = c.Mode is "slot" or "shoulder";
        if (mill && milling == null || !mill && holes == null) return "The selected tool type does not suit this cycle.";
        if (mill) {
            var b = milling!;
            if (b.Operation == "shoulder" && c.Mode != b.Operation || c.DepthMm + Tolerance(b.Depth) < b.Depth ||
                c.WidthMm > b.Width + Tolerance(b.Width) ||
                b.InnerRadius is double radius && (c.NoInsideCorner || c.InnerRadiusMm > radius + Tolerance(radius)))
                return "The requested milling clearance or depth conflicts with recognized project geometry.";
        } else {
            foreach (var h in holes!) {
                if (h.DiameterMm is double d && Math.Abs(d-c.WidthMm) > Tolerance(d) ||
                    h.DepthMm > c.DepthMm + Tolerance(h.DepthMm) + h.DepthSlackMm || h.Bottom is ("through" or "tip" or "cylinder") && h.Bottom != c.Mode ||
                    h.Bottom == "blind" && c.Mode == "through")
                    return "The requested drill geometry conflicts with one or more assigned holes.";
            }
        }
        if (target.DiameterMm is not double dia || target.ReachMm is not double reach) return "The tool geometry is unverified.";
        if (mill && (!InstalledToolType.IsSquareEndMill(target.Type) ||
            dia > c.WidthMm + Tolerance(dia) || dia > 2*c.InnerRadiusMm + Tolerance(dia)))
            return "The installed end mill does not meet the milling geometry.";
        if (!mill && (!InstalledToolType.IsStandardDrill(target.Type) || !InstalledDrillPoint.IsHoleSize(dia, c.WidthMm)))
            return "The installed drill has the wrong type or diameter.";
        double? required = mill || c.Mode == "tip" ? c.DepthMm :
            InstalledDrillPoint.RequiredDepth(dia,c.DepthMm,c.BreakthroughMm,target.PointAngle);
        if (required == null) return "Missing installed drill point angle.";
        double slack = mill ? 0 : holes!.MaxBy(h => (h.DepthMm, -h.DepthSlackMm))?.DepthSlackMm ?? 0;
        return reach + Tolerance(required) + slack < required ? "Insufficient working reach." : null;
    }

    private sealed record NativePlanReport(string Status,int ProcessId,string ProjectPath,string? PreviewId,
        List<ToolChangeRow> Rows,List<ChangeOutcome>? Outcomes)
    {
        /// <summary>What ENCY changes besides the tool, said in the preview so the operator is not surprised after.</summary>
        public string? SideEffects => ProjectToolChangePlan.SideEffects(Rows);
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Detail { get; init; }

        /// <summary>Said once where a change puts a mill of the machine kit into a milling operation.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? KitMillNote => Rows.Any(r => r.Problem == null && InstalledToolType.IsKitMill(r.Change.Mode, r.After?.Source))
            ? InstalledToolType.CheckSquare : null;

        /// <summary>Said once for all operations that have lost their speeds.</summary>
        internal NativePlanReport WithAdvice() => Rows.Zip(Outcomes ?? []).Any(r => r.First.Speeds != null && r.Second.Status is "applied" or "appliedWithWarning")
            ? this with { Detail = OperationSpeeds.HowToSet } : this;
    }

    internal static int ToolPlanCommand(Handle app,Handle project,AssemblyLoadContext runtime,int pid,string path,string command,WorkerDesk desk)
    {
        if (command is not ("preview" or "apply")) throw new ArgumentException("Unknown plan action.");
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException(ApprovedWrites.Unsaved);
        string input = command == "apply" ? desk.In.ReadLine() ?? "" : desk.In.ReadToEnd();
        var request=JsonSerializer.Deserialize<ToolPlanRequest>(input,AuditOutput.Json)
            ?? throw new ArgumentException("Missing plan.");
        var report=RunToolPlan(app,project,runtime,pid,path,"preview",request);
        if (command == "apply")
        {
            if (!request.Confirmed || report.Status != "ready" || report.PreviewId != request.PreviewId)
                report=report with {Status=request.Confirmed ? "stalePreview" : "confirmationRequired",
                    Outcomes=ProjectToolChangePlan.NotApplied(request)};
            else
            {
                string first = request.Changes[0].OperationId;
                string? own = OwnUnits(project,first); // ENCY has the same units for all operations
                if (OtherUnits(request.OperationUnits,own) is { } refusal)
                    throw new InvalidOperationException(refusal+" Preview the changes again with them.");
                // Each operation is asked all the same, before its speeds are read: with its answer ENCY puts back what the operation works with.
                // A change that was cut short leaves others there.
                var unread = report.Rows.Select(r => WithSpeeds(r,() => {
                    string id = r.Change.OperationId;
                    if (id != first) OwnUnits(project,id);
                    return Speeds(project.Object("GetTechnologist").Object("GetOperationById",id).Object("get_XMLProp"),own);
                })).Where(r => r.Problem != null).ToList();
                if (unread.Count > 0)
                {
                    // The server passes 300 characters on: the reason goes first, and of many operations two are named.
                    string named = string.Join(", ",unread.Take(2).Select(r => $"{r.OperationName} [{r.Change.OperationId}]"));
                    if (unread.Count > 2) named += $" and {unread.Count-2} more";
                    throw new InvalidOperationException($"{unread[0].Problem} {(unread.Count == 1 ? "Operation" : "Operations")}: {named}.");
                }
                // This preview has released its ENCY mutex. No owner HWND, setter or write lock exists during the wait.
                var rows = report.Rows.Select(r => ProjectToolChangePlan.Planned(r,
                    desk.Words.ToolChange(r.OperationName,r.Change.OperationId,r.Before,r.After))).ToList();
                var shown = report;
                // The units can have been changed while the window was open, and every size of the plan rests on them.
                NativePlanReport? Moved() {
                    string? now = OwnUnits(project,first);
                    string? why = own != null && now == null ? ApprovedWrites.UnitsNotSaid : OtherUnits(request.OperationUnits,now);
                    return why == null ? null : shown with {Status="stalePreview", Detail="Nothing was written. Preview the changes again.",
                        Outcomes=rows.Select((r,i) => r.Outcome(i == 0 ? "stale" : "skipped", i == 0 ? why : null)).ToList()};
                }
                report = Approved(desk,pid,path,rows,desk.Words.SideEffects(report.Rows.Select(r => r.After?.Source),
                    report.Rows.Any(r => InstalledToolType.IsKitMill(r.Change.Mode, r.After?.Source))),own==null ? request.OperationUnits : null) is { } ended
                    ? RunToolPlan(app,project,runtime,pid,path,"apply",request,approvedPreview:report.PreviewId,report:desk.Report,ended:ended,speeds:xml => Speeds(xml,own),refused:Moved).WithAdvice()
                    : report with {Status="declined", Outcomes=rows.Select(r => r.Outcome("notApplied")).ToList(), Detail=ApprovedWrites.Declined};
            }
        }
        desk.Out.WriteLine(JsonSerializer.Serialize(report,AuditOutput.Json));
        return 0;
    }

    /// <summary>
    /// Adds the speeds that a tool of the project's list overwrites. Nobody can read them there afterwards, so a change whose old speeds
    /// cannot be read is not made. An operation that has the tool already loses nothing.
    /// </summary>
    private static ToolChangeRow WithSpeeds(ToolChangeRow row,Func<OperationSpeeds> read)
    {
        if (row.After?.Source != "projectToolList") return row; // a machine kit leaves them alone
        try { return row with { Speeds = read() }; }
        catch (Exception e) when (ReadError(e)) {
            return row.Problem != null || ProjectToolChangePlan.Digest(row.Before) == ProjectToolChangePlan.Digest(row.After) ? row
                : row with { Problem = $"Could not read the speed, feed and coolant that the change overwrites ({e.GetBaseException().Message})." };
        }
    }

    /// <param name="speeds">Reads the speeds of an operation, where the reply is to name them.</param>
    /// <param name="refused">Asked under the lock, before anything is read or written: the reply where nothing is to be done.</param>
    private static NativePlanReport RunToolPlan(Handle app,Handle project,AssemblyLoadContext runtime,int pid,string path,
        string command,ToolPlanRequest request,bool isolatedCopy=false,string? approvedPreview=null,
        Action<ChangeOutcome>? report=null,Func<bool>? ended=null,Func<Handle,OperationSpeeds>? speeds=null,
        Func<NativePlanReport?>? refused=null)
    {
        if (ProjectToolChangePlan.Validate(request) is string invalid) throw new ArgumentException(invalid);
        using (new SoleWriter(pid)) {
            CheckProject();
            if (refused?.Invoke() is { } instead) return instead;
            var tech=project.Object("GetTechnologist");
            var assemblyType = project.Type.GetMethod("get_MachineTools") == null ? null :
                runtime.LoadFromAssemblyName(new AssemblyName("CAMIPC.ToolAssemblies")).GetType("CAMIPC.ToolAssemblies.ICamIpcTechOperationWithToolAssembly");
            double scale=request.OperationUnits=="metric"?1:25.4;
            bool NeedsAngle(double d) => request.Changes.Any(c=>c.Mode is ("through" or "cylinder") && InstalledDrillPoint.IsHoleSize(d,c.WidthMm));
            var inventory=Inventory(project,scale,NeedsAngle,includeIncomplete:true);
            Handle Operation(string id) {
                var op=tech.Object("GetOperationById",id);
                if (!Guid.TryParse(op.Text("GetId"),out var actual) || actual!=Guid.Parse(id))
                    throw new InvalidOperationException("Operation is no longer present.");
                return op;
            }
            ToolChangeRow Read(ProjectToolChange c, List<Installed> tools) {
                CheckProject();
                try {
                    var op=Operation(c.OperationId);
                    var s=Snapshot(op,project,runtime,scale,null,assemblyType,strictAssignments:true);
                    string? beforeId=s.NodeId??s.LegacyId;
                    var current=tools.FirstOrDefault(t=>t.ID==beforeId && t.Node==(s.NodeId!=null));
                    var before=current==null?null:Binding(current);
                    var matches=tools.Where(t=>t.ID==c.ToolId && t.Identity==c.Identity &&
                        (c.Source==null || t.Node==(c.Source=="machineMagazine"))).ToArray();
                    var after=matches.Length==1?Binding(matches[0]):null;
                    string? problem = !string.IsNullOrWhiteSpace(beforeId) && (before==null || string.IsNullOrWhiteSpace(before.Identity))
                        ? "Original tool identity could not be verified." : after==null
                        ? "Replacement tool identity is missing or ambiguous." : GeometryConflict(c,s,after);
                    var row=new ToolChangeRow(c,s.Name,ProjectToolChangePlan.Digest(s),before,after,problem);
                    return speeds==null ? row : WithSpeeds(row,() => speeds(op.Object("get_XMLProp")));
                } catch(Exception e) when (ReadError(e)) {
                    return new(c,"","",null,null,e.GetBaseException().Message);
                }
            }
            var rows=request.Changes.Select(c=>Read(c,inventory)).ToList();
            if (command=="preview") {
                bool ready=rows.All(r=>r.Problem==null);
                return new(ready?"ready":"needsReview",pid,path,ready?ProjectToolChangePlan.Fingerprint(pid,request,rows):null,rows,null);
            } else {
                var result=ProjectToolChangePlan.Apply(request,pid,rows,
                    c=>Read(c,Inventory(project,scale,NeedsAngle,includeIncomplete:true)), row=>{
                        CheckProject();
                        var after=row.After!;
                        var op=Operation(row.Change.OperationId);
                        SetInstalled(project,runtime,op,row.Change.OperationId,after.Id,after.Source=="machineMagazine");
                    }, report,
                    approve: isolatedCopy ? null : () => LiveProjectChangeTools.Enabled && approvedPreview != null && approvedPreview == request.PreviewId, ended,
                    atRest: () => AtRest(app));
                return new(result.Status,pid,path,request.PreviewId,rows,
                    result.Outcomes.Count == 0 ? ProjectToolChangePlan.NotApplied(request) : result.Outcomes);
            }
        }

        void CheckProject() {
            bool onSource = SameProjectPath(path,request.ProjectPath);
            bool correctTarget = isolatedCopy ? !onSource : onSource;
            if (!correctTarget || !SameProjectPath(app.Object("GetActiveProject").Text("GetFilePath"),path))
                throw new InvalidOperationException("Active project changed.");
        }
    }
}
