using System.Reflection;

namespace ToolsMcp;

internal static partial class EncyIpc
{
    /// <summary>The units of an operation by ENCY's own word, or null where it does not say.</summary>
    private static string? OwnUnits(Handle project, string operationId) => Optional(() => {
        var tech = project.Object("GetTechnologist");
        return ResolveOperationUnits(tech, tech.Object("GetOperationById", operationId), "auto", verifySelection: false);
    });

    /// <summary>
    /// The units of an operation by ENCY's own word, an empty line where it does not say: what has to be known before the
    /// site is asked for a tool file, whose numbers ENCY takes as they stand.
    /// </summary>
    /// <param name="args">units, the process, the project path, the operation id.</param>
    internal static int ReadUnits(string[] args, Handle app, Handle project, TextWriter output)
    {
        NamedOperation(app, project, project.Text("GetFilePath"), args[2], args[3]);
        output.WriteLine(OwnUnits(project, args[3]) ?? "");
        return 0;
    }

    /// <summary>Why a change is refused when the agent names other units than ENCY: the feed would be 25 times off, and so would the numbers in the window.</summary>
    internal static string? OtherUnits(string claimed, string? own) => own == null || own == claimed ? null
        : $"The project is in {(own == "imperial" ? "inches" : "millimetres")}. Use operationUnits {own}.";

    private static string ResolveOperationUnits(Handle tech, Handle operation, string units, bool verifySelection = true)
    {
        if(units is "metric" or "imperial")return units;
        if(units!="auto")throw new ArgumentException("Specify auto, metric or imperial.");
        if(!Guid.TryParse(operation.Text("GetId"),out var id))throw new InvalidOperationException("The operation has no stable ID. Specify its displayed units.");
        var folder=Directory.CreateTempSubdirectory("ency-operation-units-");
        string file=Path.Combine(folder.FullName,"selected.eop");
        try {
            tech.Call("ExportOperation",[operation.Text("GetId"),file]);
            string? answer=EopUnits.Read(file,id);
            if(answer==null)throw new InvalidDataException("The exported operation does not declare recognized units.");
            if(verifySelection && (!Guid.TryParse(tech.Object("get_CurrentOperation").Text("GetId"),out var current) || current!=id))
                throw new InvalidOperationException("Selected operation changed during export. Repeat the search.");
            return answer;
        } catch(Exception e) when (e is IOException or InvalidDataException or NotSupportedException or TargetInvocationException or
                                      UnauthorizedAccessException or System.Xml.XmlException) {
            throw new InvalidOperationException("Could not verify units for the selected operation. Specify metric or imperial as displayed by ENCY.");
        } finally {
            if(folder.Exists)folder.Delete(true);
        }
    }
}
