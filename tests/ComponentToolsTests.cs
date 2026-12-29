using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;
using static TestIds;

public class ComponentToolsTests : IDisposable
{
    private readonly FakeToolsApi _api = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tools-files-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private ComponentTools Tools() => new(_api, new FakeTokens());

    private static Component Holder(string id, string name) => new(id, name, "External turning tool", "TRNGEI", null, 150,
        "sandvik-gtc", "Sandvik Coromant catalogue", 3, true, true, false, null, true, "Sandvik Coromant");

    [Fact]
    public async Task DescribeComponentListsItsParameters()
    {
        _api.Components[G("c1")] = new ComponentDetail(Holder(G("c1"), "C6-DCLNL"),
            JsonNode.Parse("""{"OAL":"150 mm","CCMS":"C6"}""")!.AsObject());
        _api.Compats[G("c1")] = new Compat("cap:C6", "Capto C6", [], 4, [], [], 12, null);

        string reply = await Tools().DescribeComponent(G("c1"));

        Assert.Contains($"C6-DCLNL [id {G("c1")}]", reply);
        Assert.Contains("CCMS: C6", reply);
        Assert.True(reply.IndexOf("CCMS: C6", StringComparison.Ordinal) < reply.IndexOf("OAL: 150 mm", StringComparison.Ordinal),
            "parameters sorted by key");
        Assert.Contains("Connection: Capto C6; goes into 4, takes 12", reply);
    }

    [Fact]
    public async Task CuttingDataKeepsTheMaterialSourceUnitsAndEngagementTogether()
    {
        var feeds = new Dictionary<string, double> { ["Slot"] = 0.0239 };
        var speeds = new Dictionary<string, long> { ["Slot"] = 191 };
        _api.Compats[G("c1")] = new Compat(null, null, [], 0, [], [], 0, null);
        _api.Cutting = new CuttingData("SER", "maker.pdf", 6, 5.9, 2, ["Slot"],
            [new("STEEL", "180 HB", ["1.0503"], 100, 4000, feeds, speeds),
             new("ALUMINIUM", null, [], 200, 8000, feeds, speeds)], new Dictionary<string,string> { ["Slot"] = "Full slot" }, null);
        var reply = await Tools().GetCuttingData(G("c1"), "1.0503");
        foreach (var term in new[]{"maker.pdf", "STEEL", "180 HB", "0.0239 mm/tooth", "191 mm/min", "Full slot", "4000 rpm"})
            Assert.Contains(term, reply);
        Assert.DoesNotContain("ALUMINIUM", reply);
        Assert.Contains("No matching material", await Tools().GetCuttingData(G("c1"), "Titanium"));
    }

    private static ToolsHttpException NotFound(string siteSays) =>
        new(404, $$"""{"status":404,"message":"{{siteSays}}"}""");

    /** An id that is wrong read as a part whose maker publishes no table, and an agent looked no further. */
    [Fact]
    public async Task CuttingDataOfAPartThatIsNotThereSaysThatItIsNot()
    {
        Assert.Equal($"ERROR: no component {G("gone")} - the id is wrong or it is in a catalogue this account cannot see",
            await Tools().GetCuttingData(G("gone")));

        _api.Compats[G("c1")] = new Compat(null, null, [], 0, [], [], 0, null);
        Assert.StartsWith("No manufacturer's cutting table is available", await Tools().GetCuttingData(G("c1")));
    }

    /**
     * The site answers 404 where the account may not read cutting data and where it may not see the part, and tells
     * neither from a wrong id: it gives no reason at all, or says "component not found".
     */
    [Theory]
    [InlineData("404 NOT_FOUND")]
    [InlineData("component not found")]
    public async Task CuttingConditionsThatAreNotOpenAreRefusedInOneSentence(string siteSays)
    {
        _api.Fail[nameof(IToolsApi.ReviewCutting)] = _api.Fail[nameof(IToolsApi.SavePersonalCutting)] = NotFound(siteSays);
        string refusal = $"ERROR: cutting conditions for component {G("c1")} are unavailable. ";

        Assert.Equal(refusal + "Check the component id and the account's access to cutting data.",
            await Tools().ReviewCuttingConditions(G("c1"), new CuttingPass("P")));
        Assert.Equal(refusal + "Check the component id, the assembly id and the account's access to cutting data.",
            await Tools().SavePersonalCuttingSetting(G("c1"), new CuttingPass("P", LibraryId: G("L1"), AssemblyId: G("a1")),
                "key", 1000, 200, "test cut", new DateOnly(2026, 12, 1), confirmed: true));
    }

    [Fact]
    public async Task ACuttingReviewKeepsTheSitesOtherReasons()
    {
        _api.Fail[nameof(IToolsApi.ReviewCutting)] = NotFound("library not found");
        Assert.Equal("ERROR: library not found", await Tools().ReviewCuttingConditions(G("c1"), new CuttingPass(LibraryId: G("L1"), AssemblyId: G("a1"))));
        _api.Fail[nameof(IToolsApi.ReviewCutting)] = new ToolsHttpException(400, """{"status":400,"message":"Missing machining context"}""");
        Assert.Equal("ERROR: Missing machining context", await Tools().ReviewCuttingConditions(G("c1"), new CuttingPass()));
    }

    /** One route words a closed part "not found" and a wrong id "404 NOT_FOUND", another otherwise. The reply is one. */
    [Theory]
    [InlineData("404 NOT_FOUND")]
    [InlineData("not found")]
    [InlineData("component not found")]
    public async Task AWrongIdAndAPartThatMayNotBeSeenReadTheSame(string siteSays)
    {
        _api.Fail[nameof(IToolsApi.GetAdapterChain)] = _api.Fail[nameof(IToolsApi.FindComponents)] = NotFound(siteSays);
        const string refusal = "ERROR: not found - an id is wrong, or it names something this account cannot see";

        Assert.Equal(refusal, await Tools().FindAdapterChain(G("a"), G("b")));
        Assert.Equal(refusal, await new SearchTools(_api, new FakeTokens()).FindComponents(fitsComponentId: G("a")));
    }

    [Fact]
    public async Task ArticleCuttingKeepsConditionsSeparateAndDoesNotConvertFeedUnits()
    {
        string id = G("horn");
        var row = new ArticleCondition("P3 steel", "Grooving", null,
            [new[] { "Feed per revolution", "min. 0.02 mm/rev ↔ max. 0.12 mm/rev" }]);
        _api.Compats[id] = new Compat(null, null, [], 0, [], [], 0, null, Enumerable.Repeat(row, 11).ToList());
        var reply = await Tools().GetCuttingData(id, "steel", 2);
        Assert.Contains("page 2/2", reply);
        Assert.Contains("Grooving", reply);
        Assert.Contains("min. 0.02 mm/rev ↔ max. 0.12 mm/rev", reply);
        Assert.DoesNotContain("mm/tooth", reply);
        Assert.Contains("No matching material", await Tools().GetCuttingData(id, "aluminium"));
        Assert.False(_api.Called(nameof(IToolsApi.GetCuttingData)));
    }

    [Fact]
    public async Task AdapterChainReportsTheOrderedIdsAndUnmatchedComponents()
    {
        string a = G("c1"), b = G("c2"), adapter = G("h1");
        _api.AdapterChain = [Holder(a, "First"), Holder(adapter, "Bridge"), Holder(b, "Last")];
        string reply = await Tools().FindAdapterChain(b, a);
        Assert.Contains("1 intermediate adapter", reply);
        Assert.True(reply.IndexOf(a, StringComparison.Ordinal) < reply.IndexOf(adapter, StringComparison.Ordinal));
        Assert.True(reply.IndexOf(adapter, StringComparison.Ordinal) < reply.IndexOf(b, StringComparison.Ordinal));
        _api.AdapterChain = [];
        Assert.Contains("No chain", await Tools().FindAdapterChain(a, b));
    }

    /** An id that names nothing and an expired sign-in call for different things: a new search, or a new sign-in. */
    [Fact]
    public async Task AnUnknownIdIsNotFoundNotASignInProblem()
    {
        Assert.Equal($"ERROR: no component {G("nope")} - the id is wrong or it is in a catalogue this account cannot see",
            await Tools().DescribeComponent(G("nope")));

        _api.Fail[nameof(IToolsApi.GetComponent)] = new ToolsHttpException(401, "");
        Assert.Equal("ERROR: the sign-in has expired or was refused - run tools-mcp login",
            await Tools().DescribeComponent(G("nope")));
    }

    [Fact]
    public async Task WhatFitsShowsTotalsAndHowToSeeTheRest()
    {
        _api.Compats[G("c2")] = new Compat("seat", "this insert pocket", [Holder(G("h1"), "DCLNL 2525M 12")], 37, [], [], 0, null);

        string reply = await Tools().WhatFits(G("c2"), "holders");

        Assert.Contains("Goes into 37", reply);
        Assert.Contains($"DCLNL 2525M 12 [id {G("h1")}]", reply);
        Assert.EndsWith($"All of them: find_components(fitsComponentId: \"{G("c2")}\", fitDirection: \"holders\")", reply);
        Assert.Equal("ERROR: direction is both, holders or accepts", await Tools().WhatFits(G("c2"), "sideways"));
    }

    [Fact]
    public async Task AnAssemblyThatStopsSaysWhy()
    {
        _api.Assemblies[G("c3")] = new AssemblyChain([new AssemblyStep(Holder(G("h1"), "C6-DCLNL"), 3)], false,
            "nothing in the catalogue holds that");

        string reply = await Tools().AssembleToSpindle(G("c3"));

        Assert.Contains($"1. C6-DCLNL [id {G("h1")}]", reply);
        Assert.Contains("+3 other choices", reply);
        Assert.Contains("Stopped: nothing in the catalogue holds that", reply);
    }

    [Fact]
    public async Task ZeroAdaptersMeansDirectMountOrTheBackendsReason()
    {
        _api.Assemblies[G("c3")] = new AssemblyChain([], true, "mounts in a Capto C3 spindle");
        Assert.Equal("This component mounts directly in a Capto C3 spindle.", await Tools().AssembleToSpindle(G("c3")));
        _api.Assemblies[G("c3")] = new AssemblyChain([], false, "no chain reaches SK50");
        Assert.Equal("Stopped: no chain reaches SK50", await Tools().AssembleToSpindle(G("c3")));
    }

    /** A part with a connection of its own stopped for want of a holder; one whose maker names none is another matter. */
    [Fact]
    public async Task ADeadEndIsNotAnInterfaceNobodyPublished()
    {
        _api.Assemblies[G("c3")] = new AssemblyChain([], false, "nothing here fits a 11.5 mm cylindrical shank");
        _api.Counts[G("c3")] = new CompatCounts(0, 0, Connected: true);
        Assert.Equal("Stopped: nothing here fits a 11.5 mm cylindrical shank", await Tools().AssembleToSpindle(G("c3")));

        _api.Counts[G("c3")] = new CompatCounts(0, 0, Connected: false);
        Assert.StartsWith("Interface not published: ", await Tools().AssembleToSpindle(G("c3")));

        // whether the part names a connection only explains the stop: without it the site's reason stands
        _api.Fail[nameof(IToolsApi.GetCompatCounts)] = new ToolsHttpException(503, "");
        Assert.Equal("Stopped: nothing here fits a 11.5 mm cylindrical shank", await Tools().AssembleToSpindle(G("c3")));
    }

    /** A square shank its maker gives by size alone has no main connection (PlugKey), and goes into every block of that size. */
    [Fact]
    public async Task AShankGivenBySizeAloneIsAPublishedInterface()
    {
        const string stop = "no chain from here reaches a BT40 spindle; the chains here reach VDI40";
        _api.Assemblies[G("c3")] = new AssemblyChain([], false, stop);
        _api.Compats[G("c3")] = new Compat(null, null, [Holder(G("h1"), "VDI40 block")], 5, [], [], 0, null);
        _api.Counts[G("c3")] = new CompatCounts(5, 0, Connected: true);

        Assert.Equal("Stopped: " + stop, await Tools().AssembleToSpindle(G("c3"), "BT40"));
        Assert.Contains("Goes into 5", await Tools().WhatFits(G("c3"), "holders"));
    }

    private const string NoInterface =
        "Interface not published: the catalogue publishes no holder interface for this part, so tools.encycam.com cannot tell what holds it.";
    private const string BySize = "Take its shank or seat size from the maker's page or measure it, and choose the holder by that";

    /** "Goes into 0" says that no holder fits. Of a part whose maker names no connection nobody knows that. */
    [Fact]
    public async Task APartWithoutAPublishedInterfaceIsNotSaidToGoIntoNothing()
    {
        string id = G("cutter");
        _api.Components[id] = new ComponentDetail(Holder(id, "Special form cutter 12"), null);
        _api.Compats[id] = new Compat(null, null, [], 0, [], [], 0, null);
        _api.Counts[id] = new CompatCounts(0, 0, Connected: false);

        Assert.Equal($"{NoInterface} {BySize}.", await Tools().WhatFits(id, "holders"));
        string both = await Tools().WhatFits(id);
        Assert.StartsWith(NoInterface, both);
        Assert.Contains("Takes 0:", both);
        Assert.DoesNotContain("Goes into", both);
        Assert.DoesNotContain("not published", await Tools().WhatFits(id, "accepts"));
        Assert.Contains("Connection: not published, so what holds it is not known; takes 0", await Tools().DescribeComponent(id));

        // a connection nothing here fits is another matter, and one that could not be looked up is not judged
        _api.Counts[id] = new CompatCounts(0, 0, Connected: true);
        Assert.Contains("Goes into 0:", await Tools().WhatFits(id));
        Assert.Contains("Connection: not named; goes into 0, takes 0", await Tools().DescribeComponent(id));
        _api.Fail[nameof(IToolsApi.GetCompatCounts)] = new ToolsHttpException(503, "");
        Assert.Contains("Goes into 0:", await Tools().WhatFits(id));
    }

    [Fact]
    public async Task AChainThatEndsAtAnUnnamedHolderDoesNotReachTheSpindle()
    {
        _api.Assemblies[G("c3")] = new AssemblyChain([new AssemblyStep(Holder(G("h1"), "Special arbor 22"), 0)], true,
            "mounts in the machine spindle");

        string reply = await Tools().AssembleToSpindle(G("c3"));

        Assert.EndsWith("Spindle not named: the chain ends at Special arbor 22, which publishes no spindle interface.", reply);
        Assert.DoesNotContain("Reaches the spindle", reply);

        // the same chain as the site words it since it was corrected
        _api.Assemblies[G("c3")] = _api.Assemblies[G("c3")] with
            { ReachesSpindle = false, StoppedBecause = "the catalogue does not say what Special arbor 22 mounts on" };
        Assert.EndsWith("Stopped: the catalogue does not say what Special arbor 22 mounts on", await Tools().AssembleToSpindle(G("c3")));
    }

    /** Groshev, 2026-10-22: the chain for the machine at hand - the spindle goes to the site, and the reply names it. */
    [Fact]
    public async Task AnAssemblyToTheSpindleAskedNamesIt()
    {
        _api.Assemblies[G("c3")] = new AssemblyChain([new AssemblyStep(Holder(G("h1"), "HSK63 ER16 chuck"), 2)], true,
            "mounts in a HSK63 spindle");

        string reply = await Tools().AssembleToSpindle(G("c3"), "HSK63");

        Assert.Equal("HSK63", _api.LastSpindle);
        Assert.EndsWith("Reaches the spindle: mounts in a HSK63 spindle.", reply);
        await Tools().AssembleToSpindle(G("c3"), "  ");
        Assert.Null(_api.LastSpindle);
    }

    /** An insert is no ENCY component of its own: it goes into a kit with the holder it seats in. */
    [Fact]
    public void AnInsertSaysItGoesWithItsHolder()
    {
        var insert = Holder(G("i1"), "R390-11 T3 08M-PM 4240") with { Section = "INSCMIL", Pullable = false };
        Assert.Contains("goes into a kit with its holder", Replies.Line(insert));
        Assert.Contains("cannot go into a kit", Replies.Line(insert with { Section = "VENDOR" }));
    }

    /**
     * An ENCY 2 row goes into a .db of its own library and nowhere else: no library on the site takes it, and no assembly.
     * The catalogue says so of each part; of an older server's answer its ENCY version tells.
     */
    [Fact]
    public void AnEncy2RowSaysNoLibraryTakesIt()
    {
        var db = Holder(G("d1"), "DB-ONLY-MILL-63") with { EncyVersion = 2, CanSaveToLibrary = false, CanAssemble = false };
        foreach (var row in new[] { db, db with { CanSaveToLibrary = null, CanAssemble = null } })
        {
            string line = Replies.Line(row);
            Assert.Contains("goes into a .db kit of its ENCY 2 library alone", line);
            Assert.DoesNotContain("can go into a kit", line);
        }
        var refused = Holder(G("d2"), "NO-SHELF-MILL") with { CanSaveToLibrary = false, CanAssemble = false };
        Assert.Contains("can go into a kit, but no library or assembly takes it", Replies.Line(refused));
        Assert.Contains("can go into a kit", Replies.Line(Holder(G("d3"), "R390") with { CanSaveToLibrary = true }));
        Assert.DoesNotContain("library", Replies.Line(Holder(G("d3"), "R390") with { CanSaveToLibrary = true }));
    }

    /** The site takes a chain of parts that all go into a kit where one exists: one that cannot is said, not hidden. */
    [Fact]
    public async Task AChainThroughAPartNoKitTakesIsSaidToBeOne()
    {
        var chuck = Holder(G("h2"), "HSK-F63 ER16 chuck") with { Pullable = false };
        _api.Assemblies[G("c4")] = new AssemblyChain([new AssemblyStep(chuck, 0)], true, "mounts in a HSK-F63 spindle");

        string reply = await Tools().AssembleToSpindle(G("c4"), "HSK-F63");

        Assert.Contains("cannot go into a kit", reply);
        Assert.Contains("NOTE: no chain of parts that all go into a kit reaches it", reply);
    }

    /** Names are looked up one by one, so the ids are capped: 51 would be 51 lookups for one answer. */
    [Fact]
    public async Task CheckFitNeedsTwoToFiftyIds()
    {
        const string refused = "ERROR: check_fit takes 2 to 50 component ids";

        Assert.Equal(refused, await Tools().CheckFit([G("c1")]));
        Assert.Equal(refused, await Tools().CheckFit(Enumerable.Range(0, 51).Select(i => "c" + i).ToArray()));
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task CheckFitSaysWhatTakesWhat()
    {
        Part("h1", "C6-DCLNL");
        Part("i1", "CNMG 120408");
        Part("x1", "R390 end mill");
        _api.Accepts[G("h1")] = [G("i1")];

        string reply = await Tools().CheckFit([G("h1"), G("i1"), G("x1")]);

        Assert.Contains("C6-DCLNL takes CNMG 120408", reply);
        Assert.EndsWith($"Fit with none of the others by their published connections: R390 end mill [id {G("x1")}]", reply);
        Assert.StartsWith("None of these fits another by their published connections.", await Tools().CheckFit([G("i1"), G("x1")]));
    }

    private void Part(string key, string name, bool connected = true)
    {
        _api.Components[G(key)] = new ComponentDetail(Holder(G(key), name), null);
        _api.Counts[G(key)] = new CompatCounts(0, 0, connected);
    }

    private const string NotKnown = "Interface not published, so whether one of the others holds it is not known: ";
    private const string OnlyOne = "Only this one is known to publish its interface, so whether it goes with one of the others is not known: ";
    private const string NoAnswer = "No answer from the site, so whether it goes with one of the others is not known: ";

    /** Only published connections are compared, so a part that has none is held by nothing - and its good holder was called a misfit. */
    [Fact]
    public async Task CheckFitCallsNoMisfitWhereAnInterfaceIsNotPublished()
    {
        Part("cutter", "Special form cutter 12", connected: false);
        Part("chuck", "ER32 chuck");

        // the chuck has nothing it can be compared with, and is named all the same: an agent took its absence for a fit
        Assert.Equal(OnlyOne + $"ER32 chuck [id {G("chuck")}]" + Environment.NewLine + $"{NotKnown}Special form cutter 12 [id {G("cutter")}]. {BySize}.",
            await Tools().CheckFit([G("cutter"), G("chuck")]));
    }

    [Fact]
    public async Task CheckFitStillJudgesThePartsThatPublishTheirs()
    {
        Part("arbor", "Special arbor 22", connected: false);
        Part("cutter", "Special form cutter 12", connected: false);
        Part("mill", "Shell mill 50");
        Part("chuck", "ER32 chuck");
        _api.Accepts[G("arbor")] = [G("mill")];

        string[] reply = (await Tools().CheckFit([G("arbor"), G("cutter"), G("mill"), G("chuck")])).Split(Environment.NewLine);

        Assert.Equal(new[]
        {
            "Special arbor 22 takes Shell mill 50",
            $"Fit with none of the others by their published connections: ER32 chuck [id {G("chuck")}]",
            $"{NotKnown}Special arbor 22 [id {G("arbor")}], Special form cutter 12 [id {G("cutter")}]. {BySize}.",
        }, reply);
    }

    /** Which parts publish an interface only explains the answer. Without it a part that fits none of the others need not be a misfit. */
    [Fact]
    public async Task CheckFitKeepsItsAnswerWhereTheInterfacesCannotBeLookedUp()
    {
        Part("holder", "C6-DCLNL");
        Part("insert", "CNMG 120408");
        Part("mill", "R390 end mill", connected: false);
        _api.Accepts[G("holder")] = [G("insert")];
        _api.Fail[nameof(IToolsApi.GetCompatCounts)] = new ToolsHttpException(503, "");

        string reply = await Tools().CheckFit([G("holder"), G("insert"), G("mill")]);

        Assert.Equal("C6-DCLNL takes CNMG 120408" + Environment.NewLine + $"{NoAnswer}R390 end mill [id {G("mill")}]. Ask check_fit again.", reply);
    }

    public static TheoryData<Exception> NoAnswers => new() { new HttpRequestException("reset"), new TaskCanceledException(), new ToolsHttpException(503, "") };

    /** The names are looked up one by one. One lost connection used to cost the whole answer, which does not need them. */
    [Theory]
    [MemberData(nameof(NoAnswers))]
    public async Task CheckFitKeepsWhatItKnowsWhereOneConnectionDrops(Exception lost)
    {
        Part("holder", "C6-DCLNL");
        Part("insert", "CNMG 120408");
        Part("mill", "R390 end mill");
        Part("cutter", "Special form cutter 12", connected: false);
        _api.Accepts[G("holder")] = [G("insert")];
        Task<string> With(string part)
        {
            _api.Lost.Clear();
            _api.Lost[G(part)] = lost;
            return Tools().CheckFit([G("holder"), G("insert"), G(part is "cutter" ? "cutter" : "mill")]);
        }

        // which part takes which is known without a name, and so is that the mill fits neither
        Assert.Equal($"C6-DCLNL takes {G("insert")}" + Environment.NewLine
            + $"Fit with none of the others by their published connections: R390 end mill [id {G("mill")}]", await With("insert"));
        Assert.EndsWith($"Fit with none of the others by their published connections: [id {G("mill")}]", await With("mill"));
        // no published interface can also be an id that names nothing
        Assert.Equal("C6-DCLNL takes CNMG 120408" + Environment.NewLine + $"{NoAnswer}[id {G("cutter")}]. Ask check_fit again.", await With("cutter"));
    }

    /** The same where an answer does come and cannot be read: a page of the web server, half of the answer or nothing. */
    [Theory]
    [InlineData("<html><body>Back soon</body></html>")]
    [InlineData("""{"component":{"id":""")]
    [InlineData("")]
    public async Task CheckFitKeepsWhatItKnowsWhereAnAnswerCannotBeRead(string sent)
    {
        var stub = new StubHandler()
            .OnJson("GET", "/api/components/accepts-among", $$"""{"{{G("holder")}}":["{{G("insert")}}"]}""")
            .OnJson("GET", "/api/components/" + G("holder"), """{"component":{"name":"C6-DCLNL"}}""")
            .OnJson("GET", "/api/components/" + G("insert"), sent)
            .OnJson("GET", "/api/components/compat-counts", sent);

        string reply = await new ComponentTools(StubHandler.Api(stub), new FakeTokens()).CheckFit([G("holder"), G("insert")]);

        Assert.Equal($"C6-DCLNL takes {G("insert")}", reply);
        Assert.Equal(4, stub.Requests.Count);
    }

    /** The reply gives the site's status, not the page the web server sends for it - and such a page is not the site's word that an id is wrong. */
    [Theory]
    [InlineData(502)]
    [InlineData(404)]
    public async Task TheWebServersPageIsNoReason(int status)
    {
        _api.Fail[nameof(IToolsApi.GetComponent)] = new ToolsHttpException(status, "\r\n<html>\r\n<head><title>Sorry</title></head>\r\n</html>\r\n");
        Assert.Equal($"ERROR: tools.encycam.com answered {status}", await Tools().DescribeComponent(G("c1")));
    }

    /** It did answer, so the reply does not say that it did not. */
    [Fact]
    public async Task AnAnswerThatCannotBeReadIsSaidToBeOne()
    {
        _api.Fail[nameof(IToolsApi.GetComponent)] = new UnreadableAnswerException(null);
        Assert.Equal("ERROR: tools.encycam.com sent an answer that cannot be read", await Tools().DescribeComponent(G("c1")));
    }

    /** Which takes which is the answer itself. */
    [Fact]
    public async Task CheckFitHasNoAnswerWithoutTheConnections()
    {
        Part("holder", "C6-DCLNL");
        Part("insert", "CNMG 120408");
        _api.Fail[nameof(IToolsApi.GetAcceptsAmong)] = new HttpRequestException("reset");

        Assert.Equal("ERROR: tools.encycam.com did not answer: reset", await Tools().CheckFit([G("holder"), G("insert")]));
    }

    /** The site counts no connection for an id it does not know either. That is a wrong id, not a silent maker. */
    [Fact]
    public async Task CheckFitNamesTheIdsThatAreNoComponent()
    {
        Part("chuck", "ER32 chuck");
        _api.Counts[G("gone")] = new CompatCounts(0, 0, Connected: false);

        Assert.Equal($"{OnlyOne}ER32 chuck [id {G("chuck")}]" + Environment.NewLine
            + $"Not found: {G("gone")} - the id is wrong or it is in a catalogue this account cannot see",
            await Tools().CheckFit([G("chuck"), G("gone")]));
    }

    [Fact]
    public async Task DrawingAndPhotoUseTheImageSignatureInsteadOfTheServerName()
    {
        string id = G("holder");
        _api.Components[id] = new ComponentDetail(Holder(id, "C6"), null);
        _api.ComponentFiles[(id, ComponentFileKind.Drawing)] = new DownloadedFile("drawing.jpg", [0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10]);
        _api.ComponentFiles[(id, ComponentFileKind.Picture)] = new DownloadedFile("photo.png", [0xff, 0xd8, 0xff]);
        Assert.EndsWith("C6 - drawing.png", await Tools().SaveComponentFile(id, "drawing", _folder));
        Assert.EndsWith("C6 - photo.jpg", await Tools().SaveComponentFile(id, "picture", _folder));
    }

    [Fact]
    public async Task SaveComponentFileNamesTheFileAfterTheComponent()
    {
        _api.Components[G("c1")] = new ComponentDetail(Holder(G("c1"), "C6-DCLNL/R 00090-12"), null);
        _api.ComponentFiles[(G("c1"), ComponentFileKind.Model)] = new DownloadedFile("", [7]);

        string reply = await Tools().SaveComponentFile(G("c1"), "model", _folder);

        string path = Path.Combine(_folder, "C6-DCLNL_R 00090-12.stp");
        Assert.Contains("Saved: " + path, reply);
        Assert.True(File.Exists(path));
        Assert.Equal("ERROR: C6-DCLNL/R 00090-12 has no drawing on tools.encycam.com",
            await Tools().SaveComponentFile(G("c1"), "drawing", _folder));
    }

    /** An agent passes a designation where an id goes; the server answered that with a raw 400 body. */
    [Fact]
    public async Task AMalformedIdIsRefusedWithoutACall()
    {
        Assert.Equal("ERROR: 'CNMG 120408' is not a component id - find_components gives them",
            await Tools().DescribeComponent("CNMG 120408"));
        Assert.Empty(_api.Calls);
    }

    /** The server keys its answer by lower-case ids; upper-case ones crashed the lookup. */
    [Fact]
    public async Task CheckFitAcceptsUpperCaseIds()
    {
        _api.Components[G("h1")] = new ComponentDetail(Holder(G("h1"), "C6-DCLNL"), null);
        _api.Components[G("i1")] = new ComponentDetail(Holder(G("i1"), "CNMG 120408"), null);
        _api.Accepts[G("h1")] = [G("i1")];

        string reply = await Tools().CheckFit([G("h1").ToUpperInvariant(), G("i1").ToUpperInvariant()]);

        Assert.Contains("C6-DCLNL takes CNMG 120408", reply);
    }
}
