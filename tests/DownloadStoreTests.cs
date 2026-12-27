using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using ToolsMcp;
using Xunit;

/** The hosted server's files: an hour each behind a random id, within a file's, a person's and the server's limits. */
public sealed class DownloadStoreTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tools-files-" + Guid.NewGuid().ToString("N")[..8]);
    private DateTimeOffset _now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private DownloadStore Store() => new(_root, () => _now);

    /** Megabytes, not hundreds of them: 1 MB a file, 3 MB a person, 5 MB in all. */
    private DownloadStore Small() => new(_root, () => _now, 1 * MB, 3 * MB, 5 * MB);

    private static DownloadedFile Mb(string name) => new(name, new byte[MB]);

    private int Kept() => Directory.Exists(_root) ? Directory.GetDirectories(_root).Length : 0;

    [Fact]
    public void KeepsAFileUnderARandomId()
    {
        var store = Store();
        var id = store.Keep(new DownloadedFile("Mills.mKit", [1, 2, 3]), "user:anna");
        Assert.Matches("^[0-9a-f]{32}$", id);
        var found = store.Find(id);
        Assert.NotNull(found);
        Assert.Equal("Mills.mKit", found.Value.Name);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(found.Value.Path));
        Assert.NotEqual(id, store.Keep(new DownloadedFile("Mills.mKit", [1, 2, 3]), "user:anna"));
    }

    [Fact]
    public async Task AStreamedGtcCanExceedTheByteArrayLimitAndUsesItsActualShare()
    {
        var store = new DownloadStore(_root, () => _now, 16, 2048, 4096);
        using var package = new GtcPackage(new HttpResponseMessage { Content = FakeToolsApi.GtcContent(2) }, "kit.zip", 3, 1);
        var id = await store.KeepGtc(package, "anna", store.Usual);
        Assert.Equal(package.Length, new FileInfo(store.Find(id)!.Value.Path).Length);
        using var next = new GtcPackage(new HttpResponseMessage { Content = FakeToolsApi.GtcContent(2) }, "next.zip", 2, 0);
        await Assert.ThrowsAsync<DownloadStore.FullException>(() =>
            store.KeepGtc(next, "anna", new DownloadStore.Room(package.Length!.Value, 4096)));
    }

    private sealed class PausedRead(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(token);
            return await base.ReadAsync(buffer, token);
        }
    }

    [Fact]
    public async Task AnInProgressGtcReservesRoomAndSurvivesTheSweep()
    {
        using var content = FakeToolsApi.GtcContent(1);
        var bytes = await content.ReadAsByteArrayAsync();
        using var source = new PausedRead(bytes);
        using var package = new GtcPackage(new HttpResponseMessage { Content = new StreamContent(source) }, "kit.zip", 1, 0);
        var store = new DownloadStore(_root, () => _now, 16, bytes.Length, bytes.Length);
        var writing = store.KeepGtc(package, "anna", store.Usual);
        try
        {
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, store.Purge());
            Assert.Throws<DownloadStore.FullException>(() => store.Keep(new DownloadedFile("other", [1]), "boris"));
        }
        finally { source.Resume.TrySetResult(); }
        Assert.NotNull(store.Find(await writing));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATruncatedOrIncompleteGtcNeverBecomesALink(bool truncate)
    {
        var bytes = await FakeToolsApi.GtcContent(1).ReadAsByteArrayAsync();
        if (truncate) Array.Resize(ref bytes, bytes.Length - 22);
        using var package = new GtcPackage(new HttpResponseMessage { Content = new ByteArrayContent(bytes) },
            "kit.zip", 2, 0);
        var store = Small();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.KeepGtc(package, "anna", store.Usual));
        Assert.Equal(0, Kept());
    }

    [Theory]
    [InlineData("backups")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void TheSweepAndQuotasIgnoreFoldersOutsideTheStore(string name)
    {
        var store = new DownloadStore(_root, () => _now, 1, 1, 1);
        var folder = Directory.CreateDirectory(Path.Combine(_root, name));
        var other = Path.Combine(folder.FullName, "latest.zip");
        File.WriteAllBytes(other, [1, 2]);

        Assert.Equal(0, store.Purge());
        var id = store.Keep(new DownloadedFile("Mills.mKit", [1]), "user:anna");
        Assert.NotNull(store.Find(id));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(other));
    }

    [Fact]
    public void ALinkLivesAnHour()
    {
        var store = Store();
        var id = store.Keep(new DownloadedFile("Mills.mKit", [1]), "user:anna");
        _now += TimeSpan.FromMinutes(59);
        Assert.NotNull(store.Find(id));
        _now += TimeSpan.FromMinutes(2);
        Assert.Null(store.Find(id));
        Assert.Equal(1, store.Purge());
        Assert.Equal(0, Kept());
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../../etc")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public void AnUnknownOrMalformedIdFindsNothing(string id) => Assert.Null(Store().Find(id));

    [Fact]
    public void AFileOverTheLimitIsRefusedAndNotKept()
    {
        var e = Assert.Throws<DownloadStore.FullException>(() =>
            Store().Keep(new DownloadedFile("big.mKit", new byte[DownloadStore.MaxFile + 1]), "user:anna"));
        Assert.Equal("a file holds at most 100 MB", e.Message);
        Assert.Equal(0, Kept());
    }

    [Fact]
    public void APersonOverTheirShareIsRefused()
    {
        var store = Small();
        for (var i = 0; i < 3; i++) store.Keep(Mb($"k{i}.mKit"), "user:anna");
        var e = Assert.Throws<DownloadStore.FullException>(() => store.Keep(new DownloadedFile("one.mKit", [1]), "user:anna"));
        Assert.Equal("your links hold 3 MB - wait for older ones to expire (1 hour)", e.Message);
        Assert.Equal(3, Kept());
        store.Keep(new DownloadedFile("one.mKit", [1]), "user:boris"); // someone else's share is untouched

        _now += TimeSpan.FromMinutes(61); // the hour passes, and the share is free again
        store.Keep(Mb("k3.mKit"), "user:anna");
    }

    /** A call may bring wider limits than the store's own (WideShare): the share and the total are counted against those. */
    [Fact]
    public void AWiderRoomIsCountedForThatCallOnly()
    {
        var store = Small();
        var wide = new DownloadStore.Room(Share: 6 * MB, Total: 7 * MB);
        for (var i = 0; i < 6; i++) store.Keep(Mb($"k{i}.mKit"), "user:anna", wide);
        Assert.Equal("your links hold 6 MB - wait for older ones to expire (1 hour)",
            Assert.Throws<DownloadStore.FullException>(() => store.Keep(Mb("k6.mKit"), "user:anna", wide)).Message);
        Assert.Equal(new DownloadStore.Room(3 * MB, 5 * MB), store.Usual);
        Assert.Throws<DownloadStore.FullException>(() => store.EnsureRoom("user:anna")); // her usual share is over
        store.Keep(Mb("b.mKit"), "user:boris", store.Usual with { Total = 7 * MB });
        Assert.Equal("the server's file space is full - try again later",
            Assert.Throws<DownloadStore.FullException>(() => store.EnsureRoom("user:carl", store.Usual with { Total = 7 * MB })).Message);
    }

    /** A room that keeps part of the disk free (a wider share's) refuses a file that would take the disk below it. */
    [Fact]
    public void ARoomThatKeepsTheDiskFreeRefusesAFileThatWouldNot()
    {
        long free = 3 * MB;
        var store = new DownloadStore(_root, () => _now, 1 * MB, 3 * MB, 5 * MB, () => free);
        var room = new DownloadStore.Room(Share: 3 * MB, Total: 5 * MB, KeepFree: 2 * MB);
        store.Keep(Mb("a.mKit"), "user:anna", room); // 3 MB free less 1 MB leaves the 2 MB it keeps
        free = 3 * MB - 1;
        Assert.Equal("the server's file space is full - try again later",
            Assert.Throws<DownloadStore.FullException>(() => store.Keep(Mb("b.mKit"), "user:anna", room)).Message);
        store.Keep(Mb("c.mKit"), "user:anna"); // the usual room does not look at the disk
        free = 2 * MB - 1;
        Assert.Throws<DownloadStore.FullException>(() => store.EnsureRoom("user:boris", room));
    }

    /** The disk's free space comes from the nearest folder that exists: the store's own appears with its first file. */
    [Fact]
    public void TheDisksFreeSpaceIsReadBeforeTheFirstFile() =>
        Assert.True(DownloadStore.FreeSpaceOf(Path.Combine(_root, "files", "not-yet")) > 0);

    [Fact]
    public void AFullStoreRefusesEveryone()
    {
        var store = Small();
        foreach (var owner in new[] { "user:a", "user:a", "user:a", "user:b", "user:b" }) store.Keep(Mb("k.mKit"), owner);
        var e = Assert.Throws<DownloadStore.FullException>(() => store.Keep(new DownloadedFile("one.mKit", [1]), "user:c"));
        Assert.Equal("the server's file space is full - try again later", e.Message);
    }

    /** A dot-name is the store's own (".owner", ".expires"): a file named like one must not overwrite it. */
    [Fact]
    public void AFileNamedLikeTheStoresOwnKeepsItsLink()
    {
        var store = Store();
        var id = store.Keep(new DownloadedFile(".expires", [7]), "user:anna");
        var found = store.Find(id);
        Assert.NotNull(found);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(found.Value.Path));
    }

    [Fact]
    public async Task TheJanitorSweepsAsSoonAsItStarts()
    {
        var store = Store();
        store.Keep(new DownloadedFile("Mills.mKit", [1]), "user:anna");
        _now += TimeSpan.FromHours(2);
        using var janitor = new DownloadJanitor(store, NullLogger<DownloadJanitor>.Instance);
        await janitor.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && Kept() > 0; i++) await Task.Delay(20);
        await janitor.StopAsync(CancellationToken.None);
        Assert.Equal(0, Kept());
        Assert.Equal(TimeSpan.FromMinutes(10), DownloadJanitor.Every);
    }
}
