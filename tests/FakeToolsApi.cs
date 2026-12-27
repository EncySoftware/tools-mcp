using System.Collections.Concurrent;
using ToolsMcp;

/** tools.encycam.com in memory: results set per method, a failure per method, and every call with the token it carried. */
internal sealed class FakeToolsApi : IToolsApi
{
    public Task<System.Text.Json.Nodes.JsonObject> ShelfReplacements(string library,string component,double tolerance,int page,string token) { Saw(nameof(ShelfReplacements),token); return Task.FromResult(new System.Text.Json.Nodes.JsonObject()); }
    public Task<System.Text.Json.Nodes.JsonObject> AssemblyGap(string library,string assembly,int after,string token) { Saw(nameof(AssemblyGap),token); return Task.FromResult(new System.Text.Json.Nodes.JsonObject()); }
    public Task<System.Text.Json.Nodes.JsonObject> ReviewCutting(string id,CuttingPass context,string token)
    { Saw(nameof(ReviewCutting),token); return Task.FromResult(new System.Text.Json.Nodes.JsonObject()); }
    public Task<System.Text.Json.Nodes.JsonObject> SavePersonalCutting(string id,PersonalCuttingInput input,string token)
    { Saw(nameof(SavePersonalCutting),token); return Task.FromResult(new System.Text.Json.Nodes.JsonObject()); }
    public Task<System.Text.Json.Nodes.JsonObject> FindOperationTools(OperationBrief brief, string token)
    {
        Saw(nameof(FindOperationTools), token);
        LastBrief = brief;
        if (OperationError is { } error) throw error;
        return Task.FromResult(OperationAnswer?.DeepClone().AsObject() ?? new System.Text.Json.Nodes.JsonObject());
    }
    /** What the last search of an operation asked for. */
    public OperationBrief? LastBrief { get; private set; }
    /** What find_tools_for_operation throws, when a test sets it: the site's refusal. */
    public ToolsHttpException? OperationError { get; set; }
    /** What find_tools_for_operation answers, when a test sets it. */
    public System.Text.Json.Nodes.JsonObject? OperationAnswer { get; set; }
    public Task<System.Text.Json.Nodes.JsonObject> FindDrills(double diameterMm, double depthMm, string bottom, double breakthroughMm, string material, int page, int size, string token, string? spindle = null)
    { Saw(nameof(FindDrills), token); return Task.FromResult(new System.Text.Json.Nodes.JsonObject()); }
    public Task<System.Text.Json.Nodes.JsonObject> FindMills(string operation,double widthMm,double depthMm,double? innerRadiusMm,string material,string? spindle,int page,int size,string token)
    { Saw(nameof(FindMills),token); return Task.FromResult(new System.Text.Json.Nodes.JsonObject()); }
    public Task<DownloadedFile> ExportMill(string componentId,string? libraryId,string? assemblyId,string token,CancellationToken cancel=default,string? units=null) => throw new NotSupportedException();
    public Task<DownloadedFile> ExportDrill(string componentId, string? libraryId, string? assemblyId, string token, CancellationToken cancel = default, string? units = null)
        => throw new NotSupportedException();

    public string Site => "https://tools.test";

    public ConcurrentQueue<(string Method, string Token)> Calls { get; } = new();
    /** A method's name → the refusal, or the lost connection, it answers with. */
    public Dictionary<string, Exception> Fail { get; } = new();
    public bool Called(string method) => Calls.Any(c => c.Method == method);

    private void Saw(string method, string token)
    {
        Calls.Enqueue((method, token));
        if (Fail.TryGetValue(method, out var e)) throw e;
    }

    // ------------------------------------------------------------------ account and kits
    public Account Me { get; set; } = new("sub-alice", "alice", "alice@example.com");
    public List<KitSummary> Kits { get; } = new();
    public Dictionary<string, KitDetail> KitDetails { get; } = new();
    public Dictionary<string, long> Downloads { get; } = new();
    public Dictionary<string, DownloadedFile> KitFiles { get; } = new();

    /** When set, /me answers by the token - whose it is - after whatever wait the test puts in. */
    public Func<string, Task<Account>>? MeFor { get; set; }

    public async Task<Account> GetMe(string token)
    {
        Saw(nameof(GetMe), token);
        return MeFor != null ? await MeFor(token) : Me;
    }

    public Task<IReadOnlyList<KitSummary>> ListKits(string? query, string? discipline, int? encyVersion, string token)
    {
        Saw(nameof(ListKits), token);
        return Task.FromResult<IReadOnlyList<KitSummary>>(Kits);
    }

    public Task<KitDetail?> GetKit(string slug, string token)
    {
        Saw(nameof(GetKit), token);
        return Task.FromResult(KitDetails.GetValueOrDefault(slug));
    }

    public Task<IReadOnlyDictionary<string, long>> GetDownloads(string token)
    {
        Saw(nameof(GetDownloads), token);
        return Task.FromResult<IReadOnlyDictionary<string, long>>(Downloads);
    }

    public Task<DownloadedFile> DownloadKit(string slug, string token)
    {
        Saw(nameof(DownloadKit), token);
        return Task.FromResult(KitFiles[slug]);
    }

    // ------------------------------------------------------------------ search and components
    public ComponentsPage Page { get; set; } = new(0, 0, 20, []);
    public ComponentQuery? LastQuery { get; private set; }
    public Dictionary<string, CompatCounts> Counts { get; } = new();
    public FilterValues Filters { get; set; } = new([], [], [], [], [], new SizeRange(null, null), []);
    public Dictionary<string, ComponentDetail> Components { get; } = new();
    public Dictionary<string, Compat> Compats { get; } = new();
    public Dictionary<string, AssemblyChain> Assemblies { get; } = new();
    public IReadOnlyList<Component> AdapterChain { get; set; } = [];
    public CuttingData? Cutting { get; set; }
    public Dictionary<string, System.Text.Json.Nodes.JsonObject> Analogs { get; } = new();
    public (string Id, double? Tolerance, bool? DifferentMaker, int Page, int Size)? LastAnalogsQuery { get; private set; }
    public System.Text.Json.Nodes.JsonObject BulkLookupAnswer { get; set; } = new();
    /** When set, bulk-lookup answers by the articles of the request, as the site does. */
    public Func<IReadOnlyList<string>, System.Text.Json.Nodes.JsonObject>? BulkLookupFor { get; set; }
    /** When set, what a bulk-lookup waits for before it answers. */
    public Func<Task>? BulkLookupWaits { get; set; }
    public List<IReadOnlyList<string>> BulkRequests { get; } = new();
    public IReadOnlyList<string>? LastBulkArticles { get; private set; }
    public Dictionary<string, System.Text.Json.Nodes.JsonObject> CuttingStats { get; } = new();

    public Task<IReadOnlyList<Component>> GetAdapterChain(string first, string second, string token)
    {
        Saw(nameof(GetAdapterChain), token);
        return Task.FromResult(AdapterChain);
    }
    public Task<CuttingData?> GetCuttingData(string id, string token)
    {
        Saw(nameof(GetCuttingData), token);
        return Task.FromResult(Cutting);
    }
    public Task<System.Text.Json.Nodes.JsonObject?> GetComponentAnalogs(string id, double? diameterToleranceMm,
        bool? differentMaker, int page, int size, string token, CancellationToken cancel = default)
    {
        Saw(nameof(GetComponentAnalogs), token);
        LastAnalogsQuery = (id, diameterToleranceMm, differentMaker, page, size);
        return Task.FromResult(Analogs.GetValueOrDefault(id));
    }
    public async Task<System.Text.Json.Nodes.JsonObject> BulkLookupArticles(IReadOnlyList<string> articles, string token, CancellationToken cancel = default)
    {
        Saw(nameof(BulkLookupArticles), token);
        LastBulkArticles = articles;
        BulkRequests.Add(articles);
        if (BulkLookupWaits != null) await BulkLookupWaits();
        return BulkLookupFor?.Invoke(articles) ?? BulkLookupAnswer;
    }
    public Task<System.Text.Json.Nodes.JsonObject?> GetCuttingStats(string id, string token)
    {
        Saw(nameof(GetCuttingStats), token);
        return Task.FromResult(CuttingStats.GetValueOrDefault(id));
    }
    public Dictionary<string, IReadOnlyList<string>> Accepts { get; } = new();
    public Dictionary<(string Id, ComponentFileKind Kind), DownloadedFile> ComponentFiles { get; } = new();

    public Task<ComponentsPage> FindComponents(ComponentQuery query, string token)
    {
        Saw(nameof(FindComponents), token);
        LastQuery = query;
        return Task.FromResult(Page);
    }

    public Task<IReadOnlyDictionary<string, CompatCounts>> GetCompatCounts(IReadOnlyList<string> ids, string token)
    {
        Saw(nameof(GetCompatCounts), token);
        return Task.FromResult<IReadOnlyDictionary<string, CompatCounts>>(
            ids.Where(Counts.ContainsKey).ToDictionary(id => id, id => Counts[id]));
    }

    public Task<FilterValues> GetFilterValues(ComponentQuery query, string token)
    {
        Saw(nameof(GetFilterValues), token);
        LastQuery = query;
        return Task.FromResult(Filters);
    }

    public Task<ComponentDetail?> GetComponent(string id, string token)
    {
        Saw(nameof(GetComponent), token);
        return Lost.TryGetValue(id, out var e) ? Task.FromException<ComponentDetail?>(e) : Task.FromResult(Components.GetValueOrDefault(id));
    }
    /** An id → the refusal, or the lost connection, that the question what it names ends in. */
    public Dictionary<string, Exception> Lost { get; } = new();

    public Task<Compat?> GetCompat(string id, string token)
    {
        Saw(nameof(GetCompat), token);
        return BeforeCompat == null ? Task.FromResult(Compats.GetValueOrDefault(id)) : Held();

        async Task<Compat?> Held()
        {
            await BeforeCompat(id);
            return Compats.GetValueOrDefault(id);
        }
    }
    /** Runs before a compat answer, where set: a test holds the calls there to count how many run at once, or fails one. */
    public Func<string, Task>? BeforeCompat { get; set; }

    public string? LastSpindle { get; private set; }
    public Func<string, string?, AssemblyChain?>? AssemblyFor { get; set; }

    public Task<AssemblyChain?> GetAssembly(string id, string? spindle, string token)
    {
        Saw(nameof(GetAssembly), token);
        LastSpindle = spindle;
        return Task.FromResult(AssemblyFor != null ? AssemblyFor(id, spindle) : Assemblies.GetValueOrDefault(id));
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetAcceptsAmong(IReadOnlyList<string> ids, string token)
    {
        Saw(nameof(GetAcceptsAmong), token);
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
            ids.Where(Accepts.ContainsKey).ToDictionary(id => id, id => Accepts[id]));
    }

    public Task<DownloadedFile?> GetComponentFile(string id, ComponentFileKind kind, string token)
    {
        Saw(nameof(GetComponentFile), token);
        return Task.FromResult(ComponentFiles.GetValueOrDefault((id, kind)));
    }

    // ------------------------------------------------------------------ builds
    public (string Name, IReadOnlyList<string> Ids, IReadOnlyList<CustomTool> Custom, IReadOnlyList<IReadOnlyList<string>>? Assemblies)? LastBuild { get; private set; }
    public CustomTool? LastCustomTool { get; private set; }

    /** What the next kit leaves out, as the server says it; null from an older one. */
    public LeftOut? KitLeftOut { get; set; }

    public Task<KitExport> BuildKit(string name, IReadOnlyList<string> ids, IReadOnlyList<CustomTool> custom,
                                    string token, CancellationToken cancel = default, IReadOnlyList<IReadOnlyList<string>>? assemblies = null)
    {
        Saw(nameof(BuildKit), token);
        LastBuild = (name, ids, custom, assemblies);
        return Task.FromResult(new KitExport(new DownloadedFile(name + ".mKit", [1, 2, 3]), KitLeftOut));
    }

    public Task<DownloadedFile> BuildCustomTool(CustomTool spec, string token, CancellationToken cancel = default)
    {
        Saw(nameof(BuildCustomTool), token);
        LastCustomTool = spec;
        return Task.FromResult(new DownloadedFile((spec.Name ?? "7.5mm Drill") + ".mKit", [4, 5]));
    }

    /** How many of the picks the next package leaves out, as the server counts them. */
    public int GtcLeftOut { get; set; }
    public (string Name, IReadOnlyList<string> Ids, IReadOnlyList<IReadOnlyList<string>>? Assemblies)? LastGtc { get; private set; }

    public Task<GtcPackage> BuildGtcPackage(string name, IReadOnlyList<string> ids, string token, CancellationToken cancel = default,
        IReadOnlyList<IReadOnlyList<string>>? assemblies = null)
    {
        Saw(nameof(BuildGtcPackage), token);
        LastGtc = (name, ids, assemblies);
        return Task.FromResult(new GtcPackage(new HttpResponseMessage { Content = GtcContent(ids.Count - GtcLeftOut) },
            name + "-gtc.zip", ids.Count, GtcLeftOut));
    }

    /** The site's answer with a package of so many products, and the headers it says the rest with. */
    internal static HttpResponseMessage GtcAnswer(int products, IReadOnlyDictionary<string, string> headers)
    {
        var response = new HttpResponseMessage { Content = GtcContent(products) };
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    internal static ByteArrayContent GtcContent(int products)
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            zip.CreateEntry("package_assortment.xml");
            for (int i = 0; i < products; i++) zip.CreateEntry($"product_data_files/{i}.p21");
        }
        return new ByteArrayContent(buffer.ToArray());
    }

    // ------------------------------------------------------------------ libraries, kept as the server keeps them
    public Dictionary<string, Library> Libraries { get; } = new();

    public Task<IReadOnlyList<LibrarySummary>> ListLibraries(string token)
    {
        Saw(nameof(ListLibraries), token);
        return Task.FromResult<IReadOnlyList<LibrarySummary>>(Libraries.Values
            .Select(l => new LibrarySummary(l.Id, l.Name, l.Items.Count, l.Items.Count(i => !i.Present), l.UpdatedAt))
            .ToList());
    }

    public Task<Library?> GetLibrary(string id, string token)
    {
        Saw(nameof(GetLibrary), token);
        return Task.FromResult(Libraries.GetValueOrDefault(id));
    }

    /** The library as the server finds it for a change: one that is not there and one shared only to read are both 404. */
    private Library Changeable(string id, bool ownerOnly = false) =>
        Libraries.TryGetValue(id, out var library)
        && (library.Role is null or "owner" || library.Role == "editor" && !ownerOnly)
            ? library
            : throw new ToolsHttpException(404, """{"status":404,"message":"library not found"}""");

    public Task<Library> CreateLibrary(string name, IReadOnlyList<LibraryEntry> items, string token)
    {
        Saw(nameof(CreateLibrary), token);
        var now = DateTimeOffset.Parse("2026-10-22T08:00:00Z");
        var library = new Library(Guid.NewGuid().ToString("D"), name, now, now, items.Select(ItemOf).ToList());
        Libraries[library.Id] = library;
        return Task.FromResult(library);
    }

    /** What the last add_to_library sent, as it was sent. */
    public IReadOnlyList<LibraryEntry>? LastAdded { get; private set; }

    public Task<Library> AddToLibrary(string id, IReadOnlyList<LibraryEntry> items, string token, long? expectedRevision = null)
    {
        Saw(nameof(AddToLibrary), token);
        LastAdded = items;
        var library = Changeable(id);
        var kept = library.Items.ToList();
        foreach (var item in items.Select(ItemOf))
            if (item.Assembly != null || !kept.Any(k => k.Component == item.Component && k.Custom == item.Custom)) kept.Add(item);
        return Task.FromResult(Libraries[id] = library with { Items = kept });
    }

    public Task<Library> RemoveFromLibrary(string id, IReadOnlyList<LibraryEntry> items, string token, long? expectedRevision = null)
    {
        Saw(nameof(RemoveFromLibrary), token);
        var library = Changeable(id);
        var kept = library.Items
            .Where(i => !items.Any(e => (e.Component != null && e.Component == i.Component)
                                        || (e.Custom != null && i.Custom != null && SameTool(e.Custom, i.Custom))
                                        || (e.Assembly?.Id != null && e.Assembly.Id == i.Assembly?.Id)))
            .ToList();
        return Task.FromResult(Libraries[id] = library with { Items = kept });
    }

    public Task<Library> RenameLibrary(string id, string name, string token)
    {
        Saw(nameof(RenameLibrary), token);
        return Task.FromResult(Libraries[id] = Changeable(id) with { Name = name });
    }

    public Task DeleteLibrary(string id, string token)
    {
        Saw(nameof(DeleteLibrary), token);
        Libraries.Remove(Changeable(id, ownerOnly: true).Id);
        return Task.CompletedTask;
    }

    /** What the site says the units of a tool file are; null for a site from before it said so. */
    public string? FileUnits { get; set; }
    /** The units each tool file was asked in; null where none were named. */
    public List<string?> UnitsAsked { get; } = [];

    /** The site names an inch file so; a test can have one that does not. */
    public bool MarksInchNames = true;
    private string Marked => FileUnits == "inch" && MarksInchNames ? " (inch)" : "";

    public Task<ToolListExport> ExportToolList(string id, string token, CancellationToken cancel = default, string? units = null)
    {
        Saw(nameof(ExportToolList), token);
        UnitsAsked.Add(units);
        return Task.FromResult(new ToolListExport(new DownloadedFile(Libraries[id].Name + Marked + ".tom", [7], FileUnits), 8, new LeftOut(2, null)));
    }

    public Task<Library> UpdateAssembly(string library, string assembly, AssemblyPatch patch, string token)
    {
        Saw(nameof(UpdateAssembly), token);
        var shelf = Changeable(library);
        if (shelf.Items.All(i => i.Assembly?.Id != assembly))
            throw new ToolsHttpException(404, """{"status":404,"message":"assembly not found"}""");
        var rows = shelf.Items.Select(i => i.Assembly?.Id == assembly
            ? i with { Name = patch.Name ?? i.Name, Assembly = i.Assembly with { Number = patch.Number ?? i.Assembly.Number,
                Place = patch.Place ?? i.Assembly.Place, GaugeLengthMm = patch.GaugeLengthMm ?? i.Assembly.GaugeLengthMm,
                Spindle = patch.Spindle ?? i.Assembly.Spindle } } : i).ToList();
        return Task.FromResult(Libraries[library] = shelf with { Items = rows });
    }

    public Task<DownloadedFile> ExportAssembly(string library, string assembly, string token, CancellationToken cancel = default, string? units = null)
    {
        Saw(nameof(ExportAssembly), token);
        UnitsAsked.Add(units);
        return Task.FromResult(new DownloadedFile("T15" + Marked + ".sc12tool", [42], FileUnits));
    }

    /** As the server counts them: each part that is gone once, an assembly's parts among them. */
    public Task<LibraryExport> ExportLibrary(string id, string token, CancellationToken cancel = default)
    {
        Saw(nameof(ExportLibrary), token);
        LastBuild = (Libraries[id].Name, [], [], null);
        int missing = Libraries[id].Items.Concat(Libraries[id].Items.SelectMany(i => i.Assembly?.Parts ?? []))
            .Where(i => i.Component != null && !i.Present).Select(i => i.Component).Distinct().Count();
        return Task.FromResult(new LibraryExport(new DownloadedFile(Libraries[id].Name + ".mKit", [9]), missing, KitLeftOut));
    }

    /** As the server matches a custom tool to take out: by its numbers, and by name and shank only where given. */
    private static bool SameTool(CustomTool named, CustomTool stored) =>
        named.Family == stored.Family && named.DiameterMm == stored.DiameterMm && named.LengthMm == stored.LengthMm
        && (named.Name == null || named.Name == stored.Name)
        && (named.ShankDiameterMm == null || named.ShankDiameterMm == stored.ShankDiameterMm);

    /** As the server fills an item in: the component's own name and kit, or the custom tool as given. */
    private LibraryItem ItemOf(LibraryEntry entry)
    {
        if (entry.Assembly is { } a)
            return new LibraryItem(null, a.Name ?? "the assembly", null, true, "Assembly", "Assembly", null, null, null,
                new LibraryAssembly(Guid.NewGuid().ToString("D"), a.Number, a.Place, a.Parts.Select(ItemOf).ToList(),
                    a.Spindle, a.GaugeLengthMm));
        if (entry.Custom != null)
            return new LibraryItem(null, null, null, true, entry.Custom.Family, "Custom tool",
                entry.Custom.DiameterMm, entry.Custom.LengthMm, entry.Custom);
        var c = Components.GetValueOrDefault(entry.Component!)?.Component;
        return new LibraryItem(entry.Component, c?.Name ?? entry.Component, c?.KitSlug, true, c?.Kind, c?.KitName,
            c?.DiameterMm, c?.LengthMm, null);
    }
}

/** A sign-in that is there (a fixed token) or is not (null). */
internal sealed class FakeTokens(string? token = "t1", Action? asked = null) : TokenProvider
{
    public override Task<string?> GetAccessToken()
    {
        asked?.Invoke();
        return Task.FromResult(token);
    }
}

/** A sign-in nobody can say anything of: getting a token ends in an error. */
internal sealed class FailingTokens(Exception error) : TokenProvider
{
    public override Task<string?> GetAccessToken() => Task.FromException<string?>(error);
}
