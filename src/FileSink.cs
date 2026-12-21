namespace ToolsMcp;

/// <summary>
/// Where a tool's file goes. At home it is saved to the person's disk (<see cref="LocalFiles"/>); on the hosted server it
/// is kept for an hour behind a link (<see cref="LinkFiles"/>), since an agent there has no disk of the person's to write
/// to. A refusal throws, and the tool's reply is then the refusal (Replies.WithToken).
/// </summary>
public interface IFileSink
{
    /** Throws when nothing can be delivered into that folder. Called before the site is asked for the file, so a refusal
     *  costs no build and no download. */
    void Check(string? folder);

    /** Delivers the file and says where it is: "Saved: &lt;path&gt;" or "Download (1 hour): &lt;link&gt;". */
    string Deliver(DownloadedFile file, string? folder);
    Task<string> Deliver(GtcPackage package, string? folder);
}

/// <summary>The person's disk: their Downloads, or the folder they name (<see cref="SavedFiles"/>).</summary>
public sealed class LocalFiles : IFileSink
{
    public static readonly LocalFiles Instance = new();

    public void Check(string? folder) { }

    public async Task<string> Deliver(GtcPackage package, string? folder) => "Saved: " + await SavedFiles.Save(package, folder);

    public string Deliver(DownloadedFile file, string? folder) => "Saved: " + SavedFiles.Save(file, folder);
}

/// <summary>
/// The hosted server: a link for an hour, the file kept as the calling person's (<see cref="DownloadStore"/>), within the
/// store's limits or, while a <see cref="WideShare"/> lasts, wider ones.
/// </summary>
public sealed class LinkFiles(DownloadStore store, string publicUrl, WideShare? wide = null, Func<DateTimeOffset>? clock = null) : IFileSink
{
    private DownloadStore.Room RoomOf(Caller caller) =>
        wide?.For(caller, store.Usual, clock?.Invoke() ?? DateTimeOffset.UtcNow) ?? store.Usual;

    public void Check(string? folder)
    {
        // The server never writes where an agent points.
        if (!string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("this server cannot save into a folder - leave folder out, and a link comes back");
        // and a person whose share is full hears it before the site builds a file that could not be kept
        if (Caller.Current is { } caller) store.EnsureRoom(caller.Owner, RoomOf(caller));
    }

    public async Task<string> Deliver(GtcPackage package, string? folder)
    {
        Check(folder);
        var caller = Caller.Current ?? throw new InvalidOperationException("a file is kept only for a signed-in person");
        var id = await store.KeepGtc(package, caller.Owner, RoomOf(caller));
        return Link(id, package.FileName);
    }

    private string Link(string id, string fileName) =>
        $"Download (1 hour): {publicUrl}/mcp/files/{id}/{Uri.EscapeDataString(DownloadStore.NameOf(fileName))}";

    public string Deliver(DownloadedFile file, string? folder)
    {
        Check(folder);
        var caller = Caller.Current ?? throw new InvalidOperationException("a file is kept only for a signed-in person");
        var id = store.Keep(file, caller.Owner, RoomOf(caller));
        return Link(id, file.FileName);
    }
}
