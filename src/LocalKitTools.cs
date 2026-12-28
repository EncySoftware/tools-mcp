using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace ToolsMcp;

[SupportedOSPlatform("windows")]
public sealed partial class LocalEncyTools
{
    [McpServerTool(Name = "list_ency_libraries", ReadOnly = true), Description(
        "List local component libraries registered in running ENCY, including disabled ones. Returns processId, projectPath, file paths and available kit APIs. No catalogue login required.")]
    public Task<string> ListEncyLibraries(int? processId = null, int offset = 0, int size = 25) =>
        ReadKit("kit-libraries", processId, new(null, null, offset, size));

    [McpServerTool(Name = "inspect_ency_kit", ReadOnly = true), Description(
        "Read a disk snapshot of a local .mKit by absolute path, excluding unsaved edits. Omit kitPath for the current machine's kit, or an in-memory preview from its schema if there is no file. " +
        "Lists component IDs. Supply one componentId to inspect plug, sockets, connection codes and, where supported, placement axes, translation in mm and origin fractions. Does not register, save or switch anything.")]
    public Task<string> InspectEncyKit(string? kitPath = null, string? componentId = null, int? processId = null,
        int offset = 0, int size = 25) =>
        ReadKit("kit-inspect", processId, new(kitPath, componentId, offset, size));

    private static Task<string> ReadKit(string command, int? pid, KitQuery request)
    {
        if (request.Error() is { } problem) return Task.FromResult("ERROR: " + problem);
        return Run(command, pid, [], JsonSerializer.Serialize(request, AuditOutput.Json));
    }

    [McpServerTool(Name = "register_ency_library"), Description(
        "Register an existing local .mKit as a personal component library in ENCY. Use the processId and exact saved projectPath from list_ency_libraries. " +
        "Keeps a reference to the original file. Does not install tools or save the project. Requires RegisterLibrary." + LiveProjectChangeTools.Asks)]
    public Task<string> RegisterEncyLibrary(int processId, string projectPath, string kitPath,
        CancellationToken cancellationToken = default) =>
        ChangeKit("kit-register", processId, projectPath, kitPath, null, cancellationToken);

    [McpServerTool(Name = "copy_kit_with_connector"), Description(
        "Save a NEW local .mKit with one connector placement changed. Use inspect_ency_kit for the componentId and socketId. Omit socketId for the plug. " +
        "Supply either matrix (right-handed unit xAxis, yAxis, zAxis and translationMm, each an XYZ triple in component coordinates) or origin (three fractions, each 0, 0.5 or 1). " +
        "Use absolute paths and a new filename. The source and project stay unchanged. Does not register the result." + LiveProjectChangeTools.Asks)]
    public Task<string> CopyKitWithConnector(int processId, string projectPath, string kitPath, string outputPath,
        string componentId, string? socketId = null, KitMatrix? matrix = null, double[]? origin = null,
        CancellationToken cancellationToken = default) =>
        ChangeKit("kit-copy", processId, projectPath, kitPath,
            new(outputPath, componentId, socketId, matrix, origin), cancellationToken);

    private static Task<string> ChangeKit(string command, int pid, string projectPath, string kitPath, KitEdit? edit,
        CancellationToken cancellationToken)
    {
        if (WritesOff() is { } off) return Task.FromResult(off);
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(kitPath))
            return Task.FromResult("ERROR: specify the saved project path and the full path of a local .mKit.");
        try
        {
            edit?.Validate();
            return Write(command, pid, [projectPath, kitPath],
                new ChangeOutcome(null, "notApplied") { Package = Path.GetFileName(edit?.OutputPath ?? kitPath) },
                cancellationToken, edit == null ? "" : JsonSerializer.Serialize(edit, AuditOutput.Json));
        }
        catch (ArgumentException e) { return Task.FromResult("ERROR: " + e.Message); }
    }
}

internal sealed record KitQuery(string? KitPath, string? ComponentId, int Offset, int Size)
{
    internal string? Error() =>
        Offset < 0 || Size is < 1 or > 50 ? "Use a nonnegative offset and size from 1 to 50." :
        KitPath != null && string.IsNullOrWhiteSpace(KitPath) ? "Specify the kit path or omit it for a machine preview." :
        ComponentId != null && string.IsNullOrWhiteSpace(ComponentId) ? "Specify a component ID or omit it to list components." : null;
}

internal sealed record KitEdit(string OutputPath, string ComponentId, string? SocketId, KitMatrix? Matrix, double[]? Origin)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(OutputPath) || string.IsNullOrWhiteSpace(ComponentId) ||
            SocketId != null && string.IsNullOrWhiteSpace(SocketId))
            throw new ArgumentException("Supply an output path, a component ID and, for a socket, its key.");
        KitPlacement.Validate(Matrix, Origin);
    }
}
