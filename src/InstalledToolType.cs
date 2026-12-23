namespace ToolsMcp;

/// <summary>
/// What an installed tool is by the type ENCY gives it: a tool list a class, TSTMillAxisTool.EndMill, and a machine kit
/// the name of ENCY's tag, "End mill". Only a square end mill and a standard drill are taken: a ball nose, a corner radius
/// mill, a stage or a centre drill are tools of their own.
/// </summary>
internal static class InstalledToolType
{
    internal static bool IsSquareEndMill(string type) => Is(type, "EndMill", "End mill");

    internal static bool IsStandardDrill(string type) => Is(type, "Drill", "DrillMill");

    private static bool Is(string type, params string[] names) =>
        names.Contains(type.Split('.').Last(), StringComparer.OrdinalIgnoreCase);
}
