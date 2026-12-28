using System.ComponentModel;
using System.Text.Json;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace ToolsMcp;

[SupportedOSPlatform("windows")]
public sealed partial class LocalEncyTools
{
    [McpServerTool(Name="preview_project_tool_changes",ReadOnly=true), Description(
        "Preview user-selected installed tool replacements in named operations. Supply ID and identity of each installed tool " +
        "and exact geometry in mm. The local check returns before and after assignments, problems and a fingerprint. " +
        "For milling provide innerRadiusMm or noInsideCorner=true. Leaves the open project untouched.")]
    public Task<string> PreviewProjectToolChanges(int processId,string projectPath,string operationUnits,ProjectToolChange[] changes) =>
        ReviewChanges(processId,"preview",new(projectPath,operationUnits,changes));

    // Not read-only: for the time of the run ENCY has other simulation parameters than the person's.
    [McpServerTool(Name="simulate_project_tool_assemblies"), Description(
        "Copy a saved ENCY project or an explicitly provided snapshot and simulate in an isolated console. Optional changes and previewId replay a verified plan ONLY on the copy. Other unsaved edits are excluded. " +
        "Clears cached results only in the copy, recalculates all toolpaths, runs ENCY's fast simulation and reports its error flags per operation. " +
        "Where supported, startMinutes is the operation start on the simulation timeline. collisionEvents covers the entire run, with up to 32 pairs of bodies and node indices. " +
        "holderChecks and machineChecks are settings. Only collisionsChecked confirms ENCY's criterion, which can mean only holder checks on an abstract machine. " +
        "Fast simulation runs operations separately. A run with no reported errors does not guarantee clearance. Optional operationIds limits operation rows only. " +
        "Can take minutes and gives up after 12. Does not save, simulate or modify the original project. One simulation at a time. " +
        "For the run it changes ENCY's own simulation parameters (collision detection and stops), then puts the person's back or names them in the reply. " +
        "What an earlier run that was stopped has left changed it puts back too; tell the person what the reply names in simulationParameters.")]
    public async Task<string> SimulateProjectToolAssemblies(int processId,string projectPath,string operationUnits,string[]? operationIds=null,
        string? snapshotPath=null,ProjectToolChange[]? changes=null,string? previewId=null)
    {
        var request=new SimulationRequest(projectPath,operationUnits,operationIds,snapshotPath,changes,previewId);
        if (!request.Valid()) return "ERROR: specify the project path, metric or imperial units and valid operation IDs.";
        string reply=await Run("assembly-simulation",processId,[],JsonSerializer.Serialize(request,AuditOutput.Json));
        return With(reply,"simulationParameters",SimulatorSettings.LeftBehind());
    }

    internal static Task<string> ReviewChanges(int pid,string command,ToolPlanRequest request,CancellationToken cancellationToken=default) =>
        ProjectToolChangePlan.Validate(request) is { } problem ? Task.FromResult("ERROR: "+problem) :
            command=="apply" ? Write("tool-plan",pid,[command],ProjectToolChangePlan.NotApplied(request),JsonSerializer.Serialize(request,AuditOutput.Json),cancellationToken) :
            Run("tool-plan",pid,[command],JsonSerializer.Serialize(request,AuditOutput.Json));
}
