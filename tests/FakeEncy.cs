using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text;
using System.Xml.Linq;
using CAMIPC.FeatureFinder;
using CAMIPC.ModelFormerTypes;
using CAMIPC.ToolAssemblies;
using ToolsMcp;
using Xunit;

/** ENCY's own list of strings. The worker implements it to hand over a file name. */
public interface IEncyStrings
{
    int Count();
    string Get(int index);
}

/**
 * An open ENCY project in memory. The worker calls it by the names ENCY's interfaces have; every change is written down.
 * It behaves as ENCY does where that matters: a file of a tool that is in the list already replaces that tool wherever it is used,
 * a tool brings its own speeds into the operation, what is set in an operation's properties stands there at once, and a change that
 * got no answer in time is made later all the same, while readings are answered meanwhile. A number crosses its interface with seven digits.
 */
[SupportedOSPlatform("windows")]
public sealed class FakeEncy
{
    /** A number on its way through ENCY's interface, in or out: a text of seven digits, and none at all under a millionth. */
    public static double Carried(double value) =>
        Math.Abs(value) < 1e-6 ? 0 : double.Parse(value.ToString("G7", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    public const string Slot = "0f8fad5b-d9cb-469f-a165-70867728950e", Holes = "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        Side = "550e8400-e29b-41d4-a716-446655440000";
    public const string OldMill = "End mill 8 old", NewMill = "End mill 12 new";
    public static readonly string ProjectPath = Path.GetFullPath("/parts/bracket.stcp");

    /** The calls of one write, by the worker's command. */
    public static string[] OneWrite(string command) => command switch
    {
        "import" => ["ImportGTC"],
        "cutting" => ["SetInteger", "SetFloat", "SetInteger", "SetFloat", "LoadFromXmlProp"],
        "mill-assign" or "drill-assign" => ["ImportToolsFromFile"],
        _ => ["SetOperationTool"]
    };

    /** No real process has a number this high, so the lock of a test is nobody else's. */
    public int Pid { get; init; } = Random.Shared.Next(1_000_000_000, int.MaxValue);
    /** Every call that changed the project, in order. */
    public List<string> Writes { get; } = [];
    /** What ENCY does in the middle of a write, when a test sets it. */
    public Action<string>? OnWrite { get; set; }
    /** What happens before each reading, when a test sets it. */
    public Action? OnRead { get; set; }
    /** The project that is active now, empty for one that was never saved; another one can be opened while the window is waiting. */
    public string ActivePath { get; set; } = ProjectPath;
    public string Selected { get; set; } = Slot;
    public List<Operation> Operations { get; }
    public List<Tool> Tools { get; }
    public List<Node> Installed { get; } = [];
    /** ENCY takes the call, but the project stays as it was. */
    public bool Ignores { get; set; }
    /** The operation cannot take the tool. ENCY tells only its log, and an imported tool stays in the list. */
    public bool Refuses { get; set; }
    /** The person has started something long: a change waits in line, and whoever asked for it is told that the time is up. */
    public bool Occupied { get; set; }
    private readonly Queue<Action> _line = [];
    /** What happens when ENCY is asked whether it still has a call, when a test sets it. */
    public Action? OnAsked { get; set; }
    /** An ENCY from before one could ask. */
    public bool CannotTellWhetherItIsBusy { get; set; }
    /** The project's measurement system; null in an ENCY that does not export operations. */
    public string? Units { get; set; } = "metric";
    /** The operations whose export was asked for. */
    public List<string> Exported { get; } = [];
    /** The project has a machine kit, ENCY's advanced tools mode. */
    public bool MachineKit { get; set; }

    public FakeEncy()
    {
        Tools = [new("41", "guid-41", OldMill, "TST.EndMill", 8, 25, 3) { Speeds = Speeds(3000, 400, "Tool") },
            new("42", "guid-42", NewMill, "TST.EndMill", 12, 30, 5) { Speeds = Speeds(200, 200, "Flood") },
            new("43", "guid-43", "Drill 6 old", "TST.Drill", 6, 40, 7) { Speeds = Speeds(1500, 150, "Flood") }];
        Operations = [new(this, Slot, "Slot roughing", "TST2DContouringOp", "41", Speeds(3000, 400, "Tool")),
            new(this, Holes, "Bolt holes", "TSTHoleMachiningOp", "43", new(Speeds(1500, 150, "Flood")) { ["DrillingType"] = 0 }),
            new(this, Side, "Side finishing", "TST2DContouringOp", "41", Speeds(6000, 900, "Flood", "Mist"))];
    }

    /** What ENCY keeps with a tool as much as with an operation. */
    public static Dictionary<string, object> Speeds(double rpm, double feed, params string[] coolant) => new()
    {
        ["ConditionsSection.Spindle.Speed.Mode"] = 0, ["ConditionsSection.Spindle.Speed.RPM"] = rpm,
        ["ConditionsSection.Feeds.WorkFeed.Measurement"] = 0, ["ConditionsSection.Feeds.WorkFeed.Value.ValuePerMinut"] = feed,
        ["ConditionsSection.Coolant.Flood"] = coolant.Contains("Flood"), ["ConditionsSection.Coolant.Mist"] = coolant.Contains("Mist"),
        ["ConditionsSection.Coolant.Tool"] = coolant.Contains("Tool")
    };

    internal EncyIpc.Handle App => new(new Application(this), CannotTellWhetherItIsBusy ? typeof(OlderApplication) : typeof(Application));
    /** Only a project with a machine kit has magazines. */
    internal EncyIpc.Handle Project(string command) => command == "import" || MachineKit
        ? new(new AdvancedProject(this) { Path = ActivePath }, typeof(AdvancedProject)) : new(new OpenProject(this) { Path = ActivePath }, typeof(OpenProject));

    internal int Run(string[] args, WorkerDesk desk) =>
        EncyIpc.Writes(args) ? EncyIpc.WriteCommand(args, Pid, App, Project(args[0]), AssemblyLoadContext.Default, desk)
        : args[0] == "read-again" ? EncyIpc.ReadAgain(args, Pid, App, Project(args[2]), AssemblyLoadContext.Default, desk)
        : EncyIpc.ToolPlanCommand(App, Project(args[0]), AssemblyLoadContext.Default, Pid, ActivePath, args[2], desk);

    private void Wrote(string call, Action change)
    {
        Writes.Add(call);
        OnWrite?.Invoke(call);
        if (Ignores) return;
        if (!Occupied) { change(); return; }
        _line.Enqueue(change);
        throw new InvalidOperationException("Error reading answer : Timeout");
    }

    /** ENCY comes to the changes that waited. */
    public void CatchUp()
    {
        Occupied = false;
        while (_line.TryDequeue(out var change)) change();
    }

    /** A tool of the list goes into an operation with its speeds. With a machine kit ENCY leaves the operation as it is and tells only its log. */
    private void Give(string operationId, string toolId)
    {
        if (MachineKit || Refuses) return;
        var operation = Find(operationId);
        operation.ToolId = toolId;
        foreach (var (name, value) in Tools.Single(t => t.get_ToolID() == toolId).Speeds) operation.Values[name] = value;
        operation.Used = new(operation.Values);
    }

    private Operation Find(string id) => Operations.FirstOrDefault(o => o.GetId() == id) ?? throw new InvalidOperationException("No such operation.");

    // ------------------------------------------------------------------ what a request needs on the disk
    /** A tool as the site gives it. It names its origin, so the same cutter is the same tool to ENCY whatever the file is called. */
    public static string ToolFile(string folder, string name = "Walter MC326 12", double diameter = 12, string? origin = null, bool inches = false)
    {
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".sc12tool");
        // in a file in inches every length is that in millimetres divided by 25.4, to six decimals
        double In(double mm) => inches ? Math.Round(mm / 25.4, 6) : mm;
        File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TSTMillAxisTool Provenance="tools.encycam.com assembly {origin ?? name}"><Comment>{name}</Comment><ToolID>1</ToolID><Number>15</Number><Properties>
            <ToolType>EndMill</ToolType><Diameter>{In(diameter)}</Diameter><Length>{In(83)}</Length><ShankDiameter>{In(12)}</ShankDiameter>
            <TeethCount>4</TeethCount><HolderName>HSK63A ER32</HolderName></Properties><ToolUnits>{(inches ? 1 : 0)}</ToolUnits></TSTMillAxisTool>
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

    /** A package as the site writes it: its list, and beside it each product's data, which name it. */
    public static byte[] NamedPackage(params (string Id, string Name)[] products)
    {
        // ISO 10303-21: an apostrophe doubled, and a character beyond ASCII by its four hex digits
        static string Written(string text) => string.Concat(text.Select(c => c == '\'' ? "''" : c < 127 ? c.ToString() : $"\\X2\\{(int)c:X4}\\X0\\"));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (id, name) in products)
            {
                using var data = new StreamWriter(zip.CreateEntry($"product_data_files/{id}.p21").Open());
                data.Write("ISO-10303-21;\nDATA;\n#1 = LANGUAGE ($, 'eng');\n"
                    + $"#2 = STRING_WITH_LANGUAGE ('{Written(name)}', #1);\n#3 = MULTI_LANGUAGE_STRING ((), #2);\n"
                    + "#4 = STRING_WITH_LANGUAGE ('Family', #1);\n#5 = MULTI_LANGUAGE_STRING ((), #4);\n"
                    + $"#6 = ITEM (#5, '{Written(id)}', #3);\nENDSEC;\nEND-ISO-10303-21;\n");
            }
            using var list = new StreamWriter(zip.CreateEntry("package_assortment.xml").Open());
            list.Write("<package_assortment>" + string.Concat(products.Select(p =>
                $"<item><product_id>{p.Id}</product_id><p21_file_name>{p.Id}.p21</p21_file_name></item>")) + "</package_assortment>");
        }
        return buffer.ToArray();
    }

    /** An operation's export as ENCY packs it: a signature, the files one after the other, and at the end the list of what is inside. */
    private static byte[] Export(string operationId, string units)
    {
        (string Name, string Text)[] files = [("ActiveSnapshot.ref", "1.snp"),
            ("1.snp", $"<SCProject><UnitsSystem>{(units == "imperial" ? "Imperial" : "Metric")}</UnitsSystem><Technology><FilePath>tree.xml</FilePath></Technology></SCProject>"),
            ("tree.xml", $"<SCTechOpList><Operations><SCTechOperation><InstanceID>{operationId}</InstanceID></SCTechOperation></Operations></SCTechOpList>")];
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(0xA0B1C2D3E4F50617UL);
        writer.Write("STFilesInStreamStorage");
        writer.Write(new byte[128 - buffer.Length]);
        var starts = new List<long>();
        foreach (var file in files) { starts.Add(buffer.Position); writer.Write(Encoding.UTF8.GetBytes(file.Text)); }
        long list = buffer.Position;
        writer.Write(0);
        writer.Write(1 + 2 * files.Length);
        writer.Write((byte)0);
        for (int i = 0; i < files.Length; i++)
        {
            long size = Encoding.UTF8.GetByteCount(files[i].Text);
            writer.Write((byte)2); writer.Write(0); writer.Write(-1); writer.Write(2 * i + 2); writer.Write(new byte[20]); // the file, and its first block
            writer.Write(files[i].Name.Length); writer.Write(Encoding.Unicode.GetBytes(files[i].Name)); writer.Write(size); writer.Write((byte)0);
            writer.Write((byte)1); writer.Write(0); writer.Write(-1); writer.Write((byte)0); writer.Write(starts[i]); writer.Write(size); // the block
        }
        buffer.Position = 51;
        writer.Write(list);
        return buffer.ToArray();
    }

    // ------------------------------------------------------------------ ENCY's side, with ENCY's names
#pragma warning disable IDE1006
    public sealed class Application(FakeEncy ency) : OlderApplication(ency)
    {
        private readonly FakeEncy _ency = ency;
        /** ENCY counts the calls it has in hand and in line, whoever has made them. What the person does there is no call. */
        public bool get_IsBusy()
        {
            _ency.OnAsked?.Invoke();
            return _ency._line.Count > 0;
        }
    }

    public class OlderApplication(FakeEncy ency)
    {
        public OpenProject GetActiveProject()
        {
            ency.OnRead?.Invoke();
            return new(ency) { Path = ency.ActivePath };
        }

        public int get_ProcessId() => ency.Pid;

        public Strings ImportToolsFromFile(IEncyStrings files, string operationId)
        {
            string file = files.Get(0), origin = XElement.Load(file).Attribute("Provenance")?.Value ?? "ImportedFile: " + file;
            var listed = ency.Tools.FirstOrDefault(t => t.Origin.Equals(origin, StringComparison.OrdinalIgnoreCase));
            string id = listed?.get_ToolID() ?? (100 + ency.Tools.Count).ToString(CultureInfo.InvariantCulture);
            ency.Wrote("ImportToolsFromFile", () => {
                var tool = ToolsMcp.ToolFile.Read(file);
                if (listed != null) listed.Become(tool);
                else ency.Tools.Add(new(id, Guid.NewGuid().ToString(), tool.Name, tool.Type, tool.Diameter, 30, ency.Tools.Max(t => t.get_ToolNumber()) + 1) {
                    Origin = origin, Holder = tool.Holder ?? "", Speeds = Speeds(200, ency.Units == "imperial" ? 5 : 200, "Flood") });
                ency.Give(operationId, id);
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
        public FeatureFinder get_FeatureFinder() => new(ency);
        public void SetOperationTool(string operationId, string toolId) =>
            ency.Wrote("SetOperationTool", () => ency.Give(operationId, toolId));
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
        public void ExportOperation(string id, string file)
        {
            var operation = ency.Find(id);
            ency.Exported.Add(operation.GetId());
            File.WriteAllBytes(file, Export(id, ency.Units ?? throw new NotSupportedException("No such export.")));
            foreach (var (name, value) in operation.Used) operation.Values[name] = value;
        }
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

    public sealed class Operation(FakeEncy ency, string id, string name, string type, string? toolId, Dictionary<string, object> values)
        : ICamIpcTechOperationWithToolAssembly
    {
        /** The holes or pockets it works on. */
        public List<FakeShape> Job { get; } = [];
        /** The properties, as ENCY's window shows them. */
        public Dictionary<string, object> Values { get; } = values;
        /** What the operation works with. It takes the properties over when it is told to, and writes its own back over them when it is saved or exported. */
        public Dictionary<string, object> Used { get; set; } = new(values);
        /** The person changes a value in ENCY's window. */
        public void Set(string key, object value) => Values[key] = Used[key] = value;
        public string? ToolId { get; set; } = toolId;
        public string Name { get; set; } = name;
        public string GetId() => id;
        public string GetName() => Name;
        public Assignments get_ModelFormerJobAssignment() => new(Job);
        public Properties get_XMLProp() => new(ency, this, type);
        public void LoadFromXmlProp(Properties xml) => ency.Wrote("LoadFromXmlProp", () => Used = new(xml.Values));

        /** The tool it has from a machine kit, by its place there. Its speeds stay as they are. */
        public int NodeId { get; set; } = -1;
        public int get_ToolNodeID() => NodeId;
        public void SetTool(int toolNodeId) => ency.Wrote("SetTool", () => NodeId = toolNodeId);

        public Operation Copy() => new(ency, id, Name, type, ToolId, new(Values));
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

    public sealed class Assignments(List<FakeShape> job)
    {
        public int get_Count() => job.Count;
        public ICamIpcModelItem get_Item(int index) => job[index];
    }

    public readonly struct Matrix;

    public sealed class FeatureFinder(FakeEncy ency)
    {
        public Features GetFeaturesForNode(string name, bool useRefMatrix, Matrix refMatrix) =>
            new(ency.Operations.SelectMany(o => o.Job).Where(s => s.get_Caption() == name && s is not FakeHole { Shown: false })
                .Select(s => s is FakeHole hole ? hole.Recognized : s).ToList());
    }

    public sealed class Features(List<FakeShape> found)
    {
        public int get_Count() => found.Count;
        public ICamIpcFeature get_Feature(int index) => found[index];
    }

    /** The operation's own properties, not a copy: what is set here stands there at once. */
    public sealed class Properties(FakeEncy ency, Operation operation, string type)
    {
        public Dictionary<string, object> Values => operation.Values;
        public string get_Name() => type;
        public bool get_PropExists(string key) => Values.ContainsKey(key);
        public int GetInteger(string key) => (int)Values[key];
        public double GetFloat(string key) => Carried((double)Values[key]);
        public bool GetBoolean(string key) => (bool)Values[key];
        public string GetString(string key) => (string)Values[key];
        public void SetInteger(string key, int value) => ency.Wrote("SetInteger", () => Values[key] = value);
        public void SetFloat(string key, double value) => ency.Wrote("SetFloat", () => Values[key] = Carried(value));
        public ActiveTools GetArray(string key) => new(operation.ToolId);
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
        /** Where the tool was imported from. ENCY goes by it, but its API does not tell it. */
        public string Origin { get; init; } = "";
        public string Holder { get; set; } = "";
        public double Overhang { get; set; } = 100;
        public double CornerRadius { get; set; }
        /** The number of the tool, unless the person has set another one. */
        public int? LengthCorrector { get; set; }
        /** The speed, feed and coolant ENCY keeps with the tool. Its API does not tell them either. */
        public Dictionary<string, object> Speeds { get; init; } = [];

        /** The tool of a file with the same origin takes this one's place. The id and the number stay, what was set by hand is gone. */
        internal void Become(ToolFile file) => (caption, type, diameter, Holder, Overhang, CornerRadius, LengthCorrector) =
            (file.Name, file.Type, file.Diameter, file.Holder ?? "", 100, 0, null);

        public string get_ToolID() => id;
        public string get_ToolGUID() => guid;
        public string get_ToolCaption() => caption;
        public string get_ToolType() => type;
        public string get_ConnectorID() => "";
        public int get_MagazineNumber() => 0;
        public int get_ToolNumber() => number;
        public Sizes get_ToolProperties() => new(new() { ["Properties.Diameter"] = diameter, ["Properties.Length"] = 100d, ["Properties.WorkingLength"] = reach,
            ["Properties.ShoulderLength"] = reach, ["Properties.HolderName"] = Holder, ["AxialOverhang"] = Overhang,
            ["Properties.Radius"] = CornerRadius, ["Properties.Toolings(0).LengthCorrector"] = LengthCorrector ?? number });
    }

    public sealed class Sizes(Dictionary<string, object> values)
    {
        public bool get_PropExists(string key) => values.ContainsKey(key);
        public double GetFloat(string key) => Carried((double)values[key]);
        public string GetCalculatedString(string key) => Convert.ToString(values[key], CultureInfo.InvariantCulture)!;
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
        public Component? Cutter { get; init; }
        public Component? GetComponent() => Cutter;
    }

    /** A part of a machine kit. It gives its sizes in millimetres, whatever the units of the project. */
    public sealed class Component(string id, string type, double diameter, double reach)
    {
        /** What else the kit says of the part, by ENCY's names. */
        public Dictionary<string, double> Parameters { get; } = [];
        public string get_ID() => id;
        public string GetToolType() => type;
        public double GetDiameter() => diameter;
        public double GetWorkingLength() => reach;
        public Strings GetParameters() => new([.. Parameters.Keys]);
        public double GetParameter(string key) => Parameters[key];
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
