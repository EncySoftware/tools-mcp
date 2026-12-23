using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;
using static TestIds;

public class AdvancedAndEngineeringToolsTests
{
    private readonly FakeToolsApi _api = new();
    private SearchTools Search() => new(_api, new FakeTokens());
    private AdvancedTools Advanced() => new(_api, new FakeTokens());
    private static EngineeringTools Engineering() => new();

    // ------------------------------------------------------------------ 1. Extended find_components filters

    [Fact]
    public async Task ToolsApiAppendsExtendedComponentFiltersOnlyWhenProvided()
    {
        var stub = new StubHandler().OnJson("GET", "/api/components", """{"total":0,"page":0,"size":20,"items":[]}""");
        var api = StubHandler.Api(stub);

        await api.FindComponents(new ComponentQuery(
            MinLengthMm: 50, MaxLengthMm: 120.5, MinLd: 3, MaxLd: 5.5,
            Flutes: 4, MinCuttingLengthMm: 22, CornerRadiusMm: 0.5, IsoMaterial: "P"), "tok");

        string withFilters = stub.Requests[0].Uri.OriginalString;
        Assert.Contains("minLength=50", withFilters);
        Assert.Contains("maxLength=120.5", withFilters);
        Assert.Contains("minLd=3", withFilters);
        Assert.Contains("maxLd=5.5", withFilters);
        Assert.Contains("flutes=4", withFilters);
        Assert.Contains("minCuttingLength=22", withFilters);
        Assert.Contains("cornerRadius=0.5", withFilters);
        Assert.Contains("isoMaterial=P", withFilters);

        await api.FindComponents(new ComponentQuery(Query: "mill", IsoMaterial: "  "), "tok");
        string withoutFilters = stub.Requests[1].Uri.OriginalString;
        foreach (string absent in new[] { "minLength=", "maxLength=", "minLd=", "maxLd=", "flutes=", "minCuttingLength=", "cornerRadius=", "isoMaterial=" })
            Assert.DoesNotContain(absent, withoutFilters);
    }

    [Fact]
    public async Task FindComponentsForwardsAndValidatesExtendedFilters()
    {
        await Search().FindComponents(
            minLength: 40, maxLength: 100, minLd: 2.5, maxLd: 5,
            flutes: 5, minCuttingLength: 18, cornerRadius: 0, isoMaterial: " m ");

        var q = _api.LastQuery!;
        Assert.Equal(40, q.MinLengthMm);
        Assert.Equal(100, q.MaxLengthMm);
        Assert.Equal(2.5, q.MinLd);
        Assert.Equal(5, q.MaxLd);
        Assert.Equal(5, q.Flutes);
        Assert.Equal(18, q.MinCuttingLengthMm);
        Assert.Equal(0, q.CornerRadiusMm);
        Assert.Equal("M", q.IsoMaterial);

        Assert.StartsWith("ERROR:", await Search().FindComponents(isoMaterial: "Z"));
        Assert.StartsWith("ERROR:", await Search().FindComponents(flutes: 0));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minLength: -1));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minLength: 0));
        Assert.StartsWith("ERROR:", await Search().FindComponents(maxLength: 0));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minLd: 0));
        Assert.StartsWith("ERROR:", await Search().FindComponents(maxLd: 0));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minCuttingLength: 0));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minLength: 100, maxLength: 50));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minLd: 6, maxLd: 3));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minDiameterMm: 20, maxDiameterMm: 10));
        Assert.StartsWith("ERROR:", await Search().FindComponents(minDiameterMm: double.NaN));
        Assert.StartsWith("ERROR:", await Search().FindComponents(maxDiameterMm: double.PositiveInfinity));
        Assert.StartsWith("ERROR:", await Search().FindComponents(pitchMm: double.NaN));
        Assert.StartsWith("ERROR:", await Search().FindComponents(pitchMm: -1));
        Assert.StartsWith("ERROR:", await Search().FindComponents(cornerRadius: -0.2));
    }

    // ------------------------------------------------------------------ 2. Backend API plumbing for new routes

    [Fact]
    public async Task ToolsApiCallsAnalogsBulkLookupAndCuttingStatsRoutes()
    {
        string id = G("c1");
        var stub = new StubHandler()
            .OnJson("GET", $"/api/components/{id}/analogs", """{"total":1,"items":[]}""")
            .On("GET", $"/api/components/{G("missing")}/analogs", HttpStatusCode.NotFound, "{}")
            .OnJson("POST", "/api/components/bulk-lookup", """{"exact":[],"ambiguous":[],"unmatched":[]}""")
            .OnJson("GET", $"/api/components/{id}/cutting-stats", """{"totalSetups":5,"stats":[]}""")
            .On("GET", $"/api/components/{G("missing")}/cutting-stats", HttpStatusCode.NotFound, "{}");
        var api = StubHandler.Api(stub);

        Assert.NotNull(await api.GetComponentAnalogs(id, 0.25, true, 1, 15, "t1"));
        Assert.Null(await api.GetComponentAnalogs(G("missing"), 0.2, true, 0, 20, "t1"));
        Assert.NotNull(await api.BulkLookupArticles(["CNMG 120408", "DNMG 150608"], "t1"));
        Assert.NotNull(await api.GetCuttingStats(id, "t1"));
        Assert.Null(await api.GetCuttingStats(G("missing"), "t1"));

        string analogsUrl = stub.Requests[0].Uri.OriginalString;
        Assert.Contains("diameterToleranceMm=0.25", analogsUrl);
        Assert.Contains("differentMaker=true", analogsUrl);
        Assert.Contains("page=1", analogsUrl);
        Assert.Contains("size=15", analogsUrl);
        Assert.Equal("""{"articles":["CNMG 120408","DNMG 150608"]}""", stub.Requests[2].Body);
        Assert.All(stub.Requests, r => Assert.Equal("Bearer t1", r.Authorization));
    }

    // ------------------------------------------------------------------ 3. AdvancedTools: analogs, bulk lookup, cutting stats

    [Fact]
    public async Task FindComponentAnalogsKeepsIntegerMatchScoresAsPercentages()
    {
        string id = G("source");
        _api.Analogs[id] = JsonNode.Parse("""
            {"total":4,"candidates":[
                {"matchScore":0,"component":{"name":"Zero"}},
                {"matchScore":1,"component":{"name":"One"}},
                {"matchScore":87,"component":{"name":"Close"}},
                {"matchScore":100,"component":{"name":"Perfect"}}
            ]}
            """)!.AsObject();

        string reply = await Advanced().FindComponentAnalogs(id);
        Assert.Contains("[0%] Zero", reply);
        Assert.Contains("[1%] One", reply);
        Assert.Contains("[87%] Close", reply);
        Assert.Contains("[100%] Perfect", reply);
    }

    [Fact]
    public async Task FindComponentAnalogsFormatsScoreDifferencesAndIds()
    {
        string srcId = G("src");
        string alt1 = G("alt1");
        string alt2 = G("alt2");
        _api.Analogs[srcId] = JsonNode.Parse($$"""
        {
          "source": {"id":"{{srcId}}","name":"R390-11T308M","maker":"Sandvik Coromant","section":"MIL","diameterMm":10,"lengthMm":72},
          "total": 2,
          "items": [
            {
              "matchScore": 0.945,
              "component": {"id":"{{alt1}}","name":"APKT 11T308","maker":"Iscar","section":"MIL","diameterMm":10,"lengthMm":75},
              "differences": ["L +3 mm", "coating TiAlN -> AlTiN"]
            },
            {
              "matchScore": 88,
              "id": "{{alt2}}",
              "name": "TE90AP 10",
              "maker": "TaeguTec",
              "diameterMm": 10.1,
              "lengthMm": 72,
              "differences": [{"field":"diameter","delta":"+0.1 mm"}]
            }
          ]
        }
        """)!.AsObject();

        string reply = await Advanced().FindComponentAnalogs(srcId, diameterToleranceMm: 0.2, differentMaker: true, page: 0, size: 10);

        Assert.Contains("Source: R390-11T308M", reply);
        Assert.Contains("[94.5%]", reply);
        Assert.Contains($"APKT 11T308 [id {alt1}]", reply);
        Assert.Contains("Iscar", reply);
        Assert.Contains("L +3 mm; coating TiAlN -> AlTiN", reply);
        Assert.Contains("[88%]", reply);
        Assert.Contains($"TE90AP 10 [id {alt2}]", reply);
        Assert.Contains("diameter: +0.1 mm", reply);
        Assert.Contains("assemble_to_spindle", reply);
        Assert.Contains("add_to_library", reply);

        Assert.StartsWith("ERROR:", await Advanced().FindComponentAnalogs("not-a-guid"));
        Assert.StartsWith("ERROR:", await Advanced().FindComponentAnalogs(G("unknown")));
        Assert.StartsWith("ERROR:", await Advanced().FindComponentAnalogs(srcId, diameterToleranceMm: -0.1));
        Assert.StartsWith("ERROR:", await Advanced().FindComponentAnalogs(srcId, page: -1));
        Assert.StartsWith("ERROR:", await Advanced().FindComponentAnalogs(srcId, page: AdvancedTools.MaxPage + 1));
    }

    [Fact]
    public async Task FindComponentAnalogsHandlesRealBackendCandidatesDtoOnePercentScoreAndHighPage()
    {
        string srcId = G("src2");
        string alt1 = G("alt10");
        string alt2 = G("alt11");
        _api.Analogs[srcId] = JsonNode.Parse($$"""
        {
          "source": {"id":"{{srcId}}","name":"EM-10","maker":"Sandvik","section":"MIL","diameterMm":10},
          "total": 600000,
          "candidates": [
            {"matchScore": 1, "component": {"id":"{{alt1}}","name":"LOW-MATCH","maker":"Kennametal","diameterMm":10.2} },
            {"matchScore": 100, "component": {"id":"{{alt2}}","name":"EXACT-MATCH","maker":"Iscar","diameterMm":10} }
          ]
        }
        """)!.AsObject();

        string reply = await Advanced().FindComponentAnalogs(srcId, page: 100, size: 50);
        Assert.Contains("page 101 of 12000", reply);
        Assert.Contains("5001. [1%] LOW-MATCH", reply);
        Assert.DoesNotContain("[100%] LOW-MATCH", reply);
        Assert.Contains("5002. [100%] EXACT-MATCH", reply);
        Assert.DoesNotContain("Next page", reply);
        Assert.StartsWith("ERROR:", await Advanced().FindComponentAnalogs(srcId, page: 101));
    }

    [Fact]
    public async Task BulkLookupArticlesParsesDelimitedListsFormatsMatchesAndEnforcesCap()
    {
        string id1 = G("c1");
        string id2 = G("c2");
        string id3 = G("c3");
        _api.BulkLookupAnswer = JsonNode.Parse($$"""
        {
          "exact": [
            {"article":"CNMG 120408","component":{"id":"{{id1}}","name":"CNMG 120408-PM 4325","maker":"Sandvik Coromant","diameterMm":12.7} }
          ],
          "ambiguous": [
            {"article":"12212","matches":[
              {"id":"{{id2}}","name":"12212-A","maker":"Helical Solutions"},
              {"id":"{{id3}}","name":"12212-B","maker":"Guhring"}
            ]}
          ],
          "unmatched": ["GHOST-999", "Drill 7,5mm"]
        }
        """)!.AsObject();

        string reply = await Advanced().BulkLookupArticles(["CNMG 120408, 12212\nGHOST-999; Drill 7,5mm", "CNMG 120408"]);

        Assert.Equal(["CNMG 120408", "12212", "GHOST-999", "Drill 7,5mm", "CNMG 120408, 12212"], _api.LastBulkArticles);
        Assert.Contains("4 queried — 1 exact, 1 ambiguous/partial, 2 unmatched", reply);
        Assert.Contains($"CNMG 120408 -> CNMG 120408-PM 4325 [id {id1}]", reply);
        Assert.Contains("12212 (2 candidates)", reply);
        Assert.Contains($"[id {id2}]", reply);
        Assert.Contains("Unmatched: GHOST-999, \"Drill 7,5mm\"", reply);
        Assert.Contains($"Exact component IDs (ready for add_to_library): {id1}", reply);

        Assert.StartsWith("ERROR:", await Advanced().BulkLookupArticles([]));
        Assert.StartsWith("ERROR:", await Advanced().BulkLookupArticles(Enumerable.Range(1, 201).Select(i => $"ART-{i}").ToArray()));
    }

    [Fact]
    public async Task BulkLookupArticlesSupportsRealBackendResultsDtoCsvSplittingQuotesAndFastFail()
    {
        string id1 = G("c1");
        string id2 = G("c2");
        string id3 = G("c3");
        string id4 = G("c4");
        _api.BulkLookupAnswer = JsonNode.Parse($$"""
        {
          "results": [
            {"query":"12212","status":"exact","candidates":[{"id":"{{id1}}","name":"12212 End Mill","maker":"Helical"}]},
            {"query":"12213","status":"exact","candidates":[{"id":"{{id2}}","name":"12213-A","maker":"Helical"},{"id":"{{id3}}","name":"12213-B","maker":"Guhring"}]},
            {"query":"12214","status":"partial","candidates":[{"id":"{{id4}}","name":"12214-PRO","maker":"Iscar"}]},
            {"query":"Ø10,5","status":"not_found","candidates":[]}
          ]
        }
        """)!.AsObject();

        // Numeric CSV splitting + European decimal comma preservation + surrounding quote stripping
        string reply = await Advanced().BulkLookupArticles(["\"12212\",12213,12214,Ø10,5"]);
        Assert.Equal(["12212", "12213", "12214", "Ø10,5", "12213,12214,Ø10,5"], _api.LastBulkArticles);
        Assert.Contains("4 queried — 1 exact, 2 ambiguous/partial, 1 unmatched", reply);
        Assert.Contains($"12212 -> 12212 End Mill [id {id1}]", reply);
        Assert.Contains("12213 (2 candidates)", reply);
        Assert.Contains("12214 (1 candidates)", reply);
        Assert.Contains("Unmatched: \"Ø10,5\"", reply);

        // Numeric CSV without quotes splits cleanly into 3 articles
        Assert.Equal(["12212", "12213", "12214"], AdvancedTools.NormalizeArticles(["12212,12213,12214"]));

        // European decimal measurements with spaces/units stay intact
        Assert.Equal(["Ø10,5", "7,5 mm", "12212"], AdvancedTools.NormalizeArticles(["Ø10,5, 7,5 mm, 12212"]));

        // Clean JSON array (Length > 1) does NOT shatter individual entries on internal commas
        Assert.Equal(["End mill 10,5", "Insert 12,7"], AdvancedTools.NormalizeArticles(["End mill 10,5", "\"Insert 12,7\""]));

        // Fast fail stops cleanly at MaxBulkArticles + 1 without allocating the full input
        string hugeCsv = string.Join(",", Enumerable.Range(1, 5000).Select(i => $"A{i}"));
        var normalized = AdvancedTools.NormalizeArticles([hugeCsv]);
        Assert.Equal(AdvancedTools.MaxBulkArticles + 1, normalized.Count);
        Assert.StartsWith("ERROR:", await Advanced().BulkLookupArticles([hugeCsv]));
    }

    [Fact]
    public async Task GetCuttingStatsSupportsRealBackendGroupsDtoFourDecimalFzAndRangeSuppression()
    {
        string id = G("c-stats");
        _api.CuttingStats[id] = JsonNode.Parse("""
        {
          "componentName": "Micro Mill Ø2",
          "totalSetups": 9,
          "groups": [
            {
              "isoMaterial": "P",
              "operation": "finishing",
              "count": 5,
              "vc": {"median": 120, "min": 120, "max": 120},
              "fz": {"median": 0.0125, "min": 0.0085, "max": 0.0175},
              "fn": {"median": 0.0255, "min": 0.02551, "max": 0.02554},
              "ap": {"min": 0.5, "max": 1.2},
              "ae": {"min": 0.2, "max": 0.2}
            },
            {
              "isoMaterial": "N",
              "count": 4,
              "vc": {"min": 250},
              "ap": {"max": 3}
            }
          ]
        }
        """)!.AsObject();

        string reply = await Advanced().GetCuttingStats(id);
        Assert.Contains("Vc 120 m/min,", reply); // 120-120 range suppressed
        Assert.Contains("fz 0.0125 mm/tooth (0.0085–0.0175)", reply);
        Assert.Contains("fn 0.0255 mm/rev,", reply); // 0.02551-0.02554 rounds to same 4-dec string -> range suppressed
        Assert.Contains("ap 0.5–1.2 mm", reply);
        Assert.Contains("ae 0.2 mm", reply); // equal min/max without median -> single value
        Assert.Contains("Vc >= 250 m/min", reply);
        Assert.Contains("ap <= 3 mm", reply);
    }

    [Fact]
    public async Task AnalogsUseTheServerPageAndHasMoreWithTheEffectiveTolerance()
    {
        string id = G("mill");
        _api.Analogs[id] = JsonNode.Parse("""
            {"page":2,"size":3,"total":105,"hasMore":false,"candidates":[{"name":"EM10","matchScore":87}]}
            """)!.AsObject();
        string reply = await Advanced().FindComponentAnalogs(id, diameterToleranceMm: 3, page: 5, size: 60);
        var sent = _api.LastAnalogsQuery!.Value;
        Assert.Equal(2d, sent.Tolerance);
        Assert.Equal(50, sent.Size);
        Assert.Contains("page 3 of 35 (±2 mm", reply);
        Assert.Contains("7. [87%] EM10", reply);
        Assert.DoesNotContain("Next page", reply);

        _api.Analogs[id] = JsonNode.Parse("""
            {"page":100,"total":105,"hasMore":true,"candidates":[{"name":"EM12"}]}
            """)!.AsObject();
        reply = await Advanced().FindComponentAnalogs(id, page: 100, size: 1);
        Assert.Contains("101. EM12", reply);
        Assert.DoesNotContain("Next page", reply);
        Assert.StartsWith("ERROR: page", await Advanced().FindComponentAnalogs(id, page: 101));
        Assert.Equal(100, _api.LastAnalogsQuery!.Value.Page);
    }

    [Fact]
    public async Task BulkLookupSplitsNumericListsAndCountsEachArticleOnce()
    {
        Assert.Equal(["12212", "12213"], AdvancedTools.NormalizeArticles(["12212,12213"]));
        Assert.Equal(["cnmg"], AdvancedTools.NormalizeArticles(["cnmg", "CNMG"]));
        Assert.Equal(["12212", "12213", "Ø10,5", "Drill 7,5 mm", "A,B"],
            AdvancedTools.NormalizeArticles(["12212,12213", "Ø10,5; Drill 7,5 mm", "\"A,B\""]));

        string id = G("eligible");
        _api.BulkLookupAnswer = JsonNode.Parse($$"""
            {"results":[
                {"query":"cnmg","status":"exact","candidates":[{"id":"{{id}}","name":"Mill","pullable":true}]},
                {"query":"12212","status":"exact","candidates":[{"id":"{{G("blocked")}}","name":"Fixture","pullable":false}]},
                {"query":"12213","status":"exact","candidates":[{"id":"{{G("old")}}","name":"Legacy","pullable":true,"encyVersion":2}]}
            ]}
            """)!.AsObject();
        string reply = await Advanced().BulkLookupArticles(["cnmg", "CNMG", "12212,12213"]);
        Assert.Equal(["cnmg", "12212", "12213", "12212,12213"], _api.LastBulkArticles);
        Assert.Contains("3 queried — 3 exact", reply);
        Assert.Contains("cannot be added to a library", reply);
        Assert.EndsWith($"Exact component IDs (ready for add_to_library): {id}", reply);
    }

    /**
     * "122306 4,65" is one article, a drill of 4.65 mm: taken for a list of codes it was looked for as "122306 4" and "65".
     * In quotes an article stays whole whatever it is made of, also where it is the only one, which is else read as a list.
     */
    [Theory]
    [InlineData("122306 4,65")]
    [InlineData("201308 1,8")]
    [InlineData("300.45.119,0")]
    public async Task AnArticleWithADecimalCommaIsLookedUpWhole(string article)
    {
        await Advanced().BulkLookupArticles([article, "R390-020"]);
        Assert.Equal([article, "R390-020"], _api.LastBulkArticles);

        await Advanced().BulkLookupArticles([$"\"{article}\""]);
        Assert.Equal([article], _api.LastBulkArticles);
    }

    [Fact]
    public void ACodeAndItsSizeAreOneArticleAndCodesAloneAreAList()
    {
        Assert.Equal(["122306 4,65"], AdvancedTools.NormalizeArticles(["122306 4,65"]));
        Assert.Equal(["201308 1,8"], AdvancedTools.NormalizeArticles(["201308 1,8"]));
        Assert.Equal(["122306 4,65", "201308 1,8"], AdvancedTools.NormalizeArticles(["122306 4,65,201308 1,8"]));

        Assert.Equal(["122306", "122307"], AdvancedTools.NormalizeArticles(["122306,122307"]));
        Assert.Equal(["122306", "122307", "R390-020"], AdvancedTools.NormalizeArticles(["122306,122307", "R390-020"]));
        Assert.Equal(["122306", "122307", "122308"], AdvancedTools.NormalizeArticles(["122306, 122307 ,122308", "122306"]));
    }

    [Fact]
    public async Task BulkLookupRejectsTruncationAndAppliesTheLimitAfterDeduplication()
    {
        string longest = new('X', 120);
        Assert.Contains("120 characters", await Advanced().BulkLookupArticles([longest, longest + "Y"]));
        Assert.Null(_api.LastBulkArticles);
        string[] articles = [.. Enumerable.Range(1, 199).Select(i => $"ABC-{i}"), "abc-1", longest];
        await Advanced().BulkLookupArticles(articles);
        Assert.Equal(200, _api.LastBulkArticles!.Count);
        Assert.Equal(longest, _api.LastBulkArticles.Last());
    }

    [Fact]
    public async Task CuttingStatsKeepSmallFeedsAndSuppressRangesThatRoundToTheSameValue()
    {
        string id = G("precision");
        _api.CuttingStats[id] = JsonNode.Parse("""
            {"totalSetups":2,"groups":[{"material":"P","setups":2,
              "fzMedian":0.0025,"fzMin":0.00249,"fzMax":0.00251,
              "fn":{"median":0.0035,"min":0.0034,"max":0.0036}}]}
            """)!.AsObject();
        string reply = await Advanced().GetCuttingStats(id);
        Assert.Contains("fz 0.0025 mm/tooth, fn 0.0035 mm/rev (0.0034–0.0036)", reply);
        Assert.Contains("access to cutting data", await Advanced().GetCuttingStats(G("hidden")));
    }

    [Fact]
    public async Task GetCuttingStatsFormatsMedianAndMinMaxForNestedAndFlatSchemas()
    {
        string id = G("c1");
        _api.CuttingStats[id] = JsonNode.Parse("""
        {
          "componentName": "CoroMill Plura 10mm",
          "totalSetups": 18,
          "stats": [
            {
              "isoMaterial": "P",
              "operation": "roughing",
              "setups": 12,
              "vc": {"median": 180, "min": 150, "max": 210},
              "fz": {"median": 0.08, "min": 0.06, "max": 0.10},
              "ap": {"median": 4, "min": 2, "max": 6},
              "ae": {"median": 6, "min": 3, "max": 8}
            },
            {
              "material": "M",
              "operation": "finishing",
              "count": 6,
              "vcMedian": 95, "vcMin": 80, "vcMax": 110,
              "fzMedian": 0.05, "fzMin": 0.04, "fzMax": 0.06,
              "apMedian": 10, "aeMedian": 0.5
            }
          ]
        }
        """)!.AsObject();

        string reply = await Advanced().GetCuttingStats(id);
        Assert.Contains("CoroMill Plura 10mm", reply);
        Assert.Contains("18 shop setups", reply);
        Assert.Contains("P · roughing (12 setups): Vc 180 m/min (150–210), fz 0.08 mm/tooth (0.06–0.1), ap 4 mm (2–6), ae 6 mm (3–8)", reply);
        Assert.Contains("M · finishing (6 setups): Vc 95 m/min (80–110), fz 0.05 mm/tooth (0.04–0.06), ap 10 mm, ae 0.5 mm", reply);

        string emptyId = G("empty");
        _api.CuttingStats[emptyId] = JsonNode.Parse("""{"totalSetups":0,"stats":[]}""")!.AsObject();
        Assert.Contains("No shop-proven cutting statistics", await Advanced().GetCuttingStats(emptyId));
        Assert.StartsWith("ERROR:", await Advanced().GetCuttingStats("bad-id"));
        Assert.StartsWith("ERROR:", await Advanced().GetCuttingStats(G("missing")));
    }

    // ------------------------------------------------------------------ 4. EngineeringTools: calculate_cutting

    [Fact]
    public void CalculateCuttingComputesExactRpmFeedMrrChipThinningPowerAndRigidity()
    {
        // D=10, z=4, Vc=157.0796 -> exact n = 5000 rpm; ae=1 mm -> ae/D = 0.1 -> rctf = 2*sqrt(0.09) = 0.6
        string uncomp = Engineering().CalculateCutting(
            diameterMm: 10, flutes: 4, vcMMin: Math.PI * 50, fzMm: 0.06, apMm: 10, aeMm: 1,
            isoMaterial: "P", overhangMm: 30, compensateChipThinning: false);

        Assert.Contains("Spindle speed n: 5000 rpm", uncomp);
        Assert.Contains("Chip thinning factor: 0.6000", uncomp);
        Assert.Contains("fz_effective = 0.0600 mm/tooth", uncomp);
        Assert.Contains("Table feed vf: 1200.0 mm/min", uncomp);
        Assert.Contains("MRR (Q): 12.00 cm³/min", uncomp);
        Assert.Contains("Rigidity (L/D): 3.00", uncomp);
        Assert.Contains("rigid", uncomp);

        // With chip thinning compensation: fz_eff = 0.06 / 0.6 = 0.10 -> vf = 5000 * 4 * 0.10 = 2000 mm/min -> MRR = 20.00 cm³/min
        string comp = Engineering().CalculateCutting(
            diameterMm: 10, flutes: 4, vcMMin: Math.PI * 50, fzMm: 0.06, apMm: 10, aeMm: 1,
            isoMaterial: "P", overhangMm: 45, compensateChipThinning: true);

        Assert.Contains("fz_effective = 0.1000 mm/tooth", comp);
        Assert.Contains("Table feed vf: 2000.0 mm/min", comp);
        Assert.Contains("MRR (Q): 20.00 cm³/min", comp);
        Assert.Contains("Rigidity (L/D): 4.50", comp);
        Assert.Contains("moderate", comp);
    }

    /** Three diameters is what the calculator takes for an overhang nobody gave, and three diameters is always "rigid". */
    [Fact]
    public void CalculateCuttingSaysWhenItAssumedTheOverhang()
    {
        Assert.Contains("Rigidity (L/D): 3.00 (36 / 12 mm) — rigid if the overhang is 3 × D: overhangMm was not given",
            Engineering().CalculateCutting(12, 4, 150, 0.05, 5, 5));

        string measured = Engineering().CalculateCutting(12, 4, 150, 0.05, 5, 5, overhangMm: 36);
        Assert.Contains("Rigidity (L/D): 3.00 (36 / 12 mm) — rigid", measured);
        Assert.DoesNotContain("not given", measured);
    }

    [Fact]
    public void CalculateCuttingWarnsOnMaxRpmClampPowerOverloadAndHighOverhang()
    {
        string reply = Engineering().CalculateCutting(
            diameterMm: 12, flutes: 4, vcMMin: 300, fzMm: 0.1, apMm: 15, aeMm: 12,
            isoMaterial: "H", overhangMm: 72, maxRpm: 4000, maxPowerKw: 5.0, efficiency: 0.85);

        Assert.Contains("Spindle speed n: 4000 rpm", reply);
        Assert.Contains("WARNING: Spindle speed clamped to maxRpm", reply);
        Assert.Contains("WARNING: Power overload", reply);
        Assert.Contains("chatter risk", reply);
        Assert.Contains("WARNING: High overhang L/D = 6.00", reply);

        Assert.StartsWith("ERROR:", Engineering().CalculateCutting(10, 4, 150, 0.05, 5, 12)); // ae > D
        Assert.StartsWith("ERROR:", Engineering().CalculateCutting(10, 4, 150, 0.05, 5, 5, isoMaterial: "X"));
        Assert.StartsWith("ERROR:", Engineering().CalculateCutting(double.NaN, 4, 150, 0.05, 5, 5));
        Assert.StartsWith("ERROR:", Engineering().CalculateCutting(10, 4, double.PositiveInfinity, 0.05, 5, 5));
        Assert.StartsWith("ERROR:", Engineering().CalculateCutting(1e-300, 4, 1e300, 0.05, 5, 5)); // numeric overflow
        Assert.StartsWith("ERROR:", Engineering().CalculateCutting(1e300, 4, 1e-300, 0.05, 5, 5)); // n underflows to 0
    }

    [Fact]
    public void CalculateCuttingVerifiesKienzleNumericallyHalfAndOverHalfEngagementAndExtremeRctWarning()
    {
        // ae == D/2 (u = 0.5 -> phi = pi/2, rctf = 1.0, hm = fz * 2 / pi)
        // D=10, z=4, Vc=50*pi -> n=5000, fz=0.1 -> vf=2000, ap=5, ae=5 -> MRR = 5*5*2000/1000 = 50.00 cm^3/min
        double expectedHm = 0.1 * (2.0 * 0.5 / (Math.PI / 2.0));
        double expectedKc = 1800.0 * Math.Pow(expectedHm, -0.25);
        double expectedPc = 50.0 * expectedKc / 60_000.0;
        double expectedMotor = expectedPc / 0.85;
        double expectedMc = 30_000.0 * expectedPc / (Math.PI * 5000.0);

        string half = Engineering().CalculateCutting(
            diameterMm: 10, flutes: 4, vcMMin: Math.PI * 50, fzMm: 0.1, apMm: 5, aeMm: 5,
            isoMaterial: "P", efficiency: 0.85, compensateChipThinning: true);

        Assert.Contains("Chip thinning factor: 1.0000 (none, ae >= D/2)", half);
        Assert.Contains($"Mean chip thickness hm: {expectedHm.ToString("F4", CultureInfo.InvariantCulture)} mm (kc = {expectedKc.ToString("F0", CultureInfo.InvariantCulture)} N/mm²)", half);
        Assert.Contains($"Cutting power Pc: {expectedPc.ToString("F2", CultureInfo.InvariantCulture)} kW (motor input at 85% eff: {expectedMotor.ToString("F2", CultureInfo.InvariantCulture)} kW)", half);
        Assert.Contains($"Spindle torque Mc: {expectedMc.ToString("F2", CultureInfo.InvariantCulture)} N·m", half);

        // ae > D/2 (u = 0.8 -> no thinning)
        string overHalf = Engineering().CalculateCutting(
            diameterMm: 10, flutes: 4, vcMMin: 150, fzMm: 0.08, apMm: 4, aeMm: 8, isoMaterial: "P");
        Assert.Contains("Chip thinning factor: 1.0000 (none, ae >= D/2)", overHalf);

        // Extreme radial chip thinning compensation warning (u = 0.02 -> rctf = 2*sqrt(0.0196) = 0.28 < 0.35)
        string extremeRct = Engineering().CalculateCutting(
            diameterMm: 10, flutes: 4, vcMMin: 150, fzMm: 0.05, apMm: 10, aeMm: 0.2,
            isoMaterial: "P", compensateChipThinning: true);
        Assert.Contains("Chip thinning factor: 0.2800", extremeRct);
        Assert.Contains("WARNING: Extreme radial chip thinning compensation", extremeRct);
    }

    // ------------------------------------------------------------------ 5. EngineeringTools: check_assembly_clearance

    [Fact]
    public void CheckAssemblyClearanceReportsPassWarnAndFailDiagnostics()
    {
        string pass = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 10, stickoutMm: 28, clampingDepthMm: 25,
            gaugeLengthMm: 110, requiredReachMm: 20, maxHolderDiameterMm: 42,
            machineMaxToolLengthMm: 250, machineMaxToolDiameterMm: 80);
        Assert.StartsWith("Assembly Clearance Check: PASS", pass);
        Assert.DoesNotContain("[WARN]", pass);
        Assert.DoesNotContain("[FAIL]", pass);

        // Shallow clamping (< max(15, 2*12)=24) and high L/D (>5) -> WARN
        string warn = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 10, shankDiameterMm: 12, stickoutMm: 55, clampingDepthMm: 18);
        Assert.StartsWith("Assembly Clearance Check: WARN", warn);
        Assert.Contains("[WARN] Rigidity (L/D):", warn);
        Assert.Contains("[WARN] Clamping depth: 18 mm < minimum recommended 24 mm", warn);

        // Reach shortfall + magazine length & diameter exceed -> FAIL
        string fail = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 12, stickoutMm: 30, clampingDepthMm: 30,
            gaugeLengthMm: 310, requiredReachMm: 42, maxHolderDiameterMm: 90,
            machineMaxToolLengthMm: 280, machineMaxToolDiameterMm: 80);
        Assert.StartsWith("Assembly Clearance Check: FAIL", fail);
        Assert.Contains("[FAIL] Reach:", fail);
        Assert.Contains("[FAIL] Magazine length:", fail);
        Assert.Contains("[FAIL] Magazine diameter:", fail);

        Assert.StartsWith("ERROR:", Engineering().CheckAssemblyClearance(0, 30, 20));

        // Reduced shank governs L/D (Ø20 cutter on Ø10 shank with 60 mm stickout -> L/D = 6.00)
        string reducedShank = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 20, shankDiameterMm: 10, stickoutMm: 60, clampingDepthMm: 25);
        Assert.StartsWith("Assembly Clearance Check: WARN", reducedShank);
        Assert.Contains("L/D = 6.00", reducedShank);

        // Clamping depth == 0 is FAIL (not WARN)
        string unclamped = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 10, stickoutMm: 25, clampingDepthMm: 0);
        Assert.StartsWith("Assembly Clearance Check: FAIL", unclamped);
        Assert.Contains("[FAIL] Clamping depth:", unclamped);

        // Physically impossible gaugeLengthMm < stickoutMm is FAIL
        string badGauge = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 10, stickoutMm: 50, clampingDepthMm: 25, gaugeLengthMm: 40);
        Assert.StartsWith("Assembly Clearance Check: FAIL", badGauge);
        Assert.Contains("[FAIL] Gauge length:", badGauge);

        // machineMaxToolLengthMm without gaugeLengthMm: WARN when stickout <= limit, FAIL when stickout > limit
        string noGaugeWarn = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 10, stickoutMm: 25, clampingDepthMm: 25, machineMaxToolLengthMm: 200);
        Assert.StartsWith("Assembly Clearance Check: WARN", noGaugeWarn);
        Assert.Contains("[WARN] Magazine length:", noGaugeWarn);
        Assert.Contains("gaugeLengthMm", noGaugeWarn);

        string noGaugeFail = Engineering().CheckAssemblyClearance(
            cuttingDiameterMm: 10, stickoutMm: 220, clampingDepthMm: 25, machineMaxToolLengthMm: 200);
        Assert.StartsWith("Assembly Clearance Check: FAIL", noGaugeFail);
        Assert.Contains("[FAIL] Magazine length:", noGaugeFail);
    }

    // ------------------------------------------------------------------ 6. EngineeringTools: plan_linked_operations

    [Fact]
    public void PlanLinkedOperationsComputesExactSequenceForM8BlindTapping()
    {
        string reply = Engineering().PlanLinkedOperations("tapping", diameterMm: 8, depthMm: 16, throughHole: false);

        Assert.Contains("M8×1.25", reply);
        Assert.Contains("ISO coarse pitch inferred", reply);
        Assert.Contains("Step 1 — Core drill: Ø6.8 mm to 19.75 mm cylinder depth", reply);
        Assert.Contains("find_tools_for_operation(operation=\"drilling\", diameter=6.8, depth=19.75, bottom=\"cylinder\")", reply);
        Assert.Contains("Step 2 — 90° Countersink: Ø8.5 mm", reply);
        Assert.Contains("find_tools_for_operation(operation=\"countersinking\", diameter=8.5, pilotDiameter=6.8, includedAngle=90)", reply);
        Assert.Contains("Step 3 — Tap: M8×1.25", reply);
        Assert.Contains("find_tools_for_operation(operation=\"tapping\", diameter=8, pitch=1.25, hand=\"right\", depth=16, bottom=\"blind\", pilotDiameter=6.8, pilotDepth=19.75)", reply);
    }

    [Fact]
    public void PlanLinkedOperationsCoversThreadmillingReamingPocketAndInternalTurning()
    {
        string tm = Engineering().PlanLinkedOperations("threadmilling", diameterMm: 12, depthMm: 20, throughHole: false);
        Assert.Contains("M12×1.75", tm);
        Assert.Contains("diameter=10.2,", tm);
        Assert.Contains("operation=\"threadmilling\"", tm);

        string ream = Engineering().PlanLinkedOperations("reaming", diameterMm: 10, depthMm: 25, throughHole: true, tolerance: "H7");
        Assert.Contains("Ø10 H7", ream);
        Assert.Contains("diameter=9.8", ream);
        Assert.Contains("bottom=\"through\"", ream);
        Assert.Contains("operation=\"reaming\"", ream);

        string pocket = Engineering().PlanLinkedOperations("pocket", diameterMm: 6, depthMm: 12, widthMm: 30, innerRadiusMm: 3);
        Assert.Contains("width 30 mm, depth 12 mm, inner corner radius R3 mm", pocket);
        Assert.Contains("Step 1 — Rough pocket", pocket);
        Assert.Contains("Step 2 — Rest-mill corners", pocket);
        Assert.Contains("Step 3 — Finish walls & floor", pocket);

        string bore = Engineering().PlanLinkedOperations("internal_turning", diameterMm: 20, depthMm: 40, throughHole: false);
        Assert.Contains("Step 1 — Pre-drill bore: Ø16 mm", bore);
        Assert.Contains("find_tools_for_operation(operation=\"turning\", side=\"internal\", hand=\"right\", diameter=16, depth=1.75, axialReach=40)", bore);
        Assert.Contains("find_tools_for_operation(operation=\"turning\", side=\"internal\", hand=\"right\", diameter=19.5, depth=0.25, axialReach=40)", bore);

        // Small-diameter & edge-case guards
        string microReam = Engineering().PlanLinkedOperations("reaming", diameterMm: 0.5, depthMm: 2);
        Assert.Contains("diameter=0.475", microReam);
        string smallBore = Engineering().PlanLinkedOperations("internal_turning", diameterMm: 2.0, depthMm: 6);
        Assert.Contains("diameter=1.5, depth=0.15, axialReach=6", smallBore);
        Assert.Contains("diameter=1.8, depth=0.1, axialReach=6", smallBore);
        string shallowPocket = Engineering().PlanLinkedOperations("pocket", diameterMm: 6, depthMm: 0.355, widthMm: 10);
        Assert.Contains("passDepth=0.355", shallowPocket);
        string ultraShallowPocket = Engineering().PlanLinkedOperations("pocket", diameterMm: 6, depthMm: 0.003, widthMm: 10);
        Assert.Contains("passDepth=0.003", ultraShallowPocket);

        Assert.StartsWith("ERROR:", Engineering().PlanLinkedOperations("unknown", 10));
        Assert.StartsWith("ERROR:", Engineering().PlanLinkedOperations("tapping", 9)); // non-standard without pitchMm
        Assert.StartsWith("ERROR:", Engineering().PlanLinkedOperations("tapping", 1.0, pitchMm: 0.999)); // pilotD rounds to 0
        Assert.StartsWith("ERROR:", Engineering().PlanLinkedOperations("internal_turning", 0.5)); // impossible tiny bore
        Assert.StartsWith("ERROR:", Engineering().PlanLinkedOperations("reaming", 10, tolerance: "H7\", evil=\"1"));
    }

    // ------------------------------------------------------------------ 7. Locale invariance (ru-RU & de-DE)

    [Theory]
    [InlineData("ru-RU")]
    [InlineData("de-DE")]
    public async Task ToolsApiAdvancedAndEngineeringAreLocaleInvariant(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            // 1. ToolsApi query formatting uses '.' never ','
            string id = G("loc1");
            var stub = new StubHandler()
                .OnJson("GET", "/api/components", """{"total":0,"page":0,"size":20,"items":[]}""")
                .OnJson("GET", $"/api/components/{id}/analogs", """{"total":0,"candidates":[]}""");
            var api = StubHandler.Api(stub);

            await api.FindComponents(new ComponentQuery(MinLengthMm: 50.5, MaxLengthMm: 120.25, MinLd: 2.5, CornerRadiusMm: 0.8), "tok");
            await api.GetComponentAnalogs(id, 0.25, true, 0, 20, "tok");

            Assert.Contains("minLength=50.5", stub.Requests[0].Uri.OriginalString);
            Assert.Contains("maxLength=120.25", stub.Requests[0].Uri.OriginalString);
            Assert.Contains("minLd=2.5", stub.Requests[0].Uri.OriginalString);
            Assert.Contains("cornerRadius=0.8", stub.Requests[0].Uri.OriginalString);
            Assert.Contains("diameterToleranceMm=0.25", stub.Requests[1].Uri.OriginalString);

            // 2. AdvancedTools output uses '.' never ','
            _api.Analogs[id] = JsonNode.Parse($$"""
            {
              "source": {"id":"{{id}}","name":"S-10","diameterMm":10.5,"lengthMm":72.5},
              "total": 1,
              "candidates": [{"matchScore": 0.945, "component": {"id":"{{G("loc2")}}","name":"A-10","diameterMm":10.6} }]
            }
            """)!.AsObject();
            string analogs = await Advanced().FindComponentAnalogs(id, diameterToleranceMm: 0.25);
            Assert.Contains("±0.25 mm", analogs);
            Assert.Contains("[94.5%]", analogs);
            Assert.Contains("Ø10.5 mm", analogs);
            Assert.Contains("Ø10.6 mm", analogs);

            _api.CuttingStats[id] = JsonNode.Parse("""
            {"totalSetups":3,"groups":[{"isoMaterial":"P","fz":{"median":0.0125,"min":0.0085,"max":0.0175}}]}
            """)!.AsObject();
            string stats = await Advanced().GetCuttingStats(id);
            Assert.Contains("fz 0.0125 mm/tooth (0.0085–0.0175)", stats);

            // 3. EngineeringTools output uses '.' never ','
            string cut = Engineering().CalculateCutting(10.5, 4, 150.5, 0.06, 5.5, 1.5, "P", overhangMm: 31.5);
            Assert.Contains("Ø10.5 mm", cut);
            Assert.Contains("ap = 5.5 mm, ae = 1.5 mm", cut);
            Assert.Contains("L/D): 3.00", cut);

            string clearance = Engineering().CheckAssemblyClearance(10.5, 31.5, 22.5, gaugeLengthMm: 105.5, requiredReachMm: 20.5);
            Assert.Contains("L/D = 3.00", clearance);
            Assert.Contains("Ø10.5 mm", clearance);

            string plan = Engineering().PlanLinkedOperations("internal_turning", diameterMm: 20, depthMm: 40);
            Assert.Contains("diameter=16, depth=1.75, axialReach=40", plan);
            Assert.Contains("diameter=19.5, depth=0.25, axialReach=40", plan);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }
}
