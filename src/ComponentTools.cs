using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>One component: its parameters, what fits it, the chain up to the spindle, and its files.</summary>
[McpServerToolType]
public partial class ComponentTools(IToolsApi api, TokenProvider tokens, IFileSink? files = null)
{
    /** Where a saved file goes: the person's disk at home, a link on the hosted server. */
    private readonly IFileSink _files = files ?? LocalFiles.Instance;

    /** The names of check_fit's ids are looked up one by one, so the ids are capped; the API's own cap is 200. */
    internal const int MaxFitIds = 50;

    [McpServerTool(Name = "describe_component", ReadOnly = true), Description(
        "One component by its id: what it is, every parameter its supplier publishes, its connection with how many " +
        "parts it goes into and takes, and which files (model, drawing, photo) exist for it.")]
    public Task<string> DescribeComponent([Description("The component's id, from find_components")] string id) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            var detail = await api.GetComponent(cid, token);
            if (detail == null) return NoComponent(cid);
            var compat = await api.GetCompat(cid, token);
            var c = detail.Component;
            var reply = new StringBuilder(Replies.Line(c)).AppendLine();
            if (c.Kind != null) reply.AppendLine("Kind: " + c.Kind);
            if (detail.Params is { Count: > 0 } p)
            {
                reply.AppendLine("Parameters:");
                foreach (var kv in p.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    reply.AppendLine($"  {kv.Key}: {Text(kv.Value)}");
            }
            if (compat != null)
                reply.AppendLine("Connection: " + (await NamesNoConnection(cid, compat, token)
                                     ? "not published, so what holds it is not known; "
                                     : $"{compat.PlugLabel ?? compat.PlugKey ?? "not named"}; goes into {compat.PlugsIntoTotal}, ")
                                 + $"takes {compat.AcceptsTotal}");
            var files = new List<string>();
            if (c.Model) files.Add("model");
            if (c.Drawing) files.Add("drawing");
            if (c.Picture) files.Add("picture");
            reply.Append(files.Count > 0
                ? "Files: " + string.Join(", ", files) + $" - save_component_file(\"{c.Id}\", kind) saves one."
                : "No model, drawing or photo on tools.encycam.com.");
            return reply.ToString();
        });

    [McpServerTool(Name = "what_fits", ReadOnly = true), Description(
        "What a component goes into (holders, adaptors) and what it takes (inserts, tools), with the totals. For the " +
        "whole list page through find_components(fitsComponentId).")]
    public Task<string> WhatFits(
        [Description("The component's id")] string id,
        [Description("both, holders (what it goes into) or accepts (what it takes)")] string direction = "both",
        [Description("Rows of each side to show, 1 to 100")] int limit = 20) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            if (direction is not ("both" or "holders" or "accepts")) return "ERROR: direction is both, holders or accepts";
            var compat = await api.GetCompat(cid, token);
            if (compat == null) return NoComponent(cid);
            int shown = Math.Clamp(limit, 1, 100);
            var reply = new StringBuilder();
            if (compat.PlugLabel != null) reply.AppendLine("Connection: " + compat.PlugLabel);
            if (direction is "both" or "holders")
            {
                if (await NamesNoConnection(cid, compat, token))
                {
                    reply.AppendLine(WorkflowTools.InterfaceNotPublished + ".");
                    // the whole list of what holds it, which the last line points to, is as empty
                    if (direction == "holders") return reply.ToString().TrimEnd();
                }
                else Side("Goes into", compat.PlugsIntoTotal, compat.PlugsInto, shown, reply);
            }
            if (direction is "both" or "accepts") Side("Takes", compat.AcceptsTotal, compat.Accepts, shown, reply);
            reply.Append($"All of them: find_components(fitsComponentId: \"{cid}\", fitDirection: \"{direction}\")");
            return reply.ToString();
        });

    [McpServerTool(Name = "find_adapter_chain", ReadOnly = true), Description(
        "Finds a shortest compatible chain between two catalogue components, in either order. " +
        "Resolve each part number with find_components first. Returns the selected components and any intermediate adapters, machine end first.")]
    public Task<string> FindAdapterChain(string firstComponentId, string secondComponentId) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(firstComponentId) is not { } first) return Ids.NotAComponent(firstComponentId);
            if (Ids.Of(secondComponentId) is not { } second) return Ids.NotAComponent(secondComponentId);
            if (first == second) return "ERROR: choose two different components";
            var chain = await api.GetAdapterChain(first, second, token);
            if (chain.Count == 0) return "No chain of adapters with matching connection data was found in the catalogues you can see.";
            var result = new StringBuilder(chain.Count == 2 ? "Direct fit." : $"Fits with {chain.Count - 2} intermediate adapter(s).");
            foreach (var component in chain) result.AppendLine().Append(Replies.Line(component));
            return result.ToString();
        });

    [McpServerTool(Name = "get_cutting_data", ReadOnly = true), Description(
        "Reads the maker's cutting data for a component. Includes material groups, cutting speed, spindle speed, " +
        "feeds by operation, engagement conditions and the table source when available.")]
    public Task<string> GetCuttingData(string id,
        [Description("Optional part of a material group name in the manufacturer's language, or a material number")] string? material = null,
        [Description("Page of article-specific condition sets (1-based, 10 per page)")] int page = 1) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            if (page < 1) return "ERROR: page must be at least 1.";
            var compat = await api.GetCompat(cid, token);
            if (compat == null) return NoComponent(cid);
            if (compat.ArticleCutting is { Count: > 0 } article)
            {
                var query = material?.Trim() ?? "";
                var matches = article.Select((row, index) => (row, condition: index + 1)).Where(entry => entry.row.Material.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || entry.row.Fields.Any(f => f.Length == 2 && f[0].Contains("material", StringComparison.OrdinalIgnoreCase)
                        && f[1].Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (matches.Length == 0)
                    return "No matching material. Available: " + string.Join(", ", article.Select(r => r.Material).Distinct());
                const int size = 10;
                int pages = (matches.Length - 1) / size + 1;
                if (page > pages) return $"ERROR: select an article table page from 1 to {pages}.";
                var answer = new StringBuilder($"Supplier cutting conditions: {matches.Length}; page {page}/{pages}.");
                foreach (var (row, condition) in matches.Skip((page - 1) * size).Take(size))
                {
                    answer.AppendLine().AppendLine().Append($"Condition {condition}: ").Append(row.Material);
                    if (!string.IsNullOrWhiteSpace(row.Operation)) answer.Append(" · " + row.Operation);
                    if (!string.IsNullOrWhiteSpace(row.Label)) answer.Append(" · " + row.Label);
                    foreach (var field in row.Fields.Where(f => f.Length == 2))
                        answer.AppendLine().Append(field[0]).Append(": ").Append(field[1]);
                }
                return answer.ToString();
            }
            if (page > 1) return "ERROR: series tables are returned on page 1.";
            var data = await api.GetCuttingData(cid, token);
            if (data == null) return "No manufacturer's cutting table is available for this component in your catalogue.";
            string filter = material?.Trim() ?? "";
            var rows = data.Rows.Where(r => r.Group.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || r.Numbers.Contains(filter, StringComparer.OrdinalIgnoreCase)).ToList();
            if (rows.Count == 0) return "No matching material. Table groups: " + string.Join(", ", data.Rows.Select(r => r.Group).Distinct());
            var result = new StringBuilder($"Series {data.Series}; tool Ø{Replies.Mm(data.ToolDiameterMm)} mm; " +
                $"feed table column Ø{Replies.Mm(data.TableDiameterMm)} mm.");
            if (data.Source != null) result.AppendLine().Append("Source: " + data.Source);
            foreach (var row in rows)
            {
                result.AppendLine().Append(row.Group);
                if (row.Numbers.Count > 0) result.Append(" (" + string.Join(", ", row.Numbers) + ")");
                if (!string.IsNullOrEmpty(row.Hardness)) result.Append(", " + row.Hardness);
                result.Append($": Vc {Replies.Mm(row.Vc)} m/min, {row.Rpm} rpm");
                foreach (var (way, feed) in row.Fz)
                {
                    result.AppendLine().Append($"  {way}: {feed.ToString("G", System.Globalization.CultureInfo.InvariantCulture)} mm/tooth");
                    if (row.Vf.TryGetValue(way, out long vf)) result.Append($", {vf} mm/min");
                }
            }
            foreach (var (way, condition) in data.Engagement) result.AppendLine().Append($"{way}: {condition}");
            if (!string.IsNullOrWhiteSpace(data.Notes)) result.AppendLine().Append(data.Notes);
            return result.ToString();
        });

    [McpServerTool(Name = "assemble_to_spindle", ReadOnly = true), Description(
        "The chain above a component up to the part that mounts in the machine: what holds it, what holds that, " +
        "with how many other choices each step had - or why the chain stopped. Name the machine's spindle or turret " +
        "station and the chain is the shortest one that ends on it, made of parts that can go into a kit wherever " +
        "such a chain exists; where none does, the reply names the spindles the chains reach. Where the catalogue " +
        "publishes no holder interface for the part it says so. A lathe's turret block (VDI, BMT) is the chain's " +
        "last part: the station takes it.")]
    public Task<string> AssembleToSpindle(
        [Description("The component's id, e.g. a cutter or an insert")] string id,
        [Description("The machine's spindle or turret station - HSK63 (form A), HSK-E50, HSK-F63, HSK-T63, SK40, " +
                     "ISO40, BT40, NT40, CAT40, Capto C6, KM63, VDI40, BMT55; leave out for any")] string? spindle = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            var chain = await api.GetAssembly(cid, string.IsNullOrWhiteSpace(spindle) ? null : spindle.Trim(), token);
            if (chain == null) return NoComponent(cid);
            var reply = new StringBuilder();
            for (int i = 0; i < chain.Steps.Count; i++)
            {
                var step = chain.Steps[i];
                reply.AppendLine($"{i + 1}. {Replies.Line(step.Component)} (+{step.Alternatives} other choices)");
            }
            // which spindle, where the site says: "mounts in a HSK63 spindle"
            bool named = WorkflowTools.NamesInterface(chain);
            if (await WorkflowTools.PublishesNoInterface(api, cid, chain, token))
                return WorkflowTools.InterfaceNotPublished + ": check_fit cannot tell for this part.";
            if (chain.Steps.Count == 0 && chain.ReachesSpindle)
                return "This component mounts directly" + (chain.StoppedBecause is { } mount && mount.StartsWith("mounts in ")
                    ? mount["mounts".Length..] : " in the machine") + ".";
            reply.Append(!chain.ReachesSpindle ? "Stopped: " + chain.StoppedBecause
                : named ? $"Reaches the spindle: {chain.StoppedBecause}."
                : $"Spindle not named: the chain ends at {chain.Steps[^1].Component.Name}, which publishes no spindle interface.");
            // the site takes a chain of parts that all go into a kit where one exists: a part that cannot means none does
            if (chain.ReachesSpindle && named && chain.Steps.Any(st => !st.Component.Pullable))
                reply.AppendLine().Append("NOTE: no chain of parts that all go into a kit reaches it - a kit built from " +
                                          "this one leaves out the parts marked 'cannot go into a kit'.");
            return reply.ToString();
        });

    [McpServerTool(Name = "check_fit", ReadOnly = true), Description(
        "Checks a hand-picked set of components before building it: which of them takes which, by the connections their " +
        "makers publish. Of a part that publishes none it says so: that is not a misfit. 2 to 50 ids.")]
    public Task<string> CheckFit([Description("The components' ids")] string[] componentIds) =>
        Replies.WithToken(tokens, async token =>
        {
            if (componentIds.Length is < 2 or > MaxFitIds) return $"ERROR: check_fit takes 2 to {MaxFitIds} component ids";
            var (ids, bad) = Ids.All(componentIds);
            if (bad != null) return Ids.NotAComponent(bad);
            var takes = await api.GetAcceptsAmong(ids, token);
            var names = await NamesOf(ids, token);
            var counts = await WorkflowTools.TryGetCounts(api, ids, token);
            var reply = new StringBuilder();
            var fitting = new HashSet<string>();
            foreach (var (holder, taken) in takes)
                foreach (var part in taken)
                {
                    reply.AppendLine($"{names.GetValueOrDefault(holder) ?? holder} takes {names.GetValueOrDefault(part) ?? part}");
                    fitting.Add(holder);
                    fitting.Add(part);
                }
            // The site finds nothing that holds a part without a published connection, whatever holds it: only the
            // others are judged, and only against each other. It counts none for an id it does not know either, so
            // where the question what an id names got no answer, only a pair or a connection shows that there is a part.
            bool? Publishes(string id) => counts != null && counts.TryGetValue(id, out var n) ? n.Connected : null;
            var asked = ids.Distinct().ToList();
            var gone = asked.Where(i => names.TryGetValue(i, out var name) && name == null).ToList();
            var judged = asked.Except(gone).Where(i => Publishes(i) == true).ToList();
            var unknown = asked.Except(gone).Where(i => Publishes(i) == false && (names.ContainsKey(i) || fitting.Contains(i))).ToList();
            var alone = judged.Where(i => !fitting.Contains(i)).ToList();
            var open = asked.Except(gone).Except(judged).Except(unknown).Where(i => !fitting.Contains(i)).ToList();
            string Listed(IEnumerable<string> of) => string.Join(", ", of.Select(i => $"{names.GetValueOrDefault(i)} [id {i}]".TrimStart()));
            if (fitting.Count == 0 && judged.Count == asked.Count)
                reply.AppendLine("None of these fits another by their published connections.");
            if (alone.Count > 0 && judged.Count > 1)
                reply.AppendLine("Fit with none of the others by their published connections: " + Listed(alone));
            else if (alone.Count > 0 && asked.Count > 1)
                reply.AppendLine("Only this one is known to publish its interface, so whether it goes with one of the others is not known: "
                                 + Listed(alone));
            if (unknown.Count > 0)
                reply.AppendLine("Interface not published, so whether one of the others holds it is not known: "
                                 + $"{Listed(unknown)}. {WorkflowTools.HolderBySize}.");
            if (open.Count > 0)
                reply.AppendLine($"No answer from the site, so whether it goes with one of the others is not known: {Listed(open)}. Ask check_fit again.");
            if (gone.Count > 0) reply.AppendLine($"Not found: {string.Join(", ", gone)} - {WrongOrClosed}");
            return reply.ToString().TrimEnd();
        });

    [McpServerTool(Name = "save_component_file"), Description(
        "Saves a component's supplier STEP model, dimensioned drawing or photo, named after the component, and says " +
        "where it is.")]
    public Task<string> SaveComponentFile(
        [Description("The component's id")] string id,
        [Description("model, drawing or picture")] string kind = "model",
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null) =>
        Replies.WithToken(tokens, async token =>
        {
            _files.Check(folder);
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            ComponentFileKind? fileKind = kind switch
            {
                "model" => ComponentFileKind.Model,
                "drawing" => ComponentFileKind.Drawing,
                "picture" => ComponentFileKind.Picture,
                _ => null,
            };
            if (fileKind == null) return "ERROR: kind is model, drawing or picture";
            var detail = await api.GetComponent(cid, token);
            if (detail == null) return NoComponent(cid);
            string name = detail.Component.Name;
            var file = await api.GetComponentFile(cid, fileKind.Value, token);
            if (file == null) return $"ERROR: {name} has no {kind} on tools.encycam.com";
            string imageExtension = file.Bytes is [0x89, 0x50, 0x4e, 0x47, ..] ? ".png" : ".jpg";
            string fileName = fileKind switch
            {
                ComponentFileKind.Model => name + ".stp",
                ComponentFileKind.Drawing => name + " - drawing" + imageExtension,
                _ => name + " - photo" + imageExtension,
            };
            return _files.Deliver(file with { FileName = fileName }, folder);
        });

    /** Whether a part goes into nothing only because its maker names no connection: "goes into 0" would say that no holder fits. */
    private async Task<bool> NamesNoConnection(string id, Compat compat, string token) =>
        compat.PlugsIntoTotal == 0 && string.IsNullOrWhiteSpace(compat.PlugKey)
        && (await WorkflowTools.Unpublished(api, [id], token)).Count > 0;

    private const string WrongOrClosed = "the id is wrong or it is in a catalogue this account cannot see";

    private static string NoComponent(string id) => $"ERROR: no component {id} - {WrongOrClosed}";

    private static void Side(string title, long total, IReadOnlyList<Component> parts, int shown, StringBuilder reply)
    {
        int listed = Math.Min(shown, parts.Count);
        reply.AppendLine($"{title} {total}" + (total > listed ? $" (first {listed}):" : ":"));
        foreach (var c in parts.Take(listed)) reply.AppendLine("  " + Replies.Line(c));
    }

    /** A JSON value as a person reads it: a string without its quotes, anything else as JSON. */
    private static string Text(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? "";

    /** The names of the ids, eight lookups at a time: null for an id that names nothing, and no entry where the site did not answer. */
    private async Task<Dictionary<string, string?>> NamesOf(IReadOnlyList<string> ids, string token)
    {
        using var gate = new SemaphoreSlim(8);
        var lookups = ids.Distinct().Select(async id =>
        {
            await gate.WaitAsync();
            try { return (id, name: (await api.GetComponent(id, token))?.Component.Name, answered: true); }
            catch (Exception e) when (e is ToolsHttpException or HttpRequestException or TaskCanceledException) { return (id, name: null, answered: false); }
            finally { gate.Release(); }
        });
        return (await Task.WhenAll(lookups)).Where(x => x.answered).ToDictionary(x => x.id, x => x.name);
    }
}
