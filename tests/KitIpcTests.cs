using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class KitIpcTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("kit-ipc-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable(LiveProjectChangeTools.Setting);
    private readonly App _app = new();
    private readonly int _pid = Random.Shared.Next(1_000_000_000, int.MaxValue);
    private string Source => Path.Combine(_folder, "Исходный.mKit");
    private string Destination => Path.Combine(_folder, "Adjusted.mKit");

    public KitIpcTests()
    {
        Environment.SetEnvironmentVariable(LiveProjectChangeTools.Setting, "1");
        _app.Machine.Schema = Path.Combine(_folder, "machine.xml");
        File.WriteAllText(Source, "[0.5,0.5,1]");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(LiveProjectChangeTools.Setting, _previous);
        Directory.Delete(_folder, true);
    }

    private sealed class App
    {
        public string Project = FakeEncy.ProjectPath;
        public readonly Machine Machine = new();
        public readonly Manager Manager = new();
        public readonly Registry Registry = new();
        public string GetFilePath() => Project;
        public bool get_IsBusy() => false;
        public App GetActiveProject() => this;
        public Machine get_MachineInformation() => Machine;
        public Manager GetMachineKitManager() => Manager;
        public Registry get_ComponentsFramework() => Registry;
    }

    private sealed class Registry
    {
        public readonly List<string> Files = [];
        public Registry get_LibraryManager() => this;
        public int GetCount() => Files.Count;
        public Info GetItem(int i) => new(Files[i]);
        public int IndexOfPath(string path) => Files.IndexOf(path);
        public Info RegisterLibrary(string path)
        {
            Files.Add(path);
            return new(path);
        }
    }

    private sealed class Info(string path)
    {
        public string get_Name() => Path.GetFileName(path);
        public string get_Path() => path;
        public bool GetEnabled() => false;
    }

    private sealed class Machine
    {
        public string Schema = "";
        public string get_SchemaFilePath() => Schema;
    }

    private sealed class Manager
    {
        public int Simulated, Saves, Closed;
        public bool IgnoreSave;
        public readonly List<string> WritablePaths = [];
        public Kit CreateKitFromMachine(Machine machine)
        {
            Simulated++;
            return new(this, Path.ChangeExtension(machine.Schema, ".mKit"), false);
        }
        public Kit OpenKit(string file, bool readOnly)
        {
            if (!readOnly) WritablePaths.Add(file);
            return new(this, file, readOnly);
        }
    }

    private sealed class Names(params string[] values)
    {
        public int Count() => values.Length;
        public string Get(int index) => values[index];
    }

    private struct Point(double x, double y, double z)
    {
        public double X = x, Y = y, Z = z;
    }
    private sealed class Matrix
    {
        public Point vX = new(1,0,0), vY = new(0,1,0), vZ = new(0,0,1), vT = new(0,0,25);
    }

    private sealed class Kit(Manager manager, string path, bool readOnly)
    {
        private double[] _origin = File.Exists(path) ? JsonSerializer.Deserialize<double[]>(File.ReadAllText(path))! : [0,0,0];
        public bool get_IsReadOnly() => readOnly;
        public string get_FileName() => path;
        public Names GetComponents() => new("A", "B");
        public string GetName(string id) => id == "bad" ? throw new ArgumentException("Bad ID") : "Part " + id;
        public string GetRemoteID(string id) => "vendor-" + id;
        public string GetPlug(string id) => "c1";
        public string GetConnectionCode(string id) => "code-" + id;
        public string GetConnectionType(string id) => "cylinder";
        public Names GetSockets(string id) => new("out");
        public Names GetSocketConnections(string id, string socket) => new("c2");
        public Matrix GetPlugMatrix(string id) => new();
        public Point GetPlugOrigin(string id) => new(_origin[0], _origin[1], _origin[2]);
        public void SetPlugOrigin(string id, Point value) => _origin = [value.X, value.Y, value.Z];
        public void Save()
        {
            Assert.False(readOnly);
            manager.Saves++;
            if (!manager.IgnoreSave) File.WriteAllText(path, JsonSerializer.Serialize(_origin));
        }
        public void Close() => manager.Closed++;
    }

    private EncyIpc.Handle Handle => new(_app, typeof(App));

    private JsonNode Query(string command, string? file = null, string? id = null, int offset = 0)
    {
        using var output = new StringWriter();
        using var input = new StringReader(JsonSerializer.Serialize(new KitQuery(file, id, offset, 1)));
        EncyIpc.KitCommand(command, _pid, Handle, Handle, _app.Project,
            new(input, output, TextWriter.Null, new(false), (_, _, _) => throw new InvalidOperationException()));
        return JsonNode.Parse(output.ToString())!["result"]!;
    }

    private string Write(string action, Func<ApprovalText,bool> confirm, double[]? origin = null)
    {
        string request = action == "kit-copy"
            ? JsonSerializer.Serialize(new KitEdit(Destination, "A", null, null, origin ?? [0, 0.5, 1])) : "";
        using var input = new ServerLine(request, LiveBatchWorker.Proceed);
        using var output = new StringWriter();
        string[] args = [action, _pid.ToString(), _app.Project, Source];
        Assert.True(EncyIpc.Writes(args));
        EncyIpc.WriteCommand(args, _pid, Handle, Handle, AssemblyLoadContext.Default,
            new(input, output, TextWriter.Null, new(false), (_, text, _) => confirm(text)));
        return output.ToString();
    }

    [Fact]
    public void SnapshotPagesAreClosedEvenIfOneComponentIsInvalid()
    {
        var page = Query("kit-inspect", Source, offset: 1);
        Assert.Equal("B", (string?)page["components"]![0]!["componentId"]);
        Assert.False((bool)page["hasMore"]!);
        var component = Query("kit-inspect", Source, "A")["components"]![0]!;
        Assert.Equal(25, (double)component["plug"]!["placement"]!["matrix"]!["translationMm"]![2]!);
        Assert.Equal("code-c2", (string?)component["sockets"]![0]!["connections"]![0]!["code"]);
        Assert.Contains("GetSocketMatrix", (string?)component["sockets"]![0]!["placement"]!["unavailable"]);
        Assert.ThrowsAny<Exception>(() => Query("kit-inspect", Source, "bad"));
        Assert.Equal(3, _app.Manager.Closed);
        Assert.Empty(_app.Manager.WritablePaths);
        Assert.Empty(_app.Registry.Files);
    }

    [Fact]
    public void MachinePreviewIsDiscardedAndAnExistingFileIsOpenedReadOnly()
    {
        var preview = Query("kit-inspect");
        Assert.Equal("machineSchemaPreview", (string?)preview["source"]);
        var file = Path.ChangeExtension(_app.Machine.Schema, ".mKit");
        Assert.False(File.Exists(file));
        File.Copy(Source, file);
        var snapshot = Query("kit-inspect");
        Assert.Equal("fileSnapshot", (string?)snapshot["source"]);
        Assert.Equal(file, (string?)snapshot["kitPath"]);
        Assert.Equal((1, 0, 2), (_app.Manager.Simulated, _app.Manager.Saves, _app.Manager.Closed));
        Assert.Empty(_app.Manager.WritablePaths);
    }

    [Fact]
    public void RegisterRequiresConsentAndIsIdempotent()
    {
        Assert.Contains("declined", Write("kit-register", _ => false));
        Assert.Empty(_app.Registry.Files);
        Assert.Contains("Registered", Write("kit-register", dialog =>
        {
            Assert.Contains(Source, dialog.Body);
            Assert.Empty(_app.Registry.Files);
            return true;
        }));
        Assert.Contains("unchanged", Write("kit-register", _ => throw new InvalidOperationException()));
        Assert.Equal(Source, Assert.Single(_app.Registry.Files));
        var list = Query("kit-libraries");
        Assert.False((bool)list["libraries"]![0]!["enabled"]!);
        Assert.True((bool)list["capabilities"]!["registerLibrary"]!);
    }

    [Theory]
    [InlineData("kit-register")]
    [InlineData("kit-copy")]
    public void AFileChangedWhileTheDialogWasOpenIsLeftAlone(string command)
    {
        var reply = Write(command, _ => { File.WriteAllText(Source, "[1,1,1]"); return true; });
        Assert.Equal("stale", (string?)JsonNode.Parse(reply)!["status"]);
        Assert.Empty(_app.Registry.Files);
        Assert.Empty(_app.Manager.WritablePaths);
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public void ACopyOnlyAppearsAfterApprovalAndReadBack()
    {
        Assert.Contains("declined", Write("kit-copy", _ => false));
        Assert.Empty(_app.Manager.WritablePaths);
        Assert.Contains("savedCopy", Write("kit-copy", dialog =>
        {
            Assert.Contains(Destination, dialog.Body);
            Assert.Contains("(0, 0.5, 1)", dialog.Body);
            Assert.Empty(_app.Manager.WritablePaths);
            return true;
        }));
        Assert.Equal("[0.5,0.5,1]", File.ReadAllText(Source));
        Assert.Equal("[0,0.5,1]", File.ReadAllText(Destination));
        Assert.Equal(1, _app.Manager.Saves);
        Assert.False(File.Exists(Assert.Single(_app.Manager.WritablePaths)));
        Assert.Throws<IOException>(() => Write("kit-copy", _ => true));
    }

    [Fact]
    public void NoOutputOnInvalidOriginOrUnconfirmedSave()
    {
        Assert.Throws<ArgumentException>(() => Write("kit-copy", _ => true, [0.2, 0, 1]));
        _app.Manager.IgnoreSave = true;
        Assert.Contains("failed", Write("kit-copy", _ => true));
        Assert.Equal(Source, Assert.Single(Directory.GetFiles(_folder)));
    }
}
