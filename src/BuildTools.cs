using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>A tool the catalogue lacks, by its numbers - or by the size or thread a setup sheet writes it by.</summary>
public record CustomToolInput(
    [property: Description("drill, endmill, ball, torus (an end mill with a corner radius), facemill, spot, center, countersink, chamfer, tap, reamer")] string Family,
    [property: Description("Cutting diameter, mm (0.1 to 100; a face mill to 400) - or give size or thread instead")]
    double? DiameterMm,
    [property: Description("Overall length, mm (1 to 400)")] double LengthMm,
    [property: Description("Shank diameter, mm (0.1 to 100); the cutting diameter when left out. A face mill on a shank needs it, one on an arbor has none")]
    double? ShankDiameterMm = null,
    [property: Description("A name; by default the size and the family")] string? Name = null,
    [property: Description("Corner radius, mm: an endmill's, torus's or facemill's")] double? CornerRadiusMm = null,
    [property: Description("Included angle, degrees: a drill's point, a spot or center drill's, a countersink's or chamfer mill's")]
    double? AngleDeg = null,
    [property: Description("A tap's pitch, mm; a metric tap takes its coarse pitch when left out")] double? PitchMm = null,
    [property: Description("The diameter as a setup sheet writes it: 1/4in, 1/2\", #7, F, 6.8mm")] string? Size = null,
    [property: Description("A tap's thread, which gives its diameter and pitch: M10, M10x1.25, 1/4-20 UNC, #10-32")]
    string? Thread = null,
    [property: Description(CustomToolInput.MountHelp)] string? Mount = null,
    [property: Description(CustomToolInput.BoreHelp)] double? BoreMm = null)
{
    /** The tool in millimetres: a size or a thread read into its diameter and pitch, the numbers given first. */
    public CustomTool ToCustomTool()
    {
        double? diameter = DiameterMm;
        double? pitch = PitchMm;
        if (!string.IsNullOrWhiteSpace(Thread))
        {
            var thread = ToolSizes.Thread(Thread)
                         ?? throw new ArgumentException($"'{Thread.Trim()}' is no thread: M10, M10x1.25, 1/4-20 UNC, #10-32");
            diameter ??= thread.DiameterMm;
            pitch ??= thread.PitchMm;
        }
        if (!string.IsNullOrWhiteSpace(Size))
            diameter ??= ToolSizes.MillimetresOf(Size)
                         ?? throw new ArgumentException($"'{Size.Trim()}' is no size: 1/4in, 1/2\", #7, F, 6.8mm");
        if (diameter is not { } d)
            throw new ArgumentException("give the tool's diameterMm, its size (1/4in, #7, F) or its thread (M10, 1/4-20 UNC)");
        return new CustomTool(Family, Math.Round(d, 3), LengthMm, ShankDiameterMm, Name, CornerRadiusMm, AngleDeg,
            pitch is { } p ? Math.Round(p, 4) : null, string.IsNullOrWhiteSpace(Mount) ? null : Mount.Trim(), BoreMm);
    }

    /** What a face mill's mount and bore are, the same in every tool that takes a custom tool. */
    public const string MountHelp = "A face mill's mount: arbor - bolted to one by its bore - or shank, held by its " +
        "shankDiameterMm. Left out, one no longer than 1.3 times its width is on an arbor, as the site has always read it";

    public const string BoreHelp = "A face mill's bore on its arbor, mm; the standard one of its diameter when left out: " +
        "16 up to Ø40, 22 for Ø50-63, 27 for Ø80, 32 for Ø100, 40 for Ø125-160, 60 above";
}

/// <summary>
/// Kits built on tools.encycam.com and handed over as a file: a GTC package for the suppliers' drills, end mills,
/// chucks and collets, which ENCY builds into its own components, and a .mKit for the rest.
/// </summary>
[McpServerToolType]
public class BuildTools(IToolsApi api, TokenProvider tokens, IFileSink? files = null)
{
    internal const string ImportHint = "Import it into ENCY's tool library.";

    private const string PutTogether = " Name a mill or indexable drill and its insert together in assemblies, and put each insert right after its "
        + "mill in componentIds too.";
    private const string AssembliesAre = "The parts that are put together, as lists of their ids: one for each mill, indexable drill or holder "
        + "and its insert. Every id of a list stands in componentIds too, and each insert still goes right after its mill or drill there "
        + "(an older site pairs them by the order alone)";

    /** Where a saved file goes: the person's disk at home, a link on the hosted server. */
    private readonly IFileSink _files = files ?? LocalFiles.Instance;

    // 30.11, ENCY NB 3: a kit's drill or end mill with the maker's 3D model sits in the collet by its very end, while
    // from GTC ENCY clamps it by the maker's clamping length; its GTC import leaves a turning holder's insert out.
    [McpServerTool(Name = "build_kit"), Description(
        "Builds the chosen components, plus any custom drills and end mills, into one .mKit file for ENCY 3 and says " +
        "where it is. For a supplier's drills, end mills, chucks and collets use build_gtc_package instead: ENCY " +
        "builds those from GTC itself and clamps a tool by its maker's clamping length, while a .mKit's tool with a 3D " +
        "model sits in the collet by its very end. build_kit is for turning holders (ENCY's GTC import leaves their " +
        "insert out), custom tools, our own kits' components and an ENCY that cannot load GTC. Only components that can " +
        "go into a kit (find_components buildableOnly=true); 500 at most." + PutTogether + " To keep tools in the person's " +
        "account instead, use add_to_library.")]
    public Task<string> BuildKit(
        [Description("The kit's name")] string name,
        [Description("The components' ids, from find_components")] string[] componentIds,
        [Description("Custom drills and end mills to add")] CustomToolInput[]? customTools = null,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        [Description(AssembliesAre)] string[][]? assemblies = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            _files.Check(folder);
            var (ids, bad) = Ids.All(componentIds);
            if (bad != null) return Ids.NotAComponent(bad);
            var (together, stray) = Together(assemblies);
            if (stray != null) return Ids.NotAComponent(stray);
            var custom = (customTools ?? []).Select(t => t.ToCustomTool()).ToList();
            var kit = await api.BuildKit(name, ids, custom, token, cancellationToken, together);
            string leftOut = NotInTheFile(kit.LeftOut);
            return $"{_files.Deliver(kit.File, folder)} - {ids.Count} components and {custom.Count} custom tools"
                   + (leftOut.Length > 0 ? " asked for. " : ". ") + leftOut + ImportHint;
        });

    /**
     * The parts that are missing from a file, the first of them by name and reason; nothing where all are in it, or the
     * site does not say. A tool list is one of assemblies, so the words for what is counted can be given.
     */
    internal static string NotInTheFile(LeftOut? left, bool more = false, string one = "part", string many = "parts")
    {
        if (left is not { Count: > 0 and var count }) return "";
        string said = $"{count} {(more ? "more " : "")}{(count == 1 ? one + " is" : many + " are")} not in the file";
        string why = left.Why?.Trim().TrimEnd('.') ?? "";
        if (why.Length == 0) return said + ". ";
        int named = why.Split("; ").Count(part => part.Contains(": ")); // each is "name: reason", and a name can have a "; " of its own
        return $"{said}: {why}" + (left.Why!.Length >= LeftOut.LongestWhy ? "… " : named < count ? "; … " : ". ");
    }

    /** The lists of parts that are put together, the ids spelled as the site spells them; or the first thing that is no id. */
    private static (List<IReadOnlyList<string>> Lists, string? Bad) Together(string[][]? assemblies)
    {
        var lists = new List<IReadOnlyList<string>>();
        foreach (var one in assemblies ?? [])
        {
            var (ids, bad) = Ids.All(one);
            if (bad != null) return (lists, bad);
            if (ids.Count > 0) lists.Add(ids);
        }
        return (lists, null);
    }

    internal const string GtcHint = "Import in ENCY advanced tools mode with Equipment → Load GTC, or use local import_project_gtc.";

    [McpServerTool(Name = "build_gtc_package"), Description(
        "Writes the chosen components as a GTC package - ISO 13399 p21 data with 3D models and pictures, for a CAM or " +
        "tool management system that reads GTC, including ENCY's machine magazine - and says where the file is. " +
        "The way to give ENCY 3 a supplier's drills, end mills, chucks and collets: ENCY builds its own components from " +
        "it. Turning holders still go as build_kit, since ENCY's GTC import leaves their insert out. Only supplier " +
        "catalogues' components with a GTC class go in; our own components are left out and counted. Parts of several " +
        "makers go in one package, each under its maker. 500 at most." + PutTogether)]
    public Task<string> BuildGtcPackage(
        [Description("The package's name")] string name,
        [Description("The components' ids, from find_components")] string[] componentIds,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        [Description(AssembliesAre)] string[][]? assemblies = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            _files.Check(folder);
            var (ids, bad) = Ids.All(componentIds);
            if (bad != null) return Ids.NotAComponent(bad);
            var (together, stray) = Together(assemblies);
            if (stray != null) return Ids.NotAComponent(stray);
            using var package = await api.BuildGtcPackage(name, ids, token, cancellationToken, together);
            int picked = ids.Distinct().Count();
            // the site's own reasons where it gives them, else what a part with no place in GTC usually is
            string what = package.LeftOut == 0 ? $"a GTC package of {picked} parts."
                : $"a GTC package of {picked - package.LeftOut} of the {picked} parts" + (package.LeftOutWhy is { Length: > 0 } why
                    ? ". " + NotInTheFile(new LeftOut(package.LeftOut, why)).TrimEnd()
                    : $"; {package.LeftOut} {(package.LeftOut == 1 ? "has" : "have")} no place in GTC (our own components "
                      + "and catalogue rows with no GTC class are left out).");
            return $"{await _files.Deliver(package, folder)} - {what}{package.ModelNotice} " + GtcHint;
        });

    [McpServerTool(Name = "build_custom_tool"), Description(
        "A tool the catalogue does not carry, built from its numbers as an .mKit file: " +
        "drill, endmill, ball, torus (an end mill with a corner radius), facemill, spot, center, countersink, chamfer, tap, reamer. Diameter 0.1 to 100 mm (a face mill " +
        "to 400) - or a size as a setup sheet writes it (1/4in, #7, F) or a tap's thread (M10, 1/4-20 UNC); length 1 to " +
        "400 mm; shank 0.1 to 100 mm; a corner radius for an end mill, an angle for a spot drill or countersink, a pitch " +
        "for a tap.")]
    public Task<string> BuildCustomTool(
        [Description("drill, endmill, ball, torus (an end mill with a corner radius), facemill, spot, center, countersink, chamfer, tap, reamer")] string family,
        [Description("Cutting diameter, mm (0.1 to 100; a face mill to 400) - or give size or thread")] double? diameterMm = null,
        [Description("Overall length, mm (1 to 400)")] double? lengthMm = null,
        [Description("Shank diameter, mm (0.1 to 100); the cutting diameter when left out. A face mill on a shank needs it, one on an arbor has none")]
        double? shankDiameterMm = null,
        [Description("A name; by default the size and the family")] string? name = null,
        [Description("Corner radius, mm: an endmill's, torus's or facemill's")] double? cornerRadiusMm = null,
        [Description("Included angle, degrees: a drill's point, a spot or center drill's, a countersink's")] double? angleDeg = null,
        [Description("A tap's pitch, mm; a metric tap takes its coarse pitch when left out")] double? pitchMm = null,
        [Description("The diameter as a setup sheet writes it: 1/4in, #7, F, 6.8mm")] string? size = null,
        [Description("A tap's thread: M10, M10x1.25, 1/4-20 UNC, #10-32")] string? thread = null,
        [Description(CustomToolInput.MountHelp)] string? mount = null,
        [Description(CustomToolInput.BoreHelp)] double? boreMm = null,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            _files.Check(folder);
            if (lengthMm is not { } length) return "ERROR: give the tool's lengthMm, its overall length";
            var tool = new CustomToolInput(family, diameterMm, length, shankDiameterMm, name, cornerRadiusMm, angleDeg,
                pitchMm, size, thread, mount, boreMm).ToCustomTool();
            var file = await api.BuildCustomTool(tool, token, cancellationToken);
            return $"{_files.Deliver(file, folder)}. " + ImportHint;
        });
}
