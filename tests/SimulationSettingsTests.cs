using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using ToolsMcp;
using Xunit;

/** ENCY saves a simulation parameter the moment it is set. A simulation needs its own values, so the person's have to come back whatever happens. */
[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class SimulationSettingsTests : IDisposable
{
    private const string Ency = "ENCY NB 3", Another = "ENCY 3", Mode = "TOOLS_MCP_TEST_SIMULATION", Folder = "TOOLS_MCP_TEST_FOLDER";
    private const string Holder = "CheckHolderCollisions", Machine = "CheckMachineCollisions", Errors = "BreakOnErrors",
        EndOfOperation = "BreakOnEndOfOperation", StopCommand = "BreakOnStopCommand";
    private const string Calculation = "CalculateAllOperationsToolpath", Simulation = "FastSimulateAllOperations";

    private readonly string _folder = Directory.CreateTempSubdirectory("tools-mcp-settings").FullName, _notes = SimulatorSettings.Notes;
    private readonly Func<ProcessStartInfo> _program = LocalEncyTools.Program;
    private readonly LiveBatchWorker.Limits _limits = LiveBatchWorker.Limits.Usual;
    private readonly FakeCopies _copies;

    public SimulationSettingsTests()
    {
        SimulatorSettings.Notes = Notes(_folder);
        _copies = Copies(_folder);
        _copies.Saved = Own();
    }

    public void Dispose()
    {
        _copies.Dispose();
        SimulatorSettings.Notes = _notes;
        LocalEncyTools.Program = _program;
        LiveBatchWorker.Limits.Usual = _limits;
        Directory.Delete(_folder, recursive: true);
    }

    private static Dictionary<string, bool> Values(bool holder, bool machine, bool errors, bool endOfOperation, bool stopCommand) =>
        new() { [Holder] = holder, [Machine] = machine, [Errors] = errors, [EndOfOperation] = endOfOperation, [StopCommand] = stopCommand };
    private static Dictionary<string, bool> Own() => Values(false, false, true, true, false);
    private static Dictionary<string, bool> ForTheRun() => Values(true, true, false, false, false);

    private static FakeCopies Copies(string folder) => new(new FakeEncy(), Path.Combine(folder, "ency.json"));
    private static string Notes(string folder) => Path.Combine(folder, "ToolsMcp", "simulator-settings.json");
    private static string Installation(string folder, string ency = Ency) => Directory.CreateDirectory(Path.Combine(folder, ency, "Bin64")).FullName;

    /** A clock that stands still gives each step the whole time, so that a slow computer cannot be late at the wrong one. */
    private static SimulationLimits Limits(double work = 20, Stopwatch? clock = null, double answer = 20, double close = 20) =>
        new(clock ?? new Stopwatch(), TimeSpan.FromSeconds(work), TimeSpan.FromSeconds(answer), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(close));

    private static int Simulate(string folder, FakeCopies copies, TextWriter output, SimulationLimits limits, FakeEncy? own = null)
    {
        string saved = Path.Combine(folder, "bracket.stcp");
        File.WriteAllText(saved, "a saved project");
        var ency = own ?? new FakeEncy();
        string request = JsonSerializer.Serialize(new SimulationRequest(FakeEncy.ProjectPath, "metric", null, saved), AuditOutput.Json);
        return EncyIpc.AssemblySimulation(copies.Helper, ency.App, ency.Project("assembly-simulation"), AssemblyLoadContext.Default, FakeEncy.ProjectPath,
            Installation(folder), new WorkerDesk(new StringReader(request), output, TextWriter.Null, new ApprovalWords(false), (_, _, _) => false), limits);
    }

    private JsonNode Simulate(SimulationLimits? limits = null, FakeEncy? own = null)
    {
        using var output = new StringWriter();
        var run = Task.Run(() => Simulate(_folder, _copies, output, limits ?? Limits(), own));
        if (Task.WaitAny([run], TimeSpan.FromSeconds(60)) < 0)
        {
            _copies.Stop();
            Assert.Fail("The simulation did not come to an end by itself.");
        }
        run.GetAwaiter().GetResult();
        return JsonNode.Parse(output.ToString())!;
    }

    /** The copy never comes back from this call; only its end ends the waiting. */
    private void HangsIn(string stuck) => _copies.OnCall = (call, copy) => { if (call == stuck) copy.Process.WaitForExit(); };

    /** What a run leaves that was stopped in the middle of the simulation. */
    private void StoppedRun(Action? whileItRan = null, string ency = Ency)
    {
        using var settings = new SimulatorSettings(Installation(_folder, ency));
        using var copies = Copies(_folder);
        var simulator = copies.Helper.Object("RunNewConsoleApp", "").Object("GetActiveProject").Object("get_Simulator");
        settings.Keep(simulator);
        settings.Set(simulator);
        whileItRan?.Invoke();
    }

    /** As if the run that left the note had been on that day. */
    private static void NoteIsFrom(string day)
    {
        var notes = JsonNode.Parse(File.ReadAllText(SimulatorSettings.Notes))!;
        notes[0]!["on"] = day;
        File.WriteAllText(SimulatorSettings.Notes, notes.ToJsonString());
    }

    [Fact]
    public void TheSettingsComeBackAfterASimulation()
    {
        var seen = new Dictionary<string, Dictionary<string, bool>>();
        _copies.OnCall = (call, _) => { if (call is Calculation or Simulation) seen[call] = _copies.Saved; };
        var result = Simulate();
        Assert.Equal("noErrorsReportedCollisionsUnchecked", (string?)result["assessment"]);
        Assert.Equal("unavailable", (string?)result["collisionEvents"]!["status"]);
        Assert.Null(result["collisionEvents"]!["collisionCount"]);
        var evidence = result["reportedOperations"]![0]!["evidence"]!;
        Assert.False((bool)evidence["collisionsChecked"]!);
        Assert.Null(evidence["startMinutes"]);
        Assert.Equal(Own(), seen[Calculation]); // the longer half needs none of them
        Assert.Equal(ForTheRun(), seen[Simulation]);
        Assert.Equal(Own(), _copies.Saved);
        Assert.True(Assert.Single(_copies.Started).Closed);
        Assert.Null(SimulatorSettings.LeftBehind());
    }

    [Fact]
    public void ALateCalculationHasChangedNothing()
    {
        HangsIn(Calculation);
        var late = Assert.Throws<TimeoutException>(() => Simulate(Limits(work: 1)));
        Assert.StartsWith("Calculating and simulating the copy takes longer", late.Message);
        Assert.Equal(Own(), _copies.Saved);
        Assert.True(Assert.Single(_copies.Started).Process.HasExited);
        Assert.Null(SimulatorSettings.LeftBehind());
    }

    /** ENCY takes no call while it simulates, not even one that would put a setting back. */
    [Fact]
    public void ALateSimulationIsStoppedAndAFreshCopyPutsTheSettingsBack()
    {
        HangsIn(Simulation);
        Assert.Throws<TimeoutException>(() => Simulate(Limits(work: 1)));
        Assert.Equal(Own(), _copies.Saved);
        Assert.Equal(2, _copies.Started.Count);
        Assert.False(_copies.Started[0].Closed);
        Assert.True(_copies.Started[0].Process.HasExited);
        Assert.True(_copies.Started[1].Closed);
        Assert.Null(SimulatorSettings.LeftBehind());
    }

    [Fact]
    public void CalculationAndSimulationShareOneDeadline()
    {
        _copies.OnCall = (call, _) => { if (call is Calculation or Simulation) Thread.Sleep(1200); };
        Assert.Throws<TimeoutException>(() => Simulate(Limits(work: 2, clock: Stopwatch.StartNew())));
        Assert.Equal(Own(), _copies.Saved);
    }

    [Theory]
    [InlineData(Simulation)]
    [InlineData("SetMainWorkMode")]
    [InlineData("set_" + Machine)]
    public void AnErrorInTheMiddleDoesNotKeepTheSettings(string failing)
    {
        bool failed = false;
        _copies.OnCall = (call, _) => {
            if (call != failing || failed) return;
            failed = true;
            throw new InvalidOperationException("ENCY has reported an error.");
        };
        Assert.Contains("ENCY has reported an error.", Assert.ThrowsAny<Exception>(() => Simulate()).GetBaseException().Message);
        Assert.Equal(Own(), _copies.Saved);
        Assert.Single(_copies.Started);
    }

    [Fact]
    public void ACopyThatDiesIsReplacedToPutTheSettingsBack()
    {
        _copies.OnCall = (call, copy) => {
            if (call != Simulation) return;
            copy.Process.Kill();
            copy.Process.WaitForExit();
        };
        Assert.ThrowsAny<Exception>(() => Simulate());
        Assert.Equal(Own(), _copies.Saved);
        Assert.Equal(2, _copies.Started.Count);
    }

    /** The settings are the last thing between the result and the person: a copy that will not take them does not cost the result. */
    [Fact]
    public void TheResultIsThereEvenWhenTheSettingsAreNot()
    {
        _copies.OnCall = (call, copy) => {
            if (call == Simulation) _copies.NoMoreCopies = true;
            else if (_copies.NoMoreCopies && call == "set_" + Holder) copy.Process.WaitForExit();
        };
        Assert.Equal("complete", (string?)Simulate(Limits(answer: 1))["status"]);
        Assert.NotNull(SimulatorSettings.LeftBehind());
    }

    /** Nor does a copy that will not close. Nobody else would end it. */
    [Fact]
    public void ACopyThatDoesNotCloseIsStopped()
    {
        HangsIn("Close");
        Assert.Equal("complete", (string?)Simulate(Limits(close: 1))["status"]);
        Assert.True(Assert.Single(_copies.Started).Process.HasExited);
        Assert.Equal(Own(), _copies.Saved);
    }

    /** Nobody but the simulation knows of a copy that does not tell its process. The person's own ENCY is no copy. */
    [Theory]
    [InlineData(false, "ENCY has reported an error.")]
    [InlineData(true, "ENCY did not start a copy of its own.")]
    public void ACopyThatDoesNotTellItsProcessIsClosed(bool own, string error)
    {
        var ency = new FakeEncy();
        if (own) _copies.ProcessId = ency.Pid;
        else _copies.OnCall = (call, _) => { if (call == "get_ProcessId") throw new InvalidOperationException("ENCY has reported an error."); };
        Assert.Contains(error, Assert.ThrowsAny<Exception>(() => Simulate(own: ency)).GetBaseException().Message);
        Assert.Equal(!own, Assert.Single(_copies.Started).Closed);
    }

    [Fact]
    public void WhatCannotBePutBackIsNamed()
    {
        _copies.OnCall = (call, copy) => {
            if (call != Simulation) return;
            _copies.NoMoreCopies = true;
            copy.Process.WaitForExit();
        };
        Assert.Throws<TimeoutException>(() => Simulate(Limits(work: 1)));
        string left = "A simulation on 2026-12-01 ended before it could put the simulation parameters of ENCY NB 3 back. The person had: " +
            "holder collision detection off, machine collision detection off, stop at error/collision/gouge on, stop at end of operation on. " +
            "The next simulation in that ENCY puts them back and names them, even if the person has set them anew by then.";
        Assert.Contains($"A simulation on {DateTime.Now:yyyy-MM-dd} ended", SimulatorSettings.LeftBehind());
        NoteIsFrom("2026-12-01");
        Assert.Equal(left, SimulatorSettings.LeftBehind());
        Assert.Equal(left, SimulatorSettings.LeftBehind()); // until it is put right
    }

    /** Even when the next one gets nowhere itself. */
    [Theory]
    [InlineData(null)]
    [InlineData(Calculation)]
    public void TheNextSimulationPutsBackWhatAStoppedOneLeft(string? stuck)
    {
        StoppedRun();
        Assert.Equal(ForTheRun(), _copies.Saved);
        Assert.NotNull(SimulatorSettings.LeftBehind());
        NoteIsFrom("2026-12-01");
        if (stuck == null) Simulate();
        else
        {
            HangsIn(stuck);
            Assert.Throws<TimeoutException>(() => Simulate(Limits(work: 1)));
        }
        Assert.Equal(Own(), _copies.Saved);
        Assert.Equal("A simulation on 2026-12-01 was stopped and left simulation parameters of ENCY NB 3 changed. They are back now as the person had them then: " +
            "holder collision detection off, machine collision detection off, stop at error/collision/gouge on, stop at end of operation on. " +
            "If the person has set them anew since, they have to do it again.", SimulatorSettings.LeftBehind());
        Assert.Null(SimulatorSettings.LeftBehind()); // said once
    }

    /** A value the person has chosen since looks like the one the stopped run has left, so it goes too. Then at least the reply names it. */
    [Fact]
    public void OnlyWhatAnOldNoteReallyPutsBackIsNamed()
    {
        StoppedRun();
        _copies.Saved = Values(true, false, false, true, true);
        Simulate();
        Assert.Equal(Values(false, false, true, true, true), _copies.Saved);
        Assert.Contains("had them then: holder collision detection off, stop at error/collision/gouge on. If", SimulatorSettings.LeftBehind());

        _copies.Saved = Own();
        StoppedRun();
        _copies.Saved = Own(); // the person has put it all right
        Simulate();
        Assert.Equal(Own(), _copies.Saved);
        Assert.Null(SimulatorSettings.LeftBehind());
    }

    [Fact]
    public void TheNoteOfAnEncyThatIsNoLongerInstalledIsDropped()
    {
        StoppedRun(ency: Another);
        Assert.NotNull(SimulatorSettings.LeftBehind());
        Directory.Delete(Path.Combine(_folder, Another), recursive: true);
        Assert.Null(SimulatorSettings.LeftBehind());
        _copies.Saved = Own();
        Simulate();
        Assert.DoesNotContain(Another, File.ReadAllText(SimulatorSettings.Notes));
    }

    [Fact]
    public void TwoSimulationsDoNotTakeEachOthersSettings()
    {
        StoppedRun(() => {
            Assert.Contains("Another simulation is running", Assert.ThrowsAny<Exception>(() => Simulate()).Message);
            Assert.Empty(_copies.Started);
            Assert.Null(SimulatorSettings.LeftBehind()); // the one that is running puts them back itself
            // two installations of one ENCY can share their settings, so another one waits too
            Assert.Throws<InvalidOperationException>(() => new SimulatorSettings(Installation(_folder, Another)));
        });
        Simulate();
        Assert.Equal(Own(), _copies.Saved);
    }

    [Fact]
    public void WhatWasLeftInAnotherInstallationIsStillNamed()
    {
        StoppedRun(ency: Another);
        _copies.Saved = Own(); // this installation has settings of its own, which that run did not touch
        Simulate();
        Assert.Equal(Own(), _copies.Saved);
        Assert.Contains("the simulation parameters of ENCY 3 back", SimulatorSettings.LeftBehind());
    }

    // ------------------------------------------------------------------ the tool and its worker

    /** The worker's side of a simulation in a process of its own. */
    internal static int Worker()
    {
        string folder = Environment.GetEnvironmentVariable(Folder)!;
        SimulatorSettings.Notes = Notes(folder);
        using var copies = Copies(folder);
        if (Environment.GetEnvironmentVariable(Mode) == "stuck") copies.OnCall = (call, copy) => {
            if (call != Simulation) return;
            File.WriteAllText(Path.Combine(folder, "copy"), copy.Process.Id.ToString());
            copy.Process.WaitForExit();
        };
        return Simulate(folder, copies, Console.Out, Limits(work: 60));
    }

    private Task<string> Call(string mode, double seconds)
    {
        LiveBatchWorker.Limits.Usual = _limits with { Simulation = TimeSpan.FromSeconds(seconds) };
        LocalEncyTools.Program = () => {
            var start = LiveBatchWorkerTests.Helper();
            (start.Environment[Mode], start.Environment[Folder]) = (mode, _folder);
            start.Environment["TMP"] = start.Environment["TMPDIR"] = _folder; // the project copy of a stopped worker goes with the test
            return start;
        };
        return new LocalEncyTools(null!, null!).SimulateProjectToolAssemblies(7, FakeEncy.ProjectPath, "metric");
    }

    [Fact]
    public async Task AStoppedWorkerIsPutRightByTheNextOne()
    {
        string reply = await Call("stuck", 5);
        Assert.StartsWith("ERROR: ENCY did not reply in time.", reply);
        Assert.Contains("the simulation parameters of ENCY NB 3 back", reply);
        Assert.Equal(ForTheRun(), _copies.Saved);
        int copy = int.Parse(await File.ReadAllTextAsync(Path.Combine(_folder, "copy")));
        Assert.True(SpinWait.SpinUntil(() => Process.GetProcesses().All(p => p.Id != copy), TimeSpan.FromSeconds(10)));

        var next = JsonNode.Parse(await Call("fine", 60))!;
        Assert.Equal("complete", (string?)next["status"]);
        Assert.Contains("They are back now as the person had them then: holder collision detection off", (string?)next["simulationParameters"]);
        Assert.Equal(Own(), _copies.Saved);
        Assert.Null(JsonNode.Parse(await Call("fine", 60))!["simulationParameters"]);
    }

    /** Whatever is left to do after a late simulation has to fit in before the server stops the worker. */
    [Fact]
    public void TheWorkerIsDoneBeforeItIsStopped()
    {
        var limits = SimulationLimits.Usual(new Stopwatch());
        var startAndStops = TimeSpan.FromSeconds(25);
        Assert.True(limits.Work + limits.Answer + limits.Restart + limits.Close + startAndStops < _limits.Simulation);
    }

    [Fact]
    public void TheToolDoesNotCallItselfReadOnly()
    {
        var method = typeof(LocalEncyTools).GetMethod(nameof(LocalEncyTools.SimulateProjectToolAssemblies))!;
        Assert.False(method.GetCustomAttribute<McpServerToolAttribute>()!.ReadOnly);
        Assert.Contains("simulation parameters", method.GetCustomAttribute<DescriptionAttribute>()!.Description);
    }
}
