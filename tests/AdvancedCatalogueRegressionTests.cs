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

    /** The site compares the nearest 20,000 and pages through those. The best match can be among the rest. */
    [Theory]
    [InlineData("10", 2, false, "repeat it with a smaller diameterToleranceMm or differentMaker=true")]
    [InlineData("10", 2, true, "repeat it with a smaller diameterToleranceMm")]
    [InlineData("null", 2, false, "repeat it with differentMaker=true")] // a holder: the tolerance does nothing
    [InlineData("null", 2, true, "use find_components with a maker")]
    [InlineData("10", 0, true, "use find_components with a maker")]
    public async Task AnalogsSayWhereNotAllWereCompared(string diameter, double tolerance, bool differentMaker, string narrower)
    {
        string id = G("source");
        _api.Analogs[id] = JsonNode.Parse($$"""
            {"source":{"name":"EM10","diameterMm":{{diameter}}},"page":0,"total":98671,"compared":20000,"hasMore":true,"candidates":[{"name":"EM12"}]}
            """)!.AsObject();
        string[] reply = (await Tools().FindComponentAnalogs(id, tolerance, differentMaker)).Split(Environment.NewLine);
        Assert.StartsWith("Analogs: 98671 found, page 1 of 1000 (", reply[1]);
        Assert.Equal($"Only 20000 of them were compared, the nearest by size and mounting, so a closer one may be missing. To narrow the search, {narrower}.", reply[2]);
    }

    [Theory]
    [InlineData("")] // an older site does not say how many it has compared
    [InlineData("\"compared\":40,")]
    public async Task AnalogsSayNothingWhereAllWereCompared(string compared)
    {
        string id = G("source");
        _api.Analogs[id] = JsonNode.Parse($$"""{"page":0,"total":40,{{compared}}"hasMore":true,"candidates":[{"name":"EM12"}]}""")!.AsObject();
        string reply = await Tools().FindComponentAnalogs(id);
        Assert.Contains("40 found, page 1 of 2 (", reply);
        Assert.DoesNotContain("compared", reply);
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

    /**
     * The site as it answers a list: it looks for 15 inexact articles a request. The rest it calls "not_searched", and
     * used to call "not_found", as if it had looked.
     */
    private static JsonObject SiteLookup(IReadOnlyList<string> articles, string beyondTheBudget)
    {
        int inexact = 0;
        var results = new JsonArray();
        foreach (string article in articles)
        {
            string status = article.StartsWith("EXACT", StringComparison.Ordinal) ? "exact"
                : ++inexact > 15 ? beyondTheBudget
                : article.StartsWith("NEAR", StringComparison.Ordinal) ? "partial" : "not_found";
            var found = new JsonArray();
            if (status is "exact" or "partial")
                found.Add(new JsonObject { ["id"] = G(article), ["name"] = article + "-A", ["pullable"] = true });
            results.Add(new JsonObject { ["query"] = article, ["status"] = status, ["candidates"] = found });
        }
        return new JsonObject { ["results"] = results };
    }

    [Theory]
    [InlineData("not_searched")]
    [InlineData("not_found")]
    public async Task BulkLookupAsksAgainForTheArticlesTheSiteDidNotLookFor(string beyondTheBudget)
    {
        _api.BulkLookupFor = articles => SiteLookup(articles, beyondTheBudget);
        string[] asked = [.. Enumerable.Range(1, 200).Select(i => (i % 20 == 0 ? "EXACT-" : i % 2 == 0 ? "NEAR-" : "GONE-") + i)];

        string reply = await Tools().BulkLookupArticles(asked);

        Assert.Contains("200 queried — 10 exact, 90 ambiguous/partial, 100 unmatched.", reply);
        Assert.Contains("Unmatched: " + string.Join(", ", asked.Where(a => a.StartsWith("GONE"))), reply);
        Assert.DoesNotContain("Not searched", reply);
        Assert.Equal(200, _api.BulkRequests[0].Count);
        Assert.All(_api.BulkRequests.Skip(1), again => Assert.InRange(again.Count, 1, 15));
        // the first 15 inexact ones were looked for at once; each of the others is asked for once more, no oftener
        Assert.Equal(asked.Where(a => !a.StartsWith("EXACT")).Skip(15), _api.BulkRequests.Skip(1).SelectMany(r => r));
    }

    [Fact]
    public async Task BulkLookupNamesWhatItCouldNotLookFor()
    {
        int requests = 0;
        _api.BulkLookupFor = articles => ++requests < 3
            ? SiteLookup(articles, "not_found")
            : throw new ToolsHttpException(429, """{"status":429,"message":"too many concurrent bulk lookups"}""");
        string[] asked = [.. Enumerable.Range(1, 40).Select(i => i is 1 or 35 ? $"NEAR-{i}" : $"GONE-{i}")];

        string reply = await Tools().BulkLookupArticles(asked);

        Assert.Contains("40 queried — 0 exact, 1 ambiguous/partial, 29 unmatched, 10 not searched.", reply);
        Assert.Contains("Unmatched: " + string.Join(", ", asked[1..30]), reply);
        Assert.Contains("Not searched: " + string.Join(", ", asked[30..]) + " - the catalogue is busy with other requests right now. Call bulk_lookup_articles again with these only.", reply);
    }

    /** Commas part the names in that list, and one name given back alone is read as a list too: a comma of its own needs quotes. */
    [Theory]
    [InlineData(new[] { "300.45.119,0" }, "\"300.45.119,0\"", ", and keep the quotes")]
    [InlineData(new[] { "122306 4,65", "R390-020", "DRILL 3/8\", 4,5" }, "\"122306 4,65\", R390-020, \"DRILL 3/8\"\", 4,5\"", ", and keep the quotes")]
    [InlineData(new[] { "R390-020", "R390-021" }, "R390-020, R390-021", "")]
    public async Task WhatWasNotSearchedCanBeAskedForAgainAsTheReplyNamesIt(string[] open, string named, string keep)
    {
        int requests = 0;
        _api.BulkLookupFor = articles => ++requests == 2 ? throw new ToolsHttpException(429, "") : SiteLookup(articles, "not_searched");

        string reply = await Tools().BulkLookupArticles([.. Enumerable.Range(1, 15).Select(i => $"GONE-{i}"), .. open]);

        Assert.EndsWith($"Not searched: {named} - the catalogue is busy with other requests right now. Call bulk_lookup_articles again with these only{keep}.", reply);
        await Tools().BulkLookupArticles([named]);
        Assert.Equal(open, _api.LastBulkArticles);
    }

    /** The site's answer to the list it was last asked for. */
    private static HttpResponseMessage LookedUp(StubHandler stub)
    {
        var asked = JsonNode.Parse(stub.Requests[^1].Body!)!["articles"]!.AsArray().Select(a => (string)a!).ToList();
        return new HttpResponseMessage { Content = new StringContent(SiteLookup(asked, "not_searched").ToJsonString()) };
    }

    /** One answer that was a page, half of an answer or none used to cost all that was found before it. */
    [Theory]
    [InlineData("<html><body>Back soon</body></html>")]
    [InlineData("""{"results":[{"query":""")]
    [InlineData("")]
    [InlineData("null")]
    public async Task BulkLookupKeepsWhatItFoundWhereAnAnswerCannotBeRead(string sent)
    {
        var stub = new StubHandler();
        stub.OnReply("POST", "/api/components/bulk-lookup", () =>
            stub.Requests.Count == 1 ? LookedUp(stub) : new HttpResponseMessage { Content = new StringContent(sent) });
        string[] asked = [.. Enumerable.Range(1, 40).Select(i => i < 4 ? $"EXACT-{i}" : $"GONE-{i}")];

        string reply = await new AdvancedTools(StubHandler.Api(stub), new FakeTokens()).BulkLookupArticles(asked);

        Assert.Contains("40 queried — 3 exact, 0 ambiguous/partial, 15 unmatched, 22 not searched.", reply);
        Assert.All(asked[..3], article => Assert.Contains($"  - {article} -> {article}-A [id {G(article)}]", reply));
        Assert.Contains("Not searched: " + string.Join(", ", asked[18..])
            + " - tools.encycam.com sent an answer that cannot be read. Call bulk_lookup_articles again with these only.", reply);
        Assert.Equal(2, stub.Requests.Count);
    }

    /** While the site is released the web server answers in its place, with a page for a browser. */
    [Fact]
    public async Task BulkLookupSaysWhatTheSiteAnsweredAndNotItsPage()
    {
        int requests = 0;
        _api.BulkLookupFor = articles => ++requests == 1 ? SiteLookup(articles, "not_searched")
            : throw new ToolsHttpException(502, "<html>\r\n<head><title>502 Bad Gateway</title></head>\r\n<body>nginx</body>\r\n</html>\r\n");

        string reply = await Tools().BulkLookupArticles([.. Enumerable.Range(1, 16).Select(i => $"GONE-{i}")]);

        Assert.EndsWith("Not searched: GONE-16 - tools.encycam.com answered 502. Call bulk_lookup_articles again with these only.", reply);
    }

    /** The site runs two of these searches at a time. An agent that asks for the analogs of ten parts at once has only to ask again, and is told so. */
    [Fact]
    public async Task ACatalogueThatStaysBusyIsNamedInPlainWords()
    {
        string id = G("busy-analogs");
        var clock = new QuickClock();
        var stub = new StubHandler().On("GET", $"/api/components/{id}/analogs", System.Net.HttpStatusCode.TooManyRequests,
            """{"timestamp":"2026-12-23T09:00:00Z","status":429,"error":"Too Many Requests","message":"too many concurrent analog searches"}""");
        var api = new ToolsApi(new HttpClient(stub), "https://tools.test/api") { Clock = clock };

        Assert.Equal("ERROR: the catalogue is busy with other requests right now - ask again in a minute",
            await new AdvancedTools(api, new FakeTokens()).FindComponentAnalogs(id));
        Assert.Equal(4, stub.Requests.Count);
        Assert.Equal(TimeSpan.FromSeconds(15), clock.Waits.Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait));
    }

    /** Some clients give up after 60 seconds, and fourteen requests one after another outlast that. Then they had nothing, not even what was found. */
    [Fact]
    public async Task BulkLookupStopsBeforeAClientGivesUpAndNamesTheRest()
    {
        var clock = new QuickClock();
        _api.BulkLookupFor = articles =>
        {
            clock.Now += TimeSpan.FromSeconds(10);
            return SiteLookup(articles, "not_searched");
        };
        string[] asked = [.. Enumerable.Range(1, 200).Select(i => $"GONE-{i}")];

        string reply = await new AdvancedTools(_api, new FakeTokens()) { Clock = clock }.BulkLookupArticles(asked);

        // of 10 seconds each, the fifth request is the last to begin within 45
        Assert.Equal(5, _api.BulkRequests.Count);
        Assert.Contains("200 queried — 0 exact, 0 ambiguous/partial, 75 unmatched, 125 not searched.", reply);
        Assert.Contains("Unmatched: " + string.Join(", ", asked[..75]) + Environment.NewLine, reply);
        Assert.EndsWith("Not searched: " + string.Join(", ", asked[75..]) + " - one call looks for 45 seconds at most. Call bulk_lookup_articles again with these only.", reply);
    }

    /** Nor is a request waited for that is still under way when the time is up. */
    [Fact]
    public async Task BulkLookupLeavesARequestThatOutlastsItsTime()
    {
        var clock = new QuickClock();
        _api.BulkLookupFor = articles =>
        {
            clock.Now += TimeSpan.FromSeconds(10);
            return SiteLookup(articles, "not_searched");
        };
        _api.BulkLookupWaits = () => _api.BulkRequests.Count < 3 ? Task.CompletedTask : new TaskCompletionSource().Task;
        string[] asked = [.. Enumerable.Range(1, 40).Select(i => $"GONE-{i}")];

        string reply = await new AdvancedTools(_api, new FakeTokens()) { Clock = clock }.BulkLookupArticles(asked)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([TimeSpan.FromSeconds(25)], clock.Waits); // 45 less the two requests before it
        Assert.Contains("30 unmatched, 10 not searched.", reply);
        Assert.EndsWith("Not searched: " + string.Join(", ", asked[30..]) + " - one call looks for 45 seconds at most. Call bulk_lookup_articles again with these only.", reply);
    }

    /** The first request had no such limit, and the same list would end the same way. */
    [Theory]
    [InlineData(200, "all 200 articles are still open. Call bulk_lookup_articles again with fewer of them at a time.")]
    [InlineData(1, "the article is still open. Call bulk_lookup_articles again in a minute.")]
    public async Task BulkLookupSaysThatThereWasNoAnswerInTime(int articles, string open)
    {
        var clock = new QuickClock();
        _api.BulkLookupWaits = () => new TaskCompletionSource().Task;

        string reply = await new AdvancedTools(_api, new FakeTokens()) { Clock = clock }
            .BulkLookupArticles([.. Enumerable.Range(1, articles).Select(i => $"GONE-{i}")]).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([TimeSpan.FromSeconds(45)], clock.Waits);
        Assert.Single(_api.BulkRequests);
        Assert.Equal("ERROR: no answer within 45 seconds: " + open, reply);
    }

    /** The sign-in is renewed first, which can take 20 seconds. The client waits for that as well. */
    [Fact]
    public async Task BulkLookupCountsTheTimeOfTheSignInToo()
    {
        var clock = new QuickClock();
        _api.BulkLookupWaits = () => new TaskCompletionSource().Task;
        await new AdvancedTools(_api, new FakeTokens(asked: () => clock.Now += TimeSpan.FromSeconds(20))) { Clock = clock }
            .BulkLookupArticles(["R390"]).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([TimeSpan.FromSeconds(25)], clock.Waits);
    }

    /** Fewer articles would not have helped: none of them was asked for. */
    [Fact]
    public async Task BulkLookupSaysThatTheSignInTookItsTime()
    {
        var clock = new QuickClock();
        string reply = await new AdvancedTools(_api, new FakeTokens(asked: () => clock.Now += TimeSpan.FromSeconds(45))) { Clock = clock }
            .BulkLookupArticles(["R390", "2P340"]);
        Assert.Equal("ERROR: the sign-in alone took the 45 seconds that one call has, so nothing was looked for. Call bulk_lookup_articles again.", reply);
        Assert.Empty(_api.BulkRequests);
    }

    /** The agent asks again after the reply, and two at a time is all the site takes: the wait for a busy site ends with the call, and so does a request. */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkLookupLeavesNoRequestBehind(bool cancelled)
    {
        var clock = new StandingClock();
        var busy = new StubHandler().OnReply("POST", "/api/components/bulk-lookup", () =>
        {
            var refusal = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            refusal.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
            return refusal;
        });
        var silent = new StubHandler { Silent = true };
        foreach (var site in new[] { busy, silent })
        {
            using var client = new CancellationTokenSource();
            var api = new ToolsApi(new HttpClient(site), "https://tools.test/api") { Clock = clock };
            // of the 45 seconds the sign-in leaves 5, half of what a busy site asks for
            var reply = new AdvancedTools(api, new FakeTokens(asked: () => clock.Pass(40))) { Clock = clock }.BulkLookupArticles(["R390"], client.Token);
            await clock.Waiting(site == busy ? 2 : 1);
            Assert.False(site.Requests.Single().GivenUp.IsCancellationRequested);

            if (cancelled) await client.CancelAsync();
            else clock.Pass(5);

            Assert.StartsWith(cancelled ? "ERROR: tools.encycam.com did not answer" : "ERROR: no answer within 45 seconds", await reply.WaitAsync(TimeSpan.FromSeconds(10)));
            await clock.Waiting(0);
            if (site == silent) Assert.True(site.Requests.Single().GivenUp.IsCancellationRequested);
            Assert.Single(site.Requests);
        }
    }

    /** What is asked for after the first request ends in the same way. */
    [Fact]
    public async Task BulkLookupLeavesNoneOfItsLaterRequestsBehindEither()
    {
        var clock = new StandingClock();
        var stub = new StubHandler();
        stub.OnReply("POST", "/api/components/bulk-lookup", () => stub.Requests.Count == 1 ? LookedUp(stub) : new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests));
        var api = new ToolsApi(new HttpClient(stub), "https://tools.test/api") { Clock = clock };
        var reply = new AdvancedTools(api, new FakeTokens(asked: () => clock.Pass(42))) { Clock = clock }
            .BulkLookupArticles([.. Enumerable.Range(1, 16).Select(i => $"GONE-{i}")]);
        await clock.Waiting(2);

        clock.Pass(3);

        Assert.EndsWith("Not searched: GONE-16 - one call looks for 45 seconds at most. Call bulk_lookup_articles again with these only.", await reply.WaitAsync(TimeSpan.FromSeconds(10)));
        await clock.Waiting(0);
        Assert.Equal(2, stub.Requests.Count);
    }

    /** One "too many" in the middle used to end the search: the client waits it out, and the list is looked for to its end. */
    [Fact]
    public async Task BulkLookupGoesOnWhereTheSiteWasBusyForAMoment()
    {
        var clock = new QuickClock();
        var stub = new StubHandler();
        stub.OnReply("POST", "/api/components/bulk-lookup", () =>
            stub.Requests.Count == 2 ? new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests) : LookedUp(stub));
        var api = new ToolsApi(new HttpClient(stub), "https://tools.test/api") { Clock = clock };

        string reply = await new AdvancedTools(api, new FakeTokens())
            .BulkLookupArticles([.. Enumerable.Range(1, 40).Select(i => $"GONE-{i}")]);

        Assert.Contains("40 unmatched.", reply);
        Assert.DoesNotContain("Not searched", reply);
        Assert.Equal(4, stub.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(5)], clock.Waits);
    }

    /** The site lists 5 candidates an article at most, and does not say how many there are. */
    [Fact]
    public async Task BulkLookupSaysThatFiveCandidatesAreTheFirstFive()
    {
        static string Candidates(string prefix, int count) =>
            string.Join(",", Enumerable.Range(1, count).Select(i => $$"""{"id":"{{G(prefix + i)}}","name":"{{prefix}}-{{i}}"}"""));
        _api.BulkLookupAnswer = JsonNode.Parse($$"""
            {"results":[
                {"query":"R390","status":"partial","candidates":[{{Candidates("five", 5)}}]},
                {"query":"2P340","status":"ambiguous","candidates":[{{Candidates("four", 4)}}]}
            ]}
            """)!.AsObject();

        string reply = await Tools().BulkLookupArticles(["R390", "2P340"]);

        Assert.Contains("R390 (first 5 candidates): ", reply);
        Assert.Contains("2P340 (4 candidates): ", reply);
        Assert.Contains("find_components", reply);
    }
}
