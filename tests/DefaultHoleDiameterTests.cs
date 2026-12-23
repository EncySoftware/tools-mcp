using System.Globalization;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

/*
 * ENCY's hole item has the diameter 10, in the units of the project, as its template value, and a hole taken from a face
 * or a point keeps it, for drilling takes its size from the tool. Unless the model shows a hole of that diameter there,
 * the size of such a hole is not known.
 */
[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class DefaultHoleDiameterTests : IDisposable
{
    /** The hole of the operation in the worker's project: its diameter in mm, and "shown" where the model has it. */
    private const string WorkerHole = "TOOLS_MCP_TEST_HOLE";
    private const string Note = "ENCY has only its default diameter of 10 mm here";

    private readonly string? _hole = Environment.GetEnvironmentVariable(WorkerHole);
    private readonly Func<System.Diagnostics.ProcessStartInfo> _program = LocalEncyTools.Program;
    private readonly FakeEncy _ency = new() { Selected = FakeEncy.Holes };

    public DefaultHoleDiameterTests() => LocalEncyTools.Program = () => LiveBatchWorkerTests.Helper();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(WorkerHole, _hole);
        LocalEncyTools.Program = _program;
    }

    /** The worker of the reading calls, with ENCY in memory. */
    internal static int Worker(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var asked = Environment.GetEnvironmentVariable(WorkerHole)!.Split(' ');
        var ency = new FakeEncy { Pid = int.Parse(args[1], CultureInfo.InvariantCulture), Selected = FakeEncy.Holes };
        ency.Operations[1].Job.Add(new FakeHole(ency, "Hole", double.Parse(asked[0], CultureInfo.InvariantCulture), 0, -20) { Shown = asked.Length > 1 });
        if (args[0] == "audit")
        {
            var report = EncyIpc.Audit(ency.Project("audit"), AssemblyLoadContext.Default, FakeEncy.ProjectPath, ency.Pid, args[2], false);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, AuditOutput.Json));
            return 0;
        }
        return EncyIpc.ReadSelectedOperation(args, ency.Pid, ency.Project(args[0]), AssemblyLoadContext.Default, FakeEncy.ProjectPath, Console.Out);
    }

    private void Hole(double mm, bool shown) => _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", mm, 0, -20) { Shown = shown });

    private AuditReport Audit() =>
        EncyIpc.Audit(_ency.Project("audit"), AssemblyLoadContext.Default, FakeEncy.ProjectPath, 7, "auto", forPlanning: true);

    private ProjectAuditRow Row(AuditReport audit) => audit.Operations.Single(o => o.OperationId == FakeEncy.Holes);

    [Fact]
    public void TheAuditTakesEncysDefaultForNoSize()
    {
        Hole(10, shown: false);
        var row = Row(Audit());
        var group = Assert.Single(row.Review.HoleGroups!);
        Assert.Null(group.DiameterMm);
        Assert.Equal(Note, group.DiameterNote);
        Assert.Equal(20, group.DepthMm);
        Assert.Contains("diameter", row.Review.Missing);
        // the assigned drill of 6 mm is not held against a size nobody gave
        Assert.DoesNotContain(row.Review.Reasons, r => r.Code == "diameterMismatch");
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(8, false)]
    [InlineData(10.5, false)]
    [InlineData(9.9999, false)]
    public void EveryOtherSizeStands(double mm, bool shown)
    {
        Hole(mm, shown);
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((mm, (string?)null), (group.DiameterMm!.Value, group.DiameterNote));
    }

    /** In an inch project the template is 10 inches, and a hole of 10 mm is a size somebody gave. */
    [Fact]
    public void TheDefaultIsTenInTheUnitsOfTheProject()
    {
        _ency.Units = "imperial";
        Hole(254, shown: false);
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((null, "ENCY has only its default diameter of 10 in here"), (group.DiameterMm, group.DiameterNote));

        _ency.Operations[1].Job.Clear();
        Hole(10, shown: false);
        Assert.Equal(10, Assert.Single(Row(Audit()).Review.HoleGroups!).DiameterMm!.Value, 4);
    }

    [Fact]
    public void ThePlanAsksForTheDiameterAndTakesThePersonsAnswer()
    {
        Hole(10, shown: false);
        var audit = Audit();

        var asked = ProjectToolPlan.Rows(audit, new Dictionary<string, ProjectPlanGeometry> { [FakeEncy.Holes] = new(FakeEncy.Holes, "tip") });
        var plan = JsonNode.Parse(ProjectToolPlan.Result(audit, asked))!["plan"]!["operations"]!.AsArray()
            .Single(o => (string?)o!["operationId"] == FakeEncy.Holes)!;
        Assert.Contains("diameter", plan["missing"]!.AsArray().Select(m => (string?)m));
        Assert.Equal(Note, (string?)plan["diameterNote"]);

        var answered = ProjectToolPlan.Rows(audit,
            new Dictionary<string, ProjectPlanGeometry> { [FakeEncy.Holes] = new(FakeEncy.Holes, "tip", WidthMm: 6) });
        var row = answered.Single(r => r.Step.OperationId == FakeEncy.Holes);
        Assert.DoesNotContain("diameter", row.Questions);
        Assert.Null(row.DiameterNote);
        Assert.Equal("43", Assert.Single(row.Hits).Key.ToolId);
    }

    [Fact]
    public void TheSetupSheetSaysWhyTheDiameterIsMissing()
    {
        Hole(10, shown: false);
        Assert.Contains($"diameter ({Note})", Encoding.UTF8.GetString(AuditOutput.SetupCsv(Audit())));
    }

    /** A remembered answer fills the diameter like any other missing size. */
    [Fact]
    public void ARememberedAnswerFillsTheDiameter()
    {
        Hole(10, shown: false);
        using var reply = new StringWriter();
        EncyIpc.ReadSelectedOperation(["drill-context", "7", "metric"], 7, _ency.Project("drill-context"), AssemblyLoadContext.Default,
            FakeEncy.ProjectPath, reply);
        var brief = OperationBrief.FromContext(JsonNode.Parse(reply.ToString())!.AsObject(), null, null, null, 0, null, null, "", null, 0, 20);
        Assert.Null(brief.Diameter);
        var fields = new List<string>();
        Assert.Equal(6, OperationAnswerStore.FillMissing(brief, new(FakeEncy.Holes, WidthMm: 6), false, fields).Diameter);
        Assert.Equal(["diameter"], fields);
    }

    private static readonly int Ency = Random.Shared.Next(1_000_000_000, int.MaxValue);

    [Fact]
    public async Task TheDrillingOperationSaysItDoesNotKnowTheDiameter()
    {
        Environment.SetEnvironmentVariable(WorkerHole, "10");
        var reply = await new LocalEncyTools(new FakeToolsApi(), new FakeTokens()).GetDrillingOperation(processId: Ency);
        var hole = Assert.Single(JsonNode.Parse(reply)!["holes"]!.AsArray())!.AsObject();
        Assert.True(hole.ContainsKey("diameterMm"));
        Assert.Null(hole["diameterMm"]);
        Assert.Equal(Note, (string?)hole["diameterNote"]);
    }

    [Fact]
    public async Task TheSearchForTheSelectedOperationAsksForTheDiameter()
    {
        Environment.SetEnvironmentVariable(WorkerHole, "10");
        var site = new FakeToolsApi { OperationAnswer = new() { ["status"] = "needs_input" } };
        var tools = new LocalEncyTools(site, new FakeTokens());

        var reply = JsonNode.Parse(await tools.FindToolsForSelectedOperation(mode: "tip", processId: Ency, useRemembered: false))!;
        Assert.Equal((null, 20d), (site.LastBrief!.Diameter, site.LastBrief.Depth));
        Assert.Equal(Note, (string?)reply["diameterNote"]);

        reply = JsonNode.Parse(await tools.FindToolsForSelectedOperation(mode: "tip", widthMm: 6, processId: Ency, useRemembered: false))!;
        Assert.Equal(6, site.LastBrief.Diameter);
        Assert.Null(reply["diameterNote"]);
    }

    /** A hole of 10 that the model shows stays as it is. */
    [Fact]
    public async Task TheSearchKeepsAHoleOfTenThatTheModelShows()
    {
        Environment.SetEnvironmentVariable(WorkerHole, "10 shown");
        var site = new FakeToolsApi { OperationAnswer = new() { ["status"] = "needs_input" } };
        var reply = JsonNode.Parse(await new LocalEncyTools(site, new FakeTokens())
            .FindToolsForSelectedOperation(mode: "tip", processId: Ency, useRemembered: false))!;
        Assert.Equal(10, site.LastBrief!.Diameter);
        Assert.Null(reply["diameterNote"]);
    }
}
