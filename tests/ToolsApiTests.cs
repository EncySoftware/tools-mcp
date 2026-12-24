using System.Net;
using ToolsMcp;
using Xunit;

public class ToolsApiTests
{
    private const string Library = """
        {"id":"L1","name":"Kept","createdAt":"2026-10-22T07:00:00Z","updatedAt":"2026-10-22T07:05:00Z",
         "items":[{"component":"c1","name":"10mm Drill","kit":"drills","present":false,"kind":"Drill",
                   "kitSlug":"drills","kitName":"Drills","diameterMm":10.0,"lengthMm":70.0,
                   "picture":false,"drawing":false,"custom":null}]}
        """;

    [Fact]
    public async Task WarehouseSuggestionsUseTheShelfAndItsCaller()
    {
        var stub = new StubHandler().OnJson("GET","/api/me/libraries/L1/items/C1/replacements","{}")
            .OnJson("GET","/api/me/libraries/L1/assemblies/A1/gap","{}");
        var api=StubHandler.Api(stub);
        await api.ShelfReplacements("L1","C1",0.2,1,"user");
        await api.AssemblyGap("L1","A1",0,"user");
        Assert.All(stub.Requests,r=>Assert.Equal("Bearer user",r.Authorization));
        Assert.Contains("diameterToleranceMm=0.2",stub.Requests[0].Uri.Query);
        Assert.Contains("page=1",stub.Requests[0].Uri.Query);
        Assert.Contains("after=0",stub.Requests[1].Uri.Query);
    }

    [Fact]
    public async Task EveryCallCarriesThePersonsToken()
    {
        var stub = new StubHandler().OnJson("GET", "/api/me", """{"sub":"s1","username":"alice","email":"alice@example.com"}""");

        var me = await StubHandler.Api(stub).GetMe("t1");

        Assert.Equal("alice", me.Username);
        Assert.Equal("Bearer t1", stub.Requests[0].Authorization);
    }

    /// <summary>The site keeps an insert only for a program that names itself. It is told the name and the version, and nothing more.</summary>
    [Fact]
    public async Task EveryRequestNamesTheProgramAndItsVersion()
    {
        var stub = new StubHandler().OnJson("GET", "/api/components", """{"total":0,"page":0,"size":50,"items":[]}""")
            .OnJson("POST", "/api/me/libraries", Library);
        var api = StubHandler.Api(stub);

        await api.FindComponents(new ComponentQuery(Query: "insert"), "t");
        await api.CreateLibrary("Kept", [new LibraryEntry("c1")], "t");

        Assert.Equal(["GET", "POST"], stub.Requests.Select(r => r.Method.Method));
        Assert.All(stub.Requests, r => Assert.Matches(@"^tools-mcp/\d+\.\d+\.\d+$", r.Program));
        Assert.EndsWith("/" + VersionCheck.Current, stub.Requests[0].Program);
    }

    /** The agent's words become the API's: section, for, pullable - and a filter not given is not sent at all. */
    [Fact]
    public async Task FinishingSearchPassesThePilotHoleAndThreadGeometry()
    {
        var stub = new StubHandler().OnJson("GET", "/api/operation-tools", "{}");
        var tapping = new OperationBrief("tapping", 6, null, 12, "blind", null, null, null, "steel", null, 0, 10,
            PilotDiameter: 5, PilotDepth: 16, Pitch: 1, Hand: "right");
        await StubHandler.Api(stub).FindOperationTools(tapping, "token");
        string url = stub.Requests.Single().Uri.OriginalString;
        foreach (var field in new[] { "operation=tapping", "pilotDiameter=5", "pilotDepth=16", "pitch=1", "hand=right" })
            Assert.Contains(field, url);
        Assert.DoesNotContain("includedAngle=", url);
        Assert.DoesNotContain("tolerance=", url);
    }

    [Fact]
    public async Task AdvancedMillingPassesFloorAndSurfaceConstraintsWithoutDroppingZero()
    {
        var stub=new StubHandler().OnJson("GET","/api/operation-tools","{}");
        await StubHandler.Api(stub).FindOperationTools(new OperationBrief("pocket",Width:8,Depth:10,
            NoInsideCorner:true,BottomRadius:0,PassDepth:2),"token");
        string url=stub.Requests.Single().Uri.OriginalString;
        Assert.Contains("bottomRadius=0",url);
        Assert.Contains("passDepth=2",url);
        Assert.DoesNotContain("surfaceRadius=",url);
        var surface=new StubHandler().OnJson("GET","/api/operation-tools","{}");
        await StubHandler.Api(surface).FindOperationTools(new OperationBrief("surface3d",Width:6,Depth:3,
            ToolShape:"ball",SurfaceRadius:4),"token");
        Assert.Contains("toolShape=ball",surface.Requests.Single().Uri.OriginalString);
        Assert.Contains("surfaceRadius=4",surface.Requests.Single().Uri.OriginalString);
    }

    [Fact]
    public async Task SearchSendsOnlyTheFiltersGivenUnderTheApisNames()
    {
        var stub = new StubHandler().OnJson("GET", "/api/components", """{"total":0,"page":0,"size":50,"items":[]}""");

        await StubHandler.Api(stub).FindComponents(
            new ComponentQuery(Query: "фреза Ø10", Buildable: true, MachineType: "mill", Size: 50), "t");

        string url = stub.Requests[0].Uri.OriginalString;
        Assert.Contains("q=%D1%84%D1%80%D0%B5%D0%B7%D0%B0%20%C3%9810", url);
        Assert.Contains("pullable=true", url);
        Assert.Contains("for=mill", url);
        Assert.Contains("page=0", url);
        Assert.Contains("size=50", url);
        Assert.DoesNotContain("kit=", url);
    }

    [Fact]
    public async Task AnUnknownComponentIsNullNotAnError()
    {
        var stub = new StubHandler().On("GET", "/api/components/c9", HttpStatusCode.NotFound,
            """{"status":404,"message":"component not found"}""");

        Assert.Null(await StubHandler.Api(stub).GetComponent("c9", "t"));
    }

    [Fact]
    public async Task AssemblyRoutesUseExactIdsPatchOnlyRequestedFieldsAndReadExportCounts()
    {
        var stub = new StubHandler().OnJson("PUT", "/api/me/libraries/L1/assemblies/A1", Library)
            .On("GET", "/api/me/libraries/L1/assemblies/A1/tool.sc12tool", HttpStatusCode.OK, "one")
            .On("GET", "/api/me/libraries/L1/tools.tom", HttpStatusCode.OK, "list",
                headers: new Dictionary<string, string> { ["X-Exported"] = "8", ["X-Left-Out"] = "2" });
        var api = StubHandler.Api(stub);
        await api.UpdateAssembly("L1", "A1", new AssemblyPatch(null, "T15", null, null, 0), "t");
        var body = System.Text.Json.Nodes.JsonNode.Parse(stub.Requests[0].Body!)!.AsObject();
        Assert.Equal(2, body.Count);
        Assert.Equal("T15", (string?)body["number"]);
        Assert.Equal(0, (double?)body["gaugeLengthMm"]);
        Assert.EndsWith(".sc12tool", (await api.ExportAssembly("L1", "A1", "t")).FileName);
        var export = await api.ExportToolList("L1", "t");
        Assert.Equal(8, export.Exported);
        Assert.Equal(new LeftOut(2, null), export.LeftOut);
        Assert.All(stub.Requests, r => Assert.Equal("Bearer t", r.Authorization));
    }

    [Fact]
    public async Task AnExpiredSignInIsAnHttpErrorWithItsStatus()
    {
        var stub = new StubHandler().On("GET", "/api/kits", HttpStatusCode.Unauthorized);

        var e = await Assert.ThrowsAsync<ToolsHttpException>(() => StubHandler.Api(stub).ListKits(null, null, null, "t"));
        Assert.Equal(401, e.Status);
    }

    // ------------------------------------------------------------------ a file's size on the hosted server

    private const long MB = 1024 * 1024;

    /**
     * The hosted server holds a file in memory before it keeps it, in a 512 MB container: each file used to be held twice,
     * and only then measured (final review, 2026-10-22). One over the limit is refused by its length, unread.
     */
    [Fact]
    public async Task AnImpossibleContentLengthIsRejectedBeforeOpeningTheStreamEvenWithoutAHostedCap()
    {
        var body = new Unread((long)Array.MaxLength + 1);
        var api = StubHandler.Api(new StubHandler().OnContent("GET", "/api/kits/mills/download", () => body));

        var error = await Assert.ThrowsAsync<IOException>(() => api.DownloadKit("mills", "t"));
        Assert.Contains("Content-Length", error.Message);
        Assert.False(body.WasRead);
    }

    [Fact]
    public async Task JsonAndDeleteResponsesAreDisposedAfterConsumption()
    {
        var list = new StringContent("[]");
        var stats = new StringContent("""{"totalSetups":12}""");
        var lookup = new StringContent("""{"results":[]}""");
        var deleted = new StringContent("");
        var stub = new StubHandler()
            .OnContent("GET", "/api/me/libraries", () => list)
            .OnContent("GET", "/api/components/mill/cutting-stats", () => stats)
            .OnContent("POST", "/api/components/bulk-lookup", () => lookup)
            .OnContent("DELETE", "/api/me/libraries/shelf", () => deleted);
        var api = StubHandler.Api(stub);

        Assert.Empty(await api.ListLibraries("t"));
        var result = await api.GetCuttingStats("mill", "t");
        Assert.Equal(12, result!["totalSetups"]!.GetValue<int>());
        Assert.Empty((await api.BulkLookupArticles(["mill"], "t"))["results"]!.AsArray());
        await api.DeleteLibrary("shelf", "t");
        foreach (var content in new[] { list, stats, lookup, deleted })
            await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AFileOverTheCapIsRefusedBeforeItsBodyIsRead()
    {
        var body = new Unread(MB + 1);
        var stub = new StubHandler().OnContent("POST", "/api/pull", () => body);
        var api = new ToolsApi(new HttpClient(stub), "https://tools.test/api") { MaxFile = MB };

        var e = await Assert.ThrowsAsync<DownloadStore.FullException>(() => api.BuildKit("Mills", ["c1"], [], "t"));

        Assert.Equal("a file holds at most 1 MB", e.Message);
        Assert.False(body.WasRead);
    }

    /** A chunked answer names no length: it is read up to the cap and no further. */
    [Fact]
    public async Task AFileWithoutALengthStopsAtTheCap()
    {
        var body = new Unsized(10 * MB);
        var stub = new StubHandler().OnContent("POST", "/api/pull", () => body);
        var api = new ToolsApi(new HttpClient(stub), "https://tools.test/api") { MaxFile = MB };

        var e = await Assert.ThrowsAsync<DownloadStore.FullException>(() => api.BuildKit("Mills", ["c1"], [], "t"));

        Assert.Equal("a file holds at most 1 MB", e.Message);
        Assert.True(body.Given <= MB + 128 * 1024, $"read {body.Given} bytes");
    }

    /** A kit is asked for as its index version writes it: the request names no socket shape, the site no longer reads one. */
    [Fact]
    public async Task AKitIsAskedForWithoutASocketShape()
    {
        var stub = new StubHandler()
            .On("POST", "/api/pull", HttpStatusCode.OK, "kit", "attachment; filename=\"Mills.mKit\"", "application/octet-stream")
            .On("POST", "/api/me/libraries/L1/pull", HttpStatusCode.OK, "kit", "attachment; filename=\"L.mKit\"", "application/octet-stream");
        var api = StubHandler.Api(stub);

        await api.BuildKit("Mills", ["c1"], [], "t");
        await api.ExportLibrary("L1", "t");

        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, r => Assert.DoesNotContain("sockets", r.Body ?? "", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AFileWithinTheCapComesWhole()
    {
        var stub = new StubHandler()
            .OnContent("POST", "/api/pull", () => new ByteArrayContent(Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray()))
            .OnContent("GET", "/api/kits/mills/download", () => new Unsized(3000));
        var api = new ToolsApi(new HttpClient(stub), "https://tools.test/api") { MaxFile = MB };

        Assert.Equal(Enumerable.Range(0, 1000).Select(i => (byte)i), (await api.BuildKit("Mills", ["c1"], [], "t")).File.Bytes);
        Assert.Equal(3000, (await api.DownloadKit("mills", "t")).Bytes.Length);
    }

    /** A body that says how long it is and must not be read. */
    private sealed class Unread(long length) : HttpContent
    {
        public bool WasRead { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            WasRead = true;
            throw new InvalidOperationException("the body was read");
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            WasRead = true;
            throw new InvalidOperationException("the body was read");
        }

        protected override bool TryComputeLength(out long size)
        {
            size = length;
            return true;
        }
    }

    /** A body of zeros that names no length, handed out as it is read and counted. */
    private sealed class Unsized(long size) : HttpContent
    {
        private readonly Zeros _stream = new(size);
        public long Given => _stream.Given;

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            _stream.CopyToAsync(stream);

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(_stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class Zeros(long size) : Stream
    {
        public long Given { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, size - Given);
            Array.Clear(buffer, offset, n);
            Given += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TheSpindleGoesToTheSiteByName()
    {
        var stub = new StubHandler().OnJson("GET", "/api/components/c1/assembly",
            """{"steps":[],"reachesSpindle":true,"stoppedBecause":"mounts in a Capto C6 spindle"}""");

        var chain = await StubHandler.Api(stub).GetAssembly("c1", "Capto C6", "t");

        Assert.Equal("?spindle=Capto%20C6", stub.Requests[0].Uri.Query);
        Assert.Equal("mounts in a Capto C6 spindle", chain!.StoppedBecause);
        await StubHandler.Api(stub).GetAssembly("c1", null, "t");
        Assert.Equal("", stub.Requests[1].Uri.Query);
    }

    /** A library named in Cyrillic comes back as filename*=UTF-8''… and is saved under that name, not its escapes. */
    [Fact]
    public async Task AFileKeepsTheNameTheServerGaveIt()
    {
        var stub = new StubHandler().On("POST", "/api/me/libraries/L1/pull", HttpStatusCode.OK, "kit-bytes",
            "attachment; filename*=UTF-8''%D0%A2%D0%BE%D0%BA%D0%B0%D1%80%D0%BA%D0%B0.mKit", "application/octet-stream");

        var file = (await StubHandler.Api(stub).ExportLibrary("L1", "t")).File;

        Assert.Equal("Токарка.mKit", file.FileName);
        Assert.Equal("kit-bytes"u8.ToArray(), file.Bytes);
    }

    /** The site leaves a part the catalogue no longer has out of the kit, and answers 200 all the same. */
    [Theory]
    [InlineData("7", 7)]
    [InlineData("0", 0)]
    [InlineData(null, null)]
    public async Task ALibraryAsAKitSaysHowManyPartsAreNotInIt(string? header, int? missing)
    {
        var headers = new Dictionary<string, string>();
        if (header != null) headers["X-Missing"] = header;
        var stub = new StubHandler().On("POST", "/api/me/libraries/L1/pull", HttpStatusCode.OK, "kit",
            "attachment; filename=\"Shelf.mKit\"", "application/octet-stream", headers);

        Assert.Equal(missing, (await StubHandler.Api(stub).ExportLibrary("L1", "t")).Missing);
    }

    /** A part can be in the catalogue and yet not in the kit. The site counts those and gives the reasons, percent-encoded: names are in any script. */
    [Theory]
    [InlineData("/api/pull")]
    [InlineData("/api/me/libraries/L1/pull")]
    public async Task AKitSaysWhichPartsAreNotInItAndWhy(string path)
    {
        async Task<LeftOut?> Left(params (string Name, string Value)[] headers)
        {
            var stub = new StubHandler().On("POST", path, HttpStatusCode.OK, "kit", "attachment; filename=\"K.mKit\"", "application/octet-stream",
                headers.ToDictionary(h => h.Name, h => h.Value));
            var api = StubHandler.Api(stub);
            return path == "/api/pull" ? (await api.BuildKit("K", ["c1"], [], "t")).LeftOut : (await api.ExportLibrary("L1", "t")).LeftOut;
        }
        const string why = "Фреза Ø50, 45°: no shank published; ER32 100%: no bore";

        Assert.Equal(new LeftOut(2, why), await Left(("X-Left-Out", "2"), ("X-Left-Out-Why", Uri.EscapeDataString(why))));
        Assert.Equal(new LeftOut(2, null), await Left(("X-Left-Out", "2")));
        Assert.Equal(new LeftOut(0, null), await Left(("X-Left-Out", "0")));
        Assert.Null(await Left()); // an older site
    }

    /** A GTC package says how many of the picks had no place in it: our own parts, a supplier's row with no class. */
    [Fact]
    public async Task AGtcPackageSaysHowManyPicksWereLeftOut()
    {
        var stub = new StubHandler().On("POST", "/api/pull/gtc", HttpStatusCode.OK, "zip",
            "attachment; filename=\"Spindle-gtc.zip\"", "application/zip",
            new Dictionary<string, string> { ["X-Left-Out"] = "2", ["X-Without-Model"] = "1" });

        using var package = await StubHandler.Api(stub).BuildGtcPackage("Spindle", ["c1", "c2", "c3"], "t");

        Assert.Equal("Spindle-gtc.zip", package.FileName);
        Assert.Equal(3L, package.Length);
        Assert.Equal(2, package.LeftOut);
        Assert.Contains("without a supplier STEP model: 1", package.ModelNotice);
        Assert.Equal("""{"name":"Spindle","ids":["c1","c2","c3"],"assemblies":[]}""", stub.Requests[0].Body);
    }

    /** Which insert belongs to which mill goes with the pick: a bare list of ids leaves the site to guess by the order. */
    [Fact]
    public async Task APickSaysWhichPartsArePutTogether()
    {
        var stub = new StubHandler()
            .On("POST", "/api/pull", HttpStatusCode.OK, "kit", "attachment; filename=\"K.mKit\"", "application/octet-stream")
            .On("POST", "/api/pull/gtc", HttpStatusCode.OK, "zip", "attachment; filename=\"K-gtc.zip\"", "application/zip");
        var api = StubHandler.Api(stub);

        await api.BuildKit("K", ["m1", "i1"], [], "t", assemblies: [["m1", "i1"]]);
        using var package = await api.BuildGtcPackage("K", ["m1", "i1"], "t", assemblies: [["m1", "i1"]]);

        Assert.Equal("""{"name":"K","ids":["m1","i1"],"custom":[],"assemblies":[["m1","i1"]]}""", stub.Requests[0].Body);
        Assert.Equal("""{"name":"K","ids":["m1","i1"],"assemblies":[["m1","i1"]]}""", stub.Requests[1].Body);
    }

    /** The site may name a time, and by this computer's clock that can be over already. */
    [Theory]
    [InlineData(7, new[] { 7d })]
    [InlineData(-3, new double[0])]
    public async Task ABusyGtcBuildHonoursRetryAfter(int secondsFromNow, double[] waited)
    {
        int calls = 0;
        var clock = new QuickClock();
        var stub = new StubHandler().OnReply("POST", "/api/pull/gtc", () =>
        {
            if (++calls > 1) return new HttpResponseMessage { Content = FakeToolsApi.GtcContent(1) };
            var busy = Busy();
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(clock.Now.AddSeconds(secondsFromNow));
            return busy;
        });
        using var package = await Api(stub, clock).BuildGtcPackage("Mills", ["c1"], "t");
        Assert.Equal(2, calls);
        Assert.Equal(waited, clock.Waits.Select(wait => wait.TotalSeconds));
        Assert.Equal("Mills-gtc.zip", package.FileName);
    }

    private static ToolsApi Api(StubHandler stub, TimeProvider clock) =>
        new(new HttpClient(stub), "https://tools.test/api") { Clock = clock };

    /** A site that is busy, and says when to come back only where it is told to. */
    private static HttpResponseMessage Busy(int? retryAfterSeconds = null)
    {
        var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Content = new StringContent("""{"status":429,"message":"too many concurrent bulk lookups"}""") };
        if (retryAfterSeconds is { } seconds)
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return busy;
    }

    /** The site looks up two lists at a time for everybody, and turns the third away without saying when to come back. */
    [Theory]
    [InlineData(null, 5)]
    [InlineData(2, 2)]
    public async Task ABusyListLookupIsTriedAgain(int? retryAfterSeconds, int waited)
    {
        int calls = 0;
        var clock = new QuickClock();
        var stub = new StubHandler().OnReply("POST", "/api/components/bulk-lookup", () => ++calls < 3
            ? Busy(retryAfterSeconds)
            : new HttpResponseMessage { Content = new StringContent("""{"results":[]}""", System.Text.Encoding.UTF8, "application/json") });

        var found = await Api(stub, clock).BulkLookupArticles(["R390"], "t");

        Assert.NotNull(found["results"]);
        Assert.Equal([TimeSpan.FromSeconds(waited), TimeSpan.FromSeconds(waited)], clock.Waits);
        Assert.Equal(3, stub.Requests.Count);
        Assert.All(stub.Requests, r => Assert.Equal("""{"articles":["R390"]}""", r.Body));
    }

    /** It also runs two analog searches at a time and makes two files, for everybody together. */
    [Theory]
    [InlineData("GET", "/api/components/c1/analogs")]
    [InlineData("POST", "/api/pull")]
    [InlineData("POST", "/api/custom-tool")]
    [InlineData("POST", "/api/me/libraries/L1/pull")]
    [InlineData("GET", "/api/me/libraries/L1/tools.tom")]
    [InlineData("GET", "/api/me/libraries/L1/assemblies/A1/tool.sc12tool")]
    [InlineData("GET", "/api/mills/c1/tool.sc12tool")]
    [InlineData("GET", "/api/drills/c1/tool.sc12tool")]
    public async Task WhatABusySiteTurnsAwayIsAskedForAgain(string method, string path)
    {
        int calls = 0;
        var clock = new QuickClock();
        var stub = new StubHandler().OnReply(method, path, () => ++calls < 3 ? Busy() : new HttpResponseMessage { Content = new StringContent("{\"total\":7}") });

        Assert.Equal("{\"total\":7}", await Asked(Api(stub, clock), path));

        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], clock.Waits);
        Assert.Equal(3, stub.Requests.Count);
        Assert.Single(stub.Requests.Select(r => r.Body).Distinct());
    }

    /** What the site sends for each of the requests it takes only a few of at a time. */
    private static async Task<string?> Asked(ToolsApi api, string path, CancellationToken cancel = default)
    {
        string request = path["/api/".Length..];
        if (request == "components/c1/analogs") return (await api.GetComponentAnalogs("c1", 0.2, true, 0, 20, "t", cancel))?.ToJsonString();
        if (request == "components/bulk-lookup") return (await api.BulkLookupArticles(["R390"], "t", cancel)).ToJsonString();
        if (request == "pull/gtc")
        {
            using var package = await api.BuildGtcPackage("Mills", ["c1"], "t", cancel);
            return package.FileName;
        }
        var file = request switch
        {
            "pull" => (await api.BuildKit("Mills", ["c1"], [], "t", cancel)).File,
            "custom-tool" => await api.BuildCustomTool(new CustomTool("Drill", 8, 70), "t", cancel),
            "me/libraries/L1/pull" => (await api.ExportLibrary("L1", "t", cancel)).File,
            "me/libraries/L1/tools.tom" => (await api.ExportToolList("L1", "t", cancel)).File,
            "me/libraries/L1/assemblies/A1/tool.sc12tool" => await api.ExportAssembly("L1", "A1", "t", cancel),
            "mills/c1/tool.sc12tool" => await api.ExportMill("c1", null, null, "t", cancel),
            _ => await api.ExportDrill("c1", null, null, "t", cancel)
        };
        return System.Text.Encoding.UTF8.GetString(file.Bytes);
    }

    /** One of them that nobody waits for any more must not go on asking: it would take the place of one that somebody does. */
    [Theory]
    [InlineData("GET", "/api/components/c1/analogs")]
    [InlineData("POST", "/api/components/bulk-lookup")]
    [InlineData("POST", "/api/pull")]
    [InlineData("POST", "/api/pull/gtc")]
    [InlineData("POST", "/api/custom-tool")]
    [InlineData("POST", "/api/me/libraries/L1/pull")]
    [InlineData("GET", "/api/me/libraries/L1/tools.tom")]
    [InlineData("GET", "/api/me/libraries/L1/assemblies/A1/tool.sc12tool")]
    [InlineData("GET", "/api/mills/c1/tool.sc12tool")]
    [InlineData("GET", "/api/drills/c1/tool.sc12tool")]
    public async Task WhatWasGivenUpIsNotAskedForAgain(string method, string path)
    {
        var clock = new StandingClock();
        var stub = new StubHandler().OnReply(method, path, () => Busy());
        using var call = new CancellationTokenSource();
        var asked = Asked(Api(stub, clock), path, call.Token);
        await clock.Waiting(1);

        await call.CancelAsync();

        await clock.Waiting(0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(stub.Requests);
    }

    /** Nor is one that is under way waited for to its end. */
    [Fact]
    public async Task ARequestThatWasGivenUpEnds()
    {
        var stub = new StubHandler { Silent = true };
        using var call = new CancellationTokenSource();
        var asked = StubHandler.Api(stub).BulkLookupArticles(["R390"], "t", call.Token);
        Assert.False(stub.Requests.Single().GivenUp.IsCancellationRequested);

        await call.CancelAsync();

        Assert.True(stub.Requests.Single().GivenUp.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /** After three more tries, or where it would have to be waited for over half a minute in all, its refusal is the answer. */
    [Theory]
    [InlineData(null, 4, 15)]
    [InlineData(10, 4, 30)]
    [InlineData(20, 2, 20)]
    [InlineData(30, 2, 30)]
    [InlineData(31, 1, 0)]
    public async Task ASiteThatStaysBusyIsNotAskedForEver(int? retryAfterSeconds, int requests, int waited)
    {
        var clock = new QuickClock();
        var stub = new StubHandler().OnReply("POST", "/api/components/bulk-lookup", () => Busy(retryAfterSeconds));

        var refused = await Assert.ThrowsAsync<ToolsHttpException>(
            () => Api(stub, clock).BulkLookupArticles(["R390"], "t"));

        Assert.Equal(429, refused.Status);
        Assert.Contains("too many concurrent bulk lookups", refused.Body);
        Assert.Equal(requests, stub.Requests.Count);
        Assert.Equal(waited, clock.Waits.Sum(wait => wait.TotalSeconds));
    }

    /** The client's cancel comes to the tool: each of them hands it on to what it asks the site for. */
    [Theory]
    [InlineData("find_component_analogs")]
    [InlineData("bulk_lookup_articles")]
    [InlineData("build_kit")]
    [InlineData("build_gtc_package")]
    [InlineData("build_custom_tool")]
    [InlineData("export_library")]
    [InlineData("export_tool_list")]
    [InlineData("export_assembly")]
    [InlineData("export_shelf_gtc")]
    public async Task ACancelledCallAsksTheSiteForNothing(string tool)
    {
        string id = TestIds.G("c1");
        var stub = new StubHandler().OnJson("GET", "/api/me/libraries/" + id,
            $$$"""{"id":"{{{id}}}","name":"Shop","items":[{"present":true,"assembly":{"id":"A1","parts":[{"component":"{{{id}}}","present":true}]}}]}""");
        var (api, tokens, cancelled) = (StubHandler.Api(stub), new FakeTokens(), new CancellationToken(canceled: true));

        string reply = await (tool switch
        {
            "find_component_analogs" => new AdvancedTools(api, tokens).FindComponentAnalogs(id, cancellationToken: cancelled),
            "bulk_lookup_articles" => new AdvancedTools(api, tokens).BulkLookupArticles(["R390"], cancelled),
            "build_kit" => new BuildTools(api, tokens).BuildKit("Mills", [id], cancellationToken: cancelled),
            "build_gtc_package" => new BuildTools(api, tokens).BuildGtcPackage("Mills", [id], cancellationToken: cancelled),
            "build_custom_tool" => new BuildTools(api, tokens).BuildCustomTool("drill", 8, 70, cancellationToken: cancelled),
            "export_library" => new LibraryTools(api, tokens).ExportLibrary(id, cancellationToken: cancelled),
            "export_tool_list" => new LibraryTools(api, tokens).ExportToolList(id, cancellationToken: cancelled),
            "export_assembly" => new LibraryTools(api, tokens).ExportAssembly(id, id, cancellationToken: cancelled),
            _ => new LibraryTools(api, tokens).ExportShelfGtc(id, cancellationToken: cancelled)
        });

        Assert.StartsWith("ERROR: tools.encycam.com did not answer", reply);
        Assert.Equal(tool == "export_shelf_gtc" ? ["/api/me/libraries/" + id] : [], stub.Requests.Select(r => r.Uri.AbsolutePath));
    }

    /** The web server's page, half of an answer, nothing: none of it is an answer, and the parser's words for it tell a person nothing. */
    [Theory]
    [InlineData("<html><body>Back soon</body></html>")]
    [InlineData("""{"id":"L1","name":""")]
    [InlineData("")]
    public async Task AnAnswerThatCannotBeReadIsNoAnswer(string sent)
    {
        var stub = new StubHandler().OnJson("GET", "/api/me", sent).OnJson("GET", "/api/me/libraries/L1", sent).OnJson("PUT", "/api/me/libraries/L1", sent);
        var api = StubHandler.Api(stub);

        foreach (var asked in new Func<Task>[] { () => api.GetMe("t"), () => api.GetLibrary("L1", "t"), () => api.RenameLibrary("L1", "Shop", "t") })
        {
            var e = await Assert.ThrowsAsync<UnreadableAnswerException>(asked);
            Assert.Equal("tools.encycam.com sent an answer that cannot be read", e.Message);
            Assert.IsAssignableFrom<HttpRequestException>(e); // which is what a side question may end in
        }
    }

    [Fact]
    public async Task APlainFileNameIsKept()
    {
        var stub = new StubHandler().On("GET", "/api/kits/drills/download", HttpStatusCode.OK, "db",
            "attachment; filename=\"Drills_D1-20.mKit\"", "application/octet-stream");

        Assert.Equal("Drills_D1-20.mKit", (await StubHandler.Api(stub).DownloadKit("drills", "t")).FileName);
    }

    [Fact]
    public async Task RemoveSendsTheItemsToTheRemoveRoute()
    {
        var stub = new StubHandler().OnJson("POST", "/api/me/libraries/L1/items/remove", Library);

        await StubHandler.Api(stub).RemoveFromLibrary("L1", [new LibraryEntry(Component: "c1")], "t");

        Assert.Equal(HttpMethod.Post, stub.Requests[0].Method);
        Assert.Equal("""{"items":[{"component":"c1"}]}""", stub.Requests[0].Body);
    }

    /** A PUT with items re-checks them all on the server; a rename sends the name and nothing else. */
    [Fact]
    public async Task RenameSendsTheNameOnly()
    {
        var stub = new StubHandler().OnJson("PUT", "/api/me/libraries/L1", Library);

        await StubHandler.Api(stub).RenameLibrary("L1", "New", "t");

        Assert.Equal("""{"name":"New"}""", stub.Requests[0].Body);
    }

    [Fact]
    public async Task ParsesALibraryWithAWithdrawnItem()
    {
        var stub = new StubHandler().OnJson("GET", "/api/me/libraries/L1", Library);

        var library = await StubHandler.Api(stub).GetLibrary("L1", "t");

        Assert.NotNull(library);
        Assert.False(library.Items[0].Present);
        Assert.Equal("10mm Drill", library.Items[0].Name);
    }

    /// <summary>The site says which part an assembly cuts with, and which parts are inserts.</summary>
    [Fact]
    public async Task ReadsTheCutterAndTheInsertsOfAShelfsAssembly()
    {
        var stub = new StubHandler().OnJson("GET", "/api/me/libraries/L1", """{"id":"L1","name":"Shop","items":[{"present":true,"assembly":{"id":"A1","cutter":1,"parts":[{"name":"chuck","present":true},{"name":"mill","present":true},{"name":"insert","present":true,"seat":"round RD10"}]}}]}""");

        var assembly = (await StubHandler.Api(stub).GetLibrary("L1", "t"))!.Items[0].Assembly!;

        Assert.Equal("mill", assembly.CutterPart()!.Name);
        Assert.Equal("round RD10", Assert.Single(assembly.Inserts()).Seat);
    }

    /// <summary>A place the assembly does not have names nothing, and the cutter is the last part, as where none is named.</summary>
    [Theory]
    [InlineData("2")]
    [InlineData("-1")]
    [InlineData("null")]
    public async Task ACutterThatIsNoneOfThePartsIsTheLastOne(string cutter)
    {
        var stub = new StubHandler().OnJson("GET", "/api/me/libraries/L1", """{"id":"L1","name":"Shop","items":[{"present":true,"assembly":{"id":"A1","cutter":CUTTER,"parts":[{"name":"chuck","present":true},{"name":"mill","present":true}]}}]}"""
            .Replace("CUTTER", cutter));

        var assembly = (await StubHandler.Api(stub).GetLibrary("L1", "t"))!.Items[0].Assembly!;

        Assert.Equal("mill", assembly.CutterPart()!.Name);
        Assert.Empty(assembly.Inserts());
    }

    /** An agent passes "" for a filter it does not mean: sent as kit=, it filtered for a kit with no name. */
    [Fact]
    public async Task BlankFiltersAreNotSent()
    {
        var stub = new StubHandler().OnJson("GET", "/api/components", """{"total":0,"page":0,"size":20,"items":[]}""");

        await StubHandler.Api(stub).FindComponents(new ComponentQuery(Query: "", Kit: "  ", Maker: "Iscar"), "t");

        string url = stub.Requests[0].Uri.OriginalString;
        Assert.Contains("maker=Iscar", url);
        Assert.DoesNotContain("q=", url);
        Assert.DoesNotContain("kit=", url);
    }
}
