namespace ToolsMcp;

/// <summary>
/// What an installed tool is by the type ENCY gives it: a tool list a class, TSTMillAxisTool.EndMill, and a machine kit
/// the name of ENCY's tag, "End mill". Only a square end mill and a standard drill are taken: a ball nose, a corner radius
/// mill, a stage or a centre drill are tools of their own.
/// </summary>
internal static class InstalledToolType
{
    internal static bool IsSquareEndMill(string type) => Is(type, "EndMill", "End mill");

    /// <summary>
    /// ENCY gives "End mill" also to a mill of a machine kit whose front it cannot tell, one with a recognised or a drawn
    /// profile, so wherever such a mill is offered for an operation the person is asked to look. A tool list gives the class,
    /// which is exact.
    /// </summary>
    internal const string CheckSquare =
        "ENCY calls a mill with a recognized or drawn profile an end mill too: check that a mill of the machine kit is square.";

    /// <summary>Whether a change puts a mill of the machine kit into a milling operation.</summary>
    internal static bool IsKitMill(string? mode, string? source) => mode is "slot" or "shoulder" && source == "machineMagazine";

    internal static bool IsStandardDrill(string type) => Is(type, "Drill", "DrillMill");

    private static bool Is(string type, params string[] names) =>
        names.Contains(type.Split('.').Last(), StringComparer.OrdinalIgnoreCase);
}
