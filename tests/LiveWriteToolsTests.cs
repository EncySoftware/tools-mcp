using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using ToolsMcp;
using Xunit;
using static TestIds;

/** The seven tools that write into the open project, called as an agent calls them: the server, its worker process and ENCY in memory. */
[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class LiveWriteToolsTests : IDisposable
{
    private const string Answer = "TOOLS_MCP_TEST_ANSWER", Later = "TOOLS_MCP_TEST_LATER", Folder = "TOOLS_MCP_TEST_FOLDER";
    /** The units of the worker's project: "imperial", or "unsaid" for an ENCY that does not export operations; metric otherwise. */
    private const string ProjectUnits = "TOOLS_MCP_TEST_UNITS";
    private static readonly string Cutter = G("cutter"), Shelf = G("shelf");

    public static readonly TheoryData<string> Tools = new() { "import_project_gtc", "install_shelf_in_project", "apply_operation_cutting",
        "assign_installed_operation_tool", "assign_operation_mill", "assign_operation_drill", "apply_project_tool_changes" };

    private readonly Dictionary<string, string?> _environment =
        new[] { Answer, Later, Folder, ProjectUnits, LiveProjectChangeTools.Setting }.ToDictionary(n => n, Environment.GetEnvironmentVariable);
    private readonly Func<System.Diagnostics.ProcessStartInfo> _program = LocalEncyTools.Program;
    private readonly LiveBatchWorker.Limits _limits = LiveBatchWorker.Limits.Usual;
    private readonly string _folder = Directory.CreateTempSubdirectory("tools-mcp-writes").FullName;
    private readonly string _shelfName = "tools-mcp-test-" + Guid.NewGuid().ToString("N");
    private readonly int _pid = Random.Shared.Next(1_000_000_000, int.MaxValue);
    private readonly byte[] _toolFile;
    private readonly IToolsApi _site;
    private readonly LocalEncyTools _tools;

    public LiveWriteToolsTests()
    {
        Environment.SetEnvironmentVariable(LiveProjectChangeTools.Setting, "1");
        Environment.SetEnvironmentVariable(Folder, _folder);
        LocalEncyTools.Program = () => LiveBatchWorkerTests.Helper();
        SavedFiles.InsteadOfDownloads.Value = Path.Combine(_folder, "downloads");
        DrillFileCache.InsteadOfAppData.Value = Path.Combine(_folder, "drill-files");
        // a name of its own, so that the copy the tool keeps belongs to this test alone
        _toolFile = File.ReadAllBytes(FakeEncy.ToolFile(_folder, "Walter " + _shelfName));
        _site = DispatchProxy.Create<IToolsApi, SiteWithFiles>();
        var site = (SiteWithFiles)_site;
        site.Files = _toolFile;
        site.Shelf = _shelfName;
        site.Site.Components[Cutter] = new(new(Cutter, "MC326-12", "Mill", "MIL", 12, 83, "walter", "Walter catalogue", 3, true, false, false, null, true, "Walter"), null);
        site.Site.Compats[Cutter] = new(null, null, [], 0, [], [], 0, null,
            [new("P steel", "Slot milling", "ap 1xD", [["Rotational speed", "min. 4000 rpm ↔ max. 5000 rpm"], ["Feed rate", "800 mm/min"]])]);
        site.Site.Libraries[Shelf] = new(Shelf, _shelfName, default, default, [new(null, "T1", null, true, null, null, null, null, null,
            new(G("assembly"), "T1", null, [new(Cutter, "MC326-12", "walter", true, "Mill", "Walter catalogue", 12, 83, null)]))]);
        _tools = new(_site, new FakeTokens());
    }

    public void Dispose()
    {
        foreach (var (name, value) in _environment) Environment.SetEnvironmentVariable(name, value);
        LocalEncyTools.Program = _program;
        LiveBatchWorker.Limits.Usual = _limits;
        Directory.Delete(_folder, recursive: true);
    }

    /** The site of the other tests, with the files and the review they have no answer for. */
    public class SiteWithFiles : DispatchProxy
    {
        internal FakeToolsApi Site { get; } = new();
        internal byte[] Files { get; set; } = [];
        /** The tool file in inches, sent when it is asked for by a site that writes one. */
        internal byte[]? InchFiles { get; set; }
        /** The package of the shelf, where a test has one of its own, and the number of its products. */
        internal byte[]? Gtc { get; set; }
        internal int GtcParts { get; set; } = 1;
        /** What the site says the units of its tool file are; null for a site from before it said so. */
        internal string? FileUnits { get; set; }
        /** The units each tool file was asked in. */
        internal List<string?> Asked { get; } = [];
        internal string Shelf { get; set; } = "";
        internal JsonObject Review { get; set; } = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "ExportMill" or "ExportDrill" => Made(args!, () => ToolFile((string?)args![^1])),
            "BuildGtcPackage" => Made(args!, () => new GtcPackage(new HttpResponseMessage { Content = new ByteArrayContent(Gtc ?? Package()) },
                Shelf + "-gtc.zip", GtcParts, 0)),
            "ReviewCutting" => Task.FromResult(Review),
            _ => method.Invoke(Site, args)
        };

        private DownloadedFile ToolFile(string? units)
        {
            Asked.Add(units);
            return new("tool.sc12tool", units == "inch" && InchFiles != null ? InchFiles : Files, FileUnits);
        }

        private static Task<T> Made<T>(object?[] args, Func<T> file) =>
            args.OfType<CancellationToken>().Single() is { IsCancellationRequested: true } cancelled ? Task.FromCanceled<T>(cancelled) : Task.FromResult(file());

        private static byte[] Package()
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntry("product_data_files/0.p21");
                using var list = new StreamWriter(zip.CreateEntry("package_assortment.xml").Open());
                list.Write("<package_assortment><item><product_id>MC326-12</product_id></item></package_assortment>");
            }
            return buffer.ToArray();
        }
    }

    /** The other end, in a process of its own: the worker's commands on an ENCY in memory, and a person who answers as the test says. */
    internal static int Worker(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        LiveBatchWorker.Limits.Usual = LiveBatchWorker.Limits.Usual with { Rest = TimeSpan.FromMilliseconds(300) };
        string folder = Environment.GetEnvironmentVariable(Folder)!, answer = Environment.GetEnvironmentVariable(Answer) ?? "";
        var ency = new FakeEncy { Pid = int.Parse(args[1], CultureInfo.InvariantCulture) };
        ency.Units = Environment.GetEnvironmentVariable(ProjectUnits) switch { "unsaid" => null, { } set => set, null => "metric" };
        if (args.Contains("drill-assign")) ency.Selected = FakeEncy.Holes;
        if (answer == "yes, but ENCY is stuck") ency.OnWrite = _ => Thread.Sleep(Timeout.Infinite);
        if (answer == "yes, but ENCY is slow") ency.OnWrite = _ => Thread.Sleep(500);
        string? window = null;
        int before = 0;
        bool closed = false;
        var desk = new WorkerDesk(Console.In, Console.Out, Console.Error, new ApprovalWords(false), (_, text, disconnected) => {
            (window, before) = (text.Body, ency.Writes.Count);
            if (answer == "nowhere to ask") throw new InvalidOperationException("The confirmation window cannot open here.");
            if (answer != "none yet") return answer.StartsWith("yes", StringComparison.Ordinal);
            closed = SpinWait.SpinUntil(disconnected, TimeSpan.FromSeconds(20));
            return false;
        });
        try
        {
            if (args[0] == "cutting-preview")
            {
                Console.WriteLine("""{"status":"preview"}"""); // it only reads, and has no part in these tests but its reply
                return 0;
            }
            if (args[0] == "units") return EncyIpc.ReadUnits(args, ency.App, ency.Project(args[0]), Console.Out);
            if (args[0] == "read-again") desk = desk with { In = new StringReader(Meanwhile(ency, args, Console.In.ReadToEnd())) };
            return ency.Run(args, desk);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetBaseException().Message);
            return 1;
        }
        finally { File.WriteAllText(Path.Combine(folder, "worker.json"), JsonSerializer.Serialize(new { window, before, closed, writes = ency.Writes })); }
    }

    /** What became of the write in ENCY after its worker was stopped. The worker that reads again has an ENCY of its own, so it is done over there. */
    private static string Meanwhile(FakeEncy ency, string[] args, string input)
    {
        ency.OnWrite = null;
        string? later = Environment.GetEnvironmentVariable(Later);
        if (later == "busy") Thread.Sleep(Timeout.Infinite);
        ency.Occupied = later == "still in line";
        ency.Refuses = later == "made in the list only";
        if (later != "not made")
        {
            using var server = new ServerLine(input.Split('\n')[0], LiveBatchWorker.Proceed);
            ency.Run([args[2], args[1], .. args[3..]], new WorkerDesk(server, TextWriter.Null, TextWriter.Null, new ApprovalWords(false), (_, _, _) => true));
            ency.Writes.Clear();
        }
        return input;
    }

    private async Task<string> Call(string tool, CancellationToken cancel = default)
    {
        string path = FakeEncy.ProjectPath;
        ProjectToolChange[] changes = [new(FakeEncy.Slot, "42", "guid-42", "slot", 12, 20, NoInsideCorner: true)];
        return await (tool switch
        {
            "import_project_gtc" => _tools.ImportProjectGtc(_pid, path, FakeEncy.Package(_folder, "MC326-12"), cancellationToken: cancel),
            "install_shelf_in_project" => _tools.InstallShelfInProject(Shelf, _pid, path, cancellationToken: cancel),
            "apply_operation_cutting" => _tools.ApplyOperationCutting(Cutter, 1, "maximum", "rpm", "mm/min", _pid, path, FakeEncy.Slot, "metric",
                cancellationToken: cancel),
            "assign_installed_operation_tool" => _tools.AssignInstalledOperationTool(_pid, path, FakeEncy.Slot, "42", "guid-42", "metric", "slot", 12, 20,
                cancellationToken: cancel),
            "assign_operation_mill" => _tools.AssignOperationMill(_pid, path, FakeEncy.Slot, Cutter, cancellationToken: cancel),
            "assign_operation_drill" => _tools.AssignOperationDrill(_pid, path, FakeEncy.Holes, Cutter, cancellationToken: cancel),
            "apply_project_tool_changes" => new LiveProjectChangeTools().ApplyProjectToolChanges(_pid, path, "metric", changes,
                (string)JsonNode.Parse(await _tools.PreviewProjectToolChanges(_pid, path, "metric", changes))!["previewId"]!, confirmed: true,
                cancellationToken: cancel),
            _ => throw new ArgumentException(tool)
        });
    }

    private SiteWithFiles Files => (SiteWithFiles)(object)_site;

    /** The person says yes to whatever window opens. */
    private Task<string> Assign(string tool, string operationUnits = "auto")
    {
        Environment.SetEnvironmentVariable(Answer, "yes");
        return tool == "assign_operation_mill"
            ? _tools.AssignOperationMill(_pid, FakeEncy.ProjectPath, FakeEncy.Slot, Cutter, operationUnits: operationUnits)
            : _tools.AssignOperationDrill(_pid, FakeEncy.ProjectPath, FakeEncy.Holes, Cutter, operationUnits: operationUnits);
    }

    /** The site of an inch project: it sends the tool file in inches and says so. */
    private void SiteWritesInches()
    {
        Environment.SetEnvironmentVariable(ProjectUnits, "imperial");
        Files.FileUnits = "inch";
        Files.InchFiles = File.ReadAllBytes(FakeEncy.ToolFile(_folder, "Walter " + _shelfName, inches: true));
    }

    /** ENCY takes the numbers of a tool file as they stand: an inch project gets the file in inches, and the window says so. */
    [Theory]
    [InlineData("assign_operation_mill")]
    [InlineData("assign_operation_drill")]
    public async Task AnInchProjectGetsTheToolFileInInches(string tool)
    {
        SiteWritesInches();
        await Assign(tool);
        Assert.Equal(["inch"], Files.Asked);
        Assert.Contains("Ø0.4724 in · stands out 3.2677 in · shank Ø0.4724 in", (string?)Worked()["window"]);
        Assert.NotEmpty(Worked()["writes"]!.AsArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mm")]
    public async Task AMetricProjectGoesOnWithAFileInMillimetres(string? header)
    {
        Files.FileUnits = header;
        await Assign("assign_operation_mill");
        Assert.Equal([null], Files.Asked);
        Assert.Contains("Ø12 mm · stands out 83 mm · shank Ø12 mm", (string?)Worked()["window"]);
        Assert.NotEmpty(Worked()["writes"]!.AsArray());
    }

    [Fact]
    public async Task InAnInchProjectAnOlderSiteGetsNothingWritten()
    {
        Environment.SetEnvironmentVariable(ProjectUnits, "imperial");
        string reply = await Assign("assign_operation_mill");
        Assert.StartsWith("ERROR: ", reply);
        foreach (string road in new[] { "millimetres only", "install_shelf_in_project", "import_project_gtc", "machine kit" })
            Assert.Contains(road, reply);
        Assert.Empty(Worked()["writes"]!.AsArray());
        Assert.Null(Worked()["window"]);
        Assert.False(Directory.Exists(DrillFileCache.InsteadOfAppData.Value!));
    }

    [Theory]
    [InlineData("imperial", "mm")]
    [InlineData("metric", "inch")]
    public async Task AFileInOtherUnitsThanAskedIsNotWritten(string units, string sent)
    {
        Environment.SetEnvironmentVariable(ProjectUnits, units);
        Files.FileUnits = sent;
        string reply = await Assign("assign_operation_mill");
        Assert.StartsWith("ERROR: ", reply);
        Assert.Empty(Worked()["writes"]!.AsArray());
        Assert.Null(Worked()["window"]);
    }

    /** The answer says inches, the file does not: the worker reads it before it asks. */
    [Fact]
    public async Task TheFileItselfHasToBeInTheUnitsOfTheProject()
    {
        Environment.SetEnvironmentVariable(ProjectUnits, "imperial");
        Files.FileUnits = "inch";
        string reply = await Assign("assign_operation_mill");
        Assert.Contains("is in millimetres and the project in inches", reply);
        Assert.Empty(Worked()["writes"]!.AsArray());
        Assert.Null(Worked()["window"]);
    }

    [Fact]
    public async Task WhereEncyDoesNotSayTheUnitsTheAgentHasTo()
    {
        SiteWritesInches();
        Environment.SetEnvironmentVariable(ProjectUnits, "unsaid");
        string reply = await Assign("assign_operation_mill");
        Assert.Contains("operationUnits", reply);
        Assert.Empty(Files.Asked);

        await Assign("assign_operation_mill", "imperial");
        Assert.Equal(["inch"], Files.Asked);
        Assert.Contains("the agent says that the project is in inches", (string?)Worked()["window"]);
        Assert.NotEmpty(Worked()["writes"]!.AsArray());
    }

    [Fact]
    public async Task UnitsOtherThanEncysAreRefused()
    {
        Environment.SetEnvironmentVariable(ProjectUnits, "imperial");
        Assert.Equal("ERROR: The project is in inches. Use operationUnits imperial.", await Assign("assign_operation_mill", "metric"));
        Assert.Empty(Files.Asked);
    }

    /** A file in inches and one in millimetres are two files, also on the way into ENCY. */
    [Fact]
    public async Task TheFilesOfTheTwoUnitsAreKeptApart()
    {
        await Assign("assign_operation_mill");
        SiteWritesInches();
        await Assign("assign_operation_mill");
        Assert.Equal(2, Directory.GetFiles(DrillFileCache.InsteadOfAppData.Value!, "*.sc12tool").Length);
    }

    private JsonNode Worked() => JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "worker.json")))!;

    /** An update renames the program while the server runs: the error names the file, not the folder of the person who has it. */
    [Theory]
    [InlineData("list_project_tools")]
    [InlineData("assign_installed_operation_tool")]
    public async Task AProgramThatIsGoneIsNamedWithoutThePersonsFolder(string tool)
    {
        if (!OperatingSystem.IsWindows()) return; // the commands for ENCY are Windows only, and so are the paths they shorten
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LocalEncyTools.Program = () => new(Path.Combine(home, "tools-mcp-gone-" + Guid.NewGuid().ToString("N"), "tools-mcp.exe"));

        string said = tool == "list_project_tools" ? await _tools.ListProjectTools(_pid) : await Call(tool);

        Assert.StartsWith("ERROR: ", said);
        Assert.Contains("tools-mcp.exe", said);
        Assert.DoesNotContain(home, said, StringComparison.OrdinalIgnoreCase);
    }

    [Theory, MemberData(nameof(Tools))]
    public async Task ANoInTheWindowWritesNothingAndIsReportedAsDeclined(string tool)
    {
        Environment.SetEnvironmentVariable(Answer, "no");
        var reply = JsonNode.Parse(await Call(tool))!;
        var worked = Worked();
        Assert.NotNull((string?)worked["window"]);
        Assert.Empty(worked["writes"]!.AsArray());
        Assert.Equal("declined", (string?)reply["status"]);
        Assert.Equal("notApplied", (string?)reply["outcomes"]![0]!["status"]);
    }

    /** What was packed is no word on what was installed. After a no it is only the way to the package, inside the reply. */
    [Fact]
    public async Task ThePackageOfAShelfIsNamedWithoutReadingLikeASuccess()
    {
        void IsNamed(string? said)
        {
            Assert.StartsWith("Packaged 1/1", said);
            Assert.Contains("GTC: " + Path.Combine(SavedFiles.DefaultFolder, _shelfName + "-gtc"), said);
        }
        Environment.SetEnvironmentVariable(Answer, "no");
        IsNamed((string?)JsonNode.Parse(await Call("install_shelf_in_project"))!["package"]);
        Environment.SetEnvironmentVariable(Answer, "yes");
        string[] lines = (await Call("install_shelf_in_project")).Split('\n');
        Assert.StartsWith("ENCY PID ", lines[0]);
        IsNamed(lines[^1]);
    }

    /** The person knows the parts of a shelf by their names; a package of theirs from the disk stays as it is. */
    [Fact]
    public async Task ThePackageOfAShelfNamesItsPartsBesideTheirOrderNumbers()
    {
        Files.Gtc = FakeEncy.NamedPackage(("5745472", "R390-025A25-11M"), ("4511641", "R390-11 T3 08M-PM 1130"), ("MC326-12", "MC326-12"),
            ("7", "Plura Ø10 'long'"));
        Files.GtcParts = 4;
        Environment.SetEnvironmentVariable(Answer, "no");

        await Call("install_shelf_in_project");

        string window = (string)Worked()["window"]!;
        foreach (string line in new[] { "  R390-025A25-11M · 5745472", "  R390-11 T3 08M-PM 1130 · 4511641", "  MC326-12", "  Plura Ø10 'long' · 7" })
            Assert.Contains(line + Environment.NewLine, window);

        string file = Path.Combine(_folder, "own.zip");
        File.WriteAllBytes(file, Files.Gtc);
        await _tools.ImportProjectGtc(_pid, FakeEncy.ProjectPath, file);
        window = (string)Worked()["window"]!;
        Assert.Contains("  5745472" + Environment.NewLine, window);
        Assert.DoesNotContain("R390-025A25-11M", window);
    }

    /** The way an agent meets a project that was never saved: ENCY gives it no path to pass on. */
    [Theory]
    [InlineData("assign_operation_mill")]
    [InlineData("assign_operation_drill")]
    public async Task WithoutAProjectPathTheAgentHearsThatItHasToBeSaved(string tool)
    {
        string reply = await (tool == "assign_operation_mill" ? _tools.AssignOperationMill(_pid, "", FakeEncy.Slot, Cutter)
            : _tools.AssignOperationDrill(_pid, "", FakeEncy.Holes, Cutter));
        Assert.StartsWith("ERROR: ", reply);
        Assert.Contains("save it", reply);
    }

    [Theory, MemberData(nameof(Tools))]
    public async Task AYesInTheWindowIsFollowedByOneWrite(string tool)
    {
        Environment.SetEnvironmentVariable(Answer, "yes");
        string reply = await Call(tool);
        var worked = Worked();
        Assert.NotNull((string?)worked["window"]);
        Assert.Equal(0, (int)worked["before"]!);
        Assert.Equal(FakeEncy.OneWrite(tool switch {
            "import_project_gtc" or "install_shelf_in_project" => "import", "apply_operation_cutting" => "cutting",
            "assign_operation_mill" => "mill-assign", "assign_operation_drill" => "drill-assign", _ => "machine-assign" }),
            worked["writes"]!.AsArray().Select(w => (string)w!));
        Assert.DoesNotContain("ERROR", reply);
        Assert.DoesNotContain("declined", reply);
    }

    // ------------------------------------------------------------------ a call that is cancelled

    /** Cancels the call once the server has heard that the window is open or, after a yes, that the write has begun. */
    private async Task<string> Cancelled(string tool, string answer)
    {
        Environment.SetEnvironmentVariable(Answer, answer);
        string until = answer == "none yet" ? LiveBatchWorker.Waiting : "\"starting\"";
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LiveBatchWorker.Heard.Value = line => { if (line.Contains(until)) heard.TrySetResult(); };
        using var call = new CancellationTokenSource();
        var reply = Call(tool, call.Token);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await call.CancelAsync();
        return await reply;
    }

    [Theory, MemberData(nameof(Tools))]
    public async Task CancellingTheCallClosesTheWindow(string tool)
    {
        var reply = JsonNode.Parse(await Cancelled(tool, "none yet"))!;
        var worked = Worked();
        Assert.True((bool)worked["closed"]!);
        Assert.Empty(worked["writes"]!.AsArray());
        Assert.Equal("notApplied", (string?)reply["status"]);
        Assert.Equal("The call was cancelled. Nothing was written.", (string?)reply["detail"]);
    }

    /** The file for these three comes from the site first: a call given up by then goes no further, and says so. */
    [Theory]
    [InlineData("assign_operation_mill")]
    [InlineData("assign_operation_drill")]
    [InlineData("install_shelf_in_project")]
    public async Task ACallCancelledBeforeItsFileCameStartsNothing(string tool)
    {
        Environment.SetEnvironmentVariable(Answer, "yes");
        // the next call is told this: nothing was written, and no site is to blame
        Assert.Contains("The call was cancelled. Nothing was written.", await Call(tool, new CancellationToken(canceled: true)));
        Assert.False(File.Exists(Path.Combine(_folder, "worker.json")));
    }

    /** ENCY goes on with a write it has begun, whatever becomes of the worker: only the project can tell how it ended. */
    [Theory]
    [InlineData("made", "interrupted", "applied", "speed, feed and coolant were 3000 rpm")]
    [InlineData("made in the list only", "interrupted", "failed", "New in the project's tool list: Walter")]
    [InlineData("still in line", "interrupted", "stateUnknown", "It is not there now; ENCY may still be doing it.")]
    [InlineData("not made", "notApplied", "notApplied", null)]
    [InlineData("busy", "interrupted", "stateUnknown", "ENCY did not reply in time.")]
    public async Task AStoppedWriteIsReadAgain(string later, string status, string outcome, string? said)
    {
        Environment.SetEnvironmentVariable(Later, later);
        LiveBatchWorker.Limits.Usual = _limits with { Finish = TimeSpan.FromMilliseconds(200), ReadAgain = TimeSpan.FromSeconds(later == "busy" ? 1 : 20) };
        var reply = JsonNode.Parse(await Cancelled("assign_operation_mill", "yes, but ENCY is stuck"))!;
        Assert.Equal(status, (string?)reply["status"]);
        Assert.StartsWith("The call was cancelled.", (string?)reply["detail"]);
        Assert.Equal(later == "not made", ((string?)reply["detail"])!.EndsWith("Nothing was written."));
        var one = Assert.Single(reply["outcomes"]!.AsArray())!;
        Assert.Equal(outcome, (string?)one["status"]);
        if (said == null) Assert.Null(one["detail"]); else Assert.Contains(said, (string?)one["detail"]);
        // ENCY has overwritten them or is about to, and then nobody can read them any more
        if (outcome is "applied" or "stateUnknown") Assert.Contains("speed, feed and coolant were 3000 rpm · 400 mm/min · coolant 3 (Tool).", (string?)one["detail"]);
        Assert.Equal("Slot roughing", (string?)one["operation"]);
        Assert.Null(one["before"]);
        Assert.Null(one["speeds"]);
    }

    [Fact]
    public async Task ACancelledCallLetsABegunWriteFinish()
    {
        string reply = await Cancelled("assign_operation_mill", "yes, but ENCY is slow");
        Assert.StartsWith("Assigned project tool 103 to Slot roughing", reply);
    }

    /** No reply to a cancelled call leaves the server, so the next call says what was written: in the protocol's own messages. */
    [Fact]
    public async Task TheNextCallSaysWhatACancelledWriteReplied()
    {
        Environment.SetEnvironmentVariable(Answer, "yes, but ENCY is slow");
        var log = new KeptNotes();
        TaskCompletionSource? writing = null;
        int windows = 0;
        // set before the server starts, whose handlers take it over from there
        LiveBatchWorker.Heard.Value = line =>
        {
            if (line == LiveBatchWorker.Waiting) Interlocked.Increment(ref windows);
            if (line.Contains("\"starting\"")) writing?.TrySetResult();
        };
        var toServer = new Pipe();
        var fromServer = new Pipe();
        var clock = new TickingClock(); // nobody waits for the time a note takes to read
        var builder = LocalServer.Builder([], mcp =>
        {
            mcp.WithStreamServerTransport(toServer.Reader.AsStream(), fromServer.Writer.AsStream());
            if (!OperatingSystem.IsWindows()) mcp.WithTools<LocalEncyTools>(); // ENCY is in memory here
        }, clock);
        builder.Services.AddSingleton(_site);
        builder.Services.AddSingleton<TokenProvider>(new FakeTokens());
        builder.Logging.AddProvider(log);
        using var host = builder.Build();
        await host.StartAsync();
        using var client = new StreamWriter(toServer.Writer.AsStream()) { AutoFlush = true };
        using var server = new StreamReader(fromServer.Reader.AsStream());
        var answered = new List<int?>();

        Task Send(object message) => client.WriteAsync(JsonSerializer.Serialize(message) + "\n");
        Task Ask(int id, string method, object with) => Send(new { jsonrpc = "2.0", id, method, @params = with });
        Task Call(int id, string tool, object arguments) => Ask(id, "tools/call", new { name = tool, arguments });
        async Task<string> Reply(int id)
        {
            while (true)
            {
                var message = JsonNode.Parse((await server.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)))!)!;
                answered.Add((int?)message["id"]);
                if ((int?)message["id"] != id) continue;
                return string.Join('\n', message["result"]?["content"]?.AsArray().Select(c => (string?)c!["text"])
                    ?? [(string?)message["error"]?["message"]]);
            }
        }
        var assign = new { processId = _pid, projectPath = FakeEncy.ProjectPath, operationId = FakeEncy.Slot, toolId = "42",
            identity = "guid-42", operationUnits = "metric", mode = "slot", widthMm = 12, depthMm = 20 };
        async Task CancelWhileItWrites(int id)
        {
            writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Call(id, "assign_installed_operation_tool", assign);
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Send(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = id } });
        }

        await Ask(1, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        await Reply(1);
        await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
        await CancelWhileItWrites(2);
        await log.Next();
        // a call that fails before its method runs: what was kept goes with its error, or waits for the call after
        await Call(4, "describe_component", new { });
        string failed = await Reply(4);
        // the same write again, as an agent does after a time-out: it gets the first one's reply, and nobody is asked twice
        await Call(5, "assign_installed_operation_tool", assign);
        string next = await Reply(5);
        // a second one made in the same turn, before anything is read, is not made either
        await Call(51, "assign_installed_operation_tool", assign);
        Assert.Contains("Read the note of the reply before this one first.", await Reply(51));
        // asked for once more, with that reply read, it is made: nothing is refused for good
        clock.Pass(5);
        await Call(6, "assign_installed_operation_tool", assign);
        string again = await Reply(6);
        Assert.Equal(2, windows);
        await Call(7, "list_libraries", new { });
        string after = await Reply(7);

        Assert.DoesNotContain(2, answered);
        string told = failed + next;
        Assert.Single(Regex.Matches(told, "NOTE: an earlier call of assign_installed_operation_tool was cancelled"));
        // ahead of the reply they ride on
        Assert.StartsWith("NOTE: ", failed.Contains("NOTE: ") ? failed : next);
        Assert.Contains("T#5 End mill 12 new. The operation's speed, feed and coolant were 3000 rpm", told);
        Assert.EndsWith("ERROR: this call was not made. Read the above first, and call again only if it is still needed.", next);
        Assert.StartsWith("Slot roughing", again);
        Assert.DoesNotContain("NOTE:", again + after);
        // the log has it too, for a server that ends before another call
        Assert.Single(log.Lines, line => line.Contains("3000 rpm"));

        // and asked for again while the first is still finishing
        await CancelWhileItWrites(8);
        await Task.Delay(200); // the server takes in the cancel
        await Call(9, "assign_installed_operation_tool", assign);
        Assert.Contains("ERROR: this call was not made.", await Reply(9));
        Assert.Equal(3, windows);
        await log.Next();
        // the call after next at the latest is made, whether or not the one above could already give that reply
        string last = "not made";
        for (int id = 10; id <= 11 && last.Contains("not made"); id++)
        {
            clock.Pass(5);
            await Call(id, "assign_installed_operation_tool", assign);
            last = await Reply(id);
        }
        Assert.Contains("T#5 End mill 12 new", last);
        Assert.DoesNotContain("not made", last);
        Assert.Equal(4, windows);
        await host.StopAsync();
    }

    /** Hears what the server writes to its log about a reply it has kept. */
    private sealed class KeptNotes : ILoggerProvider, ILogger
    {
        private readonly SemaphoreSlim _kept = new(0);
        public ConcurrentQueue<string> Lines { get; } = new();
        public async Task Next() => Assert.True(await _kept.WaitAsync(TimeSpan.FromSeconds(10)), "nothing was kept");
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            string line = format(state, error);
            if (!line.StartsWith("NOTE: an earlier call", StringComparison.Ordinal)) return;
            Lines.Enqueue(line);
            _kept.Release();
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task WhereNoWindowCanOpenNothingIsWritten()
    {
        Environment.SetEnvironmentVariable(Answer, "nowhere to ask");
        var reply = JsonNode.Parse(await Call("assign_operation_mill"))!;
        Assert.Empty(Worked()["writes"]!.AsArray());
        Assert.Equal("notApplied", (string?)reply["status"]);
        Assert.Equal("The confirmation window cannot open here. Nothing was written.", (string?)reply["detail"]);
        Assert.Equal("Slot roughing", (string?)reply["outcomes"]![0]!["operation"]);
    }

    [Theory, MemberData(nameof(Tools))]
    public void TheAgentIsToldThatAWindowAsks(string tool)
    {
        var method = new[] { typeof(LocalEncyTools), typeof(LiveProjectChangeTools) }.SelectMany(t => t.GetMethods())
            .Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == tool);
        Assert.False(method.GetCustomAttribute<McpServerToolAttribute>()!.ReadOnly);
        string description = method.GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("window", description);
        Assert.Contains("declined", description);
    }

    /** What the site says about the values reaches the window; the agent cannot say it in the site's place. */
    [Fact]
    public async Task TheWindowSaysWhereTheSpeedsComeFrom()
    {
        Environment.SetEnvironmentVariable(Answer, "no");
        await Call("apply_operation_cutting");
        string window = (string)Worked()["window"]!;
        Assert.Contains("New: 5000 rpm · 800 mm/min", window);
        Assert.Contains("From: Walter MC326-12 · condition 1 · P steel · Slot milling · ap 1xD · the maker's maximum", window);
        Assert.Contains("Not checked for this operation: whether its tool is MC326-12 (it is not named so), material, kind of machining, depth of cut, width of cut, coolant, "
            + "limits of the machine and the holder", window);
    }

    private Task<string> ApplyReviewed(bool acceptUnverified = false, bool previewOnly = false) =>
        _tools.ApplyOperationCutting(Cutter, 2, "maximum", "rpm", "mm/min", _pid, FakeEncy.ProjectPath, FakeEncy.Slot, "metric",
            new CuttingPass("P steel", "Slot milling", ApMm: 5, MachineMaxRpm: 4500, MachineMaxFeedMmMin: 9000), "k1",
            previewOnly: previewOnly, acceptUnverified: acceptUnverified);

    private const string Reviewed = """
        {"article":"MC326-12","maker":"Walter","items":[{"key":"k1","condition":2,"kind":"article","material":"P steel","operation":"Slot milling",
         "status":"partial","checks":[{"field":"material","status":"verified"},{"field":"operation","status":"verified"},
         {"field":"apMm","status":"unknown"},{"field":"rpm","status":"limited"},{"field":"feedMmMin","status":"verified"}],
         "fixedPairs":[{"boundary":"maximum","rpm":4500,"feedMmMin":700}]}]}
        """;

    /** The site says in a sentence where the upper limit comes from, or that there is nothing to compare with. An older one leaves it out. */
    [Fact]
    public async Task AReviewedSpeedComesWithWhereItsLimitIsFrom()
    {
        const string checkedOnly = "Only supplied or published positive limits were checked.", nothing = "No speeds and feeds are published for this tool.";
        Environment.SetEnvironmentVariable(Answer, "yes");
        var review = ((SiteWithFiles)_site).Review = JsonNode.Parse(Reviewed)!.AsObject();
        Assert.Null(JsonNode.Parse(await ApplyReviewed(previewOnly: true))!["limitSource"]);
        review["limitSource"] = checkedOnly;
        Assert.Equal(checkedOnly, (string?)JsonNode.Parse(await ApplyReviewed(previewOnly: true))!["limitSource"]);
        var applied = JsonNode.Parse(await ApplyReviewed(acceptUnverified: true))!;
        Assert.Equal(("applied", checkedOnly), ((string?)applied["status"], (string?)applied["limitSource"]));

        const string noPair = "ERROR: no verified fixed pair for this boundary, correction and supplied limits.";
        review["items"]![0]!["fixedPairs"] = new JsonArray();
        Assert.Equal(noPair + " " + checkedOnly, await ApplyReviewed(previewOnly: true));
        review.Remove("limitSource");
        Assert.Equal(noPair, await ApplyReviewed(previewOnly: true));

        review["items"] = new JsonArray();
        review["limitSource"] = nothing;
        Assert.Equal("ERROR: the requested condition has changed or conflicts with this pass. " + nothing, await ApplyReviewed());
        review.Remove("limitSource");
        Assert.Equal("ERROR: the requested condition has changed or conflicts with this pass.", await ApplyReviewed());
    }

    [Fact]
    public async Task AcceptingTheUnverifiedLeavesTheWindowAndWhatItNames()
    {
        Environment.SetEnvironmentVariable(Answer, "no");
        ((SiteWithFiles)_site).Review = JsonNode.Parse(Reviewed)!.AsObject();
        Assert.StartsWith("ERROR: confirm the unverified", await ApplyReviewed());
        Assert.Contains("declined", await ApplyReviewed(acceptUnverified: true));
        var worked = Worked();
        string window = (string)worked["window"]!;
        Assert.Contains("New: 4500 rpm · 700 mm/min", window);
        Assert.Contains("Compared with what the agent entered: P steel · Slot milling · depth of cut 5 mm · machine up to 4500 rpm · machine up to 9000 mm/min", window);
        Assert.Contains("Not checked for this operation: whether its tool is MC326-12 (it is not named so), depth of cut, width of cut, coolant", window);
        Assert.Empty(worked["writes"]!.AsArray());
    }
}
