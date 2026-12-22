using ToolsMcp;
using Xunit;
using static TestIds;

public class SearchToolsTests
{
    private readonly FakeToolsApi _api = new();

    [Fact]
    public async Task OperationDrillsUseTheCallersTokenAndRejectInvalidBreakthrough()
    {
        Assert.Equal("{}", await Tools().FindOperationDrills(10, 40, "through", 1, "P"));
        Assert.Contains((nameof(FakeToolsApi.FindDrills), "t1"), _api.Calls);
        Assert.Contains("ERROR", await Tools().FindOperationDrills(10, 40, "cylinder", 1));
        Assert.Contains("ERROR", await Tools().FindOperationDrills(double.NaN, 40));
    }

    private SearchTools Tools() => new(_api, new FakeTokens());

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1)]
    public async Task InvalidDiametersAndPitchDoNotReachTheCatalogue(double invalid)
    {
        Assert.StartsWith("ERROR", await Tools().FindComponents(minDiameterMm: invalid));
        Assert.StartsWith("ERROR", await Tools().FindComponents(maxDiameterMm: invalid));
        Assert.StartsWith("ERROR", await Tools().FindComponents(pitchMm: invalid));
        Assert.False(_api.Called(nameof(IToolsApi.FindComponents)));
    }

    private static Component Mill(string id) => new(id, "TE90AP 120-W20-17", "End mill", "MIL", 20, 120,
        "taegutec-catalogue", "TaeguTec catalogue", 3, true, true, true, null, true, "TaeguTec");

    /** A page of 1000 rows is a catalogue a few calls at a time - the export the catalogues are closed against. */
    [Fact]
    public async Task PageSizeIsCappedAtFifty()
    {
        string reply = await Tools().FindComponents(query: "mill", pageSize: 1000);

        Assert.Equal(50, _api.LastQuery!.Size);
        Assert.Contains("at most 50", reply);
    }

    [Fact]
    public async Task FiltersReachTheApiUnderTheirNames()
    {
        await Tools().FindComponents(query: "q", kit: "k", classCode: "MIL", family: "Milling cutter", machineType: "mill",
            maker: "TaeguTec", coating: "TiAlN", coolant: "true", shank: "cyl", minDiameterMm: 10, maxDiameterMm: 12,
            fitsComponentId: G("c1"), buildableOnly: true, encyVersion: 3, sort: "diameter", descending: true, page: 2,
            pageSize: 10);

        Assert.Equal(new ComponentQuery("q", "k", "MIL", "Milling cutter", "mill", "TaeguTec", "TiAlN", "true", "cyl",
            10, 12, G("c1"), true, 3, "diameter", true, 2, 10), _api.LastQuery);

        // "not only buildable" is no filter at all, not "only what cannot be built"
        await Tools().FindComponents(query: "q");
        Assert.Null(_api.LastQuery!.Buildable);
    }

    /** The site knows a machine as mill or lathe and takes any other word for no filter: "milling" listed every part there is. */
    [Theory]
    [InlineData("mill", "mill")]
    [InlineData("Milling", "mill")]
    [InlineData("lathe", "lathe")]
    [InlineData(" turning ", "lathe")]
    [InlineData(" ", null)]
    public async Task AMachineGoesToTheSiteInItsOwnWord(string asked, string? sent)
    {
        await Tools().FindComponents(query: "q", machineType: asked);
        Assert.Equal(sent, _api.LastQuery!.MachineType);

        await Tools().SearchOptions(query: "q", machineType: asked);
        Assert.Equal(sent, _api.LastQuery!.MachineType);
    }

    [Theory]
    [InlineData("mill-turn")]
    [InlineData("mill,lathe")]
    public async Task AMachineTheSiteDoesNotKnowIsRefused(string asked)
    {
        string refusal = $"ERROR: machineType is mill, milling, lathe or turning, not '{asked}' - leave it out to search for both";
        Assert.Equal(refusal, await Tools().FindComponents(machineType: asked));
        Assert.Equal(refusal, await Tools().SearchOptions(machineType: asked));
        Assert.Empty(_api.Calls);
    }

    /**
     * A kit that does not exist and one the account may not see are the same to the site, and read as "0 found". Both
     * are said in describe_kit's words; a kit that is there and holds nothing of the kind still finds nothing.
     */
    [Fact]
    public async Task AKitTheAccountDoesNotSeeIsSaidToBeNone()
    {
        const string none = "ERROR: no kit 'dril' - list_kits shows the slugs this account can see";
        Assert.Equal(none, await new CatalogueTools(_api, new FakeTokens()).DescribeKit("dril"));
        Assert.Equal(none, await Tools().FindComponents(query: "tap", kit: "dril"));
        Assert.Equal(none, await Tools().SearchOptions(query: "tap", kit: "dril"));

        _api.KitDetails["drills"] = new KitDetail("drills", "Drills", "Hole-making tools", "MILLING", 3, "mkit", null, 37, [], []);
        // with spaces round it too: the site trims a kit to search in
        Assert.StartsWith("0 found, page 1 of 1", await Tools().FindComponents(query: "tap", kit: " drills "));
        Assert.Equal("Nothing matches these filters.", await Tools().SearchOptions(query: "tap", kit: "drills"));
    }

    [Fact]
    public async Task EachRowSaysWhatItGoesIntoAndTakes()
    {
        _api.Page = new ComponentsPage(1, 0, 20, [Mill(G("c1"))]);
        _api.Counts[G("c1")] = new CompatCounts(3, 2);

        string reply = await Tools().FindComponents(kit: "taegutec-catalogue");

        Assert.StartsWith("1 found, page 1 of 1", reply);
        Assert.Contains($"TE90AP 120-W20-17 [id {G("c1")}]", reply);
        Assert.Contains("goes into 3, takes 2", reply);
        Assert.DoesNotContain("no connection", reply);
    }

    [Theory]
    [InlineData("holders")]
    [InlineData("accepts")]
    public async Task PagingAFitSearchRetainsTheAnchorAndDirection(string direction)
    {
        var id = G("c1");
        _api.Page = new ComponentsPage(5, 1, 1, []);
        string reply = await Tools().FindComponents(fitsComponentId: id, fitDirection: direction, page: 1, pageSize: 1);
        Assert.Equal(direction, _api.LastQuery!.FitDirection);
        Assert.Contains($"page=2 (fitsComponentId=\"{id}\", fitDirection=\"{direction}\")", reply);
    }

    /** SA-11: a thread and a part number from a setup sheet go to the site as they were asked. */
    [Fact]
    public async Task AThreadAPitchAndAnExactNumberGoToTheSite()
    {
        _api.Page = new ComponentsPage(0, 0, 20, []);

        await Tools().FindComponents(query: "12212", maker: "Helical Solutions", exact: true, thread: " M10 ", pitchMm: 1.5);

        Assert.Equal("M10", _api.LastQuery!.Thread);
        Assert.Equal(1.5, _api.LastQuery.PitchMm);
        Assert.True(_api.LastQuery.Exact);
        await Tools().FindComponents(query: "q", pitchMm: 0);
        Assert.Null(_api.LastQuery!.PitchMm);
    }

    /** A cutter whose maker named no shank goes into nothing for that, and is said to: no holder is missing. */
    [Fact]
    public async Task APartWithNoConnectionIsSaidToHaveNone()
    {
        _api.Page = new ComponentsPage(1, 0, 20, [Mill(G("c1"))]);
        _api.Counts[G("c1")] = new CompatCounts(0, 0, Connected: false);

        string reply = await Tools().FindComponents(kit: "lmt-catalogue");

        Assert.Contains("goes into 0, takes 0 (no connection: its maker gives no shank or coupling)", reply);
    }

    /** what_fits sends here for the whole list, and "0 found" of what holds such a part says that no holder fits. */
    [Theory]
    [InlineData("both", false, true)]
    [InlineData("holders", false, true)]
    [InlineData("accepts", false, false)]
    [InlineData("holders", true, false)]
    public async Task NothingFoundThatHoldsAPartIsNoMisfitWhereItNamesNoConnection(string direction, bool connected, bool said)
    {
        _api.Counts[G("c1")] = new CompatCounts(0, 0, connected);

        string reply = await Tools().FindComponents(fitsComponentId: G("c1"), fitDirection: direction);

        Assert.StartsWith("0 found", reply);
        Assert.Equal(said, reply.Contains("Interface not published: the catalogue publishes no holder interface for this part"));
    }

    /** Whether there is such a kit only explains an empty answer: "0 found" was the answer, and it came out as an error. */
    [Theory]
    [InlineData(503)]
    [InlineData(null)]
    public async Task AFailedKitLookupDoesNotCostAnEmptyAnswer(int? status)
    {
        _api.Fail[nameof(IToolsApi.GetKit)] =
            status is { } code ? new ToolsHttpException(code, "") : (Exception)new HttpRequestException("connection refused");

        Assert.StartsWith("0 found", await Tools().FindComponents(query: "CNMG", kit: "iscar-catalogue"));
        Assert.Equal("Nothing matches these filters.", await Tools().SearchOptions(query: "CNMG", kit: "iscar-catalogue"));
    }

    /** Nor do the counts beside the rows, where the rows were found. */
    [Fact]
    public async Task FailedCountsDoNotCostTheRowsFound()
    {
        _api.Page = new ComponentsPage(1, 0, 20, [Mill(G("c1"))]);
        _api.Fail[nameof(IToolsApi.GetCompatCounts)] = new ToolsHttpException(503, "");

        string[] reply = (await Tools().FindComponents(query: "mill")).Split(Environment.NewLine);

        Assert.Equal("1 found, page 1 of 1", reply[0]);
        Assert.Equal("NOTE: how many parts each one goes into and takes could not be looked up.", reply[1]);
        Assert.Contains($"[id {G("c1")}]", reply[2]);
        Assert.DoesNotContain("goes into", reply[2]);
    }

    [Fact]
    public async Task AnUnknownSortIsRefused()
    {
        Assert.Equal("ERROR: sort is name, diameter or length", await Tools().FindComponents(sort: "price"));
        Assert.False(_api.Called(nameof(IToolsApi.FindComponents)));
    }

    [Fact]
    public async Task SearchOptionsNamesClassesWithTheirCodes()
    {
        _api.Filters = new FilterValues(
            [new SectionCount("MIL", 193, "Milling cutter", true, null)],
            [new SectionCount("Milling cutter", 193, null, false, null)],
            [new SectionCount("TaeguTec", 2137, null, false, null)], [], [],
            new SizeRange(1, 315), []);

        string reply = await Tools().SearchOptions(kit: "taegutec-catalogue");

        Assert.Contains("Milling cutter (MIL): 193", reply);
        Assert.Contains("Ø 1–315 mm", reply);
        Assert.Equal("taegutec-catalogue", _api.LastQuery!.Kit);
    }

    /** On the site a class decides over a family, and a family over the machine: every insert passed for the inserts of a mill. */
    [Theory]
    [InlineData(null, "ISO insert", "mill", "NOTE: machineType was not applied: the site goes by family instead.")]
    [InlineData("MIL", null, "lathe", "NOTE: machineType was not applied: the site goes by classCode instead.")]
    [InlineData("MIL", "Drill", null, "NOTE: family was not applied: the site goes by classCode instead.")]
    [InlineData("MIL", "Drill", "milling", "NOTE: family and machineType were not applied: the site goes by classCode instead.")]
    [InlineData("MIL", " ", " ", null)]
    [InlineData(null, "Drill", null, null)]
    [InlineData(null, null, "mill", null)]
    public async Task FindComponentsNamesTheFiltersTheSitePassedOver(string? classCode, string? family, string? machine, string? note)
    {
        _api.Page = new ComponentsPage(1, 0, 20, [Mill(G("c1"))]);

        string[] reply = (await Tools().FindComponents(classCode: classCode, family: family, machineType: machine))
            .Split(Environment.NewLine);

        Assert.Equal("1 found, page 1 of 1", reply[0]);
        if (note == null) Assert.DoesNotContain(reply, line => line.StartsWith("NOTE"));
        else Assert.Equal(note, reply[1]);
    }

    /**
     * The site leaves a filter out of its own list, so that the other choices show, and out of every list where another
     * decides over it. Such a count is not the search's. The families take no class, and keep to the machine whatever is given.
     */
    [Fact]
    public async Task SearchOptionsNamesTheFiltersThatDoNotNarrowAList()
    {
        SectionCount[] one = [new("X", 1, null, false, null)];
        _api.Filters = new FilterValues(one, one, one, one, one, new SizeRange(1, 20), one);

        async Task Headings(Task<string> reply, params string[] expected) =>
            Assert.Equal(expected, (await reply).Split(Environment.NewLine).Where(line => !line.StartsWith("  ")));

        await Headings(Tools().SearchOptions(classCode: "MIL", family: "Milling cutter", machineType: "mill", maker: "Iscar",
                coating: "TiAlN", coolant: "true", shank: "cyl", minDiameterMm: 6, maxDiameterMm: 12),
            "Classes (classCode) - not narrowed by classCode or machineType:",
            "Families (family) - not narrowed by classCode or family:",
            "Makers (maker) - not narrowed by maker, family or machineType:",
            "Coatings (coating) - not narrowed by coating, family or machineType:",
            "Coolant through the tool (coolant) - not narrowed by coolant, family or machineType:",
            "Shanks (shank) - not narrowed by shank, family or machineType:",
            "Diameters: Ø 1–20 mm - not narrowed by minDiameterMm, maxDiameterMm, family or machineType");
        await Headings(Tools().SearchOptions(query: "q", kit: "k", machineType: "mill", family: "Drill", maxDiameterMm: 12, minDiameterMm: 0),
            "Classes (classCode) - not narrowed by machineType:",
            "Families (family) - not narrowed by family:",
            "Makers (maker) - not narrowed by machineType:",
            "Coatings (coating) - not narrowed by machineType:",
            "Coolant through the tool (coolant) - not narrowed by machineType:",
            "Shanks (shank) - not narrowed by machineType:",
            "Diameters: Ø 1–20 mm - not narrowed by maxDiameterMm or machineType");
        await Headings(Tools().SearchOptions(classCode: "MIL", machineType: "mill"),
            "Classes (classCode) - not narrowed by classCode:",
            "Families (family) - not narrowed by classCode:",
            "Makers (maker) - not narrowed by machineType:",
            "Coatings (coating) - not narrowed by machineType:",
            "Coolant through the tool (coolant) - not narrowed by machineType:",
            "Shanks (shank) - not narrowed by machineType:",
            "Diameters: Ø 1–20 mm - not narrowed by machineType");
        await Headings(Tools().SearchOptions(query: "q", kit: "k", machineType: "mill", buildableOnly: true),
            "Classes (classCode):", "Families (family):", "Makers (maker):", "Coatings (coating):",
            "Coolant through the tool (coolant):", "Shanks (shank):", "Diameters: Ø 1–20 mm");
    }

    /** The facet routes ignore "fits": offered as what fits X, they were the facets of the whole search. */
    [Fact]
    public void SearchOptionsTakesNoFitsFilter()
    {
        var parameters = typeof(SearchTools).GetMethod(nameof(SearchTools.SearchOptions))!.GetParameters();
        Assert.DoesNotContain(parameters, p => p.Name == "fitsComponentId");
    }

    [Fact]
    public async Task AMalformedFitsIdIsRefused()
    {
        Assert.StartsWith("ERROR: 'CNMG' is not a component id", await Tools().FindComponents(fitsComponentId: "CNMG"));
        Assert.Empty(_api.Calls);
    }
}
