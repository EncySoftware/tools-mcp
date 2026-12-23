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

    private AuditReport Audit(bool forPlanning = false) =>
        EncyIpc.Audit(_ency.Project("audit"), AssemblyLoadContext.Default, FakeEncy.ProjectPath, 7, "auto", forPlanning);

    private ProjectAuditRow Audited(string operationId) => Audit().Operations.Single(o => o.OperationId == operationId);

    /** The tools that a plan has for the holes, for the depth it is given or for the one that was read. It gets the audit as the worker writes it. */
    private string[] Planned(double? depth = null)
    {
        var audit = JsonSerializer.Deserialize<AuditReport>(JsonSerializer.Serialize(Audit(forPlanning: true), AuditOutput.Json), AuditOutput.Json)!;
        var row = ProjectToolPlan.Rows(audit, new Dictionary<string, ProjectPlanGeometry> { [FakeEncy.Holes] = new(FakeEncy.Holes, DepthMm: depth) })
            .Single(r => r.Step.OperationId == FakeEncy.Holes);
        Assert.Null(row.Error);
        return [.. row.Hits.Select(h => h.Key.ToolId)];
    }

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

    /**
     * ENCY rounds the diameter of a hole it has recognised to the project's digits, 3 in millimetres, 5 in inches and 4 where a
     * person has set it so. The operation's own comes with all of them, and it counts; the model's is written to 0.001 mm.
     */
    [Theory]
    [InlineData("imperial", 10, 0.3937, 10)]
    [InlineData("imperial", 0.3937 * 25.4, 0.3937, 10)]
    [InlineData("imperial", 5.5, 0.21654, 5.5)]
    [InlineData("imperial", 5.5, 0.2166, 5.502)]
    [InlineData("metric", 9.525, 9.524, 9.524)]
    [InlineData("metric", 9.525, 9.526, 9.526)]
    [InlineData("metric", 8.334375, 8.334, 8.334)]
    public void AHoleEncyRoundedInTheModelIsStillTheOperationsHole(string units, double own, double inModel, double written)
    {
        _ency.Units = units;
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", own, 0, -20) { InModel = inModel * (units == "imperial" ? 25.4 : 1) });
        var row = Audited(FakeEncy.Holes);
        var hole = Assert.Single(row.Review.HoleGroups!);
        Assert.Equal("cylinder", hole.Bottom);
        Assert.Equal(own, hole.DiameterMm!.Value, 6);
        Assert.Equal(written, Assert.Single(Assert.Single(row.RecognizedHoles!).Steps).DiameterMm);
    }

    /** Two places of an operation have one hole where their diameters are no further apart than that rounding. */
    [Theory]
    [InlineData("imperial", 10, 0.3937 * 25.4, 1)]
    [InlineData("metric", 5.5, 5.502, 1)]
    [InlineData("metric", 5.5, 5.51, 2)]
    public void TwoPlacesAreOneHoleOnlyWithinWhatEncyRounds(string units, double one, double other, int holes)
    {
        _ency.Units = units;
        _ency.Operations[1].Job.AddRange([new FakeHole(_ency, "A", one, 0, -20), new FakeHole(_ency, "B", other, 0, -20)]);
        var groups = Audited(FakeEncy.Holes).Review.HoleGroups!;
        Assert.Equal(holes, groups.Length);
        Assert.Equal(one, groups[0].DiameterMm!.Value, 6);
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
        // what the audit says of a drill, a plan and its preview say of it too, with the depth from the audit and with the one from the drawing
        Assert.Equal(fits ? ["43"] : [], Planned());
        Assert.Equal(fits ? ["43"] : [], Planned(0.515625 * 25.4));
        foreach (double depth in new[] { Assert.Single(review.HoleGroups!).DepthMm!.Value, 0.515625 * 25.4 })
            Assert.Equal(fits ? null : "Insufficient working reach.", ProblemOf(new(FakeEncy.Holes, "43", "guid-43", "tip", 6, depth)));
    }

    /** Two holes of one depth: the one near the top of the part tells it better, whichever of them comes first. */
    [Theory]
    [InlineData(0, -500)]
    [InlineData(-500, 0)]
    public void TheHoleWhoseDepthIsKnownBestCounts(double firstTop, double secondTop)
    {
        _ency.Tools[2] = new("43", "guid-43", "Drill 6", "TST.Drill", 6, 20.3995, 7);
        foreach (double top in new[] { firstTop, secondTop })
            _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole at " + top, 6, top, top - 20.4) { Tip = THoleDrillTipCompensation.hdtNone });
        Assert.Equal(["insufficientReach"], Audited(FakeEncy.Holes).Review.Reasons.Select(r => r.Code));
        Assert.Equal("Insufficient working reach.", ProblemOf(new(FakeEncy.Holes, "43", "guid-43", "tip", 6, 20.4)));
        Assert.Empty(Planned());
    }

    /** The deeper hole is far down in the part, and its levels leave more open. That is no reason to plan a drill that is too short for the other one. */
    [Fact]
    public void EachHoleCountsWithWhatItsOwnLevelsLeaveOpen()
    {
        _ency.Tools[2] = new("43", "guid-43", "Drill 6", "TST.Drill", 6, 20.3999, 7);
        foreach (var (top, bottom) in new[] { (0, -20.4), (-500, -520.4003) })
            _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole at " + top, 6, top, bottom) { Tip = THoleDrillTipCompensation.hdtNone });
        Assert.Equal([new("insufficientReach", 20.3999, 20.4)], Audited(FakeEncy.Holes).Review.Reasons);
        Assert.Empty(Planned());
    }

    /** What the preview of a plan has against a change. */
    private string? ProblemOf(ProjectToolChange change)
    {
        using var preview = new StringWriter();
        _ency.Run(["tool-plan", "7", "preview"], new WorkerDesk(
            new StringReader(JsonSerializer.Serialize(new ToolPlanRequest(FakeEncy.ProjectPath, _ency.Units!, [change]), AuditOutput.Json)), preview,
            TextWriter.Null, new ApprovalWords(false), (_, _, _) => throw new InvalidOperationException("A preview asks nobody.")));
        return (string?)JsonNode.Parse(preview.ToString())!["rows"]![0]!["problem"];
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
