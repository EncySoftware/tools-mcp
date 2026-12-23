using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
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
    private const int MaxArticleLength = 120;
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
        "apart, for another call with these only.")]
    public Task<string> BulkLookupArticles(
        [Description("Article numbers of up to 120 characters each. Accepts an array or a comma/newline/semicolon-separated list. " +
            "An article with a comma of its own goes in double quotes.")]
        string[] articles, CancellationToken cancellationToken = default) => BulkLookup(articles, Clock.GetUtcNow() + LookupLimit, cancellationToken);

    /** Until when the reply has to be there. The sign-in may have to be renewed first, and the client waits for that too. */
    private Task<string> BulkLookup(string[] articles, DateTimeOffset until, CancellationToken cancellationToken) =>
        Replies.WithToken(tokens, async token =>
        {
            var normalized = NormalizeArticles(articles);
            if (normalized.Count == 0)
                return "ERROR: provide at least one article number";
            if (normalized.Count > MaxBulkArticles)
                return $"ERROR: bulk_lookup_articles takes at most {MaxBulkArticles} articles per call (got more than {MaxBulkArticles}); split into batches of {MaxBulkArticles}";
            // The catalogue truncates longer articles, which could resolve to a different part.
            if (normalized.Any(article => article.Length > MaxArticleLength))
                return $"ERROR: each article number must be at most {MaxArticleLength} characters long";

            if (Clock.GetUtcNow() >= until)
                return $"ERROR: the sign-in alone took the {LookupSeconds} seconds that one call has, so nothing was looked for. Call bulk_lookup_articles again.";

            JsonObject data;
            try { data = await Ask(normalized, until, token, cancellationToken); }
            catch (TimeoutException)
            {
                return $"ERROR: no answer within {LookupSeconds} seconds: "
                       + (normalized.Count == 1 ? "the article is still open. Call bulk_lookup_articles again in a minute."
                           : $"all {normalized.Count} articles are still open. Call bulk_lookup_articles again with fewer of them at a time.");
            }
            var exact = new List<(string Article, JsonObject Comp)>();
            var ambiguous = new List<(string Article, List<JsonObject> Matches)>();
            var unmatched = new List<string>();
            var notSearched = new List<string>();
            string? whyNotSearched = null;

            if (Arr(data, "results", "items") is { } results)
            {
                var rows = ObjectsOf(results);
                whyNotSearched = await LookForTheRest(rows, until, token, cancellationToken);
                foreach (var row in rows)
                {
                    string article = ArticleOf(row);
                    string status = StatusOf(row);
                    var comp = Obj(row, "component", "match");
                    var cands = ObjectsOf(Arr(row, "matches", "candidates", "components", "items"));

                    if (status == NotSearched) notSearched.Add(article);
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
            }
            else
            {
                if (Arr(data, "exact", "matched", "matches") is { } exactArr)
                {
                    foreach (var node in exactArr)
                    {
                        if (node is not JsonObject row) continue;
                        string article = Str(row, "article", "query", "input") ?? Str(row, "name") ?? "";
                        var comp = Obj(row, "component") ?? row;
                        exact.Add((article, comp));
                    }
                }

                if (Arr(data, "ambiguous", "partial", "multiple") is { } ambArr)
                {
                    foreach (var node in ambArr)
                    {
                        if (node is not JsonObject row) continue;
                        string article = Str(row, "article", "query", "input") ?? "";
                        var cands = ObjectsOf(Arr(row, "matches", "candidates", "components", "items"));
                        if (cands.Count == 0 && Obj(row, "component") is { } single) cands.Add(single);
                        ambiguous.Add((article, cands));
                    }
                }

                if (Arr(data, "unmatched", "notFound", "missing") is { } unmArr)
                {
                    foreach (var node in unmArr)
                    {
                        string? a = node is JsonObject o ? Str(o, "article", "query", "input") : StrNode(node);
                        if (!string.IsNullOrWhiteSpace(a)) unmatched.Add(a);
                    }
                }
            }

            var reply = new StringBuilder();
            reply.AppendLine($"Bulk lookup: {normalized.Count} queried — {exact.Count} exact, {ambiguous.Count} ambiguous/partial, {unmatched.Count} unmatched"
                             + (notSearched.Count > 0 ? $", {notSearched.Count} not searched." : "."));

            if (exact.Count > 0)
            {
                reply.AppendLine("Exact matches:");
                foreach (var (article, comp) in exact)
                    reply.AppendLine($"  - {article} -> {FormatComponentBrief(comp, Str(comp, "id", "componentId") ?? "")}");
            }

            if (ambiguous.Count > 0)
            {
                reply.AppendLine("Ambiguous / partial matches:");
                foreach (var (article, matches) in ambiguous)
                {
                    var shown = matches.Take(MaxCandidates).Select(m => FormatComponentBrief(m, Str(m, "id", "componentId") ?? ""));
                    string suffix = matches.Count > MaxCandidates ? $" (+{matches.Count - MaxCandidates} more)" : "";
                    string count = matches.Count == MaxCandidates ? $"first {MaxCandidates}" : matches.Count.ToString(CultureInfo.InvariantCulture);
                    reply.AppendLine($"  - {article} ({count} candidates): {string.Join("; ", shown)}{suffix}");
                }
                if (ambiguous.Any(a => a.Matches.Count == MaxCandidates))
                    reply.AppendLine($"The site lists no more than {MaxCandidates} candidates an article: find_components(query) shows whether there are others.");
            }

            if (unmatched.Count > 0)
                reply.AppendLine("Unmatched: " + string.Join(", ", unmatched));
            if (notSearched.Count > 0)
            {
                var named = notSearched.Select(InAList).ToList();
                reply.AppendLine("Not searched: " + string.Join(", ", named) + (whyNotSearched != null ? " - " + whyNotSearched : "")
                                 + ". Call bulk_lookup_articles again with these only" + (named.SequenceEqual(notSearched) ? "." : ", and keep the quotes."));
            }

            var exactIds = exact
                .Where(e => CanAddToLibrary(e.Comp))
                .Select(e => Ids.Of(Str(e.Comp, "id", "componentId")))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (exactIds.Count > 0)
                reply.Append("Exact component IDs (ready for add_to_library): " + string.Join(", ", exactIds));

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
        // An older site answered "not_found" for these as well. There the place in the list tells: it looked for the
        // first 15 that are no exact match, and for none after them.
        if (rows.All(r => StatusOf(r) != NotSearched))
        {
            int inexact = 0;
            foreach (var row in rows.Where(r => StatusOf(r) is not ("exact" or "ambiguous")))
                if (++inexact > MaxInexactPerRequest && StatusOf(row) == "not_found") row["status"] = NotSearched;
        }

        var places = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Count; i++) places.TryAdd(ArticleOf(rows[i]), i);
        foreach (string[] batch in rows.Where(r => StatusOf(r) == NotSearched).Select(ArticleOf).ToList().Chunk(MaxInexactPerRequest))
        {
            JsonObject answer;
            try { answer = await Ask(batch, until, token, cancellationToken); }
            catch (TimeoutException) { return TimeIsUp; }
            catch (ToolsHttpException e) { return Replies.Reason(e); }
            catch (UnreadableAnswerException e) { return e.Message; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return "tools.encycam.com did not answer"; }
            foreach (var row in ObjectsOf(Arr(answer, "results", "items")))
                if (places.TryGetValue(ArticleOf(row), out int place)) rows[place] = row;
        }
        return null;
    }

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

    internal static List<string> NormalizeArticles(IEnumerable<string>? raw)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw == null) return list;

        var entries = raw as IReadOnlyCollection<string> ?? raw.ToList();
        bool singleEntry = entries.Count <= 1;

        foreach (string entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            bool hasLineOrSemi = entry.IndexOfAny(['\r', '\n', ';']) >= 0;
            // Preserve a comma inside a JSON article, but accept an explicit list of numeric codes.
            bool numericList = entry.Contains(',') && entry.All(c => c == ',' || char.IsDigit(c) || char.IsWhiteSpace(c));
            IEnumerable<string> pieces = singleEntry || hasLineOrSemi || numericList
                ? EnumerateArticlePieces(entry)
                : [entry];

            foreach (string piece in pieces)
            {
                string cleaned = StripBalancedQuotes(piece.Trim()).Trim();
                if (cleaned.Length > 0 && seen.Add(cleaned))
                {
                    list.Add(cleaned);
                    if (list.Count > MaxBulkArticles)
                        return list;
                }
            }
        }
        return list;
    }

    private static IEnumerable<string> EnumerateArticlePieces(string entry)
    {
        int start = 0;
        bool inQuotes = false;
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
                    inQuotes = true;
                    atFieldStart = false;
                    continue;
                }
                atFieldStart = false;
            }

            bool isSplit = c is '\r' or '\n' or ';'
                || (c == ',' && !IsEuropeanDecimalComma(entry, i));
            if (isSplit)
            {
                yield return entry[start..i];
                start = i + 1;
                atFieldStart = true;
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

        if (intLen is < 1 or > 3 || fracLen is < 1 or > 3) return false;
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
        // "Drill 7,5" and "122306 4,65": what stands before the size is a word or the code it belongs to
        if (prev == ' ' && intStart >= 2 && (char.IsLetterOrDigit(s[intStart - 2]) || s[intStart - 2] is 'Ø' or 'ø' or '⌀'))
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
