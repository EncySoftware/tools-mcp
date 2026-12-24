using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>
/// High-level CNC workflow tools: spindle-to-cutter assembly builder with gauge/rigidity/clearance checks,
/// side-by-side component comparison matrix, and warehouse shelf integrity audit.
/// </summary>
[McpServerToolType]
public partial class WorkflowTools(IToolsApi api, TokenProvider tokens)
{
    private const int MinCompareCount = 2;
    private const int MaxCompareCount = 4;
    private const int MaxIsoParamRows = 40;
    /** Less spare reach than this and a clearance check warns instead of passing. */
    private const double TightClearanceMm = 2.0;
    /** Lookups an audit runs at once on the caller's token, as ComponentTools.NamesOf does. */
    private const int ParallelLookups = 8;

    /*
     * A parameter as the API names it. Most catalogues give the ISO 13399 name, capitalised by the importer
     * ("Usable length", "Coating name"); Walter and Kennametal keep some of them as the bare code (LU, LCF). The
     * lookups ignore case; the name comes first, the code after it.
     */
    private static readonly string[] CuttingDiameterKeys = ["Cutting diameter", "DC", "Cutting diameter maximum", "DCX"];
    private static readonly string[] OverallLengthKeys = ["Overall length", "OAL"];
    private static readonly string[] UsableLengthKeys = ["Usable length", "LU"];
    private static readonly string[] CoatingKeys = ["Coating name", "COATING", "TCOAT"];
    private static readonly string[] GradeKeys = ["Grade manufacturers designation", "Grade identification", "GRADE", "GRD"];
    private static readonly string[] ShankKeys = ["Connection diameter machine side", "DCONMS", "ADINTMS", "CCMS", "CSMS", "SHANK"];
    /** A drill's reach as the site reads it (ency/DrillDimensions.reach): the shortest of these. */
    private static readonly string[] DrillReachKeys =
        ["Usable length", "Working length", "Maximum drilling depth", "Depth of cut maximum", "LU"];
    /** A mill's axial cutting length (DrillDimensions.millCutLength): the shortest of these. */
    private static readonly string[] MillCutKeys =
        ["Depth of cut maximum", "APMX", "Cutting length", "Cutting edge length", "Flute length", "Working length"];

    /** What the site keeps beside a part's parameters - its files, its maker's speeds and feeds - is not compared. */
    private static readonly HashSet<string> NotParameters = new(StringComparer.OrdinalIgnoreCase)
        { "3D model", "3D model detail", "Picture", "Drawing", "Speeds and feeds" };

    /**
     * ISO 13399's short codes and the names the API gives the same properties: the comparison folds Walter's and
     * Kennametal's codes into the rows the other makers spell out (importer/PropertyCodes, and the standard's own
     * names for the codes the importer leaves as they are).
     */
    private static readonly Dictionary<string, string> IsoNameOfCode = new(StringComparer.Ordinal)
    {
        ["DC"] = "Cutting diameter", ["DCX"] = "Cutting diameter maximum", ["APMX"] = "Depth of cut maximum",
        ["LU"] = "Usable length", ["LCF"] = "Length chip flute", ["OAL"] = "Overall length", ["LF"] = "Functional length",
        ["LPR"] = "Protruding length", ["LB"] = "Body length", ["LS"] = "Shank length", ["BD"] = "Body diameter",
        ["DN"] = "Neck diameter", ["DF"] = "Flange diameter", ["DCONMS"] = "Connection diameter machine side",
        ["DCONWS"] = "Connection diameter workpiece side", ["CCMS"] = "Connection code machine side",
        ["CCWS"] = "Connection code workpiece side", ["RE"] = "Corner radius", ["KAPR"] = "Tool cutting edge angle",
        ["SIG"] = "Point angle", ["ZEFP"] = "Peripheral effective cutting edge count", ["NOF"] = "Flute count",
        ["FHA"] = "Flute helix angle", ["CSP"] = "Coolant supply property", ["CNSC"] = "Coolant entry style code",
        ["COATING"] = "Coating name", ["TP"] = "Thread pitch", ["TD"] = "Thread diameter", ["HAND"] = "Hand of cut",
        ["IC"] = "Inscribed circle diameter", ["DMIN"] = "Minimum bore diameter", ["TSYC"] = "Tool style code",
    };

    /** Parameters that say whether coolant runs through the tool, yes or no, whatever letters a maker writes it in. */
    private static readonly HashSet<string> CoolantSupplyKeys = new(StringComparer.OrdinalIgnoreCase)
        { "Coolant supply property", "CSP", "COOLANT", "COOLANT_SUPPLY", "Coolant" };

    private static readonly string[] PreferredIsoOrder =
    [
        "Cutting diameter", "Cutting diameter maximum", "Depth of cut maximum", "Usable length", "Length chip flute",
        "Overall length", "Functional length", "Protruding length", "Body length", "LBX", "Shank length",
        "Connection diameter machine side", "Connection diameter workpiece side", "Body diameter", "BBD",
        "Neck diameter", "Flange diameter", "Corner radius", "CHW", "Tool cutting edge angle", "Point angle",
        "Peripheral effective cutting edge count", "ZNF", "Flute count", "Flute helix angle", "BHTA", "Hand",
        "Hand of cut", "Connection code machine side", "Connection code workpiece side", "ADINTMS", "CSMS",
        "Coolant supply property", "Coolant entry style code", "COOLANT", "Coating name",
        "Grade manufacturers designation", "Grade identification", "GRADE", "GRD", "MTP", "TCTR", "Thread pitch",
        "Thread diameter", "TDZ", "Inscribed circle diameter", "Minimum bore diameter", "Tool style code",
    ];

    /**
     * The words a magazine pocket or a turret station is written with, so that a place made only of them and numbers
     * reads as a pocket - and any other place as the machine the assembly stands at (web/AssemblySpec: a place is a
     * machine, a magazine pocket or a turret station).
     */
    private static readonly HashSet<string> PositionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "pocket", "pockets", "pkt", "slot", "place", "pos", "position", "station", "stn", "st", "turret", "tur",
        "revolver", "magazine", "mag", "drum", "chain", "disc", "disk", "atc", "tool", "spindle", "no", "nr", "number",
        "num", "upper", "lower", "left", "right", "front", "rear", "back", "main", "sub", "t", "p", "s",
        "platz", "magazin", "werkzeugplatz", "гнездо", "позиция", "поз", "магазин", "револьвер", "станция", "ячейка",
        "место",
    };

    /**
     * The pocket words that may follow a machine's name in one place - "DMU 50 pocket 12", "Okuma LB3000 turret 1".
     * Not the short ones: Haas ST-20 is a lathe, not station 20 of a Haas.
     */
    private static readonly HashSet<string> PocketAfterMachineWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "pocket", "pockets", "pkt", "slot", "place", "pos", "position", "station", "stn", "turret", "revolver",
        "magazine", "mag", "platz", "magazin", "werkzeugplatz", "гнездо", "позиция", "поз", "магазин", "револьвер",
        "станция", "ячейка", "место",
    };

    // A spindle's name inside a part's name, a plug label or the site's answer. The size must not run on into
    // more digits, and a name glued to a word before it (DISK40) is none. Digits are ASCII only: a full-width ４０ is
    // folded to 40 before these are tried, and nothing else reaches the number parser.
    [GeneratedRegex(@"(?<![A-Z0-9])HSK[\s\-_]*(?<f1>[ABCEFT])?[\s\-_]*(?<size>[0-9]{2,3})(?![0-9])(?<f2>[ABCEFT](?![A-Z]))?", RegexOptions.IgnoreCase)]
    private static partial Regex HskRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])(?:COROMANT[\s\-_]*)?CAPTO[\s\-_]*C?(?<size>[0-9]{1,2})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CaptoRegex();

    /** ISO 26623 names Capto by its flange: PSC63 is C6. */
    [GeneratedRegex(@"(?<![A-Z0-9])PSC[\s\-_]*(?<size>32|40|50|63|80|100)(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex PscRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])cap:C?(?<size>[0-9]{1,2})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CaptoKeyRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])C(?<size>3|4|5|6|8|10)(?=[-\s_]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CaptoShortRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])MAS[\s\-_]*(?:403[\s\-_]*)?B?BT[\s\-_]*(?<size>[0-9]{2,3})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex MasBtRegex();

    [GeneratedRegex(@"(?<![A-Z0-9])DIN[\s\-_]*69871[\s\-_]*(?:SK|AD\s*/\s*B|AD|A|B)?[\s\-_]*(?<size>[0-9]{2,3})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Din69871Regex();

    [GeneratedRegex(@"(?<![A-Z0-9])DIN[\s\-_]*2080[\s\-_]*(?:SK|NT|A)?[\s\-_]*(?<size>[0-9]{2,3})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Din2080Regex();

    [GeneratedRegex(@"(?<![A-Z0-9])(?<family>BBT|BT|CAT|SK|ISO|NT|VDI|BMT|KM)[\s\-_]*(?<size>[0-9]{2,3})(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex GenericSpindleRegex();

    /** What may stand beside a spindle's name and still leave it a name: "BT40 spindle", "Capto C6 coupling". */
    [GeneratedRegex(@"[\s\-_.,/()]+|\b(?:spindle|taper|steep|interface|coupling|connection|shank|machine)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SpindleFillerRegex();

    /** Our own kits' plug keys for a Capto coupling and a VDI shank. */
    [GeneratedRegex(@"^TmkCaptoConnection:Size=C(?<size>[0-9]{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex OwnCaptoKeyRegex();

    [GeneratedRegex(@"^vdi:(?<size>[0-9]+(?:\.[0-9]+)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex OwnVdiKeyRegex();

    /** The site's one spelling of a spindle's name (web/Spindles.normal): no spaces, dashes, underscores or dots. */
    [GeneratedRegex(@"[\s\-_.]")]
    private static partial Regex SiteSpellingRegex();

    [GeneratedRegex(@"^HSKA([0-9]+)$|^HSK([0-9]+)A$")]
    private static partial Regex SiteHskFormARegex();

    /** The digits ENCY reads a tool number from (Java's \d, ASCII only). */
    [GeneratedRegex(@"[0-9]+")]
    private static partial Regex DigitsRegex();

    /** A published size as the site's tool list reads one (ency/AssemblyTools.mm): 30, 30 mm, 12,5 mm, 0.5 in. */
    [GeneratedRegex(@"^\s*(?<value>-?[0-9]+(?:[.,][0-9]+)?)\s*(?<unit>mm|inch|in|"")?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex MeasureRegex();

    /** A number with whatever unit a maker writes after it, for telling two values the same: 22, 22 mm, 0.120 kg. */
    [GeneratedRegex(@"^\s*(?<value>[-+]?[0-9]+(?:[.,][0-9]+)?)\s*(?<unit>[a-z°""]*)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex QuantityRegex();

    /** The words and numbers of a place: "Pocket 12", "DMU 50", "P12". */
    [GeneratedRegex(@"\p{L}+|[0-9]+")]
    private static partial Regex PlaceTokenRegex();

    /** A cutter whose cutting length the tool list takes from its depth of cut or usable length alone. */
    [GeneratedRegex(@"\bcent(re|er)\s*drill|\bspot(ting)?\s*drill|\bcountersink|\bthread\s*mill|\btap(s|ping)?\b|\bream|\bball|\btorus|\bcorner\s*radius|\bbull\s*nose", RegexOptions.IgnoreCase)]
    private static partial Regex OtherShapeRegex();

    [GeneratedRegex(@"\bdrill", RegexOptions.IgnoreCase)]
    private static partial Regex DrillWordRegex();

    [GeneratedRegex(@"\bmill", RegexOptions.IgnoreCase)]
    private static partial Regex MillWordRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    // ------------------------------------------------------------------ 1. build_assembly_to_spindle

    /** The words for a part whose maker names nothing it goes into, the same in every tool. */
    internal const string NoHolderInterface =
        "the catalogue publishes no holder interface for this part, so tools.encycam.com cannot tell what holds it";

    /** What there is to do about it. A tool that compares published connections finds no holder of such a part, whatever holds it. */
    internal const string HolderBySize =
        "Take its shank or seat size from the maker's page or measure it, and choose the holder by that";

    /** Both, for a reply that has nothing else to say of what holds the part. */
    internal const string InterfaceNotPublished = "Interface not published: " + NoHolderInterface + ". " + HolderBySize;

    /** "mounts in a BT40 spindle": the site names what the chain ends on. "Mounts in the machine spindle" names nothing. */
    internal static bool NamesInterface(AssemblyChain? chain) =>
        chain?.StoppedBecause?.StartsWith("mounts in a ", StringComparison.Ordinal) == true;

    /**
     * Whether nothing holds this part because its maker publishes no machine side. The site says it "mounts in the
     * machine spindle", as if it stood there, or, since it was corrected, that the chain reaches none. The second is
     * also its answer for a part nothing here fits, so there it is asked whether the part names a connection at all.
     */
    internal static async Task<bool> PublishesNoInterface(IToolsApi api, string id, AssemblyChain? chain, string token) =>
        chain is { Steps.Count: 0 } && !NamesInterface(chain)
        && (chain.ReachesSpindle || (await Unpublished(api, [id], token)).Count > 0);

    /**
     * Those of the parts whose makers name no connection they stand on, by the site's own word for it (Connected). A part
     * without a main connection (PlugKey) need not be one: a square shank given by its size alone has none, and goes into
     * every block of that size. Where it cannot be looked up, no part is said to be one.
     */
    internal static async Task<HashSet<string>> Unpublished(IToolsApi api, IReadOnlyList<string> ids, string token)
    {
        var counts = await TryGetCounts(api, ids, token);
        return ids.Where(id => counts != null && counts.TryGetValue(id, out var n) && !n.Connected).ToHashSet();
    }

    /** What parts go into and take, null where the site did not say: it only adds to an answer, and must not cost it. */
    internal static async Task<IReadOnlyDictionary<string, CompatCounts>?> TryGetCounts(IToolsApi api, IReadOnlyList<string> ids, string token)
    {
        try { return await api.GetCompatCounts(ids, token); }
        catch (Exception e) when (e is ToolsHttpException or HttpRequestException or TaskCanceledException) { return null; }
    }

    [McpServerTool(Name = "build_assembly_to_spindle", ReadOnly = true), Description(
        "Builds a spindle-to-cutter tool assembly for a component from the chain tools.encycam.com finds for the requested " +
        "machine spindle (e.g. HSK-A63, BT40, CAT40, Capto C6, SK40). Where no chain ends on that spindle it says so, " +
        "shows the site's chain for any spindle instead and names the spindle that one reaches; where the catalogue " +
        "publishes no holder interface for the part it says that too. Estimates the assembled gauge length from the holders' " +
        "published lengths and what sticks out, rates stickout L/D (Standard <=3xD, Medium 3-5xD, Deep >5xD vibration warning), " +
        "checks an optional hole/pocket depth against the maker's usable length, and lists the parts spindle end first " +
        "with create_assembly / add_to_library hints.")]
    public Task<string> BuildAssemblyToSpindle(
        [Description("The cutting tool or component's id, from find_components")] string componentId,
        [Description("Target machine spindle or turret interface (e.g. HSK-A63, HSK63, BT40, CAT40, Capto C6, SK40, VDI40, BMT55); optional")]
        string? spindle = null,
        [Description("Explicit cutter overhang / stickout beyond holder nose in mm, for L/D and clearance check (optional)")]
        double? overhangMm = null,
        [Description("Target hole or pocket depth in mm for axial clearance verification (optional)")]
        double? holeOrPocketDepthMm = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(componentId) is not { } cid) return Ids.NotAComponent(componentId);
            if (overhangMm is { } ov && !IsPositive(ov)) return "ERROR: overhangMm must be positive";
            if (holeOrPocketDepthMm is { } dp && !IsPositive(dp)) return "ERROR: holeOrPocketDepthMm must be positive";

            string? requested = string.IsNullOrWhiteSpace(spindle) ? null : spindle.Trim();

            // The part, what it plugs into and the site's chain, at once. What it plugs into only adds detail: a
            // failure there costs the reply nothing.
            var detailTask = api.GetComponent(cid, token);
            var compatTask = TryGetCompat(cid, token);
            var askedTask = AskAssembly(cid, requested, token, tolerateFailure: false);
            await Task.WhenAll(detailTask, compatTask, askedTask);
            var detail = detailTask.Result;
            var compat = compatTask.Result;
            var (asked, refusal, _) = askedTask.Result;

            // A name the site does not know (its 400) is asked again as the site spells it: C6 and PSC63 are Capto C6,
            // DIN 69871 A40 is SK40. Only a name that is a spindle and nothing more is: "HSK63 form F" or
            // "ISO40 DIN 2080" says more than this tool can read, and is not guessed at.
            string? askedAs = requested;
            bool unreadable = false;
            string? retryName = null;
            string? retryFailure = null;
            bool retryRefused = false;
            if (requested != null && refusal != null)
            {
                var readAs = SpindleNamed(requested);
                unreadable = readAs == null;
                if (readAs?.ApiName is { } name && SiteSpelling(name) != SiteSpelling(requested))
                {
                    retryName = name;
                    var (again, refusedAgain, failedAgain) = await AskAssembly(cid, name, token, tolerateFailure: true);
                    if (again != null && refusedAgain == null && failedAgain == null)
                    {
                        asked = again;
                        askedAs = name;
                    }
                    retryFailure = failedAgain;
                    retryRefused = refusedAgain != null;
                }
            }

            // Only the site's answer for the spindle asked says a chain ends on it (web/Spindles.same, as
            // assemble_to_spindle trusts it). Where none does, the chain shown is the site's chain for any spindle -
            // if the site gives it: a failure there leaves the verdict standing.
            bool matched = requested != null && asked is { ReachesSpindle: true };
            AssemblyChain? shown = asked;
            string? fallbackFailure = null;
            if (requested != null && !matched)
                (shown, _, fallbackFailure) = await AskAssembly(cid, null, token, tolerateFailure: true);

            if (detail == null && compat == null && asked == null && shown == null)
                return NoComponent(cid);
            bool fitsAsked = requested == null || matched;
            string? reached = ReachedOf(shown);

            var steps = shown?.Steps ?? [];
            bool reachedSpindle = shown?.ReachesSpindle == true;
            // The site names the interface a chain ends on ("mounts in a BT40 spindle"). Its walk says "mounts in the
            // machine spindle" where the part at the top publishes no plug key at all (KitController.assembly): no
            // interface anyone could check, so no direct mount and no gauge length on the strength of it.
            bool namesInterface = NamesInterface(shown) || (steps.Count == 0 && !string.IsNullOrWhiteSpace(compat?.PlugKey));
            bool noInterface = await PublishesNoInterface(api, cid, shown, token);
            bool unnamedTop = reachedSpindle && steps.Count > 0 && !namesInterface;
            bool mountsDirectly = reachedSpindle && steps.Count == 0 && namesInterface;

            // Spindle end first: the site lists the chain from the part up, the cutter's holder first.
            var parts = new List<ChainPart>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cid };
            for (int i = steps.Count - 1; i >= 0; i--)
            {
                var step = steps[i];
                if (!seen.Add(step.Component.Id)) continue;
                string role = i < steps.Count - 1 ? "Adapter / Collet"
                    : unnamedTop ? "Spindle Holder (interface not published)"
                    : reachedSpindle ? "Spindle Holder" : "Holder (chain stops here)";
                parts.Add(new ChainPart(role, step.Component, step.Component.Id, step.Alternatives));
            }
            // a part mounts directly only in the spindle it was asked for: never on the strength of another one's chain
            bool directMount = fitsAsked && mountsDirectly;
            parts.Add(new ChainPart(directMount ? "Direct-Mount Tool" : "Cutter / Tool", detail?.Component, cid, null));

            // the holders as the tool list reads them, nearest the cutter first
            var holders = steps.Select(s => s.Component)
                .Where(c => !string.Equals(c.Id, cid, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var holderDetails = await Task.WhenAll(holders.Select(h => TryGetComponent(h.Id, token)));
            var stack = StackOf(holders, holderDetails);

            var cutter = detail?.Component;
            var cutterParams = MergeParams(detail?.Params, compat?.Params);
            double? cutterDia = Mm(cutterParams, "Cutting diameter", "DC") ?? FinitePositive(cutter?.DiameterMm)
                ?? Mm(cutterParams, "Cutting diameter maximum", "DCX");
            // the tool's own reach, the maker's: a drill's as the site reads it, any other cutter's usable length
            var reach = ShortestOf(cutterParams, ShapeOf(cutter) == "Drill" ? DrillReachKeys : UsableLengthKeys);
            var stickout = StickoutOf(overhangMm, cutterParams, cutter, stack, mountsDirectly);

            // The gauge length: the holders below the mounting point and what sticks out.
            double? gauge = null;
            bool gaugeExact = false;
            string gaugeNote;
            if (shown == null)
                gaugeNote = "there is no chain to add up";
            else if (noInterface)
                gaugeNote = "the catalogue publishes no holder interface for this part";
            else if (!reachedSpindle)
                gaugeNote = "the chain reaches no spindle";
            else if (stickout == null)
                gaugeNote = "the cutter publishes no overall length - give `overhangMm`";
            else if (steps.Count == 0)
            {
                gauge = stickout.Mm;
                gaugeExact = stickout.Given;
                gaugeNote = $"mounts directly: {Replies.Mm(stickout.Mm)} mm ({stickout.Note})";
            }
            else if (stack.Missing.Count > 0)
                gaugeNote = $"{stack.Missing.Count} holder part(s) publish no length ({string.Join(", ", stack.Missing)})";
            else
            {
                gauge = Math.Round(stack.LengthMm + stickout.Mm, 3);
                gaugeExact = stack.Exact && stack.ErChucks.Count == 0 && stickout.Given;
                gaugeNote = $"holders {Replies.Mm(stack.LengthMm)} mm ({string.Join("; ", stack.Notes)}) + stickout "
                            + $"{Replies.Mm(stickout.Mm)} mm ({stickout.Note})";
                if (!stack.Exact)
                    gaugeNote += ". A holder without a published functional length is counted by its overall length, "
                                 + "shank in the spindle included: the real gauge length is shorter";
                foreach (string chuck in stack.ErChucks)
                    gaugeNote += $". {chuck} is an ER collet chuck: the front of its nut can stand 6 to 21 mm beyond the length counted here";
            }

            // whether the chain for any spindle stands on the spindle asked, by this tool's reading of the two names:
            // where the site could not be asked again, it may - and the reply must not say it does not
            bool? shownIsAsked = !fitsAsked && SpindleNamed(requested) is { } want && SpindleOf(reached) is { } got
                ? got.ClampsLike(want)
                : null;

            string cutterName = cutter?.Name ?? cid;
            var sb = new StringBuilder();
            sb.AppendLine($"## Assembly to Spindle: {cutterName} [id {cid}]");
            sb.AppendLine();

            if (requested != null)
            {
                bool renamed = !string.Equals(askedAs, requested, StringComparison.Ordinal);
                string spelled = renamed ? $" (tools.encycam.com does not know `{requested}`; asked as `{askedAs}`)" : "";
                if (matched)
                    sb.AppendLine($"- **Spindle**: **{reached ?? askedAs}** — matched requested `{requested}`{spelled}"
                                  + (reached == null && asked!.StoppedBecause is { Length: > 0 } on ? $": {on}" : ""));
                else
                {
                    if (asked == null && refusal != null)
                        sb.AppendLine($"- **Spindle**: requested `{requested}` is **not a spindle name tools.encycam.com knows** — {refusal}"
                                      + (unreadable ? "; nor can this tool read it as one: write the spindle alone, e.g. HSK-F63, SK40, Capto C6" : "")
                                      + (retryFailure != null ? $"; asking again as `{retryName}` failed ({retryFailure})" : "")
                                      + (retryRefused ? $"; `{retryName}` was refused too" : ""));
                    else
                        sb.AppendLine($"- **Spindle**: requested `{requested}`{spelled} was **not reached** — "
                                      + (asked?.StoppedBecause is { Length: > 0 } why ? why : "no chain from here reaches it"));
                    if (fallbackFailure != null)
                        sb.AppendLine($"- **Chain shown instead**: unavailable — the site's chain for any spindle could not be fetched ({fallbackFailure})");
                    else if (noInterface)
                        sb.AppendLine($"- **Chain shown instead**: none — {NoHolderInterface} (the site: {shown!.StoppedBecause})");
                    else if (reachedSpindle)
                        sb.AppendLine($"- **Chain shown instead**: the site's chain for any spindle — {shown!.StoppedBecause ?? "mounts in the machine"} — "
                                      + shownIsAsked switch
                                      {
                                          true => $"which reads as the requested `{requested}` by name, though the site did not confirm the chain for it",
                                          false => $"which is **not** the requested `{requested}`",
                                          null => $"which this tool cannot compare with the requested `{requested}`",
                                      });
                    else if (shown != null)
                        sb.AppendLine($"- **Chain shown instead**: the site's chain for any spindle reaches none either — {shown.StoppedBecause ?? "it stops"}");
                }
            }
            else if (noInterface)
                sb.AppendLine($"- **Spindle**: **not known** — {NoHolderInterface} (its answer: {shown!.StoppedBecause})");
            else if (unnamedTop)
                sb.AppendLine($"- **Spindle**: **not named** — the chain ends at `{steps[^1].Component.Name}`, which publishes no spindle interface (the site: {shown!.StoppedBecause})");
            else if (reachedSpindle)
                sb.AppendLine($"- **Spindle**: **{reached ?? "reached"}** — {shown!.StoppedBecause}");
            else
                sb.AppendLine($"- **Spindle**: **Not reached** — {shown?.StoppedBecause ?? "no compatible holder chain found"}");

            string gaugeOf = fitsAsked ? "Assembled Gauge Length" : shown == null ? "Gauge Length" : "Gauge Length of the Chain Shown";
            sb.AppendLine(gauge is { } gl
                ? $"- **{gaugeOf} (estimate)**: **{Replies.Mm(gl)} mm** — {gaugeNote}"
                : $"- **{gaugeOf}**: Unknown — {gaugeNote}");

            // L/D: what sticks out of the holder against the cutting diameter
            if (stickout != null && cutterDia is { } diaVal)
            {
                double ld = stickout.Mm / diaVal;
                string ldRating = ld <= 3.0
                    ? "Standard (≤3×D) — rigid"
                    : ld <= 5.0
                        ? "Medium (3–5×D) — moderate deflection risk"
                        : "Deep (>5×D) — **WARNING: vibration / chatter risk**; reduce radial engagement or use a shorter/damped holder";
                sb.AppendLine(double.IsFinite(ld)
                    ? $"- **Effective Overhang & Rigidity**: {Replies.Mm(stickout.Mm)} mm ({stickout.Note}) / Ø{Replies.Mm(diaVal)} mm → **L/D = {Fmt(ld, 2)}** — {ldRating}"
                    : $"- **Effective Overhang & Rigidity**: {Replies.Mm(stickout.Mm)} mm ({stickout.Note}); L/D out of numeric range");
            }
            else if (stickout != null)
                sb.AppendLine($"- **Effective Overhang**: {Replies.Mm(stickout.Mm)} mm ({stickout.Note}); L/D unavailable (cutting diameter unknown)");
            else
                sb.AppendLine("- **Effective Overhang & Rigidity**: Unknown (no overall length published; provide `overhangMm` for L/D calculation)");

            if (holeOrPocketDepthMm is { } depth)
                sb.AppendLine(ClearanceLine(depth, reach, overhangMm));

            sb.AppendLine();
            sb.AppendLine(fitsAsked
                ? "### Spindle-to-Cutter Assembly Table"
                : shown == null || steps.Count == 0
                    ? $"### Spindle-to-Cutter Assembly Table (the part alone — no chain to `{requested}`)"
                    : $"### Spindle-to-Cutter Assembly Table (chain for any spindle — not `{requested}`)");
            sb.AppendLine();
            sb.AppendLine("| # | Role | Name | Maker | Component ID | Diameter (mm) | Length (mm) | Alternatives |");
            sb.AppendLine("|---|---|---|---|---|---:|---:|---:|");
            for (int i = 0; i < parts.Count; i++)
            {
                var (role, comp, fallbackId, alts) = parts[i];
                string id = comp?.Id ?? fallbackId;
                bool isCutterRow = i == parts.Count - 1;
                double? rowDia = FinitePositive(comp?.DiameterMm) ?? (isCutterRow ? cutterDia : null);
                double? rowLen = FinitePositive(comp?.LengthMm) ?? (isCutterRow ? Mm(cutterParams, OverallLengthKeys) : null);
                string diaStr = rowDia is { } d ? Replies.Mm(d) : "—";
                string lenStr = rowLen is { } l ? Replies.Mm(l) : "—";
                string altStr = alts is { } a ? $"+{a}" : "—";
                sb.AppendLine($"| {i + 1} | {Cell(role)} | {Cell(comp?.Name ?? id)} | {Cell(comp?.Maker ?? "—")} | `{id}` | {diaStr} | {lenStr} | {altStr} |");
            }

            var nonPullable = parts.Where(p => p.Comp is { Pullable: false }).ToList();
            if (nonPullable.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"- **Note**: {nonPullable.Count} part(s) marked non-pullable ({string.Join(", ", nonPullable.Select(p => p.Comp!.Name))}) cannot go into an ENCY `.mKit` directly.");
            }

            if (!fitsAsked || !reachedSpindle || noInterface)
            {
                // holders this part goes into whose names say the spindle asked: a lead to check, not a chain the site made
                var asking = requested == null ? null : SpindleNamed(requested);
                List<Component> named = asking == null ? [] : (compat?.PlugsInto ?? [])
                    .Where(h => SpindleOf(h.Name) is { } hs && hs.ClampsLike(asking))
                    .Take(3)
                    .ToList();
                if (named.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"### Holders that take this part and are named for `{requested}`");
                    sb.AppendLine("By their names only, not a chain the site confirmed: check one with `assemble_to_spindle` before using it.");
                    foreach (var h in named)
                        sb.AppendLine($"- {Replies.Line(h)}");
                }
                else if (compat is { PlugsIntoTotal: > 0 })
                {
                    sb.AppendLine();
                    sb.AppendLine($"- **Compatibility**: plugs into {compat.PlugsIntoTotal} holder(s) ({compat.PlugLabel ?? compat.PlugKey ?? "interface"}); inspect with `what_fits(\"{cid}\", \"holders\")`.");
                }
            }

            var idList = string.Join(", ", parts.Select(p => $"\"{p.Comp?.Id ?? p.FallbackId}\""));
            // a gauge length goes in only where it is the caller's stickout on holders that publish their functional
            // length: the tool list takes it as measured and takes the holders' lengths off it to find the stickout. Never
            // with an ER chuck: the list counts it to the front of its nut, which the maker's functional length may not reach
            string gaugeArg = fitsAsked && gaugeExact && gauge is { } g && g > 0 && g <= 1000
                ? $", gaugeLengthMm={Replies.Mm(g)}"
                : "";

            sb.AppendLine();
            sb.AppendLine("### Next Steps");
            if (noInterface)
                sb.AppendLine($"- The catalogue publishes no holder interface for this part. {HolderBySize}: check_fit cannot tell for this part. Save the assembly with that holder in it.");
            else if (!fitsAsked)
                sb.AppendLine(!reachedSpindle
                    ? $"- No chain to `{requested}` was found: find a `{requested}` holder or adaptor (`what_fits`, `find_adapter_chain`) before saving these parts."
                    : shownIsAsked == true
                        ? $"- These parts are the site's chain for any spindle ({shown!.StoppedBecause}); the site did not confirm it for `{requested}`: check it with `assemble_to_spindle` before saving them."
                        : $"- These parts are the site's chain for any spindle ({shown!.StoppedBecause}), not `{requested}`: find a `{requested}` holder or adaptor (`what_fits`, `find_adapter_chain`) before saving them.");
            sb.AppendLine($"- Save as built assembly: `create_assembly(id=\"<libraryId>\", componentIds=[{idList}], number=\"T1\"{gaugeArg})`");
            bool erChuck = gauge != null && stack.ErChucks.Count > 0;
            if (fitsAsked && gaugeArg.Length == 0)
                sb.AppendLine($"- `gaugeLengthMm` is left out: "
                              + (erChuck ? "the chain has an ER collet chuck, whose nut can stand further out than the length counted"
                                  : gauge == null ? gaugeNote : "the figure above is an estimate")
                              + ". Measure the assembled tool on a presetter and pass it"
                              + (noInterface || erChuck ? "." : ", or give `overhangMm` for holders that publish their functional length."));
            sb.AppendLine($"- Or add loose parts to a shelf: `add_to_library(id=\"<libraryId>\", componentIds=[{idList}])`");

            return sb.ToString().TrimEnd();
        });

    // ------------------------------------------------------------------ 2. compare_components

    [McpServerTool(Name = "compare_components", ReadOnly = true), Description(
        "Side-by-side comparison matrix of 2 to 4 catalogue components (comma, semicolon, or newline-separated component IDs). " +
        "Fetches component specifications, compatibility/coupling, ISO 13399 parameters, and optional shop cutting stats in parallel, " +
        "compares every parameter (a maker's ISO code and the name another maker spells out share one row; 22 and 22 mm are equal), " +
        "marks differing rows with ⚡ - first, where the table is cut - and summarizes key differences.")]
    public Task<string> CompareComponents(
        [Description("2 to 4 component IDs separated by commas, semicolons, or newlines")] string componentIds) =>
        Replies.WithToken(tokens, async token =>
        {
            var (ids, parseError) = ParseCompareIds(componentIds);
            if (parseError != null) return parseError;

            // Details, compatibility and the shop's stats for all of them at once; compatibility and stats only add
            // rows, so a failure of either leaves the comparison standing.
            var fetched = await Task.WhenAll(ids.Select(async id =>
            {
                var detailTask = api.GetComponent(id, token);
                var compatTask = TryGetCompat(id, token);
                var statsTask = TryGetCuttingStats(id, token);
                await Task.WhenAll(detailTask, compatTask, statsTask);
                return (Id: id, Detail: detailTask.Result, Compat: compatTask.Result, Stats: statsTask.Result);
            }));

            var missing = fetched.Where(f => f.Detail == null && f.Compat == null).Select(f => f.Id).ToList();
            if (missing.Count == 1) return NoComponent(missing[0]);
            if (missing.Count > 1)
                return $"ERROR: components not found or inaccessible in your catalogues: {string.Join(", ", missing)}";

            var items = fetched.Select(f =>
            {
                var merged = MergeParams(f.Detail?.Params, f.Compat?.Params);
                var c = f.Detail?.Component;
                string name = c?.Name ?? FirstParam(merged, "NAME", "DESIGNATION") ?? f.Id[..8];
                string maker = c?.Maker ?? FirstParam(merged, "MAKER", "MANUFACTURER", "BRAND") ?? "—";
                string typeKind = (c?.Kind, c?.Section) switch
                {
                    ({ Length: > 0 } k, { Length: > 0 } s) => $"{k} ({s})",
                    ({ Length: > 0 } k, _) => k,
                    (_, { Length: > 0 } s) => s,
                    _ => FirstParam(merged, "KIND", "CLASS", "SECTION") ?? "—",
                };
                string dia = FinitePositive(c?.DiameterMm) is { } d
                    ? Replies.Mm(d) + " mm"
                    : FormatParamWithUnit(FirstParam(merged, [.. CuttingDiameterKeys, "DIAMETER"]), "mm");
                string oal = FinitePositive(c?.LengthMm) is { } l
                    ? Replies.Mm(l) + " mm"
                    : FormatParamWithUnit(FirstParam(merged, [.. OverallLengthKeys, "LENGTH"]), "mm");
                string shank = f.Compat?.PlugLabel
                    ?? f.Compat?.PlugKey
                    ?? FirstParam(merged, ShankKeys)
                    ?? "—";
                string coating = FirstParam(merged, CoatingKeys) ?? "—";
                string grade = FirstParam(merged, GradeKeys) ?? "—";
                string coolant = CoolantOf(merged);
                string step3d = c != null ? (c.Model ? "Yes" : "No") : "—";
                long? setups = ExtractTotalSetups(f.Stats);
                string statsSummary = setups is > 0 ? $"{setups} setup{(setups == 1 ? "" : "s")}" : "—";

                return new ComparedComponent(f.Id, name, maker, typeKind, dia, oal, shank, coating, grade, coolant, step3d,
                    setups, statsSummary, IsoRowsOf(merged));
            }).ToList();

            var differences = new List<string>();
            var sb = new StringBuilder();
            sb.AppendLine($"## Component Comparison ({items.Count} components)");
            sb.AppendLine();
            sb.AppendLine("Legend: `⚡` marks rows where values differ across components.");
            sb.AppendLine();

            sb.Append("| Specification |");
            foreach (var it in items) sb.Append($" {Cell(it.Name)} |");
            sb.AppendLine();
            sb.Append("|---|");
            for (int i = 0; i < items.Count; i++) sb.Append("---|");
            sb.AppendLine();

            void AppendRow(string label, Func<ComparedComponent, string> selector, bool trackDiff = true)
            {
                var values = items.Select(selector).ToList();
                bool differs = trackDiff && ValuesDiffer(values, label);
                string displayLabel = differs ? $"⚡ {label}" : label;
                sb.Append($"| {Cell(displayLabel)} |");
                foreach (string v in values) sb.Append($" {Cell(v)} |");
                sb.AppendLine();
                if (differs)
                {
                    var pairs = items.Select((it, idx) => $"{it.Name}: {values[idx]}");
                    differences.Add($"- **{label}**: {string.Join(" vs ", pairs)}");
                }
            }

            AppendRow("Component ID", x => $"`{x.Id}`", trackDiff: false);
            AppendRow("Maker", x => x.Maker);
            AppendRow("Type / Kind", x => x.TypeKind);
            AppendRow("Diameter (DC)", x => x.Diameter);
            AppendRow("Length (OAL)", x => x.Length);
            AppendRow("Shank / Coupling", x => x.Shank);
            AppendRow("Coating", x => x.Coating);
            AppendRow("Grade", x => x.Grade);
            AppendRow("Coolant", x => x.Coolant);
            AppendRow("3D STEP Model", x => x.Step3d);
            if (items.Any(i => i.Setups is > 0))
                AppendRow("Shop Cutting Stats", x => x.StatsSummary);

            int notShownDiffering = 0;
            var allParamKeys = items
                .SelectMany(i => i.Params.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (allParamKeys.Count > 0)
            {
                var preferredRank = PreferredIsoOrder
                    .Select((k, idx) => (k, idx))
                    .ToDictionary(x => x.k, x => x.idx, StringComparer.OrdinalIgnoreCase);

                var orderedKeys = allParamKeys
                    .OrderBy(k => preferredRank.TryGetValue(k, out int r) ? r : int.MaxValue)
                    .ThenBy(k => k, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string ValueOf(ComparedComponent x, string key) =>
                    x.Params.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : "—";

                // every parameter is compared; where the table must be cut, the ones that differ go first
                var differing = orderedKeys
                    .Where(k => ValuesDiffer(items.Select(x => ValueOf(x, k)).ToList(), k))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var shownKeys = orderedKeys.Count <= MaxIsoParamRows
                    ? orderedKeys
                    : orderedKeys.Where(differing.Contains)
                        .Concat(orderedKeys.Where(k => !differing.Contains(k)))
                        .Take(MaxIsoParamRows)
                        .ToList();
                var shownSet = shownKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                notShownDiffering = differing.Count(k => !shownSet.Contains(k));

                sb.AppendLine();
                sb.AppendLine("### ISO 13399 Parameters");
                sb.AppendLine();
                sb.Append("| Parameter |");
                foreach (var it in items) sb.Append($" {Cell(it.Name)} |");
                sb.AppendLine();
                sb.Append("|---|");
                for (int i = 0; i < items.Count; i++) sb.Append("---|");
                sb.AppendLine();

                foreach (string key in shownKeys)
                    AppendRow(key, x => ValueOf(x, key));

                int notShown = orderedKeys.Count - shownKeys.Count;
                if (notShown > 0)
                    sb.AppendLine($"\n*({notShown} more parameter{(notShown == 1 ? "" : "s")} not shown: "
                                  + (notShownDiffering == 0
                                      ? "all of them match.)*"
                                      : $"{notShownDiffering} of them differ.)*"));
            }

            sb.AppendLine();
            sb.AppendLine("### Key Differences");
            if (differences.Count == 0 && notShownDiffering == 0)
                sb.AppendLine("- All compared specifications and ISO 13399 parameters match.");
            else
            {
                foreach (string diff in differences)
                    sb.AppendLine(diff);
                if (notShownDiffering > 0)
                    sb.AppendLine($"- …and {notShownDiffering} more differing parameter{(notShownDiffering == 1 ? "" : "s")} not shown in the table.");
            }

            return sb.ToString().TrimEnd();
        });

    // ------------------------------------------------------------------ 3. audit_warehouse_shelf

    [McpServerTool(Name = "audit_warehouse_shelf", ReadOnly = true), Description(
        "Audits a warehouse library/shelf (by shelf ID or exact/partial shelf name from list_libraries) for: " +
        "T-number and pocket collisions on each machine (T1, 1 and 01 are one number, as ENCY reads it; the machine is " +
        "the assembly's setup machine, or its place where the place names a machine rather than a pocket), missing or " +
        "broken catalogue items, spindle mismatches against an optional targetSpindle (e.g. HSK-A63, BT40, MAIN - aliases " +
        "the site treats as one spindle, such as SK40 and ISO40, match), and duplicate tools on each machine: the same " +
        "cutting tool or the same whole assembly twice (a holder several assemblies share, or an insert several holders " +
        "carry, is no duplicate; one cutter with different inserts is named with them). Returns a Markdown audit scorecard " +
        "(PASS / WARNINGS / ISSUES FOUND) with actionable findings.")]
    public Task<string> AuditWarehouseShelf(
        [Description("Shelf ID or exact/partial shelf name from list_libraries")] string library,
        [Description("Optional target spindle interface (e.g. HSK-A63, BT40, SK40, Capto C6, MAIN, SUB) to verify assemblies against")]
        string? targetSpindle = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (string.IsNullOrWhiteSpace(library))
                return "ERROR: specify a shelf ID or name (see list_libraries)";

            var (shelf, resolveError) = await ResolveLibrary(library.Trim(), token);
            if (resolveError != null) return resolveError;

            string? target = string.IsNullOrWhiteSpace(targetSpindle) ? null : targetSpindle.Trim();

            var assemblies = new List<(LibraryItem Item, LibraryAssembly Assembly)>();
            var looseCatalogue = new List<LibraryItem>();
            var looseCustom = new List<LibraryItem>();

            foreach (var item in shelf!.Items)
            {
                if (item.Assembly != null) assemblies.Add((item, item.Assembly));
                else if (item.Custom != null) looseCustom.Add(item);
                else looseCatalogue.Add(item);
            }

            // where each assembly stands: the machine its setup names, else the one its place names
            var standing = assemblies.Select(a => (a.Item, a.Assembly, Stand: StandOf(a.Assembly))).ToList();
            var machineNames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (_, _, stand) in standing)
                if (stand.MachineName != null) machineNames.TryAdd(stand.Machine, stand.MachineName);
            string OnMachine(string machine) => machine.Length > 0 ? $" on `{machineNames[machine]}`" : "";

            // lookups on the caller's token, a few at a time: a shelf of 150 assemblies must not open 150 requests at once
            using var gate = new SemaphoreSlim(ParallelLookups);
            async Task<T> Gated<T>(Func<Task<T>> call)
            {
                await gate.WaitAsync();
                try { return await call(); }
                finally { gate.Release(); }
            }

            // 1. T numbers and pockets, one machine at a time: two machines each have a T1 of their own. A number is
            //    the tool number ENCY writes, its first integer; a place that names the machine is no pocket.
            var collisions = new List<string>();
            var byNumber = new Dictionary<(string Machine, string Number), List<string>>();
            var byPlace = new Dictionary<(string Machine, string Place), List<(string Display, string Label)>>();

            foreach (var (item, asm, stand) in standing)
            {
                string asmLabel = FormatAssemblyLabel(item, asm);
                if (ToolNumberOf(asm.Number) is { } number)
                {
                    if (!byNumber.TryGetValue((stand.Machine, number), out var list))
                        byNumber[(stand.Machine, number)] = list = [];
                    list.Add(asmLabel);
                }
                if (stand.Pocket is { } pocket)
                {
                    string place = NormalizePlace(pocket);
                    if (!byPlace.TryGetValue((stand.Machine, place), out var list))
                        byPlace[(stand.Machine, place)] = list = [];
                    list.Add((pocket, asmLabel));
                }
            }

            foreach (var ((machine, number), group) in byNumber.Where(kv => kv.Value.Count > 1)
                         .OrderBy(kv => kv.Key.Machine, StringComparer.Ordinal)
                         .ThenBy(kv => kv.Key.Number.Length).ThenBy(kv => kv.Key.Number, StringComparer.Ordinal))
            {
                collisions.Add($"**T-number collision `T{number}`**{OnMachine(machine)} ({group.Count} assemblies): {string.Join("; ", group)} — ENCY numbers each tool {number}; renumber with `update_assembly`.");
            }

            foreach (var ((machine, _), group) in byPlace.Where(kv => kv.Value.Count > 1)
                         .OrderBy(kv => kv.Key.Machine, StringComparer.Ordinal).ThenBy(kv => kv.Key.Place, StringComparer.Ordinal))
            {
                collisions.Add($"**Pocket / place collision `{group[0].Display}`**{OnMachine(machine)} ({group.Count} assemblies): {string.Join("; ", group.Select(g => g.Label))} — reassign pocket with `update_assembly`.");
            }

            // 2. Missing / broken catalogue items
            var missingIssues = new List<string>();
            foreach (var item in looseCatalogue)
            {
                if (string.IsNullOrWhiteSpace(item.Component))
                    missingIssues.Add($"Loose item **{item.Name ?? "(unnamed)"}** is unresolved (missing component ID) — remove or replace it.");
                else if (!item.Present)
                    missingIssues.Add($"Loose item **{item.Name ?? item.Component}** `[id {item.Component}]` is missing/withdrawn from the catalogue — use `find_shelf_replacements(\"{shelf.Id}\", \"{item.Component}\")`.");
            }

            foreach (var (item, asm) in assemblies)
            {
                string asmLabel = FormatAssemblyLabel(item, asm);
                if (asm.Parts.Count == 0)
                {
                    missingIssues.Add($"Assembly {asmLabel} has **0 parts** (broken assembly) — remove with `remove_from_library`.");
                    continue;
                }

                var brokenParts = new List<string>();
                foreach (var p in asm.Parts)
                {
                    if (p.Custom != null) continue;
                    if (string.IsNullOrWhiteSpace(p.Component))
                        brokenParts.Add($"{p.Name ?? "(unnamed part)"} (unresolved ID)");
                    else if (!p.Present)
                        brokenParts.Add($"{p.Name ?? p.Component} [id {p.Component}] (gone from catalogue)");
                }

                if (brokenParts.Count > 0)
                    missingIssues.Add($"Assembly {asmLabel} has missing/broken part(s): {string.Join(", ", brokenParts)} — check `find_shelf_replacements`.");
                else if (!item.Present)
                    missingIssues.Add($"Assembly {asmLabel} is flagged as missing/broken in the catalogue.");
            }

            // 3. Spindles, compared as the site compares them (web/Spindles.same): HSK-A, -C and -T clamp in one
            //    spindle, SK and ISO are one DIN 69871 taper, CAT, BT and NT each stand apart.
            var spindleMismatches = new List<string>();
            var spindleWarnings = new List<string>();
            string? lookupFailures = null;
            if (target != null && assemblies.Count > 0)
            {
                if (IsMainOrSub(target))
                {
                    foreach (var (item, asm) in assemblies)
                    {
                        string asmLabel = FormatAssemblyLabel(item, asm);
                        if (string.IsNullOrWhiteSpace(asm.Spindle))
                            spindleWarnings.Add($"Assembly {asmLabel} has no declared spindle (expected `{target}`) — set with `update_assembly`.");
                        else if (!string.Equals(asm.Spindle.Trim(), target, StringComparison.OrdinalIgnoreCase))
                            spindleMismatches.Add($"Assembly {asmLabel} declares spindle `{asm.Spindle}` (expected `{target}`).");
                    }
                }
                else if (SpindleNamed(target) is not { } wanted)
                {
                    spindleWarnings.Add($"`{target}` is not a spindle name this audit can read (e.g. HSK-A63, HSK-E50, SK40, ISO40, BT40, CAT40, NT40, Capto C6, VDI40, BMT55, KM63, MAIN, SUB) — spindles were not checked.");
                }
                else
                {
                    // the top holder's own connection, where the site codes it, says what it stands on better than a name
                    var lookups = assemblies
                        .Where(a => DeclaredInterfaceOf(a.Assembly) == null)
                        .Select(a => a.Assembly.Parts.FirstOrDefault())
                        .Where(top => top is { Present: true })
                        .Select(top => Ids.Of(top!.Component))
                        .OfType<string>()
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var looked = await Task.WhenAll(lookups.Select(id => Gated(async () => (Id: id, Answer: await LookUpCompat(id, token)))));
                    var compatByHolder = looked.ToDictionary(x => x.Id, x => x.Answer.Compat, StringComparer.OrdinalIgnoreCase);
                    var failedHolders = looked.Where(x => x.Answer.Failed).Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                    int onFailed = 0, readByName = 0;
                    foreach (var (item, asm) in assemblies)
                    {
                        string asmLabel = FormatAssemblyLabel(item, asm);
                        var (found, source) = InterfaceOf(asm, compatByHolder);
                        bool failed = DeclaredInterfaceOf(asm) == null
                                      && Ids.Of(asm.Parts.FirstOrDefault()?.Component) is { } topId && failedHolders.Contains(topId);
                        if (failed)
                        {
                            onFailed++;
                            if (found != null) readByName++;
                        }
                        if (found == null)
                            spindleWarnings.Add(failed
                                ? $"Assembly {asmLabel}: could not verify spindle interface against `{target}` — the site did not answer for its top holder's connection."
                                : $"Assembly {asmLabel}: could not verify spindle interface against `{target}` (no spindle taper found on top holder).");
                        else if (!found.ClampsLike(wanted))
                            spindleMismatches.Add($"Assembly {asmLabel}: {source} is `{found.Display}`, does not match target `{target}` (it does not clamp in that spindle).");
                    }
                    if (failedHolders.Count > 0)
                        lookupFailures = $"{failedHolders.Count} of {lookups.Count} top-holder connection lookups failed (the site was busy or did not answer); "
                                         + $"of the {onFailed} assembl{(onFailed == 1 ? "y" : "ies")} on those holders, {readByName} {(readByName == 1 ? "was" : "were")} checked by the holder's name only "
                                         + $"and {onFailed - readByName} could not be checked — run the audit again.";
                }
            }

            // 4. Duplicate tools, one machine at a time: the same cutting tool - the part an assembly cuts with, which
            //    its inserts stand behind - twice, in two assemblies or loose, and the same whole assembly twice. A
            //    holder several assemblies share is no duplicate, nor an insert several holders carry: the holder makes
            //    that tool. The same tool kept for two machines is each machine's own.
            var loose = looseCatalogue.Concat(looseCustom).ToList();
            var cutters = standing.Select(a => a.Assembly.CutterPart()).OfType<LibraryItem>().ToList();
            var repeated = cutters.Concat(loose).Select(ToolKeyOf)
                .OfType<string>()
                .GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // what each repeated cutter is: a pocket says it sits in one, and for an older site only the component's
            // class does (INS..., or NSC... for exchangeable drill heads)
            var toLookUp = cutters.Where(part => part.Seat == null)
                .Select(part => Ids.Of(part.Component))
                .OfType<string>()
                .Where(repeated.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var sections = (await Task.WhenAll(toLookUp.Select(id => Gated(async () => (Id: id, Detail: await TryGetComponent(id, token))))))
                .ToDictionary(x => x.Id, x => x.Detail?.Component.Section, StringComparer.OrdinalIgnoreCase);
            bool IsInsert(LibraryItem part) =>
                part.Seat != null
                || (Ids.Of(part.Component) is { } id && sections.TryGetValue(id, out var section) && !string.IsNullOrEmpty(section)
                    ? section.StartsWith("INS", StringComparison.OrdinalIgnoreCase)
                      || section.StartsWith("NSC", StringComparison.OrdinalIgnoreCase)
                    : part.Kind?.Contains("insert", StringComparison.OrdinalIgnoreCase) == true);

            // each use of a cutter: where it stands, and its inserts - none is known of a loose one
            var uses = new Dictionary<(string Machine, string Key),
                (string Name, string? Id, List<(string Where, IReadOnlyList<LibraryItem>? Inserts)> At)>();
            void Use(string machine, LibraryItem part, string where, IReadOnlyList<LibraryItem>? inserts = null)
            {
                if (ToolKeyOf(part)?.ToUpperInvariant() is not { } key) return;
                if (!uses.TryGetValue((machine, key), out var entry))
                    uses[(machine, key)] = entry = (ToolNameOf(part), Ids.Of(part.Component), []);
                entry.At.Add((where, inserts));
            }

            foreach (var item in loose)
                Use("", item, "loose");
            foreach (var (item, asm, stand) in standing)
                if (asm.CutterPart() is { } cutter && !IsInsert(cutter))
                    Use(stand.Machine, cutter, "in " + WhereOf(item, asm), asm.Inserts().ToList());

            var identical = standing
                .Select(a => (a.Item, a.Assembly, a.Stand.Machine, Key: SignatureOf(a.Assembly)))
                .Where(a => a.Key != null)
                .GroupBy(a => (a.Machine, Key: a.Key!.ToUpperInvariant()))
                .Where(g => g.Count() > 1)
                .Select(g => g.ToList())
                .ToList();
            var told = new HashSet<int>();

            var duplicates = new List<string>();
            foreach (var ((machine, key), (name, id, at)) in uses.Where(kv => kv.Value.At.Count > 1)
                         .OrderBy(kv => kv.Key.Machine, StringComparer.Ordinal)
                         .ThenByDescending(kv => kv.Value.At.Count)
                         .ThenBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase))
            {
                // identical assemblies share their cutter, so they are told on its line
                var same = new List<string>();
                for (int g = 0; g < identical.Count; g++)
                {
                    var group = identical[g];
                    if (group[0].Machine != machine
                        || !string.Equals(ToolKeyOf(group[0].Assembly.CutterPart()!), key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    told.Add(g);
                    same.Add($"{string.Join(" and ", group.Select(a => WhereOf(a.Item, a.Assembly)))} are the same whole assembly");
                }
                // with other inserts one body makes other tools, and each use is then named with its own
                bool differ = at.Where(u => u.Inserts != null).Select(u => InsertKeys(u.Inserts!))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
                var where = at.Select(u => !differ || u.Inserts == null ? u.Where
                    : u.Where + " with " + (u.Inserts.Count == 0 ? "no insert" : string.Join(" and ", u.Inserts.Select(ToolNameOf))));
                duplicates.Add($"**{name}**{(id != null ? $" `[id {id}]`" : "")} appears {at.Count}×{OnMachine(machine)}"
                               + $"{(differ ? " with different inserts" : "")} ({string.Join(", ", where)})"
                               + (same.Count > 0 ? $" — {string.Join("; ", same)}." : "."));
            }
            // the same whole assembly round an insert, which no cutter line names
            for (int g = 0; g < identical.Count; g++)
            {
                if (told.Contains(g)) continue;
                var group = identical[g];
                duplicates.Add($"**{group[0].Item.Name ?? "Assembly"}**: the same whole assembly {group.Count}×{OnMachine(group[0].Machine)} ({string.Join(", ", group.Select(a => "in " + WhereOf(a.Item, a.Assembly)))}).");
            }

            int totalIssues = collisions.Count + missingIssues.Count + spindleMismatches.Count;
            int totalWarnings = duplicates.Count + spindleWarnings.Count + (lookupFailures != null ? 1 : 0);
            string verdict = totalIssues > 0 ? "ISSUES FOUND"
                : totalWarnings > 0 ? "WARNINGS"
                : "PASS";

            var sb = new StringBuilder();
            sb.AppendLine($"## Warehouse Shelf Audit: {shelf.Name} [id {shelf.Id}]");
            sb.AppendLine();
            sb.AppendLine($"**Scorecard: {verdict}**");
            sb.AppendLine();
            sb.AppendLine("| Metric | Count |");
            sb.AppendLine("|---|---:|");
            sb.AppendLine($"| Total shelf entries | {shelf.Items.Count} ({assemblies.Count} assemblies, {looseCatalogue.Count} loose items, {looseCustom.Count} custom) |");
            sb.AppendLine($"| Pocket / T-number collisions | {collisions.Count} |");
            sb.AppendLine($"| Missing / broken catalogue items | {missingIssues.Count} |");
            if (target != null)
                sb.AppendLine($"| Spindle mismatches (`{Cell(target)}`) | {spindleMismatches.Count}{(spindleWarnings.Count > 0 ? $" (+{spindleWarnings.Count} unverified)" : "")} |");
            sb.AppendLine($"| Duplicate tools | {duplicates.Count} |");

            if (shelf.Items.Count == 0)
            {
                sb.AppendLine();
                sb.AppendLine("Shelf is empty — no items or assemblies to audit.");
                return sb.ToString().TrimEnd();
            }

            if (collisions.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Pocket / T-Number Collisions");
                foreach (string c in collisions) sb.AppendLine("- " + c);
            }

            if (missingIssues.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Missing / Broken Catalogue Items");
                foreach (string m in missingIssues) sb.AppendLine("- " + m);
            }

            if (spindleMismatches.Count > 0 || spindleWarnings.Count > 0 || lookupFailures != null)
            {
                sb.AppendLine();
                sb.AppendLine($"### Spindle Compatibility (`{target}`)");
                foreach (string sm in spindleMismatches) sb.AppendLine("- **MISMATCH**: " + sm);
                foreach (string sw in spindleWarnings) sb.AppendLine("- **WARN**: " + sw);
                if (lookupFailures != null) sb.AppendLine("- **WARN**: " + lookupFailures);
            }

            if (duplicates.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Duplicate Tools");
                sb.AppendLine("The same cutting tool (the part an assembly cuts with) or loose entry more than once on one machine; holders that several assemblies share and inserts that several holders carry are not counted.");
                foreach (string d in duplicates) sb.AppendLine("- " + d);
            }

            if (totalIssues == 0 && totalWarnings == 0)
            {
                sb.AppendLine();
                sb.AppendLine("All checks passed: no T-number/pocket collisions, no missing catalogue items, no duplicate tools"
                    + (target != null ? $", and all assemblies match `{target}`." : "."));
            }

            return sb.ToString().TrimEnd();
        });

    // ------------------------------------------------------------------ Helpers

    private sealed record ComparedComponent(
        string Id, string Name, string Maker, string TypeKind, string Diameter, string Length,
        string Shank, string Coating, string Grade, string Coolant, string Step3d, long? Setups, string StatsSummary,
        Dictionary<string, string> Params);

    /** One row of the assembly table, spindle end first. */
    private sealed record ChainPart(string Role, Component? Comp, string FallbackId, long? Alternatives);

    /** The holders' share of the gauge length (see StackOf). */
    private sealed record HolderStack(double LengthMm, bool Exact, double? ClampingMm,
        IReadOnlyList<string> Notes, IReadOnlyList<string> Missing, IReadOnlyList<string> ErChucks);

    /** What sticks out of the holder, in mm: the caller's (Given) or an estimate. */
    private sealed record Stickout(double Mm, bool Given, string Note);

    /// <summary>
    /// A spindle or turret interface as the site compares them (web/Spindles.java same): one family and size, and
    /// the forms that clamp alike - HSK-A with -C and -T, HSK-B, -E and -F each alone; among the steep tapers SK and
    /// ISO (DIN 69871) together, NT (DIN 2080), CAT (ASME B5.50) and BT (MAS 403) each alone.
    /// </summary>
    internal sealed record SpindleInterface(string Family, string Form, int Size, string Display)
    {
        private string Group => Family == "HSK" && Form is "A" or "C" or "T" ? "A" : Form;

        /** Whether a holder on this interface clamps in a spindle of the other. */
        public bool ClampsLike(SpindleInterface other) => Family == other.Family && Size == other.Size && Group == other.Group;

        /** The name the site's spindle parameter takes for it (web/Spindles.interfaceOf). */
        public string? ApiName => Family switch
        {
            "HSK" when Form == "A" => $"HSK{Size}",
            "HSK" when Form.Length == 1 => $"HSK-{Form}{Size}",
            "SKG" => Form switch
            {
                "DIN69871" => $"SK{Size}",
                "DIN2080" => $"NT{Size}",
                "CAT" => $"CAT{Size}",
                "BT" => $"BT{Size}",
                _ => null,
            },
            "CAPTO" => $"Capto C{Size}",
            "VDI" or "BMT" or "KM" => Family + Size,
            _ => null,
        };
    }

    internal static (List<string> Ids, string? Error) ParseCompareIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ([], $"ERROR: compare_components requires {MinCompareCount} to {MaxCompareCount} component IDs");

        var tokens = raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var deduped = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string t in tokens)
        {
            if (Ids.Of(t) is not { } valid)
                return ([], Ids.NotAComponent(t));
            if (seen.Add(valid))
                deduped.Add(valid);
        }

        if (deduped.Count < MinCompareCount)
            return ([], $"ERROR: compare_components requires {MinCompareCount} to {MaxCompareCount} distinct component IDs (got {deduped.Count})");
        if (deduped.Count > MaxCompareCount)
            return ([], $"ERROR: compare_components supports at most {MaxCompareCount} distinct component IDs (got {deduped.Count})");
        return (deduped, null);
    }

    private async Task<(Library? Shelf, string? Error)> ResolveLibrary(string query, string token)
    {
        if (Ids.Of(query) is { } lid)
        {
            var direct = await api.GetLibrary(lid, token);
            return direct == null ? (null, $"ERROR: no library {lid} - see list_libraries") : (direct, null);
        }

        var all = await api.ListLibraries(token);
        if (all.Count == 0)
            return (null, "ERROR: no libraries yet - create_library makes one");

        var exact = all.Where(l => string.Equals(l.Name.Trim(), query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
        {
            var lib = await api.GetLibrary(exact[0].Id, token);
            return lib == null ? (null, $"ERROR: no library {exact[0].Id}") : (lib, null);
        }
        if (exact.Count > 1)
            return (null, $"ERROR: multiple shelves are named '{query}': {FormatShelfList(exact)} — pass the shelf ID instead");

        var partial = all.Where(l => l.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (partial.Count == 1)
        {
            var lib = await api.GetLibrary(partial[0].Id, token);
            return lib == null ? (null, $"ERROR: no library {partial[0].Id}") : (lib, null);
        }
        if (partial.Count > 1)
            return (null, $"ERROR: '{query}' is ambiguous and matches {partial.Count} shelves: {FormatShelfList(partial)} — be more specific or pass the shelf ID");

        return (null, $"ERROR: no shelf matching '{query}'. Available shelves: {FormatShelfList(all)}");
    }

    private static string FormatShelfList(IReadOnlyList<LibrarySummary> shelves) =>
        string.Join(", ", shelves.Select(s => $"'{s.Name}' [id {s.Id}]"));

    private async Task<JsonObject?> TryGetCuttingStats(string id, string token)
    {
        try { return await api.GetCuttingStats(id, token); }
        catch (ToolsHttpException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }

    private async Task<Compat?> TryGetCompat(string id, string token) => (await LookUpCompat(id, token)).Compat;

    /** What a part plugs into, and whether asking failed - a 429 or a 5xx is no answer, a 404 is one. */
    private async Task<(Compat? Compat, bool Failed)> LookUpCompat(string id, string token)
    {
        try { return (await api.GetCompat(id, token), false); }
        catch (ToolsHttpException) { return (null, true); }
        catch (HttpRequestException) { return (null, true); }
        catch (TaskCanceledException) { return (null, true); }
    }

    /** A holder's parameters only refine its length: without them the chain's own figures stand. */
    private async Task<ComponentDetail?> TryGetComponent(string id, string token)
    {
        try { return await api.GetComponent(id, token); }
        catch (ToolsHttpException) { return null; }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }

    /**
     * The site's chain to this spindle. Its 400 - a spindle name it does not know (KitController.assembly) - is its
     * refusal of the name, kept to tell the caller and to try the name as the site spells it. Any other failure fails
     * the reply, except where the caller can do without the answer: then it is told, not thrown.
     */
    private async Task<(AssemblyChain? Chain, string? Refusal, string? Failure)> AskAssembly(
        string id, string? spindle, string token, bool tolerateFailure)
    {
        try { return (await api.GetAssembly(id, spindle, token), null, null); }
        catch (ToolsHttpException e) when (spindle != null && e.Status == 400)
        {
            string reason = Replies.ServerMessage(e.Body);
            return (null, reason.Length > 0 ? reason : $"no spindle '{spindle}'", null);
        }
        catch (ToolsHttpException e) when (tolerateFailure)
        {
            string message = Replies.ServerMessage(e.Body);
            return (null, null, $"HTTP {e.Status}" + (message.Length > 0 ? $": {message}" : ""));
        }
        catch (HttpRequestException) when (tolerateFailure) { return (null, null, "the site did not answer"); }
        catch (TaskCanceledException) when (tolerateFailure) { return (null, null, "the site did not answer in time"); }
    }

    /** "mounts in a BT40 spindle" → "BT40 spindle": what a chain that reached the machine stands on, as the site says. */
    private static string? ReachedOf(AssemblyChain? chain)
    {
        if (chain is not { ReachesSpindle: true, StoppedBecause: { } on } || !on.StartsWith("mounts in ", StringComparison.Ordinal))
            return null;
        string rest = on["mounts in ".Length..];
        return rest.StartsWith("a ", StringComparison.Ordinal) ? rest[2..] : rest;
    }

    /** The site's one spelling of a spindle's name: upper case, no spaces or dashes, HSK's form A taken as read. */
    private static string SiteSpelling(string name)
    {
        string s = SiteSpellingRegex().Replace(name.ToUpperInvariant(), "");
        return SiteHskFormARegex().Replace(s, m => "HSK" + (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
    }

    /** The name to ask the site for this spindle by, or null where the text is not a spindle's name alone. */
    internal static string? ToApiSpindleName(string raw) => SpindleNamed(raw)?.ApiName;

    /** Full-width ４０ and other compatibility forms as their plain letters and digits. */
    private static string Folded(string text)
    {
        try { return text.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return text; }
    }

    /**
     * The spindle interface a text names - a part's name, a plug label, a plug key - or null. Of several in one name
     * the first is taken: a holder's name leads with what it mounts on.
     */
    internal static SpindleInterface? SpindleOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = Folded(text.Trim());
        return SpindleOfKey(s) ?? FirstSpindle(s)?.Interface;
    }

    /**
     * The spindle interface a spindle's name names, where the text is that name and nothing more ("HSK-A63",
     * "Capto C6 spindle"); null where anything else stands beside it - a form letter or another standard,
     * "HSK63 form F", "ISO40 DIN 2080" - for that says more than the first family found in it.
     */
    internal static SpindleInterface? SpindleNamed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string s = Folded(name.Trim());
        if (SpindleOfKey(s) is { } coded) return coded;
        if (FirstSpindle(s) is not { } first) return null;
        string rest = s.Remove(first.Index, first.Length);
        return SpindleFillerRegex().Replace(rest, "").Length == 0 ? first.Interface : null;
    }

    /** The leftmost spindle name in a text, and where it stands in it. */
    private static (SpindleInterface Interface, int Index, int Length)? FirstSpindle(string text)
    {
        (SpindleInterface Interface, int Index, int Length)? best = null;
        void Try(Match m, Func<Match, SpindleInterface?> read)
        {
            if (m.Success && (best == null || m.Index < best.Value.Index) && read(m) is { } found)
                best = (found, m.Index, m.Length);
        }

        Try(HskRegex().Match(text), m =>
        {
            string form = m.Groups["f1"].Success ? m.Groups["f1"].Value : m.Groups["f2"].Success ? m.Groups["f2"].Value : "A";
            return Hsk(form.ToUpperInvariant(), Size(m));
        });
        Try(CaptoRegex().Match(text), m => Capto(Size(m)));
        Try(PscRegex().Match(text), m => Capto(Size(m) switch { 32 => 3, 40 => 4, 50 => 5, 63 => 6, 80 => 8, _ => 10 }));
        Try(CaptoKeyRegex().Match(text), m => Capto(Size(m)));
        Try(MasBtRegex().Match(text), m => SteepTaper("BT", Size(m), "BT"));
        Try(Din69871Regex().Match(text), m => SteepTaper("DIN69871", Size(m), "SK"));
        Try(Din2080Regex().Match(text), m => SteepTaper("DIN2080", Size(m), "NT"));
        Try(GenericSpindleRegex().Match(text), m =>
        {
            string family = m.Groups["family"].Value.ToUpperInvariant();
            int size = Size(m);
            return family switch
            {
                "BT" or "BBT" => SteepTaper("BT", size, family),
                "CAT" => SteepTaper("CAT", size, family),
                "SK" or "ISO" => SteepTaper("DIN69871", size, family),
                "NT" => SteepTaper("DIN2080", size, family),
                _ => new SpindleInterface(family, "", size, family + size),
            };
        });
        Try(CaptoShortRegex().Match(text), m => Capto(Size(m)));
        return best;
    }

    /**
     * The spindle interface a plug key stands on, as the site reads one (web/Spindles.interfaceOfKey): a GTC code -
     * gtc:HSK01C0630 is HSK-A63, gtc:SKG51C0400 a BT40 - or our own kits' Capto and VDI keys.
     */
    internal static SpindleInterface? SpindleOfKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var own = OwnCaptoKeyRegex().Match(key);
        if (own.Success) return Capto(Size(own));
        var vdi = OwnVdiKeyRegex().Match(key);
        if (vdi.Success && double.TryParse(vdi.Groups["size"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mm))
            return new SpindleInterface("VDI", "", (int)Math.Round(mm), "VDI" + (int)Math.Round(mm));
        if (!key.StartsWith("gtc:", StringComparison.OrdinalIgnoreCase) || key.Length < 14) return null;

        string iface = key.Substring(4, 10).ToUpperInvariant();
        if (!int.TryParse(iface.AsSpan(6, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int raw)) return null;
        int size = raw / 10;
        // A coupling's size in the unit its letter gives: C and H tenths of a millimetre, G hundredths (WNT's HSK-A63
        // is HSK01G6300, Widia's KM32 KMT01G3200). Only for the families that write a diameter there - a steep
        // taper's letter is a variant (Iscar's BT40 is SKG51G0400).
        int scaled = iface[5] switch
        {
            'G' => (int)Math.Round(raw / 100.0),
            'F' => (int)Math.Round(raw / 1000.0),
            _ => size,
        };
        switch (iface[..3])
        {
            case "HSK":
            {
                // the forms as the catalogues number them (Spindles.HSK_FORM_OF_CODE)
                string code = iface.Substring(3, 2);
                string form = code switch
                {
                    "01" => "A", "02" => "B", "03" => "E", "04" => "F", "05" => "C", "06" or "07" => "T", "08" => "F",
                    _ => code,
                };
                return Hsk(form, scaled);
            }
            case "SKG":
                // ISO/TS 13399-60 numbers the steep tapers by standard, in the tens of the subtype
                return (char.IsAsciiDigit(iface[3]) ? iface[3] - '0' : -1) switch
                {
                    1 => SteepTaper("DIN69871", size, "SK"),
                    2 => SteepTaper("DIN2080", size, "NT"),
                    3 or 4 => SteepTaper("CAT", size, "CAT"),
                    5 => SteepTaper("BT", size, "BT"),
                    var other => SteepTaper("STD" + other, size, "SKG"),
                };
            case "CCS":
                return Capto(size switch { 32 => 3, 40 => 4, 50 => 5, 63 => 6, 80 => 8, 100 => 10, _ => 0 });
            case "ZYV":
            {
                double? vdiMm = iface[5] switch
                {
                    'C' or 'H' => raw / 10.0,
                    'G' => raw / 100.0,
                    'F' => raw / 1000.0,
                    _ => null,
                };
                return vdiMm is { } v ? new SpindleInterface("VDI", "", (int)Math.Round(v), "VDI" + (int)Math.Round(v)) : null;
            }
            case "KMT":
                return new SpindleInterface("KM", "", scaled, "KM" + scaled);
            case "BMT":
                return new SpindleInterface("BMT", "", size, "BMT" + size);
            default:
                return null;
        }
    }

    private static int Size(Match m) => int.Parse(m.Groups["size"].Value, CultureInfo.InvariantCulture);

    private static SpindleInterface Hsk(string form, int size) => new("HSK", form, size, $"HSK-{form}{size}");

    private static SpindleInterface SteepTaper(string standard, int size, string written) =>
        new("SKG", standard, size, written + size);

    private static SpindleInterface? Capto(int size) =>
        size is 3 or 4 or 5 or 6 or 8 or 10 ? new SpindleInterface("CAPTO", "", size, $"Capto C{size}") : null;

    /** A spindle the assembly itself declares - a taper's name typed where MAIN or SUB usually goes. */
    private static SpindleInterface? DeclaredInterfaceOf(LibraryAssembly asm) =>
        IsMainOrSub(asm.Spindle) ? null : SpindleNamed(asm.Spindle);

    /** What an assembly stands on: its declared taper, its top holder's connection, or its top holder's name. */
    private static (SpindleInterface? Found, string? Source) InterfaceOf(LibraryAssembly asm, IReadOnlyDictionary<string, Compat?> compats)
    {
        if (DeclaredInterfaceOf(asm) is { } declared) return (declared, $"declared spindle `{asm.Spindle!.Trim()}`");
        var top = asm.Parts.FirstOrDefault();
        if (top == null) return (null, null);
        if (Ids.Of(top.Component) is { } id && compats.TryGetValue(id, out var c) && c != null
            && (SpindleOfKey(c.PlugKey) ?? SpindleOf(c.PlugLabel)) is { } coded)
            return (coded, $"top holder `{top.Name ?? id}` (connection `{c.PlugKey ?? c.PlugLabel}`)");
        return SpindleOf(top.Name) is { } named ? (named, $"top holder `{top.Name}`") : (null, null);
    }

    private static bool IsMainOrSub(string? spindle) =>
        spindle != null && (string.Equals(spindle.Trim(), "MAIN", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(spindle.Trim(), "SUB", StringComparison.OrdinalIgnoreCase));

    /** The tool number ENCY writes for what was typed (ency/AssemblyTools.numberOf), its first integer: T1, 1, 01 and T 1 are one. */
    internal static string? ToolNumberOf(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        var m = DigitsRegex().Match(typed);
        if (!m.Success) return null;
        string digits = m.Value.TrimStart('0');
        return digits.Length == 0 ? "0" : digits;
    }

    /** Where an assembly stands: the machine its setup names, else the one its place names, and its pocket. */
    private static (string Machine, string? MachineName, string? Pocket) StandOf(LibraryAssembly asm)
    {
        var (placeMachine, pocket) = PlaceOf(asm.Place);
        string? name = !string.IsNullOrWhiteSpace(asm.Setup?.Machine) ? asm.Setup!.Machine!.Trim() : placeMachine;
        return (name == null ? "" : NormalizePlace(name), name, pocket);
    }

    /**
     * A place read as the site documents one (web/AssemblySpec): a machine, a magazine pocket or a turret station,
     * or a machine and its pocket together - "DMU 50, pocket 12". A part made only of pocket or station words and
     * numbers ("P12", "Pocket 5", "Station 3", "12") is the pocket; any other part names the machine. A pocket counts
     * only with a number or a letter to it: "magazine" alone says where, not which.
     */
    internal static (string? Machine, string? Pocket) PlaceOf(string? place)
    {
        if (string.IsNullOrWhiteSpace(place)) return (null, null);
        var machine = new List<string>();
        var pocket = new List<string>();
        bool designated = false;
        foreach (string part in place.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = PlaceTokenRegex().Matches(part);
            int at = PocketStart(tokens);
            if (at < 0)
            {
                machine.Add(part);
                continue;
            }
            if (tokens[at].Index > 0) machine.Add(part[..tokens[at].Index].Trim());
            pocket.Add(part[tokens[at].Index..].Trim());
            designated |= Enumerable.Range(at, tokens.Count - at).Any(i => IsDesignator(tokens, i));
        }
        return (machine.Count > 0 ? string.Join(", ", machine) : null,
                designated ? string.Join(", ", pocket) : null);
    }

    /**
     * The token a pocket or station starts at in one part of a place: the first, where the part is all pocket words
     * and numbers ("P12", "Pocket 5", "Station 3", "12"), or a pocket word after a machine's name ("DMU 50 pocket
     * 12"); -1 where the part names no pocket ("DMU 50", "Hermle C42", "Haas ST-20").
     */
    private static int PocketStart(MatchCollection tokens)
    {
        if (tokens.Count == 0) return -1;
        if (AllPositional(tokens, 0)) return 0;
        for (int i = 1; i < tokens.Count; i++)
            if (PocketAfterMachineWords.Contains(tokens[i].Value) && AllPositional(tokens, i)
                && Enumerable.Range(i, tokens.Count - i).Any(j => IsDesignator(tokens, j)))
                return i;
        return -1;
    }

    private static bool AllPositional(MatchCollection tokens, int from)
    {
        for (int i = from; i < tokens.Count; i++)
        {
            string t = tokens[i].Value;
            if (char.IsAsciiDigit(t[0]) || PositionWords.Contains(t)) continue;
            // a single letter glued to a number (P12, A3, 12B) or after a pocket word (Turret A)
            bool letter = t.Length == 1;
            bool glued = letter
                && ((i > from && Touch(tokens[i - 1], tokens[i]) && char.IsAsciiDigit(tokens[i - 1].Value[0]))
                    || (i + 1 < tokens.Count && Touch(tokens[i], tokens[i + 1]) && char.IsAsciiDigit(tokens[i + 1].Value[0])));
            bool afterWord = letter && i > from && PositionWords.Contains(tokens[i - 1].Value);
            if (!glued && !afterWord) return false;
        }
        return true;
    }

    private static bool Touch(Match a, Match b) => a.Index + a.Length == b.Index;

    /** What tells one pocket from another: its number, or its letter ("Turret A"). */
    private static bool IsDesignator(MatchCollection tokens, int i) =>
        char.IsAsciiDigit(tokens[i].Value[0]) || (tokens[i].Value.Length == 1 && !PositionWords.Contains(tokens[i].Value));

    private static string NormalizePlace(string raw) =>
        WhitespaceRegex().Replace(raw.Trim(), " ").ToUpperInvariant();

    private static string FormatAssemblyLabel(LibraryItem item, LibraryAssembly asm)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(asm.Number)) sb.Append(asm.Number.Trim()).Append(' ');
        sb.Append(string.IsNullOrWhiteSpace(item.Name) ? "Assembly" : item.Name.Trim());
        sb.Append($" [assembly id {asm.Id}]");
        return sb.ToString();
    }

    private static string WhereOf(LibraryItem item, LibraryAssembly asm) =>
        !string.IsNullOrWhiteSpace(asm.Number) ? $"{asm.Number.Trim()} ({item.Name ?? asm.Id})" : $"assembly {item.Name ?? asm.Id}";

    /** One tool built twice reads the same: its parts in order, each a catalogue component or a custom tool. */
    private static string? SignatureOf(LibraryAssembly asm)
    {
        if (asm.Parts.Count == 0) return null;
        var keys = asm.Parts.Select(ToolKeyOf).ToList();
        return keys.Any(k => k == null) ? null : string.Join("|", keys);
    }

    /** The inserts of one tool as one value: the same ones in any order are the same. */
    private static string InsertKeys(IEnumerable<LibraryItem> inserts) =>
        string.Join("|", inserts.Select(part => ToolKeyOf(part) ?? ToolNameOf(part)).Order(StringComparer.OrdinalIgnoreCase));

    /** What makes a shelf entry the same tool as another: its catalogue id, or a custom tool's whole spec. */
    private static string? ToolKeyOf(LibraryItem part) =>
        Ids.Of(part.Component) ?? (part.Custom is { } t
            ? FormattableString.Invariant(
                $"custom:{t.Family}:{t.DiameterMm}:{t.LengthMm}:{t.ShankDiameterMm}:{t.CornerRadiusMm}:{t.AngleDeg}:{t.PitchMm}:{t.Name}")
            : null);

    private static string ToolNameOf(LibraryItem part) =>
        !string.IsNullOrWhiteSpace(part.Name) ? part.Name.Trim()
        : part.Custom is { } t ? t.Name ?? $"custom {t.Family} Ø{Replies.Mm(t.DiameterMm)} × {Replies.Mm(t.LengthMm)} mm"
        : Ids.Of(part.Component) ?? "(unnamed)";

    /** A collet, as the site's tool list tells one (ency/AssemblyTools.isCollet): it sits inside its chuck. */
    private static bool IsCollet(Component c) =>
        string.Equals(c.Section, "ADPCL", StringComparison.OrdinalIgnoreCase)
        || (c.Kind is { } kind && kind.Contains("collet", StringComparison.OrdinalIgnoreCase)
                               && !kind.Contains("chuck", StringComparison.OrdinalIgnoreCase));

    /**
     * The holders' share of the gauge length: each holder by its functional length, else its overall length, else the
     * catalogue's length; a collet adds none. It is exact only where every holder publishes its functional length and a
     * diameter. A chuck for ER collets is named apart: its connection code on the workpiece side starts with SZ.
     */
    private static HolderStack StackOf(IReadOnlyList<Component> holders, IReadOnlyList<ComponentDetail?> details)
    {
        double sum = 0;
        bool exact = true;
        double? clamping = null;
        bool nearest = true;
        var notes = new List<string>();
        var missing = new List<string>();
        var erChucks = new List<string>();
        for (int i = 0; i < holders.Count; i++)
        {
            var h = holders[i];
            var p = MergeParams(details[i]?.Params, null);
            if (IsCollet(h))
            {
                notes.Add($"{h.Name}: inside its chuck, adds none");
                continue;
            }
            if ((p.GetValueOrDefault("Connection code workpiece side") ?? p.GetValueOrDefault("CCWS"))?.Trim()
                .StartsWith("SZ", StringComparison.OrdinalIgnoreCase) == true)
                erChucks.Add(h.Name);
            if (nearest)
            {
                // what the holder nearest the cutter grips of its shank
                clamping = Mm(p, "Clamping length");
                nearest = false;
            }
            double? functional = Mm(p, "Functional length");
            double? overall = Mm(p, "Overall length");
            if ((functional ?? overall ?? FinitePositive(h.LengthMm)) is not { } length)
            {
                exact = false;
                missing.Add(h.Name);
                continue;
            }
            double? diameter = Mm(p, "Body diameter") ?? Mm(p, "Diameter 2") ?? Mm(p, "Flange diameter") ?? FinitePositive(h.DiameterMm);
            if (functional == null || diameter == null) exact = false;
            sum += length;
            notes.Add($"{h.Name}: {(functional != null ? "functional length" : overall != null ? "overall length" : "catalogue length")} {Replies.Mm(length)} mm");
        }
        return new HolderStack(sum, exact, clamping, notes, missing, erChucks);
    }

    /**
     * What sticks out of the holder: the caller's, or an estimate - the overall length less what the holder grips,
     * no more than the shank and no more than the holder's clamping length, and never so little that the flutes go
     * in. A part that mounts by itself counts its functional length.
     */
    private static Stickout? StickoutOf(double? given, Dictionary<string, string> p, Component? cutter, HolderStack stack,
        bool mountsDirectly)
    {
        if (given is { } g) return new Stickout(g, true, "given");
        double? overall = Mm(p, OverallLengthKeys) ?? FinitePositive(cutter?.LengthMm);
        if (mountsDirectly)
        {
            if (Mm(p, "Functional length") is { } functional) return new Stickout(functional, false, "estimated: its functional length");
            return overall is { } whole ? new Stickout(whole, false, "estimated: its overall length") : null;
        }
        if (overall is not { } length) return null;

        double? shank = Mm(p, "Shank length");
        double? grip = shank is { } s ? (stack.ClampingMm is { } c ? Math.Min(s, c) : s) : stack.ClampingMm;
        double reach = grip is { } gr ? length - gr : length;
        string note = grip is { } held
            ? $"estimated: overall length {Replies.Mm(length)} mm less {Replies.Mm(held)} mm clamped"
            : $"estimated: the whole overall length {Replies.Mm(length)} mm, no shank or clamping length published";
        if (CutLengthOf(p, cutter) is { } cut && reach < cut)
        {
            reach = cut;
            note += $", raised to its cutting length {Replies.Mm(cut)} mm";
        }
        if (reach <= 0)
        {
            reach = length;
            note = $"estimated: the whole overall length {Replies.Mm(length)} mm";
        }
        return new Stickout(Math.Round(reach, 3), false, note);
    }

    /** The cutting length that stays out of the holder, by the cutter's shape. */
    private static double? CutLengthOf(Dictionary<string, string> p, Component? cutter)
    {
        string shape = ShapeOf(cutter);
        if (shape == "Drill") return Shortest(p, DrillReachKeys);
        double? millReach = null;
        if (shape == "EndMill" && Shortest(p, MillCutKeys) is { } axial)
            millReach = Shortest(p, UsableLengthKeys) is { } lu ? Math.Min(axial, lu) : axial;
        return millReach ?? Mm(p, "Depth of cut maximum") ?? Mm(p, "Usable length");
    }

    /** Drill, EndMill or neither, told by the class code and the words of the kind and the name. */
    private static string ShapeOf(Component? c)
    {
        if (c == null) return "";
        string code = c.Section.ToUpperInvariant();
        string text = $"{c.Kind} {c.Name}";
        if (OtherShapeRegex().IsMatch(text)
            || code.StartsWith("MILTH", StringComparison.Ordinal) || code.StartsWith("THM", StringComparison.Ordinal)
            || code.StartsWith("TAP", StringComparison.Ordinal) || code.StartsWith("REA", StringComparison.Ordinal)
            || code.StartsWith("MILBN", StringComparison.Ordinal))
            return "";
        if (code.StartsWith("DRL", StringComparison.Ordinal) || DrillWordRegex().IsMatch(text)) return "Drill";
        if (code.StartsWith("MIL", StringComparison.Ordinal) || MillWordRegex().IsMatch(text)) return "EndMill";
        return "";
    }

    /**
     * Whether the tool reaches the depth: the maker's usable length (a drill's drilling depth) is the tool's own limit,
     * the stickout given the holder's - its nose meets the part there. Without the maker's figure it never passes: an
     * estimated reach is no reach.
     */
    private static string ClearanceLine(double depth, (double Mm, string Name)? reach, double? given)
    {
        string head = $"- **Clearance Check (depth {Replies.Mm(depth)} mm)**: ";
        if (reach is { } r)
        {
            double lu = r.Mm;
            bool holderLimits = given is { } ov0 && ov0 < lu;
            double limit = holderLimits ? given!.Value : lu;
            string by = holderLimits
                ? $"stickout {Replies.Mm(limit)} mm (given; {r.Name} {Replies.Mm(lu)} mm)"
                : $"{r.Name} {Replies.Mm(lu)} mm";
            string clamp = given == null
                ? $"; clamp it with at least {Replies.Mm(depth)} mm sticking out (give `overhangMm` to check the holder)"
                : "";
            double margin = limit - depth;
            if (margin < 0)
                return head + $"**FAIL** — {by} is short by {Replies.Mm(-margin)} mm" + (holderLimits ? " (holder collision risk)" : "");
            if (margin < TightClearanceMm)
                return head + $"**WARN** — tight clearance: {by} clears depth by only +{Replies.Mm(margin)} mm (< {Replies.Mm(TightClearanceMm)} mm margin){clamp}";
            return head + $"**PASS** — {by} clears depth with +{Replies.Mm(margin)} mm margin{clamp}";
        }
        if (given is { } ov)
        {
            double margin = ov - depth;
            if (margin < 0)
                return head + $"**FAIL** — stickout {Replies.Mm(ov)} mm (given) is short by {Replies.Mm(-margin)} mm (holder collision risk)";
            return head + $"**WARN** — not verified: the maker publishes no usable length, so the tool's own reach is unknown; the stickout {Replies.Mm(ov)} mm (given) clears depth by +{Replies.Mm(margin)} mm";
        }
        return head + "**WARN** — not verified: the maker publishes no usable length and no `overhangMm` was given";
    }

    private static Dictionary<string, string> MergeParams(JsonObject? primary, JsonObject? secondary)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void AddAll(JsonObject? src)
        {
            if (src == null) return;
            foreach (var kv in src)
            {
                if (dict.ContainsKey(kv.Key)) continue;
                string? val = FormatJsonScalar(kv.Value);
                if (!string.IsNullOrWhiteSpace(val))
                    dict[kv.Key] = val;
            }
        }
        AddAll(primary);
        AddAll(secondary);
        return dict;
    }

    /**
     * A part's parameters as comparison rows: an ISO 13399 code a maker kept (Walter's LU) in the row of the name
     * another maker spelled out (Usable length) - the name, where a part has both - and the files the site keeps
     * beside them left out. Only the all-capitals codes are looked up, as the site's importer looks them up.
     */
    private static Dictionary<string, string> IsoRowsOf(Dictionary<string, string> merged)
    {
        var rows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in merged)
            if (!IsCode(key) && !NotParameters.Contains(key))
                rows.TryAdd(key, value);
        foreach (var (key, value) in merged)
            if (IsCode(key) && !NotParameters.Contains(key))
                rows.TryAdd(IsoNameOfCode.TryGetValue(key, out string? name) ? name : key, value);
        return rows;
    }

    private static bool IsCode(string key) =>
        key.Any(char.IsLetter) && string.Equals(key, key.ToUpperInvariant(), StringComparison.Ordinal);

    private static string? FormatJsonScalar(JsonNode? node)
    {
        if (node == null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s.Trim();
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return Replies.Mm(d);
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            return v.ToJsonString();
        }
        return node.ToJsonString();
    }

    private static string? FirstParam(Dictionary<string, string> p, params string[] keys)
    {
        foreach (string k in keys)
            if (p.TryGetValue(k, out string? v) && !string.IsNullOrWhiteSpace(v))
                return v;
        return null;
    }

    /** The first of these parameters that reads as a size, in mm. */
    private static double? Mm(Dictionary<string, string> p, params string[] keys)
    {
        foreach (string k in keys)
            if (p.TryGetValue(k, out string? raw) && Millimetres(raw) is { } v)
                return v;
        return null;
    }

    /** The shortest of these parameters, as the site reads a reach. */
    private static double? Shortest(Dictionary<string, string> p, params string[] keys) => ShortestOf(p, keys)?.Mm;

    /** The shortest of these parameters and what it is called: "usable length", "maximum drilling depth". */
    private static (double Mm, string Name)? ShortestOf(Dictionary<string, string> p, params string[] keys)
    {
        (double Mm, string Name)? shortest = null;
        foreach (string k in keys)
            if (p.TryGetValue(k, out string? raw) && Millimetres(raw) is { } v && (shortest == null || v < shortest.Value.Mm))
                shortest = (v, k.Equals("LU", StringComparison.OrdinalIgnoreCase) ? "usable length" : k.ToLowerInvariant());
        return shortest;
    }

    /** A published size in mm - 30, "30 mm", "12,5 mm", "0.5 in" - or null for anything else. */
    internal static double? Millimetres(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = MeasureRegex().Match(raw);
        if (!m.Success || !double.TryParse(m.Groups["value"].Value.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double value))
            return null;
        if (m.Groups["unit"].Value.ToLowerInvariant() is "in" or "inch" or "\"") value *= 25.4;
        return IsPositive(value) ? value : null;
    }

    private static string FormatParamWithUnit(string? raw, string unit)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "—";
        string trimmed = raw.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
            return $"{Replies.Mm(d)} {unit}";
        return trimmed;
    }

    /**
     * Through-tool coolant as the catalogues say it: ISO 13399's coolant supply property, yes or no in whatever
     * letters the maker writes, or its coolant entry style code, where 0 is none and any other entry a supply
     * through the tool (the site reads it so for its coolant filter, importer/KitImporter).
     */
    private static string CoolantOf(Dictionary<string, string> p) =>
        FormatCoolant(FirstParam(p, "Coolant supply property", "CSP")
                      ?? FirstParam(p, "Coolant entry style code", "CNSC")
                      ?? FirstParam(p, "COOLANT", "COOLANT_SUPPLY"));

    private static string FormatCoolant(string? raw) => string.IsNullOrWhiteSpace(raw) ? "—" : CoolantMeaning(raw);

    /**
     * Whether coolant runs through, as a maker's value says it. Besides 1/0 and yes/no, TaeguTec writes the
     * Korean and Japanese catalogues' marks as letters: O or Y with (its TDR drills, TGIUR bars), X or N without
     * (its TGB blades), and "air hole" for a channel through the tool. A positive number is an entry style code.
     */
    private static string CoolantMeaning(string raw)
    {
        string v = raw.Trim();
        switch (v.ToLowerInvariant())
        {
            case "1" or "true" or "yes" or "y" or "o" or "○" or "◯" or "internal" or "through" or "with" or "air hole":
                return "Internal";
            case "0" or "false" or "no" or "n" or "x" or "×" or "✕" or "external" or "none" or "without":
                return "External / None";
        }
        return int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int code) && code > 0 ? "Internal" : v;
    }

    private static long? ExtractTotalSetups(JsonObject? stats)
    {
        if (stats == null) return null;
        foreach (string k in new[] { "totalSetups", "setupsCount", "total", "sampleSize" })
        {
            if (stats[k] is not JsonValue v) continue;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)Math.Round(d);
        }
        return null;
    }

    /** Whether the values of one row differ, compared as what they say rather than how they are written. */
    private static bool ValuesDiffer(IReadOnlyList<string> values, string key)
    {
        for (int i = 0; i < values.Count; i++)
            for (int j = i + 1; j < values.Count; j++)
                if (!SameValue(values[i], values[j], key))
                    return true;
        return false;
    }

    /**
     * Two published values that say the same: 22 and 22 mm, 12.5 mm and 12,5 mm, 0.5 in and 12.7 mm; coolant 1 and O;
     * else the same words, case and spacing aside.
     */
    private static bool SameValue(string a, string b, string key)
    {
        if (a == "—" || b == "—") return a == b;
        if (CoolantSupplyKeys.Contains(key))
            return string.Equals(CoolantMeaning(a), CoolantMeaning(b), StringComparison.OrdinalIgnoreCase);
        if (QuantityOf(a) is { } x && QuantityOf(b) is { } y)
            return Math.Abs(x.Value - y.Value) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(x.Value), Math.Abs(y.Value)))
                   && (x.Unit == y.Unit || x.Unit.Length == 0 || y.Unit.Length == 0);
        return string.Equals(WhitespaceRegex().Replace(a.Trim(), " "), WhitespaceRegex().Replace(b.Trim(), " "),
            StringComparison.OrdinalIgnoreCase);
    }

    /** A number and its unit, lengths in mm and angles in degrees; a bare number has no unit and matches either. */
    private static (double Value, string Unit)? QuantityOf(string raw)
    {
        var m = QuantityRegex().Match(raw);
        if (!m.Success || !double.TryParse(m.Groups["value"].Value.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            return null;
        return m.Groups["unit"].Value.ToLowerInvariant() switch
        {
            "in" or "inch" or "\"" => (value * 25.4, "mm"),
            "deg" or "degree" or "degrees" or "°" => (value, "deg"),
            var unit => (value, unit),
        };
    }

    private static string Cell(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "—";
        return text.Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|").Trim();
    }

    private static double? FinitePositive(double? value) =>
        value is { } v && IsPositive(v) ? v : null;

    private static bool IsPositive(double value) => double.IsFinite(value) && value > 0;

    private static string Fmt(double value, int decimals) =>
        value.ToString("F" + decimals, CultureInfo.InvariantCulture);

    private static string NoComponent(string id) =>
        $"ERROR: no component {id} - the id is wrong or it is in a catalogue this account cannot see";
}
