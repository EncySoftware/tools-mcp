using System.Globalization;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;
using static TestIds;

public class WorkflowToolsTests
{
    private readonly FakeToolsApi _api = new();
    private WorkflowTools Tools() => new(_api, new FakeTokens());
    private static readonly DateTimeOffset Updated = DateTimeOffset.Parse("2026-10-21T12:00:00Z");

    private static Component Comp(
        string id, string name, string? maker = "Sandvik Coromant", string section = "MIL",
        string? kind = "Solid end mill", double? dia = 10, double? len = 72,
        bool pullable = true, bool model = true) =>
        new(id, name, kind, section, dia, len, "kit-slug", "Test Catalogue", 3, pullable, true, false, null, model, maker);

    /** Parameters as the API returns them: the ISO 13399 names the importer capitalises, values with their unit. */
    private static JsonObject Params(string json) => JsonNode.Parse(json)!.AsObject();

    /** The site's answer to a spindle name it does not know (KitController.assembly). */
    private static ToolsHttpException UnknownSpindle(string name) => new(400,
        $$"""{"timestamp":"2026-12-16T09:00:00Z","status":400,"error":"Bad Request","message":"no spindle '{{name}}' - name it as ENCY's connection library does: HSK32, HSK63, HSK100, Capto C4, Capto C6, SK40, ISO40, NT40, BT40, CAT30 to CAT60","path":"/api/components/x/assembly"}""");

    private static Library Lib(string id, string name, params LibraryItem[] items) =>
        new(id, name, Updated, Updated, items);

    private static LibraryItem LooseItem(string componentId, string name, bool present = true) =>
        new(componentId, name, "kit-slug", present, "End mill", "Test Catalogue", 10, 72, null);

    private static LibraryItem CustomPart(string family, double dia, double len) =>
        new(null, null, null, true, family, "Custom tool", dia, len, new CustomTool(family, dia, len));

    private static LibraryItem AssemblyRow(
        string assemblyId, string name, string? number, string? place, string? spindle,
        params LibraryItem[] parts) =>
        new(null, name, null, parts.All(p => p.Present), "Assembly", "Assembly", null, null, null,
            new LibraryAssembly(assemblyId, number, place, parts, spindle, 120));

    private static LibraryItem MachineRow(string assemblyId, string name, string number, string place, string? machine,
        params LibraryItem[] parts) =>
        new(null, name, null, true, "Assembly", "Assembly", null, null, null,
            new LibraryAssembly(assemblyId, number, place, parts, "MAIN", null,
                machine == null ? null : new ShelfSetup(Machine: machine)));

    // ------------------------------------------------------------------ 1. build_assembly_to_spindle

    [Fact]
    public async Task BuildAssemblyToSpindleTrustsTheSitesChainAndAddsUpTheGaugeLength()
    {
        string cutterId = G("cut1");
        string colletId = G("col1");
        string chuckId = G("chk1");

        _api.Components[cutterId] = new ComponentDetail(
            Comp(cutterId, "2P342-1000-PA 1730", "Sandvik Coromant", "MILSQS", "CoroMill Plura", dia: 10, len: 72),
            Params("""{"Cutting diameter":"10 mm","Overall length":"72 mm","Usable length":"30 mm","Depth of cut maximum":"22 mm","Shank length":"36 mm","Coating name":"TiAlN","Coolant entry style code":"0","3D model":"76269543.stp"}"""));
        _api.Compats[cutterId] = new Compat("gtc:ZYL01G1000", "Cylindrical shank", [], 5, [], [], 0, null);

        // the chain the site walks from the cutter up: the collet first, then the chuck that takes it
        var collet = Comp(colletId, "ER32 collet 10 mm", "REGO-FIX", "ADPCL", "Collet", dia: 33, len: 40);
        var chuck = Comp(chuckId, "HSK-A63 ER32 chuck 100", "Haimer", "ADPRS", "Collet chuck", dia: 50, len: 132);
        _api.Components[chuckId] = new ComponentDetail(chuck,
            Params("""{"Functional length":"100 mm","Overall length":"132 mm","Body diameter":"50 mm","Clamping length":"40 mm","Connection code workpiece side":"SZD02C0320"}"""));

        var asked = new List<string?>();
        _api.AssemblyFor = (id, spindle) =>
        {
            asked.Add(spindle);
            return id == cutterId
                ? new AssemblyChain([new AssemblyStep(collet, 4), new AssemblyStep(chuck, 2)], true, "mounts in a HSK63 spindle")
                : null;
        };

        string reply = await Tools().BuildAssemblyToSpindle(cutterId, spindle: "HSK-A63", overhangMm: 28, holeOrPocketDepthMm: 22);

        Assert.Contains("- **Spindle**: **HSK63 spindle** — matched requested `HSK-A63`", reply);
        Assert.Equal(["HSK-A63"], asked); // the site knew the name: no second guess, no fallback
        // the chuck's functional length, not its overall length; the collet sits inside it
        Assert.Contains("Assembled Gauge Length (estimate)**: **128 mm**", reply);
        Assert.Contains("HSK-A63 ER32 chuck 100: functional length 100 mm", reply);
        Assert.Contains("ER32 collet 10 mm: inside its chuck, adds none", reply);
        Assert.Contains("L/D = 2.80", reply);
        Assert.Contains("Standard (≤3×D)", reply);
        // the holder nose limits at 28 mm before the 30 mm usable length does
        Assert.Contains("**PASS** — stickout 28 mm (given; usable length 30 mm) clears depth with +6 mm margin", reply);

        int chuckIdx = reply.IndexOf(chuckId, StringComparison.Ordinal);
        int colletIdx = reply.IndexOf(colletId, StringComparison.Ordinal);
        int cutterTableIdx = reply.IndexOf("| 3 | Cutter / Tool |", StringComparison.Ordinal);
        Assert.True(chuckIdx > 0 && colletIdx > chuckIdx && cutterTableIdx > colletIdx);

        // a chuck for ER collets: the figure is said, and not offered as a measured length
        Assert.Contains("HSK-A63 ER32 chuck 100 is an ER collet chuck: the front of its nut can stand 6 to 21 mm beyond the length counted here", reply);
        Assert.Contains($"create_assembly(id=\"<libraryId>\", componentIds=[\"{chuckId}\", \"{colletId}\", \"{cutterId}\"], number=\"T1\")", reply);
        Assert.Contains("`gaugeLengthMm` is left out: the chain has an ER collet chuck, whose nut can stand further out than the length counted. "
                        + "Measure the assembled tool on a presetter and pass it.", reply);
        Assert.Contains("add_to_library(", reply);
    }

    /** The maker's length of an ER chuck may end short of its nut, and the tool list counts to the nut. */
    [Theory]
    [InlineData("Connection code workpiece side", "SZK02C0160", false)]
    [InlineData("CCWS", "SZD01C0320", false)] // Walter and Kennametal keep the bare code
    [InlineData("CCWS", "ZYL01A0200", true)]
    public async Task AGaugeLengthIsOfferedOnlyWhereNoHolderIsAChuckForErCollets(string key, string code, bool offered)
    {
        string millId = G("er-mill");
        string chuckId = G("er-chuck");
        _api.Components[millId] = new ComponentDetail(
            Comp(millId, "Mill 10x72", "Seco Tools", "MILSQS", "Solid end mill", dia: 10, len: 72),
            Params("""{"Cutting diameter":"10 mm","Overall length":"72 mm"}"""));
        var chuck = Comp(chuckId, "BT40 chuck 70", "Sandvik Coromant", "ADPRS", "Chuck", dia: 42, len: 120);
        _api.Components[chuckId] = new ComponentDetail(chuck,
            Params($$"""{"Functional length":"70 mm","Body diameter":"42 mm","{{key}}":"{{code}}"}"""));
        _api.Assemblies[millId] = new AssemblyChain([new AssemblyStep(chuck, 1)], true, "mounts in a BT40 spindle");

        string reply = await Tools().BuildAssemblyToSpindle(millId, overhangMm: 30);

        Assert.Contains("**100 mm** — holders 70 mm", reply);
        Assert.Equal(offered, reply.Contains("gaugeLengthMm=100"));
        Assert.Equal(offered, !reply.Contains("ER collet chuck"));
    }

    [Fact]
    public async Task BuildAssemblyToSpindleLabelsAnEstimateAndKeepsItOutOfTheHint()
    {
        // what sticks out, as the tool list estimates it: 75 mm overall less the 40 mm the chuck grips of a 45 mm shank
        string millId = G("est-mill");
        string shrinkId = G("est-shrink");
        _api.Components[millId] = new ComponentDetail(
            Comp(millId, "JH730100D2R100.0Z4-HXT", "Seco Tools", "MILSQS", "Jabro JH730", dia: 10, len: 75),
            Params("""{"Cutting diameter":"10 mm","Overall length":"75 mm","Shank length":"45 mm","Depth of cut maximum":"20 mm"}"""));
        var shrink = Comp(shrinkId, "HSK-A63 shrink chuck 10x80", "Haimer", "ADPRS", "Shrink chuck", dia: 27, len: 112);
        _api.Components[shrinkId] = new ComponentDetail(shrink,
            Params("""{"Functional length":"80 mm","Body diameter":"27 mm","Clamping length":"40 mm"}"""));
        _api.Assemblies[millId] = new AssemblyChain([new AssemblyStep(shrink, 7)], true, "mounts in a HSK63 spindle");

        string estimated = await Tools().BuildAssemblyToSpindle(millId, holeOrPocketDepthMm: 25);

        Assert.Contains("- **Spindle**: **HSK63 spindle** — mounts in a HSK63 spindle", estimated);
        Assert.Contains("Assembled Gauge Length (estimate)**: **115 mm**", estimated);
        Assert.Contains("estimated: overall length 75 mm less 40 mm clamped", estimated);
        Assert.Contains("L/D = 3.50", estimated);
        Assert.Contains("Medium (3–5×D)", estimated);
        // no usable length published: the 35 mm estimate would clear 25 mm, but an estimate is no reach
        Assert.Contains("**WARN** — not verified: the maker publishes no usable length and no `overhangMm` was given", estimated);
        Assert.DoesNotContain("**PASS**", estimated);
        Assert.DoesNotContain("gaugeLengthMm=", estimated);
        Assert.Contains("`gaugeLengthMm` is left out", estimated);

        // a holder that publishes only its overall length counts its shank in the spindle too: still an estimate
        string drillId = G("est-drill");
        string btChuckId = G("est-bt");
        _api.Components[drillId] = new ComponentDetail(
            Comp(drillId, "A1111-8", "Walter", "DRLFSS", "HSS twist drill", dia: 8, len: 117),
            Params("""{"Cutting diameter":"8 mm","Overall length":"117 mm","LU":"75 mm","LCF":"75"}"""));
        var btChuck = Comp(btChuckId, "BT40 ER25 chuck 70", "BIG Daishowa", "ADPRS", "Collet chuck", dia: 42, len: 70);
        _api.Components[btChuckId] = new ComponentDetail(btChuck, Params("""{"Overall length":"70 mm","Body diameter":"42 mm"}"""));
        _api.Assemblies[drillId] = new AssemblyChain([new AssemblyStep(btChuck, 3)], true, "mounts in a BT40 spindle");

        string overall = await Tools().BuildAssemblyToSpindle(drillId, spindle: "BT40", overhangMm: 60, holeOrPocketDepthMm: 50);

        Assert.Contains("matched requested `BT40`", overall);
        Assert.Contains("Assembled Gauge Length (estimate)**: **130 mm**", overall);
        Assert.Contains("BT40 ER25 chuck 70: overall length 70 mm", overall);
        Assert.Contains("shank in the spindle included: the real gauge length is shorter", overall);
        Assert.DoesNotContain("gaugeLengthMm=", overall);
        // Walter's bare code is the usable length too
        Assert.Contains("**PASS** — stickout 60 mm (given; usable length 75 mm) clears depth with +10 mm margin", overall);

        // a drill's reach as the site reads it: its drilling depth, where the maker gives no usable length
        string deepId = G("est-deep");
        _api.Components[deepId] = new ComponentDetail(
            Comp(deepId, "DCN 080-040-08A-5D", "Iscar", "DRLSCS", "SumoCham drill", dia: 8, len: 104),
            Params("""{"Cutting diameter":"8.00 mm","Overall length":"104.00 mm","Maximum drilling depth":"40.00 mm"}"""));
        _api.Assemblies[deepId] = new AssemblyChain([new AssemblyStep(btChuck, 3)], true, "mounts in a BT40 spindle");

        string deep = await Tools().BuildAssemblyToSpindle(deepId, holeOrPocketDepthMm: 42);
        Assert.Contains("**FAIL** — maximum drilling depth 40 mm is short by 2 mm", deep);
    }

    [Fact]
    public async Task BuildAssemblyToSpindleSaysPlainlyWhenTheSpindleAskedIsNotReached()
    {
        string cutterId = G("cut2");
        string holderId = G("hld2");
        string directCatHolder = G("cat1");

        _api.Components[cutterId] = new ComponentDetail(
            Comp(cutterId, "EC080B16-4C08-50", "Iscar", "MILSQS", "Long reach end mill", dia: 8, len: 100),
            Params("""{"Cutting diameter":"8.00 mm","Overall length":"100.00 mm","Usable length":"40.00 mm","Coolant supply property":"0"}"""));
        _api.Compats[cutterId] = new Compat("gtc:ZYL01G0800", "Cylindrical shank",
            [Comp(directCatHolder, "CAT40 shrink chuck 8x90", "Iscar", "ADPRS", "Shrink chuck", dia: 32, len: 90)],
            1, [], [], 0, null);

        var btHolder = Comp(holderId, "BT40-ER20-75", "BIG Daishowa", "ADPRS", "Collet chuck", dia: 34, len: 75);
        var asked = new List<string?>();
        _api.AssemblyFor = (id, spindle) =>
        {
            asked.Add(spindle);
            if (id != cutterId) return null;
            return spindle != null
                ? new AssemblyChain([], false, "no chain from here reaches a CAT40 spindle; the chains here reach BT40")
                : new AssemblyChain([new AssemblyStep(btHolder, 1)], true, "mounts in a BT40 spindle");
        };

        string reply = await Tools().BuildAssemblyToSpindle(cutterId, spindle: "CAT40", overhangMm: 48, holeOrPocketDepthMm: 52);

        Assert.Equal(["CAT40", null], asked);
        Assert.Contains("requested `CAT40` was **not reached** — no chain from here reaches a CAT40 spindle; the chains here reach BT40", reply);
        Assert.Contains("**Chain shown instead**: the site's chain for any spindle — mounts in a BT40 spindle — which is **not** the requested `CAT40`", reply);
        Assert.DoesNotContain("matched", reply);
        Assert.Contains("chain for any spindle — not `CAT40`", reply);
        Assert.Contains("Gauge Length of the Chain Shown (estimate)**: **123 mm**", reply);
        Assert.DoesNotContain("Assembled Gauge Length", reply);
        Assert.Contains("L/D = 6.00", reply);
        Assert.Contains("vibration", reply);
        // the usable length is the reach: 40 mm short of 52 mm by 12, whatever the stickout
        Assert.Contains("**FAIL** — usable length 40 mm is short by 12 mm", reply);
        // a holder named for CAT40 is a lead, not a chain the site made
        Assert.Contains("named for `CAT40`", reply);
        Assert.Contains("CAT40 shrink chuck 8x90", reply);
        Assert.Contains("By their names only", reply);
        Assert.Contains("not `CAT40`: find a `CAT40` holder or adaptor", reply);
        Assert.DoesNotContain("gaugeLengthMm=", reply);

        // a part whose chain for any spindle needs no holder does not mount directly in the spindle asked
        string turnId = G("c6-turn");
        _api.Components[turnId] = new ComponentDetail(
            Comp(turnId, "C6-DCLNL-45065-12", "Sandvik Coromant", "TRNGEI", "Turning holder", dia: 12, len: 65), null);
        _api.AssemblyFor = (id, spindle) => spindle != null
            ? new AssemblyChain([], false, "no chain from here reaches a Capto C5 spindle; the chains here reach Capto C6")
            : new AssemblyChain([], true, "mounts in a Capto C6 spindle");

        string direct = await Tools().BuildAssemblyToSpindle(turnId, spindle: "Capto C5");

        Assert.Contains("requested `Capto C5` was **not reached**", direct);
        Assert.Contains("mounts in a Capto C6 spindle — which is **not** the requested `Capto C5`", direct);
        Assert.DoesNotContain("Direct-Mount", direct);
        Assert.Contains("| 1 | Cutter / Tool |", direct);
    }

    [Fact]
    public async Task BuildAssemblyToSpindleAsksAgainAsTheSiteSpellsANameItRefused()
    {
        string id = G("direct1");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "C6-DCLNL-45065-12", "Sandvik Coromant", "TRNGEI", "Turning holder", dia: 12, len: 65),
            Params("""{"Functional length":"65 mm","Overall length":"65 mm"}"""));
        // what it plugs into fails: the assembly still comes back
        _api.Fail[nameof(IToolsApi.GetCompat)] = new ToolsHttpException(500, """{"status":500,"message":"Internal Server Error"}""");
        var asked = new List<string?>();
        _api.AssemblyFor = (_, spindle) =>
        {
            asked.Add(spindle);
            return spindle switch
            {
                "Capto C6" => new AssemblyChain([], true, "mounts in a Capto C6 spindle"),
                "SK40" => new AssemblyChain([], false, "no chain from here reaches a SK40 spindle; the chains here reach Capto C6"),
                null => new AssemblyChain([], true, "mounts in a Capto C6 spindle"),
                _ => throw UnknownSpindle(spindle),
            };
        };

        // C6 is no name the site knows; Capto C6 is - and the site's chain for it is the one shown
        string reply = await Tools().BuildAssemblyToSpindle(id, spindle: "C6", overhangMm: 48, holeOrPocketDepthMm: 47);

        Assert.Equal(["C6", "Capto C6"], asked);
        Assert.Contains("**Capto C6 spindle** — matched requested `C6` (tools.encycam.com does not know `C6`; asked as `Capto C6`)", reply);
        Assert.Contains("Direct-Mount Tool", reply);
        Assert.Contains("L/D = 4.00", reply);
        Assert.Contains("Medium (3–5×D)", reply);
        // no usable length: the stickout clears, the tool's own reach is not known
        Assert.Contains("**WARN** — not verified: the maker publishes no usable length", reply);
        Assert.Contains("+1 mm", reply);
        Assert.Contains("gaugeLengthMm=48", reply);

        // ISO 26623's name for the same coupling
        asked.Clear();
        Assert.Contains("matched requested `PSC63`", await Tools().BuildAssemblyToSpindle(id, spindle: "PSC63"));
        Assert.Equal(["PSC63", "Capto C6"], asked);

        // DIN 69871 A40 is the site's SK40, which no chain from here reaches: refused, asked again, then the fallback
        asked.Clear();
        string din = await Tools().BuildAssemblyToSpindle(id, spindle: "DIN 69871 A40");
        Assert.Equal(["DIN 69871 A40", "SK40", null], asked);
        Assert.Contains("requested `DIN 69871 A40` (tools.encycam.com does not know `DIN 69871 A40`; asked as `SK40`) was **not reached** — no chain from here reaches a SK40 spindle", din);
        Assert.Contains("**not** the requested `DIN 69871 A40`", din);
        Assert.DoesNotContain("Direct-Mount", din);

        // a name nobody can read is refused, with the names the site takes, and the chain for any spindle shown
        asked.Clear();
        string unknown = await Tools().BuildAssemblyToSpindle(id, spindle: "Steilkegel 40");
        Assert.Equal(["Steilkegel 40", null], asked);
        Assert.Contains("requested `Steilkegel 40` is **not a spindle name tools.encycam.com knows** — no spindle 'Steilkegel 40' - name it as ENCY's connection library does: HSK32", unknown);
        Assert.Contains("**Chain shown instead**", unknown);
        Assert.DoesNotContain("ERROR", unknown);
    }

    [Fact]
    public async Task BuildAssemblyToSpindleValidatesItsInput()
    {
        string id = G("direct1");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "C6-DCLNL-45065-12", "Sandvik Coromant", "TRNGEI", "Turning holder", dia: 12, len: 65), null);
        _api.Assemblies[id] = new AssemblyChain([], true, "mounts in a Capto C6 spindle");

        Assert.StartsWith("ERROR:", await Tools().BuildAssemblyToSpindle("not-a-guid"));
        Assert.StartsWith("ERROR:", await Tools().BuildAssemblyToSpindle(id, overhangMm: 0));
        Assert.StartsWith("ERROR:", await Tools().BuildAssemblyToSpindle(id, overhangMm: double.NaN));
        Assert.StartsWith("ERROR:", await Tools().BuildAssemblyToSpindle(id, holeOrPocketDepthMm: -5));
        Assert.StartsWith("ERROR:", await Tools().BuildAssemblyToSpindle(id, holeOrPocketDepthMm: double.PositiveInfinity));
        Assert.StartsWith("ERROR: no component", await Tools().BuildAssemblyToSpindle(G("missing")));
    }

    [Fact]
    public async Task BuildAssemblyToSpindleSaysSoWhereTheCataloguePublishesNoHolderInterface()
    {
        // a cutter with no plug key: the site's walk answers "mounts in the machine spindle" for it (KitController)
        string id = G("no-keys");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "Special form cutter 12", "Paul Horn", "MIL", "Form cutter", dia: 12, len: 80),
            Params("""{"Cutting diameter":"12 mm","Overall length":"80 mm"}"""));
        var asked = new List<string?>();
        _api.AssemblyFor = (_, spindle) =>
        {
            asked.Add(spindle);
            return spindle == null
                ? new AssemblyChain([], true, "mounts in the machine spindle")
                : new AssemblyChain([], false, $"no chain from here reaches a {spindle} spindle");
        };

        string any = await Tools().BuildAssemblyToSpindle(id, overhangMm: 30);

        Assert.Contains("- **Spindle**: **not known** — the catalogue publishes no holder interface for this part, so tools.encycam.com cannot tell what holds it (its answer: mounts in the machine spindle)", any);
        Assert.DoesNotContain("Direct-Mount", any);
        Assert.Contains("| 1 | Cutter / Tool |", any);
        Assert.Contains("- **Assembled Gauge Length**: Unknown — the catalogue publishes no holder interface for this part", any);
        Assert.DoesNotContain("gaugeLengthMm=", any);
        Assert.Contains("`gaugeLengthMm` is left out: the catalogue publishes no holder interface for this part. Measure the assembled tool on a presetter and pass it.", any);
        Assert.Contains("choose the holder by that", any);

        // asked for a spindle, the site finds no chain, and its chain for any spindle is no chain either
        asked.Clear();
        string bt = await Tools().BuildAssemblyToSpindle(id, spindle: "BT40", overhangMm: 30);
        Assert.Equal(["BT40", null], asked);
        Assert.Contains("requested `BT40` was **not reached** — no chain from here reaches a BT40 spindle", bt);
        Assert.Contains("- **Chain shown instead**: none — the catalogue publishes no holder interface for this part", bt);
        Assert.DoesNotContain("Direct-Mount", bt);
        Assert.DoesNotContain("gaugeLengthMm=", bt);
        Assert.Contains("the part alone — no chain to `BT40`", bt);
        Assert.Contains("choose the holder by that", bt);

        // a holder the walk ends at may publish no connection either: its spindle is not named
        string topId = G("no-keys-top");
        var top = Comp(topId, "Special arbor 22", "Paul Horn", "ADPRS", "Arbor", dia: 40, len: 60);
        _api.AssemblyFor = (_, _) => new AssemblyChain([new AssemblyStep(top, 0)], true, "mounts in the machine spindle");
        string unnamed = await Tools().BuildAssemblyToSpindle(id);
        Assert.Contains("- **Spindle**: **not named** — the chain ends at `Special arbor 22`, which publishes no spindle interface", unnamed);
        Assert.Contains("| 1 | Spindle Holder (interface not published) |", unnamed);

        // where the part publishes its plug key, a chain without holders is a direct mount, as before
        string coded = G("coded-direct");
        _api.Components[coded] = new ComponentDetail(
            Comp(coded, "C6-PCLNL-45065-12", "Sandvik Coromant", "TRNGEI", "Turning holder", dia: 12, len: 65),
            Params("""{"Functional length":"65 mm"}"""));
        _api.Compats[coded] = new Compat("gtc:CCS01C0630", "Coromant Capto C6", [], 0, [], [], 0, null);
        _api.AssemblyFor = (_, _) => new AssemblyChain([], true, "mounts in a Capto C6 spindle");
        string direct = await Tools().BuildAssemblyToSpindle(coded);
        Assert.Contains("Direct-Mount Tool", direct);
        Assert.Contains("Assembled Gauge Length (estimate)**: **65 mm** — mounts directly", direct);
    }

    /** The site used to say that such a part "mounts in the machine spindle"; it now says that it reaches none, and why. */
    [Theory]
    [InlineData(true, "mounts in the machine spindle")]
    [InlineData(false, "the catalogue does not say what Special form cutter 12 mounts on")]
    public async Task APartWithoutAPublishedInterfaceReadsTheSameInBothAssemblyTools(bool reaches, string because)
    {
        string id = G("no-interface");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "Special form cutter 12", "Paul Horn", "MIL", "Form cutter", dia: 12, len: 80),
            Params("""{"Cutting diameter":"12 mm","Overall length":"80 mm"}"""));
        _api.Compats[id] = new Compat(null, null, [], 0, [], [], 0, null);
        _api.Counts[id] = new CompatCounts(0, 0, Connected: false);
        _api.AssemblyFor = (_, spindle) => spindle == null
            ? new AssemblyChain([], reaches, because)
            : new AssemblyChain([], false, $"no chain from here reaches a {spindle} spindle");
        const string words = "the catalogue publishes no holder interface for this part, so tools.encycam.com cannot tell what holds it";
        // no tool that compares published connections helps here: check_fit, what_fits and find_adapter_chain find nothing
        const string advice = "Take its shank or seat size from the maker's page or measure it, and choose the holder by that: "
                              + "check_fit cannot tell for this part.";
        var chains = new ComponentTools(_api, new FakeTokens());

        string built = await Tools().BuildAssemblyToSpindle(id, overhangMm: 30);
        Assert.Contains("- **Spindle**: **not known** — " + words, built);
        Assert.Contains("- **Assembled Gauge Length**: Unknown — the catalogue publishes no holder interface for this part", built);
        Assert.Contains(advice, built);
        string bt = await Tools().BuildAssemblyToSpindle(id, spindle: "BT40");
        Assert.Contains("**Chain shown instead**: none — " + words, bt);
        Assert.Contains(advice, bt);
        foreach (string tool in new[] { "`check_fit`", "`what_fits`", "`find_adapter_chain`" })
            Assert.DoesNotContain(tool, built + bt);

        foreach (string? spindle in new[] { null, "BT40" })
            Assert.Equal($"Interface not published: {words}. {advice}", await chains.AssembleToSpindle(id, spindle));
    }

    [Fact]
    public async Task BuildAssemblyToSpindleKeepsItsVerdictWhenTheSiteFailsAfterIt()
    {
        string id = G("busy");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "EC080B16-4C08-50", "Iscar", "MILSQS", "Solid end mill", dia: 8, len: 100),
            Params("""{"Cutting diameter":"8 mm","Overall length":"100 mm","Usable length":"40 mm"}"""));
        var serverError = new ToolsHttpException(500, """{"status":500,"error":"Internal Server Error","message":"Internal Server Error"}""");

        // the spindle asked is not reached, and the site fails on the chain for any spindle
        _api.AssemblyFor = (_, spindle) => spindle != null
            ? new AssemblyChain([], false, "no chain from here reaches a CAT40 spindle; the chains here reach BT40")
            : throw serverError;
        string fallback = await Tools().BuildAssemblyToSpindle(id, spindle: "CAT40", overhangMm: 48);
        Assert.DoesNotContain("ERROR", fallback);
        Assert.Contains("requested `CAT40` was **not reached** — no chain from here reaches a CAT40 spindle; the chains here reach BT40", fallback);
        Assert.Contains("- **Chain shown instead**: unavailable — the site's chain for any spindle could not be fetched (HTTP 500: Internal Server Error)", fallback);
        Assert.Contains("- **Gauge Length**: Unknown — there is no chain to add up", fallback);
        Assert.DoesNotContain("gaugeLengthMm=", fallback);
        Assert.Contains("No chain to `CAT40` was found", fallback);

        // the site refuses C6, fails on Capto C6, and gives its chain for any spindle
        string holderId = G("busy-holder");
        var holder = Comp(holderId, "C6-391.14-20 080", "Sandvik Coromant", "ADPRS", "Collet chuck", dia: 63, len: 80);
        var asked = new List<string?>();
        _api.AssemblyFor = (_, spindle) =>
        {
            asked.Add(spindle);
            return spindle switch
            {
                null => new AssemblyChain([new AssemblyStep(holder, 2)], true, "mounts in a Capto C6 spindle"),
                "Capto C6" => throw serverError,
                _ => throw UnknownSpindle(spindle),
            };
        };
        string retry = await Tools().BuildAssemblyToSpindle(id, spindle: "C6");
        Assert.Equal(["C6", "Capto C6", null], asked);
        Assert.DoesNotContain("ERROR", retry);
        Assert.Contains("requested `C6` is **not a spindle name tools.encycam.com knows** — no spindle 'C6'", retry);
        Assert.Contains("; asking again as `Capto C6` failed (HTTP 500: Internal Server Error)", retry);
        // the chain for any spindle stands on what C6 names, but the site was never asked for C6: it is not called a match
        Assert.Contains("- **Chain shown instead**: the site's chain for any spindle — mounts in a Capto C6 spindle — which reads as the requested `C6` by name, though the site did not confirm the chain for it", retry);
        Assert.DoesNotContain("matched", retry);
        Assert.DoesNotContain("gaugeLengthMm=", retry);
        Assert.Contains("the site did not confirm it for `C6`: check it with `assemble_to_spindle`", retry);

        // no answer at all from the chain for any spindle
        _api.AssemblyFor = (_, spindle) => spindle != null
            ? new AssemblyChain([], false, "no chain from here reaches a CAT40 spindle")
            : throw new HttpRequestException("connection reset");
        string reset = await Tools().BuildAssemblyToSpindle(id, spindle: "CAT40");
        Assert.Contains("could not be fetched (the site did not answer)", reset);

        // the web server's page in its place is not shown
        _api.AssemblyFor = (_, spindle) => spindle != null
            ? new AssemblyChain([], false, "no chain from here reaches a CAT40 spindle")
            : throw new ToolsHttpException(502, "<html><head><title>502 Bad Gateway</title></head></html>");
        Assert.Contains("could not be fetched (HTTP 502)", await Tools().BuildAssemblyToSpindle(id, spindle: "CAT40"));

        // the first answer is the one the reply rests on: without it, the failure is the reply
        _api.AssemblyFor = (_, _) => throw serverError;
        Assert.StartsWith("ERROR:", await Tools().BuildAssemblyToSpindle(id, spindle: "CAT40"));
    }

    [Fact]
    public async Task BuildAssemblyToSpindleAsksAgainOnlyForANameThatIsASpindleAlone()
    {
        string id = G("form-f");
        string holderId = G("form-f-holder");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "H3021718-10", "Walter", "MILSQS", "Solid end mill", dia: 10, len: 72),
            Params("""{"Cutting diameter":"10 mm","Overall length":"72 mm","Usable length":"30 mm"}"""));
        var hskA = Comp(holderId, "HSK-A63 shrink chuck 10", "Haimer", "ADPRS", "Shrink chuck", dia: 27, len: 80);
        var asked = new List<string?>();
        _api.AssemblyFor = (_, spindle) =>
        {
            asked.Add(spindle);
            return spindle switch
            {
                // an HSK-A63 or an SK40 chain would be "matched" - for a spindle the caller did not ask
                "HSK63" => new AssemblyChain([new AssemblyStep(hskA, 3)], true, "mounts in a HSK63 spindle"),
                "SK40" => new AssemblyChain([], true, "mounts in a SK40 spindle"),
                null => new AssemblyChain([new AssemblyStep(hskA, 3)], true, "mounts in a HSK63 spindle"),
                _ => throw UnknownSpindle(spindle),
            };
        };

        // a form letter after the size: HSK-F63, not the HSK-A63 the first family found says
        string formF = await Tools().BuildAssemblyToSpindle(id, spindle: "HSK63 form F");
        Assert.Equal(["HSK63 form F", null], asked);
        Assert.Contains("requested `HSK63 form F` is **not a spindle name tools.encycam.com knows**", formF);
        Assert.Contains("nor can this tool read it as one: write the spindle alone, e.g. HSK-F63, SK40, Capto C6", formF);
        Assert.DoesNotContain("matched", formF);
        Assert.Contains("which this tool cannot compare with the requested `HSK63 form F`", formF);

        // another standard after the taper: ISO40 is DIN 69871, DIN 2080 is NT
        asked.Clear();
        string din = await Tools().BuildAssemblyToSpindle(id, spindle: "ISO40 DIN 2080");
        Assert.Equal(["ISO40 DIN 2080", null], asked);
        Assert.DoesNotContain("matched", din);

        // a name that is a spindle and nothing more is still asked again as the site spells it
        Assert.Null(WorkflowTools.ToApiSpindleName("HSK63 form F"));
        Assert.Null(WorkflowTools.ToApiSpindleName("ISO40 DIN 2080"));
        Assert.Equal("HSK63", WorkflowTools.ToApiSpindleName("HSK-A63"));
        Assert.Equal("HSK-F63", WorkflowTools.ToApiSpindleName("HSK-F63"));
        Assert.Equal("Capto C6", WorkflowTools.ToApiSpindleName("C6"));
        Assert.Equal("Capto C6", WorkflowTools.ToApiSpindleName("Capto C6 spindle"));
        Assert.Equal("SK40", WorkflowTools.ToApiSpindleName("DIN 69871 A40"));
        Assert.Equal("BT40", WorkflowTools.ToApiSpindleName("MAS BT40"));

        // the audit does not check a shelf against a name it cannot read
        string libId = G("form-f-shelf");
        _api.Libraries[libId] = Lib(libId, "Form F",
            AssemblyRow(G("ff1"), "Mill", "T1", "P1", "MAIN", LooseItem(holderId, "HSK-A63 shrink chuck 10"), LooseItem(id, "H3021718-10")));
        string audit = await Tools().AuditWarehouseShelf(libId, targetSpindle: "HSK63 form F");
        Assert.Contains("`HSK63 form F` is not a spindle name this audit can read", audit);
        Assert.DoesNotContain("MISMATCH", audit);
    }

    [Fact]
    public async Task WorkflowToolsReadFullWidthDigitsWithoutFailing()
    {
        // a name typed on a Japanese keyboard: full-width digits are the same digits, and never an exception
        Assert.Equal("BT40", WorkflowTools.SpindleOf("BT４０ chuck")?.Display);
        Assert.Equal("BT40", WorkflowTools.ToApiSpindleName("BT４０"));
        Assert.Equal("HSK-A63", WorkflowTools.SpindleOf("ＨＳＫ６３")?.Display);
        Assert.Null(WorkflowTools.SpindleOfKey("gtc:HSK01C０630"));
        Assert.Null(WorkflowTools.Millimetres("１２ mm"));
        Assert.Null(WorkflowTools.ToolNumberOf("T１"));

        string id = G("fw-mill");
        string holderId = G("fw-holder");
        _api.Components[id] = new ComponentDetail(
            Comp(id, "MS4JC-D1000", "MOLDINO", "MILSQS", "Solid end mill", dia: 10, len: 75),
            Params("""{"Cutting diameter":"10 mm","Overall length":"75 mm"}"""));
        var holder = Comp(holderId, "BT40-SK10-90", "BIG Daishowa", "ADPRS", "Collet chuck", dia: 32, len: 90);
        var asked = new List<string?>();
        _api.AssemblyFor = (_, spindle) =>
        {
            asked.Add(spindle);
            return spindle == "BT40" || spindle == null
                ? new AssemblyChain([new AssemblyStep(holder, 1)], true, "mounts in a BT40 spindle")
                : throw UnknownSpindle(spindle);
        };

        string reply = await Tools().BuildAssemblyToSpindle(id, spindle: "BT４０");
        Assert.DoesNotContain("ERROR", reply);
        Assert.Equal(["BT４０", "BT40"], asked);
        Assert.Contains("matched requested `BT４０` (tools.encycam.com does not know `BT４０`; asked as `BT40`)", reply);

        string libId = G("fw-shelf");
        _api.Libraries[libId] = Lib(libId, "Full width",
            AssemblyRow(G("fw1"), "Mill", "T1", "P1", "MAIN", LooseItem(holderId, "BT４０ collet chuck"), LooseItem(id, "MS4JC-D1000")));
        string audit = await Tools().AuditWarehouseShelf(libId, targetSpindle: "BT４０");
        Assert.Contains("**Scorecard: PASS**", audit);
    }

    // ------------------------------------------------------------------ 2. compare_components

    [Fact]
    public async Task CompareComponentsReadsTheIsoNamesTheApiReturnsAndSurvivesAFailingCompat()
    {
        string sandvik = G("iso1");
        string iscar = G("iso2");
        string walter = G("iso3");

        _api.Components[sandvik] = new ComponentDetail(
            Comp(sandvik, "2P342-1000-PA 1730", "Sandvik Coromant", "MILSQS", "CoroMill Plura", dia: 10, len: 72),
            Params("""{"Cutting diameter":"10 mm","Overall length":"72 mm","Depth of cut maximum":"22 mm","Connection diameter machine side":"10 mm","Coating name":"TiAlN","Grade manufacturers designation":"1730","Grade identification":"HC","Coolant entry style code":"0","3D model":"76269543.stp","Picture":"1495674"}"""));
        _api.Components[iscar] = new ComponentDetail(
            Comp(iscar, "EC100B22-4C10-75", "Iscar", "MILSQS", "Solid end mill", dia: 10, len: 75, model: false),
            Params("""{"Cutting diameter":"10.00 mm","Overall length":"75.00 mm","Depth of cut maximum":"22.00 mm","Connection diameter machine side":"10.00 mm","Coating name":"AlTiN","GRADE":"IC900","Coolant supply property":"1","3D model":"STP - 2300676-x - Basic-mm.stp"}"""));
        // Walter keeps some codes as they are
        _api.Components[walter] = new ComponentDetail(
            Comp(walter, "H3021718-10", "Walter", "MILSQS", "Solid end mill", dia: 10, len: 72),
            Params("""{"Cutting diameter":"10 mm","Overall length":"72 mm","Connection diameter machine side":"10 mm","LU":"30 mm","LCF":"22","Coating name":"TiAlN","Coolant entry style code":"1"}"""));
        _api.Fail[nameof(IToolsApi.GetCompat)] = new ToolsHttpException(500, """{"status":500,"message":"Internal Server Error"}""");

        string reply = await Tools().CompareComponents($"{sandvik}, {iscar}, {walter}");

        Assert.Contains("## Component Comparison (3 components)", reply);
        Assert.Contains("| Diameter (DC) | 10 mm | 10 mm | 10 mm |", reply);
        Assert.Contains("| ⚡ Length (OAL) | 72 mm | 75 mm | 72 mm |", reply);
        Assert.Contains("| Shank / Coupling | 10 mm | 10.00 mm | 10 mm |", reply);
        Assert.Contains("| ⚡ Coating | TiAlN | AlTiN | TiAlN |", reply);
        Assert.Contains("| ⚡ Grade | 1730 | IC900 | — |", reply);
        Assert.Contains("| ⚡ Coolant | External / None | Internal | Internal |", reply);
        // Walter's codes sit in the rows the other makers spell out
        Assert.Contains("| ⚡ Usable length | — | — | 30 mm |", reply);
        Assert.Contains("| ⚡ Length chip flute | — | — | 22 |", reply);
        Assert.DoesNotContain("| ⚡ LU |", reply);
        Assert.DoesNotContain("LCF", reply);
        // 22 mm and 22.00 mm are one depth: the row differs only because Walter publishes none
        Assert.Contains("| ⚡ Depth of cut maximum | 22 mm | 22.00 mm | — |", reply);
        // the ISO rows in the standard's order, not the alphabet's
        Assert.True(reply.IndexOf("| Cutting diameter |", StringComparison.Ordinal)
                    < reply.IndexOf("| ⚡ Overall length |", StringComparison.Ordinal));
        // files the site keeps beside the parameters are no difference
        Assert.DoesNotContain("3D model", reply);
        Assert.DoesNotContain("Picture", reply);
    }

    [Fact]
    public async Task CompareComponentsBuildsSideBySideMatrixMarksDiffsAndIgnoresStatsErrors()
    {
        string id1 = G("cmp1");
        string id2 = G("cmp2");
        string id3 = G("cmp3");

        // Kennametal's and Walter's bare codes still read
        _api.Components[id1] = new ComponentDetail(
            Comp(id1, "Plura 10mm 4F", "Sandvik Coromant", "MIL", "Solid end mill", dia: 10, len: 72, model: true),
            Params("""{"DC":"10 mm","OAL":"72 mm","APMX":"22","ZEFP":"4","COATING":"TiAlN","CSP":"1"}"""));
        _api.Compats[id1] = new Compat("cyl:10", "Weldon Ø10", [], 8, [], [], 0, null);

        _api.Components[id2] = new ComponentDetail(
            Comp(id2, "ChatterFree 10mm 5F", "Iscar", "MIL", "Solid end mill", dia: 10, len: 80, model: false),
            Params("""{"DC":"10.0mm","OAL":"80 mm","APMX":"25","ZEFP":"5","COATING":"AlTiN","CSP":"0"}"""));
        _api.Compats[id2] = new Compat("cyl:10", "Cylindrical Ø10", [], 12, [], [], 0, null);

        _api.Components[id3] = new ComponentDetail(
            Comp(id3, "Plura 10mm 4F Copy", "Sandvik Coromant", "MIL", "Solid end mill", dia: 10, len: 72, model: true),
            Params("""{"DC":"10","OAL":"72 mm","APMX":"22","ZEFP":"4","COATING":"TiAlN","CSP":"1"}"""));
        _api.Compats[id3] = new Compat("cyl:10", "Weldon Ø10", [], 8, [], [], 0, null);

        // a 403 from cutting stats must not fail the comparison
        _api.Fail[nameof(IToolsApi.GetCuttingStats)] = new ToolsHttpException(403, "Forbidden");

        // mixed delimiters, whitespace, upper case and a duplicate id (deduplicated to 3)
        string input = $" {id1.ToUpperInvariant()}, {id2};\n{id1}\n{id3} ";
        string reply = await Tools().CompareComponents(input);

        Assert.Contains("## Component Comparison (3 components)", reply);
        Assert.Contains("| ⚡ Maker | Sandvik Coromant | Iscar | Sandvik Coromant |", reply);
        Assert.Contains("| Type / Kind | Solid end mill (MIL) | Solid end mill (MIL) | Solid end mill (MIL) |", reply);
        Assert.Contains("| Diameter (DC) | 10 mm | 10 mm | 10 mm |", reply);
        Assert.DoesNotContain("⚡ Diameter (DC)", reply);
        Assert.Contains("| ⚡ Length (OAL) | 72 mm | 80 mm | 72 mm |", reply);
        Assert.Contains("| ⚡ Coating | TiAlN | AlTiN | TiAlN |", reply);
        Assert.Contains("| ⚡ Coolant | Internal | External / None | Internal |", reply);
        Assert.Contains("| ⚡ 3D STEP Model | Yes | No | Yes |", reply);
        Assert.Contains("### ISO 13399 Parameters", reply);
        // the bare codes read as the ISO rows they are; 10 mm, 10.0mm and 10 are one diameter
        Assert.Contains("| Cutting diameter | 10 mm | 10.0mm | 10 |", reply);
        Assert.Contains("| ⚡ Depth of cut maximum | 22 | 25 | 22 |", reply);
        Assert.Contains("| ⚡ Peripheral effective cutting edge count | 4 | 5 | 4 |", reply);
        Assert.Contains("| ⚡ Coolant supply property | 1 | 0 | 1 |", reply);
        Assert.DoesNotContain("APMX", reply);
        Assert.DoesNotContain("ZEFP", reply);
        Assert.Contains("### Key Differences", reply);
        Assert.Contains("- **Length (OAL)**:", reply);
        Assert.Contains("- **Peripheral effective cutting edge count**:", reply);
    }

    [Fact]
    public async Task CompareComponentsValidatesIdCountAndFormatAndWorksWithIdenticalComponents()
    {
        string id1 = G("same1");
        string id2 = G("same2");
        string id3 = G("same3");
        string id4 = G("same4");
        string id5 = G("same5");

        Assert.StartsWith("ERROR:", await Tools().CompareComponents(""));
        Assert.StartsWith("ERROR:", await Tools().CompareComponents(id1));
        Assert.StartsWith("ERROR:", await Tools().CompareComponents($"{id1}, {id1.ToUpperInvariant()}"));
        Assert.StartsWith("ERROR:", await Tools().CompareComponents($"{id1},{id2},{id3},{id4},{id5}"));
        Assert.StartsWith("ERROR:", await Tools().CompareComponents($"{id1}, not-a-guid"));
        Assert.Empty(_api.Calls);

        // missing components (404)
        Assert.StartsWith("ERROR:", await Tools().CompareComponents($"{id1}, {id2}"));

        // identical components, known by their compatibility alone, with stats
        _api.Compats[id1] = new Compat("cap:C6", "Capto C6", [], 0, [], [], 0, Params("""{"DC":"12","OAL":"80"}"""));
        _api.Compats[id2] = new Compat("cap:C6", "Capto C6", [], 0, [], [], 0, Params("""{"DC":"12.0","OAL":"80"}"""));
        _api.CuttingStats[id1] = Params("""{"totalSetups":12}""");
        _api.CuttingStats[id2] = Params("""{"totalSetups":12}""");

        string reply = await Tools().CompareComponents($"{id1}\n{id2}");
        Assert.Contains("12 setups", reply);
        Assert.Contains("All compared specifications and ISO 13399 parameters match.", reply);
        Assert.DoesNotContain("| ⚡ ", reply);
    }

    [Fact]
    public async Task CompareComponentsComparesEveryParameterAndShowsTheOnesThatDifferFirst()
    {
        // two inserts that a long GTC record tells apart only past the 40th row
        static string Record(string weight, string style)
        {
            var p = new JsonObject();
            for (int i = 1; i <= 44; i++) p[$"Property {i:00}"] = $"{i} mm";
            p["Weight of item"] = weight;
            p["Tool style code"] = style;
            return p.ToJsonString();
        }
        string light = G("tail-1");
        string heavy = G("tail-2");
        _api.Components[light] = new ComponentDetail(
            Comp(light, "R390-11 T3 08M-PM 1130", "Sandvik Coromant", "INSI", "CoroMill 390", dia: 11, len: 6.8), Params(Record("0.120 kg", "2P342")));
        _api.Components[heavy] = new ComponentDetail(
            Comp(heavy, "R390-11 T3 08M-PM 1130", "Sandvik Coromant", "INSI", "CoroMill 390", dia: 11, len: 6.8), Params(Record("0.480 kg", "2P160")));

        string reply = await Tools().CompareComponents($"{light}, {heavy}");

        Assert.DoesNotContain("All compared specifications and ISO 13399 parameters match.", reply);
        Assert.Contains("| ⚡ Weight of item | 0.120 kg | 0.480 kg |", reply);
        Assert.Contains("| ⚡ Tool style code | 2P342 | 2P160 |", reply);
        Assert.Contains("- **Weight of item**:", reply);
        Assert.Contains("- **Tool style code**:", reply);
        // the table is cut at 40 rows: the two that differ first, and the six left out are said to match
        Assert.True(reply.IndexOf("⚡ Weight of item", StringComparison.Ordinal) < reply.IndexOf("| Property 01 |", StringComparison.Ordinal));
        Assert.Contains("| Property 38 |", reply);
        Assert.DoesNotContain("| Property 39 |", reply);
        Assert.Contains("*(6 more parameters not shown: all of them match.)*", reply);

        // more differences than rows: every one is counted
        static string Diverging(int offset)
        {
            var p = new JsonObject();
            for (int i = 1; i <= 45; i++) p[$"Property {i:00}"] = $"{i + offset}";
            return p.ToJsonString();
        }
        string a = G("wide-1");
        string b = G("wide-2");
        _api.Components[a] = new ComponentDetail(Comp(a, "Wide A"), Params(Diverging(0)));
        _api.Components[b] = new ComponentDetail(Comp(b, "Wide B"), Params(Diverging(100)));

        string wide = await Tools().CompareComponents($"{a}, {b}");
        Assert.Contains("*(5 more parameters not shown: 5 of them differ.)*", wide);
        Assert.Contains("- …and 5 more differing parameters not shown in the table.", wide);
    }

    [Fact]
    public async Task CompareComponentsReadsOneValueWrittenTwoWaysAsTheSame()
    {
        // one drill twice: once as TaeguTec's catalogue writes it, once as another record writes the same figures
        string korean = G("tdr-1");
        string plain = G("tdr-2");
        _api.Components[korean] = new ComponentDetail(
            Comp(korean, "TDR125-3D", "TaeguTec", "DRLSCS", "TDR", dia: 12.5, len: 102),
            Params("""{"Cutting diameter":"12.5 mm","Depth of cut maximum":"22 mm","Usable length":"30 mm","Point angle":"140°","Coolant supply property":"O"}"""));
        _api.Components[plain] = new ComponentDetail(
            Comp(plain, "TDR125-3D", "TaeguTec", "DRLSCS", "TDR", dia: 12.5, len: 102),
            Params("""{"Cutting diameter":"12,5 mm","Depth of cut maximum":"22","LU":"30","SIG":"140","Coolant supply property":"1"}"""));

        string same = await Tools().CompareComponents($"{korean}, {plain}");

        Assert.Contains("| Cutting diameter | 12.5 mm | 12,5 mm |", same);
        Assert.Contains("| Depth of cut maximum | 22 mm | 22 |", same);
        Assert.Contains("| Usable length | 30 mm | 30 |", same);
        Assert.Contains("| Point angle | 140° | 140 |", same);
        Assert.Contains("| Coolant supply property | O | 1 |", same);
        Assert.Contains("| Coolant | Internal | Internal |", same);
        Assert.DoesNotContain("| LU |", same);
        Assert.DoesNotContain("| SIG |", same);
        Assert.Contains("All compared specifications and ISO 13399 parameters match.", same);

        // X and N are TaeguTec's "without": they differ from O, and match a 0
        string blade = G("tgb-1");
        string head = G("tgb-2");
        _api.Components[blade] = new ComponentDetail(
            Comp(blade, "TGB26C", "TaeguTec", "TRNPRT", "TGB", dia: null, len: 110),
            Params("""{"Coolant supply property":"X"}"""));
        _api.Components[head] = new ComponentDetail(
            Comp(head, "TGB26C", "TaeguTec", "TRNPRT", "TGB", dia: null, len: 110),
            Params("""{"Coolant supply property":"N"}"""));

        Assert.Contains("| Coolant | External / None | External / None |", await Tools().CompareComponents($"{blade}, {head}"));
        string mixed = await Tools().CompareComponents($"{korean}, {blade}");
        Assert.Contains("| ⚡ Coolant | Internal | External / None |", mixed);
        Assert.Contains("| ⚡ Coolant supply property | O | X |", mixed);
    }

    // ------------------------------------------------------------------ 3. audit_warehouse_shelf

    [Fact]
    public async Task AuditWarehouseShelfDetectsCollisionsMissingItemsSpindleMismatchesAndDuplicates()
    {
        string libId = G("shelf1");
        string dupCutter = G("dup-cut");
        string hskHolder = G("hsk-h");
        string btHolder = G("bt-h");
        string genericHolder = G("gen-h");
        string gonePart = G("gone-p");
        string goneLoose = G("gone-l");

        // a holder whose name says no taper stands on what its connection says
        _api.Compats[genericHolder] = new Compat("sk:40", "SK40", [], 0, [], [], 1, null);

        var asm1 = AssemblyRow(G("a1"), "Rough Mill", "T12", "Pocket 5", "MAIN",
            LooseItem(hskHolder, "HSK63 ER32 Chuck"),
            LooseItem(dupCutter, "10mm End Mill"));

        var asm2 = AssemblyRow(G("a2"), "Finish Mill", "t012", "pocket  5", "MAIN",
            LooseItem(btHolder, "BT40-ER32-80"),
            LooseItem(dupCutter, "10mm End Mill"));

        var asm3 = AssemblyRow(G("a3"), "Broken Drill", "T15", "Pocket 8", "MAIN",
            LooseItem(genericHolder, "Hydraulic Chuck 20"),
            LooseItem(gonePart, "Withdrawn Drill", present: false));

        _api.Libraries[libId] = Lib(libId, "5-Axis Mill Shop",
            asm1, asm2, asm3,
            LooseItem(dupCutter, "10mm End Mill"),
            LooseItem(goneLoose, "Old Insert", present: false));

        string reply = await Tools().AuditWarehouseShelf("5-Axis", targetSpindle: "HSK-A63");

        Assert.Contains("## Warehouse Shelf Audit: 5-Axis Mill Shop", reply);
        Assert.Contains("**Scorecard: ISSUES FOUND**", reply);
        Assert.Contains("T-number collision `T12`", reply);
        Assert.Contains("Pocket / place collision `Pocket 5`", reply);
        Assert.Contains("Withdrawn Drill", reply);
        Assert.Contains("Old Insert", reply);
        Assert.Contains("find_shelf_replacements", reply);
        Assert.Contains("top holder `BT40-ER32-80` is `BT40`", reply);
        Assert.Contains("top holder `Hydraulic Chuck 20` (connection `sk:40`) is `SK40`", reply);
        Assert.DoesNotContain("MISMATCH**: Assembly T12 Rough Mill", reply);
        // the same cutting tool loose and in two assemblies
        Assert.Contains("**10mm End Mill**", reply);
        Assert.Contains("appears 3× (loose, in T12 (Rough Mill), in t012 (Finish Mill)).", reply);
    }

    [Fact]
    public async Task AuditWarehouseShelfReadsToolNumbersAsEncyDoesOneMachineAtATime()
    {
        string libId = G("numbers");
        LibraryItem Row(string key, string number, string place, string? machine) =>
            MachineRow(G("asm-" + key), "Tool " + key, number, place, machine,
                LooseItem(G("holder-" + key), "HSK63 shrink chuck " + key), LooseItem(G("cutter-" + key), "End mill " + key));

        _api.Libraries[libId] = Lib(libId, "Numbers",
            // T1, 1, 01 and T 1 are tool 1 to ENCY: on one machine they collide
            Row("a", "T1", "P1", "DMU 50"),
            Row("b", "1", "P2", "DMU 50"),
            Row("c", "01", "P3", "DMU 50"),
            Row("d", "T 1", "P4", "dmu  50"),
            // another machine has a T1 and a pocket P1 of its own
            Row("e", "T1", "P1", "Hermle C42"),
            Row("f", "T7", "P7", "Hermle C42"),
            // a shelf's assemblies with no machine are numbered together
            Row("g", "T7", "P8", null),
            Row("h", "T07", "P9", null),
            // a place that names the machine is no pocket
            Row("i", "T20", "DMU 50", "DMU 50"),
            Row("j", "T21", "DMU 50", "DMU 50"));

        string reply = await Tools().AuditWarehouseShelf(libId);

        Assert.Contains("**T-number collision `T1`** on `DMU 50` (4 assemblies)", reply);
        Assert.Contains("**T-number collision `T7`** (2 assemblies)", reply);
        Assert.DoesNotContain("on `Hermle C42`", reply);
        Assert.DoesNotContain("place collision", reply);
        Assert.Contains("| Pocket / T-number collisions | 2 |", reply);
        Assert.Contains("ENCY numbers each tool 1", reply);

        Assert.Equal("1", WorkflowTools.ToolNumberOf("T01"));
        Assert.Equal("12", WorkflowTools.ToolNumberOf("Tool 12 rough"));
        Assert.Null(WorkflowTools.ToolNumberOf("Spare"));
    }

    [Fact]
    public async Task AuditWarehouseShelfReadsTheMachineFromAPlaceThatNamesOne()
    {
        LibraryItem At(string key, string number, string place) =>
            AssemblyRow(G("pl-" + key), "Tool " + key, number, place, "MAIN",
                LooseItem(G("pl-h-" + key), "HSK63 shrink chuck " + key), LooseItem(G("pl-c-" + key), "End mill " + key));

        // no setup machine: a place that is no pocket names the machine (web/AssemblySpec), and each has its T1
        string placedId = G("placed");
        _api.Libraries[placedId] = Lib(placedId, "Placed at machines",
            At("a", "T1", "DMU 50"),
            At("b", "T2", "DMU 50"),
            At("c", "T1", "Hermle C42"));

        string placed = await Tools().AuditWarehouseShelf(placedId);
        Assert.Contains("**Scorecard: PASS**", placed);
        Assert.Contains("| Pocket / T-number collisions | 0 |", placed);
        Assert.DoesNotContain("collision `", placed);

        // a machine and its pocket in one place, with or without a comma; a Hermle's pocket 12 is its own
        string pocketsId = G("pockets");
        _api.Libraries[pocketsId] = Lib(pocketsId, "Pockets at machines",
            At("d", "T3", "DMU 50, pocket 12"),
            At("e", "T4", "DMU 50 pocket 12"),
            At("f", "T3", "Hermle C42, pocket 12"),
            At("g", "T5", "Haas ST-20"),
            At("h", "T6", "Haas ST-20"),
            At("i", "T3", "DMU 50, P13"));

        string pockets = await Tools().AuditWarehouseShelf(pocketsId);
        Assert.Contains("**T-number collision `T3`** on `DMU 50` (2 assemblies)", pockets);
        Assert.Contains("**Pocket / place collision `pocket 12`** on `DMU 50` (2 assemblies)", pockets);
        Assert.DoesNotContain("Hermle", pockets);
        Assert.DoesNotContain("Haas", pockets);
        Assert.Contains("| Pocket / T-number collisions | 2 |", pockets);

        static string Read(string place)
        {
            var (machine, pocket) = WorkflowTools.PlaceOf(place);
            return $"{machine ?? "-"} | {pocket ?? "-"}";
        }
        Assert.Equal("DMU 50 | -", Read("DMU 50"));
        Assert.Equal("Hermle C42 | -", Read("Hermle C42"));
        Assert.Equal("Haas ST-20 | -", Read("Haas ST-20"));
        Assert.Equal("- | P12", Read("P12"));
        Assert.Equal("- | Pocket 5", Read("Pocket 5"));
        Assert.Equal("- | 12", Read("12"));
        Assert.Equal("- | Turret A", Read("Turret A"));
        Assert.Equal("- | Station 3", Read("Station 3"));
        Assert.Equal("- | Гнездо 4", Read("Гнездо 4"));
        Assert.Equal("DMU 50 | pocket 12", Read("DMU 50, pocket 12"));
        Assert.Equal("Okuma LB3000 | turret 1", Read("Okuma LB3000 turret 1"));
        Assert.Equal("- | magazine, pocket 12", Read("magazine, pocket 12"));
        Assert.Equal("- | -", Read("magazine"));
    }

    [Fact]
    public async Task AuditWarehouseShelfAsksTheSiteAFewHoldersAtATimeAndCountsTheLookupsThatFail()
    {
        string libId = G("busy-shelf");
        var failing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<LibraryItem>();
        for (int i = 1; i <= 20; i++)
        {
            string holder = G($"busy-h{i}");
            // named for no taper: only its connection says what it stands on - all but one HSK-A63
            string name = i == 3 ? "HSK-E63 shrink chuck 3" : $"Shrink chuck {i}";
            _api.Compats[holder] = new Compat("gtc:HSK01C0630", "HSK", [], 0, [], [], 1, null);
            if (i is 3 or 7 or 11) failing.Add(holder);
            rows.Add(AssemblyRow(G($"busy-a{i}"), $"Tool {i}", $"T{i}", $"P{i}", "MAIN",
                LooseItem(holder, name), LooseItem(G($"busy-c{i}"), $"End mill {i}")));
        }
        _api.Libraries[libId] = Lib(libId, "Busy", [.. rows]);

        int inFlight = 0, most = 0, asked = 0;
        var tally = new object();
        _api.BeforeCompat = async id =>
        {
            Interlocked.Increment(ref asked);
            int now = Interlocked.Increment(ref inFlight);
            lock (tally) most = Math.Max(most, now);
            try
            {
                await Task.Delay(15);
                if (failing.Contains(id))
                    throw new ToolsHttpException(429, """{"status":429,"message":"Too Many Requests"}""");
            }
            finally { Interlocked.Decrement(ref inFlight); }
        };

        string reply = await Tools().AuditWarehouseShelf(libId, targetSpindle: "HSK63");

        Assert.Equal(20, asked);
        Assert.InRange(most, 2, 8);
        // the holder whose lookup failed but whose name says its taper is still checked, by its name
        Assert.Contains("top holder `HSK-E63 shrink chuck 3` is `HSK-E63`", reply);
        Assert.Contains($"Assembly T7 Tool 7 [assembly id {G("busy-a7")}]: could not verify spindle interface against `HSK63` — the site did not answer for its top holder's connection.", reply);
        Assert.Contains("- **WARN**: 3 of 20 top-holder connection lookups failed (the site was busy or did not answer); of the 3 assemblies on those holders, 1 was checked by the holder's name only and 2 could not be checked — run the audit again.", reply);
        Assert.Contains("| Spindle mismatches (`HSK63`) | 1 (+2 unverified) |", reply);
        Assert.Contains("**Scorecard: ISSUES FOUND**", reply);
    }

    [Fact]
    public async Task AuditWarehouseShelfFlagsTheSameCutterOrAssemblyTwiceButNotASharedHolder()
    {
        string chuck = G("shared-chuck");
        string otherChuck = G("other-chuck");
        string er = G("er-chuck");
        string mill10 = G("mill10");
        string mill12 = G("mill12");

        string cleanId = G("shared-holders");
        _api.Libraries[cleanId] = Lib(cleanId, "Shared holders",
            AssemblyRow(G("s1"), "Rough 10", "T1", "P1", "MAIN", LooseItem(chuck, "HSK63 shrink chuck"), LooseItem(mill10, "End mill 10")),
            AssemblyRow(G("s2"), "Finish 12", "T2", "P2", "MAIN", LooseItem(chuck, "HSK63 shrink chuck"), LooseItem(mill12, "End mill 12")),
            AssemblyRow(G("s3"), "Drill 8", "T3", "P3", "MAIN", LooseItem(er, "HSK63 ER32 chuck"), LooseItem(G("collet8"), "ER32 collet 8"), LooseItem(G("drill8"), "Drill 8")),
            AssemblyRow(G("s4"), "Drill 6", "T4", "P4", "MAIN", LooseItem(er, "HSK63 ER32 chuck"), LooseItem(G("collet6"), "ER32 collet 6"), LooseItem(G("drill6"), "Drill 6")),
            // a spare chuck kept loose beside the ones in use
            LooseItem(chuck, "HSK63 shrink chuck"));

        string clean = await Tools().AuditWarehouseShelf(cleanId, targetSpindle: "HSK63");
        Assert.Contains("**Scorecard: PASS**", clean);
        Assert.Contains("| Duplicate tools | 0 |", clean);

        string dupId = G("dup-tools");
        _api.Libraries[dupId] = Lib(dupId, "Duplicates",
            AssemblyRow(G("d1"), "Rough 10", "T1", "P1", "MAIN", LooseItem(chuck, "HSK63 shrink chuck"), LooseItem(mill10, "End mill 10")),
            AssemblyRow(G("d2"), "Rough 10 sister", "T2", "P2", "MAIN", LooseItem(chuck, "HSK63 shrink chuck"), LooseItem(mill10, "End mill 10")),
            AssemblyRow(G("d3"), "Rough 10 long", "T3", "P3", "MAIN", LooseItem(otherChuck, "HSK63 shrink chuck long"), LooseItem(mill10, "End mill 10")),
            AssemblyRow(G("d4"), "Spot 7.5", "T4", "P4", "MAIN", LooseItem(er, "HSK63 ER32 chuck"), CustomPart("drill", 7.5, 80)),
            AssemblyRow(G("d5"), "Spot 7.5 copy", "T5", "P5", "MAIN", LooseItem(er, "HSK63 ER32 chuck"), CustomPart("drill", 7.5, 80)));

        string dup = await Tools().AuditWarehouseShelf(dupId);
        Assert.Contains("**Scorecard: WARNINGS**", dup);
        Assert.Contains("**End mill 10**", dup);
        Assert.Contains("appears 3× (in T1 (Rough 10), in T2 (Rough 10 sister), in T3 (Rough 10 long)) — T1 (Rough 10) and T2 (Rough 10 sister) are the same whole assembly.", dup);
        // a custom cutter is the same tool by its whole spec
        Assert.Contains("**custom drill Ø7.5 × 80 mm** appears 2× (in T4 (Spot 7.5), in T5 (Spot 7.5 copy)) — T4 (Spot 7.5) and T5 (Spot 7.5 copy) are the same whole assembly.", dup);
        Assert.DoesNotContain("**HSK63 shrink chuck**", dup);
        Assert.DoesNotContain("**HSK63 ER32 chuck**", dup);
        Assert.Contains("| Duplicate tools | 2 |", dup);
    }

    [Fact]
    public async Task AuditWarehouseShelfCountsDuplicatesOneMachineAtATimeAndNotByTheirInsert()
    {
        static LibraryItem Part(string id, string name, string kind) =>
            new(id, name, "kit-slug", true, kind, "Test Catalogue", null, null, null);

        // a lathe: two holders carry one insert, as turning holders do - no duplicate
        string cnmg = G("cnmg");
        string ccmt = G("ccmt");
        // a GTC part's kind is its product family: only its class says it is an insert
        _api.Components[cnmg] = new ComponentDetail(
            Comp(cnmg, "CNMG 12 04 08-PM 4325", "Sandvik Coromant", "INSI", "T-Max P", dia: 12.7, len: 4.76), null);
        string pclnl = G("pclnl");
        string latheId = G("lathe-dups");
        _api.Libraries[latheId] = Lib(latheId, "Okuma lathe",
            MachineRow(G("l1"), "OD rough", "T1", "Station 1", "Okuma LB3000", Part(pclnl, "PCLNL 2525M 12", "T-Max P"), Part(cnmg, "CNMG 12 04 08-PM 4325", "T-Max P")),
            MachineRow(G("l2"), "OD finish", "T2", "Station 2", "Okuma LB3000", Part(G("dclnl"), "DCLNL 2525M 12", "T-Max P"), Part(cnmg, "CNMG 12 04 08-PM 4325", "T-Max P")),
            MachineRow(G("l3"), "Face", "T3", "Station 3", "Okuma LB3000", Part(G("sclcl"), "SCLCL 2525M 12", "Turning holder"), Part(ccmt, "CCMT 12 04 08", "Insert")),
            MachineRow(G("l4"), "Back face", "T4", "Station 4", "Okuma LB3000", Part(G("sclcr"), "SCLCR 2525M 12", "Turning holder"), Part(ccmt, "CCMT 12 04 08", "Insert")),
            // the same holder and insert twice is the same whole assembly twice, insert or not
            MachineRow(G("l5"), "OD rough sister", "T5", "Station 5", "Okuma LB3000", Part(pclnl, "PCLNL 2525M 12", "T-Max P"), Part(cnmg, "CNMG 12 04 08-PM 4325", "T-Max P")));

        string lathe = await Tools().AuditWarehouseShelf(latheId);
        Assert.DoesNotContain("appears", lathe);
        Assert.Contains("- **OD rough**: the same whole assembly 2× on `Okuma LB3000` (in T1 (OD rough), in T5 (OD rough sister)).", lathe);
        Assert.Contains("| Duplicate tools | 1 |", lathe);
        Assert.Contains("inserts that several holders carry are not counted", lathe);

        // a mill kept for two machines is each machine's own T3; twice on one machine it is a duplicate
        string chuck = G("two-chuck");
        string mill10 = G("two-mill10");
        string mill12 = G("two-mill12");
        string millsId = G("two-machines");
        _api.Libraries[millsId] = Lib(millsId, "Two machines",
            MachineRow(G("m1"), "Rough 10", "T3", "P3", "DMU 50", Part(chuck, "HSK63 shrink chuck", "Shrink chuck"), Part(mill10, "End mill 10", "Solid end mill")),
            MachineRow(G("m2"), "Rough 10", "T3", "P3", "Hermle C42", Part(chuck, "HSK63 shrink chuck", "Shrink chuck"), Part(mill10, "End mill 10", "Solid end mill")),
            MachineRow(G("m3"), "Finish 12", "T7", "P7", "DMU 50", Part(chuck, "HSK63 shrink chuck", "Shrink chuck"), Part(mill12, "End mill 12", "Solid end mill")),
            MachineRow(G("m4"), "Finish 12 sister", "T8", "P8", "DMU 50", Part(chuck, "HSK63 shrink chuck", "Shrink chuck"), Part(mill12, "End mill 12", "Solid end mill")));

        string mills = await Tools().AuditWarehouseShelf(millsId);
        Assert.DoesNotContain("**End mill 10**", mills);
        Assert.Contains($"**End mill 12** `[id {mill12}]` appears 2× on `DMU 50` (in T7 (Finish 12), in T8 (Finish 12 sister)) — T7 (Finish 12) and T8 (Finish 12 sister) are the same whole assembly.", mills);
        Assert.Contains("| Duplicate tools | 1 |", mills);
        Assert.Contains("| Pocket / T-number collisions | 0 |", mills);
    }

    /// <summary>
    /// The cutter is the part the site names, not the last one. One mill with two inserts is the same mill twice, and one
    /// insert under two mills is no duplicate; an older site names neither cutter nor pocket, and the cutter is then the
    /// last part whose class is no insert's.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuditWarehouseShelfFindsOneMillWithOtherInsertsAndNotOneInsertUnderTwoMills(bool cutterSaid)
    {
        LibraryItem Part(string id, string name, string? seat = null) =>
            new(id, name, "kit-slug", true, seat == null ? "Indexable end mill" : "Insert", "Test Catalogue", null, null, null,
                Seat: cutterSaid ? seat : null, Section: seat == null ? "MIL" : "INSMIL");
        LibraryItem Cut(int at, LibraryItem row) => cutterSaid ? row with { Assembly = row.Assembly! with { Cutter = at } } : row;
        string chuck = G("cut-chuck"), mill = G("cut-mill16"), wide = G("cut-mill20"), r31 = G("cut-r31"), r08 = G("cut-r08");
        string id = G("copy-mills");
        _api.Libraries[id] = Lib(id, "Copy mills",
            Cut(1, AssemblyRow(G("c1"), "Rough", "T1", "P1", "MAIN", Part(chuck, "Chuck"), Part(mill, "F2339 D16"), Part(r31, "RD R3.1", "round RD10"))),
            Cut(1, AssemblyRow(G("c2"), "Finish", "T2", "P2", "MAIN", Part(chuck, "Chuck"), Part(mill, "F2339 D16"), Part(r08, "RD R0.8", "round RD10"))),
            Cut(1, AssemblyRow(G("c3"), "Wide", "T3", "P3", "MAIN", Part(chuck, "Chuck"), Part(wide, "F2339 D20"), Part(r31, "RD R3.1", "round RD10"))),
            Cut(1, AssemblyRow(G("c4"), "Wide bare", "T4", "P4", "MAIN", Part(chuck, "Chuck"), Part(wide, "F2339 D20"))));

        string reply = await Tools().AuditWarehouseShelf(id);

        Assert.Contains($"**F2339 D16** `[id {mill}]` appears 2× with different inserts (in T1 (Rough) with RD R3.1, in T2 (Finish) with RD R0.8).", reply);
        Assert.Contains($"**F2339 D20** `[id {wide}]` appears 2× with different inserts (in T3 (Wide) with RD R3.1, in T4 (Wide bare) with no insert).", reply);
        Assert.DoesNotContain("**RD R3.1**", reply);
        Assert.Contains("| Duplicate tools | 2 |", reply);
    }

    /// <summary>
    /// A drill head sits in its body as an insert does, so two bodies with one head are two tools. The pocket it names says so,
    /// also where the cutter is not named and the head stands last.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AuditWarehouseShelfCountsNoDrillHeadTwice(bool cutterSaid, bool seatSaid)
    {
        string head = G("head"), short_ = G("body3"), long_ = G("body5");
        // an older site names no seat either: only the head's class says it sits in a body
        _api.Components[head] = new ComponentDetail(Comp(head, "P6001", "Walter", "NSCDRL", "Drill head", dia: 12, len: 10), null);
        LibraryItem Drill(string name, string body, string number)
        {
            var row = AssemblyRow(G("dh-" + number), name, number, "P" + number, "MAIN",
                new(body, name, "kit-slug", true, "Drill body", "Test Catalogue", 12, 90, null),
                new(head, "P6001", "kit-slug", true, "Drill head", "Test Catalogue", 12, 10, null, Seat: seatSaid ? "P60 12" : null));
            return cutterSaid ? row with { Assembly = row.Assembly! with { Cutter = 0 } } : row;
        }
        string id = G("drill-heads");
        _api.Libraries[id] = Lib(id, "Exchangeable heads", Drill("Drill 3xD", short_, "1"), Drill("Drill 5xD", long_, "2"));

        string reply = await Tools().AuditWarehouseShelf(id);

        Assert.DoesNotContain("appears", reply);
        Assert.Contains("| Duplicate tools | 0 |", reply);
    }

    [Fact]
    public async Task AuditWarehouseShelfComparesSpindlesAsTheSiteDoes()
    {
        string hskId = G("hsk-shelf");
        string coded = G("coded-t");
        string codedF = G("coded-f");
        // Sandvik's names say no taper; the connection does: HSK07 is an HSK-T, HSK04 an HSK-F
        _api.Compats[coded] = new Compat("gtc:HSK07C0630", "HSK", [], 0, [], [], 3, null);
        _api.Compats[codedF] = new Compat("gtc:HSK04C0630", "HSK", [], 0, [], [], 3, null);
        LibraryItem On(string key, string number, string holder, string? holderId = null) =>
            AssemblyRow(G("h-" + key), "Tool " + key, number, "P" + number, "MAIN",
                LooseItem(holderId ?? G("hh-" + key), holder), LooseItem(G("hc-" + key), "End mill " + key));

        _api.Libraries[hskId] = Lib(hskId, "HSK shop",
            On("a", "1", "HSK-A63 shrink chuck"),
            On("b", "2", "HSK63A-ER32-100"),
            On("c", "3", "HSK-C63 collet chuck"),
            On("d", "4", "HSK-T63 turning adaptor"),
            On("e", "5", "392.41014-63 40 100", coded),
            On("f", "6", "HSK-E63 shrink chuck"),
            On("g", "7", "HSK-F63 ER16 chuck"),
            On("h", "8", "A1B05-63 40 100", codedF));

        string hsk = await Tools().AuditWarehouseShelf(hskId, targetSpindle: "HSK63");
        Assert.Contains("| Spindle mismatches (`HSK63`) | 3 |", hsk);
        Assert.Contains("top holder `HSK-E63 shrink chuck` is `HSK-E63`", hsk);
        Assert.Contains("top holder `HSK-F63 ER16 chuck` is `HSK-F63`", hsk);
        Assert.Contains("top holder `A1B05-63 40 100` (connection `gtc:HSK04C0630`) is `HSK-F63`", hsk);
        foreach (string fits in new[] { "HSK-A63 shrink chuck", "HSK63A-ER32-100", "HSK-C63 collet chuck", "HSK-T63 turning adaptor", "392.41014-63" })
            Assert.DoesNotContain($"top holder `{fits}", hsk);

        string taperId = G("taper-shelf");
        string sandvikSk = G("sandvik-sk");
        _api.Compats[sandvikSk] = new Compat("gtc:SKG11C0400", "Steep taper (SK / ISO)", [], 0, [], [], 3, null);
        _api.Libraries[taperId] = Lib(taperId, "Steep tapers",
            On("k", "1", "SK40 ER32 collet chuck"),
            On("l", "2", "DIN 69871 A40 shell mill arbor"),
            On("m", "3", "ISO 40 shrink chuck"),
            On("n", "4", "A2B05-40 32 100", sandvikSk),
            On("o", "5", "BT40 ER32 chuck"),
            On("p", "6", "CAT40 ER32 chuck"),
            On("q", "7", "NT40 ER32 chuck"));

        string taper = await Tools().AuditWarehouseShelf(taperId, targetSpindle: "ISO40");
        Assert.Contains("| Spindle mismatches (`ISO40`) | 3 |", taper);
        Assert.Contains("is `BT40`", taper);
        Assert.Contains("is `CAT40`", taper);
        Assert.Contains("is `NT40`", taper);
        Assert.DoesNotContain("`SK40 ER32 collet chuck` is", taper);
        Assert.DoesNotContain("A2B05-40 32 100", taper);

        // a target nobody can read is said so once, not taken for a mismatch on every assembly
        string unreadable = await Tools().AuditWarehouseShelf(taperId, targetSpindle: "Steilkegel");
        Assert.Contains("| Spindle mismatches (`Steilkegel`) | 0 (+1 unverified) |", unreadable);
        Assert.Contains("is not a spindle name this audit can read", unreadable);
    }

    [Theory]
    [InlineData("HSK-A63", "HSK63", true)]
    [InlineData("HSK63A-ER32-100", "HSK-A63", true)]
    [InlineData("HSK-C63", "HSK-A63", true)]
    [InlineData("HSK-T63", "HSK63", true)]
    [InlineData("HSK-E63", "HSK63", false)]
    [InlineData("HSK-F63", "HSK-E63", false)]
    [InlineData("HSK63", "HSK100", false)]
    [InlineData("ISO40", "SK40", true)]
    [InlineData("DIN 69871 A40", "ISO 40", true)]
    [InlineData("MAS BT40", "BT40", true)]
    [InlineData("BBT40", "BT40", true)]
    [InlineData("CAT40", "SK40", false)]
    [InlineData("BT40", "SK40", false)]
    [InlineData("NT40", "ISO40", false)]
    [InlineData("Capto C6", "PSC63", true)]
    [InlineData("C6-DCLNL-45065-12", "Coromant Capto C6", true)]
    [InlineData("gtc:CCS02C0630", "Capto C6", true)]
    [InlineData("gtc:SKG51C0400", "BT40", true)]
    [InlineData("gtc:SKG31C0400", "CAT40", true)]
    [InlineData("TmkCaptoConnection:Size=C6", "Capto C6", true)]
    [InlineData("vdi:40", "VDI40", true)]
    public void SpindlesClampAlikeAsTheSiteComparesThem(string a, string b, bool same)
    {
        var x = WorkflowTools.SpindleOf(a);
        var y = WorkflowTools.SpindleOf(b);
        Assert.NotNull(x);
        Assert.NotNull(y);
        Assert.Equal(same, x.ClampsLike(y));
    }

    [Theory]
    // a coupling's size in the unit its letter gives: C and H tenths of a millimetre, G hundredths
    [InlineData("gtc:HSK01C0630", "HSK-A63")]
    [InlineData("gtc:HSK01G6300", "HSK-A63")]  // WNT 62122228
    [InlineData("gtc:HSK01H1000", "HSK-A100")] // WNT 62122428
    [InlineData("gtc:HSK07G6300", "HSK-T63")]  // WNT 74573525
    [InlineData("gtc:KMT01C0320", "KM32")]
    [InlineData("gtc:KMT01G3200", "KM32")]     // Widia KM32TSFBH022029
    [InlineData("gtc:KMT01G4000", "KM40")]
    // a steep taper's letter is a variant, not a unit: Iscar's BT40, Widia's and WNT's SK40
    [InlineData("gtc:SKG51G0400", "BT40")]
    [InlineData("gtc:SKG10C0400", "SK40")]
    [InlineData("gtc:SKG17C0500", "SK50")]
    [InlineData("gtc:ZYV01G4000", "VDI40")]
    public void SpindleCodesReadTheirSizeInTheUnitTheirLetterGives(string key, string display) =>
        Assert.Equal(display, WorkflowTools.SpindleOfKey(key)?.Display);

    [Fact]
    public async Task AuditWarehouseShelfReadsAHundredthsCodedHolderAsTheSpindleItIs()
    {
        // WNT's HSK-A63 and Widia's KM40 holders, coded in hundredths, stand on the spindle their names say
        string wnt = G("wnt-hsk");
        string widia = G("widia-km");
        _api.Compats[wnt] = new Compat("gtc:HSK01G6300", "HSK-A", [], 0, [], [], 2, null);
        _api.Compats[widia] = new Compat("gtc:KMT01G4000", "KM", [], 0, [], [], 2, null);
        string hskId = G("wnt-shelf");
        _api.Libraries[hskId] = Lib(hskId, "WNT",
            AssemblyRow(G("w1"), "Mill", "T1", "P1", "MAIN", LooseItem(wnt, "62122228"), LooseItem(G("w-c"), "End mill 10")));
        Assert.Contains("**Scorecard: PASS**", await Tools().AuditWarehouseShelf(hskId, targetSpindle: "HSK-A63"));

        string kmId = G("widia-shelf");
        _api.Libraries[kmId] = Lib(kmId, "Widia",
            AssemblyRow(G("k1"), "Bore", "T1", "P1", "MAIN", LooseItem(widia, "KM40TSRCLNL12"), LooseItem(G("k-c"), "CNMG 12 04 08")));
        Assert.Contains("**Scorecard: PASS**", await Tools().AuditWarehouseShelf(kmId, targetSpindle: "KM40"));
        Assert.Contains("is `KM40`", await Tools().AuditWarehouseShelf(kmId, targetSpindle: "KM63"));
    }

    [Fact]
    public async Task AuditWarehouseShelfReportsPassWarningsAndShelfResolutionErrors()
    {
        string cleanId = G("clean");
        string dupOnlyId = G("duponly");
        string mill2Id = G("mill2");
        string c1 = G("c1");
        string h1 = G("h1");
        string c2 = G("c2");
        string h2 = G("h2");

        _api.Libraries[cleanId] = Lib(cleanId, "HSK63 Production",
            AssemblyRow(G("a1"), "Mill 10", "T1", "P1", "MAIN",
                LooseItem(h1, "HSK-A63 Shrink Chuck"),
                LooseItem(c1, "End Mill 10")));

        _api.Libraries[dupOnlyId] = Lib(dupOnlyId, "HSK63 Backup",
            AssemblyRow(G("a2"), "Mill A", "T1", "P1", "MAIN",
                LooseItem(h2, "HSK63 Collet Chuck"),
                LooseItem(c2, "End Mill 12")),
            LooseItem(c2, "End Mill 12"));

        _api.Libraries[mill2Id] = Lib(mill2Id, "Lathe Main");

        string passReply = await Tools().AuditWarehouseShelf(cleanId, targetSpindle: "HSK63");
        Assert.Contains("**Scorecard: PASS**", passReply);
        Assert.Contains("All checks passed", passReply);

        // only the same cutter in an assembly and loose
        string warnReply = await Tools().AuditWarehouseShelf("HSK63 Backup", targetSpindle: "HSK-A63");
        Assert.Contains("**Scorecard: WARNINGS**", warnReply);
        Assert.Contains("appears 2×", warnReply);

        string emptyReply = await Tools().AuditWarehouseShelf("Lathe Main");
        Assert.Contains("**Scorecard: PASS**", emptyReply);
        Assert.Contains("Shelf is empty", emptyReply);

        string ambig = await Tools().AuditWarehouseShelf("HSK63");
        Assert.StartsWith("ERROR:", ambig);
        Assert.Contains("HSK63 Production", ambig);
        Assert.Contains("HSK63 Backup", ambig);

        string notFound = await Tools().AuditWarehouseShelf("Nonexistent");
        Assert.StartsWith("ERROR:", notFound);
        Assert.Contains("Available shelves:", notFound);

        Assert.StartsWith("ERROR:", await Tools().AuditWarehouseShelf(G("nope")));
        Assert.StartsWith("ERROR:", await Tools().AuditWarehouseShelf("   "));
    }

    [Fact]
    public async Task AuditWarehouseShelfChecksMainSubSpindleDeclaration()
    {
        string libId = G("lathe");
        _api.Libraries[libId] = Lib(libId, "TurnMill",
            AssemblyRow(G("a1"), "OD Turn", "T01", "Turret 1", "MAIN", LooseItem(G("h1"), "VDI40 Holder")),
            AssemblyRow(G("a2"), "Sub Drill", "T02", "Turret 2", "SUB", LooseItem(G("h2"), "VDI40 Drill Holder")));

        string reply = await Tools().AuditWarehouseShelf(libId, targetSpindle: "MAIN");
        Assert.Contains("**Scorecard: ISSUES FOUND**", reply);
        Assert.Contains("declares spindle `SUB` (expected `MAIN`)", reply);
    }

    [Fact]
    public async Task AuditWarehouseShelfHandlesUnverifiedSpindleEmptyAssemblyAndDuplicateExactNames()
    {
        string unverifiedLib = G("unv");
        _api.Libraries[unverifiedLib] = Lib(unverifiedLib, "Mystery Holders",
            AssemblyRow(G("a1"), "Mystery Tool", "T1", "P1", "MAIN", LooseItem(G("h1"), "Plain Holder")));

        string warn = await Tools().AuditWarehouseShelf(unverifiedLib, targetSpindle: "HSK-A63");
        Assert.Contains("**Scorecard: WARNINGS**", warn);
        Assert.Contains("could not verify spindle interface", warn);

        string brokenLib = G("brk");
        _api.Libraries[brokenLib] = Lib(brokenLib, "Broken Shelf",
            AssemblyRow(G("a-empty"), "Empty Asm", "T1", "P1", "MAIN"),
            new LibraryItem(null, "Ghost Item", null, true, null, null, null, null, null));

        string broken = await Tools().AuditWarehouseShelf(brokenLib);
        Assert.Contains("**Scorecard: ISSUES FOUND**", broken);
        Assert.Contains("has **0 parts**", broken);
        Assert.Contains("unresolved (missing component ID)", broken);

        string dupA = G("dupA");
        string dupB = G("dupB");
        _api.Libraries[dupA] = Lib(dupA, "Shared Name");
        _api.Libraries[dupB] = Lib(dupB, "Shared Name");

        string dupErr = await Tools().AuditWarehouseShelf("Shared Name");
        Assert.StartsWith("ERROR: multiple shelves are named 'Shared Name'", dupErr);
        Assert.Contains(dupA, dupErr);
        Assert.Contains(dupB, dupErr);
    }

    // ------------------------------------------------------------------ 4. Locale invariance (de-DE & ru-RU)

    [Theory]
    [InlineData("de-DE")]
    [InlineData("ru-RU")]
    public async Task WorkflowToolsFormatNumbersWithInvariantCulture(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            string c1 = G("loc-c1");
            string c2 = G("loc-c2");
            string h1 = G("loc-h1");

            _api.Components[c1] = new ComponentDetail(
                Comp(c1, "Mill 10.5", "Sandvik", "MIL", "End mill", dia: 10.5, len: 72.5),
                Params("""{"Cutting diameter":"10.5 mm","Overall length":"72.5 mm","Usable length":"40,5 mm","Corner radius":"0.5 mm"}"""));
            _api.Compats[c1] = new Compat("cyl:10.5", "Cylindrical", [], 2, [], [], 0, null);
            _api.Assemblies[c1] = new AssemblyChain(
                [new AssemblyStep(Comp(h1, "HSK-A63 Chuck", "Haimer", "HLD", "Chuck", dia: 42.5, len: 85.25), 1)],
                true, "mounts in a HSK63 spindle");

            _api.Components[c2] = new ComponentDetail(
                Comp(c2, "Mill 10.5 Alt", "Iscar", "MIL", "End mill", dia: 10.5, len: 75.75),
                Params("""{"Cutting diameter":"10.50 mm","Overall length":"75.75 mm","Corner radius":"1.00 mm"}"""));
            _api.Compats[c2] = new Compat("cyl:10.5", "Cylindrical", [], 3, [], [], 0, null);

            string asmReply = await Tools().BuildAssemblyToSpindle(c1, spindle: "HSK-A63", overhangMm: 31.5, holeOrPocketDepthMm: 20.25);
            Assert.Contains("116.75 mm", asmReply); // 85.25 + 31.5
            Assert.Contains("L/D = 3.00", asmReply); // 31.5 / 10.5
            Assert.Contains("usable length 40.5 mm", asmReply); // a decimal comma read as the maker wrote it
            Assert.Contains("+11.25 mm margin", asmReply); // 31.5 - 20.25
            Assert.DoesNotContain("116,75", asmReply);
            Assert.DoesNotContain("3,00", asmReply);

            string cmpReply = await Tools().CompareComponents($"{c1}, {c2}");
            Assert.Contains("10.5 mm", cmpReply);
            Assert.Contains("72.5 mm", cmpReply);
            Assert.Contains("75.75 mm", cmpReply);
            Assert.DoesNotContain("10,5", cmpReply);
            Assert.DoesNotContain("72,5", cmpReply);

            string libId = G("loc-lib");
            _api.Libraries[libId] = Lib(libId, "Locale Shelf",
                AssemblyRow(G("la1"), "Mill", "T1", "P1", "MAIN", LooseItem(h1, "HSK-A63 Chuck"), LooseItem(c1, "Mill 10.5")));
            string auditReply = await Tools().AuditWarehouseShelf(libId, targetSpindle: "HSK-A63");
            Assert.Contains("**Scorecard: PASS**", auditReply);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }
}
