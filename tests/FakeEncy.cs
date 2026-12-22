using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using ToolsMcp;
using Xunit;

/** ENCY's own list of strings. The worker implements it to hand over a file name. */
public interface IEncyStrings
{
    int Count();
    string Get(int index);
}

/** An open ENCY project in memory. The worker calls it by the names ENCY's interfaces have; every change is written down. */
[SupportedOSPlatform("windows")]
public sealed class FakeEncy
{
    public const string Slot = "0f8fad5b-d9cb-469f-a165-70867728950e", Holes = "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        Side = "550e8400-e29b-41d4-a716-446655440000";
    public const string OldMill = "End mill 8 old", NewMill = "End mill 12 new";
    public static readonly string ProjectPath = Path.GetFullPath("/parts/bracket.stcp");

    /** No real process has a number this high, so the lock of a test is nobody else's. */
    public int Pid { get; init; } = Random.Shared.Next(1_000_000_000, int.MaxValue);
    /** Every call that changed the project, in order. */
    public List<string> Writes { get; } = [];
    /** What ENCY does in the middle of a write, when a test sets it. */
    public Action<string>? OnWrite { get; set; }
    /** What happens before each reading, when a test sets it. */
    public Action? OnRead { get; set; }
    /** The project that is active now; another one can be opened while the window is waiting. */
    public string ActivePath { get; set; } = ProjectPath;
    public string Selected { get; set; } = Slot;
    public List<Operation> Operations { get; }
    public List<Tool> Tools { get; }
    public List<Node> Installed { get; } = [];
    /** ENCY takes the call, but the project stays as it was. */
    public bool Ignores { get; set; }

    public FakeEncy()
    {
        Tools = [new("41", "guid-41", OldMill, "TST.EndMill", 8, 25, 3), new("42", "guid-42", NewMill, "TST.EndMill", 12, 30, 5),
            new("43", "guid-43", "Drill 6 old", "TST.Drill", 6, 40, 7)];
        Operations = [new(this, Slot, "Slot roughing", "TST2DContouringOp", "41") { Values = {
                ["ConditionsSection.Spindle.Speed.Mode"] = 0, ["ConditionsSection.Spindle.Speed.RPM"] = 3000d,
                ["ConditionsSection.Feeds.WorkFeed.Measurement"] = 0, ["ConditionsSection.Feeds.WorkFeed.Value.ValuePerMinut"] = 400d } },
            new(this, Holes, "Bolt holes", "TSTHoleMachiningOp", "43") { Values = { ["DrillingType"] = 0 } },
            new(this, Side, "Side finishing", "TST2DContouringOp", "41")];
    }

    internal EncyIpc.Handle App => new(new Application(this), typeof(Application));
    /** Only a project with a machine kit has magazines; asking for one loads ENCY's own assemblies, which no test has. */
    internal EncyIpc.Handle Project(string command) => command == "import"
        ? new(new AdvancedProject(this), typeof(AdvancedProject)) : new(new OpenProject(this), typeof(OpenProject));

    internal int Run(string[] args, WorkerDesk desk) =>
        EncyIpc.Writes(args) ? EncyIpc.WriteCommand(args, Pid, App, Project(args[0]), AssemblyLoadContext.Default, desk)
        : args[0] == "read-again" ? EncyIpc.ReadAgain(args, Pid, App, Project(args[2]), AssemblyLoadContext.Default, desk)
        : EncyIpc.ToolPlanCommand(App, Project(args[0]), AssemblyLoadContext.Default, Pid, ProjectPath, args[2], desk);

    private void Wrote(string call, Action change)
    {
        Writes.Add(call);
        OnWrite?.Invoke(call);
        if (!Ignores) change();
    }

    private Operation Find(string id) => Operations.FirstOrDefault(o => o.GetId() == id) ?? throw new InvalidOperationException("No such operation.");

    // ------------------------------------------------------------------ what a request needs on the disk
    public static string ToolFile(string folder, string name = "Walter MC326 12", double diameter = 12)
    {
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".sc12tool");
        File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TSTMillAxisTool><Comment>{name}</Comment><ToolID>1</ToolID><Number>15</Number><Properties>
            <ToolType>EndMill</ToolType><Diameter>{diameter}</Diameter><Length>83</Length><ShankDiameter>12</ShankDiameter>
            <TeethCount>4</TeethCount><HolderName>HSK63A ER32</HolderName></Properties></TSTMillAxisTool>
            """));
        return path;
    }

    public static string Package(string folder, params string[] products)
    {
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var list = new StreamWriter(zip.CreateEntry("kit/package_assortment.xml").Open());
        list.Write("<package_assortment>" + string.Concat(products.Select(p => $"<item><product_id>{p}</product_id></item>")) + "</package_assortment>");
        return path;
    }

    // ------------------------------------------------------------------ ENCY's side, with ENCY's names
#pragma warning disable IDE1006
    public sealed class Application(FakeEncy ency)
    {
        public OpenProject GetActiveProject()
        {
            ency.OnRead?.Invoke();
            return new(ency) { Path = ency.ActivePath };
        }

        public int get_ProcessId() => ency.Pid;

        public Strings ImportToolsFromFile(IEncyStrings files, string operationId)
        {
            string file = files.Get(0), id = (100 + ency.Tools.Count).ToString(CultureInfo.InvariantCulture);
            ency.Wrote("ImportToolsFromFile", () => {
                var tool = ToolsMcp.ToolFile.Read(file);
                ency.Tools.Add(new(id, Guid.NewGuid().ToString(), tool.Name, tool.Type, tool.Diameter, 30, tool.Number));
                ency.Find(operationId).ToolId = id;
            });
            return new([id]);
        }
    }

    public class OpenProject(FakeEncy ency)
    {
        public string Path { get; init; } = ProjectPath;
        public string GetFilePath() => Path;
        public bool GetIsModified() => false;
        public Technologist GetTechnologist() => new(ency);
        public ToolsList get_ToolsList() => new(ency.Tools);
        public void SetOperationTool(string operationId, string toolId) =>
            ency.Wrote("SetOperationTool", () => ency.Find(operationId).ToolId = toolId);
    }

    public sealed class AdvancedProject(FakeEncy ency) : OpenProject(ency)
    {
        private readonly FakeEncy _ency = ency;
        public Magazines get_MachineTools() => new(_ency);
    }

    public sealed class Technologist(FakeEncy ency)
    {
        public Operation GetOperationById(string id) => ency.Find(id);
        public Operation get_CurrentOperation() => ency.Find(ency.Selected);
        public OperationWalk GetOperations(OperationKind kind) => new(ency.Operations);
    }

    public enum OperationKind { All }

    /** ENCY's way through the tree of operations; here they all stand under the root. */
    public sealed class OperationWalk(List<Operation> operations)
    {
        private int _at = -1;
        public bool MoveToChild() => _at < 0 && MoveToSibling();
        public bool MoveToSibling() => _at + 1 < operations.Count && ++_at >= 0;
        public bool MoveToParent() => true;
        public Operation Current() => operations[_at];
    }

    public sealed class Operation(FakeEncy ency, string id, string name, string type, string? toolId)
    {
        public Dictionary<string, object> Values { get; set; } = [];
        public string? ToolId { get; set; } = toolId;
        public string Name { get; set; } = name;
        public string GetId() => id;
        public string GetName() => Name;
        public Assignments get_ModelFormerJobAssignment() => new();
        // a copy: what is set in it stays out of the project until it is loaded back
        public Properties get_XMLProp() => new(type, new(Values), ToolId);
        public void LoadFromXmlProp(Properties xml) => ency.Wrote("LoadFromXmlProp", () => Values = new(xml.Values));

        public Operation Copy() => new(ency, id, Name, type, ToolId) { Values = new(Values) };
        public bool Calculated { get; set; }
        public bool Simulated { get; set; }
        public bool GetCalculated() => Calculated;
        public bool GetSimulated() => Simulated;
        public bool GetIsError() => false;
        public bool GetIsHolderError() => false;
        public bool GetIsCollisionError() => false;
        public bool GetIsRapidError() => false;
        public bool GetIsGougeError() => false;
        public bool GetIsPlungeError() => false;
        public bool GetIsTravelError() => false;
        public bool GetIsCompensationError() => false;
        public bool GetIsToolOverloadError() => false;
        public bool GetIsTurnDirectionError() => false;
    }

    public sealed class Assignments { public int get_Count() => 0; }

    public sealed class Properties(string type, Dictionary<string, object> values, string? toolId)
    {
        public Dictionary<string, object> Values => values;
        public string get_Name() => type;
        public bool get_PropExists(string key) => values.ContainsKey(key);
        public int GetInteger(string key) => (int)values[key];
        public double GetFloat(string key) => (double)values[key];
        public string GetString(string key) => (string)values[key];
        public void SetInteger(string key, int value) => values[key] = value;
        public void SetFloat(string key, double value) => values[key] = value;
        public ActiveTools GetArray(string key) => new(toolId);
    }

    public sealed class ActiveTools(string? toolId)
    {
        public int get_TopItem() => toolId == null ? -1 : 0;
        public ActiveTool get_Itm(int index) => new(toolId!);
    }

    public sealed class ActiveTool(string toolId) { public string GetCalculatedString(string key) => toolId; }

    public sealed class ToolsList(List<Tool> tools)
    {
        public int get_Count() => tools.Count;
        public Tool get_ToolInfo(int index) => tools[index];
    }

    public sealed class Tool(string id, string guid, string caption, string type, double diameter, double reach, int number)
    {
        public string get_ToolID() => id;
        public string get_ToolGUID() => guid;
        public string get_ToolCaption() => caption;
        public string get_ToolType() => type;
        public string get_ConnectorID() => "";
        public int get_MagazineNumber() => 0;
        public int get_ToolNumber() => number;
        public Sizes get_ToolProperties() => new(new() { ["Diameter"] = diameter, ["Length"] = 100, ["WorkingLength"] = reach, ["ShoulderLength"] = reach });
    }

    public sealed class Sizes(Dictionary<string, double> values)
    {
        public bool get_PropExists(string key) => values.ContainsKey(key["Properties.".Length..]);
        public double GetFloat(string key) => values[key["Properties.".Length..]];
    }

    public sealed class Magazines(FakeEncy ency)
    {
        public int GetMagazinesCount() => 1;
        public Magazine GetMagazine(int index) => new(ency.Installed);
        public Import ImportGTC(string package, string library, string magazine)
        {
            var added = new List<Node>();
            ency.Wrote("ImportGTC", () => {
                foreach (string product in ImportedFiles.Products(package)!) added.Add(new(ency.Installed.Count + added.Count + 1, product));
                ency.Installed.AddRange(added);
            });
            return new(added);
        }
    }

    public sealed class Magazine(List<Node> tools)
    {
        public string GetName() => "Turret";
        public string GetCaption() => "Turret";
        public int GetToolsCount() => tools.Count;
        public Node GetTool(int index) => tools[index];
    }

    public sealed class Node(int id, string caption)
    {
        public int get_NodeID() => id;
        public string GetCaption() => caption;
        public string GetMagazineName() => "Turret";
        public int GetPosition() => id;
        public Strings GetAdapters() => new([]);
    }

    public sealed class Import(List<Node> added)
    {
        public Library get_ComponentsLibrary() => new();
        public int get_ToolsCount() => added.Count;
        public Node get_Tool(int index) => added[index];
        public Strings GetInstallErrors() => new([]);
    }

    public sealed class Library { public string get_Path() => "library.db"; }

    public sealed class Strings(List<string> items) : IEncyStrings
    {
        public int Count() => items.Count;
        public string Get(int index) => items[index];
    }
#pragma warning restore IDE1006
}

/** The server's end of a worker's input: what it has said so far, and an open line until it hangs up. */
internal sealed class ServerLine : TextReader
{
    private readonly BlockingCollection<string> _said = [];
    private readonly ManualResetEventSlim _heard = new();
    public ServerLine(params string[] lines) { foreach (string line in lines) _said.Add(line); }
    public void HangUp() => _said.CompleteAdding();
    public override string? ReadLine()
    {
        if (_said.TryTake(out var line, Timeout.Infinite)) return line;
        _heard.Set();
        return null;
    }
    /** Waits until the worker has noticed that nobody is there any more. */
    public void WaitUntilHeard()
    {
        Assert.True(_heard.Wait(TimeSpan.FromSeconds(20)));
        Thread.Sleep(50); // its thread has the answer and hands it on
    }
    protected override void Dispose(bool disposing) { HangUp(); base.Dispose(disposing); }
}
