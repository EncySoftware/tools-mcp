using System.Globalization;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

/*
 * A tool list gives a tool's type as ENCY's class, TSTMillAxisTool.EndMill. A machine kit gives the name of ENCY's tag,
 * always English: "End mill", "Ball nose", "Drill". ENCY calls a mill with a recognised or drawn profile an end mill too,
 * so where a mill of the machine kit is offered for an operation, the person is asked to check that it is square.
 */
[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class InstalledToolTypeTests : IDisposable
{
    [Theory]
    [InlineData("TSTMillAxisTool.EndMill", true)]
    [InlineData("EndMill", true)]
    [InlineData("End mill", true)]
    [InlineData("TSTMillAxisTool.BallMill", false)]
    [InlineData("TSTMillAxisTool.TorusMill", false)]
    [InlineData("Ball nose", false)]
    [InlineData("Corner radius mill", false)]
    [InlineData("Double radius mill", false)]
    [InlineData("Taper mill", false)]
    [InlineData("Thread mill", false)]
    [InlineData("Chamfer mill", false)]
    [InlineData("Slot mill", false)]
    [InlineData("Lollipop mill", false)]
    public void OnlyASquareEndMillIsOne(string type, bool expected) =>
        Assert.Equal(expected, InstalledToolType.IsSquareEndMill(type));

    [Theory]
    [InlineData("TSTMillAxisTool.Drill", true)]
    [InlineData("Drill", true)]
    [InlineData("DrillMill", true)]
    [InlineData("SpotDrillMill", false)]
    [InlineData("CenterDrillMill", false)]
    [InlineData("Stage drill", false)]
    [InlineData("Center drill", false)]
    [InlineData("Spot drill", false)]
    [InlineData("Reamer", false)]
    public void OnlyAStandardDrillIsOne(string type, bool expected) =>
        Assert.Equal(expected, InstalledToolType.IsStandardDrill(type));

    private const string Square = "ENCY calls a mill with a recognized or drawn profile an end mill too: check that a mill of the machine kit is square.";
    /** Set where the worker's project has a machine kit of one end mill. */
    internal const string KitWorker = "TOOLS_MCP_TEST_KIT_MILL";
    private static readonly int Ency = Random.Shared.Next(1_000_000_000, int.MaxValue);

    private readonly FakeEncy _ency = new() { MachineKit = true };
    private readonly string _folder = Directory.CreateTempSubdirectory("tools-mcp-kit").FullName;
    private readonly string? _worker = Environment.GetEnvironmentVariable(KitWorker);
    private readonly Func<System.Diagnostics.ProcessStartInfo> _program = LocalEncyTools.Program;

    public InstalledToolTypeTests() => LocalEncyTools.Program = () => LiveBatchWorkerTests.Helper();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(KitWorker, _worker);
        LocalEncyTools.Program = _program;
        Directory.Delete(_folder, recursive: true);
    }

    private static FakeEncy.Node Mill(int id) => new(id, "End mill D20") { Cutter = new($"guid-{id}", "End mill", 20, 45) };
    private static readonly AuditCutter KitMill = new("7", "End mill D20", "End mill", 20, 45, null, "Turret", 7, "machineMagazine", Identity: "guid-7");

    /** A shoulder of 30 by 8 with this mill in it, as the audit reports it. */
    private static AuditReport Audited(AuditCutter cutter)
    {
        var shoulder = new OperationBrief("shoulder", Width: 30, Depth: 8, NoInsideCorner: true);
        var row = new ProjectAuditRow(FakeEncy.Side, "Side finishing", "TST2DContouringOp", null, cutter.Id, cutter,
            ProjectToolAudit.Mill(shoulder, cutter), shoulder);
        return new(Ency, FakeEncy.ProjectPath, "metric", 0, [row], [cutter], []);
    }

    /** The worker of the reading calls below, with ENCY in memory. */
    internal static int Worker(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var ency = new FakeEncy { Pid = int.Parse(args[1], CultureInfo.InvariantCulture), MachineKit = true };
        ency.Installed.Add(Mill(7));
        if (args[0] == "audit")
        {
            Console.WriteLine(JsonSerializer.Serialize(Audited(KitMill), AuditOutput.Json));
            return 0;
        }
        return EncyIpc.ReadSelectedOperation(args, ency.Pid, ency.Project(args[0]), AssemblyLoadContext.Default, FakeEncy.ProjectPath, Console.Out);
    }

    private JsonNode Search(string mode, double width, double depth)
    {
        using var reply = new StringWriter();
        EncyIpc.MachineCommand(["machine-fit", "7", "metric", mode, width.ToString(CultureInfo.InvariantCulture),
            depth.ToString(CultureInfo.InvariantCulture), "0", ""], _ency.Project("machine-fit"), AssemblyLoadContext.Default, FakeEncy.ProjectPath, reply);
        return JsonNode.Parse(reply.ToString())!;
    }

    /** A shoulder of 30 by 8 beside a D20 end mill with 45 mm of reach, among the tools of the machine kit. */
    [Fact]
    public void AnEndMillOfTheMachineKitIsFoundAndCanBeAssigned()
    {
        _ency.Installed.Add(new(7, "End mill D20") { Cutter = new("guid-7", "End mill", 20, 45) });
        _ency.Installed.Add(new(8, "Ball nose D20") { Cutter = new("guid-8", "Ball nose", 20, 45) });
        _ency.Installed.Add(new(9, "Torus D20") { Cutter = new("guid-9", "Corner radius mill", 20, 45) });

        var reply = Search("shoulder", 30, 8);
        var found = Assert.Single(reply["installed"]!.AsArray())!;
        Assert.Equal("7", (string?)found["ID"]);
        Assert.Equal(Square, (string?)reply["kitMillNote"]);

        var shoulder = new OperationBrief("shoulder", Width: 30, Depth: 8, NoInsideCorner: true);
        var cutter = new AuditCutter("7", "End mill D20", "End mill", 20, 45, null, "Turret", 7, "machineMagazine", Identity: "guid-7");
        Assert.Equal("fitsGeometry", ProjectToolAudit.Mill(shoulder, cutter).Status);

        var change = new ProjectToolChange("op", "7", "guid-7", "shoulder", 30, 8, NoInsideCorner: true);
        var binding = new ToolBinding("7", "guid-7", "machineMagazine", "End mill D20", "End mill", "Turret", 7, 20, 45, null, null);
        Assert.Null(EncyIpc.GeometryConflict(change, shoulder, null, binding));
    }

    /** A tool list gives the class, which is exact; and a drill has a name of its own. */
    [Theory]
    [InlineData(false, "shoulder", 30, 8)]
    [InlineData(true, "tip", 6, 20)]
    public void OnlyAMillOfTheMachineKitNeedsALook(bool kit, string mode, double width, double depth)
    {
        _ency.MachineKit = kit;
        if (mode == "tip") _ency.Selected = FakeEncy.Holes;
        _ency.Installed.Add(new(10, "Drill D6") { Cutter = new("guid-10", "Drill", 6, 40) });
        var reply = Search(mode, width, depth);
        Assert.NotEmpty(reply["installed"]!.AsArray());
        Assert.Null(reply["kitMillNote"]);
    }

    [Fact]
    public async Task TheSearchForTheSelectedOperationSaysToCheckAKitMill()
    {
        Environment.SetEnvironmentVariable(KitWorker, "1");
        var site = new FakeToolsApi { OperationAnswer = new() { ["status"] = "ready" } };
        var reply = JsonNode.Parse(await new LocalEncyTools(site, new FakeTokens()).FindToolsForSelectedOperation(mode: "shoulder",
            widthMm: 30, depthMm: 8, processId: Ency, noInsideCorner: true, useRemembered: false))!;
        Assert.NotEmpty(reply["installed"]!.AsArray());
        Assert.Equal(Square, (string?)reply["kitMillNote"]);
    }

    [Fact]
    public async Task TheAuditAndItsSetupSheetSayItOfAKitMillThatFits()
    {
        Environment.SetEnvironmentVariable(KitWorker, "1");
        var tools = new LocalEncyTools(new FakeToolsApi(), new FakeTokens());
        Assert.Equal(Square, (string?)JsonNode.Parse(await tools.AuditProjectTools("metric", Ency))!["kitMillNote"]);
        Assert.EndsWith(Square, await tools.ExportProjectSetupSheet("metric", Ency, _folder));
    }

    [Theory]
    [InlineData("projectToolList", "TSTMillAxisTool.EndMill", 20)]
    [InlineData("machineMagazine", "End mill", 40)] // too wide for the shoulder: nothing is called fit
    public void TheAuditSaysItOnlyOfAKitMillThatFits(string source, string type, double diameter)
    {
        var report = Audited(KitMill with { Source = source, Type = type, DiameterMm = diameter });
        Assert.Null(JsonNode.Parse(JsonSerializer.Serialize(report, AuditOutput.Json))!["kitMillNote"]);
    }

    [Theory]
    [InlineData("machineMagazine", "End mill", true)]
    [InlineData("projectToolList", "TSTMillAxisTool.EndMill", false)]
    public void ThePlanSaysItWhereItPicksAKitMill(string source, string type, bool said)
    {
        var audit = Audited(KitMill with { Source = source, Type = type });
        var plan = JsonNode.Parse(ProjectToolPlan.Result(audit, ProjectToolPlan.Rows(audit, new Dictionary<string, ProjectPlanGeometry>())))!;
        Assert.Equal("7", (string?)Assert.Single(plan["plan"]!["operations"]!.AsArray())!["selection"]!["key"]!["toolId"]);
        Assert.Equal(said ? Square : null, (string?)plan["kitMillNote"]);
    }
}
