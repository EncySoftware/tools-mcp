using System.Runtime.Loader;
using System.Runtime.Versioning;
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
        Assert.Equal<HoleGroup>([new(6.8, 20, "cylinder", false, 1), new(6.8, 23.8, "tip", false, 1)], row.Review.HoleGroups!);
        var threaded = Assert.Single(row.RecognizedHoles![0].Steps);
        Assert.Equal(new HoleStage("Hole M8", 6.8, 20, -17.5, 2.5, true, false, 118, new(0.7, 90), new(8, 15, -12.5, 2.5), null), threaded);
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
