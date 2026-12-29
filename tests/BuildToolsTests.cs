using ToolsMcp;
using Xunit;
using static TestIds;

public class BuildToolsTests : IDisposable
{
    private readonly FakeToolsApi _api = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tools-builds-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private BuildTools Tools() => new(_api, new FakeTokens());

    [Fact]
    public async Task BuildKitSavesTheKitAndSaysWhatItHolds()
    {
        string reply = await Tools().BuildKit("Turning", [G("c1"), G("c2")],
            [new CustomToolInput("drill", 7.3, 90)], folder: _folder);

        string path = Path.Combine(_folder, "Turning.mKit");
        Assert.Equal($"Saved: {path} - 2 components and 1 custom tools. Import it into ENCY's tool library.", reply);
        Assert.True(File.Exists(path));
        Assert.Equal([G("c1"), G("c2")], _api.LastBuild!.Value.Ids);
        Assert.Equal(new CustomTool("drill", 7.3, 90), _api.LastBuild.Value.Custom.Single());
    }

    /** "Import it" was all the reply said, and in ENCY a holder was missing. Its reason is what the person can act on. */
    [Theory]
    [InlineData(1, "Special arbor 22: no connection published", "1 part is not in the file: Special arbor 22: no connection published.")]
    [InlineData(2, "Special arbor 22: no bore; Fräser 12: no shank.", "2 parts are not in the file: Special arbor 22: no bore; Fräser 12: no shank.")]
    [InlineData(5, "Special arbor 22: no bore; Fräser 12: no shank", "5 parts are not in the file: Special arbor 22: no bore; Fräser 12: no shank; …")]
    [InlineData(3, "Drill 12; long: no shank; Fräser 12: no shank", "3 parts are not in the file: Drill 12; long: no shank; Fräser 12: no shank; …")]
    [InlineData(2, "Drill 12; long: no shank; Fräser 12: no shank", "2 parts are not in the file: Drill 12; long: no shank; Fräser 12: no shank.")]
    [InlineData(5, null, "5 parts are not in the file.")]
    public async Task AKitNamesThePartsThatAreNotInIt(int count, string? why, string said)
    {
        _api.KitLeftOut = new LeftOut(count, why);
        string reply = await Tools().BuildKit("Turning", [G("c1"), G("c2"), G("c3"), G("c4"), G("c5")], [new CustomToolInput("drill", 7.3, 90)], folder: _folder);
        Assert.Equal($"Saved: {Path.Combine(_folder, "Turning.mKit")} - 5 components and 1 custom tools asked for. {said} Import it into ENCY's tool library.", reply);
    }

    /** The site sends 500 characters at most. A text as long as that breaks off in an entry, even where there seem to be as many as are missing. */
    [Theory]
    [InlineData('x')]
    [InlineData('.')]
    public async Task ReasonsThatWereCutShowIt(char last)
    {
        string why = "Special arbor 22: no connection published; Fräser 12: ".PadRight(499, 'x');
        _api.KitLeftOut = new LeftOut(2, why + last);
        string reply = await Tools().BuildKit("Turning", [G("c1"), G("c2"), G("c3")], folder: _folder);
        Assert.EndsWith($"2 parts are not in the file: {why}{(last == '.' ? "" : last)}… Import it into ENCY's tool library.", reply);
        _api.KitLeftOut = new LeftOut(2, why);
        reply = await Tools().BuildKit("Turning", [G("c1"), G("c2"), G("c3")], folder: _folder);
        Assert.EndsWith($"{why}. Import it into ENCY's tool library.", reply);
    }

    [Fact]
    public async Task AKitWithAllItsPartsSaysNothingOfAny()
    {
        _api.KitLeftOut = new LeftOut(0, null);
        Assert.EndsWith(" - 1 components and 0 custom tools. Import it into ENCY's tool library.", await Tools().BuildKit("Turning", [G("c1")], folder: _folder));
    }

    /**
     * A socket's connections as a list, under the version 3 the site's kits declare, made two formats in one kit: on
     * 13.11 (SA-12) the nightly ENCY refused such a kit and every library with it. The site writes the one shape the
     * version names, so the tools offer no other.
     */
    [Fact]
    public void NoKitToolOffersASocketShape()
    {
        Assert.DoesNotContain(typeof(BuildTools).GetMethod(nameof(BuildTools.BuildKit))!.GetParameters(),
            p => p.Name == "socketShape");
        Assert.DoesNotContain(typeof(LibraryTools).GetMethod(nameof(LibraryTools.ExportLibrary))!.GetParameters(),
            p => p.Name == "socketShape");
    }

    /**
     * 30.11, in ENCY NB 3: a .mKit's drill or end mill with the maker's 3D model is seated by its very end, 40 mm further
     * out of the collet than the real one, while from GTC ENCY builds the tool itself and clamps it by the maker's
     * clamping length. Its GTC import leaves a turning holder's insert out (0.1 mm thick), so turning stays on the kit.
     * An agent picks the tool by these words.
     */
    [Fact]
    public void SupplierDrillsAndEndMillsGoToEncyAsGtcAndTurningHoldersAsAKit()
    {
        string kit = DescriptionOf(nameof(BuildTools.BuildKit));
        string gtc = DescriptionOf(nameof(BuildTools.BuildGtcPackage));

        Assert.Contains("drills, end mills, chucks and collets", kit);
        Assert.Contains("build_gtc_package", kit);
        Assert.Contains("turning holders", kit);
        Assert.Contains("drills, end mills, chucks and collets", gtc);
        Assert.Contains("build_kit", gtc);
        Assert.Contains("put each insert right after its mill", kit);
        Assert.Contains("put each insert right after its mill", gtc);
    }

    /** The agent reads this one where it fills assemblies: an id named there alone is passed over, and an older site pairs by the order. */
    [Theory]
    [InlineData(nameof(BuildTools.BuildKit))]
    [InlineData(nameof(BuildTools.BuildGtcPackage))]
    public void AssembliesSayWhereTheirIdsStand(string method)
    {
        var parameter = typeof(BuildTools).GetMethod(method)!.GetParameters().Single(p => p.Name == "assemblies");
        string said = ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(parameter,
            typeof(System.ComponentModel.DescriptionAttribute))!).Description;

        Assert.Contains("Every id of a list stands in componentIds too", said);
        Assert.Contains("right after its mill", said);
        Assert.Contains("indexable drill", said);
    }

    private static string DescriptionOf(string method) =>
        ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(
            typeof(BuildTools).GetMethod(method)!, typeof(System.ComponentModel.DescriptionAttribute))!).Description;

    [Fact]
    public async Task TheServersReasonComesThrough()
    {
        _api.Fail[nameof(IToolsApi.BuildKit)] =
            new ToolsHttpException(400, """{"status":400,"message":"select between 1 and 500 components"}""");

        Assert.Equal("ERROR: select between 1 and 500 components", await Tools().BuildKit("Kit", [], folder: _folder));
    }

    [Fact]
    public async Task CustomToolIsSavedUnderTheServersName()
    {
        string reply = await Tools().BuildCustomTool("drill", 7.5, 60, folder: _folder);

        Assert.Equal("Saved: " + Path.Combine(_folder, "7.5mm Drill.mKit") + ". Import it into ENCY's tool library.", reply);
        Assert.Equal(new CustomTool("drill", 7.5, 60), _api.LastCustomTool);
    }

    /** CAM-2510: a face mill says how it is held - bolted to an arbor by its bore, or by a shank - and the site builds it so. */
    [Fact]
    public async Task AFaceMillSaysHowItIsHeld()
    {
        await Tools().BuildCustomTool("facemill", 63, 40, mount: "arbor", boreMm: 27, folder: _folder);
        Assert.Equal(new CustomTool("facemill", 63, 40, Mount: "arbor", BoreMm: 27), _api.LastCustomTool);

        await Tools().BuildCustomTool("facemill", 63, 60, shankDiameterMm: 32, mount: "shank", folder: _folder);
        Assert.Equal(new CustomTool("facemill", 63, 60, 32, Mount: "shank"), _api.LastCustomTool);

        Assert.Equal(new CustomTool("facemill", 63, 40, Mount: "arbor", BoreMm: 22),
            new CustomToolInput("facemill", 63, 40, Mount: "arbor", BoreMm: 22).ToCustomTool());
    }

    /** The picks as GTC, for a system that reads it; what has no place in GTC is counted, not silently dropped. */
    [Fact]
    public async Task BuildGtcPackageSavesThePackageAndSaysWhatHadNoPlaceInIt()
    {
        _api.GtcLeftOut = 1;

        string reply = await Tools().BuildGtcPackage("Spindle", [G("c1"), G("c2")], _folder);

        string path = Path.Combine(_folder, "Spindle-gtc.zip");
        Assert.Equal($"Saved: {path} - a GTC package of 1 of the 2 parts; 1 has no place in GTC (our own components "
                     + "and catalogue rows with no GTC class are left out). " + BuildTools.GtcHint, reply);
        Assert.True(File.Exists(path));
        Assert.Equal([G("c1"), G("c2")], _api.LastGtc!.Value.Ids);
    }

    /** With the site's reasons the guess at them gives way; a site that sends none keeps it. */
    [Theory]
    [InlineData("Tap M8: the maker publishes no pitch", "a GTC package of 1 of the 2 parts. 1 part is not in the file: Tap M8: the maker publishes no pitch. ")]
    [InlineData(null, "a GTC package of 1 of the 2 parts; 1 has no place in GTC (our own components and catalogue rows with no GTC class are left out). ")]
    public async Task AGtcPackageSaysWhyAPartIsNotInIt(string? why, string said)
    {
        var headers = new Dictionary<string, string> { ["X-Left-Out"] = "1" };
        if (why != null) headers["X-Left-Out-Why"] = Uri.EscapeDataString(why);
        var stub = new StubHandler().OnReply("POST", "/api/pull/gtc", () => FakeToolsApi.GtcAnswer(1, headers));

        string reply = await new BuildTools(StubHandler.Api(stub), new FakeTokens()).BuildGtcPackage("Spindle", [G("c1"), G("c2")], _folder);

        Assert.EndsWith($"Spindle-gtc.zip - {said}{BuildTools.GtcHint}", reply);
    }

    [Fact]
    public async Task AGtcPackageOfEveryPartSaysSo()
    {
        string reply = await Tools().BuildGtcPackage("Spindle", [G("c1"), G("c2")], _folder);

        Assert.Equal($"Saved: {Path.Combine(_folder, "Spindle-gtc.zip")} - a GTC package of 2 parts. " + BuildTools.GtcHint,
            reply);
    }

    /** The agent says which insert goes with which mill; the ids are spelled as the site spells them. */
    [Fact]
    public async Task APickOfTheAgentsSaysWhichPartsArePutTogether()
    {
        string[] ids = [G("m1"), G("m2"), G("i1"), G("i2")];
        string[][] together = [[G("m1").ToUpperInvariant(), G("i1")], [G("m2"), G("i2")], []];

        await Tools().BuildKit("Mills", ids, assemblies: together, folder: _folder);
        await Tools().BuildGtcPackage("Mills", ids, _folder, together);

        string[][] said = [[G("m1"), G("i1")], [G("m2"), G("i2")]];
        Assert.Equal(said, _api.LastBuild!.Value.Assemblies!);
        Assert.Equal(said, _api.LastGtc!.Value.Assemblies!);
        string refused = await Tools().BuildGtcPackage("Mills", ids, _folder, [["ER16 collet"]]);
        Assert.StartsWith("ERROR: 'ER16 collet' is not a component id", refused);
    }

    [Fact]
    public async Task BuildGtcPackageRefusesWhatIsNoComponentId()
    {
        Assert.Equal("ERROR: 'ER16 collet' is not a component id - find_components gives them",
            await Tools().BuildGtcPackage("Spindle", [G("c1"), "ER16 collet"], _folder));
        Assert.False(_api.Called(nameof(IToolsApi.BuildGtcPackage)));
    }

    [Fact]
    public async Task AGtcPackageOfOurOwnPartsIsRefusedInTheServersWords()
    {
        _api.Fail[nameof(IToolsApi.BuildGtcPackage)] = new ToolsHttpException(400,
            """{"status":400,"message":"none of these parts comes from a supplier's catalogue with a GTC class"}""");

        Assert.Equal("ERROR: none of these parts comes from a supplier's catalogue with a GTC class",
            await Tools().BuildGtcPackage("Ours", [G("c1")], _folder));
    }

    [Fact]
    public async Task BuildKitWithNoComponentIdsStillBuildsItsCustomTools()
    {
        Assert.StartsWith("Saved:", await Tools().BuildKit("Kit", null!, [new CustomToolInput("drill", 7.3, 90)], folder: _folder));
        Assert.Empty(_api.LastBuild!.Value.Ids);
    }
}
