using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using CAMIPC.ModelFormerTypes;
using ToolsMcp;
using Xunit;

/** The sizes of a part as ENCY gives them, and as the audit of the project reads them. */
[SupportedOSPlatform("windows")]
public sealed class ProjectGeometryTests
{
    private readonly FakeEncy _ency = new();

    private ProjectAuditRow Audited(string operationId) =>
        EncyIpc.Audit(_ency.Project("audit"), AssemblyLoadContext.Default, FakeEncy.ProjectPath, 7, "auto").Operations.Single(o => o.OperationId == operationId);

    /** Seven digits of an inch are not the millimetres of the drawing: 6.8 mm come as 0.2677165 in, and those are 6.7999991 mm. */
    [Theory]
    [InlineData("metric")]
    [InlineData("imperial")]
    public void AHoleHasTheSizesOfItsDrawing(string units)
    {
        _ency.Units = units;
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole M8", 6.8, 2.5, -17.5) { Chamfer = 0.7, Thread = 8, ThreadDepth = 15 });
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole M8 deep", 6.8, 2.5, -21.3) { Tip = THoleDrillTipCompensation.hdtNone });
        var row = Audited(FakeEncy.Holes);
        Assert.Equal([(6.8, 20, "cylinder"), (6.8, 23.8, "tip")], row.Review.HoleGroups!.Select(h => (h.DiameterMm, h.DepthMm, h.Bottom)));
        var threaded = Assert.Single(row.RecognizedHoles![0].Steps);
        Assert.Equal(new HoleStage("Hole M8", 6.8, 20, -17.5, 2.5, true, false, 118, new(0.7, 90), new(8, 15, -12.5, 2.5), null), threaded);
    }

    /** The depth is the difference of two levels, and 3.1 to -17.3 are 20.400000000000002 to a computer. The site calls a drill of 20.4 mm too short for that. */
    [Theory]
    [InlineData("metric")]
    [InlineData("imperial")]
    public void ADepthIsNoMoreExactThanItsLevels(string units)
    {
        _ency.Units = units;
        _ency.Operations[1].Job.AddRange([new FakeHole(_ency, "A", 6, 3.1, -17.3), new FakeHole(_ency, "B", 6, 0, -20.4), new FakeHole(_ency, "C", 6, -300, -320.4)]);
        var together = Assert.Single(Audited(FakeEncy.Holes).Review.HoleGroups!);
        Assert.Equal((20.4, 3), (together.DepthMm, together.Count));
    }

    /** A hole of 33/64 in, from -19 31/32 in. ENCY's interface passes its bottom as -20.48438 in, and the drill's reach with all its digits. */
    [Theory]
    [InlineData(0.515625, true)]
    [InlineData(0.5155, false)]
    public void ADrillOfExactlyTheDepthIsNotTooShort(double reachInches, bool fits)
    {
        _ency.Units = "imperial";
        _ency.Tools[2] = new("43", "guid-43", "Drill 6", "TST.Drill", 6 / 25.4, reachInches, 7);
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Deep in the part", 6, -19.96875 * 25.4, -20.484375 * 25.4) { Tip = THoleDrillTipCompensation.hdtNone });
        var review = Audited(FakeEncy.Holes).Review;
        Assert.Equal(fits ? [] : ["insufficientReach"], review.Reasons.Select(r => r.Code));
        // what the audit says of a drill, a plan says of it too
        var plan = new ToolPlanRequest(FakeEncy.ProjectPath, "imperial",
            [new(FakeEncy.Holes, "43", "guid-43", "tip", 6, Assert.Single(review.HoleGroups!).DepthMm!.Value)]);
        using var preview = new StringWriter();
        _ency.Run(["tool-plan", "7", "preview"], new WorkerDesk(new StringReader(JsonSerializer.Serialize(plan, AuditOutput.Json)), preview,
            TextWriter.Null, new ApprovalWords(false), (_, _, _) => throw new InvalidOperationException("A preview asks nobody.")));
        Assert.Equal(fits ? null : "Insufficient working reach.", (string?)JsonNode.Parse(preview.ToString())!["rows"]![0]!["problem"]);
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("imperial")]
    public void APocketHasTheSizesOfItsDrawing(string units)
    {
        _ency.Units = units;
        _ency.Operations[0].Job.Add(new FakePocket(_ency, "Pocket", 12.7001, 5.1, 0.8));
        _ency.Operations[0].Job.Add(new FakePocket(_ency, "Pocket 2", 6.8, 6.2, 0.8));
        var pocket = Audited(FakeEncy.Slot).MillingGeometry!;
        Assert.Equal(("pocket", 12.7001, 5.1, 0.8), (pocket.Operation, pocket.Depth, pocket.InnerRadius, pocket.BottomRadius));
    }
}
