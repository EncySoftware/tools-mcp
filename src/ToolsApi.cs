using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ToolsMcp;

/// <summary>A refusal from tools.encycam.com, with its status and the body that says why.</summary>
public class ToolsHttpException(int status, string body) : Exception($"{status} {body}")
{
    public int Status { get; } = status;
    public string Body { get; } = body;
}

/// <summary>An answer that is none: the web server's page while the site is released, or half of what was asked for.</summary>
public sealed class UnreadableAnswerException(Exception? cause)
    : HttpRequestException("tools.encycam.com sent an answer that cannot be read", cause);

/// <summary>Who /me says the token belongs to.</summary>
public record Account(string Sub, string? Username, string? Email);
public record SectionCount(string Section, long Count, string? Title, bool Icon, string? Hint);
public record KitSummary(string Slug, string Name, string? Category, string Discipline, int EncyVersion, string Format,
    string? Maker, int ItemsTotal, int? PullableTotal, IReadOnlyList<SectionCount>? Sections);
public record KitItem(string Section, string Name, string? Kind, double? DiameterMm, double? LengthMm, JsonObject? Params);
public record KitDetail(string Slug, string Name, string? Category, string Discipline, int EncyVersion, string Format,
    string? Description, int ItemsTotal, IReadOnlyList<SectionCount> Sections, IReadOnlyList<KitItem> Items);
/// <param name="CanSaveToLibrary">Whether a library on the site takes it; an older server says nothing.</param>
/// <param name="CanAssemble">Whether it may be a part of an assembly, which a library keeps.</param>
public record Component(string Id, string Name, string? Kind, string Section, double? DiameterMm, double? LengthMm,
    string KitSlug, string KitName, int EncyVersion, bool Pullable, bool Picture, bool Drawing, string? Holds, bool Model,
    string? Maker, bool? CanSaveToLibrary = null, bool? CanAssemble = null);
public record ComponentsPage(long Total, int Page, int Size, IReadOnlyList<Component> Items);
public record ComponentDetail(Component Component, JsonObject? Params);
public record Compat(string? PlugKey, string? PlugLabel, IReadOnlyList<Component> PlugsInto, long PlugsIntoTotal,
    IReadOnlyList<string> SocketKeys, IReadOnlyList<Component> Accepts, long AcceptsTotal, JsonObject? Params,
    IReadOnlyList<ArticleCondition>? ArticleCutting = null);
public record ArticleCondition(string Material, string Operation, string? Label, IReadOnlyList<string[]> Fields);
public record AssemblyStep(Component Component, long Alternatives);
public record AssemblyChain(IReadOnlyList<AssemblyStep> Steps, bool ReachesSpindle, string? StoppedBecause);
/// <summary>What a part goes into and takes; Connected is false where its maker named no connection it stands on.</summary>
public record CompatCounts(long PlugsInto, long Accepts, bool Connected = true);
public record SizeRange(double? Min, double? Max);
public record FilterValues(IReadOnlyList<SectionCount> Classes, IReadOnlyList<SectionCount> Families,
    IReadOnlyList<SectionCount> Makers, IReadOnlyList<SectionCount> Coatings, IReadOnlyList<SectionCount> Coolant,
    SizeRange Diameters, IReadOnlyList<SectionCount> Shanks);
/// <param name="Mount">A face mill's: arbor, bolted by its bore, or shank; the site reads one that says nothing as before.</param>
/// <param name="BoreMm">A face mill's bore on its arbor; the standard one of its diameter when left out.</param>
public record CustomTool(string Family, double DiameterMm, double LengthMm, double? ShankDiameterMm = null, string? Name = null,
    double? CornerRadiusMm = null, double? AngleDeg = null, double? PitchMm = null, string? Mount = null,
    double? BoreMm = null);
/// <summary>
/// A tool kept built, as it is saved: its parts from the machine down to the cutting edge, its T number, where it
/// stands, the spindle it works on (MAIN or SUB) and its measured gauge length. Taken out by its id alone.
/// </summary>
public record AssemblyEntry(IReadOnlyList<LibraryEntry> Parts, string? Name = null, string? Number = null,
    string? Place = null, string? Spindle = null, double? GaugeLengthMm = null, string? Id = null, ShelfSetup? Setup = null);
/// <summary>An item to put in or take out of a library: a catalogue component, a custom tool or an assembly of them.</summary>
public record LibraryEntry(string? Component = null, CustomTool? Custom = null, AssemblyEntry? Assembly = null);
/// <summary>An assembly on a shelf: its parts as rows, the machine end first.</summary>
public record ShelfMeasurement(double Mm, string Source);
public record AssemblyUse(string Operation, string? Material = null);
public record ShelfSetup(string? Machine = null, ShelfMeasurement? Stickout = null, ShelfMeasurement? ClampingDepth = null, IReadOnlyList<AssemblyUse>? Applications = null);
public record LibraryAssembly(string Id, string? Number, string? Place, IReadOnlyList<LibraryItem> Parts,
    string? Spindle = null, double? GaugeLengthMm = null, ShelfSetup? Setup = null, int? Cutter = null)
{
    /// <summary>
    /// The part it cuts with, which the site names by its place among the parts. An older site names none: it is then the
    /// last part that is no insert. The inserts of it stand behind it.
    /// </summary>
    public LibraryItem? CutterPart() => Parts.Count > 0 ? Parts[CutterAt()] : null;
    public IEnumerable<LibraryItem> Inserts() => Parts.Skip(CutterAt() + 1);
    private int CutterAt()
    {
        if (Cutter is { } at && at >= 0 && at < Parts.Count) return at;
        for (int i = Parts.Count - 1; i >= 0; i--)
            if (!Parts[i].IsInsert) return i;
        return Parts.Count - 1;
    }
}
/// <summary>
/// A row of a shelf, or a part of its assembly. Seat: the pocket an insert goes into, null for what is no insert. Tool: the
/// loose tool of the shelf a loose insert goes with, null for one that goes with none. An older site names neither.
/// Section: the class its catalogue files a part under.
/// </summary>
public record LibraryItem(string? Component, string? Name, string? Kit, bool Present, string? Kind, string? KitName,
    double? DiameterMm, double? LengthMm, CustomTool? Custom, LibraryAssembly? Assembly = null, CatalogueReference? Reference = null,
    string? Seat = null, string? Tool = null, string? Section = null)
{
    /** An insert by the pocket it goes into, or by its class as the site files it: INS..., and NSC... for drill heads. */
    internal bool IsInsert => Seat != null || Section != null && (Section.StartsWith("INS", StringComparison.OrdinalIgnoreCase)
                                                                  || Section.StartsWith("NSC", StringComparison.OrdinalIgnoreCase));
}
public record CatalogueReference(string Article, double? OverallMm, double? UsableMm, double? OutsideShankMm, double? CornerRadiusMm);
public record Library(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<LibraryItem> Items,
    bool Shared = false, string? Role = null, long? Revision = null);
public record LibrarySummary(string Id, string Name, int ItemCount, int MissingCount, DateTimeOffset UpdatedAt, bool Shared=false, string? Role=null);
/// <summary>A file from the site. ToolUnits: what it says the sizes of a tool file are in, mm or inch; null where it says nothing.</summary>
public record DownloadedFile(string FileName, byte[] Bytes, string? ToolUnits = null);
public record ToolListExport(DownloadedFile File, int? Exported, LeftOut? LeftOut);
/// <summary>What of the parts asked for is not in a file: how many, and the first of them as "name: reason; name: reason".</summary>
public record LeftOut(int Count, string? Why)
{
    /// <summary>As many characters as the site sends at most. A text of that length breaks off somewhere in its last part.</summary>
    internal const int LongestWhy = 500;
}
/// <summary>A kit. LeftOut is null from a site that does not say.</summary>
public record KitExport(DownloadedFile File, LeftOut? LeftOut);
/// <summary>A library as one kit. Missing: how many of its parts the catalogue no longer has, so the kit has not either.</summary>
public record LibraryExport(DownloadedFile File, int? Missing, LeftOut? LeftOut = null);
public record AssemblyPatch(string? Name, string? Number, string? Place, string? Spindle, double? GaugeLengthMm, ShelfSetup? Setup = null);
public record CuttingRow(string Group, string? Hardness, IReadOnlyList<string> Numbers, double Vc, long Rpm,
    IReadOnlyDictionary<string,double> Fz, IReadOnlyDictionary<string,long> Vf);
public record CuttingData(string Series, string? Source, double TableDiameterMm, double ToolDiameterMm, int? Flutes,
    IReadOnlyList<string> Ways, IReadOnlyList<CuttingRow> Rows, IReadOnlyDictionary<string,string> Engagement, string? Notes);
public enum ComponentFileKind { Model, Drawing, Picture }

/// <summary>A search, in the agent's words; <see cref="ToolsApi"/> puts them into the API's.</summary>
public record ComponentQuery(string? Query = null, string? Kit = null, string? ClassCode = null, string? Family = null,
    string? MachineType = null, string? Maker = null, string? Coating = null, string? Coolant = null, string? Shank = null,
    double? MinDiameterMm = null, double? MaxDiameterMm = null, string? Fits = null, bool? Buildable = null,
    int? EncyVersion = null, string? Sort = null, bool Descending = false, int Page = 0, int Size = 20,
    string? Thread = null, double? PitchMm = null, bool Exact = false, string? FitDirection = null,
    double? MinLengthMm = null, double? MaxLengthMm = null, double? MinLd = null, double? MaxLd = null,
    int? Flutes = null, double? MinCuttingLengthMm = null, double? CornerRadiusMm = null, string? IsoMaterial = null);

/// <summary>Every route of tools.encycam.com, called as the person signed in.</summary>
public interface IToolsApi
{
    Task<JsonObject> FindOperationTools(OperationBrief brief, string token);
    Task<JsonObject> FindMills(string operation, double widthMm, double depthMm, double? innerRadiusMm, string material, string? spindle, int page, int size, string token);
    Task<DownloadedFile> ExportMill(string componentId, string? libraryId, string? assemblyId, string token, CancellationToken cancel = default, string? units = null);
    Task<JsonObject> FindDrills(double diameterMm, double depthMm, string bottom, double breakthroughMm, string material, int page, int size, string token, string? spindle = null);
    Task<DownloadedFile> ExportDrill(string componentId, string? libraryId, string? assemblyId, string token, CancellationToken cancel = default, string? units = null);
    string Site { get; }
    Task<Account> GetMe(string token);
    Task<IReadOnlyList<KitSummary>> ListKits(string? query, string? discipline, int? encyVersion, string token);
    Task<KitDetail?> GetKit(string slug, string token);
    Task<IReadOnlyDictionary<string, long>> GetDownloads(string token);
    Task<DownloadedFile> DownloadKit(string slug, string token);
    Task<ComponentsPage> FindComponents(ComponentQuery query, string token);
    Task<IReadOnlyDictionary<string, CompatCounts>> GetCompatCounts(IReadOnlyList<string> ids, string token);
    Task<FilterValues> GetFilterValues(ComponentQuery query, string token);
    Task<ComponentDetail?> GetComponent(string id, string token);
    Task<Compat?> GetCompat(string id, string token);
    Task<IReadOnlyList<Component>> GetAdapterChain(string first, string second, string token);
    Task<CuttingData?> GetCuttingData(string id, string token);
    Task<JsonObject?> GetComponentAnalogs(string id, double? diameterToleranceMm, bool? differentMaker, int page, int size, string token, CancellationToken cancel = default);
    Task<JsonObject> BulkLookupArticles(IReadOnlyList<string> articles, string token, CancellationToken cancel = default);
    Task<JsonObject?> GetCuttingStats(string id, string token);
    Task<JsonObject> ReviewCutting(string id,CuttingPass context,string token);
    Task<JsonObject> SavePersonalCutting(string id,PersonalCuttingInput input,string token);
    /** spindle: the machine's, as ENCY's connection library names it (HSK63, SK40, Capto C6); null for any. */
    Task<AssemblyChain?> GetAssembly(string id, string? spindle, string token);
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetAcceptsAmong(IReadOnlyList<string> ids, string token);
    Task<DownloadedFile?> GetComponentFile(string id, ComponentFileKind kind, string token);
    /** assemblies: ids that are put together, such as a mill and its insert; by the ids alone the site pairs them by their order. */
    Task<KitExport> BuildKit(string name, IReadOnlyList<string> ids, IReadOnlyList<CustomTool> custom, string token, CancellationToken cancel = default,
        IReadOnlyList<IReadOnlyList<string>>? assemblies = null);
    Task<GtcPackage> BuildGtcPackage(string name, IReadOnlyList<string> ids, string token, CancellationToken cancel = default,
        IReadOnlyList<IReadOnlyList<string>>? assemblies = null);
    Task<DownloadedFile> BuildCustomTool(CustomTool spec, string token, CancellationToken cancel = default);
    Task<IReadOnlyList<LibrarySummary>> ListLibraries(string token);
    Task<JsonObject> ShelfReplacements(string library, string component, double tolerance, int page, string token);
    Task<JsonObject> AssemblyGap(string library, string assembly, int after, string token);
    Task<Library?> GetLibrary(string id, string token);
    Task<Library> CreateLibrary(string name, IReadOnlyList<LibraryEntry> items, string token);
    Task<Library> AddToLibrary(string id, IReadOnlyList<LibraryEntry> items, string token, long? expectedRevision = null);
    Task<Library> RemoveFromLibrary(string id, IReadOnlyList<LibraryEntry> items, string token, long? expectedRevision = null);
    Task<Library> RenameLibrary(string id, string name, string token);
    Task DeleteLibrary(string id, string token);
    Task<LibraryExport> ExportLibrary(string id, string token, CancellationToken cancel = default);
    Task<ToolListExport> ExportToolList(string id, string token, CancellationToken cancel = default, string? units = null);
    Task<Library> UpdateAssembly(string library, string assembly, AssemblyPatch patch, string token);
    Task<DownloadedFile> ExportAssembly(string library, string assembly, string token, CancellationToken cancel = default, string? units = null);
}

public class ToolsApi : IToolsApi
{
    /** camelCase both ways; a null is left out when writing, so a rename carries no "items" for the server to re-check. */
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /** What the site is told of who asks: the program and its version, nothing of the system, the person or the computer. */
    private static readonly ProductInfoHeaderValue Program = new(Brand.Cli, VersionCheck.Current);

    private readonly HttpClient _http;
    private readonly string _api;

    /**
     * The largest file a download may be; null for no limit (at home the disk decides). The hosted server sets
     * DownloadStore.MaxFile: there a file is held in memory on its way to a link, in a 512 MB container, and it used to
     * be held twice and only then measured (final review, 2026-10-22).
     */
    public long? MaxFile { get; init; }

    /** How long a file's body may stand still before it is given up. Send limits only the time to the answer's headers. */
    internal TimeSpan Patience { get; init; } = FileBody.Patience;

    /** What the waits for a busy site run on; a test's own clock takes no time. */
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public ToolsApi() : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
        Environment.GetEnvironmentVariable("TOOLS_API") is { Length: > 0 } api ? api : Brand.Api)
    {
    }

    internal ToolsApi(HttpClient http, string apiBase)
    {
        _http = http;
        _api = apiBase.TrimEnd('/');
    }

    /** The site beside the API, so a TOOLS_API pointed at another server links to that server's pages. */
    public string Site => _api.EndsWith("/api", StringComparison.Ordinal) ? _api[..^"/api".Length] : Brand.Site;

    public Task<Account> GetMe(string token) => Get<Account>("/me", token);

    public Task<IReadOnlyList<KitSummary>> ListKits(string? query, string? discipline, int? encyVersion, string token) =>
        Get<IReadOnlyList<KitSummary>>("/kits" + Params(("q", query), ("discipline", discipline), ("ency", encyVersion)), token);

    public Task<KitDetail?> GetKit(string slug, string token) => GetOrNull<KitDetail>("/kits/" + Esc(slug), token);

    private record Downloads(long Total, Dictionary<string, long>? ByKit);

    public async Task<IReadOnlyDictionary<string, long>> GetDownloads(string token) =>
        (await Get<Downloads>("/downloads", token)).ByKit ?? new Dictionary<string, long>();

    public async Task<DownloadedFile> DownloadKit(string slug, string token) =>
        await FileOf(await SendForFile(HttpMethod.Get, "/kits/" + Esc(slug) + "/download", token), slug);

    public Task<ComponentsPage> FindComponents(ComponentQuery query, string token) =>
        Get<ComponentsPage>("/components" + Filters(query, paging: true), token);

    public async Task<IReadOnlyDictionary<string, CompatCounts>> GetCompatCounts(IReadOnlyList<string> ids, string token) =>
        await Get<Dictionary<string, CompatCounts>>("/components/compat-counts" + Ids(ids), token);

    private record Choices(IReadOnlyList<SectionCount>? Coatings, IReadOnlyList<SectionCount>? Coolant,
        IReadOnlyList<SectionCount>? Makers);

    public async Task<FilterValues> GetFilterValues(ComponentQuery query, string token)
    {
        string filters = Filters(query, paging: false);
        var classes = Get<List<SectionCount>>("/components/sections" + filters, token);
        var families = Get<List<SectionCount>>("/components/families" + filters, token);
        var choices = Get<Choices>("/components/choices" + filters, token);
        var sizes = Get<SizeRange>("/components/size-range" + filters, token);
        var shanks = Get<List<SectionCount>>("/components/shanks" + filters, token);
        await Task.WhenAll(classes, families, choices, sizes, shanks);
        var c = choices.Result;
        return new FilterValues(classes.Result, families.Result, c.Makers ?? [], c.Coatings ?? [], c.Coolant ?? [],
            sizes.Result, shanks.Result);
    }

    public Task<ComponentDetail?> GetComponent(string id, string token) =>
        GetOrNull<ComponentDetail>("/components/" + Esc(id), token);

    public Task<Compat?> GetCompat(string id, string token) =>
        GetOrNull<Compat>("/components/" + Esc(id) + "/compat", token);

    public Task<IReadOnlyList<Component>> GetAdapterChain(string first, string second, string token) =>
        Get<IReadOnlyList<Component>>($"/components/{Esc(first)}/adapter-chain/{Esc(second)}", token);

    public Task<JsonObject> ReviewCutting(string id,CuttingPass context,string token) =>
        Send<JsonObject>(HttpMethod.Post,"/components/"+Esc(id)+"/cutting-review",token,context);

    public Task<JsonObject> SavePersonalCutting(string id,PersonalCuttingInput input,string token) =>
        Send<JsonObject>(HttpMethod.Put,"/components/"+Esc(id)+"/personal-cutting",token,input);

    public Task<CuttingData?> GetCuttingData(string id, string token) =>
        GetOrNull<CuttingData>($"/components/{Esc(id)}/cutting", token);

    public Task<JsonObject?> GetComponentAnalogs(string id, double? diameterToleranceMm, bool? differentMaker,
        int page, int size, string token, CancellationToken cancel = default) =>
        GetOrNull<JsonObject>($"/components/{Esc(id)}/analogs" + Params(
            ("diameterToleranceMm", diameterToleranceMm), ("differentMaker", differentMaker),
            ("page", page), ("size", size)), token, cancel);

    public Task<JsonObject> BulkLookupArticles(IReadOnlyList<string> articles, string token, CancellationToken cancel = default) =>
        Send<JsonObject>(HttpMethod.Post, "/components/bulk-lookup", token, new { articles }, cancel);

    public Task<JsonObject?> GetCuttingStats(string id, string token) =>
        GetOrNull<JsonObject>($"/components/{Esc(id)}/cutting-stats", token);

    public Task<AssemblyChain?> GetAssembly(string id, string? spindle, string token) =>
        GetOrNull<AssemblyChain>("/components/" + Esc(id) + "/assembly" + Params(("spindle", spindle)), token);

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetAcceptsAmong(IReadOnlyList<string> ids, string token)
    {
        var found = await Get<Dictionary<string, List<string>>>("/components/accepts-among" + Ids(ids), token);
        return found.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value);
    }

    /** The model, drawing or photo of one component. These carry no file name: the caller names the file. */
    public async Task<DownloadedFile?> GetComponentFile(string id, ComponentFileKind kind, string token)
    {
        string part = kind switch
        {
            ComponentFileKind.Model => "model",
            ComponentFileKind.Drawing => "drawing",
            _ => "picture",
        };
        var response = await SendForFile(HttpMethod.Get, "/components/" + Esc(id) + "/" + part, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }
        return await FileOf(response, "");
    }

    public async Task<KitExport> BuildKit(string name, IReadOnlyList<string> ids, IReadOnlyList<CustomTool> custom,
                                         string token, CancellationToken cancel = default, IReadOnlyList<IReadOnlyList<string>>? assemblies = null)
    {
        var response = await SendForFile(HttpMethod.Post, "/pull", token, new { name, ids, custom, assemblies = assemblies ?? [] }, cancel);
        var leftOut = LeftOutOf(response);
        return new KitExport(await FileOf(response, name + ".mKit", cancel), leftOut);
    }

    /** The package keeps the answer: its file is read later, the headers about what is not in it here. */
    public async Task<GtcPackage> BuildGtcPackage(string name, IReadOnlyList<string> ids, string token, CancellationToken cancel = default,
        IReadOnlyList<IReadOnlyList<string>>? assemblies = null)
    {
        var response = await SendForFile(HttpMethod.Post, "/pull/gtc", token, new { name, ids, assemblies = assemblies ?? [] }, cancel);
        var leftOut = LeftOutOf(response);
        try
        {
            await EnsureFile(response, cancel);
            var disposition = response.Content.Headers.ContentDisposition;
            var filename = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
            return new GtcPackage(response, string.IsNullOrWhiteSpace(filename) ? name + "-gtc.zip" : filename,
                ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), leftOut?.Count ?? 0)
                { Patience = Patience, LeftOutWhy = leftOut?.Why, Caller = cancel };
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<DownloadedFile> BuildCustomTool(CustomTool spec, string token, CancellationToken cancel = default) =>
        await FileOf(await SendForFile(HttpMethod.Post, "/custom-tool", token, spec, cancel), (spec.Name ?? "Custom tool") + ".mKit", cancel);

    public Task<IReadOnlyList<LibrarySummary>> ListLibraries(string token) =>
        Get<IReadOnlyList<LibrarySummary>>("/me/libraries", token);

    public Task<JsonObject> ShelfReplacements(string library, string component, double tolerance, int page, string token) =>
        Get<JsonObject>($"/me/libraries/{Esc(library)}/items/{Esc(component)}/replacements" + Params(("diameterToleranceMm",tolerance),("page",page)),token);
    public Task<JsonObject> AssemblyGap(string library,string assembly,int after,string token) =>
        Get<JsonObject>($"/me/libraries/{Esc(library)}/assemblies/{Esc(assembly)}/gap" + Params(("after",after)),token);
    public Task<Library?> GetLibrary(string id, string token) => GetOrNull<Library>("/me/libraries/" + Esc(id), token);

    public Task<Library> CreateLibrary(string name, IReadOnlyList<LibraryEntry> items, string token) =>
        Send<Library>(HttpMethod.Post, "/me/libraries", token, new { name, items });

    public Task<Library> AddToLibrary(string id, IReadOnlyList<LibraryEntry> items, string token, long? expectedRevision = null) =>
        Send<Library>(HttpMethod.Post, "/me/libraries/" + Esc(id) + "/items", token, new { items, expectedRevision });

    public Task<Library> RemoveFromLibrary(string id, IReadOnlyList<LibraryEntry> items, string token, long? expectedRevision = null) =>
        Send<Library>(HttpMethod.Post, "/me/libraries/" + Esc(id) + "/items/remove", token, new { items, expectedRevision });

    public Task<Library> RenameLibrary(string id, string name, string token) =>
        Send<Library>(HttpMethod.Put, "/me/libraries/" + Esc(id), token, new { name });

    public async Task DeleteLibrary(string id, string token)
    {
        using var response = await Send(HttpMethod.Delete, "/me/libraries/" + Esc(id), token);
        await EnsureOk(response);
    }

    public async Task<LibraryExport> ExportLibrary(string id, string token, CancellationToken cancel = default)
    {
        var response = await SendForFile(HttpMethod.Post, "/me/libraries/" + Esc(id) + "/pull", token, new { }, cancel);
        int? missing = Count(response, "X-Missing");
        var leftOut = LeftOutOf(response);
        return new LibraryExport(await FileOf(response, "Library.mKit", cancel), missing, leftOut);
    }

    public async Task<ToolListExport> ExportToolList(string id, string token, CancellationToken cancel = default, string? units = null)
    {
        var response = await SendForFile(HttpMethod.Get, "/me/libraries/" + Esc(id) + "/tools.tom" + Params(("units", units)), token, cancel: cancel);
        int? exported = Count(response, "X-Exported");
        var leftOut = LeftOutOf(response);
        return new ToolListExport(await FileOf(response, "Tools.tom", cancel), exported, leftOut);
    }

    /** A number the site gives beside a file, or null where it gives none. */
    private static int? Count(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values)
        && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : null;

    private static LeftOut? LeftOutOf(HttpResponseMessage response) => Count(response, "X-Left-Out") is not { } count ? null
        : new LeftOut(count, response.Headers.TryGetValues("X-Left-Out-Why", out var why) ? Uri.UnescapeDataString(string.Concat(why)) : null);

    public Task<Library> UpdateAssembly(string library, string assembly, AssemblyPatch patch, string token) =>
        Send<Library>(HttpMethod.Put, $"/me/libraries/{Esc(library)}/assemblies/{Esc(assembly)}", token, patch);

    public Task<JsonObject> FindOperationTools(OperationBrief b, string token) => Get<JsonObject>("/operation-tools" + Params(
        ("operation", b.Operation), ("diameter", b.Diameter), ("width", b.Width), ("depth", b.Depth), ("bottom", b.Bottom),
        ("breakthrough", b.Breakthrough), ("innerRadius", b.InnerRadius), ("noInsideCorner", b.NoInsideCorner),
        ("pilotDiameter", b.PilotDiameter), ("pilotDepth", b.PilotDepth), ("includedAngle", b.IncludedAngle),
        ("pitch", b.Pitch), ("hand", b.Hand), ("tolerance", b.Tolerance), ("side", b.Side),
        ("holderInterface", b.HolderInterface), ("insertId", b.InsertId), ("axialReach", b.AxialReach),
        ("bottomRadius", b.BottomRadius), ("surfaceRadius", b.SurfaceRadius), ("toolShape", b.ToolShape), ("passDepth", b.PassDepth),
        ("material", b.Material), ("spindle", b.Spindle), ("page", b.Offset), ("cursor", b.Offset), ("size", b.Size)), token);

    public Task<JsonObject> FindDrills(double diameterMm, double depthMm, string bottom, double breakthroughMm,
        string material, int page, int size, string token, string? spindle = null) => Get<JsonObject>("/drills" + Params(
            ("diameter", diameterMm), ("depth", depthMm), ("bottom", bottom), ("breakthrough", breakthroughMm),
            ("material", material), ("page", page), ("size", size), ("spindle", spindle)), token);

    public Task<JsonObject> FindMills(string operation, double widthMm, double depthMm, double? innerRadiusMm, string material,
        string? spindle, int page, int size, string token) => Get<JsonObject>("/mills" + Params(("operation",operation),("width",widthMm),
        ("depth",depthMm),("innerRadius",innerRadiusMm),("material",material),("spindle",spindle),("cursor",page),("size",size)),token);
    public async Task<DownloadedFile> ExportMill(string componentId, string? libraryId, string? assemblyId, string token, CancellationToken cancel = default, string? units = null) =>
        await FileOf(await SendForFile(HttpMethod.Get,$"/mills/{Esc(componentId)}/tool.sc12tool"+Params(("library",libraryId),("assembly",assemblyId),("units",units)),token,cancel:cancel),"Mill.sc12tool", cancel);

    public async Task<DownloadedFile> ExportDrill(string componentId, string? libraryId, string? assemblyId, string token, CancellationToken cancel = default, string? units = null) =>
        await FileOf(await SendForFile(HttpMethod.Get, $"/drills/{Esc(componentId)}/tool.sc12tool"
            + Params(("library", libraryId), ("assembly", assemblyId), ("units", units)), token, cancel: cancel), "Drill.sc12tool", cancel);

    public async Task<DownloadedFile> ExportAssembly(string library, string assembly, string token, CancellationToken cancel = default, string? units = null) =>
        await FileOf(await SendForFile(HttpMethod.Get, $"/me/libraries/{Esc(library)}/assemblies/{Esc(assembly)}/tool.sc12tool"
            + Params(("units", units)), token, cancel: cancel), "Tool.sc12tool", cancel);

    // ------------------------------------------------------------------ plumbing

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string token, object? body = null, CancellationToken cancel = default) =>
        Send(method, path, token, body, HttpCompletionOption.ResponseContentRead, cancel);

    /** A request whose answer is a file: its body is left unread, for FileOf to measure before it reads it. */
    private Task<HttpResponseMessage> SendForFile(HttpMethod method, string path, string token, object? body = null, CancellationToken cancel = default) =>
        Send(method, path, token, body, HttpCompletionOption.ResponseHeadersRead, cancel);

    /**
     * The answer to a request. For everybody together the site runs two analog searches, two list lookups and two builds of
     * a file at a time: one it turns away (429) it has not begun, so that is sent again when it says, or in five seconds.
     * After three more tries, or where the waits would come to over 30 s in all, that refusal is the answer. cancel: nobody
     * waits for the answer any more, and nothing is asked again, for that would take the place of somebody who does.
     */
    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string token, object? body,
                                                 HttpCompletionOption completion, CancellationToken cancel)
    {
        var waited = TimeSpan.Zero;
        for (int attempt = 0; ; attempt++)
        {
            var response = await SendOnce(method, path, token, body, completion, cancel);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 3) return response;
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - Clock.GetUtcNow()) ?? TimeSpan.FromSeconds(5);
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            waited += delay;
            if (waited > TimeSpan.FromSeconds(30)) return response;
            response.Dispose();
            await Task.Delay(delay, Clock, cancel);
        }
    }

    private async Task<HttpResponseMessage> SendOnce(HttpMethod method, string path, string token, object? body,
                                                     HttpCompletionOption completion, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, _api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.Add(Program);
        if (body != null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(path == "/pull/gtc" ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(1));
        return await _http.SendAsync(request, completion, timeout.Token);
    }

    private async Task<T> Send<T>(HttpMethod method, string path, string token, object body, CancellationToken cancel = default)
    {
        using var response = await Send(method, path, token, body, cancel);
        await EnsureOk(response);
        return await Read<T>(response) ?? throw new UnreadableAnswerException(null);
    }

    private async Task<T> Get<T>(string path, string token)
    {
        using var response = await Send(HttpMethod.Get, path, token);
        await EnsureOk(response);
        return await Read<T>(response) ?? throw new UnreadableAnswerException(null);
    }

    private async Task<T?> GetOrNull<T>(string path, string token, CancellationToken cancel = default) where T : class
    {
        using var response = await Send(HttpMethod.Get, path, token, cancel: cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureOk(response);
        return await Read<T>(response);
    }

    private static async Task<T?> Read<T>(HttpResponseMessage response)
    {
        try { return await response.Content.ReadFromJsonAsync<T>(Json); }
        catch (JsonException e) { throw new UnreadableAnswerException(e); }
    }

    private async Task EnsureOk(HttpResponseMessage response, CancellationToken cancel = default)
    {
        if (response.IsSuccessStatusCode) return;
        // a refused file's reason is still on its way: Send waited for the headers alone
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Patience);
        throw new ToolsHttpException((int)response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
    }

    /** A file is requested whole. A partial response, an empty reply or the proxy's maintenance page is no file. */
    private async Task EnsureFile(HttpResponseMessage response, CancellationToken cancel)
    {
        await EnsureOk(response, cancel);
        cancel.ThrowIfCancellationRequested();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength == 0
            || string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            throw new UnreadableAnswerException(null);
    }

    /**
     * The file and the name the server gave it. filename* (RFC 5987, UTF-8) comes first: a library named in Cyrillic
     * arrives that way. A plain filename comes next, then the caller's fallback.
     */
    private async Task<DownloadedFile> FileOf(HttpResponseMessage response, string fallback, CancellationToken cancel = default)
    {
        using (response)
        {
            await EnsureFile(response, cancel);
            var disposition = response.Content.Headers.ContentDisposition;
            string? name = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
            string? units = response.Headers.TryGetValues("X-Tool-Units", out var said) ? said.FirstOrDefault() : null;
            var bytes = await BodyOf(response.Content, cancel);
            cancel.ThrowIfCancellationRequested();
            if (bytes.Length == 0) throw new UnreadableAnswerException(null);
            return new DownloadedFile(string.IsNullOrWhiteSpace(name) ? fallback : name, bytes, units);
        }
    }

    /**
     * The body in one array, sized by its Content-Length where the server gives one, and never past MaxFile: a file over
     * it is refused by its length before its body is read, and one that names no length (chunked) as soon as it passes.
     */
    private async Task<byte[]> BodyOf(HttpContent content, CancellationToken cancel)
    {
        long? length = content.Headers.ContentLength;
        if (MaxFile is { } max && length > max) throw DownloadStore.TooLarge(max);
        if (length is { } reported && (reported < 0 || reported > Array.MaxLength))
            throw new IOException("The download's Content-Length is outside the supported file size range.");
        await using var stream = await content.ReadAsStreamAsync(cancel);
        if (length is { } exact)
        {
            var bytes = new byte[(int)exact];
            for (int at = 0; at < bytes.Length;)
            {
                int came = await FileBody.Read(stream, bytes.AsMemory(at), Patience, cancel);
                if (came == 0) throw new BrokenDownloadException($"{at} of its {bytes.Length} bytes came");
                at += came;
            }
            return bytes;
        }
        using var read = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await FileBody.Read(stream, chunk, Patience, cancel)) > 0)
        {
            if (MaxFile is { } cap && read.Length + n > cap) throw DownloadStore.TooLarge(cap);
            if (read.Length + n > Array.MaxLength) throw new IOException("The download exceeds the supported file size.");
            read.Write(chunk, 0, n);
        }
        return read.ToArray();
    }

    private static string Esc(string segment) => Uri.EscapeDataString(segment);

    private static string Ids(IReadOnlyList<string> ids) => "?ids=" + string.Join(",", ids.Select(Esc));

    /** The search in the API's words. Only what was given is sent, numbers in the invariant culture (no 7,5). */
    private static string Filters(ComponentQuery q, bool paging)
    {
        var pairs = new List<(string, object?)>
        {
            ("q", q.Query), ("kit", q.Kit), ("section", q.ClassCode), ("family", q.Family), ("for", q.MachineType),
            ("maker", q.Maker), ("coating", q.Coating), ("coolant", q.Coolant), ("shank", q.Shank),
            ("minDiameter", q.MinDiameterMm), ("maxDiameter", q.MaxDiameterMm), ("fits", q.Fits),
            ("pullable", q.Buildable), ("ency", q.EncyVersion), ("thread", q.Thread), ("pitch", q.PitchMm),
            ("exact", q.Exact ? true : null), ("fitDirection", q.FitDirection),
            ("minLength", q.MinLengthMm), ("maxLength", q.MaxLengthMm),
            ("minLd", q.MinLd), ("maxLd", q.MaxLd),
            ("flutes", q.Flutes), ("minCuttingLength", q.MinCuttingLengthMm),
            ("cornerRadius", q.CornerRadiusMm), ("isoMaterial", q.IsoMaterial),
        };
        if (paging)
        {
            pairs.Add(("sort", q.Sort));
            pairs.Add(("dir", q.Descending ? "desc" : null));
            pairs.Add(("page", q.Page));
            pairs.Add(("size", q.Size));
        }
        return Params(pairs.ToArray());
    }

    /** Only what was given: an agent passes "" for a filter it does not mean, and kit= filtered for a kit with no name. */
    private static string Params(params (string Name, object? Value)[] pairs)
    {
        var sent = pairs.Where(p => p.Value != null && !(p.Value is string s && string.IsNullOrWhiteSpace(s)))
            .Select(p => p.Name + "=" + Esc(p.Value switch
            {
                bool b => b ? "true" : "false",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                var v => v!.ToString()!,
            }))
            .ToList();
        return sent.Count == 0 ? "" : "?" + string.Join("&", sent);
    }
}
