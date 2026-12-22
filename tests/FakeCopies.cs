using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ToolsMcp;

/**
 * The console copies of ENCY and the settings file they share with the person's own ENCY. Each copy has a process of its own,
 * which can be stopped. It answers one call at a time: while it is busy every other call waits, until its process is gone.
 */
[SupportedOSPlatform("windows")]
public sealed class FakeCopies(FakeEncy ency, string settingsFile) : IDisposable
{
    public List<Copy> Started { get; } = [];
    /** What happens in the middle of a call into a copy, when a test sets it. */
    public Action<string, Copy>? OnCall { get; set; }
    /** No copy starts any more. */
    public bool NoMoreCopies { get; set; }
    /** The process a copy names as its own, when a test sets another one. */
    public int? ProcessId { get; set; }

    /** What ENCY has on the disk: every ENCY takes these values at its start. */
    public Dictionary<string, bool> Saved
    {
        get => JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(settingsFile))!;
        set => File.WriteAllText(settingsFile, JsonSerializer.Serialize(value));
    }

    internal EncyIpc.Handle Helper => new(new Starter(this), typeof(Starter));

    public void Stop()
    {
        foreach (var copy in Started.ToList())
        {
            copy.Process.Kill();
            copy.Process.WaitForExit();
        }
    }

    public void Dispose()
    {
        Stop();
        foreach (var copy in Started) copy.Process.Dispose();
    }

    // ------------------------------------------------------------------ ENCY's side, with ENCY's names
#pragma warning disable IDE1006
    public sealed class Starter(FakeCopies copies)
    {
        public Copy RunNewConsoleApp(string commandLine)
        {
            if (copies.NoMoreCopies) throw new InvalidOperationException("ENCY did not start.");
            var copy = new Copy(copies);
            copies.Started.Add(copy);
            return copy;
        }
    }

    public sealed class Copy
    {
        private readonly FakeCopies _copies;
        private readonly object _line = new();
        internal Process Process { get; } = Process.Start(LiveBatchWorkerTests.Helper("--mute"))!;
        internal Dictionary<string, bool> Switches { get; }
        internal List<FakeEncy.Operation> Operations { get; private set; } = [];
        internal string Path { get; private set; } = "";
        internal bool Closed { get; private set; }

        internal Copy(FakeCopies copies) => (_copies, Switches) = (copies, copies.Saved);

        internal T Answer<T>(string call, Func<T> answer)
        {
            lock (_line)
            {
                _copies.OnCall?.Invoke(call, this);
                if (Process.HasExited) throw new IOException("ENCY is gone.");
                return answer();
            }
        }

        internal void Set(string name, bool value) => Answer("set_" + name, () => {
            Switches[name] = value;
            if (name == "CheckHolderCollisions" && !value) Switches["CheckMachineCollisions"] = false;
            if (name == "CheckMachineCollisions" && value) Switches["CheckHolderCollisions"] = true;
            _copies.Saved = Switches;
            return 0;
        });

        public int get_ProcessId() => Answer("get_ProcessId", () => _copies.ProcessId ?? Process.Id);
        public void WaitForStarted(int milliseconds, out Status status) => status = Answer("WaitForStarted", () => new Status());
        public void OpenProject(string path, bool addToReopen) =>
            (Path, Operations) = Answer("OpenProject", () => (path, _copies.Operations()));
        public Project GetActiveProject() => new(this, _copies.Tools());
        public void SetMainWorkMode(WorkMode mode) => Answer("SetMainWorkMode", () => mode);
        public void Close(bool asyncMode, out Status status) => status = Answer("Close", () => {
            Closed = true;
            Process.Kill();
            return new Status();
        });
    }

    public enum WorkMode { mwmMachining, mwmSimulating }

    public sealed class Status { public string Code = "rsSuccess"; public string Description = ""; }

    public sealed class Project(Copy copy, FakeEncy.ToolsList tools)
    {
        public string GetFilePath() => copy.Path;
        public Technologist GetTechnologist() => new(copy);
        public FakeEncy.ToolsList get_ToolsList() => tools;
        public Simulator get_Simulator() => new(copy);
    }

    public sealed class Technologist(Copy copy)
    {
        public FakeEncy.OperationWalk GetOperations(FakeEncy.OperationKind kind) => new(copy.Operations);
        public void ResetAllOperationsToolpath() => Mark("ResetAllOperationsToolpath", false);
        public void CalculateAllOperationsToolpath(bool wait) => Mark("CalculateAllOperationsToolpath", true);
        private void Mark(string call, bool calculated) => copy.Answer(call, () => {
            foreach (var operation in copy.Operations) operation.Calculated = calculated;
            return 0;
        });
    }

    public sealed class Simulator(Copy copy)
    {
        public bool get_CheckHolderCollisions() => Get("CheckHolderCollisions");
        public void set_CheckHolderCollisions(bool value) => copy.Set("CheckHolderCollisions", value);
        public bool get_CheckMachineCollisions() => Get("CheckMachineCollisions");
        public void set_CheckMachineCollisions(bool value) => copy.Set("CheckMachineCollisions", value);
        public bool get_BreakOnErrors() => Get("BreakOnErrors");
        public void set_BreakOnErrors(bool value) => copy.Set("BreakOnErrors", value);
        public bool get_BreakOnEndOfOperation() => Get("BreakOnEndOfOperation");
        public void set_BreakOnEndOfOperation(bool value) => copy.Set("BreakOnEndOfOperation", value);
        public bool get_BreakOnStopCommand() => Get("BreakOnStopCommand");
        public void set_BreakOnStopCommand(bool value) => copy.Set("BreakOnStopCommand", value);
        public void ResetSimulationResults() => Mark("ResetSimulationResults", false);
        public void FastSimulateAllOperations() => Mark("FastSimulateAllOperations", true);
        private bool Get(string name) => copy.Answer("get_" + name, () => copy.Switches[name]);
        private void Mark(string call, bool simulated) => copy.Answer(call, () => {
            foreach (var operation in copy.Operations) operation.Simulated = simulated;
            return 0;
        });
    }
#pragma warning restore IDE1006

    private List<FakeEncy.Operation> Operations() => ency.Operations.Select(o => o.Copy()).ToList();
    private FakeEncy.ToolsList Tools() => new(ency.Tools);
}
