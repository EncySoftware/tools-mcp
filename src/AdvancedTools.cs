using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>
/// Cross-brand analogs, bulk article lookup for shop tool lists, and anonymized shop-proven cutting statistics.
/// </summary>
[McpServerToolType]
public partial class AdvancedTools(IToolsApi api, TokenProvider tokens)
{
    internal const int MaxBulkArticles = 200;
    /** Of the articles in one request the site looks for this many that are no exact match, and leaves the rest. */
    private const int MaxInexactPerRequest = 15;
    /** The most candidates the site lists for one article; it does not say how many there are. */
    private const int MaxCandidates = 5;
    private const string NotSearched = "not_searched";
    /** A line of the list that is longer than any article number: nothing of it was sent. */
    private const string TooLong = "too_long";
    private const int MaxArticleLength = 120;
    private static readonly string TooManyArticles = $"ERROR: bulk_lookup_articles takes at most {MaxBulkArticles} articles per call (got more than {MaxBulkArticles}); split into batches of {MaxBulkArticles}";
    internal const int MaxPage = 100;
    private const double MaxToleranceMm = 2;

    /**
     * How long a list is looked for, from the start of the call. The site takes 15 inexact articles a request, so 200 of
     * them are 14 requests in a row, and a client that gives up first gets nothing of what they found. Some do so after a minute.
     */
    private const int LookupSeconds = 45;
    private static readonly TimeSpan LookupLimit = TimeSpan.FromSeconds(LookupSeconds);
    private static readonly string TimeIsUp = $"one call looks for {LookupSeconds} seconds at most";

    /** What that limit runs on; a test's own clock takes no time. */
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    [McpServerTool(Name = "find_component_analogs", ReadOnly = true), Description(
        "Finds cross-brand (or same-brand) geometric and functional analogs for a catalogue component. " +
        "Returns the source tool, ranked candidates with matchScore%, maker, diameter/length, key differences, " +
        "and component IDs. Only pullable items can be added to a library.")]
    public Task<string> FindComponentAnalogs(
        [Description("The source component's id, from find_components")] string id,
        [Description("Allowed cutting diameter tolerance in mm (default 0.2, capped at 2)")] double diameterToleranceMm = 0.2,
        [Description("Only return analogs from a different maker (default true)")] bool differentMaker = true,
        [Description("Page index, 0 to 100")] int page = 0,
        [Description("Rows per page, 1 to 50 (default 20)")] int size = 20,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            if (!double.IsFinite(diameterToleranceMm) || diameterToleranceMm < 0)
                return "ERROR: diameterToleranceMm must be non-negative";
            if (page < 0 || page > MaxPage) return $"ERROR: page must be between 0 and {MaxPage}";
            int clampedSize = Math.Clamp(size, 1, SearchTools.MaxPageSize);
            double tolerance = Math.Min(diameterToleranceMm, MaxToleranceMm);

            var data = await api.GetComponentAnalogs(cid, tolerance, differentMaker, page, clampedSize, token, cancellationToken);
            if (data == null) return NoComponent(cid);

            // Older replies omit the paging fields. When supplied, the server's actual
            // page and page size determine both the displayed ranks and the next request.
            long current = Long(data, "page") ?? page;
            long pageSize = Long(data, "size") ?? clampedSize;
            if (current is < 0 or > MaxPage || pageSize is < 1 or > SearchTools.MaxPageSize)
                return "ERROR: invalid analog page or size in the catalogue response";

            var reply = new StringBuilder();
            var source = Obj(data, "source", "component");
            if (source != null)
                reply.AppendLine("Source: " + FormatComponentBrief(source, cid));
            else
                reply.AppendLine($"Source: [id {cid}]");

            if (tolerance != diameterToleranceMm)
                reply.AppendLine($"The catalogue limits diameterToleranceMm to {MaxToleranceMm} mm.");
            string toleranceText = tolerance.ToString(CultureInfo.InvariantCulture);
            var candidates = Arr(data, "candidates", "items", "analogs");
            long? total = Long(data, "total");
            // Of very many the site compares only the nearest, and pages through those. An older one does not say how many.
            long? compared = Long(data, "compared") is { } count && count < total ? count : null;
            long pages = (compared ?? total) is { } listed and > 0 ? 1 + (listed - 1) / pageSize : 0;
            bool hasMore = Flag(data, "hasMore") ?? (current + 1 < pages);

            if (candidates == null || candidates.Count == 0)
            {
                if (total is > 0 || (total == null && current > 0))
                {
                    reply.Append($"Page {current + 1} is empty. Repeat find_component_analogs with page=0.");
                    return reply.ToString();
                }
                reply.Append("No analogs found within ±")
                    .Append(toleranceText)
                    .Append(" mm")
                    .Append(differentMaker ? " from other makers" : "")
                    .Append('.');
                if (tolerance < MaxToleranceMm) reply.Append(" Try widening diameterToleranceMm.");
                if (differentMaker) reply.Append(" Try setting differentMaker=false.");
                return reply.ToString();
            }

            string summary = pages > 0 ? $"{total} found, page {current + 1} of {pages}" : $"page {current + 1}";
            reply.AppendLine($"Analogs: {summary} (±{toleranceText} mm"
                + (differentMaker ? ", different maker" : "") + "):");
            if (compared != null)
            {
                var narrower = new List<string>();
                if (tolerance > 0 && (source == null || Dbl(source, "diameterMm") is > 0)) narrower.Add("a smaller diameterToleranceMm");
                if (!differentMaker) narrower.Add("differentMaker=true");
                reply.AppendLine($"Only {compared} of them were compared, the nearest by size and mounting, so a closer one may be missing. To narrow the search, "
                    + (narrower.Count > 0 ? $"repeat it with {string.Join(" or ", narrower)}." : "use find_components with a maker."));
            }

            long rank = current * pageSize;
            foreach (var node in candidates)
            {
                if (node is not JsonObject item) continue;
                rank++;
                var comp = Obj(item, "component") ?? item;
                double? rawScore = Dbl(item, "matchScore", "score", "similarity");
                string scoreText = rawScore is { } s
                    ? $"[{FormatPercent(s)}] "
                    : "";
                string brief = FormatComponentBrief(comp, Str(item, "id", "componentId") ?? "");
                string diffs = FormatDifferences(item["differences"] ?? item["keyDifferences"] ?? item["diffs"] ?? item["reasons"]);

                reply.Append($"{rank}. {scoreText}{brief}");
                if (!string.IsNullOrEmpty(diffs))
                    reply.Append(" | Diff: ").Append(diffs);
                reply.AppendLine();
            }

            if (hasMore && current < MaxPage)
                reply.Append($"Next page: repeat find_component_analogs with page={current + 1} and size={pageSize}. ");
            else if (hasMore)
                reply.Append($"The catalogue limits the page index to {MaxPage}. ");
            reply.Append("Use assemble_to_spindle(id) for a holder chain or add_to_library(id, componentIds) to save pullable items.");
            return reply.ToString();
        });

    [McpServerTool(Name = "bulk_lookup_articles", ReadOnly = true), Description(
        "Looks up up to 200 distinct manufacturer article numbers, ignoring case. Returns exact, ambiguous/partial " +
        "and unmatched articles and lists the exact component IDs eligible for add_to_library. An unmatched article " +
        "was looked for and not found. A call looks for 45 seconds at most: the articles it did not get to are named " +
        "apart, and the reply says what to send next.")]
    public Task<string> BulkLookupArticles(
        [Description("Article numbers of up to 120 characters each. Send one article to an entry, and leave out quantities, prices and descriptions. " +
            "Accepts an array or a comma/newline/semicolon-separated list. " +
            "A single string with commas is looked up as one article first, and read as a list where the catalogue has none of that name. " +
            "In a list, an article with a comma of its own goes in double quotes. In an array of several entries, each entry is one article.")]
        string[] articles, CancellationToken cancellationToken = default) => BulkLookup(articles, Clock.GetUtcNow() + LookupLimit, cancellationToken);

    /** Until when the reply has to be there. The sign-in may have to be renewed first, and the client waits for that too. */
    private Task<string> BulkLookup(string[] articles, DateTimeOffset until, CancellationToken cancellationToken) =>
        Replies.WithToken(tokens, async token =>
        {
            var normalized = NormalizeArticles(articles);
            if (normalized.Count == 0)
                return "ERROR: provide at least one article number";
            // Before the site is asked a long list can look like one article. So what stands between its commas counts too.
            var pieces = TextsOf(articles).SelectMany(text => text.Pieces()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (normalized.Count > MaxBulkArticles || pieces.Count > MaxBulkArticles * MaxPieces)
                return TooManyArticles;
            // The catalogue truncates longer articles, which could resolve to a different part. Judged with every comma parting
            // two: a long row of a table with a price at its end comes back as unmatched, and the other articles are found.
            if (TextsOf(articles).SelectMany(text => text.AtEveryComma).Any(part => part.Length > MaxArticleLength))
                return $"ERROR: each article number must be at most {MaxArticleLength} characters long";

            if (Clock.GetUtcNow() >= until)
                return $"ERROR: the sign-in alone took the {LookupSeconds} seconds that one call has, so nothing was looked for. Call bulk_lookup_articles again.";

            var asked = NamesToAsk(articles).ToList();
            var rows = new List<JsonObject>();
            int answered = 0;
            string? brokenOff = null;
            // One request holds the list and all else that its commas can mean, where it takes that many. The first one
            // holds the articles as the text shows them, so a failure after it costs only the other ways to read them.
            foreach (string[] names in asked.Chunk(MaxBulkArticles))
            {
                try { rows.AddRange(RowsOf(await Ask(names, until, token, cancellationToken))); }
                catch (Exception e) when (answered > 0 && !cancellationToken.IsCancellationRequested && WhyUnanswered(e) is { } why)
                {
                    brokenOff = why;
                    break;
                }
                catch (TimeoutException)
                {
                    return $"ERROR: no answer within {LookupSeconds} seconds: "
                           + (normalized.Count == 1 ? "the article is still open. Call bulk_lookup_articles again in a minute."
                               : $"all {normalized.Count} articles are still open. Call bulk_lookup_articles again with fewer of them at a time.");
                }
                answered += names.Length;
            }
            var unasked = asked.Skip(answered).ToList();
            // An ambiguous one is known too: several makers have an article of exactly that name.
            var known = rows.Where(r => StatusOf(r) is "exact" or "matched" or "ambiguous").Select(ArticleOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            normalized = NormalizeArticles(articles, known.Contains);
            bool takenApart = TextsOf(articles).Any(text => text.Articles(known.Contains).Skip(1).Any());
            if (normalized.Count > MaxBulkArticles)
                return TooManyArticles;
            // An article that only the answer put together is still to be asked for. None is longer than what the site takes.
            rows.AddRange(normalized.Except(asked.Take(answered), StringComparer.OrdinalIgnoreCase)
                .Select(article => Row(article, article.Length <= MaxArticleLength ? NotSearched : TooLong, [])));
            // What was asked for only to read the commas is no article of the list.
            rows = [.. normalized.Select(article => rows.Find(r => ArticleOf(r).Equals(article, StringComparison.OrdinalIgnoreCase))).OfType<JsonObject>()];
            string? whyNotSearched = await LookForTheRest(rows, until, token, cancellationToken) ?? brokenOff;
            // What that found is known from here on, and what it asked about is unasked no longer.
            unasked.RemoveAll(rows.Where(r => StatusOf(r) != NotSearched).Select(ArticleOf).ToHashSet(StringComparer.OrdinalIgnoreCase).Contains);
            known.UnionWith(rows.Where(r => StatusOf(r) is "exact" or "matched" or "ambiguous").Select(ArticleOf));

            var exact = new List<(string Article, JsonObject Comp)>();
            var ambiguous = new List<(string Article, List<JsonObject> Matches)>();
            var unmatched = new List<string>();
            var notSearched = new List<string>();
            var tooLong = new List<string>();

            foreach (var row in rows)
            {
                string article = ArticleOf(row);
                string status = StatusOf(row);
                var comp = Obj(row, "component", "match");
                var cands = ObjectsOf(Arr(row, "matches", "candidates", "components", "items"));

                if (status == NotSearched) notSearched.Add(article);
                else if (status == TooLong) tooLong.Add(article);
                else if (status is "exact" or "matched" || (status == "" && comp != null && cands.Count <= 1))
                {
                    if (cands.Count > 1) ambiguous.Add((article, cands));
                    else if (comp != null) exact.Add((article, comp));
                    else if (cands.Count == 1) exact.Add((article, cands[0]));
                    else unmatched.Add(article);
                }
                else if (status is "ambiguous" or "partial" or "multiple" || cands.Count > 1 || (status == "" && cands.Count == 1))
                {
                    if (cands.Count > 0) ambiguous.Add((article, cands));
                    else if (comp != null) ambiguous.Add((article, [comp]));
                    else unmatched.Add(article);
                }
                else
                {
                    unmatched.Add(article);
                }
            }

            var cutOff = TextsOf(articles).SelectMany(text => text.CutOff(known.Contains))
                .ToLookup(cut => cut.Article, cut => InAList(cut.Whole), StringComparer.OrdinalIgnoreCase);
            // A name that no request reached can hold a match's article between its commas: then the match may be a part of it.
            static string AtCommas(string text) => "," + string.Join(",", text.Split(',').Select(part => part.Trim())) + ",";
            string? PartOf(string article)
            {
                if (cutOff.Contains(article)) return "only the part before a comma of " + string.Join(" and ", cutOff[article].Distinct());
                string? longer = unasked.Where(name => !name.Equals(article, StringComparison.OrdinalIgnoreCase)
                    && AtCommas(name).Contains(AtCommas(article), StringComparison.OrdinalIgnoreCase)).MaxBy(name => name.Length);
                return longer == null ? null : $"may be only part of {InAList(longer)}, which was not looked for";
            }

            var reply = new StringBuilder();
            reply.AppendLine($"Bulk lookup: {normalized.Count} queried — {exact.Count} exact, {ambiguous.Count} ambiguous/partial, {unmatched.Count} unmatched"
                             + (notSearched.Count + tooLong.Count > 0 ? $", {notSearched.Count + tooLong.Count} not searched." : "."));
            if (takenApart)
                reply.AppendLine("The commas were read as separators: an article with a comma of its own goes in double quotes.");
            if (unasked.Count > 0)
                reply.AppendLine($"Not every way to read the commas was looked for - {brokenOff}. "
                                 + "Call bulk_lookup_articles again with your list in smaller parts, as you wrote it.");

            if (exact.Count > 0)
            {
                reply.AppendLine("Exact matches:");
                foreach (var (article, comp) in exact)
                    reply.AppendLine($"  - {article} -> {FormatComponentBrief(comp, Str(comp, "id", "componentId") ?? "")}" + (PartOf(article) is { } part ? $" ({part})" : ""));
            }

            if (ambiguous.Count > 0)
            {
                reply.AppendLine("Ambiguous / partial matches:");
                foreach (var (article, matches) in ambiguous)
                {
                    var shown = matches.Take(MaxCandidates).Select(m => FormatComponentBrief(m, Str(m, "id", "componentId") ?? ""));
                    string suffix = matches.Count > MaxCandidates ? $" (+{matches.Count - MaxCandidates} more)" : "";
                    string count = matches.Count == MaxCandidates ? $"first {MaxCandidates}" : matches.Count.ToString(CultureInfo.InvariantCulture);
                    reply.AppendLine($"  - {article} ({count} candidates{(PartOf(article) is { } part ? ", " + part : "")}): {string.Join("; ", shown)}{suffix}");
                }
                if (ambiguous.Any(a => a.Matches.Count == MaxCandidates))
                    reply.AppendLine($"The site lists no more than {MaxCandidates} candidates an article: find_components(query) shows whether there are others.");
            }

            if (unmatched.Count > 0)
                reply.AppendLine("Unmatched: " + string.Join(", ", unmatched.Select(InAList)));
            if (unmatched.Any(article => DecimalComma().IsMatch(article)))
                reply.AppendLine("Here a comma between two digits was read as a decimal one: leave quantities out, and send each article as an entry of its own.");
            if (notSearched.Count > 0)
            {
                var named = notSearched.Select(InAList).ToList();
                // Where names stayed unasked, "these only" would send the pieces of a name and never the name.
                string again = unasked.Count > 0 ? ""
                    : " Call bulk_lookup_articles again with these only" + (named.SequenceEqual(notSearched) ? "." : ", and keep the quotes.");
                reply.AppendLine("Not searched: " + string.Join(", ", named) + (whyNotSearched != null ? " - " + whyNotSearched : "")
                                 + "." + again);
            }
            if (tooLong.Count > 0)
                reply.AppendLine($"Not searched, longer than an article number can be ({MaxArticleLength} characters): "
                                 + string.Join(", ", tooLong.Select(InAList)) + ". Send the article number of each on its own.");

            // A match that was cut off a longer text is not ready: the last line may be read without its own.
            var addable = exact
                .Where(e => CanAddToLibrary(e.Comp))
                .Select(e => (Id: Ids.Of(Str(e.Comp, "id", "componentId")), InDoubt: PartOf(e.Article) != null))
                .Where(m => m.Id != null)
                .ToList();
            var exactIds = addable.Where(m => !m.InDoubt).Select(m => m.Id!).Distinct(StringComparer.Ordinal).ToList();
            int inDoubt = addable.Count(m => m.InDoubt && !exactIds.Contains(m.Id!));
            if (exactIds.Count > 0)
                reply.Append("Exact component IDs (ready for add_to_library): " + string.Join(", ", exactIds));
            if (inDoubt > 0)
                reply.Append((exactIds.Count > 0 ? ". " : "") + $"{inDoubt} exact {(inDoubt == 1 ? "match is" : "matches are")} left out "
                             + $"of what is ready for add_to_library: {(inDoubt == 1 ? "its line tells" : "their lines tell")} why.");

            return reply.ToString().TrimEnd();
        });

    /**
     * The site's answer to a list, or a TimeoutException where it has not come by then. A request that is not waited for
     * any longer ends here, also while it waits for a busy site: the agent asks again, and the site takes two at a time.
     */
    private async Task<JsonObject> Ask(IReadOnlyList<string> articles, DateTimeOffset until, string token, CancellationToken cancellationToken)
    {
        var left = until - Clock.GetUtcNow();
        if (left <= TimeSpan.Zero) throw new TimeoutException();
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try { return await api.BulkLookupArticles(articles, token, asking.Token).WaitAsync(left, Clock, cancellationToken); }
        finally { asking.Cancel(); }
    }

    /**
     * Asks again for the articles the site did not look for, a request's worth at a time, and puts each answer in its
     * row. Where a request fails or the time is up it stops and says why: what is found by then is worth more than an error.
     */
    private async Task<string?> LookForTheRest(List<JsonObject> rows, DateTimeOffset until, string token, CancellationToken cancellationToken)
    {
        var places = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Count; i++) places.TryAdd(ArticleOf(rows[i]), i);
        foreach (string[] batch in rows.Where(r => StatusOf(r) == NotSearched).Select(ArticleOf).ToList().Chunk(MaxInexactPerRequest))
        {
            JsonObject answer;
            try { answer = await Ask(batch, until, token, cancellationToken); }
            catch (Exception e) when (WhyUnanswered(e) is { } why) { return why; }
            foreach (var row in ObjectsOf(Arr(answer, "results", "items")))
                if (places.TryGetValue(ArticleOf(row), out int place)) rows[place] = row;
        }
        return null;
    }

    /** Why a request brought no answer, in the words of the reply; null where the failure is neither the site's nor the time's. */
    private static string? WhyUnanswered(Exception e) => e switch
    {
        TimeoutException => TimeIsUp,
        ToolsHttpException refused => Replies.Reason(refused),
        UnreadableAnswerException unreadable => unreadable.Message,
        HttpRequestException or TaskCanceledException => "tools.encycam.com did not answer",
        _ => null,
    };

    /** The rows of an answer. An older form of it has a list for each status instead. */
    private static List<JsonObject> RowsOf(JsonObject answer)
    {
        var rows = ObjectsOf(Arr(answer, "results", "items"));
        foreach (var row in ObjectsOf(Arr(answer, "exact", "matched", "matches")))
            rows.Add(Row(Str(row, "article", "query", "input") ?? Str(row, "name"), "exact", [Obj(row, "component") ?? row]));
        foreach (var row in ObjectsOf(Arr(answer, "ambiguous", "partial", "multiple")))
        {
            var found = ObjectsOf(Arr(row, "matches", "candidates", "components", "items"));
            if (found.Count == 0 && Obj(row, "component") is { } single) found.Add(single);
            rows.Add(Row(ArticleOf(row), "partial", found));
        }
        foreach (var node in Arr(answer, "unmatched", "notFound", "missing") ?? [])
            rows.Add(Row(node is JsonObject row ? ArticleOf(row) : StrNode(node), "not_found", []));

        // An older site answered "not_found" also for what it did not look for. There the place in the request tells: it
        // looked for the first 15 that are no exact match, and for none after them.
        if (rows.All(r => StatusOf(r) != NotSearched))
        {
            int inexact = 0;
            foreach (var row in rows.Where(r => StatusOf(r) is not ("exact" or "ambiguous")))
                if (++inexact > MaxInexactPerRequest && StatusOf(row) == "not_found") row["status"] = NotSearched;
        }
        return rows;
    }

    private static JsonObject Row(string? article, string status, IEnumerable<JsonObject> found) => new()
    {
        ["query"] = article,
        ["status"] = status,
        ["candidates"] = new JsonArray([.. found.Select(c => c.DeepClone())])
    };

    private static string ArticleOf(JsonObject row) => Str(row, "article", "query", "input") ?? "";

    private static string StatusOf(JsonObject row) => (Str(row, "status", "matchType", "match") ?? "").ToLowerInvariant();

    [McpServerTool(Name = "get_cutting_stats", ReadOnly = true), Description(
        "Reads anonymized shop-proven cutting statistics for a component: total recorded setups and per-material/operation " +
        "median and min-max Vc (m/min), fz (mm/tooth), ap (mm) and ae (mm).")]
    public Task<string> GetCuttingStats(
        [Description("The component's id, from find_components")] string id) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);

            var data = await api.GetCuttingStats(cid, token);
            if (data == null)
                return $"ERROR: cutting statistics for component {cid} are unavailable. Check the component id and the account's access to cutting data.";

            long? totalSetups = Long(data, "totalSetups", "setupsCount", "total", "sampleSize");
            var rows = Arr(data, "stats", "groups", "entries", "byMaterial", "rows", "buckets");
            string? compName = Str(data, "componentName", "name") ?? Str(Obj(data, "component"), "name");

            if ((totalSetups ?? 0) == 0 && (rows == null || rows.Count == 0))
                return $"No shop-proven cutting statistics are recorded yet for component [id {cid}].";

            var reply = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(compName))
                reply.Append($"Cutting stats for {compName} [id {cid}]");
            else
                reply.Append($"Cutting stats for [id {cid}]");
            if (totalSetups is { } total)
                reply.Append($" — {total} shop setup{(total == 1 ? "" : "s")}");
            reply.AppendLine(":");

            if (rows != null)
            {
                foreach (var node in rows)
                {
                    if (node is not JsonObject row) continue;
                    string material = Str(row, "isoMaterial", "materialGroup", "material") ?? "General";
                    string? operation = Str(row, "operation", "way");
                    long? count = Long(row, "setups", "count", "sampleSize", "totalSetups");

                    var header = new StringBuilder("  - ").Append(material);
                    if (!string.IsNullOrWhiteSpace(operation)) header.Append(" · ").Append(operation);
                    if (count is { } c) header.Append($" ({c} setup{(c == 1 ? "" : "s")})");

                    var metrics = new List<string>();
                    AddStat(metrics, "Vc", "m/min", row, "vc");
                    AddStat(metrics, "fz", "mm/tooth", row, "fz", "0.####");
                    AddStat(metrics, "fn", "mm/rev", row, "fn", "0.####");
                    AddStat(metrics, "ap", "mm", row, "ap");
                    AddStat(metrics, "ae", "mm", row, "ae");

                    if (metrics.Count > 0)
                        header.Append(": ").Append(string.Join(", ", metrics));
                    reply.AppendLine(header.ToString());
                }
            }

            return reply.ToString().TrimEnd();
        });

    // ------------------------------------------------------------------ formatting & JSON helpers

    /** The articles of a call, each once: by the names that the site knows, or as the text alone shows them. */
    internal static List<string> NormalizeArticles(IEnumerable<string>? raw, Func<string, bool>? known = null) =>
        [.. TextsOf(raw).SelectMany(text => text.Articles(known ?? (_ => false))).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxBulkArticles + 1)];

    /**
     * Every name that the commas of a call leave open. The articles as the text shows them come first: of the inexact names in a
     * request the site looks for no more than the first. It cuts a longer name off, and what is left could be another article.
     */
    internal static IEnumerable<string> NamesToAsk(IEnumerable<string>? raw) =>
        NormalizeArticles(raw).Concat(TextsOf(raw).SelectMany(text => text.Names()))
            .Where(name => name.Length is > 0 and <= MaxArticleLength).Distinct(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<ArticleText> TextsOf(IEnumerable<string>? raw)
    {
        if (raw == null) yield break;

        var entries = raw as IReadOnlyCollection<string> ?? raw.ToList();
        bool singleEntry = entries.Count <= 1;

        foreach (string entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            bool hasLineOrSemi = entry.IndexOfAny(['\r', '\n', ';']) >= 0;
            // Preserve a comma inside a JSON article, but accept an explicit list of numeric codes.
            bool numericList = entry.Contains(',') && entry.All(c => c == ',' || char.IsDigit(c) || char.IsWhiteSpace(c));
            if (!singleEntry && !hasLineOrSemi && !numericList)
                yield return new ArticleText(entry, isList: false);
            else
                foreach (string piece in EnumerateArticlePieces(entry))
                    yield return new ArticleText(piece, isList: piece.AsSpan().TrimStart() is not ['"', ..]);
        }
    }

    [GeneratedRegex("[0-9],[0-9]")]
    private static partial Regex DecimalComma();

    /** The most pieces that the commas of one article make: none in the catalogue has more than three commas. */
    private const int MaxPieces = 4;

    /**
     * One article, or several with commas between them. A comma can belong to an article too, as in 50-1160-10,5, and the text
     * does not always show it: 50 16 754,50 16 754 S are two. So the site is asked, and the longest name that it knows counts.
     */
    private sealed partial class ArticleText
    {
        private readonly string _text;
        /** Where an article may begin or end: the beginning of the text, the commas that can part two, and its end. */
        private readonly int[] _cuts;
        /** Where one ends as long as the site knows none: at the commas that do not look like decimal ones, and with the text. */
        private readonly HashSet<int> _ends = [];
        /** The text parted at every comma, where commas part it at all. */
        public IEnumerable<string> AtEveryComma { get; }

        public ArticleText(string text, bool isList)
        {
            _text = text;
            AtEveryComma = (isList ? text.Split(',') : [text]).Select(part => StripBalancedQuotes(part.Trim()).Trim());
            _cuts = [-1, .. isList ? Enumerable.Range(0, text.Length).Where(i => text[i] == ',' && !(LooksDecimal(i) && OnlyANumberFollows(i))) : [], text.Length];
            for (int start = 0, end; start < Last; start = end)
            {
                for (end = start + 1; end < Last && LooksDecimal(_cuts[end]); end++) { }
                // More of them in a row than an article has, or a longer text, are a list all the same.
                bool isOne = end - start <= MaxPieces && Between(start, end).Length <= MaxArticleLength;
                _ends.UnionWith(isOne ? [end] : Enumerable.Range(start + 1, end - start));
            }
        }

        private int Last => _cuts.Length - 1;

        /** The articles where every comma parts two. */
        public IEnumerable<string> Pieces() => Enumerable.Range(0, Last).Select(start => Between(start, start + 1));

        private string Between(int start, int end) => StripBalancedQuotes(_text[(_cuts[start] + 1).._cuts[end]].Trim()).Trim();

        private bool LooksDecimal(int comma) => IsEuropeanDecimalComma(_text, comma);

        /** Whether only the rest of a number stands behind the comma: "65" of "4,65", "5 mm" of "7,5 mm". No article is a number of so few digits. */
        private bool OnlyANumberFollows(int comma) => RestOfNumber().IsMatch(_text, comma + 1);

        [GeneratedRegex(@"\G[0-9]{1,3}(?:\s*[x×]\s*[0-9]+)*\s*(?:mm|cm|um|µm|deg|in|°)?\s*(?:,|$)", RegexOptions.IgnoreCase)]
        private static partial Regex RestOfNumber();

        /**
         * Whether the text shows the comma to stand within a size, whatever follows: "4,65 HOLEX", "4,65: 5 pcs". A few articles begin
         * like the rest of such a size (50 D.RING SEMC): there the site has to know the one that begins.
         */
        private bool IsWithinASize(int cut) =>
            LooksDecimal(_cuts[cut]) && RestOfSize().Match(_text, _cuts[cut] + 1) is { Success: true } rest
            // In "300 CM 3,300 CM 99" the next article begins there, and like the one before it.
            && !(rest.Groups[1] is { Success: true } begin && Enumerable.Range(1, Math.Min(MaxPieces, cut))
                .Any(back => Between(cut - back, cut).StartsWith(begin.Value, StringComparison.OrdinalIgnoreCase)));

        /**
         * Nothing but words behind the number, up to the next comma or tab; or anything at all, where the comma has at most two digits
         * before it and four behind it. With more of them the next article begins there, 50 16 754,50 16 754 S, and so it does where
         * a point and a digit follow, 4,50.440.16.6. Three digits or four are given with what follows them: they can be either.
         */
        [GeneratedRegex(@"\G(?:[0-9]+[^0-9,]*(?:[\t,]|$)|(?<=(?<![0-9])[0-9]{1,2},)(?![0-9]+\.[0-9])(?:[0-9]{1,2}(?![0-9])|([0-9]{3,4}[^0-9])))")]
        private static partial Regex RestOfSize();

        /**
         * The name up to the end of the number that the comma can stand in: 50-1160-10,5 of "50-1160-10,5 HOLEX", or nothing. Behind a
         * dash or a slash the text does not show a size: 5 can be a quantity of 50-1160-10 as well. The site can show it, if it has that
         * name. It has none with more than three digits there.
         */
        private string UpToTheNumber(int start, int cut) =>
            cut < Last && RestOfDecimal().Match(_text, _cuts[cut] + 1) is { Success: true, Length: <= 3 } digits
                ? _text[(_cuts[start] + 1)..(digits.Index + digits.Length)].Trim() : "";

        /** The digits behind a comma that can be a decimal one. No size has a second comma, 10,5,50, or a point behind it, 10,12.50. */
        [GeneratedRegex(@"\G(?<=[^0-9,][0-9]{1,3},)[0-9]+(?![0-9]|\.[0-9])")]
        private static partial Regex RestOfDecimal();

        /** A number with a point of its own, 65.5 of "4,65.5 pcs"; 50.440.16.6 has more of them and is an article. */
        [GeneratedRegex(@"\G[0-9]+\.[0-9]+(?![0-9]|\.[0-9])")]
        private static partial Regex NumberWithAPoint();

        /** The cuts where an article from here on may end, the nearest first. The whole text may be one whatever its commas. */
        private IEnumerable<int> EndsFrom(int start) =>
            Enumerable.Range(start + 1, Math.Min(MaxPieces, Last - start)).Concat(start == 0 && Last > MaxPieces ? [Last] : []);

        /**
         * The whole text, its pieces, and neighbours with a comma between them that can be a decimal one. Where the text does not show
         * whether it is, the name up to the end of the number too.
         */
        public IEnumerable<string> Names() =>
            from start in Enumerable.Range(0, Last)
            from end in EndsFrom(start)
            where (start == 0 && end == Last) || _cuts[(start + 1)..end].All(comma => LooksDecimal(comma) || OnlyANumberFollows(comma))
            from name in new[] { Between(start, end), IsWithinASize(end) ? "" : UpToTheNumber(start, end) }
            select name;

        public IEnumerable<string> Articles(Func<string, bool> known)
        {
            for (int start = 0, end; start < Last; start = end)
            {
                end = EndOf(start, known);
                if (Between(start, end) is { Length: > 0 } article) yield return article;
            }
        }

        /**
         * Those that end at a comma that can be a decimal one, where the site does not know what follows, and the text up to the end
         * of that: it can have been one article.
         */
        public IEnumerable<(string Article, string Whole)> CutOff(Func<string, bool> known)
        {
            for (int start = 0, end; start < Last; start = end)
            {
                end = EndOf(start, known);
                int behind = _cuts[end] + 1;
                if (end == Last || !(RestOfDecimal().IsMatch(_text, behind)
                                     || LooksDecimal(_cuts[end]) && NumberWithAPoint().IsMatch(_text, behind))) continue;
                int next = EndOf(end, known);
                if (!known(Between(end, next))) yield return (Between(start, end), Between(start, next));
            }
        }

        /** Where the article ends that begins here. */
        private int EndOf(int start, Func<string, bool> known)
        {
            // "122306 4,65 HOLEX" does not mean 122306 4, and "50-1160-10,5 HOLEX" not 50-1160-10 where the site has 50-1160-10,5.
            bool PartsASize(int cut) => IsWithinASize(cut) || (UpToTheNumber(start, cut) is { Length: > 0 } name && known(name));

            int end = EndsFrom(start).LastOrDefault(e => known(Between(start, e)));
            if (end > 0 && !PartsASize(end)) return end;
            // None that begins here: it ends as the text shows, or where one begins that the site knows.
            for (end = start + 1; (!_ends.Contains(end) || PartsASize(end)) && !EndsFrom(end).Any(e => known(Between(end, e))); end++) { }
            return end;
        }
    }

    /** The parts of an entry that semicolons, line breaks and quotes set apart. In one without quotes the commas are still to be read. */
    private static IEnumerable<string> EnumerateArticlePieces(string entry)
    {
        int start = 0;
        bool inQuotes = false;
        bool quoted = false;
        bool atFieldStart = true;

        for (int i = 0; i < entry.Length; i++)
        {
            char c = entry[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < entry.Length && entry[i + 1] == '"')
                    {
                        i++;
                        continue;
                    }
                    inQuotes = false;
                }
                continue;
            }

            if (atFieldStart)
            {
                if (c == ' ' || c == '\t') continue;
                if (c == '"')
                {
                    inQuotes = quoted = true;
                    atFieldStart = false;
                    continue;
                }
                atFieldStart = false;
            }

            bool isSplit = c is '\r' or '\n' or ';'
                || (c == ',' && (quoted || entry.AsSpan(i + 1).TrimStart(" \t") is ['"', ..]));
            if (isSplit)
            {
                yield return entry[start..i];
                start = i + 1;
                atFieldStart = true;
                quoted = false;
            }
        }

        if (start <= entry.Length)
            yield return entry[start..];
    }

    private static bool IsEuropeanDecimalComma(string s, int commaIndex)
    {
        if (commaIndex <= 0 || commaIndex >= s.Length - 1) return false;
        if (!char.IsDigit(s[commaIndex - 1]) || !char.IsDigit(s[commaIndex + 1])) return false;

        int intStart = commaIndex - 1;
        while (intStart > 0 && char.IsDigit(s[intStart - 1])) intStart--;
        int intLen = commaIndex - intStart;

        int fracEnd = commaIndex + 1;
        while (fracEnd < s.Length && char.IsDigit(s[fracEnd])) fracEnd++;
        int fracLen = fracEnd - (commaIndex + 1);

        // four digits behind it are a size as well, 3/16 inch is 4,7625 mm, but five are an article: 12212
        if (intLen is < 1 or > 3 || fracLen is < 1 or > 4) return false;
        return HasMeasurementPrefix(s, intStart) || HasMeasurementSuffix(s, fracEnd);
    }

    private static bool HasMeasurementPrefix(string s, int intStart)
    {
        if (intStart == 0) return false;
        char prev = s[intStart - 1];
        if (prev is 'Ø' or 'ø' or '⌀' or 'x' or 'X' or '×')
            return true;
        if (prev is 'R' or 'r' or 'M' or 'm' or 'D' or 'd' or 'L' or 'l'
            && (intStart == 1 || !char.IsLetterOrDigit(s[intStart - 2])))
            return true;
        // "Drill 7,5" and "122306 4,65": what stands before the size is a word or the code it belongs to. In a table it is a tab.
        if (prev is ' ' or '\t' && intStart >= 2 && (char.IsLetterOrDigit(s[intStart - 2]) || s[intStart - 2] is 'Ø' or 'ø' or '⌀'))
            return true;
        return false;
    }

    private static bool HasMeasurementSuffix(string s, int fracEnd)
    {
        int j = fracEnd;
        while (j < s.Length && s[j] == ' ') j++;
        if (j >= s.Length) return false;
        if (s[j] == '°') return true;
        if (s[j] is 'x' or 'X' or '×' && j + 1 < s.Length && char.IsDigit(s[j + 1])) return true;
        var tail = s.AsSpan(j);
        return StartsWithUnit(tail, "mm")
            || StartsWithUnit(tail, "cm")
            || StartsWithUnit(tail, "um")
            || StartsWithUnit(tail, "µm")
            || StartsWithUnit(tail, "deg")
            || StartsWithUnit(tail, "in");
    }

    private static bool StartsWithUnit(ReadOnlySpan<char> span, string unit) =>
        span.StartsWith(unit, StringComparison.OrdinalIgnoreCase)
        && (span.Length == unit.Length || !char.IsLetterOrDigit(span[unit.Length]));

    /** An article as this tool reads it back whole, in a list and alone: one with a comma of its own stands in quotes. */
    private static string InAList(string article) =>
        article.IndexOfAny([',', ';']) < 0 ? article : "\"" + article.Replace("\"", "\"\"") + "\"";

    private static string StripBalancedQuotes(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            return s[1..^1].Replace("\"\"", "\"");
        return s;
    }

    private static string NoComponent(string id) =>
        $"ERROR: no component {id} - the id is wrong or it is in a catalogue this account cannot see";

    private static string FormatPercent(double score)
    {
        // The catalogue sends integer percentages, including 1%. Older responses
        // can also carry a fractional score strictly between zero and one.
        double pct = score is > 0 and < 1.0 ? score * 100.0 : Math.Clamp(score, 0, 100);
        return pct.ToString("0.#", CultureInfo.InvariantCulture) + "%";
    }

    private static bool? Flag(JsonObject obj, string key) =>
        bool.TryParse(Str(obj, key), out bool value) ? value : null;

    // Older catalogues omit pullable. An ENCY 2 row can be pulled into its own file
    // but cannot be saved as a component in an online library.
    private static bool CanAddToLibrary(JsonObject component) =>
        Long(component, "encyVersion") != 2 &&
        (!component.ContainsKey("pullable") || Flag(component, "pullable") == true);

    private static string FormatComponentBrief(JsonObject c, string fallbackId)
    {
        string id = Str(c, "id", "componentId") ?? fallbackId;
        string name = Str(c, "name", "designation") ?? id;
        var details = new List<string>();
        if (Str(c, "maker", "manufacturer") is { } maker) details.Add(maker);
        if (Str(c, "section", "classCode") is { } section) details.Add(section);
        if (Dbl(c, "diameterMm", "diameter") is { } d) details.Add("Ø" + Replies.Mm(d) + " mm");
        if (Dbl(c, "lengthMm", "length", "overallLengthMm") is { } l) details.Add("L " + Replies.Mm(l) + " mm");
        if (!CanAddToLibrary(c)) details.Add("cannot be added to a library");
        string idTag = !string.IsNullOrWhiteSpace(id) ? $" [id {id}]" : "";
        return details.Count > 0
            ? $"{name}{idTag} — {string.Join(", ", details)}"
            : $"{name}{idTag}";
    }

    private static string FormatDifferences(JsonNode? node)
    {
        if (node == null) return "";
        if (node is JsonValue v)
            return StrNode(v) ?? "";
        if (node is JsonArray arr)
        {
            var parts = new List<string>();
            foreach (var item in arr)
            {
                if (item is JsonValue iv && StrNode(iv) is { Length: > 0 } s)
                {
                    parts.Add(s);
                }
                else if (item is JsonObject obj)
                {
                    string? field = Str(obj, "field", "name", "parameter");
                    string? delta = Str(obj, "delta", "diff", "summary", "text");
                    string? from = Str(obj, "source", "from");
                    string? to = Str(obj, "candidate", "to", "value");
                    if (field != null && delta != null) parts.Add($"{field}: {delta}");
                    else if (field != null && from != null && to != null) parts.Add($"{field}: {from} -> {to}");
                    else if (delta != null) parts.Add(delta);
                    else if (field != null && to != null) parts.Add($"{field}: {to}");
                }
            }
            return string.Join("; ", parts);
        }
        if (node is JsonObject map)
        {
            var parts = map
                .Where(kv => kv.Value != null)
                .Select(kv => $"{kv.Key}: {StrNode(kv.Value) ?? kv.Value!.ToJsonString()}");
            return string.Join("; ", parts);
        }
        return "";
    }

    private static void AddStat(List<string> metrics, string label, string unit, JsonObject row, string key, string format = "0.###")
    {
        double? median = null, min = null, max = null;
        if (Obj(row, key) is { } nested)
        {
            median = Dbl(nested, "median", "p50", "avg", "value");
            min = Dbl(nested, "min", "p10");
            max = Dbl(nested, "max", "p90");
        }
        else
        {
            median = Dbl(row, key + "Median", key + "P50", key);
            min = Dbl(row, key + "Min");
            max = Dbl(row, key + "Max");
        }

        if (median == null && min == null && max == null) return;
        string FmtStat(double v) => v.ToString(format, CultureInfo.InvariantCulture);

        if (median is { } med)
        {
            string range = "";
            if (min is { } lo && max is { } hi)
            {
                string loStr = FmtStat(lo), hiStr = FmtStat(hi);
                if (!string.Equals(loStr, hiStr, StringComparison.Ordinal))
                    range = $" ({loStr}–{hiStr})";
            }
            else if (min is { } loOnly)
            {
                range = $" (min {FmtStat(loOnly)})";
            }
            else if (max is { } hiOnly)
            {
                range = $" (max {FmtStat(hiOnly)})";
            }
            metrics.Add($"{label} {FmtStat(med)} {unit}{range}");
        }
        else if (min is { } loOnly && max is { } hiOnly)
        {
            string loStr = FmtStat(loOnly), hiStr = FmtStat(hiOnly);
            metrics.Add(string.Equals(loStr, hiStr, StringComparison.Ordinal)
                ? $"{label} {loStr} {unit}"
                : $"{label} {loStr}–{hiStr} {unit}");
        }
        else if (min is { } loSingle)
        {
            metrics.Add($"{label} >= {FmtStat(loSingle)} {unit}");
        }
        else if (max is { } hiSingle)
        {
            metrics.Add($"{label} <= {FmtStat(hiSingle)} {unit}");
        }
    }

    private static JsonObject? Obj(JsonObject? root, params string[] keys)
    {
        if (root == null) return null;
        foreach (string k in keys)
            if (root[k] is JsonObject o) return o;
        return null;
    }

    private static JsonArray? Arr(JsonObject? root, params string[] keys)
    {
        if (root == null) return null;
        foreach (string k in keys)
            if (root[k] is JsonArray a) return a;
        return null;
    }

    private static List<JsonObject> ObjectsOf(JsonArray? arr) =>
        arr?.OfType<JsonObject>().ToList() ?? [];

    private static string? Str(JsonObject? root, params string[] keys)
    {
        if (root == null) return null;
        foreach (string k in keys)
            if (StrNode(root[k]) is { Length: > 0 } s) return s;
        return null;
    }

    private static string? StrNode(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s.Trim();
        if (v.TryGetValue<double>(out var d)) return Replies.Mm(d);
        if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        return v.ToJsonString();
    }

    private static double? Dbl(JsonObject? root, params string[] keys)
    {
        if (root == null) return null;
        foreach (string k in keys)
        {
            if (root[k] is not JsonValue v) continue;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && double.IsFinite(p))
                return p;
        }
        return null;
    }

    private static long? Long(JsonObject? root, params string[] keys)
    {
        if (root == null) return null;
        foreach (string k in keys)
        {
            if (root[k] is not JsonValue v) continue;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)Math.Round(d);
        }
        return null;
    }
}
