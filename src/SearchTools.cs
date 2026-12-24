using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>Search across every kit and catalogue the account can see, and what the search's filters can take.</summary>
[McpServerToolType]
public partial class SearchTools(IToolsApi api, TokenProvider tokens)
{
    [McpServerTool(Name = "find_tools_for_operation", ReadOnly = true), Description(
        "Plan tool selection before creating an ENCY operation. Send known geometry in mm and ask only the questions in missing. " +
        "operation: drilling, milling, slot, shoulder, countersinking, tapping, reaming, turning, grooving or parting. For drilling use diameter and bottom tip/cylinder/through. " +
        "Countersinking uses outside diameter, pilotDiameter and full includedAngle in degrees. For metric tapping use pitch (mm) and hand right/left. " +
        "For reaming use finished diameter and tolerance (e.g. H7). Tapping and reaming use depth, pilotDiameter, bottom through/blind and pilotDepth for blind holes. "  +
        "For slot/shoulder use width and innerRadius or confirm noInsideCorner. Drilling and milling can match saved assemblies. " +
        "For turning/grooving give side (external/internal; grooves also face), hand, and depth. Grooves need width. " +
        "For parting give hand and the bar or tube outside diameter; a bar is cut to its axis, a tube through the wall given as depth; width is optional. " +
        "Internal and face operations need diameter. Optional axialReach, holderInterface and insertId constrain access and tooling. " +
        "For pocket use width, depth, bottomRadius and innerRadius or noInsideCorner. For surface3d specify width, depth, surfaceRadius and toolShape ball/torus. " +
        "Optional passDepth separates axial engagement from overall depth. For internal ISO metric threadmilling use nominal diameter, pitch, pilotDiameter, depth, blind/through and pilotDepth if blind. " +
        "indexable_milling uses width and axial depth per pass; indexable_drilling uses hole diameter, depth and drilling depth reference. Both can check an explicit insertId and return a verified body and insert quantity. " +
        "Hole finishing checks catalogue geometry; consult scope and uncheckedFilters for machine/material constraints. " +
        "offset is the zero-based drilling page, otherwise use the returned nextCursor.")]
    public Task<string> FindToolsForOperation(string? operation = null, double? diameter = null, double? width = null,
        double? depth = null, string? bottom = null, double? breakthrough = null, double? innerRadius = null,
        bool? noInsideCorner = null, string? material = null, string? spindle = null, int offset = 0, int size = 20,
        double? pilotDiameter = null, double? pilotDepth = null, double? includedAngle = null, double? pitch = null, string? hand = null, string? tolerance = null,
        string? side = null, string? holderInterface = null, string? insertId = null, double? axialReach = null,
        double? bottomRadius = null, double? surfaceRadius = null, string? toolShape = null, double? passDepth = null) =>
        Replies.WithToken(tokens, async token => (await api.FindOperationTools(new(operation, diameter, width, depth,
            bottom, breakthrough, innerRadius, noInsideCorner, material, spindle, offset, size,
            pilotDiameter, pilotDepth, includedAngle, pitch, hand, tolerance, side, holderInterface, insertId, axialReach,
            bottomRadius,surfaceRadius,toolShape,passDepth), token)).ToJsonString());

    [McpServerTool(Name = "find_operation_mills", ReadOnly = true), Description(
        "Find square end mills for slot or shoulder milling by available cutter width, axial depth and optional inside corner radius (mm). " +
        "Matched saved assemblies come first; specify the spindle interface to reject known incompatible mounts. Unknown mounts require checking. " +
        "Material is optional; supplier data is shown only with permission. When hasMore is true, pass nextCursor on the next call.")]
    public Task<string> FindOperationMills(string operation, double widthMm, double depthMm, double? innerRadiusMm = null,
        string material = "", string? spindle = null, int cursor = 0, int size = 20) => Replies.WithToken(tokens, async token =>
        {
            if (operation is not ("slot" or "shoulder") || !double.IsFinite(widthMm) || widthMm<=0 || !double.IsFinite(depthMm) || depthMm<=0
                || (innerRadiusMm is double r && (!double.IsFinite(r)||r<0)) || cursor<0 || size is <1 or >50) return "ERROR: invalid milling geometry or cursor.";
            return (await api.FindMills(operation,widthMm,depthMm,innerRadiusMm,material,spindle,cursor,size,token)).ToJsonString();
        });

    [McpServerTool(Name = "find_operation_drills", ReadOnly = true), Description(
        "Find standard drills by hole diameter and verified working reach in mm. A drill counts as the hole's size within 0.005 mm " +
        "of it (0.003 mm below 1 mm), since makers round their sizes. " +
        "Matching saved assemblies in the caller's warehouse come first. bottom=tip measures to the point, " +
        "cylinder measures full-diameter blind depth, through adds point length and breakthroughMm. " +
        "For cylinder/through, use the supplier's axial point length or calculate it from the included point angle. Optional spindle filters known incompatible holders; unknown interfaces are marked. Material accepts published grade, number or ISO group. " +
        "Material data is shown only when available and permitted. Results include component and shelf/assembly IDs for assign_operation_drill.")]
    public Task<string> FindOperationDrills(double diameterMm, double depthMm, string bottom = "tip",
        double breakthroughMm = 0, string material = "", int page = 0, int size = 20, string? spindle = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (!double.IsFinite(diameterMm) || diameterMm <= 0 || !double.IsFinite(depthMm) || depthMm <= 0
                || bottom is not ("tip" or "cylinder" or "through") || !double.IsFinite(breakthroughMm)
                || breakthroughMm < 0 || (bottom != "through" && breakthroughMm != 0) || page < 0 || size is < 1 or > 50)
                return "ERROR: invalid drill dimensions, bottom type or page.";
            var result = await api.FindDrills(diameterMm, depthMm, bottom, breakthroughMm, material, page, size, token, spindle);
            return result.ToJsonString();
        });

    /**
     * A page holds at most 50 rows (spec, 22 October). The catalogues are closed to anonymous visitors for legal
     * reasons, and paging through 68 thousand Sandvik rows is the export that closing is against.
     */
    internal const int MaxPageSize = 50;

    private static readonly string[] Sorts = ["name", "diameter", "length"];

    /** The machine in the site's word for it, mill or lathe. It takes any other for no filter at all, so that is refused here. */
    private static (string? Machine, string? Refused) MachineOf(string? machineType) =>
        machineType?.Trim().ToLowerInvariant() switch
        {
            null or "" => (null, null),
            "mill" or "milling" => ("mill", null),
            "lathe" or "turning" => ("lathe", null),
            _ => (null, $"ERROR: machineType is mill, milling, lathe or turning, not '{machineType}' - leave it out to search for both"),
        };

    /**
     * What to say where nothing was found in a kit because there is none for this account; the site finds nothing there.
     * It only explains the empty answer: where the kit cannot be looked up, that answer stands without it.
     */
    private async Task<string?> NoSuchKit(string? kit, string token)
    {
        if (string.IsNullOrWhiteSpace(kit)) return null;
        try { return await api.GetKit(kit.Trim(), token) == null ? CatalogueTools.NoKit(kit) : null; }
        catch (Exception e) when (e is ToolsHttpException or HttpRequestException or TaskCanceledException) { return null; }
    }

    [McpServerTool(Name = "find_components", ReadOnly = true), Description(
        "Searches components across our kits and the supplier catalogues the account can see. Each row gives the id " +
        "every other tool takes, the class code, the size, whether it can go into a kit, and how many parts it goes " +
        "into and takes. For a kit or a library use buildableOnly=true: only those can go in. Call search_options " +
        "first rather than guess a class code or a maker's name. A thread is found however a catalogue writes it " +
        "(query or thread: M10, M10x1.5, 1/4-20 UNC, #10-32); a part number from a setup sheet with exact=true and " +
        "its maker. At most 50 rows a page.")]
    public Task<string> FindComponents(
        [Description("Words or a designation, e.g. CNMG 120408 or end mill; a thread such as M10 or 1/4-20 UNC finds " +
                     "the parts that cut it")] string? query = null,
        [Description("Only in this kit or catalogue (its slug, from list_kits)")] string? kit = null,
        [Description("A class code, e.g. INSI, MIL, TRNGEI - search_options lists them")] string? classCode = null,
        [Description("A family, e.g. Milling cutter, Drill - search_options lists them. Not applied where classCode is given")]
        string? family = null,
        [Description("What the machine is: mill (or milling), lathe (or turning). Not applied where classCode or family is given")]
        string? machineType = null,
        [Description("Who makes it, e.g. Sandvik Coromant; Generic for our own kits")] string? maker = null,
        [Description("A coating, as search_options names it")] string? coating = null,
        [Description("Coolant through the tool: true or false")] string? coolant = null,
        [Description("A shank family, as search_options names it")] string? shank = null,
        [Description("Smallest cutting diameter, mm")] double? minDiameterMm = null,
        [Description("Largest cutting diameter, mm")] double? maxDiameterMm = null,
        [Description("Only what fits this component: holders it goes into and parts it takes")] string? fitsComponentId = null,
        [Description("Only what can go into a kit or a library")] bool buildableOnly = false,
        [Description("The ENCY version: 3 or 2")] int? encyVersion = null,
        [Description("name, diameter or length")] string? sort = null,
        [Description("Sort from the largest")] bool descending = false,
        [Description("Page number, from 0")] int page = 0,
        [Description("Rows a page, 1 to 50")] int pageSize = 20,
        [Description("A thread the part cuts: M10, M10x1.5, MF14x1.5, 1/4-20 UNC, #10-32, G 1/2")] string? thread = null,
        [Description("The thread's pitch, mm, e.g. 1.5")] double? pitchMm = null,
        [Description("The query is a whole part number: 12212 is 12212, not 1221234 - give the maker too")]
        bool exact = false,
        [Description("With fitsComponentId: holders it goes into, accepts for what it takes, or both")] string fitDirection = "both",
        [Description("Minimum overall length, mm")] double? minLength = null,
        [Description("Maximum overall length, mm")] double? maxLength = null,
        [Description("Minimum length-to-diameter ratio (L/D)")] double? minLd = null,
        [Description("Maximum length-to-diameter ratio (L/D)")] double? maxLd = null,
        [Description("Number of cutting flutes/teeth")] int? flutes = null,
        [Description("Minimum cutting edge / flute length, mm")] double? minCuttingLength = null,
        [Description("Corner radius, mm")] double? cornerRadius = null,
        [Description("ISO material group: P, M, K, N, S or H. Keeps only parts whose maker publishes data for this group; most "
                     + "publish none, so leave it out to see all")] string? isoMaterial = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (!string.IsNullOrWhiteSpace(sort) && !Sorts.Contains(sort)) return "ERROR: sort is name, diameter or length";
            string? fits = null;
            if (!string.IsNullOrWhiteSpace(fitsComponentId) && (fits = Ids.Of(fitsComponentId)) == null)
                return Ids.NotAComponent(fitsComponentId);
            if (fitDirection is not ("both" or "holders" or "accepts") || (fits == null && fitDirection != "both"))
                return "ERROR: fitDirection requires fitsComponentId and is holders, accepts or both";
            if (flutes is <= 0) return "ERROR: flutes must be positive";
            if ((minDiameterMm is double d1 && (!double.IsFinite(d1) || d1 < 0))
                || (maxDiameterMm is double d2 && (!double.IsFinite(d2) || d2 < 0))
                || (pitchMm is double p1 && (!double.IsFinite(p1) || p1 < 0)))
                return "ERROR: diameter and pitch must be finite and non-negative";
            if (minDiameterMm is double minD && maxDiameterMm is double maxD && minD > maxD)
                return "ERROR: minDiameterMm cannot exceed maxDiameterMm";
            if ((minLength is double v1 && (!double.IsFinite(v1) || v1 <= 0))
                || (maxLength is double v2 && (!double.IsFinite(v2) || v2 <= 0))
                || (minLd is double v3 && (!double.IsFinite(v3) || v3 <= 0))
                || (maxLd is double v4 && (!double.IsFinite(v4) || v4 <= 0))
                || (minCuttingLength is double v5 && (!double.IsFinite(v5) || v5 <= 0)))
                return "ERROR: length, L/D and cutting length must be positive";
            if (minLength is double minL && maxLength is double maxL && minL > maxL)
                return "ERROR: minLength cannot exceed maxLength";
            if (minLd is double minR && maxLd is double maxR && minR > maxR)
                return "ERROR: minLd cannot exceed maxLd";
            if (cornerRadius is double v6 && (!double.IsFinite(v6) || v6 < 0))
                return "ERROR: cornerRadius must be non-negative";
            string? iso = string.IsNullOrWhiteSpace(isoMaterial) ? null : isoMaterial.Trim().ToUpperInvariant();
            if (iso != null && iso is not ("P" or "M" or "K" or "N" or "S" or "H"))
                return "ERROR: isoMaterial must be one of P, M, K, N, S, H";
            var (machine, refused) = MachineOf(machineType);
            if (refused != null) return refused;
            int size = Math.Clamp(pageSize, 1, MaxPageSize);
            var search = new ComponentQuery(query, kit, classCode, family, machine, maker, coating, coolant, shank,
                minDiameterMm, maxDiameterMm, fits, buildableOnly ? true : null, encyVersion,
                string.IsNullOrWhiteSpace(sort) ? null : sort,
                descending, Math.Max(0, page), size, string.IsNullOrWhiteSpace(thread) ? null : thread.Trim(),
                pitchMm is > 0 ? pitchMm : null, exact, fitDirection == "both" ? null : fitDirection,
                minLength, maxLength, minLd, maxLd, flutes, minCuttingLength, cornerRadius, iso);
            var found = await api.FindComponents(search, token);
            if (found.Total == 0 && await NoSuchKit(kit, token) is { } noKit) return noKit;
            var counts = found.Items.Count == 0
                ? new Dictionary<string, CompatCounts>()
                : await WorkflowTools.TryGetCounts(api, found.Items.Select(c => c.Id).ToList(), token);

            int pages = (int)Math.Max(1, (found.Total + size - 1) / size);
            var reply = new StringBuilder($"{found.Total} found, page {found.Page + 1} of {pages}");
            if (size != pageSize) reply.Append($" (a page holds at most {MaxPageSize} rows: showing {size})");
            reply.AppendLine();
            var unused = PassedOver(classCode, family, machine).Where(f => f.Given).Select(f => f.Filter).ToList();
            if (unused.Count > 0)
                reply.AppendLine($"NOTE: {string.Join(" and ", unused)} {(unused.Count == 1 ? "was" : "were")} not applied: "
                                 + $"the site goes by {(IsGiven(classCode) ? "classCode" : "family")} instead.");
            if (counts == null)
                reply.AppendLine("NOTE: how many parts each one goes into and takes could not be looked up.");
            foreach (var c in found.Items)
            {
                reply.Append(Replies.Line(c));
                if (counts != null && counts.TryGetValue(c.Id, out var n))
                    reply.Append($" - goes into {n.PlugsInto}, takes {n.Accepts}")
                        // SA-11: "goes into 0" read as a missing holder where the maker gave no shank at all
                        .Append(n.Connected || n.PlugsInto > 0 ? "" : " (no connection: its maker gives no shank or coupling)");
                reply.AppendLine();
            }
            if (found.Total == 0)
            {
                // "0 found" of what holds a part says that nothing does: not so where its maker names no connection
                if (fits != null && fitDirection != "accepts" && (await WorkflowTools.Unpublished(api, [fits], token)).Count > 0)
                    reply.AppendLine(WorkflowTools.InterfaceNotPublished + ".");
                reply.AppendLine("search_options shows what these filters can take.");
            }
            if (found.Page + 1 < pages)
            {
                reply.Append($"Next page: repeat find_components with the same filters and page={found.Page + 1}");
                if (fits != null) reply.Append($" (fitsComponentId=\"{fits}\", fitDirection=\"{fitDirection}\")");
                reply.Append(". ");
            }
            reply.Append("describe_component(id) for parameters, what_fits(id) for what goes with it.");
            return reply.ToString();
        });

    [McpServerTool(Name = "search_options", ReadOnly = true), Description(
        "What the search filters can take for a search: the classes with their codes, families, makers, coatings, " +
        "coolant, the diameter range and the shanks, each with how many components it holds. Call it before " +
        "guessing a class code or a maker's name for find_components. A heading names the given filters that do not " +
        "narrow its list: the list's own, so that the other choices show, and those the site passes over - it goes by " +
        "classCode before family, and by family before machineType.")]
    public Task<string> SearchOptions(
        [Description("Words or a designation")] string? query = null,
        [Description("Only in this kit or catalogue (its slug)")] string? kit = null,
        [Description("A class code")] string? classCode = null,
        [Description("A family")] string? family = null,
        [Description("mill (or milling), lathe (or turning)")] string? machineType = null,
        [Description("Who makes it")] string? maker = null,
        [Description("A coating")] string? coating = null,
        [Description("Coolant through the tool: true or false")] string? coolant = null,
        [Description("A shank family")] string? shank = null,
        [Description("Smallest cutting diameter, mm")] double? minDiameterMm = null,
        [Description("Largest cutting diameter, mm")] double? maxDiameterMm = null,
        [Description("Only what can go into a kit or a library")] bool buildableOnly = false,
        [Description("The ENCY version: 3 or 2")] int? encyVersion = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if ((minDiameterMm is double d1 && (!double.IsFinite(d1) || d1 < 0))
                || (maxDiameterMm is double d2 && (!double.IsFinite(d2) || d2 < 0)))
                return "ERROR: diameter must be finite and non-negative";
            if (minDiameterMm is double minD && maxDiameterMm is double maxD && minD > maxD)
                return "ERROR: minDiameterMm cannot exceed maxDiameterMm";
            var (machine, refused) = MachineOf(machineType);
            if (refused != null) return refused;
            // no "fits" here: the facet routes ignore it, and the facets of the whole search would pass for
            // what fits one component (final review, 2026-10-22)
            var values = await api.GetFilterValues(new ComponentQuery(query, kit, classCode, family, machine, maker,
                coating, coolant, shank, minDiameterMm, maxDiameterMm, null, buildableOnly ? true : null,
                encyVersion), token);
            var reply = new StringBuilder();
            // the classes and the families take no class; the families keep to the machine whatever is given
            var byClass = ("classCode", IsGiven(classCode));
            var passedOver = PassedOver(classCode, family, machine);
            List("Classes (classCode)" + NotNarrowedBy([byClass, .. PassedOver(null, family, machine)]), values.Classes, s => $"{s.Title ?? s.Section} ({s.Section}): {s.Count}", reply);
            List("Families (family)" + NotNarrowedBy(byClass, ("family", IsGiven(family))), values.Families, s => $"{s.Title ?? s.Section}: {s.Count}", reply);
            List("Makers (maker)" + NotNarrowedBy([("maker", IsGiven(maker)), .. passedOver]), values.Makers, s => $"{s.Title ?? s.Section}: {s.Count}", reply);
            List("Coatings (coating)" + NotNarrowedBy([("coating", IsGiven(coating)), .. passedOver]), values.Coatings, s => $"{s.Title ?? s.Section}: {s.Count}", reply);
            List("Coolant through the tool (coolant)" + NotNarrowedBy([("coolant", IsGiven(coolant)), .. passedOver]), values.Coolant, s => $"{s.Title ?? s.Section} ({s.Section}): {s.Count}", reply);
            List("Shanks (shank)" + NotNarrowedBy([("shank", IsGiven(shank)), .. passedOver]), values.Shanks, s => $"{s.Title ?? s.Section} ({s.Section}): {s.Count}", reply);
            if (values.Diameters.Min is { } min && values.Diameters.Max is { } max)
                reply.AppendLine($"Diameters: Ø {Replies.Mm(min)}–{Replies.Mm(max)} mm"
                    + NotNarrowedBy([("minDiameterMm", minDiameterMm > 0), ("maxDiameterMm", maxDiameterMm > 0), .. passedOver]));
            if (reply.Length == 0) return await NoSuchKit(kit, token) ?? "Nothing matches these filters.";
            return reply.ToString().TrimEnd();
        });

    private static bool IsGiven(string? filter) => !string.IsNullOrWhiteSpace(filter);

    /**
     * The filters the site passes over: it goes by the class alone where one is given, else by the family, else by the
     * machine (KitController.classesFor). Unsaid, a list of every insert passed for the inserts of a mill.
     */
    private static (string Filter, bool Given)[] PassedOver(string? classCode, string? family, string? machine) =>
    [
        ("family", IsGiven(family) && IsGiven(classCode)),
        ("machineType", machine != null && (IsGiven(classCode) || IsGiven(family))),
    ];

    /**
     * The site leaves a filter out of its own list, for the other choices to show, and out of others where another decides.
     * Given one, the heading says the list is wider.
     */
    private static string NotNarrowedBy(params (string Filter, bool Given)[] filters)
    {
        string[] given = filters.Where(f => f.Given).Select(f => f.Filter).ToArray();
        return given.Length switch
        {
            0 => "",
            1 => " - not narrowed by " + given[0],
            _ => $" - not narrowed by {string.Join(", ", given[..^1])} or {given[^1]}",
        };
    }

    private static void List(string title, IReadOnlyList<SectionCount> values, Func<SectionCount, string> line, StringBuilder reply)
    {
        if (values.Count == 0) return;
        reply.AppendLine(title + ":");
        foreach (var v in values) reply.AppendLine("  " + line(v));
    }
}
