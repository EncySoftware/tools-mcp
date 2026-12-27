using System.Net;
using System.Text.Json;
using ToolsMcp;
using Xunit;
using static TestIds;

public class LibraryToolsTests : IDisposable
{
    private readonly FakeToolsApi _api = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tools-libraries-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset Updated = DateTimeOffset.Parse("2026-10-21T12:00:00Z");

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private LibraryTools Tools() => new(_api, new FakeTokens());

    private static Library Lib(string id, string name, params LibraryItem[] items) => new(id, name, Updated, Updated, items);

    private static LibraryItem Item(string component, string name, bool present) =>
        new(component, name, "drills", present, "Drill", "Drills Ø1–20 mm", 10, 70, null);

    private static string Described(string method) => ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(
        typeof(LibraryTools).GetMethod(method)!, typeof(System.ComponentModel.DescriptionAttribute))!).Description;

    /** A library keeps no word of which insert is whose and goes by the order. An agent puts the ids in order by these words. */
    [Theory]
    [InlineData(nameof(LibraryTools.CreateLibrary))]
    [InlineData(nameof(LibraryTools.AddToLibrary))]
    public void TheDescriptionSaysThatAnInsertStandsRightAfterItsTool(string method)
    {
        Assert.Contains("An insert goes with the nearest tool before it that takes it", Described(method));
        Assert.Contains("put each insert right after its tool in componentIds", Described(method));
    }

    /**
     * An insert added alone goes with none of the tools there. That these are not added twice reads as if none need be named.
     * A tool that stands in an assembly only is added again, loose, when named, and an assembly takes no part afterwards.
     */
    [Fact]
    public void AddingSaysToNameTheToolOfAnInsertAgain()
    {
        string said = Described(nameof(LibraryTools.AddToLibrary));
        Assert.Contains("a component that stands loose there already is not added twice.", said);
        Assert.EndsWith("put each insert right after its tool in componentIds, and name the tool again where the library has it "
            + "loose already (it is not added twice). A saved assembly takes no part afterwards: for an insert in one, keep it "
            + "anew with all its parts and the insert, and with its number, place, spindle, gauge length, setup and name "
            + "(create_assembly), and take the old one out (remove_from_library).", said);
    }

    /** What is said of an insert no tool of the library has. */
    private static string WithNoTool(string insert, string id) => $"  NOTE: insert {insert} [id {id}] goes with no tool - to give it one, "
        + "take it out (remove_from_library) and put it back right after its tool (add_to_library)";

    private static IEnumerable<string> Notes(string reply) => reply.Split(Environment.NewLine).Where(line => line.Contains("NOTE"));

    /**
     * An insert added for a mill of the library that was not named with it goes with no tool: the mill keeps its maker's size,
     * and only the answer can say so. An older site says neither what is an insert nor which tool it goes with.
     */
    [Theory]
    [InlineData(""" "seat":"seat:APKT","tool":null, """, true)]
    [InlineData(""" "seat":"seat:APKT", """, true)]
    [InlineData(""" "seat":"seat:APKT","tool":"MILL", """, false)]
    [InlineData(""" "seat":null,"tool":null, """, false)]
    [InlineData("", false)]
    public async Task AddingNamesAnInsertThatGoesWithNoTool(string site, bool named)
    {
        string shelf = G("shelf"), mill = G("mill"), insert = G("insert"), path = "/api/me/libraries/" + shelf;
        string before = $$"""{"component":"{{mill}}","name":"D25 mill","present":true}""";
        string added = $$"""{{{site.Replace("MILL", mill)}}"component":"{{insert}}","name":"APKT 1003","present":true}""";
        string Shelf(params string[] rows) => $$"""{"id":"{{shelf}}","name":"Mills","items":[{{string.Join(",", rows)}}]}""";
        var stub = new StubHandler().OnJson("GET", path, Shelf(before)).OnJson("POST", path + "/items", Shelf(added, before));

        string reply = await new LibraryTools(StubHandler.Api(stub), new FakeTokens()).AddToLibrary(shelf, [insert]);

        string[] notes = named ? [WithNoTool("APKT 1003", insert)] : [];
        Assert.Equal(notes, Notes(reply));
        Assert.StartsWith($"'Mills' [id {shelf}] now holds 2 items (was 1).", reply);
        Assert.EndsWith(Replies.InEncy, reply);
    }

    /** A library made with inserts no tool of it takes says so at once, as adding them later would. */
    [Theory]
    [InlineData(""" "seat":"seat:APKT","tool":null, """, true)]
    [InlineData(""" "seat":"seat:APKT","tool":"MILL", """, false)]
    [InlineData("", false)]
    public async Task CreatingNamesAnInsertThatGoesWithNoTool(string site, bool named)
    {
        string shelf = G("shelf"), mill = G("mill"), insert = G("insert");
        string rows = $$"""{"component":"{{mill}}","name":"D25 mill","present":true},{{{site.Replace("MILL", mill)}}"component":"{{insert}}","name":"APKT 1003","present":true}""";
        var stub = new StubHandler().OnJson("GET", "/api/me/libraries", "[]")
            .OnJson("POST", "/api/me/libraries", $$"""{"id":"{{shelf}}","name":"Mills","items":[{{rows}}]}""");

        string reply = await new LibraryTools(StubHandler.Api(stub), new FakeTokens()).CreateLibrary("Mills", [insert, mill]);

        string[] notes = named ? [WithNoTool("APKT 1003", insert)] : [];
        Assert.Equal(notes, Notes(reply));
        Assert.StartsWith($"Created 'Mills' [id {shelf}] with 2 items.", reply);
        Assert.EndsWith(Replies.InEncy, reply);
    }

    /** The insert of an assembly goes with its cutter, though the site names no tool for it. */
    [Fact]
    public async Task ShowLibraryNamesEachInsertThatGoesWithNoTool()
    {
        static LibraryItem Insert(string id, string name, string? tool = null) => Item(G(id), name, true) with { Seat = "seat:APKT", Tool = tool };
        _api.Libraries[G("L1")] = Lib(G("L1"), "Mills", Insert("i1", "APKT 1"), Insert("i2", "APKT 2"), Item(G("m1"), "D25 mill", true),
            Insert("i3", "APKT 3", G("m1")), Built("a1", Item(G("m2"), "D32 mill", true), Insert("i4", "APKT 4")));

        string[] notes = [WithNoTool("APKT 1", G("i1")), WithNoTool("APKT 2", G("i2"))];
        Assert.Equal(notes, Notes(await Tools().ShowLibrary(G("L1"))));
    }

    /**
     * On a shared shelf a tool the reader may not see reads as gone, and the site gives its insert no tool. A note would have
     * them take the insert out and put it after a tool they do see, and the owner's tool would lose it. The site looks back
     * past a tool that does not take an insert, so once a loose tool is gone nothing is said of the inserts after it. A saved
     * assembly that has lost a part is no loose tool.
     */
    [Fact]
    public async Task NothingIsSaidOfAnInsertThatStandsAfterAGoneTool()
    {
        static LibraryItem Insert(string id, string name) => Item(G(id), name, true) with { Seat = "seat:APKT" };
        _api.Libraries[G("L1")] = Lib(G("L1"), "Mills", Built("a1", Item(G("m0"), "D16 mill", false)) with { Present = false },
            Insert("i0", "APKT 0"), Item(G("m1"), "D25 mill", false), Insert("i1", "APKT 1"), Insert("i2", "APKT 2"),
            Item(G("m2"), "D32 mill", true), Insert("i3", "APKT 3"));

        // only the one ahead of the gone mill: the D32 mill may not take APKT 3, which is then the D25 mill's
        Assert.Equal([WithNoTool("APKT 0", G("i0"))], Notes(await Tools().ShowLibrary(G("L1"))));
    }

    [Fact]
    public async Task InvalidGaugeLengthsAndQueryParametersAreRejectedBeforeCallingTheSite()
    {
        string shelf = G("shelf"), part = G("part"), assembly = G("assembly");
        foreach (double value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1d, 1001d })
        {
            Assert.StartsWith("ERROR: gaugeLengthMm", await Tools().CreateAssembly(shelf, [part], gaugeLengthMm: value));
            Assert.StartsWith("ERROR: gaugeLengthMm", await Tools().UpdateAssembly(shelf, assembly, gaugeLengthMm: value));
            if (value != 1001d)
                Assert.StartsWith("ERROR: diameterToleranceMm", await Tools().FindShelfReplacements(shelf, part, value));
        }
        Assert.StartsWith("ERROR: gaugeLengthMm", await Tools().CreateAssembly(shelf, [part], gaugeLengthMm: 0));
        Assert.StartsWith("ERROR: page", await Tools().FindShelfReplacements(shelf, part, page: -1));
        Assert.StartsWith("ERROR: after", await Tools().CheckShelfAssemblyGap(shelf, assembly, -1));
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task ZeroClearsAnExistingGaugeAndIsAValidShelfQueryIndex()
    {
        string shelf = G("shelf"), part = G("part"), assembly = G("assembly");
        _api.Libraries[shelf] = Lib(shelf, "Mill", Item(part, "Mill", true) with
        {
            Component = null, Assembly = new LibraryAssembly(assembly, "T1", null, [], GaugeLengthMm: 42)
        });
        Assert.StartsWith("Updated", await Tools().UpdateAssembly(shelf, assembly, gaugeLengthMm: 0));
        Assert.Equal("{}", await Tools().FindShelfReplacements(shelf, part, 0, page: 0));
        Assert.Equal("{}", await Tools().CheckShelfAssemblyGap(shelf, assembly, 0));
    }

    private static LibraryTools RemovalWithResponses(Library before, Library after)
    {
        string path = $"/api/me/libraries/{before.Id}";
        var stub = new StubHandler()
            .OnJson("GET", path, JsonSerializer.Serialize(before))
            .OnJson("POST", path + "/items/remove", JsonSerializer.Serialize(after));
        return new LibraryTools(StubHandler.Api(stub), new FakeTokens());
    }

    [Theory]
    [InlineData("torus", 1d, null, null)]
    [InlineData("drill", null, 118d, null)]
    [InlineData("tap", null, null, 1.25)]
    public async Task RemovalChecksOnlyTheOptionalGeometryNamedByTheCaller(
        string family, double? radius, double? angle, double? pitch)
    {
        var stored = new CustomTool(family, 10, 70, CornerRadiusMm: radius, AngleDeg: angle, PitchMm: pitch);
        var before = Lib(G("shelf"), "Kept", new LibraryItem(null, null, null, true, family, "Custom", 10, 70, stored));
        var different = new CustomToolInput(family, 10, 70, CornerRadiusMm: radius + 1, AngleDeg: angle + 1, PitchMm: pitch + 0.25);
        var miss = await RemovalWithResponses(before, before).RemoveFromLibrary(before.Id, customTools: [different]);
        Assert.StartsWith("Removed 0. Not in the library:", miss);

        var hit = await RemovalWithResponses(before, before with { Items = [] })
            .RemoveFromLibrary(before.Id, customTools: [new CustomToolInput(family, 10, 70)]);
        Assert.StartsWith("Removed 1.", hit);
        Assert.DoesNotContain("Not in the library", hit);
    }

    [Fact]
    public async Task NewEntriesOnASharedShelfDoNotHideACompletedRemoval()
    {
        var before = Lib(G("shelf"), "Shared", Item(G("old"), "Old", true)) with { Shared = true };
        var after = before with { Items = [Item(G("a"), "A", true), Item(G("b"), "B", true)] };
        var reply = await RemovalWithResponses(before, after).RemoveFromLibrary(before.Id, [G("old")]);
        Assert.StartsWith("Removed 1.", reply);
    }

    [Theory]
    [InlineData(true, 0L)]
    [InlineData(false, 4294967296L)]
    public async Task EditsCarryTheRevisionReadBeforeTheChangeAndNeverRetryAConflict(bool add, long revision)
    {
        var shelf = Lib(G("shelf"), "Shared", Item(G("old"), "Old", true)) with { Shared = true, Revision = revision };
        string path = $"/api/me/libraries/{shelf.Id}";
        var stub = new StubHandler()
            .OnJson("GET", path, JsonSerializer.Serialize(shelf))
            .On("POST", path + (add ? "/items" : "/items/remove"), HttpStatusCode.Conflict, """{"message":"This library changed."}""");
        var tools = new LibraryTools(StubHandler.Api(stub), new FakeTokens());
        var reply = add ? await tools.AddToLibrary(shelf.Id, [G("new")]) : await tools.RemoveFromLibrary(shelf.Id, [G("old")]);

        Assert.Equal("ERROR: This library changed.", reply);
        Assert.Equal(2, stub.Requests.Count);
        using var request = JsonDocument.Parse(stub.Requests[1].Body!);
        Assert.Equal(revision, request.RootElement.GetProperty("expectedRevision").GetInt64());
    }

    [Theory]
    [InlineData("drill", 118)]
    [InlineData("spot", 90)]
    [InlineData("center", 90)]
    [InlineData("countersink", 90)]
    [InlineData("chamfer", 90)]
    public async Task AnExplicitUsualAngleMatchesAToolSavedWithoutAnAngle(string family, double angle)
    {
        var stored = new CustomTool(family, 10, 70);
        var before = Lib(G("shelf"), "Kept", new LibraryItem(null, null, null, true, family, "Custom", 10, 70, stored));
        var hit = await RemovalWithResponses(before, before with { Items = [] })
            .RemoveFromLibrary(before.Id, customTools: [new CustomToolInput(family, 10, 70, AngleDeg: angle)]);

        Assert.StartsWith("Removed 1.", hit);
        Assert.DoesNotContain("Not in the library", hit);
    }

    [Fact]
    public async Task ZeroRadiusMatchesOnlyTheSquareEndMillEvenWhenTheRadiusWasOmittedOnSave()
    {
        var tool = new CustomTool("endmill", 10, 70, Name: "Mill");
        var square = new LibraryItem(null, null, null, true, "endmill", "Custom", 10, 70, tool);
        var rounded = square with { Custom = tool with { CornerRadiusMm = 1 } };
        var before = Lib(G("shelf"), "Kept", square, rounded);
        var after = before with { Items = [rounded] };
        var named = new CustomToolInput("endmill", 10, 70, Name: " Mill ", CornerRadiusMm: 0);

        var hit = await RemovalWithResponses(before, after).RemoveFromLibrary(before.Id, customTools: [named]);
        Assert.Contains("holds 1 item:", hit);
        Assert.StartsWith("Removed 1.", hit);
        Assert.DoesNotContain("Not in the library", hit);
    }

    /** A second "Turning" beside the first is a duplicate the person did not ask for. */
    [Fact]
    public async Task ShelfGtcUsesDistinctAvailableAssemblyPartsAndReportsSkippedEntries()
    {
        var cutter = Item(G("cutter"), "Mill", true) with
        { Reference = new CatalogueReference("52102127", 84, null, 39, 1.5) };
        var assembly = new LibraryAssembly(G("a"), "T12", null, [cutter, cutter, Item(G("gone"), "Gone", false)]);
        _api.Libraries[G("shelf")] = Lib(G("shelf"), "Shelf", Item(G("loose"), "Loose drill", true),
            new LibraryItem(null, "Assembly", null, true, null, null, null, null, null, assembly));
        string detail = await Tools().ShowLibrary(G("shelf"));
        Assert.Contains("article 52102127", detail);
        Assert.Contains("overall minus shank 39 mm (calculated)", detail);
        string exported = await Tools().ExportShelfGtc(G("shelf"), _folder);
        Assert.Contains("Packaged 1/1 catalogue components of its assemblies.", exported);
        Assert.Contains("1 gone from the catalogue", exported);
        Assert.Equal(new[] { G("cutter") }, _api.LastGtc!.Value.Ids);
        Assert.True(File.Exists(Path.Combine(_folder, "Shelf-gtc.zip")));
    }

    private static LibraryItem Built(string id, params LibraryItem[] parts) =>
        new(null, "Assembly", null, true, null, null, null, null, null, new LibraryAssembly(G(id), "T1", null, parts));

    private static LibraryItem CustomDrill() =>
        new(null, null, null, true, "drill", "Custom", 6.8, 70, new CustomTool("drill", 6.8, 70));

    /** Only a shelf's assemblies go into its GTC package. Its 12 loose drills used to be left out without a word. */
    [Fact]
    public async Task ShelfGtcSaysWhatItLeftOutAndWhy()
    {
        var loose = Enumerable.Range(1, 12).Select(i => Item(G("loose" + i), "Drill " + i, true));
        _api.Libraries[G("shelf")] = Lib(G("shelf"), "Shelf",
        [
            .. loose, CustomDrill(),
            Built("a", Item(G("chuck"), "Chuck", true), Item(G("collet"), "Collet", true), Item(G("mill"), "Mill", true)),
            Built("b", Item(G("chuck"), "Chuck", true), Item(G("gone"), "Gone collet", false), CustomDrill()),
            Built("c", Item(G("gone"), "Gone collet", false)),
        ]);
        _api.GtcLeftOut = 1;

        string reply = await Tools().ExportShelfGtc(G("shelf"), _folder);

        Assert.Contains("Packaged 2/3 catalogue components of its assemblies. Left out: "
                        + "1 with no place in GTC (our own components and catalogue rows with no GTC class); "
                        + "1 gone from the catalogue; "
                        + "2 custom tools, which GTC does not carry; "
                        + "12 loose components, which are in no assembly (build_gtc_package packs components by id).", reply);
    }

    /** The site names the parts it found no place for: they are what to add by other means, so they are passed on. */
    [Fact]
    public async Task ShelfGtcNamesThePartsWithNoPlaceInIt()
    {
        var shelf = Lib(G("shelf"), "Shelf", Item(G("loose"), "Drill", true),
            Built("a", Item(G("chuck"), "Chuck", true), Item(G("mill"), "Mill", true)));
        var headers = new Dictionary<string, string>
        {
            ["X-Left-Out"] = "1", ["X-Left-Out-Why"] = Uri.EscapeDataString("Mill: its maker gives it no GTC class"),
        };
        var stub = new StubHandler()
            .OnJson("GET", $"/api/me/libraries/{shelf.Id}", JsonSerializer.Serialize(shelf))
            .OnReply("POST", "/api/pull/gtc", () => FakeToolsApi.GtcAnswer(1, headers));

        string reply = await new LibraryTools(StubHandler.Api(stub), new FakeTokens()).ExportShelfGtc(shelf.Id, _folder);

        Assert.Contains("Packaged 1/2 catalogue components of its assemblies. 1 part is not in the file: "
                        + "Mill: its maker gives it no GTC class. Left out: 1 loose component, which is in no assembly", reply);
    }

    /** "2 omitted" alone left the person to find at the machine which assemblies had not come, and why. */
    [Theory]
    [InlineData("Фреза Ø50: no shape; T15: no cutter", "Exported 8 of 10 assemblies. 2 assemblies are not in the file: Фреза Ø50: no shape; T15: no cutter. In ENCY")]
    [InlineData(null, "Exported 8 of 10 assemblies; 2 omitted. In ENCY")]
    public async Task TheToolListSaysWhichAssembliesAreNotInItAndWhy(string? why, string said)
    {
        var headers = new Dictionary<string, string> { ["X-Exported"] = "8", ["X-Left-Out"] = "2" };
        if (why != null) headers["X-Left-Out-Why"] = Uri.EscapeDataString(why);
        var stub = new StubHandler().On("GET", $"/api/me/libraries/{G("shelf")}/tools.tom", HttpStatusCode.OK, "list",
            "attachment; filename=\"Shelf.tom\"", "application/octet-stream", headers);

        string reply = await new LibraryTools(StubHandler.Api(stub), new FakeTokens()).ExportToolList(G("shelf"), _folder);

        Assert.Contains(said, reply);
    }

    /** Each assembly goes to the site as its parts: by the ids alone a second mill got the insert of another. */
    [Fact]
    public async Task ShelfGtcSaysWhichPartsEachAssemblyPutsTogether()
    {
        _api.Libraries[G("shelf")] = Lib(G("shelf"), "Shelf",
            Built("a", Item(G("chuck"), "Chuck", true), Item(G("mill16"), "Mill 16", true), Item(G("insert-a"), "Insert A", true),
                Item(G("gone"), "Gone", false)),
            Built("b", Item(G("chuck"), "Chuck", true), Item(G("mill25"), "Mill 25", true), Item(G("insert-b"), "Insert B", true)),
            // the same parts again under another T number say nothing new
            Built("c", Item(G("insert-a"), "Insert A", true), Item(G("chuck"), "Chuck", true), Item(G("mill16"), "Mill 16", true)));

        await Tools().ExportShelfGtc(G("shelf"), _folder);

        Assert.Equal([G("chuck"), G("mill16"), G("insert-a"), G("mill25"), G("insert-b")], _api.LastGtc!.Value.Ids);
        Assert.Equal(new[] { new[] { G("chuck"), G("mill16"), G("insert-a") }, new[] { G("chuck"), G("mill25"), G("insert-b") } },
            _api.LastGtc.Value.Assemblies!);
    }

    /** No pairing is dropped to fit a limit: an assembly left unsaid gets its insert by the order again. The site says if it is too many. */
    [Fact]
    public async Task ShelfGtcLeavesNoAssemblyOutOfWhatItPutsTogether()
    {
        _api.Libraries[G("shelf")] = Lib(G("shelf"), "Shelf", Enumerable.Range(0, 510)
            .Select(i => Built($"a{i}", Item(G($"mill{i % 30}"), "Mill", true), Item(G($"insert{i / 30}"), "Insert", true))).ToArray());

        await Tools().ExportShelfGtc(G("shelf"), _folder);

        Assert.Equal(510, _api.LastGtc!.Value.Assemblies!.Count);
    }

    [Fact]
    public async Task ShelfGtcCountsAPartAsLooseOnlyWhereNoAssemblyHasIt()
    {
        _api.Libraries[G("shelf")] = Lib(G("shelf"), "Shelf", Item(G("mill"), "Mill", true),
            Built("a", Item(G("chuck"), "Chuck", true), Item(G("mill"), "Mill", true)));

        string reply = await Tools().ExportShelfGtc(G("shelf"), _folder);

        Assert.Contains("Packaged 2/2 catalogue components of its assemblies.", reply);
        Assert.DoesNotContain("Left out", reply);
    }

    [Fact]
    public async Task AShelfWithoutAssembliesHasNothingForGtcAndSaysWhy()
    {
        _api.Libraries[G("shelf")] = Lib(G("shelf"), "Shelf", Item(G("c1"), "Drill", true), Item(G("c2"), "Mill", true));

        Assert.Equal("ERROR: The saved assemblies have no available catalogue components. Left out: 2 loose components, which are "
                     + "in no assembly (build_gtc_package packs components by id).", await Tools().ExportShelfGtc(G("shelf"), _folder));
        Assert.False(_api.Called(nameof(IToolsApi.BuildGtcPackage)));
    }

    [Fact]
    public async Task DuplicateChecksUseTheNameTheSiteWillStore()
    {
        string longName = new('X', 80);
        foreach (var (stored, supplied) in new[] { ("My library", " "), ("Turning", " Turn\ting "), (longName, longName + " extra") })
        {
            _api.Libraries[G("L9")] = Lib(G("L9"), stored);
            Assert.StartsWith("ERROR: you already have a library", await Tools().CreateLibrary(supplied));
        }
        Assert.False(_api.Called(nameof(IToolsApi.CreateLibrary)));
    }

    [Fact]
    public async Task CreateLibraryStopsAtASameNamedOne()
    {
        _api.Libraries[G("L9")] = Lib(G("L9"), "Turning");

        Assert.Equal($"ERROR: you already have a library named 'Turning' [id {G("L9")}] - add_to_library adds to it; "
                     + "force=true makes a second one", await Tools().CreateLibrary(" turning "));
        Assert.False(_api.Called(nameof(IToolsApi.CreateLibrary)));

        string forced = await Tools().CreateLibrary("Turning", force: true);
        Assert.Contains("Created 'Turning'", forced);
        Assert.Equal(2, _api.Libraries.Count);
    }

    [Fact]
    public async Task AddingSaysHowToOpenItInEncy()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Milling", Item(G("c1"), "10mm Drill", true));

        string reply = await Tools().AddToLibrary(G("L1"), componentIds: [G("c2")]);

        Assert.Contains("now holds 2 items (was 1)", reply);
        Assert.EndsWith(Replies.InEncy, reply);
        Assert.StartsWith("ERROR:", await Tools().AddToLibrary(G("L1")));
    }

    /** Taking one item out keeps the rest - one the supplier has since withdrawn included. */
    [Fact]
    public async Task RemoveKeepsWhatWasNotNamed()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Kept", Item(G("c1"), "10mm Drill", false), Item(G("c2"), "12mm Drill", true));

        string reply = await Tools().RemoveFromLibrary(G("L1"), componentIds: [G("c2")]);

        Assert.Contains("10mm Drill", reply);
        Assert.Contains("GONE from the catalogue", reply);
        Assert.DoesNotContain("12mm Drill", reply);
        Assert.Single(_api.Libraries[G("L1")].Items);
    }

    [Fact]
    public async Task ShowLibraryMarksItemsGoneFromTheCatalogue()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Kept", Item(G("c1"), "10mm Drill", false),
            new LibraryItem(null, null, null, true, "drill", "Custom tool", 7.5, 60, new CustomTool("drill", 7.5, 60)));

        string reply = await Tools().ShowLibrary(G("L1"));

        Assert.Contains("10mm Drill", reply);
        Assert.Contains("GONE from the catalogue", reply);
        Assert.Contains("custom drill Ø7.5 L 60 mm", reply);
    }

    [Fact]
    public async Task ListLibrariesCountsWhatIsGone()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Kept", Item(G("c1"), "10mm Drill", false), Item(G("c2"), "12mm Drill", true));

        Assert.Equal($"Kept [id {G("L1")}] - 2 items (1 gone from the catalogue), updated 2026-10-21", await Tools().ListLibraries());
        _api.Libraries.Clear();
        Assert.Equal("No libraries yet - create_library makes one.", await Tools().ListLibraries());
    }

    [Fact]
    public async Task DeleteSaysWhatWasDeleted()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Old");

        Assert.Equal("Deleted 'Old'.", await Tools().DeleteLibrary(G("L1")));
        Assert.Empty(_api.Libraries);
        Assert.Equal($"ERROR: no library {G("L1")}", await Tools().DeleteLibrary(G("L1")));
    }

    [Fact]
    public async Task TheLimitsComeFromTheServer()
    {
        _api.Fail[nameof(IToolsApi.CreateLibrary)] = new ToolsHttpException(400,
            """{"status":400,"message":"an account holds up to 50 libraries — delete one first"}""");

        Assert.Equal("ERROR: an account holds up to 50 libraries — delete one first", await Tools().CreateLibrary("New"));
    }

    /** The site answers a change to a shelf shared to read with "library not found", though the person has it in front of them. */
    [Fact]
    public async Task AShelfSharedToReadCannotBeChangedAndTheReplySaysSo()
    {
        const string refusal = "ERROR: you can read this shelf but not change it - create_library makes one of your own";
        var shelf = _api.Libraries[G("L1")] = Lib(G("L1"), "Team", Item(G("c1"), "Drill", true),
            Built("a1", Item(G("c1"), "Drill", true))) with { Shared = true, Role = "reader" };

        Assert.Equal(refusal, await Tools().AddToLibrary(G("L1"), [G("c2")]));
        Assert.Equal(refusal, await Tools().CreateAssembly(G("L1"), [G("c2")]));
        Assert.Equal(refusal, await Tools().UpdateAssembly(G("L1"), G("a1"), number: "T2"));
        Assert.Equal(refusal, await Tools().RemoveFromLibrary(G("L1"), [G("c1")]));
        Assert.Equal(refusal, await Tools().RenameLibrary(G("L1"), "Mine"));
        Assert.Equal(refusal, await Tools().DeleteLibrary(G("L1")));
        Assert.Same(shelf, _api.Libraries[G("L1")]);
    }

    [Fact]
    public async Task AnEditorChangesASharedShelfButDoesNotDeleteIt()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Team", Item(G("c1"), "Drill", true)) with { Shared = true, Role = "editor" };

        Assert.StartsWith("Renamed to 'Ours'", await Tools().RenameLibrary(G("L1"), "Ours"));
        Assert.Contains("now holds 2 items", await Tools().AddToLibrary(G("L1"), [G("c2")]));
        Assert.Equal("ERROR: you can change this shelf but not delete it - only its owner can", await Tools().DeleteLibrary(G("L1")));
        Assert.True(_api.Libraries.ContainsKey(G("L1")));
    }

    /** What the site says of anything else that is not there is kept, and a library that is not there is named as elsewhere. */
    [Fact]
    public async Task WhatIsNotThereIsNotMistakenForASharedShelf()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Mine", Built("a1", Item(G("c1"), "Drill", true)));

        Assert.Equal("ERROR: assembly not found", await Tools().UpdateAssembly(G("L1"), G("a2"), number: "T2"));
        Assert.Equal($"ERROR: no library {G("L2")}", await Tools().UpdateAssembly(G("L2"), G("a1"), number: "T2"));
        Assert.Equal($"ERROR: no library {G("L2")}", await Tools().RenameLibrary(G("L2"), "Ours"));
    }

    [Fact]
    public async Task ExportSavesTheLibraryAsAKit()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Turning");

        string reply = await Tools().ExportLibrary(G("L1"), folder: _folder);

        Assert.Contains("Saved: " + Path.Combine(_folder, "Turning.mKit"), reply);
        Assert.DoesNotContain("gone from the catalogue", reply);
    }

    [Theory]
    [InlineData(1, "1 part is gone from the catalogue and is not in the file (show_library marks it).")]
    [InlineData(7, "7 parts are gone from the catalogue and are not in the file (show_library marks them).")]
    public async Task ExportSaysHowManyPartsAreNotInTheFile(int gone, string said)
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Shelf",
            [Item(G("c0"), "Drill", true), .. Enumerable.Range(1, gone).Select(i => Item(G("c" + i), "Gone " + i, false))]);

        string reply = await Tools().ExportLibrary(G("L1"), folder: _folder);

        Assert.Contains($"Shelf.mKit. {said} Import", reply);
        // a part that is still in the catalogue can be left out too, and is counted apart
        _api.KitLeftOut = new LeftOut(1, "Special arbor 22: no connection published");
        Assert.Contains($".mKit. {said} 1 more part is not in the file: Special arbor 22: no connection published. Import",
            await Tools().ExportLibrary(G("L1"), folder: _folder));
    }

    [Fact]
    public async Task ExportNamesAPartThatIsInTheCatalogueAndNotInTheFile()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Shelf", Item(G("c0"), "Drill", true), Item(G("c1"), "Special arbor 22", true));
        _api.KitLeftOut = new LeftOut(1, "Special arbor 22: no connection published");
        Assert.Contains("Shelf.mKit. 1 part is not in the file: Special arbor 22: no connection published. Import",
            await Tools().ExportLibrary(G("L1"), folder: _folder));
    }

    [Fact]
    public async Task ALibraryNameIsNotALibraryId()
    {
        Assert.Equal("ERROR: 'Turning' is not a library id - list_libraries gives them", await Tools().DeleteLibrary("Turning"));
        Assert.Empty(_api.Calls);
    }

    /** A remove that found nothing said nothing: the reply listed the library as if it had worked. */
    [Fact]
    public async Task RemoveSaysWhatWasNotInTheLibrary()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Kept", Item(G("c1"), "10mm Drill", true));

        string reply = await Tools().RemoveFromLibrary(G("L1"), componentIds: [G("c2")]);

        Assert.Contains("Removed 0", reply);
        Assert.Contains("Not in the library: " + G("c2"), reply);
    }

    /**
     * The site takes a tap named without its pitch for the coarse one. With a fine one on the shelf it finds nothing to
     * take out and answers 200 all the same: "Removed 0.", and not a word of the tap that is there.
     */
    [Fact]
    public async Task ARemovalThatMatchedNothingNamesTheToolsItMayHaveMeant()
    {
        LibraryItem Custom(CustomTool t) => new(null, null, null, true, t.Family, "Custom", t.DiameterMm, t.LengthMm, t);
        var shelf = Lib(G("shelf"), "Kept",
            Custom(new CustomTool("tap", 10, 70, PitchMm: 1.25)), Custom(new CustomTool("tap", 10.2, 75, PitchMm: 1)),
            Custom(new CustomTool("tap", 12, 80, PitchMm: 1.75)), Custom(new CustomTool("drill", 10, 70)));

        string tap = await RemovalWithResponses(shelf, shelf).RemoveFromLibrary(shelf.Id, customTools: [new CustomToolInput("tap", 10, 70)]);
        Assert.StartsWith("Removed 0. Not in the library: custom tap Ø10 L 70 mm (near it: custom tap Ø10 L 70 mm, pitch 1.25 mm; "
                          + "custom tap Ø10.2 L 75 mm, pitch 1 mm - give all the numbers of the one that is meant).", tap);

        string drill = await RemovalWithResponses(shelf, shelf).RemoveFromLibrary(shelf.Id, customTools: [new CustomToolInput("drill", 6.8, 70)]);
        Assert.StartsWith("Removed 0. Not in the library: custom drill Ø6.8 L 70 mm.", drill);
    }

    /** A part of an assembly is no item of its own, and show_library gives such parts by name, without their ids. */
    [Fact]
    public async Task ARemovalOfAPartInAnAssemblyNamesTheAssembly()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Kept", Built("a1", Item(G("c1"), "Chuck", true)));

        string reply = await Tools().RemoveFromLibrary(G("L1"), componentIds: [G("c1")]);

        Assert.StartsWith($"Removed 0. Not in the library: {G("c1")} (a part of assembly id {G("a1")}, which comes out whole).", reply);
    }

    /** The shank was never shown, and a custom tool is told apart by it. */
    [Fact]
    public async Task ShowLibraryPrintsACustomToolsShank()
    {
        _api.Libraries[G("L1")] = Lib(G("L1"), "Kept", new LibraryItem(null, null, null, true, "drill", "Custom tool", 7.5, 60,
            new CustomTool("drill", 7.5, 60, 8, "My drill")));

        Assert.Contains("custom drill Ø7.5 L 60 mm, shank Ø8 mm (My drill)", await Tools().ShowLibrary(G("L1")));
    }
}
