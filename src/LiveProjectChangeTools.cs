using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace ToolsMcp;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class LiveProjectChangeTools
{
    internal const string Setting = "TOOLS_MCP_ENABLE_LIVE_BATCH_CHANGES";
    internal static bool Enabled => Environment.GetEnvironmentVariable(Setting) == "1";

    /// <summary>The same for every command that writes into the open project.</summary>
    internal const string Asks = " Before anything is written, a window on this computer shows the person exactly what will change and asks. " +
        "Without their yes nothing is written and the reply says declined.";

    [McpServerTool(Name="apply_project_tool_changes"), Description(
        "Request local operator approval for a previewed batch of tool replacements in the open project. " +
        "A matching preview is required. " +
        "Reports each assignment, with the speed, feed and coolant the operation had before and has now. Changes are in memory and stop at the first failure." + Asks)]
    public Task<string> ApplyProjectToolChanges(int processId, string projectPath, string operationUnits,
        ProjectToolChange[] changes, string previewId, bool confirmed=false, CancellationToken cancellationToken=default)
    {
        if (!Enabled) return Task.FromResult("ERROR: live batch tool changes are disabled.");
        if (!confirmed) return Task.FromResult("ERROR: review the plan before requesting desktop approval.");
        return LocalEncyTools.ReviewChanges(processId,"apply",new(projectPath,operationUnits,changes,previewId,true),cancellationToken);
    }

    /// <summary>Asks the person who has this ENCY open. Where no window can reach them there is no yes to be had.</summary>
    internal static bool ConfirmOnDesktop(int pid, ApprovalText text, Func<bool> disconnected)
    {
        using var current = Process.GetCurrentProcess();
        using var ency = Process.GetProcessById(pid);
        if (!Environment.UserInteractive || current.SessionId != ency.SessionId || ency.MainWindowHandle == IntPtr.Zero)
            throw new InvalidOperationException("The confirmation window can only open on the desktop where ENCY is open.");
        return BatchApprovalDialog.Show(text, disconnected);
    }
}
