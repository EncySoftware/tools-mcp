using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;
using static TestIds;

public class AdvancedCatalogueRegressionTests
{
    private readonly FakeToolsApi _api = new();
    private AdvancedTools Tools() => new(_api, new FakeTokens());

    [Fact]
    public async Task AnalogsRejectsOutOfRangePagesAndInvalidTolerancesBeforeLookup()
    {
        string id = G("source");
        Assert.StartsWith("ERROR: page", await Tools().FindComponentAnalogs(id, page: 101));
        foreach (double tolerance in new[] { -1d, double.NaN, double.PositiveInfinity })
            Assert.StartsWith("ERROR: diameterToleranceMm", await Tools().FindComponentAnalogs(id, tolerance));
        Assert.Null(_api.LastAnalogsQuery);
    }

    [Fact]
    public async Task AnalogsUsesTheSameLimitsInTheRequestAndReply()
    {
        string id = G("source");
        _api.Analogs[id] = JsonNode.Parse("""
            {"page":100,"total":105,"hasMore":true,"candidates":[{"matchScore":90,"component":{"name":"EM10"}}]}
            """)!.AsObject();
        string reply = await Tools().FindComponentAnalogs(id, 3, differentMaker: false, page: 100, size: 0);

        var sent = _api.LastAnalogsQuery!.Value;
        Assert.Equal(2d, sent.Tolerance);
        Assert.Equal(false, sent.DifferentMaker);
        Assert.Equal(100, sent.Page);
        Assert.Equal(1, sent.Size);
        Assert.Contains("page 101 of 105 (±2 mm)", reply);
        Assert.Contains("101. [90%] EM10", reply);
        Assert.DoesNotContain("Next page", reply);
    }

    [Fact]
    public async Task AnalogsRanksByReturnedPageAndSizeAndHonoursHasMoreBeforeTheLimit()
    {
        string id = G("source");
        var data = _api.Analogs[id] = JsonNode.Parse("""
            {"page":2,"size":3,"total":30,"hasMore":false,"candidates":[{"name":"EM12"}]}
            """)!.AsObject();
        string reply = await Tools().FindComponentAnalogs(id, page: 5, size: 60);
        Assert.Equal(50, _api.LastAnalogsQuery!.Value.Size);
        Assert.Contains("page 3 of 10", reply);
        Assert.Contains("7. EM12", reply);
        Assert.DoesNotContain("Next page", reply);

        data.Remove("total");
        data["hasMore"] = true;
        reply = await Tools().FindComponentAnalogs(id, page: 5);
        Assert.Contains("page=3 and size=3", reply);
    }

    [Fact]
    public async Task AnalogsDistinguishesAnEmptyPageFromAnEmptySearch()
    {
        string id = G("source");
        _api.Analogs[id] = JsonNode.Parse("""{"page":1,"total":2,"candidates":[]}""")!.AsObject();
        Assert.Contains("page=0", await Tools().FindComponentAnalogs(id, page: 1));
        _api.Analogs[id] = JsonNode.Parse("""{"page":0,"total":0,"candidates":[]}""")!.AsObject();
        string reply = await Tools().FindComponentAnalogs(id, 3);
        Assert.Contains("No analogs found within ±2 mm", reply);
        Assert.DoesNotContain("widening", reply);
    }

    [Fact]
    public async Task BulkLookupCountsDistinctArticlesAndKeepsNonPullableMatchesOutOfTheLibraryList()
    {
        string id = G("reference only");
        _api.BulkLookupAnswer = JsonNode.Parse($$"""
            {"results":[{"query":"ABC-1","status":"exact","candidates":[{"id":"{{id}}","name":"Fixture","pullable":false}]}]}
            """)!.AsObject();
        string reply = await Tools().BulkLookupArticles([" ABC-1 ; abc-1 ", "AbC-1"]);
        Assert.Equal(["ABC-1"], _api.LastBulkArticles);
        Assert.Contains("1 queried — 1 exact", reply);
        Assert.Contains($"Fixture [id {id}]", reply);
        Assert.Contains("cannot be added to a library", reply);
        Assert.DoesNotContain("ready for add_to_library", reply);
    }

    [Fact]
    public async Task BulkLookupListsEachEligibleComponentOnceEvenForMultipleExactAliases()
    {
        string id = G("mill");
        string other = G("ency2");
        _api.BulkLookupAnswer = JsonNode.Parse($$"""
            {"exact":[
                {"article":"Mill","id":"{{id}}","pullable":true},
                {"article":"M-10","id":"{{id.ToUpperInvariant()}}","pullable":true},
                {"article":"Old","id":"{{other}}","pullable":true,"encyVersion":2}
            ]}
            """)!.AsObject();
        string reply = await Tools().BulkLookupArticles(["Mill", "M-10", "Old"]);
        Assert.EndsWith($"Exact component IDs (ready for add_to_library): {id}", reply);
    }

    [Fact]
    public async Task BulkLookupChecksLengthAfterCleaningAndCountAfterDeduplication()
    {
        string longest = new('X', 120);
        Assert.Contains("120 characters", await Tools().BulkLookupArticles([longest, longest + "X"]));
        Assert.Null(_api.LastBulkArticles);

        string[] articles = [.. Enumerable.Range(1, 199).Select(i => $"ABC-{i}"), "abc-1", $" \"{longest}\" "];
        await Tools().BulkLookupArticles(articles);
        Assert.Equal(200, _api.LastBulkArticles!.Count);
        Assert.Equal(longest, _api.LastBulkArticles.Last());
    }
}
