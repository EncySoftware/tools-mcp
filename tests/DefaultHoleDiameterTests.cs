using System.Globalization;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

/*
 * ENCY starts every hole with a diameter of its own, 10 in its template and 0.4 where it works in inches, and a hole taken
 * from a face or a point keeps it, for drilling takes its size from the tool. A change of the project's units scales it.
 * Unless the model shows a hole of that diameter, with no step of another, in every place that has it, the size of such a
 * hole is not known.
 */
[Collection("environment")]
[SupportedOSPlatform("windows")]
public sealed class DefaultHoleDiameterTests : IDisposable
{
    /** The hole of the operation in the worker's project: its diameter in mm, and "shown" where the model has it. */
    private const string WorkerHole = "TOOLS_MCP_TEST_HOLE";
    private const string Note = "ENCY has 10 mm here, which may be only its default";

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

    /** A place of the operation: each has its own node of the model, where ENCY looks for what it has recognised there. */
    private void Hole(double mm, bool shown, string node = "Hole") =>
        _ency.Operations[1].Job.Add(new FakeHole(_ency, node, mm, 0, -20) { Shown = shown });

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
    [InlineData(10.16, true)]
    [InlineData(8, false)]
    [InlineData(10.5, false)]
    [InlineData(9.999, false)]
    [InlineData(10.001, false)]
    [InlineData(0.4, false)]
    public void EveryOtherSizeStands(double mm, bool shown)
    {
        Hole(mm, shown);
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((mm, (string?)null), (group.DiameterMm!.Value, group.DiameterNote));
    }

    /** What an inch template leaves in a metric project: 0.4 in are 10.16 mm. */
    [Fact]
    public void TheDefaultOfAnInchTemplateIsNoSizeEither()
    {
        Hole(10.16, shown: false);
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((null, "ENCY has 10.16 mm here, which may be only its default"), (group.DiameterMm, group.DiameterNote));
    }

    /** In an inch project: 10 in, 0.4 in, and 10 mm, which a change of the units made 0.3937 in. */
    [Theory]
    [InlineData(254, "10")]
    [InlineData(10.16, "0.4")]
    [InlineData(10, "0.3937")]
    public void TheDefaultsOfAnInchProject(double mm, string shown)
    {
        _ency.Units = "imperial";
        Hole(mm, shown: false);
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((null, $"ENCY has {shown} in here, which may be only its default"), (group.DiameterMm, group.DiameterNote));
    }

    [Fact]
    public void AnotherSizeOfAnInchProjectStands()
    {
        _ency.Units = "imperial";
        Hole(12.7, shown: false);
        Assert.Equal(12.7, Assert.Single(Row(Audit()).Review.HoleGroups!).DiameterMm!.Value, 4);
    }

    /** One hole the model shows says nothing of the others that hold the same default. */
    [Fact]
    public void TheModelHasToShowTheSizeInEveryPlaceThatHasIt()
    {
        Hole(10, shown: true, "Hole 1");
        Hole(10, shown: false, "Hole 2");
        Hole(8, shown: false, "Hole 3");
        var groups = Row(Audit()).Review.HoleGroups!;
        var unknown = groups.Where(g => g.DiameterMm == null).ToArray();
        Assert.Equal(2, unknown.Sum(g => g.Count));
        Assert.All(unknown, g => Assert.Equal(Note, g.DiameterNote));
        Assert.Equal(8, Assert.Single(groups.Where(g => g.DiameterMm != null)).DiameterMm);
    }

    /**
     * The hole for an M5 cap screw is 5.5 mm under a counterbore of 10, and ENCY does not tell on which step the operation
     * works: the step of 10 proves nothing. Nor does it tell which floor is the hole's. A real 10 mm under a wider step is
     * asked about once.
     */
    [Theory]
    [InlineData(10, 5.5)]
    [InlineData(5.5, 10)]
    [InlineData(20, 10)]
    [InlineData(10, double.NaN)]
    public void AStepOfTheDefaultsSizeIsNoProof(double upper, double lower)
    {
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", 10, 0, -20) { Steps = [upper, lower] });
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((null, Note, null), (group.DiameterMm, group.DiameterNote, group.Bottom));
    }

    /** However ENCY rounds them, a step of another size leaves the default unproven, also one that is 0.02 mm off. */
    [Theory]
    [InlineData("imperial", 0.3937 * 25.4, 0.21654 * 25.4)]
    [InlineData("imperial", 0.3937 * 25.4, 0.39449 * 25.4)]
    [InlineData("metric", 10, 10.02)]
    public void AStepOfAnotherSizeIsNoProofHoweverEncyRoundsIt(string units, double one, double other)
    {
        _ency.Units = units;
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", 10, 0, -20) { Steps = [one, other] });
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Null(group.DiameterMm);
        Assert.NotNull(group.DiameterNote);
    }

    /** An inch project: ENCY gives the hole of the model as 0.3937, and the operation's 10 mm are 0.3937008. */
    [Fact]
    public void TheSelectedOperationHasTheHoleThatEncyRoundedInTheModel()
    {
        _ency.Units = "imperial";
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", 10, 0, -20) { InModel = 0.3937 * 25.4 });
        using var reply = new StringWriter();
        EncyIpc.ReadSelectedOperation(["drill-context", "7", "auto"], 7, _ency.Project("drill-context"), AssemblyLoadContext.Default,
            FakeEncy.ProjectPath, reply);
        var hole = Assert.Single(JsonNode.Parse(reply.ToString())!["holes"]!.AsArray())!;
        Assert.Equal((10d, (string?)null, "cylinder"), ((double?)hole["diameterMm"], (string?)hole["diameterNote"], (string?)hole["bottom"]));
        Assert.Equal(10d, (double?)Assert.Single(hole["recognized"]![0]!["steps"]!.AsArray())!["diameterMm"]);
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(8, 14)]
    public void StepsOfOneSizeAndSizesOfTheirOwnStand(double mm, double other)
    {
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", mm, 0, -20) { Steps = [mm, other] });
        var group = Assert.Single(Row(Audit()).Review.HoleGroups!);
        Assert.Equal((mm, (string?)null), (group.DiameterMm!.Value, group.DiameterNote));
        Assert.Equal("cylinder", group.Bottom);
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
