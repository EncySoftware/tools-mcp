using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ToolsMcp;
using Xunit;

/** Whatever the command, nothing is written into the open project before the person at the computer has said yes in the window. */
[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class LiveWriteApprovalTests : IDisposable
{
    public static readonly TheoryData<string> Commands =
        new() { "import", "cutting", "machine-assign", "mill-assign", "drill-assign", "tool-plan" };

    private const string Rpm = "ConditionsSection.Spindle.Speed.RPM";

    private readonly string? _switch = Environment.GetEnvironmentVariable(LiveProjectChangeTools.Setting);
    private readonly LiveBatchWorker.Limits _limits = LiveBatchWorker.Limits.Usual;
    private readonly string _folder = Directory.CreateTempSubdirectory("tools-mcp-writes").FullName;
    private readonly FakeEncy _ency = new();
    private ApprovalText? _window;
    private string _toolName = "Walter MC326 12", _units = "metric", _rpm = "5000", _feed = "800";
    private string[] _planned = [FakeEncy.Slot];
    private ProjectToolChange _change = new(FakeEncy.Slot, "42", "guid-42", "slot", 12, 20, NoInsideCorner: true);

    public LiveWriteApprovalTests()
    {
        Environment.SetEnvironmentVariable(LiveProjectChangeTools.Setting, "1");
        LiveBatchWorker.Limits.Usual = _limits with { Rest = TimeSpan.FromMilliseconds(300) };
    }

    public void Dispose()
    {
        LiveBatchWorker.Limits.Usual = _limits;
        Environment.SetEnvironmentVariable(LiveProjectChangeTools.Setting, _switch);
        Directory.Delete(_folder, recursive: true);
    }

    private WorkerDesk Desk(TextReader input, TextWriter output, Func<bool>? answer = null, bool russian = false, TextWriter? progress = null) =>
        new(input, output, progress ?? TextWriter.Null, new ApprovalWords(russian), (_, text, _) => { _window = text; return answer!(); });

    /** The arguments the server gives the worker, and the line it sends it. */
    private (string[] Args, string Input) Command(string name)
    {
        string path = _ency.ActivePath;
        if (name == "drill-assign") _ency.Selected = FakeEncy.Holes;
        // the tool file is asked in the units of the project: ENCY's word, or the agent's where it gives none
        string fileUnits = _ency.Units ?? _units;
        bool inches = fileUnits == "imperial";
        return name switch
        {
            "import" => (["import", "7", path, FakeEncy.Package(_folder, "MC326-12", "DC150-06"), ""], ""),
            "cutting" => (["cutting", "7", path, FakeEncy.Slot, _units, "rpm", _rpm, "mm/min", _feed],
                JsonSerializer.Serialize(new CuttingSource("Walter", "MC326-12", 3, "P steel", "Slot milling", null, "maximum", null, null,
                    ["material", "limits"]), AuditOutput.Json)),
            "machine-assign" => (["machine-assign", "7", _units, "slot", "12", "20", "0", "", path, FakeEncy.Slot, _change.ToolId, _change.Identity], ""),
            "mill-assign" => (["mill-assign", "7", path, FakeEncy.Slot, FakeEncy.ToolFile(_folder, _toolName, origin: "cutter-1", inches: inches), fileUnits], ""),
            "drill-assign" => (["drill-assign", "7", path, FakeEncy.Holes, FakeEncy.ToolFile(_folder, "Walter DC150 6", 6, inches: inches), fileUnits], ""),
            "tool-plan" => (["tool-plan", "7", "apply"], JsonSerializer.Serialize(Confirmed(_planned), AuditOutput.Json)),
            _ => throw new ArgumentException(name)
        };
    }

    /** A plan as the agent sends it once it has seen the preview. */
    private ToolPlanRequest Confirmed(params string[] operations)
    {
        var request = new ToolPlanRequest(FakeEncy.ProjectPath, _units, operations.Select(id => _change with { OperationId = id }).ToArray());
        using var output = new StringWriter();
        _ency.Run(["tool-plan", "7", "preview"], Desk(new StringReader(JsonSerializer.Serialize(request, AuditOutput.Json)), output));
        var preview = JsonNode.Parse(output.ToString())!;
        Assert.Equal("ready", (string?)preview["status"]);
        return request with { PreviewId = (string?)preview["previewId"], Confirmed = true };
    }

    private string Run(string command, Func<bool> answer, bool goAhead = true, bool russian = false)
    {
        var (args, input) = Command(command);
        using var output = new StringWriter();
        using var server = new ServerLine(goAhead ? [input, LiveBatchWorker.Proceed] : [input]);
        if (!goAhead) server.HangUp();
        _ency.Run(args, Desk(server, output, answer, russian));
        return output.ToString().Trim();
    }

    [Theory, MemberData(nameof(Commands))]
    public void NothingIsWrittenBeforeThePersonSaysYes(string command)
    {
        List<string>? before = null;
        Run(command, () => { before = [.. _ency.Writes]; return true; });
        Assert.NotNull(before); // the window did open
        Assert.Empty(before);
        Assert.Equal(FakeEncy.OneWrite(command), _ency.Writes);
    }

    [Theory, MemberData(nameof(Commands))]
    public void ANoWritesNothingAndIsReportedAsDeclined(string command)
    {
        var reply = JsonNode.Parse(Run(command, () => false))!;
        Assert.Empty(_ency.Writes);
        Assert.Equal("declined", (string?)reply["status"]);
        Assert.Contains("did not confirm", (string?)reply["detail"]);
        var outcome = Assert.Single(reply["outcomes"]!.AsArray())!;
        Assert.Equal("notApplied", (string?)outcome["status"]);
        Assert.NotNull((string?)outcome[command == "import" ? "package" : "operation"]);
    }

    /** The server gives its go-ahead after the yes, as long as the call is alive. Without it the yes comes too late. */
    [Theory, MemberData(nameof(Commands))]
    public void AYesIsNotEnoughOnceTheCallIsGone(string command)
    {
        Run(command, () => true, goAhead: false);
        Assert.NotNull(_window);
        Assert.Empty(_ency.Writes);
    }

    [Theory, MemberData(nameof(Commands))]
    public void AnotherProjectOpenedMeanwhileIsLeftAlone(string command)
    {
        try { Run(command, () => { _ency.ActivePath = Path.GetFullPath("/parts/other.stcp"); return true; }); }
        catch (InvalidOperationException e) { Assert.Contains("project changed", e.Message); }
        Assert.NotNull(_window);
        Assert.Empty(_ency.Writes);
    }

    /** A project that was never saved has no path, and nothing tells it from another new one that is opened meanwhile. */
    [Theory, MemberData(nameof(Commands))]
    public void AProjectThatWasNeverSavedHasToBeSavedFirst(string command)
    {
        _ency.ActivePath = "";
        string refusal = Assert.ThrowsAny<Exception>(() => Run(command, () => true)).GetBaseException().Message;
        Assert.Contains("never been saved", refusal);
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    /** The agent gets the name of the file, not the folders of the person's profile. */
    [Theory]
    [InlineData("import")]
    [InlineData("mill-assign")]
    [InlineData("drill-assign")]
    public void AFileThatIsGoneMeanwhileIsNamedAlone(string command)
    {
        string name = "";
        var reply = JsonNode.Parse(Run(command, () => {
            string file = Assert.Single(Directory.GetFiles(_folder));
            name = Path.GetFileName(file);
            File.Delete(file);
            return true;
        }))!;
        Assert.Equal("stale", (string?)reply["status"]);
        string said = (string)reply["outcomes"]![0]!["detail"]!;
        Assert.Contains(name, said);
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain(_folder, said); // elsewhere the folder is in nobody's profile
        Assert.Empty(_ency.Writes);
    }

    [Theory, MemberData(nameof(Commands))]
    public void WhatTheWindowShowedIsCheckedAgainBeforeTheWrite(string command)
    {
        var reply = JsonNode.Parse(Run(command, () => {
            // someone works in the project while the window is open
            foreach (var operation in _ency.Operations) operation.ToolId = null;
            _ency.Installed.Add(new(1, "Tap M6"));
            return true;
        }))!;
        Assert.Empty(_ency.Writes);
        Assert.Equal(command == "tool-plan" ? "stalePreview" : "stale", (string?)reply["status"]);
    }

    /** Two commands can have their windows open at once. What they write is still written one after the other. */
    [Theory, MemberData(nameof(Commands))]
    public void NothingIsWrittenWhileAnotherChangeIsBeingMade(string command)
    {
        Exception? refusal = null;
        _ency.OnWrite = _ => {
            _ency.OnWrite = null;
            var another = new Thread(() => refusal = Record.Exception(() => Run(command, () => true)));
            another.Start();
            another.Join();
        };
        Run("cutting", () => true);
        Assert.Contains("Another change is being", refusal?.Message);
        Assert.Equal(FakeEncy.OneWrite("cutting"), _ency.Writes);
    }

    [Theory, MemberData(nameof(Commands))]
    public void TheWorkerHeedsTheSwitchToo(string command)
    {
        var (args, input) = Command(command);
        Environment.SetEnvironmentVariable(LiveProjectChangeTools.Setting, null);
        Assert.Throws<InvalidOperationException>(() => _ency.Run(args, Desk(new StringReader(input), TextWriter.Null, () => true)));
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    [Fact]
    public void WhatIsAlreadyThereNeedsNoWindow()
    {
        _ency.Operations[0].ToolId = "42";
        var reply = JsonNode.Parse(Run("machine-assign", () => true))!;
        Assert.Equal("unchanged", (string?)reply["status"]);
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    // ------------------------------------------------------------------ what the window says

    private string Window(string command, bool russian = false)
    {
        Run(command, () => false, russian: russian);
        return _window!.Body;
    }

    [Theory, MemberData(nameof(Commands))]
    public void TheWindowNamesTheProjectAndTheWayOut(string command)
    {
        string body = Window(command);
        Assert.Contains("Project: " + FakeEncy.ProjectPath, body);
        Assert.Contains("closes in 30 minutes and nothing is changed", body);
        Assert.Equal(("ENCY · Confirm changes (1)", "Apply", "Cancel"), (_window!.Title, _window.Apply, _window.Cancel));
        if (command == "import") return;
        Assert.Contains(command == "drill-assign" ? $"Bolt holes ({FakeEncy.Holes})" : $"Slot roughing ({FakeEncy.Slot})", body);
    }

    [Fact]
    public void AToolIsShownWithItsSizeAndNumber()
    {
        string body = Window("mill-assign");
        Assert.Contains($"Now: {FakeEncy.OldMill} · T#3 · ID 41", body);
        Assert.Contains("New: Walter MC326 12 · Ø12 mm · stands out 83 mm · shank Ø12 mm · teeth: 4", body);
        Assert.Contains("Holder: HSK63A ER32", body);
        // the file says 15, and ENCY does not look at it
        Assert.Contains("T number: ENCY gives the next one after the largest in the list", body);
        foreach (string command in new[] { "machine-assign", "tool-plan" })
        {
            body = Window(command);
            Assert.Contains($"Now: {FakeEncy.OldMill} · Ø8 mm · working length 25 mm · T#3 · ID 41", body);
            Assert.Contains($"New: {FakeEncy.NewMill} · Ø12 mm · working length 30 mm · T#5 · ID 42", body);
            Assert.Contains("ENCY copies the feed, spindle speed, coolant and holder it keeps with the tool", body);
            Assert.Contains("for a tool that no operation uses they are often ENCY's defaults, 200 rpm and 200 mm/min", body);
        }
        Assert.Contains("Speed, feed and coolant now: 3000 rpm · 400 mm/min · coolant 3 (Tool)", Window("machine-assign"));
    }

    // ------------------------------------------------------------------ what a tool from a file changes besides the tool

    /** The file of a tool has no speeds, so ENCY puts its defaults in the place of the operation's own. */
    [Theory]
    [InlineData("mill-assign", "metric", "3000 rpm · 400 mm/min · coolant 3 (Tool)", "200 rpm · 200 mm/min · coolant 1 (Flood)")]
    [InlineData("drill-assign", "metric", "1500 rpm · 150 mm/min · coolant 1 (Flood)", "200 rpm · 200 mm/min · coolant 1 (Flood)")]
    [InlineData("mill-assign", "imperial", "3000 rpm · 10160 mm/min (400 in/min) · coolant 3 (Tool)", "200 rpm · 127 mm/min (5 in/min) · coolant 1 (Flood)")]
    [InlineData("mill-assign", null, "3000 rpm · 400 mm/min or in/min · coolant 3 (Tool)", "200 rpm · 200 mm/min or 5 in/min · coolant 1 (Flood)")]
    public void TheWindowSaysWhichSpeedsAreLostAndWhichCome(string command, string? units, string now, string after)
    {
        _ency.Units = units;
        string body = Window(command);
        Assert.Contains("Speed, feed and coolant now: " + now, body);
        Assert.Contains($"After the change: {after}. These are ENCY's defaults: the tool's file has no cutting data.", body);
    }

    /** The cutter has been in the project since an earlier import. The person has set its overhang, and another operation uses it too. */
    private void ImportBefore()
    {
        Run("mill-assign", () => true);
        _ency.Operations[2].ToolId = "103";
        _ency.Tools[^1].Overhang = 62;
        _ency.Writes.Clear();
    }

    [Fact]
    public void AToolOfTheSameNameIsNamedWithEveryOperationThatUsesIt()
    {
        Assert.DoesNotContain("already has a tool of this name", Window("mill-assign"));
        ImportBefore();
        string body = Window("mill-assign");
        Assert.Contains("The project already has a tool of this name: Walter MC326 12 · T#8 · ID 103", body);
        Assert.Contains($"  Slot roughing ({FakeEncy.Slot})", body);
        Assert.Contains($"  Side finishing ({FakeEncy.Side})", body);
        Assert.Contains("ENCY may replace it in these operations by the new one, with its overhang and holder", body);
        Assert.Contains("the speed, feed and coolant that ENCY keeps with it, not the defaults", body);
    }

    /** ENCY goes by where a tool comes from, and nobody can ask it that. Such a tool keeps its number and brings its own speeds, not the defaults named above. */
    [Fact]
    public void AToolThatIsThereUnderAnotherNameIsSpokenOfToo()
    {
        ImportBefore();
        _ency.Tools[^1].Speeds[Rpm] = 4000d;
        _toolName = "T1 slot"; // the same cutter: the assembly was renamed on the site since
        Assert.Contains("If the project has this tool from an earlier import under another name, ENCY replaces that one, in every operation that uses it. "
            + "It then keeps its T number, and this operation gets the speed, feed and coolant that ENCY keeps with it, not the defaults.", Window("mill-assign"));
        Assert.Contains("Если этот инструмент уже попал в проект раньше под другим именем, ENCY заменит его во всех операциях, где он стоит. "
            + "Номер T тогда останется прежним, а эта операция получит обороты, подачу и СОЖ, которые ENCY хранит с ним, а не значения по умолчанию.", Window("mill-assign", russian: true));
        Run("mill-assign", () => true);
        Assert.Equal((8, 4000d), (_ency.Tools[^1].get_ToolNumber(), _ency.Operations[0].Used[Rpm]));
    }

    [Theory]
    [InlineData("speed")]
    [InlineData("coolant")]
    [InlineData("overhang")]
    [InlineData("corner radius")]
    [InlineData("operation")]
    public void WhatAnImportTakesAwayIsCheckedAgainBeforeTheWrite(string edited)
    {
        ImportBefore();
        var reply = JsonNode.Parse(Run("mill-assign", () => {
            // someone works in the project while the window is open
            if (edited == "speed") _ency.Operations[0].Set("ConditionsSection.Spindle.Speed.RPM", 5000d);
            if (edited == "coolant") _ency.Operations[0].Set("ConditionsSection.Coolant.Mist", true);
            if (edited == "overhang") _ency.Tools[^1].Overhang = 70;
            if (edited == "corner radius") _ency.Tools[^1].CornerRadius = 0.8;
            if (edited == "operation") _ency.Operations[2].ToolId = "42";
            return true;
        }))!;
        Assert.Equal("stale", (string?)reply["status"]);
        Assert.Empty(_ency.Writes);
    }

    [Fact]
    public void TheReplyGivesTheOldSpeedsAndSaysHowToSetThem()
    {
        string reply = Run("mill-assign", () => true);
        Assert.Contains("speed, feed and coolant were 3000 rpm · 400 mm/min · coolant 3 (Tool)", reply);
        Assert.Contains("They are now 200 rpm · 200 mm/min · coolant 1 (Flood), ENCY's defaults: the tool's file has no cutting data.", reply);
        Assert.Contains("apply_operation_cutting", reply);
        Assert.DoesNotContain("already had this tool", reply);
        reply = Run("machine-assign", () => true);
        Assert.Contains("speed, feed and coolant were 200 rpm · 200 mm/min · coolant 1 (Flood)", reply);
    }

    /** The tools of the project's list bring their own speeds, so the reply of a plan says of each operation what it had. */
    [Fact]
    public void TheReplyOfAPlanGivesTheSpeedsOfEachOperation()
    {
        string plan = JsonSerializer.Serialize(Confirmed(FakeEncy.Slot, FakeEncy.Side), AuditOutput.Json);
        _ency.Operations[2].Set(Rpm, 7000d); // the preview has no speeds, so it still holds
        using var output = new StringWriter();
        using var progress = new StringWriter();
        using var server = new ServerLine(plan, LiveBatchWorker.Proceed);
        _ency.Run(["tool-plan", "7", "apply"], Desk(server, output, () => true, progress: progress));
        Assert.DoesNotContain("3000 rpm", _window!.Body);
        var reply = JsonNode.Parse(output.ToString())!;
        Assert.Equal("complete", (string?)reply["status"]);
        const string now = " They are now 200 rpm · 200 mm/min · coolant 1 (Flood).";
        string[] said = ["The operation's speed, feed and coolant were 3000 rpm · 400 mm/min · coolant 3 (Tool)." + now,
            "The operation's speed, feed and coolant were 7000 rpm · 900 mm/min · coolant 1 (Flood), 2 (Mist)." + now];
        Assert.Equal(said, reply["outcomes"]!.AsArray().Select(o => (string)o!["detail"]!));
        Assert.StartsWith("apply_operation_cutting sets a speed and feed", (string?)reply["detail"]);
        Assert.DoesNotContain("\"speeds\"", output.ToString());
        // the server knows them too when the worker is stopped before it replies
        Assert.Equal(said, ApprovedWrites.LastKnown([new(FakeEncy.Slot, "notApplied"), new(FakeEncy.Side, "notApplied")], progress.ToString()).Select(o => o.Detail));
    }

    /**
     * A change that was cut short leaves speeds in an operation's properties that it does not work with. ENCY puts its own back
     * when it is asked for the units, so it is asked for every operation, once, and before anything is read there.
     */
    [Theory]
    [InlineData(9999d)]
    [InlineData("half a number")]
    public void TheReplyOfAPlanDoesNotTakeWhatWasLeftThereForTheOldSpeeds(object left)
    {
        _planned = [FakeEncy.Slot, FakeEncy.Side];
        _ency.Operations[0].Values[Rpm] = _ency.Operations[2].Values[Rpm] = left;
        List<string>? before = null;
        var reply = JsonNode.Parse(Run("tool-plan", () => { before = [.. _ency.Exported]; return true; }))!;
        Assert.Equal(_planned, before);
        Assert.Equal([.. _planned, FakeEncy.Slot], _ency.Exported); // after the yes the units are asked once more
        Assert.Equal(["were 3000 rpm", "were 6000 rpm"],
            reply["outcomes"]!.AsArray().Select(o => Regex.Match((string?)o!["detail"] ?? "", @"were \d+ rpm").Value));
    }

    /** Once ENCY has overwritten them they are gone. So an operation whose speeds nobody can read is refused before anyone is asked. */
    [Theory]
    [InlineData("machine-assign", FakeEncy.Slot)]
    [InlineData("mill-assign", FakeEncy.Slot)]
    [InlineData("tool-plan", FakeEncy.Slot)]
    [InlineData("tool-plan", FakeEncy.Side)]
    public void SpeedsThatNobodyCanReadAreNotOverwritten(string command, string operation)
    {
        _planned = [FakeEncy.Slot, FakeEncy.Side];
        var unreadable = _ency.Operations.Single(o => o.GetId() == operation);
        unreadable.Set(Rpm, "none");
        string refusal = Assert.ThrowsAny<Exception>(() => Run(command, () => true)).GetBaseException().Message;
        if (command == "tool-plan")
        {
            Assert.StartsWith("Could not read the speed, feed and coolant that the change overwrites (", refusal);
            Assert.EndsWith($"). Operation: {unreadable.Name} [{operation}].", refusal);
        }
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    /** What keeps one from being read mostly keeps them all. The server passes 300 characters on, and nine names with their ids filled them: why was cut off. */
    [Theory]
    [InlineData(2, "")]
    [InlineData(9, " and 7 more")]
    public void TheRefusalOfAWholePlanSaysWhy(int count, string more)
    {
        for (int i = 1; i <= count; i++)
            _ency.Operations.Add(new(_ency, Guid.NewGuid().ToString(), $"Pocket finishing {i}", "TST2DContouringOp", "41", FakeEncy.Speeds(3000, 400, "Tool")));
        var unreadable = _ency.Operations[^count..];
        _planned = [.. unreadable.Select(o => o.GetId())];
        unreadable.ForEach(o => o.Set(Rpm, "none"));

        string said = LiveBatchWorker.Reason(Assert.ThrowsAny<Exception>(() => Run("tool-plan", () => true)).GetBaseException().Message);

        Assert.StartsWith("Could not read the speed, feed and coolant that the change overwrites (", said);
        Assert.EndsWith($"). Operations: Pocket finishing 1 [{_planned[0]}], Pocket finishing 2 [{_planned[1]}]{more}.", said);
        Assert.Null(_window);
    }

    [Theory]
    [InlineData("machine-assign", "stale")]
    [InlineData("tool-plan", "stalePreview")]
    public void SpeedsThatNobodyCanReadAfterTheYesAreNotOverwrittenEither(string command, string status)
    {
        var reply = JsonNode.Parse(Run(command, () => { _ency.Operations[0].Set(Rpm, "none"); return true; }))!;
        Assert.Equal(status, (string?)reply["status"]);
        if (command == "tool-plan") Assert.StartsWith("Could not read the speed, feed and coolant", (string?)reply["rows"]![0]!["problem"]);
        Assert.Empty(_ency.Writes);
    }

    /** A tool of a machine kit leaves them alone. So nobody reads them, and the reply does not speak of them. */
    [Theory]
    [InlineData("machine-assign")]
    [InlineData("tool-plan")]
    public void AToolOfAMachineKitLeavesTheSpeedsAlone(string command)
    {
        _ency.MachineKit = true;
        _ency.Installed.Add(new(7, "End mill 12 of the kit") { Cutter = new("guid-7", "End mill", 12, 30) });
        _change = _change with { ToolId = "7", Identity = "guid-7", Source = "machineMagazine" };
        _ency.Operations[0].Set(Rpm, "none");
        string reply = Run(command, () => true);
        Assert.Contains("correctors", _window!.Body);
        Assert.DoesNotContain("speed", _window.Body);
        Assert.Equal(["SetTool"], _ency.Writes);
        Assert.Equal((7, "none"), (_ency.Operations[0].NodeId, _ency.Operations[0].Used[Rpm]));
        Assert.DoesNotContain("speed", reply);
        if (command == "machine-assign") Assert.Equal($"Slot roughing [{FakeEncy.Slot}] → Turret T#7 End mill 12 of the kit", reply);
        else Assert.Equal("applied", (string?)Assert.Single(JsonNode.Parse(reply)!["outcomes"]!.AsArray())!["status"]);
    }

    /** Nothing was overwritten, so there is nothing to set again. */
    [Fact]
    public void APlanThatChangedNothingDoesNotTellHowToSetSpeeds()
    {
        _ency.OnWrite = _ => throw new InvalidOperationException("ENCY reported an error.");
        var reply = JsonNode.Parse(Run("tool-plan", () => true))!;
        Assert.Equal("failed", (string?)Assert.Single(reply["outcomes"]!.AsArray())!["status"]);
        Assert.Null(reply["detail"]);
    }

    [Theory]
    [InlineData("Walter MC326 12")]
    [InlineData("T1 slot")] // a saved assembly that was renamed since is the same tool to ENCY
    public void TheReplySaysWhereElseTheToolWasReplaced(string name)
    {
        ImportBefore();
        _toolName = name;
        string reply = Run("mill-assign", () => true);
        Assert.StartsWith($"Assigned project tool 103 to Slot roughing [{FakeEncy.Slot}].", reply);
        Assert.Contains($"The project already had this tool: ENCY replaced it, with its overhang and holder, also in Side finishing [{FakeEncy.Side}].", reply);
        Assert.Equal((100d, name), (_ency.Tools[^1].Overhang, _ency.Tools[^1].get_ToolCaption()));
    }

    /** With a machine kit ENCY adds the tool of a file to its list, gives it to no operation and tells only its log. */
    [Theory]
    [InlineData("mill-assign")]
    [InlineData("drill-assign")]
    public void AToolFileIsRefusedWhereTheProjectHasAMachineKit(string command)
    {
        _ency.MachineKit = true;
        string refusal = Assert.ThrowsAny<Exception>(() => Run(command, () => true)).GetBaseException().Message;
        Assert.Contains("machine kit", refusal);
        Assert.Contains("install_shelf_in_project", refusal);
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    [Fact]
    public void SpeedsAreShownWithUnitsSourceAndWhatNobodyChecked()
    {
        string body = Window("cutting");
        Assert.Contains($"Tool in the operation: {FakeEncy.OldMill} · T#3 · ID 41", body);
        Assert.Contains("Now: 3000 rpm · 400 mm/min", body);
        Assert.Contains("New: 5000 rpm · 800 mm/min", body);
        Assert.Contains("From: Walter MC326-12 · condition 3 · P steel · Slot milling · the maker's maximum", body);
        Assert.Contains("Not checked for this operation: whether its tool is MC326-12 (it is not named so), material, limits of the machine and the holder",
            body);
    }

    /** The data of one article can be written for an operation that has another tool: nobody checked that, and the person reads it. */
    [Theory]
    [InlineData("Walter MC326-12 WK40TF", "material, limits of the machine and the holder")]
    [InlineData("mc326-12", "material, limits of the machine and the holder")]
    [InlineData("MC326-120", "whether its tool is MC326-12 (it is not named so), material, limits of the machine and the holder")]
    // the article ends where the caption does, or at a space or a bracket, and begins the same way
    [InlineData("(MC326-12) long", "material, limits of the machine and the holder")]
    [InlineData("[MC326-12]", "material, limits of the machine and the holder")]
    [InlineData("MC326-12(WK40TF)", "material, limits of the machine and the holder")]
    [InlineData("MC326-12.5", "whether its tool is MC326-12 (it is not named so), material, limits of the machine and the holder")]
    [InlineData("MC326-12-KH", "whether its tool is MC326-12 (it is not named so), material, limits of the machine and the holder")]
    [InlineData("K-MC326-12", "whether its tool is MC326-12 (it is not named so), material, limits of the machine and the holder")]
    public void TheWindowSaysWhereTheToolIsNotTheArticleOfTheData(string tool, string unchecked_)
    {
        _ency.Tools[0] = new("41", "guid-41", tool, "TST.EndMill", 8, 25, 3) { Speeds = FakeEncy.Speeds(3000, 400, "Tool") };
        Assert.Contains("Not checked for this operation: " + unchecked_, Window("cutting"));
    }

    // ------------------------------------------------------------------ a mill of a machine kit

    private const string CheckSquare = "ENCY calls a mill with a recognized or drawn profile an end mill too: check that a mill of the machine kit is square.";

    /** ENCY's name "End mill" proves no shape of a mill of a machine kit: the question says to look, once for a whole plan. */
    [Theory]
    [InlineData("machine-assign")]
    [InlineData("tool-plan")]
    public void TheQuestionForAMillOfTheMachineKitSaysToCheckThatItIsSquare(string command)
    {
        TakeAKitMill();
        if (command == "tool-plan") _planned = [FakeEncy.Slot, FakeEncy.Side];
        Assert.Equal(2, Window(command).Split(CheckSquare).Length);
        Assert.Contains("проверьте, что у фрезы из кита станка плоский торец без радиуса", Window(command, russian: true));
    }

    /** A tool list gives the exact class, so there is nothing to look at. */
    [Theory]
    [InlineData("machine-assign")]
    [InlineData("tool-plan")]
    public void TheQuestionForAMillOfAToolListAsksNobodyToLook(string command) =>
        Assert.DoesNotContain("square", Window(command));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePreviewSaysItOfAKitMillOnly(bool kit)
    {
        if (kit) TakeAKitMill();
        var request = new ToolPlanRequest(FakeEncy.ProjectPath, "metric", [_change]);
        using var output = new StringWriter();
        _ency.Run(["tool-plan", "7", "preview"], Desk(new StringReader(JsonSerializer.Serialize(request, AuditOutput.Json)), output));
        var preview = JsonNode.Parse(output.ToString())!;
        Assert.Equal("ready", (string?)preview["status"]);
        Assert.Equal(kit ? CheckSquare : null, (string?)preview["kitMillNote"]);
    }

    private void TakeAKitMill()
    {
        _ency.MachineKit = true;
        _ency.Installed.Add(new(7, "End mill 12 of the kit") { Cutter = new("guid-7", "End mill", 12, 30) });
        _change = _change with { ToolId = "7", Identity = "guid-7", Source = "machineMagazine" };
    }

    // ------------------------------------------------------------------ the units of the project

    public static readonly TheoryData<string> WithUnits = new() { "cutting", "machine-assign", "tool-plan" };

    /** What the agent calls the units of the project turns every number of the window, and ENCY would take 800 mm/min for 800 in/min. */
    [Theory, MemberData(nameof(WithUnits))]
    public void UnitsThatAreNotTheOperationsOwnAreRefused(string command)
    {
        _ency.Units = "imperial";
        string refusal = Assert.ThrowsAny<Exception>(() => Run(command, () => true)).GetBaseException().Message;
        Assert.Contains("operationUnits imperial", refusal);
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    [Theory, MemberData(nameof(WithUnits))]
    public void WhereEncyDoesNotTellTheUnitsAreTheAgentsWord(string command)
    {
        Assert.DoesNotContain("the agent says", Window(command));
        _ency.Units = null;
        Assert.Contains("Units: the agent says that the project is in millimetres.", Window(command));
        Assert.Contains("Единицы: по словам агента, проект в миллиметрах.", Window(command, russian: true));
    }

    [Fact]
    public void AnInchProjectIsShownAndWrittenInItsOwnUnitsToo()
    {
        _units = "imperial";
        _ency.Units = null;
        Assert.Contains("Units: the agent says that the project is in inches.", Window("cutting"));
        Assert.Contains("Единицы: по словам агента, проект в дюймах.", Window("cutting", russian: true));
        _ency.Units = "imperial";
        var reply = JsonNode.Parse(Run("cutting", () => true))!;
        Assert.DoesNotContain("the agent says", _window!.Body);
        Assert.Contains("Now: 3000 rpm · 10160 mm/min (400 in/min)", _window.Body);
        Assert.Contains("New: 5000 rpm · 800 mm/min (31.4961 in/min)", _window.Body);
        Assert.Equal("applied", (string?)reply["status"]);
        // 31.49606299 in/min, as far as ENCY's interface carries it
        Assert.Equal(31.49606, (double)_ency.Operations[0].Used["ConditionsSection.Feeds.WorkFeed.Value.ValuePerMinut"]);
        // those are 799.999924 mm/min, which nobody has asked for
        Assert.Equal(800, (double?)reply["actual"]!["feed"]!["value"]);
        Assert.Contains("Speed, feed and coolant now: 5000 rpm · 800 mm/min (31.4961 in/min)", Window("mill-assign"));
    }

    /** 200 m/min on a cutter of 10 mm are 6366.19772 rpm. ENCY's interface makes 6366.198 of them, and those are what was asked for. */
    [Theory]
    [InlineData("metric")]
    [InlineData("imperial")]
    public void ASpeedThatIsNoRoundNumberIsWrittenOnce(string units)
    {
        _units = _ency.Units = units;
        (_rpm, _feed) = ("6366.19772", "1273.239544");
        Assert.Equal("applied", (string?)JsonNode.Parse(Run("cutting", () => true))!["status"]);
        int written = _ency.Writes.Count;
        Assert.Equal("unchanged", (string?)JsonNode.Parse(Run("cutting", () => true))!["status"]);
        Assert.Equal(written, _ency.Writes.Count);
    }

    /** 10 mm are 0.3937008 in for ENCY's interface, and those are more than 10 mm again. */
    [Fact]
    public void ACutterOfAnInchProjectHasTheSizeThePersonKnowsItBy()
    {
        _ency.Units = "imperial";
        _ency.Tools.Add(new("44", "guid-44", "End mill 10 new", "TST.EndMill", 10 / 25.4, 30 / 25.4, 9) { Speeds = FakeEncy.Speeds(4000, 20, "Flood") });
        var plan = new ToolPlanRequest(FakeEncy.ProjectPath, "imperial", [new(FakeEncy.Slot, "44", "guid-44", "slot", 10, 30, NoInsideCorner: true)]);
        using var preview = new StringWriter();
        _ency.Run(["tool-plan", "7", "preview"], Desk(new StringReader(JsonSerializer.Serialize(plan, AuditOutput.Json)), preview));
        var found = JsonNode.Parse(preview.ToString())!;
        Assert.Equal("ready", (string?)found["status"]);
        Assert.Equal((10, 30), ((double)found["rows"]![0]!["after"]!["diameterMm"]!, (double)found["rows"]![0]!["after"]!["reachMm"]!));

        using var server = new ServerLine("", LiveBatchWorker.Proceed);
        using var reply = new StringWriter();
        _ency.Run(["machine-assign", "7", "imperial", "slot", "10", "30", "0", "", FakeEncy.ProjectPath, FakeEncy.Slot, "44", "guid-44"],
            Desk(server, reply, () => true));
        Assert.Contains("New: End mill 10 new · Ø10 mm · working length 30 mm", _window!.Body);
        Assert.Equal("44", _ency.Operations[0].ToolId);
    }

    /** ENCY writes a file for its answer and turns to that operation meanwhile. Every change asks once more after the yes. */
    [Theory]
    [InlineData("cutting", FakeEncy.Slot, 2)]
    [InlineData("machine-assign", FakeEncy.Slot, 2)]
    [InlineData("tool-plan", FakeEncy.Slot, 2)]
    [InlineData("mill-assign", FakeEncy.Slot, 2)]
    [InlineData("drill-assign", FakeEncy.Holes, 2)]
    public void EncyIsAskedForTheUnitsOnceBeforeThePerson(string command, string operation, int times)
    {
        List<string>? before = null;
        Run(command, () => { before = [.. _ency.Exported]; return true; });
        Assert.Equal([operation], before);
        Assert.Equal(Enumerable.Repeat(operation, times), _ency.Exported);
    }

    /**
     * The project's units can be changed while the window is open. What was asked in the old ones is not written then: a feed
     * would be 25.4 times too fast or too slow, and a tool file's numbers are taken as they stand.
     */
    [Theory]
    [InlineData("cutting", "metric", "imperial")]
    [InlineData("cutting", "imperial", "metric")]
    [InlineData("machine-assign", "metric", "imperial")]
    [InlineData("machine-assign", "imperial", "metric")]
    [InlineData("mill-assign", "metric", "imperial")]
    [InlineData("drill-assign", "metric", "imperial")]
    [InlineData("tool-plan", "metric", "imperial")]
    [InlineData("tool-plan", "imperial", "metric")]
    public void UnitsChangedWhileTheWindowWasOpenStopTheWrite(string command, string from, string to)
    {
        WorkIn(from);
        string said = Run(command, () => { _ency.Units = to; return true; });
        Assert.Empty(_ency.Writes);
        var outcome = Assert.Single(JsonNode.Parse(said)!["outcomes"]!.AsArray())!;
        Assert.Equal("stale", (string?)outcome["status"]);
        Assert.Contains($"Use operationUnits {to}.", (string?)outcome["detail"]);
    }

    /** A plan of several operations is stale as a whole, says the first operation why, and skips the rest. */
    [Fact]
    public void APlanStoppedForTheUnitsSaysSoOfEveryOperation()
    {
        _planned = [FakeEncy.Slot, FakeEncy.Side];
        var reply = JsonNode.Parse(Run("tool-plan", () => { _ency.Units = "imperial"; return true; }))!;
        Assert.Empty(_ency.Writes);
        Assert.Equal("stalePreview", (string?)reply["status"]);
        Assert.Equal(["stale", "skipped"], reply["outcomes"]!.AsArray().Select(o => (string?)o!["status"]));
    }

    /** An ENCY that named the units before the window and names none after the yes: nothing is written, and the reply says why. */
    [Theory]
    [InlineData("cutting")]
    [InlineData("machine-assign")]
    [InlineData("mill-assign")]
    [InlineData("drill-assign")]
    [InlineData("tool-plan")]
    public void UnitsThatEncyNamesNoMoreAfterTheYesStopTheWrite(string command)
    {
        string said = Run(command, () => { _ency.Units = null; return true; });
        Assert.Empty(_ency.Writes);
        var outcome = Assert.Single(JsonNode.Parse(said)!["outcomes"]!.AsArray())!;
        Assert.Equal(("stale", "ENCY did not say the units of the project after the answer. Repeat the call."),
            ((string?)outcome["status"], (string?)outcome["detail"]));
    }

    [Theory]
    [InlineData("cutting", "metric")]
    [InlineData("cutting", "imperial")]
    [InlineData("machine-assign", "metric")]
    [InlineData("machine-assign", "imperial")]
    [InlineData("tool-plan", "metric")]
    [InlineData("tool-plan", "imperial")]
    public void WhereTheUnitsStayTheChangeIsWrittenOnce(string command, string units)
    {
        WorkIn(units);
        Run(command, () => true);
        Assert.Equal(FakeEncy.OneWrite(command), _ency.Writes);
    }

    /** The project is in these units, its tool too, and the agent names them. */
    private void WorkIn(string units)
    {
        _units = _ency.Units = units;
        if (units == "imperial")
            _ency.Tools[1] = new("42", "guid-42", FakeEncy.NewMill, "TST.EndMill", 12 / 25.4, 30 / 25.4, 5) { Speeds = FakeEncy.Speeds(200, 200, "Flood") };
    }

    [Theory, MemberData(nameof(Commands))]
    public void ASecondReadingLeavesTheSelectionInEncyAlone(string command)
    {
        ReadAgain(command, _ency.Exported.Clear);
        Assert.Empty(_ency.Exported);
    }

    [Fact]
    public void APackageIsShownWithTheToolsInIt()
    {
        string body = Window("import");
        Assert.Contains("Magazine: ENCY chooses", body);
        Assert.Contains("Inside: 2", body);
        Assert.Contains("  MC326-12", body);
        Assert.Contains("  DC150-06", body);
    }

    [Fact]
    public void WhereWindowsSpeaksRussianSoDoesTheWindow()
    {
        string body = Window("cutting", russian: true);
        Assert.Contains("Проект: " + FakeEncy.ProjectPath, body);
        Assert.Contains("Станет: 5000 об/мин · 800 мм/мин", body);
        Assert.Contains("Не проверено для этой операции: стоит ли в ней MC326-12 (инструмент называется иначе), материал, пределы станка и оснастки",
            body);
        Assert.Equal(("Применить", "Отмена"), (_window!.Apply, _window.Cancel));
        ImportBefore();
        body = Window("mill-assign", russian: true);
        Assert.Contains("Обороты, подача и СОЖ сейчас: 200 об/мин · 200 мм/мин · СОЖ 1 (Flood)", body);
        Assert.Contains("Это значения ENCY по умолчанию: в файле инструмента режимов нет.", body);
        Assert.Contains("В проекте уже есть инструмент с таким именем: Walter MC326 12 · T#8 · ID 103", body);
        Assert.Contains("ENCY может заменить его в этих операциях новым, вместе с вылетом и держателем", body);
    }

    [Fact]
    public void TheRussianWindowNamesTheInchUnitsInRussian()
    {
        _units = "imperial";
        _ency.Units = "imperial";
        string body = Window("cutting", russian: true);
        Assert.Contains("400 дюйм/мин", body);
        Assert.Contains("31,4961 дюйм/мин", body);
        _ency.Units = null;
        Assert.Contains("200 мм/мин или 5 дюйм/мин", Window("mill-assign", russian: true));
    }

    /** A name is data from a file or a site: it must not look like a line of the window. */
    [Fact]
    public void ANameCannotAddLinesToTheWindow()
    {
        _ency.Operations[0].Name = "Slot\r\nNew: 1 rpm\u2028\u202E" + new string('x', 500);
        string body = Window("cutting");
        Assert.DoesNotContain("\nNew: 1 rpm", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", body, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 300), body);
    }

    /** The end of a path is the name of the project or the package, so a long one loses its middle. */
    [Fact]
    public void ALongPathKeepsItsEnds()
    {
        string deep = "C:/parts/" + string.Join('/', Enumerable.Repeat("a folder in a folder", 20));
        var words = new ApprovalWords(false);
        string body = words.Window(deep + "/bracket.stcp", [new(null, "kit.zip", "", "", null, "", words.Package(deep + "/kit.zip", "", null))]).Body;
        Assert.Contains("Project: C:/parts/a folder", body);
        Assert.Contains("/bracket.stcp\r\n".ReplaceLineEndings(), body);
        Assert.Contains("Package: C:/parts/a folder", body);
        Assert.Contains("/kit.zip\r\n".ReplaceLineEndings(), body);
        Assert.All(body.Split('\n'), line => Assert.InRange(line.Length, 0, 250));
    }

    // ------------------------------------------------------------------ after the yes

    [Fact]
    public void TheRepliesOfMadeChangesStayAsTheyWere()
    {
        var cutting = JsonNode.Parse(Run("cutting", () => true))!;
        Assert.Equal("applied", (string?)cutting["status"]);
        Assert.Equal(3000, (double?)cutting["before"]!["speed"]!["value"]);
        Assert.Equal(5000, (double?)cutting["actual"]!["speed"]!["value"]);
        Assert.Equal(800, (double?)cutting["actual"]!["feed"]!["value"]);
        Assert.True((bool?)cutting["readBack"]);
        Assert.StartsWith($"Assigned project tool 103 to Slot roughing [{FakeEncy.Slot}].", Run("mill-assign", () => true));
        Assert.StartsWith($"Slot roughing [{FakeEncy.Slot}] →  T#5 {FakeEncy.NewMill}", Run("machine-assign", () => true));
        string import = Run("import", () => true);
        Assert.StartsWith("ENCY PID 7 | Project: " + FakeEncy.ProjectPath, import);
        Assert.Contains("Installed: 2", import);
        Assert.Contains("Turret T#2 — DC150-06", import);
        Assert.Equal("complete", (string?)JsonNode.Parse(Run("tool-plan", () => true))!["status"]);
    }

    [Theory]
    [InlineData("cutting", "ENCY did not retain the selected cutting conditions.")]
    [InlineData("machine-assign", "Project tool assignment not confirmed.")]
    [InlineData("mill-assign", "ENCY did not confirm the assignment")]
    public void AWriteThatChangedNothingIsReportedAsFailed(string command, string reason)
    {
        _ency.Ignores = true;
        var reply = JsonNode.Parse(Run(command, () => true))!;
        Assert.Equal("failed", (string?)reply["status"]);
        Assert.Contains(reason, (string?)reply["outcomes"]![0]!["detail"]);
        Assert.DoesNotContain("tool list", reply.ToJsonString());
    }

    /** The operation did not take the tool, and ENCY keeps it in the list all the same. */
    [Fact]
    public void AToolThatStaysInTheListIsNamed()
    {
        _ency.Refuses = true;
        var reply = JsonNode.Parse(Run("mill-assign", () => true))!;
        Assert.Equal("failed", (string?)reply["status"]);
        Assert.EndsWith("New in the project's tool list: Walter MC326 12 · T#8 · ID 103.", (string?)reply["outcomes"]![0]!["detail"]);
        _toolName = "Walter MC326 12 long"; // the same cutter, renamed since: ENCY changes the tool that is there
        var again = ReadAgain("mill-assign");
        Assert.Equal("failed", (string?)again["status"]);
        Assert.Equal("Changed in the project's tool list: Walter MC326 12 long · T#8 · ID 103.", (string?)again["detail"]);
    }

    [Fact]
    public void AnErrorAfterTheChangeWasMadeSaysThatItIsThere()
    {
        _ency.OnWrite = _ => { _ency.Operations[0].ToolId = "42"; throw new InvalidOperationException("ENCY reported an error."); };
        var reply = JsonNode.Parse(Run("machine-assign", () => true))!;
        Assert.Equal("appliedWithWarning", (string?)reply["status"]);
        Assert.StartsWith("ENCY reported an error.", (string?)reply["outcomes"]![0]!["detail"]);
    }

    [Fact]
    public void AnImportThatEndsWithAnErrorNamesTheToolsThatAreThere()
    {
        _ency.OnWrite = _ => { _ency.Installed.Add(new(7, "MC326-12")); throw new InvalidOperationException("Time is out."); };
        var reply = JsonNode.Parse(Run("import", () => true))!;
        Assert.Equal("appliedWithWarning", (string?)reply["status"]);
        Assert.Equal("Time is out. New in the magazines: Turret T#7 — MC326-12", (string?)reply["outcomes"]![0]!["detail"]);
    }

    // ------------------------------------------------------------------ when ENCY still has the call

    private const string Waits = "It is not there now; ENCY may still be doing it.";

    private JsonNode Outcome(string command) => Assert.Single(JsonNode.Parse(Run(command, () => true))!["outcomes"]!.AsArray())!;

    /** Someone has started something long in ENCY, so the call got no answer in time. It is not withdrawn: ENCY comes to it later. */
    [Theory, MemberData(nameof(Commands))]
    public void AWriteThatStillWaitsInEncyIsNotCalledFailed(string command)
    {
        _ency.OnWrite = _ => _ency.Occupied = true;
        var outcome = Outcome(command);
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        // ENCY ends its own words without a full stop
        Assert.Contains(command == "cutting" ? "(Error reading answer : Timeout). The" : "Error reading answer : Timeout. ", (string?)outcome["detail"]);
        Assert.EndsWith(Waits, (string?)outcome["detail"]);
    }

    [Theory]
    [InlineData("import", "appliedWithWarning")]
    [InlineData("machine-assign", "appliedWithWarning")]
    [InlineData("mill-assign", "appliedWithWarning")]
    [InlineData("tool-plan", "appliedWithWarning")]
    [InlineData("cutting", "failed")] // what it set was set back
    public void OnceEncyHasFinishedTheReadingCounts(string command, string status)
    {
        int asked = 0;
        _ency.OnWrite = _ => _ency.Occupied = true;
        _ency.OnAsked = () => { if (++asked == 3) _ency.CatchUp(); };
        Assert.Equal(status, (string?)Outcome(command)["status"]);
        Assert.True(asked > 3); // one more question: a call can be on its way
    }

    [Theory, MemberData(nameof(Commands))]
    public void AnEncyThatCannotBeAskedLeavesItOpen(string command)
    {
        _ency.CannotTellWhetherItIsBusy = true;
        _ency.OnWrite = _ => throw new InvalidOperationException("Time is out.");
        var outcome = Outcome(command);
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        Assert.EndsWith(Waits, (string?)outcome["detail"]);
        _ency.CannotTellWhetherItIsBusy = false;
        Assert.Equal("failed", (string?)Outcome(command)["status"]);
    }

    // ------------------------------------------------------------------ when the call ends or ENCY is late

    /** The server hangs up between the yes and the write: the person asked for nothing any more. */
    [Theory, MemberData(nameof(Commands))]
    public void ACallThatEndsAfterTheYesWritesNothing(string command)
    {
        var (args, input) = Command(command);
        using var output = new StringWriter();
        using var server = new ServerLine(input, LiveBatchWorker.Proceed);
        _ency.Run(args, Desk(server, output, () => {
            _ency.OnRead = server.WaitUntilHeard; // while the project is read once more before the write
            server.HangUp();
            return true;
        }));
        Assert.Empty(_ency.Writes);
        var outcome = JsonNode.Parse(output.ToString())!["outcomes"]![0]!;
        Assert.Equal("notApplied", (string?)outcome["status"]);
        Assert.Equal("The call ended before this was written.", (string?)outcome["detail"]);
    }

    [Fact]
    public void ACallThatEndsStopsTheNextChangeOfAPlan()
    {
        string input = JsonSerializer.Serialize(Confirmed(FakeEncy.Slot, FakeEncy.Side), AuditOutput.Json);
        using var output = new StringWriter();
        using var server = new ServerLine(input, LiveBatchWorker.Proceed);
        _ency.OnWrite = _ => { server.HangUp(); server.WaitUntilHeard(); };
        _ency.Run(["tool-plan", "7", "apply"], Desk(server, output, () => true));
        Assert.Single(_ency.Writes);
        var reply = JsonNode.Parse(output.ToString())!;
        Assert.Equal("partial", (string?)reply["status"]);
        Assert.Equal(["applied", "notApplied"], reply["outcomes"]!.AsArray().Select(o => (string)o!["status"]!));
    }

    /**
     * The worker makes its change; all that is left of it is the line that says it began. A second reading has to tell the rest.
     * A worker that is stopped does not come back from the call named in stopAt.
     */
    private JsonNode ReadAgain(string command, Action? meanwhile = null, string? stopAt = null)
    {
        var (args, input) = Command(command);
        using var progress = new StringWriter();
        using var stopped = new ManualResetEventSlim();
        if (stopAt != null) _ency.OnWrite = call => { if (call == stopAt) { stopped.Set(); Thread.Sleep(Timeout.Infinite); } };
        var worker = new Thread(() => {
            using var server = new ServerLine(input, LiveBatchWorker.Proceed);
            _ency.Run(args, Desk(server, TextWriter.Null, () => true, progress: progress));
        }) { IsBackground = true };
        worker.Start();
        if (stopAt == null) worker.Join(); else Assert.True(stopped.Wait(TimeSpan.FromSeconds(20)));
        _ency.OnWrite = null;
        string started = progress.ToString().Split('\n').Single(l => l.Contains("\"starting\""))[ApprovedWrites.Checkpoint.Length..].Trim();
        int written = _ency.Writes.Count;
        meanwhile?.Invoke();
        using var output = new StringWriter();
        _ency.Run(["read-again", "7", args[0], .. args[2..]], Desk(new StringReader($"{input}\n[{started}]\n"), output));
        Assert.Equal(written, _ency.Writes.Count);
        return Assert.Single(JsonNode.Parse(output.ToString())!.AsArray())!;
    }

    [Theory, MemberData(nameof(Commands))]
    public void ASecondReadingFindsAChangeThatWasMade(string command)
    {
        // the person goes on working meanwhile: another operation is selected
        var outcome = ReadAgain(command, () => _ency.Selected = command == "drill-assign" ? FakeEncy.Slot : FakeEncy.Holes);
        if (command != "cutting") Assert.Equal("applied", (string?)outcome["status"]); // speeds in an operation are no proof that it works with them
        if (command == "import") Assert.Equal("New in the magazines: Turret T#1 — MC326-12; Turret T#2 — DC150-06", (string?)outcome["detail"]);
        else Assert.Equal(command == "drill-assign" ? "Bolt holes" : "Slot roughing", (string?)outcome["operation"]);
        Assert.Null(outcome["before"]);
    }

    /** There is little time for it, so the operations that nobody had come to are left alone. */
    [Fact]
    public void ASecondReadingReadsOnlyWhatHadBegun()
    {
        string plan = JsonSerializer.Serialize(Confirmed(FakeEncy.Slot, FakeEncy.Side), AuditOutput.Json);
        _ency.Operations.RemoveAll(o => o.GetId() == FakeEncy.Side);
        _ency.Operations[0].ToolId = "42";
        string begun = JsonSerializer.Serialize(new[] { new ChangeOutcome(FakeEncy.Slot, "starting") { Before = "old" } }, AuditOutput.Json);
        int readings = 0;
        _ency.OnRead = () => readings++;
        using var output = new StringWriter();
        _ency.Run(["read-again", "7", "tool-plan", "apply"], Desk(new StringReader($"{plan}\n{begun}\n"), output));
        Assert.Equal("applied", (string?)JsonNode.Parse(output.ToString())![0]!["status"]);
        Assert.Equal(2, readings); // the project, and the one operation
    }

    [Theory, MemberData(nameof(Commands))]
    public void ASecondReadingFindsThatNothingWasMade(string command)
    {
        _ency.Ignores = true;
        Assert.Equal("notApplied", (string?)ReadAgain(command)["status"]);
    }

    /** The worker was stopped, and what it had asked for still waits in ENCY. */
    [Theory, MemberData(nameof(Commands))]
    public void ASecondReadingDoesNotCallAWaitingWriteUnmade(string command)
    {
        _ency.OnWrite = _ => _ency.Occupied = true;
        var outcome = ReadAgain(command);
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        Assert.EndsWith(Waits, (string?)outcome["detail"]);
        Assert.Equal("stateUnknown", (string?)ReadAgain(command, () => _ency.CannotTellWhetherItIsBusy = true)["status"]);
    }

    [Theory]
    [InlineData("import", "applied")]
    [InlineData("machine-assign", "applied")]
    [InlineData("mill-assign", "applied")]
    [InlineData("tool-plan", "applied")]
    [InlineData("cutting", "notApplied")] // what it set was set back
    public void ASecondReadingWaitsUntilEncyHasFinished(string command, string status)
    {
        _ency.OnWrite = _ => _ency.Occupied = true;
        Assert.Equal(status, (string?)ReadAgain(command, () => _ency.OnAsked = _ency.CatchUp)["status"]);
    }

    /** What a change overwrites in an operation. A machine kit and a package leave the speeds alone. */
    public static readonly TheoryData<string> Overwriting = new() { "cutting", "machine-assign", "mill-assign", "drill-assign", "tool-plan" };

    private static string OldSpeeds(string command) => command switch
    {
        "cutting" => "The operation's speed and feed were 3000 rpm · 400 mm/min.",
        "drill-assign" => "The operation's speed, feed and coolant were 1500 rpm · 150 mm/min · coolant 1 (Flood).",
        _ => "The operation's speed, feed and coolant were 3000 rpm · 400 mm/min · coolant 3 (Tool)."
    };

    /** Once ENCY has overwritten them nobody can read them there, so they are named as long as nobody knows that they are still there. */
    [Theory, MemberData(nameof(Overwriting))]
    public void TheOldSpeedsAreNamedWhereTheOutcomeIsOpen(string command)
    {
        _ency.OnWrite = _ => _ency.Occupied = true;
        Assert.Contains(OldSpeeds(command), (string?)ReadAgain(command)["detail"]);
        _ency.Occupied = false;
        _ency.OnWrite = _ => _ency.Occupied = true;
        Assert.Contains(OldSpeeds(command), (string?)Outcome(command)["detail"]);
        _ency.Occupied = false;
        _ency.OnWrite = _ => { _ency.ActivePath = Path.GetFullPath("/parts/other.stcp"); throw new InvalidOperationException("Time is out."); };
        var outcome = Outcome(command); // another project is open, and nothing can be read in this one
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        Assert.StartsWith(command == "cutting" ? "Check the operation" : "Time is out. The", (string?)outcome["detail"]);
        Assert.EndsWith(OldSpeeds(command), (string?)outcome["detail"]);
    }

    [Theory]
    [InlineData("machine-assign")]
    [InlineData("tool-plan")]
    public void AnInstalledToolFoundInTheOperationAfterAStopComesWithBothSpeeds(string command)
    {
        const string now = " They are now 200 rpm · 200 mm/min · coolant 1 (Flood).";
        Assert.Equal(OldSpeeds(command) + now, (string?)ReadAgain(command)["detail"]);
        _ency.Operations[0].ToolId = "41";
        _ency.Operations[0].Set(Rpm, 5000d);
        _ency.OnWrite = _ => { _ency.OnWrite = null; _ency.Operations[0].ToolId = "42"; throw new InvalidOperationException("ENCY reported an error."); };
        Assert.Equal("ENCY reported an error. The operation's speed, feed and coolant were 5000 rpm · 200 mm/min · coolant 1 (Flood). "
            + "They are now 5000 rpm · 200 mm/min · coolant 1 (Flood).", (string?)Outcome(command)["detail"]);
    }

    /** The tool is in the operation. That its speeds cannot be read is no reason to call that failed. */
    [Fact]
    public void SpeedsThatCannotBeReadAfterAnAssignmentAreSaidToBeSo()
    {
        _ency.Tools[1].Speeds[Rpm] = "none";
        Assert.Contains("T#5 End mill 12 new. " + OldSpeeds("machine-assign") + " What they are now could not be read. apply_operation_cutting", Run("machine-assign", () => true));
        _ency.Operations[0].ToolId = "41";
        _ency.Operations[0].Set(Rpm, 3000d);
        var outcome = Outcome("tool-plan");
        Assert.Equal("applied", (string?)outcome["status"]);
        Assert.EndsWith("What they are now could not be read.", (string?)outcome["detail"]);
        // the tool stands there already, so nothing is overwritten
        Assert.Equal("unchanged", (string?)Outcome("tool-plan")["status"]);
    }

    /** The second worker may wait for ENCY first. What is left has to be enough for reading the project. */
    [Fact]
    public void TheSecondReadingHasTimeLeftAfterWaitingForEncy() => Assert.True(_limits.ReadAgain - _limits.Rest >= TimeSpan.FromSeconds(20));

    /** ENCY can have a long line: what is there already can still be changed by the next call in it. */
    [Fact]
    public void WhatIsThereCountsOnlyWhenEncyHasFinished()
    {
        var outcome = ReadAgain("machine-assign", () => _ency.CannotTellWhetherItIsBusy = true);
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        Assert.EndsWith("It is there now, but ENCY may still be working on it.", (string?)outcome["detail"]);
    }

    /** The cutter has been in the project since an earlier import, as ENCY has made it then. */
    private void ImportBeforeAndLeaveIt()
    {
        ImportBefore();
        _ency.Tools[^1].Overhang = 100;
    }

    /** The usual retry of an agent. The tool keeps its id, so only what the person had set in it by hand can tell. */
    [Theory]
    [InlineData("overhang")]
    [InlineData("corner radius")]
    [InlineData("corrector")]
    public void TheSameToolOnceMoreIsKnownByWhatItChanged(string what)
    {
        ImportBeforeAndLeaveIt();
        if (what == "overhang") _ency.Tools[^1].Overhang = 62;
        if (what == "corner radius") _ency.Tools[^1].CornerRadius = 0.8;
        if (what == "corrector") _ency.Tools[^1].LengthCorrector = 31;
        var outcome = ReadAgain("mill-assign");
        Assert.Equal("applied", (string?)outcome["status"]);
        Assert.StartsWith("The operation's speed, feed and coolant were 200 rpm · 200 mm/min · coolant 1 (Flood). "
            + "They are now 200 rpm · 200 mm/min · coolant 1 (Flood), which ENCY keeps with this tool.", (string?)outcome["detail"]);
        Assert.Contains($"also in Side finishing [{FakeEncy.Side}]", (string?)outcome["detail"]);
    }

    /**
     * The project had this tool before, and it shows no difference: ENCY has replaced it by its like, or has not done anything. Other speeds
     * are no sign either. The import brings back those of the tool, and the person can have changed them in the same moments.
     */
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void WhetherAToolWasReplacedByItsLikeIsLeftOpen(bool made, bool otherSpeeds)
    {
        void IsOpen(JsonNode outcome, string? error)
        {
            Assert.Equal("stateUnknown", (string?)outcome["status"]);
            Assert.Equal((error == null ? "" : error + " ") + $"The operation's speed, feed and coolant were {(made && otherSpeeds ? 5000 : 200)} rpm · 200 mm/min · coolant 1 (Flood). "
                + "The project had a tool of this name before, and nothing that can be read in it shows whether ENCY has replaced it.", (string?)outcome["detail"]);
        }
        void Before() => _ency.Operations[0].Set(Rpm, made && otherSpeeds ? 5000d : 200d);
        void Meanwhile() { if (!made && otherSpeeds) _ency.Operations[0].Set(Rpm, 5000d); }

        ImportBeforeAndLeaveIt();
        Before();
        _ency.Ignores = !made;
        IsOpen(ReadAgain("mill-assign", Meanwhile), null);
        Before();
        _ency.OnWrite = _ => {
            if (made) _ency.Operations[0].Set(Rpm, 200d);
            Meanwhile();
            throw new InvalidOperationException("Time is out.");
        };
        IsOpen(Outcome("mill-assign"), "Time is out.");
    }

    /** The operation cannot take the tool, and another one uses it. ENCY may have replaced it there. */
    [Fact]
    public void AToolThatStandsElsewhereIsNotCalledUntouched()
    {
        ImportBeforeAndLeaveIt();
        _ency.Operations[0].ToolId = "41";
        _ency.Refuses = true;
        Assert.Equal("stateUnknown", (string?)ReadAgain("mill-assign")["status"]);
        _ency.Tools[^1].CornerRadius = 0.8;
        var outcome = ReadAgain("mill-assign");
        Assert.Equal("failed", (string?)outcome["status"]);
        Assert.Equal("Changed in the project's tool list: Walter MC326 12 · T#8 · ID 103.", (string?)outcome["detail"]);
    }

    /** ENCY gives a tool that it replaces the name from the file, so one that still has its old name was left alone. */
    [Fact]
    public void AnImportThatChangedNothingIsNotTakenForMade()
    {
        ImportBeforeAndLeaveIt();
        _toolName = "Walter MC326 12 long";
        _ency.OnWrite = _ => throw new InvalidOperationException("Time is out.");
        Assert.Equal("failed", (string?)Outcome("mill-assign")["status"]);
        _ency.OnWrite = null;
        _ency.Ignores = true;
        Assert.Equal("notApplied", (string?)ReadAgain("mill-assign")["status"]);
    }

    /** ENCY takes the speeds over in a call of their own, after they were set. Until then the operation works with the old ones. */
    [Theory]
    [InlineData("LoadFromXmlProp", "may not have taken them over. Repeat the request")]
    [InlineData("SetInteger", "")]
    public void SpeedsThatOnlyStandThereAreNotCalledApplied(string stopAt, string why)
    {
        var outcome = ReadAgain("cutting", stopAt: stopAt);
        Assert.Equal(3000d, _ency.Operations[0].Used["ConditionsSection.Spindle.Speed.RPM"]);
        Assert.Equal(why == "" ? "notApplied" : "stateUnknown", (string?)outcome["status"]);
        Assert.Contains(why, (string?)outcome["detail"] ?? "");
    }

    /** ENCY refuses to take them over, and to have the old ones back. One that tells no units does not put its own there either. */
    [Fact]
    public void SpeedsThatCouldNotBeSetBackAreLeftOpen()
    {
        _ency.Units = null;
        bool refuses = false;
        _ency.OnWrite = call => { if (refuses |= call == "LoadFromXmlProp") throw new InvalidOperationException("ENCY reported an error."); };
        var outcome = Outcome("cutting");
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        Assert.StartsWith("Check the operation: restoring its original values failed.", (string?)outcome["detail"]);
        Assert.Contains("The operation's speed and feed were 3000 rpm", (string?)outcome["detail"]);
        Assert.EndsWith("may not have taken them over. Repeat the request: it asks again if ENCY has not.", (string?)outcome["detail"]);
    }

    /** The speeds that stand in the operation's properties since a change that was cut short. ENCY has not taken them over. */
    [Theory]
    [InlineData(5000, 800)] // those of the request
    [InlineData(4000, 500)]
    public void SpeedsThatEncyDoesNotWorkWithAreNotTakenForItsOwn(double rpm, double feed)
    {
        _ency.Operations[0].Values[Rpm] = rpm;
        _ency.Operations[0].Values["ConditionsSection.Feeds.WorkFeed.Value.ValuePerMinut"] = feed;
        var reply = JsonNode.Parse(Run("cutting", () => true))!;
        Assert.Equal("applied", (string?)reply["status"]);
        Assert.Contains("Now: 3000 rpm · 400 mm/min", _window!.Body);
        Assert.Equal(5000d, _ency.Operations[0].Used[Rpm]);
    }

    [Fact]
    public void AnEncyThatDoesNotTellWhatItWorksWithIsNotAnsweredFor()
    {
        _ency.Operations[0].Set(Rpm, 5000d);
        _ency.Operations[0].Set("ConditionsSection.Feeds.WorkFeed.Value.ValuePerMinut", 800d);
        var reply = JsonNode.Parse(Run("cutting", () => true))!;
        Assert.Equal(("unchanged", "The project already has it. Nothing was written."), ((string?)reply["status"], (string?)reply["detail"]));
        _ency.Units = null;
        reply = JsonNode.Parse(Run("cutting", () => true))!;
        Assert.Equal("unchanged", (string?)reply["status"]);
        Assert.Contains("did not tell whether it works with them", (string?)reply["detail"]);
        Assert.Null(_window);
        Assert.Empty(_ency.Writes);
    }

    [Theory]
    [InlineData("machine-assign")]
    [InlineData("mill-assign")]
    [InlineData("tool-plan")]
    [InlineData("cutting")]
    public void WhatIsNeitherOldNorRequestedStaysUnknown(string command)
    {
        var outcome = ReadAgain(command, () => {
            _ency.Operations[0].ToolId = "43";
            _ency.Operations[0].Values["ConditionsSection.Spindle.Speed.RPM"] = 1234d;
        });
        Assert.Equal("stateUnknown", (string?)outcome["status"]);
        Assert.Contains("neither", (string?)outcome["detail"]);
    }

    [Theory, MemberData(nameof(Commands))]
    public void AnotherProjectSaysNothingAboutTheWrite(string command) =>
        Assert.Matches("project (has )?changed", Assert.ThrowsAny<Exception>(() =>
            ReadAgain(command, () => _ency.ActivePath = Path.GetFullPath("/parts/other.stcp"))).Message);
}
