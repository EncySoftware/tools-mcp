using System.ComponentModel;
using System.Globalization;
using System.Text;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>A tool kept built, as an agent names it: its parts in any order, put in the order they fit.</summary>
public record AssemblyInput(
    [property: Description("Its parts by component id, in any order: they are put in the order they fit, the machine end first")]
    string[] ComponentIds,
    [property: Description("A custom drill or end mill as its cutter, at the cutting end")] CustomToolInput? CustomTool = null,
    [property: Description("Its T number, e.g. T12")] string? Number = null,
    [property: Description("Where it stands: machine, magazine pocket, turret station")] string? Place = null,
    [property: Description("MAIN or SUB, the spindle it works on")] string? Spindle = null,
    [property: Description("Measured gauge length, mm: from where the holder mounts in the spindle to the tip")]
    double? GaugeLengthMm = null,
    [property: Description("A name; the cutter's when left out")] string? Name = null,
    [property: Description("Measured setup and intended uses, with measurement sources")] ShelfSetup? Setup = null);

/// <summary>
/// The person's libraries on tools.encycam.com: shelves of tools in their account, which ENCY opens through the
/// Tools catalogue extension. This is where what an agent finds is meant to end up.
/// </summary>
[McpServerToolType]
public class LibraryTools(IToolsApi api, TokenProvider tokens, IFileSink? files = null)
{
    private const string InsertsFollow = " An insert goes with the nearest tool before it that takes it: put each insert right after its tool "
        + "in componentIds";

    /** Where a saved file goes: the person's disk at home, a link on the hosted server. */
    private readonly IFileSink _files = files ?? LocalFiles.Instance;

    private static string ItemCount(int count) => count == 1 ? "1 item" : $"{count} items";

    [McpServerTool(Name = "list_libraries", ReadOnly = true), Description(
        "The person's libraries: each with its id, how many items it holds and how many of them are gone from the catalogue.")]
    public Task<string> ListLibraries() => Replies.WithToken(tokens, async token =>
    {
        var libraries = await api.ListLibraries(token);
        if (libraries.Count == 0) return "No libraries yet - create_library makes one.";
        return string.Join("\n", libraries.Select(l =>
            $"{l.Name} [id {l.Id}]{(l.Shared ? $" (shared, {l.Role})" : "")} - {ItemCount(l.ItemCount)} ({l.MissingCount} gone from the catalogue), updated "
            + l.UpdatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    });

    [McpServerTool(Name = "show_library", ReadOnly = true), Description(
        "What a library holds, item by item, marking any the supplier has since withdrawn from the catalogue.")]
    public Task<string> ShowLibrary([Description("The library's id, from list_libraries")] string id) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            var library = await api.GetLibrary(lid, token);
            return library == null ? NoLibrary(lid) : Contents(library);
        });

    [McpServerTool(Name = "create_library"), Description(
        "Creates a library in the person's account, empty or with components and custom tools in it. A library of " +
        "the same name stops it unless force=true: add_to_library adds to the one there is." + InsertsFollow + ".")]
    public Task<string> CreateLibrary(
        [Description("The library's name")] string name,
        [Description("Components to put in it, by id; only ones that can go into a kit")] string[]? componentIds = null,
        [Description("Custom drills and end mills to put in it")] CustomToolInput[]? customTools = null,
        [Description("Create it even beside a library of the same name")] bool force = false) =>
        Replies.WithToken(tokens, async token =>
        {
            var (entries, refused) = Entries(componentIds, customTools);
            if (refused != null) return refused;
            if (!force)
            {
                var storedName = StoredName(name) ?? "My library";
                var same = (await api.ListLibraries(token)).FirstOrDefault(l =>
                    string.Equals(l.Name.Trim(), storedName, StringComparison.OrdinalIgnoreCase));
                if (same != null)
                    return $"ERROR: you already have a library named '{same.Name}' [id {same.Id}] - add_to_library adds to it; "
                           + "force=true makes a second one";
            }
            var library = await api.CreateLibrary(name, entries, token);
            var reply = new StringBuilder($"Created '{library.Name}' [id {library.Id}] with {ItemCount(library.Items.Count)}.");
            var notes = InsertsWithNoTool(library).ToList();
            foreach (var note in notes) reply.AppendLine().Append("  NOTE: " + note);
            if (notes.Count > 0) reply.AppendLine();
            else reply.Append(' ');
            return reply.Append(Replies.InEncy).ToString();
        });

    [McpServerTool(Name = "add_to_library"), Description(
        "Adds components (by id), custom tools and assemblies - tools kept built, with their T number, place, spindle and " +
        "gauge length - to a library, keeping what it holds; a component that stands loose there already is not added twice. " +
        "Only components that can go into a kit (find_components buildableOnly=true)." + InsertsFollow +
        ", and name the tool again where the library has it loose already (it is not added twice). A saved assembly takes no " +
        "part afterwards: for an insert in one, keep it anew with all its parts and the insert, and with its number, place, " +
        "spindle, gauge length, setup and name (create_assembly), and take the old one out (remove_from_library).")]
    public Task<string> AddToLibrary(
        [Description("The library's id")] string id,
        [Description("Components to add, by id")] string[]? componentIds = null,
        [Description("Custom drills and end mills to add")] CustomToolInput[]? customTools = null,
        [Description("Assemblies to add: each a tool as it stands built at the machine")] AssemblyInput[]? assemblies = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            var (entries, refused) = Entries(componentIds, customTools);
            if (refused != null) return refused;
            var (built, notes, wrong) = await Assemblies(assemblies, token);
            if (wrong != null) return wrong;
            entries.AddRange(built);
            if (entries.Count == 0) return "ERROR: name at least one component id, custom tool or assembly to add";
            var before = await api.GetLibrary(lid, token);
            if (before == null) return NoLibrary(lid);
            if (OnlyToRead(before)) return ReadNotChange;
            var after = await api.AddToLibrary(lid, entries, token, before.Revision);
            var reply = new StringBuilder($"'{after.Name}' [id {after.Id}] now holds {ItemCount(after.Items.Count)} (was {before.Items.Count}).");
            foreach (var item in after.Items.Where(i => i.Assembly != null).TakeLast(built.Count))
                reply.AppendLine().Append("  " + Assembly(item));
            foreach (var note in notes.Concat(InsertsWithNoTool(after)))
                reply.AppendLine().Append("  NOTE: " + note);
            return reply.AppendLine().Append(Replies.InEncy).ToString();
        });

    [McpServerTool(Name = "create_assembly"), Description(
        "Keeps a tool as it stands built at the machine - cutter in collet in chuck - on a library as one item: its parts " +
        "in the order they fit (worked out, the machine end first), its T number, where it stands, the spindle it works " +
        "on (MAIN or SUB) and its measured gauge length. ENCY then takes the library's assemblies as built, numbered " +
        "tools: export_tool_list, or the Tools button of the Tools catalogue extension.")]
    public Task<string> CreateAssembly(
        [Description("The library's id")] string id,
        [Description("Its parts by component id, in any order")] string[] componentIds,
        [Description("A custom drill or end mill as its cutter, at the cutting end")] CustomToolInput? customTool = null,
        [Description("Its T number, e.g. T12")] string? number = null,
        [Description("Where it stands: machine, magazine pocket, turret station")] string? place = null,
        [Description("MAIN or SUB, the spindle it works on")] string? spindle = null,
        [Description("Measured gauge length, mm: from where the holder mounts in the spindle to the tip")] double? gaugeLengthMm = null,
        [Description("A name; the cutter's when left out")] string? name = null,
        [Description("Measured setup and intended uses, including sources")] ShelfSetup? setup = null) =>
        AddToLibrary(id, assemblies: [new AssemblyInput(componentIds, customTool, number, place, spindle, gaugeLengthMm, name, setup)]);

    [McpServerTool(Name = "export_tool_list"), Description(
        "Saves a library's assemblies as ENCY's tool list (.tom): each assembly one tool, built and numbered, reaching as " +
        "far as measured. ENCY reads its numbers in the units of the project it is opened in: give units inch for an inch project. " +
        "In ENCY: Tools, Load existing tool list.")]
    public Task<string> ExportToolList(
        [Description("The library's id")] string id,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        [Description("The units of the sizes in the file, mm (default) or inch: those of the ENCY project it is meant for")] string? units = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            _files.Check(folder);
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            if (AskedUnits(units) is not { } asked) return WrongUnits;
            var export = await api.ExportToolList(lid, token, cancellationToken, Named(asked));
            if (ToolFileUnits.Of(export.File) != asked) return NoFile(export.File, asked);
            string counts = (export.Exported, export.LeftOut) switch
            {
                (var saved, { Why.Length: > 0 } left) => (saved is int n ? $"Exported {n} of {n + left.Count} assemblies. " : "")
                    + BuildTools.NotInTheFile(left, one: "assembly", many: "assemblies").TrimEnd(),
                (int saved, { Count: var omitted }) => $"Exported {saved} of {saved + omitted} assemblies; {omitted} omitted.",
                (_, { Count: var omitted }) => $"{omitted} assemblies omitted.",
                _ => "The server did not report how many assemblies were exported."
            };
            return $"{_files.Deliver(InItsUnits(export.File, asked), folder)}. {counts} In ENCY: Tools, Load existing tool list. Sizes {SizesAre(asked)}.";
        });

    [McpServerTool(Name = "update_assembly"), Description(
        "Edits a saved assembly in place. Give only the fields to change. The assembly id is in show_library.")]
    public Task<string> UpdateAssembly(string libraryId, string assemblyId, string? number = null,
        string? name = null, string? place = null, [Description("MAIN or SUB; empty to clear")] string? spindle = null,
        [Description("Measured gauge length in mm; zero to clear")] double? gaugeLengthMm = null,
        [Description("Replace the entire measured setup and intended uses. Omit to preserve it. Measurements require a value in mm and a source.")] ShelfSetup? setup = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(libraryId) is not { } lib) return Ids.NotALibrary(libraryId);
            if (Ids.Of(assemblyId) is not { } aid) return $"ERROR: '{assemblyId}' is not an assembly id - see show_library";
            if (number == null && name == null && place == null && spindle == null && gaugeLengthMm == null && setup == null)
                return "ERROR: specify at least one assembly field to change";
            if (gaugeLengthMm is { } g && (!double.IsFinite(g) || g < 0 || g > 1000))
                return "ERROR: gaugeLengthMm must be between 0 and 1000 mm (zero clears it)";
            return await Change(lib, token, async () =>
            {
                var updated = await api.UpdateAssembly(lib, aid, new AssemblyPatch(name, number, place, spindle, gaugeLengthMm, setup), token);
                return "Updated " + Assembly(updated.Items.Single(item => item.Assembly?.Id == aid));
            });
        });

    [McpServerTool(Name="find_shelf_replacements", ReadOnly=true),Description("Find alternatives for a saved component, including withdrawn articles with dimensional snapshots. Results report differences, unverified fields and catalogue pagination. The default diameter tolerance is zero mm.")]
    public Task<string> FindShelfReplacements(string libraryId,string componentId,double diameterToleranceMm=0,int page=0) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(libraryId) is not { } shelf) return Ids.NotALibrary(libraryId);
            if (Ids.Of(componentId) is not { } id) return Ids.NotAComponent(componentId);
            if (!double.IsFinite(diameterToleranceMm) || diameterToleranceMm < 0)
                return "ERROR: diameterToleranceMm must be finite and non-negative";
            if (page < 0) return "ERROR: page must be 0 or greater";
            return (await api.ShelfReplacements(shelf, id, diameterToleranceMm, page, token)).ToJsonString();
        });

    [McpServerTool(Name="check_shelf_assembly_gap", ReadOnly=true),Description("Check the joint after a zero-based part index in a saved assembly, from machine to cutter. Returns recorded connection codes, suggested adapters and where they are on the named shelf.")]
    public Task<string> CheckShelfAssemblyGap(string libraryId,string assemblyId,int after) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(libraryId) is not { } shelf) return Ids.NotALibrary(libraryId);
            if (Ids.Of(assemblyId) is not { } id) return "ERROR: unknown assembly id.";
            if (after < 0) return "ERROR: after must be 0 or greater";
            return (await api.AssemblyGap(shelf, id, after, token)).ToJsonString();
        });

    [McpServerTool(Name = "export_assembly"), Description(
        "Saves one assembly as an ENCY .sc12tool file. ENCY reads its numbers in the units of the project it is opened in: give units " +
        "inch for an inch project. Get the library id and assembly id from list_libraries and show_library.")]
    public Task<string> ExportAssembly(string libraryId, string assemblyId,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        [Description("The units of the sizes in the file, mm (default) or inch: those of the ENCY project it is meant for")] string? units = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(libraryId) is not { } lib) return Ids.NotALibrary(libraryId);
            if (Ids.Of(assemblyId) is not { } aid) return $"ERROR: '{assemblyId}' is not an assembly id - see show_library";
            if (AskedUnits(units) is not { } asked) return WrongUnits;
            _files.Check(folder);
            var file = await api.ExportAssembly(lib, aid, token, cancellationToken, Named(asked));
            if (ToolFileUnits.Of(file) != asked) return NoFile(file, asked);
            // the units after a space: the link of the hosted server stays whole
            return $"{_files.Deliver(InItsUnits(file, asked), folder)} - sizes {SizesAre(asked)}.";
        });

    // ------------------------------------------------------------------ the units of a tool file

    private const string WrongUnits = "ERROR: units must be mm or inch";

    private static string? AskedUnits(string? units) =>
        (string.IsNullOrWhiteSpace(units) ? ToolFileUnits.Millimetres : units.Trim().ToLowerInvariant()) is var asked
        && asked is ToolFileUnits.Millimetres or ToolFileUnits.Inches ? asked : null;

    // millimetres are what the site sends unasked
    private static string? Named(string asked) => asked == ToolFileUnits.Inches ? asked : null;

    private static string NoFile(DownloadedFile file, string asked) => asked == ToolFileUnits.Inches && file.ToolUnits == null
        ? "ERROR: tools.encycam.com gives this file in millimetres only, so nothing was saved: an inch project of ENCY would read every "
            + "size in it as inches."
        : ToolFileUnits.Mismatch(file, asked, "saved");

    /** A file in inches is named as one, beside the one in millimetres; the site names it so itself. */
    private static DownloadedFile InItsUnits(DownloadedFile file, string units)
    {
        const string mark = " (inch)";
        var extension = Path.GetExtension(file.FileName);
        var name = file.FileName[..^extension.Length];
        return units != ToolFileUnits.Inches || name.EndsWith(mark, StringComparison.OrdinalIgnoreCase) ? file
            : file with { FileName = name + mark + extension };
    }

    private static string SizesAre(string units) =>
        $"in {ToolFileUnits.Words(units)}: ENCY reads a tool file in the units of the project it is opened in";

    [McpServerTool(Name = "remove_from_library"), Description(
        "Takes the named items out of a library and keeps every other one as it is: a component by its id, a custom tool " +
        "by its numbers, an assembly by its assembly id (show_library). Only when the person asked to remove these items.")]
    public Task<string> RemoveFromLibrary(
        [Description("The library's id")] string id,
        [Description("Components to take out, by id")] string[]? componentIds = null,
        [Description("Custom tools to take out, by their numbers")] CustomToolInput[]? customTools = null,
        [Description("Assemblies to take out, by their assembly id")] string[]? assemblyIds = null) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            var (entries, refused) = Entries(componentIds, customTools);
            if (refused != null) return refused;
            foreach (var raw in assemblyIds ?? [])
            {
                if (Ids.Of(raw) is not { } aid) return $"ERROR: '{raw}' is not an assembly id - show_library lists them";
                entries.Add(new LibraryEntry(Assembly: new AssemblyEntry([], Id: aid)));
            }
            if (entries.Count == 0) return "ERROR: name at least one component id or custom tool to take out";
            var before = await api.GetLibrary(lid, token);
            if (before == null) return NoLibrary(lid);
            if (OnlyToRead(before)) return ReadNotChange;
            var after = await api.RemoveFromLibrary(lid, entries, token, before.Revision);
            // what was named but not there: a remove that found nothing said nothing, and read as done (final review).
            // The site has the last word: a tap named without its pitch is the coarse one to it, and a fine one stays.
            int Held(Library shelf, LibraryEntry entry) => shelf.Items.Count(item => Holds(item, entry));
            var absent = entries.Where(e => Held(after, e) >= Held(before, e)).Select(e => Describe(e) + Near(before, e)).ToList();
            // Unrelated additions and removals can happen at the same time on a shared shelf.
            int Matches(Library shelf) => shelf.Items.Count(item => entries.Any(e => Holds(item, e)));
            var reply = new StringBuilder($"Removed {Math.Max(0, Matches(before) - Matches(after))}.");
            if (absent.Count > 0) reply.Append(" Not in the library: " + string.Join(", ", absent) + ".");
            return reply.AppendLine().AppendLine(Contents(after)).Append(Replies.InEncy).ToString();
        });

    [McpServerTool(Name = "rename_library"), Description("Renames a library; what it holds stays as it is.")]
    public Task<string> RenameLibrary(
        [Description("The library's id")] string id,
        [Description("The new name")] string name) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            return await Change(lid, token, async () =>
            {
                var library = await api.RenameLibrary(lid, name, token);
                return $"Renamed to '{library.Name}' [id {library.Id}]. " + Replies.InEncy;
            });
        });

    [McpServerTool(Name = "delete_library"), Description(
        "Deletes the library for good. Only when the person explicitly asked to delete this library.")]
    public Task<string> DeleteLibrary([Description("The library's id")] string id) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            var library = await api.GetLibrary(lid, token);
            if (library == null) return NoLibrary(lid);
            if (OnlyToRead(library)) return ReadNotChange;
            if (library.Role == "editor") return "ERROR: you can change this shelf but not delete it - only its owner can";
            await api.DeleteLibrary(lid, token);
            return $"Deleted '{library.Name}'.";
        });

    [McpServerTool(Name = "export_shelf_gtc"), Description(
        "Builds one GTC zip from the catalogue parts in a shelf's saved assemblies, like Tools catalogue → Add to project. Says how many parts it left out and why: loose components are not in it. Gives a download or local file; use import_project_gtc locally or Equipment → Load GTC in ENCY.")]
    public Task<string> ExportShelfGtc(
        [Description("The library's id")] string id,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            _files.Check(folder);
            var shelf = await BuildShelfGtc(api, lid, token, cancellationToken);
            using var package = shelf.Package;
            return $"{await _files.Deliver(package, folder)}. {shelf.Summary} " + BuildTools.GtcHint;
        });

    internal static async Task<(GtcPackage Package, string Summary)> BuildShelfGtc(IToolsApi api, string id, string token, CancellationToken cancel = default)
    {
        var library = await api.GetLibrary(id, token) ?? throw new ArgumentException($"No library {id}.");
        var assemblies = library.Items.Where(i => i.Assembly != null).Select(i => i.Assembly!.Parts
            .Where(p => p.Present && p.Component != null).Select(p => p.Component!).Distinct(StringComparer.OrdinalIgnoreCase).ToList()).ToList();
        var ids = assemblies.SelectMany(a => a).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0)
            throw new ArgumentException("The saved assemblies have no available catalogue components." + NotPackaged(library, ids, 0));
        if (ids.Count > 500) throw new ArgumentException("A GTC package holds at most 500 distinct components.");
        // each assembly's parts, so that each mill gets its own insert; the same parts once
        var together = assemblies.Where(a => a.Count > 0)
            .DistinctBy(a => string.Join(',', a.Order(StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase)
            .ToList<IReadOnlyList<string>>();
        var gtc = await api.BuildGtcPackage(library.Name, ids, token, cancel, together);
        // where the site names the parts it found no place for, with its reasons, they stand in place of our guess at why
        var named = gtc.LeftOutWhy is { Length: > 0 } why ? new LeftOut(gtc.LeftOut, why) : null;
        return (gtc, $"Packaged {ids.Count - gtc.LeftOut}/{ids.Count} catalogue components of its assemblies."
                     + (named == null ? "" : " " + BuildTools.NotInTheFile(named).TrimEnd())
                     + NotPackaged(library, ids, named == null ? gtc.LeftOut : 0) + gtc.ModelNotice);
    }

    /**
     * What of a library is not in its GTC package, and why; nothing where all of it is. Of the parts sent to be packed
     * the site leaves out those with no place in GTC: noPlace counts those it has not named.
     */
    private static string NotPackaged(Library library, IReadOnlyCollection<string> packed, int noPlace)
    {
        var items = library.Items.Concat(library.Items.SelectMany(i => i.Assembly?.Parts ?? [])).ToList();
        int gone = items.Where(i => i.Component != null && !i.Present).Select(i => i.Component!)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int custom = items.Count(i => i.Custom != null);
        int loose = library.Items.Where(i => i.Component != null && i.Present).Select(i => i.Component!)
            .Except(packed, StringComparer.OrdinalIgnoreCase).Count();
        var reasons = new List<string>();
        if (noPlace > 0) reasons.Add($"{noPlace} with no place in GTC (our own components and catalogue rows with no GTC class)");
        if (gone > 0) reasons.Add($"{gone} gone from the catalogue");
        if (custom > 0) reasons.Add($"{custom} custom {(custom == 1 ? "tool" : "tools")}, which GTC does not carry");
        if (loose > 0)
            reasons.Add($"{loose} loose {(loose == 1 ? "component, which is" : "components, which are")} in no assembly "
                        + "(build_gtc_package packs components by id)");
        return reasons.Count == 0 ? "" : " Left out: " + string.Join("; ", reasons) + ".";
    }

    [McpServerTool(Name = "export_library"), Description(
        "Saves a library as one .mKit file and says where it is - for when the person wants a file rather than opening " +
        "the library in ENCY through the extension.")]
    public Task<string> ExportLibrary(
        [Description("The library's id")] string id,
        [Description("Folder to save into; by default Downloads\\ENCY tools")] string? folder = null,
        CancellationToken cancellationToken = default) =>
        Replies.WithToken(tokens, async token =>
        {
            _files.Check(folder);
            if (Ids.Of(id) is not { } lid) return Ids.NotALibrary(id);
            var export = await api.ExportLibrary(lid, token, cancellationToken);
            string missing = export.Missing switch
            {
                null => "The server did not report whether any part is missing from the file. ",
                0 => "",
                1 => "1 part is gone from the catalogue and is not in the file (show_library marks it). ",
                var n => $"{n} parts are gone from the catalogue and are not in the file (show_library marks them). ",
            };
            return $"{_files.Deliver(export.File, folder)}. {missing}{BuildTools.NotInTheFile(export.LeftOut, more: export.Missing > 0)}"
                   + BuildTools.ImportHint;
        });

    /** The items to put in or take out, with every component id as the server spells it - or why there are none. */
    private static (List<LibraryEntry> Entries, string? Refused) Entries(string[]? componentIds, CustomToolInput[]? customTools)
    {
        var (ids, bad) = Ids.All(componentIds);
        if (bad != null) return ([], Ids.NotAComponent(bad));
        var entries = ids.Select(c => new LibraryEntry(Component: c))
            .Concat((customTools ?? []).Select(t => new LibraryEntry(Custom: t.ToCustomTool())))
            .ToList();
        return (entries, null);
    }

    /**
     * The assemblies as they are saved: each one's parts put in the order they fit - a part nothing else here takes
     * starts the chain, then each takes the next, as the site's «Your assembly» draws them - and a custom cutter at the
     * cutting end; with a note wherever two parts next to each other do not fit. Or why one cannot be saved.
     */
    private async Task<(List<LibraryEntry> Entries, List<string> Notes, string? Refused)> Assemblies(
        AssemblyInput[]? assemblies, string token)
    {
        var entries = new List<LibraryEntry>();
        var notes = new List<string>();
        foreach (var a in assemblies ?? [])
        {
            var (ids, bad) = Ids.All(a.ComponentIds);
            if (bad != null) return ([], [], Ids.NotAComponent(bad));
            ids = ids.Distinct().ToList();
            if (ids.Count == 0 && a.CustomTool == null) return ([], [], "ERROR: an assembly needs at least one part");
            if (ids.Count + (a.CustomTool == null ? 0 : 1) > 20)
                return ([], [], "ERROR: an assembly is 1 to 20 parts");
            string? spindle = string.IsNullOrWhiteSpace(a.Spindle) ? null : a.Spindle.Trim().ToUpperInvariant();
            if (spindle is not (null or "MAIN" or "SUB"))
                return ([], [], $"ERROR: a spindle is MAIN or SUB, not '{a.Spindle}'");
            if (a.GaugeLengthMm is { } g && (!double.IsFinite(g) || g <= 0 || g > 1000))
                return ([], [], "ERROR: gaugeLengthMm is more than 0 and up to 1000 mm");
            var takes = ids.Count > 1
                ? await api.GetAcceptsAmong(ids, token)
                : new Dictionary<string, IReadOnlyList<string>>();
            var ordered = OrderChain(ids, takes);
            for (int i = 1; i < ordered.Count; i++)
                if (!Takes(takes, ordered[i - 1], ordered[i]))
                    notes.Add($"{a.Number ?? a.Name ?? "the assembly"}: {ordered[i - 1]} and {ordered[i]} do not fit each " +
                              "other - something is missing between them (what_fits shows what goes there)");
            var parts = ordered.Select(c => new LibraryEntry(Component: c)).ToList();
            if (a.CustomTool != null) parts.Add(new LibraryEntry(Custom: a.CustomTool.ToCustomTool()));
            entries.Add(new LibraryEntry(Assembly: new AssemblyEntry(parts, a.Name, a.Number, a.Place, spindle, a.GaugeLengthMm, Setup:a.Setup)));
        }
        return (entries, notes, null);
    }

    private static bool Takes(IReadOnlyDictionary<string, IReadOnlyList<string>> takes, string holder, string part) =>
        takes.TryGetValue(holder, out var taken) && taken.Contains(part);

    /** Parts in the order they assemble, the machine end first. */
    internal static List<string> OrderChain(IReadOnlyList<string> ids, IReadOnlyDictionary<string, IReadOnlyList<string>> takes)
    {
        var ordered = new List<string>();
        var rest = ids.Distinct().ToList();
        while (rest.Count > 0)
        {
            var head = rest.FirstOrDefault(c => !rest.Any(o => o != c && Takes(takes, o, c))) ?? rest[0];
            ordered.Add(head);
            rest.Remove(head);
            var current = head;
            while (rest.FirstOrDefault(c => Takes(takes, current, c)) is { } next)
            {
                ordered.Add(next);
                rest.Remove(next);
                current = next;
            }
        }
        // Keep the usual order for a simple chain, or the labelled gaps when no complete chain exists.
        if (ordered.Zip(ordered.Skip(1)).All(pair => Takes(takes, pair.First, pair.Second)))
            return ordered;
        return CompleteChain(ordered, takes) ?? ordered;
    }

    private static List<string>? CompleteChain(List<string> parts, IReadOnlyDictionary<string, IReadOnlyList<string>> takes)
    {
        // The API accepts at most 20 parts. Each mask describes the unused parts, each bit within
        // failed[mask] a last part from which those remaining parts cannot form a chain.
        int count = parts.Count;
        var next = new int[count];
        for (int i = 0; i < count; i++)
            for (int j = 0; j < count; j++)
                if (i != j && Takes(takes, parts[i], parts[j])) next[i] |= 1 << j;

        int all = (1 << count) - 1;
        int possibleHeads = all & ~next.Aggregate(0, (mask, edges) => mask | edges);
        if (System.Numerics.BitOperations.PopCount((uint)possibleHeads) > 1 || next.Count(edges => edges == 0) > 1)
            return null;
        var failed = new int[all + 1];
        var path = new int[count];
        bool Finish(int index, int last, int remaining)
        {
            path[index] = last;
            if (remaining == 0) return true;
            if ((failed[remaining] & (1 << last)) != 0) return false;
            for (int choices = remaining & next[last]; choices != 0; choices &= choices - 1)
            {
                int candidate = System.Numerics.BitOperations.TrailingZeroCount((uint)choices);
                if (Finish(index + 1, candidate, remaining ^ (1 << candidate))) return true;
            }
            failed[remaining] |= 1 << last;
            return false;
        }

        for (int head = 0; head < count; head++)
            if ((possibleHeads == 0 || (possibleHeads & (1 << head)) != 0) && Finish(0, head, all ^ (1 << head)))
                return path.Select(i => parts[i]).ToList();
        return null;
    }

    /** KitNames.libraryName and CustomSpec.checked discard ASCII controls and keep at most 80 characters. */
    private static string? StoredName(string? name)
    {
        if (name == null) return null;
        var clean = new string(name.Where(c => c >= ' ' && c != 127).ToArray()).Trim(' ');
        return clean.Length == 0 ? null : clean[..Math.Min(80, clean.Length)].TrimEnd(' ');
    }

    /** Match a custom tool by family, diameter, length and any optional fields supplied for removal. */
    private static bool Holds(LibraryItem item, LibraryEntry named)
    {
        if (named.Assembly?.Id is { } aid) return item.Assembly?.Id == aid;
        if (named.Component != null) return item.Component == named.Component;
        if (named.Custom is not { } n || item.Custom is not { } s) return false;
        return n.Family == s.Family && n.DiameterMm == s.DiameterMm && n.LengthMm == s.LengthMm
               && (StoredName(n.Name) is not { } name || name == s.Name)
               && (n.ShankDiameterMm == null || n.ShankDiameterMm == s.ShankDiameterMm)
               && (n.CornerRadiusMm == null || n.CornerRadiusMm == (s.CornerRadiusMm ?? 0))
               && (n.AngleDeg == null || n.AngleDeg == StoredAngle(s))
               && (n.PitchMm == null || n.PitchMm == s.PitchMm);
    }

    /** The site compares an explicit angle with CustomSpec.angle(), even when it stored no angleDeg. */
    private static double? StoredAngle(CustomTool tool) => tool.AngleDeg ?? (tool.Family switch
    {
        "drill" => 118d,
        "spot" or "center" or "countersink" or "chamfer" => 90d,
        _ => (double?)null
    });

    /** What on the shelf may have been meant by a name that took nothing out, so that the next call can name it. */
    private static string Near(Library library, LibraryEntry named)
    {
        if (named.Component is { } part)
        {
            var built = library.Items.Where(i => i.Assembly?.Parts.Any(p => p.Component == part) == true).Select(i => i.Assembly!.Id).ToList();
            return built.Count == 0 ? "" : $" (a part of assembly id {string.Join(", ", built)}, which comes out whole)";
        }
        if (named.Custom is not { } n) return "";
        var near = library.Items.Select(i => i.Custom).OfType<CustomTool>()
            .Where(t => t.Family == n.Family && Math.Abs(t.DiameterMm - n.DiameterMm) <= 0.5)
            .OrderBy(t => Math.Abs(t.DiameterMm - n.DiameterMm)).Take(5).Select(Custom).ToList();
        return near.Count == 0 ? "" : $" (near it: {string.Join("; ", near)} - give all the numbers of the one that is meant)";
    }

    private static string Describe(LibraryEntry entry) =>
        entry.Assembly?.Id is { } aid ? "assembly " + aid : entry.Custom is { } t ? Custom(t) : entry.Component!;

    /** An assembly as one line: its number and name, its parts from the machine down with their ids, where it stands, its id. */
    private static string Assembly(LibraryItem item)
    {
        var a = item.Assembly!;
        var text = new StringBuilder();
        if (a.Number != null) text.Append(a.Number + " ");
        text.Append(item.Name + ": " + string.Join(" -> ", a.Parts.Select(p => p.Custom is { } c ? Custom(c) : $"{PartName(p)} [id {p.Component}]")));
        if (a.Place != null) text.Append(" · " + a.Place);
        if (a.Spindle != null) text.Append($" · {a.Spindle} spindle");
        if (a.GaugeLengthMm is { } g) text.Append($" · gauge {Replies.Mm(g)} mm");
        if (a.Setup is { } setup) {
            if (setup.Machine != null) text.Append($" · machine {setup.Machine}");
            if (setup.Stickout is { } s) text.Append($" · stickout {Replies.Mm(s.Mm)} mm ({s.Source})");
            if (setup.ClampingDepth is { } d) text.Append($" · clamping depth {Replies.Mm(d.Mm)} mm ({d.Source})");
            foreach(var use in setup.Applications ?? []) text.Append($" · {use.Operation} {use.Material}");
        }
        text.Append($" [assembly id {a.Id}]");
        if (!item.Present) text.Append(" - a part is GONE from the catalogue");
        return text.ToString();
    }

    private static string Custom(CustomTool t)
    {
        var text = new StringBuilder($"custom {t.Family} Ø{Replies.Mm(t.DiameterMm)} L {Replies.Mm(t.LengthMm)} mm");
        if (t.ShankDiameterMm is { } shank) text.Append($", shank Ø{Replies.Mm(shank)} mm");
        if (t.CornerRadiusMm is { } r) text.Append($", R{Replies.Mm(r)}");
        if (t.AngleDeg is { } a) text.Append($", {Replies.Mm(a)} deg");
        if (t.PitchMm is { } p) text.Append($", pitch {Replies.Mm(p)} mm");
        if (t.Name != null) text.Append($" ({t.Name})");
        return text.ToString();
    }

    private static string NoLibrary(string id) => $"ERROR: no library {id}";

    private const string ReadNotChange = "ERROR: you can read this shelf but not change it - create_library makes one of your own";

    /** Shared with the person for reading. The site refuses a change to it with "library not found", as if they did not see it. */
    private static bool OnlyToRead(Library library) => library.Role is not (null or "owner" or "editor");

    /** A change to a library nobody has read here yet: where the site finds none to change, it is read to say why. */
    private async Task<string> Change(string id, string token, Func<Task<string>> change)
    {
        try { return await change(); }
        catch (ToolsHttpException e) when (e.Status == 404)
        {
            var library = await api.GetLibrary(id, token);
            if (library == null) return NoLibrary(id);
            if (OnlyToRead(library)) return ReadNotChange;
            throw;
        }
    }

    private static string PartName(LibraryItem item)
    {
        if (item.Reference is not { } r) return item.Name ?? "";
        var text = new StringBuilder($"{item.Name} [article {r.Article}]");
        if (r.OverallMm is double o) text.Append($", overall {Replies.Mm(o)} mm");
        if (r.CornerRadiusMm is double rad) text.Append($", corner R{Replies.Mm(rad)} mm");
        if (r.UsableMm is double u) text.Append($", usable {Replies.Mm(u)} mm");
        else if (r.OutsideShankMm is double l) text.Append($", overall minus shank {Replies.Mm(l)} mm (calculated)");
        return text.ToString();
    }

    private static string Contents(Library library)
    {
        var reply = new StringBuilder($"'{library.Name}' [id {library.Id}]{(library.Shared ? $" (shared, {library.Role})" : "")} holds {ItemCount(library.Items.Count)}:");
        foreach (var item in library.Items)
        {
            reply.AppendLine();
            if (item.Assembly != null)
            {
                reply.Append("  " + Assembly(item));
                continue;
            }
            if (item.Custom is { } t)
            {
                reply.Append("  " + Custom(t));
                continue;
            }
            reply.Append($"  {PartName(item)} - {item.KitName ?? item.Kit}");
            if (item.DiameterMm is { } d) reply.Append($", Ø{Replies.Mm(d)} mm");
            if (item.Reference?.OverallMm == null && item.LengthMm is { } l) reply.Append($", L {Replies.Mm(l)} mm");
            reply.Append($" [id {item.Component}]");
            if (!item.Present) reply.Append(" - GONE from the catalogue");
        }
        foreach (var note in InsertsWithNoTool(library))
            reply.AppendLine().Append("  NOTE: " + note);
        return reply.ToString();
    }

    /**
     * A note for each loose insert that goes with no tool: the tool it is meant for keeps its maker's size, and nothing else
     * says so. An older site does not say which rows are inserts, and nothing is said of them. Nor of the inserts that stand
     * after a loose tool that is gone from the catalogue: on a shared shelf a tool the reader may not see reads so, the insert
     * may be its, and moved after another it would be lost to it.
     */
    private static IEnumerable<string> InsertsWithNoTool(Library library)
    {
        bool gone = false; // whether a loose row before that is no insert is gone
        foreach (var item in library.Items)
            if (!item.IsInsert) gone |= !item.Present && item.Assembly == null;
            else if (item.Seat != null && item.Tool == null && !gone)
                yield return $"insert {item.Name} [id {item.Component}] goes with no tool - "
                    + "to give it one, take it out (remove_from_library) and put it back right after its tool (add_to_library)";
    }
}
