using System.ComponentModel;
using System.Reflection;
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
    private static JsonObject SiteLookup(IReadOnlyList<string> articles, string beyondTheBudget, params string[] catalogue)
    {
        int inexact = 0;
        var results = new JsonArray();
        foreach (string article in articles)
        {
            string status = article.StartsWith("EXACT", StringComparison.Ordinal) || catalogue.Contains(article) ? "exact"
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
        Assert.Equal(open, _api.LastBulkArticles!.Take(open.Length)); // and the whole string after them, where it has no quotes
    }

    private void Catalogue(params string[] articles) => _api.BulkLookupFor = asked => SiteLookup(asked, "not_searched", articles);

    private const string TakenApart = "The commas were read as separators: an article with a comma of its own goes in double quotes.";
    private const string TakenForDecimal = "Here a comma between two digits was read as a decimal one: leave quantities out, and send each article as an entry of its own.";

    /**
     * "50-1160-10,5" is a reamer of 10.5 mm and "50-1160-10" one of 10 mm. Read as a list, the first named the second, with
     * its id for the library.
     */
    [Theory]
    [InlineData("50-1160-10,5", "50-1160-10")]
    [InlineData("300.45.119,0", "300.45.119")]
    [InlineData("122306 4,65", "122306 4")]
    [InlineData("321 M 3,5 19", "321 M 3")]
    [InlineData("Heavy Duty Shrink Chuck, DIN ISO 7388-1, SK50 · 50.440.16.6", "DIN ISO 7388-1")]
    public async Task AnArticleWithCommasIsFoundWithoutQuotes(string article, string part)
    {
        Catalogue(article, part);

        string reply = await Tools().BulkLookupArticles([article]);

        Assert.Contains("1 queried — 1 exact, 0 ambiguous/partial, 0 unmatched.", reply);
        Assert.EndsWith($"(ready for add_to_library): {G(article)}", reply);
        Assert.DoesNotContain(G(part), reply);
        Assert.DoesNotContain("quotes", reply);
        Assert.Single(_api.BulkRequests);
    }

    /** Where several makers have an article of the name, the site calls it ambiguous. It knows it all the same. */
    [Fact]
    public async Task AnArticleOfSeveralMakersIsNotTakenApartEither()
    {
        _api.BulkLookupFor = asked =>
        {
            var answer = SiteLookup(asked, "not_searched", "50-1160-10,5", "50-1160-10");
            var row = answer["results"]!.AsArray().Single(r => (string)r!["query"]! == "50-1160-10,5")!;
            row["status"] = "ambiguous";
            row["candidates"]!.AsArray().Add(new JsonObject { ["id"] = G("other maker"), ["name"] = "50-1160-10,5" });
            return answer;
        };

        string reply = await Tools().BulkLookupArticles(["50-1160-10,5"]);

        Assert.Contains("1 queried — 0 exact, 1 ambiguous/partial, 0 unmatched.", reply);
        Assert.Contains("50-1160-10,5 (2 candidates)", reply);
        Assert.DoesNotContain("quotes", reply);
    }

    /** The text of some of these looks like one article with a decimal comma. The site has none of that name, and has both parts. */
    [Theory]
    [InlineData("50 16 754", "50 16 754 S", ",")]
    [InlineData("390.272-50 80 027", "390.58-50 80 040", ",")]
    [InlineData("300 CM 3", "300 CM 4", ",")]
    [InlineData("02 66 820 R20", "02 66 835 R08", ",")]
    [InlineData("DIN208050EM50X100", "50 D.RING SEMC", ",")]
    [InlineData("122306 4", "1186-21 HBF", ",")]
    [InlineData("12212", "12213", ",")]
    [InlineData("CNMG 120408", "DNMG 150608", ", ")]
    public async Task AStringThatIsNoArticleIsReadAsAList(string first, string second, string comma)
    {
        Catalogue(first, second);

        string reply = await Tools().BulkLookupArticles([first + comma + second]);

        Assert.Contains("2 queried — 2 exact, 0 ambiguous/partial, 0 unmatched.", reply);
        Assert.Contains(TakenApart, reply);
        Assert.DoesNotContain("only the part", reply);
        Assert.EndsWith($"(ready for add_to_library): {G(first)}, {G(second)}", reply);
        Assert.Single(_api.BulkRequests);
    }

    /** One part that the site has is enough to know the string for a list. */
    [Theory]
    [InlineData("50 16 754,50 16 999 S", "50 16 754", "50 16 999 S")]
    [InlineData("50 16 999,50 16 754 S", "50 16 754 S", "50 16 999")]
    [InlineData("300 CM 3,300 CM 99", "300 CM 3", "300 CM 99")]
    [InlineData("500 CM 11,5 1,5 50,500 CM 12", "500 CM 11,5 1,5 50", "500 CM 12")]
    [InlineData("1186 CM 4,1186 CM 5", "1186 CM 4", "1186 CM 5")]
    [InlineData("122306 4,50.440.16.6", "122306 4", "50.440.16.6")]
    public async Task AnUnknownArticleInAListDoesNotHideTheKnownOne(string list, string known, string unknown)
    {
        Catalogue(known);

        string reply = await Tools().BulkLookupArticles([list]);

        Assert.Contains("2 queried — 1 exact, 0 ambiguous/partial, 1 unmatched.", reply);
        Assert.Contains($"  - {known} -> ", reply);
        Assert.Contains($"Unmatched: {unknown}", reply);
        Assert.Contains(TakenApart, reply);
    }

    /** "122306 4" is a drill of 4 mm. Who asks for one of 4.66 mm is not to get it, and no article is a bare "66". */
    [Theory]
    [InlineData("122306 4,66")]
    [InlineData("122306 4,66 mm")]
    [InlineData("122306 4,66x100")]
    [InlineData("122306 4,7625")]
    public async Task ASizeThatTheSiteDoesNotHaveIsNotCutToAnother(string article)
    {
        Catalogue("122306 4");

        string reply = await Tools().BulkLookupArticles([article]);

        Assert.Contains("1 queried — 0 exact, 0 ambiguous/partial, 1 unmatched.", reply);
        Assert.Contains($"Unmatched: \"{article}\"", reply);
        Assert.DoesNotContain("quotes", reply);
    }

    /** Nor is a size cut off by what follows it, whether the site has that size or not. */
    [Theory]
    [InlineData("122306 4,65 HOLEX")]
    [InlineData("122306 4,65\t5")]
    [InlineData("122306 4,65 5 pcs")]
    [InlineData("122306 4,65 H7")]
    [InlineData("122306 4,65 (2x)")]
    [InlineData("122306 4,65(2x)")]
    [InlineData("122306 4,65 - 5 pcs")]
    [InlineData("122306 4,65 5 pcs a 12,50 EUR")]
    [InlineData("122306 4,65\t5\t12,50\t62,50")]
    [InlineData("122306 4,65: 5 pcs")]
    [InlineData("122306 4,65-5 pcs")]
    [InlineData("122306 4,65/5 pcs")]
    [InlineData("122306 4,65=5")]
    [InlineData("122306 4,65*5")]
    [InlineData("122306 4,65. 5 pcs")]
    [InlineData("122306 4,65[5]")]
    [InlineData("122306 4,65H7 5 pcs")]
    [InlineData("122306 4,65 VHM drill 5 pcs 12,50 10,00 56,25 EUR")]
    [InlineData("122306 4,65: 5 pcs 12,50 10,00 11,25 56,25 EUR")]
    [InlineData("122306 4,66: 5 pcs")]
    [InlineData("122306 4,66 HOLEX")]
    [InlineData("122306 4,66mm 5 pcs")]
    [InlineData("122306 4,66x100 5 pcs")]
    [InlineData("122306 4,762 HOLEX")]
    [InlineData("122306 4,762\t5")]
    [InlineData("122306 4,762 5 pcs")]
    [InlineData("122306 4,762: 5 pcs")]
    [InlineData("122306 4,7625 HOLEX")]
    [InlineData("122306 4,7625 5 pcs")]
    [InlineData("122306 4,7625: 5 pcs")]
    [InlineData("122306 125,5 HOLEX")]
    [InlineData("122306 125,4125 HOLEX")]
    [InlineData("270310 6,2/1x2,5 H7")]
    public async Task AWordOrAQuantityBehindASizeDoesNotCutItOff(string line)
    {
        Catalogue("122306 4", "122306 4,65", "122306 125", "270310 6", "270310 6,2/1x2");

        string reply = await Tools().BulkLookupArticles([line]);

        Assert.Contains("1 queried — 0 exact, 0 ambiguous/partial, 1 unmatched.", reply);
        Assert.Contains($"Unmatched: \"{line}\"", reply);
        Assert.DoesNotContain("quotes", reply);
    }

    /** The same between others, and in an array of lines from a table. */
    [Theory]
    [InlineData("122306 4,65 5 pcs", "122306 4,65 5 pcs,122306 5")]
    [InlineData("122306 4,762 HOLEX", "122306 4,762 HOLEX,122306 5")]
    [InlineData("122306 4,65\t5", "122306 4,65\t5\n122306 5")]
    [InlineData("122306 4,65\t5", "122306 4,65\t5", "122306 5")]
    public async Task ASizeWithAQuantityStaysWholeInAListToo(string line, params string[] articles)
    {
        Catalogue("122306 4", "122306 4,65", "122306 5");

        string reply = await Tools().BulkLookupArticles(articles);

        Assert.Contains("2 queried — 1 exact, 0 ambiguous/partial, 1 unmatched.", reply);
        Assert.Contains($"Unmatched: \"{line}\"", reply);
        Assert.EndsWith($"(ready for add_to_library): {G("122306 5")}", reply);
    }

    /** A line with its description and prices can be longer than any article. It is not cut at its sizes either, and the site gets no name of that length. */
    [Fact]
    public async Task ASizeInALineLongerThanAnArticleIsNotCutOffEither()
    {
        const string line = "122306 4,65 solid carbide drill with internal coolant supply for steel and stainless steel 5 pcs at 12,50 EUR less 10,00 percent";
        Assert.True(line.Length > 120);
        Catalogue("122306 4", "122306 4,65", "122306 5");

        string reply = await Tools().BulkLookupArticles([line + "\n122306 5"]);

        Assert.Contains("2 queried — 1 exact, 0 ambiguous/partial, 0 unmatched, 1 not searched.", reply);
        Assert.Contains($"{TooLong}\"{line}\". Send the article number of each on its own.", reply);
        Assert.EndsWith($"(ready for add_to_library): {G("122306 5")}", reply);
        Assert.All(_api.BulkRequests.SelectMany(request => request), name => Assert.InRange(name.Length, 1, 120));
    }

    /** The commas of this list look like those of sizes, R10,4. As one name it would be too long, but the site knows every article in it. */
    [Fact]
    public async Task ALongListWithCommasLikeThoseOfSizesIsFound()
    {
        string[] articles = [.. Enumerable.Range(10, 40).Select(i => $"4TFR0{i}-200-R10")];
        Catalogue(articles);

        string reply = await Tools().BulkLookupArticles([string.Join(",", articles)]);

        Assert.Contains("40 queried — 40 exact, 0 ambiguous/partial, 0 unmatched.", reply);
        Assert.EndsWith("(ready for add_to_library): " + string.Join(", ", articles.Select(G)), reply);
    }

    /**
     * Behind a dash or a slash the text does not show a size: 5 can be a quantity of 50-1160-10 as well. But the site has 50-1160-10,5.
     * So it is asked for the name up to the end of the number too.
     */
    [Theory]
    [InlineData("50-1160-10", "50-1160-10,5", " HOLEX")]
    [InlineData("206333 4/1", "206333 4/1,0", "\t5")]
    [InlineData("300.45.119", "300.45.119,0", ": 5 pcs")]
    [InlineData("43-1000-38-3", "43-1000-38-3,175", " 5 pcs")]
    [InlineData("270310 6,2/1", "270310 6,2/1,5", " 5 pcs")]
    [InlineData("50-1160-10", "50-1160-10,5", " pcs")]
    public async Task ASizeBehindADashIsKnownByTheArticleThatTheSiteHas(string part, string article, string behind)
    {
        Catalogue(part, article);

        string reply = await Tools().BulkLookupArticles([article + behind]);

        Assert.Contains("1 queried — 0 exact, 0 ambiguous/partial, 1 unmatched.", reply);
        Assert.Contains($"Unmatched: \"{article}{behind}\"", reply);
        Assert.Contains(article, _api.BulkRequests.Single());
    }

    /** Each name that the site is asked for in vain costs it a search. So not 122306 4,122306 as well: no article ends in a size with so many digits. */
    [Fact]
    public async Task OfTwoCodesOnlyTheWholeStringIsAskedForInVain()
    {
        Catalogue("122306 4", "122306 5");

        await Tools().BulkLookupArticles(["122306 4,122306 5"]);

        Assert.Equal(["122306 4", "122306 5", "122306 4,122306 5"], _api.BulkRequests.Single());
    }

    /** In a list such a line is put together only when the site has answered. It is looked for then, and not left out of the reply. */
    [Theory]
    [InlineData("50-1160-10,5 HOLEX", "50-1160-10", "50-1160-10,5")]
    [InlineData("40-2001-12-3,5-HB", "40-2001-12-3", "40-2001-12-3,5", "40-2001-12-3,5-HB")]
    public async Task AnArticleThatTheSiteHelpedToReadIsLookedForToo(string article, params string[] catalogue)
    {
        Catalogue([.. catalogue, "CNMG 120408"]);

        string reply = await Tools().BulkLookupArticles([article + ",CNMG 120408"]);

        bool has = catalogue.Contains(article);
        Assert.Contains($"2 queried — {(has ? 2 : 1)} exact, 0 ambiguous/partial, {(has ? 0 : 1)} unmatched.", reply);
        Assert.Contains(has ? $"  - {article} -> " : $"Unmatched: \"{article}\"", reply);
        Assert.DoesNotContain(G(catalogue[0]), reply);
        Assert.Equal([article], _api.BulkRequests.Skip(1).Single());
    }

    /** Where the site does not have the size, the article before the comma still counts. Its line looked like that of any other match. */
    [Theory]
    [InlineData("50-1160-10,7 HOLEX", "50-1160-10", "50-1160-10,7 HOLEX")]
    [InlineData("50-1160-10,7 HOLEX 12,50 EUR", "50-1160-10", "50-1160-10,7 HOLEX 12,50 EUR")]
    [InlineData("50-1160-10,7", "50-1160-10", "50-1160-10,7")]
    [InlineData("206333 4/1,5\t5", "206333 4/1", "206333 4/1,5\t5")]
    [InlineData("50-1160-10,3188 HOLEX", "50-1160-10", "50-1160-10,3188 HOLEX")]
    [InlineData("122306 3,96875 HOLEX", "122306 3", "122306 3,96875 HOLEX")]
    [InlineData("50 16 754,50 16 999 S", "50 16 754", "50 16 754,50 16 999 S")]
    [InlineData("CNMG 120408, 50-1160-10,7 HOLEX, R390-020", "50-1160-10", "50-1160-10,7 HOLEX")]
    [InlineData("122306 4,65.5 pcs", "122306 4", "122306 4,65.5 pcs")]
    [InlineData("122306 4,65.00 EUR", "122306 4", "122306 4,65.00 EUR")]
    public async Task AMatchNamesTheTextThatItWasCutOff(string text, string article, string whole)
    {
        Catalogue(article, "CNMG 120408", "R390-020");

        string reply = await Tools().BulkLookupArticles([text]);

        Assert.Contains($"  - {article} -> {article}-A [id {G(article)}] (only the part before a comma of \"{whole}\")" + Environment.NewLine, reply);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(reply, "only the part"));
        Assert.Contains(TakenApart, reply);
    }

    /**
     * No size has four digits before its comma or a second comma, and a code with points is none. Behind a dash the text
     * shows no size at all. So here the comma can only part two.
     */
    [Theory]
    [InlineData("R390-1020,5 pcs", "R390-1020")]
    [InlineData("50-1160-10,12.50 EUR", "50-1160-10")]
    [InlineData("50-1160-10,5,5 pcs", "50-1160-10,5")]
    [InlineData("122306 4,50.440.16.6", "122306 4")]
    public async Task WhereTheCommaCannotBeADecimalOneTheMatchIsNotInDoubt(string text, string article)
    {
        Catalogue("50-1160-10", article);

        string reply = await Tools().BulkLookupArticles([text]);

        Assert.Contains($"  - {article} -> {article}-A [id {G(article)}]" + Environment.NewLine, reply);
    }

    [Fact]
    public async Task AMatchThatWasCutOffSeveralTextsNamesThemAll()
    {
        Catalogue("50-1160-10");

        string reply = await Tools().BulkLookupArticles(["50-1160-10,7 HOLEX\n50-1160-10,9 HOLEX\n50-1160-10,7 HOLEX"]);

        Assert.Contains("(only the part before a comma of \"50-1160-10,7 HOLEX\" and \"50-1160-10,9 HOLEX\")", reply);
    }

    /**
     * The last line is what gets added. With the id of a match that was cut off a longer text in it, a 10 mm reamer went
     * to the shelf for a 10.5 mm one.
     */
    [Fact]
    public async Task AMatchInDoubtIsNotReadyForTheLibrary()
    {
        Catalogue("50-1160-10", "206333 4/1", "CNMG 120408");

        string reply = await Tools().BulkLookupArticles(["50-1160-10,7 HOLEX, CNMG 120408"]);

        Assert.Contains($"  - 50-1160-10 -> 50-1160-10-A [id {G("50-1160-10")}] (only the part before a comma of ", reply);
        Assert.EndsWith($"Exact component IDs (ready for add_to_library): {G("CNMG 120408")}. 1 exact match is left out of what "
                        + "is ready for add_to_library: its line tells why.", reply);

        reply = await Tools().BulkLookupArticles(["50-1160-10,7 HOLEX\n206333 4/1,5\t5"]);

        Assert.DoesNotContain("Exact component IDs", reply);
        Assert.EndsWith(Environment.NewLine + "2 exact matches are left out of what is ready for add_to_library: their lines "
                        + "tell why.", reply);
    }

    /** A tab counts before a size, so the price at the end of a long row is no cut: the call was refused for that row. */
    [Fact]
    public async Task ALongRowOfATableWithAPriceDoesNotRefuseTheCall()
    {
        Catalogue("122306 5");
        string row = "123456\t" + new string('a', 110) + "\t12,50";

        string reply = await Tools().BulkLookupArticles(["122306 5\n" + row]);

        Assert.Contains("2 queried — 1 exact, 0 ambiguous/partial, 0 unmatched, 1 not searched.", reply);
        Assert.Contains("  - 122306 5 -> ", reply);
        Assert.Contains($"{TooLong}\"{row}\". Send the article number of each on its own." + Environment.NewLine, reply);
        Assert.DoesNotContain("Unmatched", reply);
    }

    private const string TooLong = "Not searched, longer than an article number can be (120 characters): ";

    /** Joined with commas, entries that have their own ran into one another. */
    [Fact]
    public async Task UnmatchedEntriesWithACommaStandInQuotes()
    {
        Catalogue();

        string reply = await Tools().BulkLookupArticles(["122306 4,66", "DRILL 3/8\", 4,5", "GONE-1"]);

        Assert.Contains("Unmatched: \"122306 4,66\", \"DRILL 3/8\"\", 4,5\", GONE-1" + Environment.NewLine, reply);
    }

    [Fact]
    public async Task AMatchWithSeveralCandidatesNamesItToo()
    {
        _api.BulkLookupFor = asked =>
        {
            var answer = SiteLookup(asked, "not_searched", "50-1160-10");
            var row = answer["results"]!.AsArray().Single(r => (string)r!["query"]! == "50-1160-10")!;
            row["status"] = "ambiguous";
            row["candidates"]!.AsArray().Add(new JsonObject { ["id"] = G("other maker"), ["name"] = "50-1160-10" });
            return answer;
        };

        string reply = await Tools().BulkLookupArticles(["50-1160-10,7 HOLEX"]);

        Assert.Contains("  - 50-1160-10 (2 candidates, only the part before a comma of \"50-1160-10,7 HOLEX\"): 50-1160-10-A", reply);
    }

    /** "111000 1,10 pcs" can be ten of 111000 1, and is not found as that. The reply gave no reason, and by the tool's words such an article is not there. */
    [Theory]
    [InlineData("111000 1,10 pcs")]
    [InlineData("EX201,2 pcs")]
    [InlineData("122306 4,65 5 pcs")]
    [InlineData("02 66 820 R20,02 66 835 R99")]
    [InlineData("50 16 754,50 16 754 S", "111000 1")]
    public async Task TheReplySaysWhereACommaWasTakenForADecimalOne(params string[] articles)
    {
        Catalogue("111000 1", "EX201", "122306 4", "122306 4,65", "02 66 820 R20", "50 16 754", "50 16 754 S");

        string reply = await Tools().BulkLookupArticles(articles);

        Assert.Contains($"Unmatched: \"{articles[0]}\"{Environment.NewLine}{TakenForDecimal}", reply);
    }

    [Theory]
    [InlineData("R390-020, 5 pcs")]
    [InlineData("Shrink Chuck, SK50", "R390-020")]
    [InlineData("50-1160-10,5")]
    public async Task WhereNoCommaWasTakenForOneTheReplySaysNothingOfIt(params string[] articles)
    {
        Catalogue("R390-020", "50-1160-10,5");
        Assert.DoesNotContain("decimal", await Tools().BulkLookupArticles(articles));
    }

    /** Only a single string is tried as a list. The description used to promise it for every one, and both articles then passed for missing. */
    [Fact]
    public async Task InAnArrayOfSeveralEachEntryIsOneArticleAndTheDescriptionSaysSo()
    {
        Catalogue("50 16 754", "50 16 754 S", "CNMG 120408");

        string reply = await Tools().BulkLookupArticles(["50 16 754,50 16 754 S", "CNMG 120408"]);

        Assert.Contains("2 queried — 1 exact, 0 ambiguous/partial, 1 unmatched.", reply);
        Assert.Contains("Unmatched: \"50 16 754,50 16 754 S\"", reply);
        string described = typeof(AdvancedTools).GetMethod(nameof(AdvancedTools.BulkLookupArticles))!.GetParameters()[0]
            .GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("Send one article to an entry, and leave out quantities, prices and descriptions.", described);
        Assert.Contains("A single string with commas is looked up as one article first", described);
        Assert.EndsWith("In an array of several entries, each entry is one article.", described);
    }

    /** Between others, too, a comma belongs to the article that the site has with it. */
    [Theory]
    [InlineData("50-1160-10,5,CNMG 120408", "50-1160-10", "50-1160-10,5", "CNMG 120408")]
    [InlineData("50-1160-10,5,50 D.RING SEMC", "50-1160-10", "50-1160-10,5", "50 D.RING SEMC")]
    [InlineData("122306 4,65,201308 1,8", "122306 4", "122306 4,65", "201308 1,8")]
    [InlineData("520 M 18 1,5 25,520 M 20 1,5", "520 M 18 1", "520 M 18 1,5 25", "520 M 20 1,5")]
    [InlineData("\"A,B\", 50-1160-10,5", "50-1160-10", "A,B", "50-1160-10,5")]
    [InlineData("50-1160-10,5; 300.45.119,0", "50-1160-10", "50-1160-10,5", "300.45.119,0")]
    public async Task InAListTheLongestNameThatTheSiteHasCounts(string list, string part, string first, string second)
    {
        Catalogue(part, first, second);

        string reply = await Tools().BulkLookupArticles([list]);

        Assert.Contains("2 queried — 2 exact, 0 ambiguous/partial, 0 unmatched.", reply);
        Assert.EndsWith($"(ready for add_to_library): {G(first)}, {G(second)}", reply);
        Assert.Single(_api.BulkRequests);
    }

    /** What is asked for only to read the commas is no article of the list: it is not named, nor looked for a second time. */
    [Theory]
    [InlineData("not_searched")]
    [InlineData("not_found")]
    public async Task TheOtherReadingsOfAListAreNotReported(string beyondTheBudget)
    {
        _api.BulkLookupFor = asked => SiteLookup(asked, beyondTheBudget);
        string[] articles = [.. Enumerable.Range(1, 16).Select(i => $"G-{i}")];

        string reply = await Tools().BulkLookupArticles([string.Join(", ", articles)]);

        Assert.Contains("16 queried — 0 exact, 0 ambiguous/partial, 16 unmatched.", reply);
        Assert.Contains("Unmatched: " + string.Join(", ", articles), reply);
        // the 15 that a request looks for are articles of the list
        Assert.Equal(["G-16"], _api.BulkRequests.Skip(1).Single());
    }

    /** By the text every comma of these is a decimal one, and the whole one name: too long for the site, or with more commas than any article has. */
    [Theory]
    [InlineData("390.272-50 80 ", 10)]
    [InlineData("50 16 ", 5)]
    [InlineData("390 HOLDER WITH A LONG NAME OF ITS OWN ", 4)]
    public async Task ManySuchCommasInARowAreAList(string code, int count)
    {
        string[] articles = [.. Enumerable.Range(100, count).Select(i => code + i)];
        Catalogue(articles[2..]);

        string reply = await Tools().BulkLookupArticles([string.Join(",", articles)]);

        Assert.Contains($"{count} queried — {count - 2} exact, 0 ambiguous/partial, 2 unmatched.", reply);
        Assert.Contains($"Unmatched: {articles[0]}, {articles[1]}", reply);
    }

    /** The site cuts a name off at 120 characters, and what is left could be another article. */
    [Fact]
    public async Task ALongListIsNotSentAsOneName()
    {
        string[] articles = [.. Enumerable.Range(1, 40).Select(i => $"R390-{i}")];
        Catalogue(articles);

        string reply = await Tools().BulkLookupArticles([string.Join(",", articles)]);

        Assert.Contains("40 queried — 40 exact", reply);
        Assert.Equal(articles, _api.BulkRequests.Single());
    }

    /** A request takes 200 names. Where the readings are more, none is chosen before the site has answered for all. */
    [Fact]
    public async Task AListWithMoreReadingsThanARequestTakesIsReadByAllOfThem()
    {
        string[] articles = [.. Enumerable.Range(100, 100).Select(i => $"50-{i}-10,5")];
        Catalogue([.. articles, .. articles.Select(a => a[..^2])]);

        string reply = await Tools().BulkLookupArticles([string.Join(",", articles)]);

        Assert.Contains("100 queried — 100 exact, 0 ambiguous/partial, 0 unmatched.", reply);
        Assert.EndsWith("(ready for add_to_library): " + string.Join(", ", articles.Select(G)), reply);
        Assert.Equal([200, 1], _api.BulkRequests.Select(request => request.Count));
    }

    /** By their text these are 101 articles, and by what the site has 202. */
    [Fact]
    public async Task TheLimitCountsTheArticlesAsTheyWereRead()
    {
        string[] articles = [.. Enumerable.Range(100, 101).SelectMany(i => new[] { $"50 {i} 754", $"50 {i} S" })];
        Catalogue(articles);

        string reply = await Tools().BulkLookupArticles([string.Join(";", articles.Chunk(2).Select(pair => string.Join(",", pair)))]);

        Assert.StartsWith("ERROR: bulk_lookup_articles takes at most 200 articles per call", reply);
    }

    /** Each of these lines is one article with a quantity and prices, however many commas it has. */
    [Fact]
    public async Task TheCommasOfPricesDoNotCountAsArticles()
    {
        string[] lines = [.. Enumerable.Range(100, 60).Select(i => $"122{i} 4,65 5 pcs 12,50 10,00 56,25 EUR")];

        _api.BulkLookupFor = asked => SiteLookup(asked, "not_searched");
        string reply = await Tools().BulkLookupArticles([string.Join("\n", lines)]);

        Assert.Contains("60 queried — 0 exact, 0 ambiguous/partial, 60 unmatched.", reply);
        Assert.Contains("Unmatched: " + string.Join(", ", lines.Select(line => $"\"{line}\"")), reply);
    }

    /** The limit is for different articles. */
    [Fact]
    public async Task AnArticleThatStandsInAListManyTimesCountsOnce()
    {
        Catalogue("4TFR080-200-R10");

        string reply = await Tools().BulkLookupArticles([string.Join(",", Enumerable.Repeat("4TFR080-200-R10", 900))]);

        Assert.Contains("1 queried — 1 exact, 0 ambiguous/partial, 0 unmatched.", reply);
    }

    /** By its text this can be one name. But no article has more than four pieces, so there are more than 200 of them, and the site is not asked. */
    [Fact]
    public async Task AListOfFarTooManyIsRefusedAtOnce()
    {
        string reply = await Tools().BulkLookupArticles([string.Join(",", Enumerable.Range(100, 801).Select(i => $"4TFR{i}-200-R10"))]);

        Assert.StartsWith("ERROR: bulk_lookup_articles takes at most 200 articles per call", reply);
        Assert.Empty(_api.BulkRequests);
    }

    [Theory]
    [InlineData("12212", "12213")]
    [InlineData("12212;12213")]
    [InlineData("12212\n12213")]
    [InlineData("\"12212\",\"12213\"")]
    public async Task AListWithoutDoubtfulCommasNeedsNoWordAboutThem(params string[] list)
    {
        Catalogue("12212", "12213");
        string reply = await Tools().BulkLookupArticles(list);
        Assert.Contains("2 queried — 2 exact", reply);
        Assert.DoesNotContain("quotes", reply);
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

    /**
     * As the text shows them these are 200 articles, a full request: the whole line of the chuck, which can be one article
     * too, is left for a second one.
     */
    private const string Chuck = "Heavy Duty Shrink Chuck, DIN ISO 7388-1, SK50 · 50.440.16.6";
    private static readonly string[] MoreThanARequest = [.. Enumerable.Range(1, 197).Select(i => $"GONE-{i}"), Chuck];

    /**
     * A failure after the first request threw its answers away. What is found is kept now, and a match that a name not
     * asked about holds is no sure one.
     */
    [Theory]
    [InlineData(true, "the catalogue is busy with other requests right now")]
    [InlineData(false, "tools.encycam.com did not answer")]
    public async Task AFailureAfterTheFirstRequestKeepsWhatWasFound(bool busy, string why)
    {
        _api.BulkLookupFor = asked => asked.Contains(Chuck)
            ? throw (busy ? new ToolsHttpException(429, "") : new HttpRequestException("reset"))
            : SiteLookup(asked, "not_searched", "GONE-1", "DIN ISO 7388-1");

        string reply = await Tools().BulkLookupArticles([string.Join("\n", MoreThanARequest)]);

        Assert.Contains("200 queried — 2 exact, 0 ambiguous/partial, 198 unmatched.", reply);
        Assert.Contains($"  - DIN ISO 7388-1 -> DIN ISO 7388-1-A [id {G("DIN ISO 7388-1")}] "
                        + $"(may be only part of \"{Chuck}\", which was not looked for)" + Environment.NewLine, reply);
        Assert.Contains($"Not every way to read the commas was looked for - {why}. {AskInParts}" + Environment.NewLine, reply);
        Assert.EndsWith($"(ready for add_to_library): {G("GONE-1")}. 1 exact match is left out of what is ready for "
                        + "add_to_library: its line tells why.", reply);
    }

    /** The time can be up after the first request too, and what that one found is not thrown away either. */
    [Fact]
    public async Task ALaterRequestAfterTheTimeIsUpKeepsWhatWasFound()
    {
        var clock = new QuickClock();
        _api.BulkLookupFor = asked =>
        {
            clock.Now += TimeSpan.FromSeconds(50);
            return SiteLookup(asked, "not_searched", "GONE-1");
        };

        string reply = await new AdvancedTools(_api, new FakeTokens()) { Clock = clock }
            .BulkLookupArticles([string.Join("\n", MoreThanARequest)]);

        Assert.Single(_api.BulkRequests);
        Assert.Contains("200 queried — 1 exact, 0 ambiguous/partial, 15 unmatched, 184 not searched.", reply);
        Assert.Contains("Not searched: GONE-17, GONE-18, ", reply);
        // "these only" would send the pieces of the chuck's line, and never the line
        Assert.Contains("SK50 · 50.440.16.6 - one call looks for 45 seconds at most." + Environment.NewLine, reply);
        Assert.Contains($"Not every way to read the commas was looked for - one call looks for 45 seconds at most. {AskInParts}", reply);
        Assert.DoesNotContain("with these only", reply);
    }

    private const string AskInParts = "Call bulk_lookup_articles again with your list in smaller parts, as you wrote it.";

    /** A name that the request for the rest has since asked about is not unasked: with both halves found, neither is in doubt. */
    [Fact]
    public async Task WhatIsAskedForAgainAndFoundIsNotInDoubt()
    {
        string[] lines = [.. Enumerable.Range(1, 197).Select(i => $"A-{i}"), "50 16 754,50 16 754 S"];
        int requests = 0;
        _api.BulkLookupFor = asked => ++requests == 2 ? throw new HttpRequestException("reset")
            : SiteLookup(asked, "not_searched", [.. lines[..^1], "50 16 754", "50 16 754 S"]);

        string reply = await Tools().BulkLookupArticles([string.Join("\n", lines)]);

        Assert.Equal([200, 1, 1], _api.BulkRequests.Select(request => request.Count));
        Assert.Contains("199 queried — 199 exact, 0 ambiguous/partial, 0 unmatched.", reply);
        Assert.DoesNotContain("part of", reply);
        Assert.DoesNotContain("the part before", reply);
        Assert.DoesNotContain("Not every way", reply);
        Assert.EndsWith($"{G("50 16 754")}, {G("50 16 754 S")}", reply);
    }

    /** The line of two came out unmatched and the rest not searched, with no word of the ways to read it that were never asked. */
    [Fact]
    public async Task WhereNamesStayUnaskedTheReplySaysSoBesideWhatIsNotSearched()
    {
        string[] lines = ["50 16 754,50 16 754 S", .. Enumerable.Range(1, 199).Select(i => $"GONE-{i}")];
        int requests = 0;
        _api.BulkLookupFor = asked => ++requests == 1 ? SiteLookup(asked, "not_searched", "50 16 754", "50 16 754 S")
            : throw new ToolsHttpException(429, "");

        string reply = await Tools().BulkLookupArticles([string.Join("\n", lines)]);

        Assert.Contains("200 queried — 0 exact, 0 ambiguous/partial, 15 unmatched, 185 not searched.", reply);
        Assert.Contains("Unmatched: \"50 16 754,50 16 754 S\", GONE-1, ", reply);
        Assert.Contains($"Not every way to read the commas was looked for - the catalogue is busy with other requests right now. {AskInParts}", reply);
        Assert.DoesNotContain("with these only", reply);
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
