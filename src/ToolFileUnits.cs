namespace ToolsMcp;

/// <summary>
/// ENCY takes the numbers of a tool file (.tom, .sc12tool) as they stand, in the units of the open project: a file in
/// millimetres makes a 10 mm mill 10 inches across in an inch project. The site writes either and says which in
/// X-Tool-Units; a site from before that writes millimetres and says nothing.
/// </summary>
internal static class ToolFileUnits
{
    internal const string Millimetres = "mm", Inches = "inch";

    /// <summary>The units of a file by the site's word.</summary>
    internal static string Of(DownloadedFile file) => file.ToolUnits?.Trim().ToLowerInvariant() ?? Millimetres;

    internal static string Words(string units) => units switch { Inches => "inches", Millimetres => "millimetres", _ => units };

    /// <summary>The refusal of a file that is not in the units it was asked in.</summary>
    internal static string Mismatch(DownloadedFile file, string asked, string nothing) =>
        $"ERROR: a tool file in {Words(asked)} was asked for and one in {Words(Of(file))} came, so nothing was {nothing}.";
}
