using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.Loader;
using System.Text.Json;

namespace ToolsMcp;

internal sealed record SimulationRequest(string ProjectPath,string OperationUnits,string[]? OperationIds,
    string? SnapshotPath=null,ProjectToolChange[]? Changes=null,string? PreviewId=null)
{
    internal bool Valid() => !string.IsNullOrWhiteSpace(ProjectPath) && OperationUnits is ("metric" or "imperial") &&
        (OperationIds == null || OperationIds.Length > 0 && OperationIds.All(s=>Guid.TryParse(s,out _))) &&
        (SnapshotPath==null || Path.IsPathFullyQualified(SnapshotPath)) &&
        (Changes==null ? PreviewId==null : !string.IsNullOrWhiteSpace(PreviewId) &&
            ProjectToolChangePlan.Validate(new(ProjectPath,OperationUnits,Changes))==null);
}

internal sealed record SimulationEvidence(bool CachedToolpathCleared,bool CachedSimulationCleared,bool Calculated,bool Simulated,
    bool AssemblyVerified,bool HolderChecks,bool MachineChecks, IReadOnlyList<string> Errors)
{
    public bool? RequiresRecalculation { get; init; }
    public bool SimulationMarksReset { get; init; }
    public bool? RunFinished { get; init; }
    public double? StartMinutes { get; init; }
    private bool Fresh => CachedToolpathCleared && CachedSimulationCleared && AssemblyVerified && HolderChecks && MachineChecks;

    // On the IPC generation with ResetSimulationStatus, GetSimulated confirms ENCY's own collision criterion.
    // On an abstract machine that criterion only requires a holder check.
    public bool CollisionsChecked => Fresh && Calculated && Simulated && SimulationMarksReset
        && RequiresRecalculation == false && RunFinished == true;
    public string Status => Errors.Count>0 ? "errorsDetected" : !Fresh || RequiresRecalculation == true || RunFinished == false ? "unverified"
        : !Calculated || !Simulated ? "incomplete"
        : CollisionsChecked ? "noErrorsReported" : "noErrorsReportedCollisionsUnchecked";
}

internal static partial class EncyIpc
{
    private sealed record SimulationOp(Handle Operation,string Id,string Name,ToolBinding? Tool);

    private static Dictionary<Guid,SimulationOp> SimulationOperations(Handle project,AssemblyLoadContext runtime,double scale)
    {
        var tech=project.Object("GetTechnologist");
        var enumType=tech.Type.GetMethod("GetOperations")!.GetParameters()[0].ParameterType;
        var iter=tech.Object("GetOperations",Enum.ToObject(enumType,0));
        var inventory=Inventory(project,scale,_=>true,includeIncomplete:true);
        var result=new Dictionary<Guid,SimulationOp>();
        Type? assemblyType = project.Type.GetMethod("get_MachineTools")==null ? null :
            runtime.LoadFromAssemblyName(new AssemblyName("CAMIPC.ToolAssemblies")).GetType("CAMIPC.ToolAssemblies.ICamIpcTechOperationWithToolAssembly");
        // the operations that cut: a group or a part copy holds them and reports them as its own
        OperationTree.Walk(()=>iter.Count("MoveToChild")!=0, ()=>iter.Count("MoveToSibling")!=0, ()=>iter.Count("MoveToParent")!=0,
            _=>iter.Object("Current"), (_,setup)=>setup, (op,parent)=>{
                var xml=op.Object("get_XMLProp");
                if (parent || xml.Text("get_Name").EndsWith("Group",StringComparison.OrdinalIgnoreCase)) return;
                string id=op.Text("GetId");
                var assigned=Assignment(op,xml,assemblyType);
                var t=assigned.NodeId!=null ? inventory.FirstOrDefault(t=>t.Node && t.ID==assigned.NodeId) :
                    inventory.FirstOrDefault(t=>!t.Node && t.ID==assigned.LegacyId);
                result.Add(Guid.Parse(id),new(op,id,op.Text("GetName"),t==null?null:Binding(t)));
            });
        return result;
    }

    internal static int AssemblySimulation(Handle helper,Handle app,Handle project,AssemblyLoadContext runtime,string path,
        string installation,WorkerDesk desk,SimulationLimits limits)
    {
        var request=JsonSerializer.Deserialize<SimulationRequest>(desk.In.ReadToEnd(),AuditOutput.Json)
            ?? throw new ArgumentException("Missing simulation request.");
        if (!request.Valid() || !SameProjectPath(request.ProjectPath,path))
            throw new InvalidOperationException("Verify the project, units and operation IDs before simulation.");
        double scale=request.OperationUnits=="metric"?1:25.4;
        var original=SimulationOperations(project,runtime,scale);
        var wanted=request.OperationIds?.Select(Guid.Parse).Distinct().ToArray()??original.Keys.ToArray();
        if(wanted.Length==0 || wanted.Any(id=>!original.ContainsKey(id))) throw new InvalidOperationException("No matching operations in the source project.");
        bool modified=project.Count("GetIsModified")!=0;
        string source=request.SnapshotPath??path;
        if (modified && request.Changes==null && (request.SnapshotPath==null || SameProjectPath(source,path))) {
            desk.Out.WriteLine(JsonSerializer.Serialize(new {status="requiresSnapshot",projectPath=path,
                detail="Unsaved changes: provide a separate saved snapshot, or the exact previewed changes to simulate on the saved baseline."},AuditOutput.Json));
            return 0;
        }
        string extension=Path.GetExtension(source);
        if (!extension.Equals(".stcp",StringComparison.OrdinalIgnoreCase) && !extension.Equals(".stc",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Specify a saved ENCY .stcp or .stc project.");
        if(helper.Type.GetMethod("RunNewConsoleApp")==null)
            throw new NotSupportedException("This ENCY SDK cannot simulate an isolated project copy.");
        int operatorPid=app.Count("get_ProcessId");
        using var settings=new SimulatorSettings(installation);
        var scratch=Directory.CreateTempSubdirectory(SimulationScratch.Prefix);
        try {
            string copy=Path.Combine(scratch.FullName,"snapshot"+extension);
            if(!SameProjectPath(app.Object("GetActiveProject").Text("GetFilePath"),path))
                throw new InvalidOperationException("Active project changed before the simulation.");
            // ExportCurrentProject can write the open project's original file. Only read saved bytes.
            using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var output=new FileStream(copy,FileMode.CreateNew,FileAccess.Write,FileShare.None)) input.CopyTo(output);
            string sha;
            using(var input=File.OpenRead(copy)) sha=Convert.ToHexString(SHA256.HashData(input));
            string reply;
            using (var worker=new ConsoleCopy(helper,operatorPid,limits)) {
                var model=worker.Open(copy);
                var tech=model.Object("GetTechnologist"); var sim=model.Object("get_Simulator");
                settings.PutBack(sim); // what a stopped simulation has left
                var copied=SimulationOperations(model,runtime,scale);
                if (!original.Keys.ToHashSet().SetEquals(copied.Keys))
                    throw new InvalidOperationException("The saved project has a different operation tree. Supply an up-to-date separate snapshot.");
                var plannedIds=request.Changes?.Select(c=>Guid.Parse(c.OperationId)).ToHashSet()??[];
                foreach (var id in original.Keys.Where(id=>!plannedIds.Contains(id)))
                    if (ProjectToolChangePlan.Digest(original[id].Tool)!=ProjectToolChangePlan.Digest(copied[id].Tool))
                        throw new InvalidOperationException("Saved and open tool assignments differ for "+original[id].Name+". Supply a separate saved snapshot.");
                NativePlanReport? plan=null;
                if (request.Changes!=null) {
                    var replay=new ToolPlanRequest(request.ProjectPath,request.OperationUnits,request.Changes,request.PreviewId,true);
                    var preview=RunToolPlan(worker.App,model,runtime,operatorPid,copy,"preview",replay,isolatedCopy:true);
                    if (preview.Status!="ready" || preview.PreviewId!=request.PreviewId)
                        throw new InvalidOperationException("The saved copy is not the previewed baseline. Obtain a new preview or supply a suitable separate snapshot.");
                    foreach (var row in preview.Rows) {
                        var live=original[Guid.Parse(row.Change.OperationId)].Tool;
                        if (!SameSimulationTool(live,row.Before) && !SameSimulationTool(live,row.After))
                            throw new InvalidOperationException("The live assignment no longer matches the preview for "+row.OperationName);
                    }
                    plan=RunToolPlan(worker.App,model,runtime,operatorPid,copy,"apply",replay,isolatedCopy:true);
                    if (plan.Status!="complete") throw new InvalidOperationException("Could not replay the complete plan in the isolated copy: "+plan.Status);
                    copied=SimulationOperations(model,runtime,scale);
                    if(plan.Rows.Any(r=>!SameSimulationTool(copied[Guid.Parse(r.Change.OperationId)].Tool,r.After)))
                        throw new InvalidOperationException("Simulated copy did not confirm every requested tool.");
                }
                tech.Call("ResetAllOperationsToolpath",[]);sim.Call("ResetSimulationResults",[]);
                var cleared=wanted.ToDictionary(id=>id,id=>(Path:copied[id].Operation.Count("GetCalculated")==0,
                                                           Sim:copied[id].Operation.Count("GetSimulated")==0));
                string late=$"Calculating and simulating the copy takes longer than {limits.Work.TotalMinutes:0} minutes. "+
                    "Supply a saved copy with fewer operations, or simulate in ENCY itself.";
                int callLimit=(int)limits.Work.TotalMilliseconds; // ENCY's own, which the waiting here never reaches
                // the calculation can take most of the time and needs none of the operator's settings changed
                worker.Within(limits.Left,()=>tech.Call("CalculateAllOperationsToolpath",[true],callLimit),late);
                settings.Keep(sim);
                try {
                    var run=worker.Within(limits.Left,()=>{
                        var mode=worker.App.Type.GetMethod("SetMainWorkMode")!.GetParameters()[0].ParameterType;
                        worker.App.Call("SetMainWorkMode",[Enum.Parse(mode,"mwmSimulating")]);
                        settings.Set(sim);
                        bool holders=sim.Count("get_CheckHolderCollisions")!=0,machine=sim.Count("get_CheckMachineCollisions")!=0;
                        var hidden = OptionalFlag(sim, "get_CheckHiddenNodesCollisions");
                        // ResetSimulationResults alone may keep marks on toolpath nodes. A fast run skips
                        // already simulated operations. The newer root reset clears the marks on every child.
                        bool reset = ResetSimulationMarks(tech);
                        foreach (var id in wanted)
                            cleared[id] = (cleared[id].Path, copied[id].Operation.Count("GetSimulated") == 0 && (reset || cleared[id].Sim));
                        var events = new SimulationObserver().Run(worker.App, sim,
                            () => sim.Call("FastSimulateAllOperations",[],callLimit));
                        var results = wanted.Select(id=>{
                            var row=copied[id];var op=row.Operation;
                            var errors=new List<string>();
                            foreach(string category in new[]{"Holder","Collision","Rapid","Gouge","Plunge","Travel","Compensation","ToolOverload","TurnDirection"})
                                if(op.Count("GetIs"+category+"Error")!=0) errors.Add(category);
                            if (op.Count("GetIsError")!=0 && errors.Count==0) errors.Add("unspecified");
                            if (events.Samples.Any(p => Guid.TryParse(p.OperationId, out var item) && item == id))
                                errors.Add("CollisionEvent");
                            bool calculated=op.Count("GetCalculated")!=0;
                            bool? stale=OptionalFlag(op, "GetRequiresRecalculation");
                            var evidence=new SimulationEvidence(cleared[id].Path,cleared[id].Sim,calculated,
                                op.Count("GetSimulated")!=0,row.Tool!=null && !string.IsNullOrWhiteSpace(row.Tool.Identity),holders,machine,errors)
                            {
                                RequiresRecalculation=stale, SimulationMarksReset=reset,
                                RunFinished=events.Status is "unavailable" or "registrationFailed" ? null : events.Finished,
                                StartMinutes=calculated && stale != true ? StartMinutes(sim,op) : null
                            };
                            return new {operationId=row.Id,operationName=row.Name,assignedTool=row.Tool,evidence};
                        }).ToList();
                        return (rows:results,events,hidden);
                    },late);
                    var rows=run.rows;
                    string assessment=run.events.CollisionCount>0 || run.events.StopReason=="cssrError"
                        || rows.Any(r=>r.evidence.Status=="errorsDetected") ? "errorsDetected" :
                        run.events.Status is "stoppedEarly" or "incomplete" ? "verificationIncomplete" :
                        rows.All(r=>r.evidence.Status=="noErrorsReported") ? "noErrorsReported" :
                        rows.All(r=>r.evidence.Status=="noErrorsReportedCollisionsUnchecked") ? "noErrorsReportedCollisionsUnchecked" : "verificationIncomplete";
                    reply=JsonSerializer.Serialize(new{status="complete",assessment,
                        collisionCheck="holderChecks and machineChecks are settings. collisionsChecked requires a fresh completed run and ENCY's simulated status. On an abstract machine this may cover only the holder. Fast simulation runs operations separately. No reported errors is not a clearance guarantee.",
                        hiddenNodeChecks=run.hidden, collisionEvents=run.events,
                        projectPath=path,source=request.SnapshotPath!=null?"providedSavedSnapshot":"savedProjectFile",
                        sourcePath=source,sourceFileSha256=sha,sourceHadUnsavedChanges=modified,
                        previewId=plan?.PreviewId,changesReplayedInCopy=plan?.Outcomes,otherUnsavedEditsIncluded=false,
                        simulatedScope="entireProject",reportedOperations=rows},AuditOutput.Json);
                } finally { PutSettingsBack(helper,operatorPid,worker,sim,copy,settings,limits); }
            }
            desk.Out.WriteLine(reply);
            return 0;
        } finally {
            try { if(scratch.Exists) scratch.Delete(true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next simulation sweeps it */ }
        }
    }

    internal static bool ResetSimulationMarks(Handle tech)
    {
        if (tech.Type.GetMethod("get_RootOperation")?.ReturnType.GetMethod("ResetSimulationStatus") == null)
            return false;
        tech.Object("get_RootOperation").Call("ResetSimulationStatus", []);
        return true;
    }

    private static bool? OptionalFlag(Handle target, string name)
    {
        if (target.Type.GetMethod(name) == null) return null;
        try { return target.Call(name, []).Value as bool?; }
        catch (Exception) { return null; }
    }

    // This is on SimulationCurrentTime's scale in minutes. Reading it never moves the simulation cursor.
    internal static double? StartMinutes(Handle simulator, Handle operation)
    {
        if (simulator.Type.GetMethod("GetOperationStartTime") == null) return null;
        try
        {
            return simulator.Call("GetOperationStartTime", [operation.Value]).Value is double time
                && double.IsFinite(time) && time >= 0 ? time : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Gives the operator's settings back whatever became of the copy that simulated. What cannot be put back now stays in the note.</summary>
    private static void PutSettingsBack(Handle helper,int operatorPid,ConsoleCopy worker,Handle sim,string project,SimulatorSettings settings,SimulationLimits limits)
    {
        const string late="ENCY did not take its settings back in time.";
        try {
            if (worker.Answers) { worker.Within(limits.Answer,()=>settings.PutBack(sim),late); return; }
        } catch (Exception) { /* a fresh copy takes them */ }
        if (!worker.Stop()) return; // it could still change them after a fresh copy has put them back
        try {
            var clock=Stopwatch.StartNew();
            using var fresh=new ConsoleCopy(helper,operatorPid,limits);
            fresh.Within(limits.Restart-clock.Elapsed,()=>settings.PutBack(fresh.Open(project).Object("get_Simulator")),late);
        } catch (Exception) { /* the reply names them, and the next simulation puts them back */ }
    }

    // Angles may have been intentionally skipped during a milling preview.
    private static bool SameSimulationTool(ToolBinding? actual,ToolBinding? expected)
    {
        if (actual==null || expected==null) return actual==null && expected==null;
        return ProjectToolChangePlan.Digest(actual with {PointAngle=expected.PointAngle==null?null:actual.PointAngle})==
            ProjectToolChangePlan.Digest(expected);
    }

    /// <summary>An ENCY without windows, started for a simulation. ENCY can be busy with one call for as long as it likes, so the waiting ends here.</summary>
    private sealed class ConsoleCopy : IDisposable
    {
        private readonly Process? _process;
        private readonly TimeSpan _close;
        internal Handle App { get; }
        /// <summary>False once a call was late or the copy was stopped: it takes no other one.</summary>
        internal bool Answers { get; private set; }=true;

        internal ConsoleCopy(Handle helper,int operatorPid,SimulationLimits limits)
        {
            _close=limits.Close;
            App=helper.Object("RunNewConsoleApp","/JOB_MODE");
            int pid;
            try { pid=App.Count("get_ProcessId"); }
            catch (Exception) { Dispose(); throw; } // nobody else knows of this copy
            if (pid==operatorPid) throw new InvalidOperationException("ENCY did not start a copy of its own.");
            try { _process=Process.GetProcessById(pid); }
            catch (ArgumentException) { /* it has ended already, and the next call says so */ }
        }

        internal Handle Open(string project)
        {
            WorkerCall(App,"WaitForStarted",90000);
            App.Call("OpenProject",[project,false]);
            var model=App.Object("GetActiveProject");
            if (!string.Equals(Path.GetFullPath(model.Text("GetFilePath")),Path.GetFullPath(project),StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Simulation instance did not open the exported snapshot.");
            return model;
        }

        internal T Within<T>(TimeSpan limit,Func<T> call,string late)
        {
            if (limit>TimeSpan.Zero) {
                var running=Task.Run(call);
                if (Task.WaitAny([running],limit)==0) return running.GetAwaiter().GetResult();
                Answers=false;
            }
            throw new TimeoutException(late);
        }

        internal void Within(TimeSpan limit,Action call,string late) => Within(limit,()=>{call();return true;},late);

        /// <returns>Whether the process is gone, so that nothing more can come from it.</returns>
        internal bool Stop()
        {
            Answers=false;
            if (_process==null) return true;
            try { _process.Kill(entireProcessTree:true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { /* the wait tells */ }
            return _process.WaitForExit(10000);
        }

        public void Dispose()
        {
            try { if (Answers) Within(_close,()=>WorkerCall(App,"Close",false),"ENCY did not close in time."); else Stop(); }
            catch (Exception) { Stop(); } // nobody else would end it
            _process?.Dispose();
        }
    }

    private static void WorkerCall(Handle app,string method,object value) {
        object?[] args=[value,null];
        app.Type.GetMethod(method)!.Invoke(app.Value,args);
        var status=args[1]??throw new InvalidOperationException("Missing ENCY worker status.");
        if(status.GetType().GetField("Code")!.GetValue(status)?.ToString()=="rsError")
            throw new InvalidOperationException(method+": "+status.GetType().GetField("Description")!.GetValue(status));
    }
}
