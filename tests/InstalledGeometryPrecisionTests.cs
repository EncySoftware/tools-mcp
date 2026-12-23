using System.Runtime.Versioning;
using ToolsMcp;
using Xunit;

[SupportedOSPlatform("windows")]
public class InstalledGeometryPrecisionTests
{
    private const double Width = 0.3 * 25.4;
    private const double Reach = 1.2 * 25.4;
    private static readonly OperationBrief Slot = new(Operation: "slot", Width: Width, Depth: 30.48, InnerRadius: Width / 2);
    private static readonly AuditCutter Mill = new("T1", "Cutter", "EndMill", 7.62, Reach, null, "", 1, "projectToolList", Identity: "id");
    private static readonly ToolBinding Binding = new("T1", "id", "projectToolList", "Cutter", "EndMill", "", 1, 7.62, Reach, null, null);
    private static readonly EncyIpc.Installed Installed = new("T1", "id", "Cutter", "EndMill", 7.62, Reach, null, "", 1, false);

    [Fact]
    public void EquivalentInchAndMetricDimensionsAgreeInAuditSearchPlanAndAssignment()
    {
        var review = ProjectToolAudit.Mill(Slot, Mill);
        Assert.Equal("fitsGeometry", review.Status);
        Assert.True(EncyIpc.FitsInstalledTool(Installed, true, Width, Width / 2, 30.48));
        var op = new ProjectAuditRow("op", "Slot", "TST2DContouringOp", null, null, null, review, Slot);
        var report = new AuditReport(1, "part.stcp", "imperial", 0, [op], [Mill], []);
        var inputs = new Dictionary<string, ProjectPlanGeometry>();
        var recognized = Assert.Single(ProjectToolPlan.Rows(report, inputs));
        Assert.Null(recognized.Error);
        Assert.Single(recognized.Hits);
        inputs["op"] = new("op", WidthMm: 7.62, InnerRadiusMm: 3.81, DepthMm: Reach);
        var supplied = Assert.Single(ProjectToolPlan.Rows(report, inputs));
        Assert.Null(supplied.Error);
        Assert.Single(supplied.Hits);
        var change = new ProjectToolChange("op", "T1", "id", "slot", Width, 30.48, InnerRadiusMm: Width / 2);
        Assert.Null(EncyIpc.GeometryConflict(change, Slot, null, Binding));
        Assert.Null(EncyIpc.GeometryConflict(change with { WidthMm = 7.62, InnerRadiusMm = 3.81, DepthMm = Reach }, Slot, null, Binding));
    }

    [Fact]
    public void EquivalentDrillReachIsAcceptedButMissingAngleOrInsufficientDepthIsRejected()
    {
        HoleReading[] holes = [new(Width, 30.48, "tip")];
        var drill = Mill with { Type = "Drill" };
        Assert.Equal("fitsGeometry", ProjectToolAudit.Drill(holes, drill).Status);
        var tool = Installed with { Type = "Drill" };
        Assert.True(EncyIpc.FitsInstalledTool(tool, false, Width, null, 30.48));
        Assert.False(EncyIpc.FitsInstalledTool(tool, false, Width, null, double.PositiveInfinity));
        var target = Binding with { Type = "Drill" };
        var request = new ProjectToolChange("op", "T1", "id", "tip", 7.62, Reach);
        Assert.Null(EncyIpc.GeometryConflict(request, null, holes, target));
        Assert.Null(EncyIpc.GeometryConflict(request with { DepthMm = 30.48 }, null, holes, target));
        Assert.NotNull(EncyIpc.GeometryConflict(request with { DepthMm = 30.479 }, null, holes, target));
        Assert.NotNull(EncyIpc.GeometryConflict(request, null, holes, target with { ReachMm = 30.479 }));
        Assert.NotNull(EncyIpc.GeometryConflict(request with { Mode = "through" }, null, [new(Width, 30.48, "through")], target));
    }

    [Theory]
    [InlineData(7.619, 3.81, 30.48, "exceedsWidth")]
    [InlineData(7.62, 3.809, 30.48, "exceedsCornerDiameter")]
    [InlineData(7.62, 3.81, 30.481, "insufficientReach")]
    [InlineData(7.62, 3.81, 30.4801, "insufficientReach")] // no seventh digit is needed to tell these apart
    public void ARealMismatchRemainsAnError(double width, double radius, double depth, string reason)
    {
        var slot = Slot with { Width = width, InnerRadius = radius, Depth = depth };
        var review = ProjectToolAudit.Mill(slot, Mill);
        Assert.Equal("mismatch", review.Status);
        Assert.Equal(reason, Assert.Single(review.Reasons).Code);
        Assert.False(EncyIpc.FitsInstalledTool(Installed, true, width, radius, depth));
        var request = new ProjectToolChange("op", "T1", "id", "slot", width, depth, InnerRadiusMm: radius);
        Assert.NotNull(EncyIpc.GeometryConflict(request, slot, null, Binding));
        var op = new ProjectAuditRow("op", "Slot", "TST2DContouringOp", null, null, null, review, slot);
        var report = new AuditReport(1, "part.stcp", "metric", 0, [op], [Mill], []);
        var inputs = new Dictionary<string, ProjectPlanGeometry> { ["op"] = new("op", WidthMm: 7.62, InnerRadiusMm: 3.81, DepthMm: 30.48) };
        var row = Assert.Single(ProjectToolPlan.Rows(report, inputs));
        Assert.NotNull(row.Error);
        Assert.Empty(row.Hits);
    }

    /** ENCY's interface passes seven digits: 6.8 mm come out of an inch project as 0.2677165 in, which are 6.7999991 mm. */
    [Fact]
    public void AMetricSizeOfAnInchProjectIsReadAsThatSize()
    {
        for (int tenths = 1; tenths <= 4000; tenths++)
            Assert.Equal(tenths / 10d, SevenDigits.Metric(FakeEncy.Carried(tenths / 254d), 25.4));
        Assert.Equal(12.345, SevenDigits.Metric(FakeEncy.Carried(12.345 / 25.4), 25.4));
        Assert.Equal(9.525, SevenDigits.Metric(0.375, 25.4));
        Assert.Equal(7.00024, SevenDigits.Metric(0.2756, 25.4)); // a drill of that size, and not one of 7 mm
        Assert.Equal(-30, SevenDigits.Metric(FakeEncy.Carried(-30 / 25.4), 25.4));
        Assert.Equal(12.30313, SevenDigits.Metric(12.30313, 1)); // of a metric project
        Assert.Equal(0, SevenDigits.Metric(0, 25.4));
        Assert.True(double.IsNaN(SevenDigits.Metric(double.NaN, 25.4)));
    }

    /** A depth is the difference of two levels. Between levels in tenths of a millimetre many come out a hair too large, and a drill of that very reach is too short then. */
    [Theory]
    [InlineData(1)]
    [InlineData(25.4)]
    public void ADepthEndsWhereItsLevelsDo(double unit)
    {
        double Level(int tenths) => SevenDigits.Metric(FakeEncy.Carried(tenths / 10d / unit), unit);
        for (int top = -4000; top <= 4000; top += 37)
            for (int depth = 1; depth <= 400; depth++)
                Assert.Equal(depth / 10d, SevenDigits.Distance(Level(top), Level(top - depth)));
        Assert.Equal(0, SevenDigits.Distance(0, 0));
        Assert.Equal(1000000, SevenDigits.Distance(12000000, 11000000));
        Assert.True(double.IsNaN(SevenDigits.Distance(double.NaN, 1)));
    }

    /**
     * A hole of 25/64 in from -4.5 in. Its bottom is known to a hundred-thousandth of a millimetre, and the depth is no less exact:
     * with 9.9219 mm for 9.92188 the installed drill of exactly that reach is too short.
     */
    [Fact]
    public void ADepthIsAsExactAsItsLevels()
    {
        double Exact(int parts) => parts * 25.4 / 64;
        double Level(int parts) => SevenDigits.Metric(FakeEncy.Carried(parts / 64d), 25.4);
        for (int top = -1000; top <= 1000; top += 9)
            for (int size = 1; size <= 128; size++)
            {
                double off = Math.Abs(Level(top) - Exact(top)) + Math.Abs(Level(top - size) - Exact(top - size)) + 1e-9;
                Assert.InRange(SevenDigits.Distance(Level(top), Level(top - size)), Exact(size) - off, Exact(size) + off);
            }
        var drill = Installed with { Type = "Drill", DiameterMm = 6, ReachMm = Exact(25) };
        Assert.True(EncyIpc.FitsInstalledTool(drill, false, 6, null, SevenDigits.Distance(Level(-288), Level(-313))));
    }

    /** 31/64 in are 12.303125 mm. ENCY's interface makes 12.30313 of a hole, while a part of a machine kit and a person keep every digit. */
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASizeWithMoreThanSevenDigitsIsStillThatSize(bool holeWasPassed)
    {
        double exact = 31 * 25.4 / 64, passed = FakeEncy.Carried(exact);
        Assert.NotEqual(exact, passed);
        var (hole, tool) = holeWasPassed ? (passed, exact) : (exact, passed);
        var drill = Mill with { Type = "Drill", DiameterMm = tool, PointAngleDegrees = 140 };
        HoleReading[] holes = [new(hole, 20, "cylinder")];
        var review = ProjectToolAudit.Drill(holes, drill);
        Assert.Equal("fitsGeometry", review.Status);
        Assert.NotNull(review.RequiredReachMm);
        Assert.True(EncyIpc.FitsInstalledTool(Installed with { Type = "Drill", DiameterMm = tool }, false, hole, null, 20));
        Assert.True(EncyIpc.FitsInstalledTool(Installed with { DiameterMm = tool }, true, hole, hole / 2, 20));
        var request = new ProjectToolChange("op", "T1", "id", "tip", tool, 20);
        Assert.Null(EncyIpc.GeometryConflict(request, null, [new(hole, 20, "tip")], Binding with { Type = "Drill", DiameterMm = hole }));
        var slot = Slot with { Width = hole, InnerRadius = hole / 2, Depth = 20 };
        Assert.Equal("fitsGeometry", ProjectToolAudit.Mill(slot, Mill with { DiameterMm = tool }).Status);
        Assert.Null(EncyIpc.GeometryConflict(new("op", "T1", "id", "slot", tool, 20, InnerRadiusMm: tool / 2), slot, null, Binding with { DiameterMm = tool }));

        var op = new ProjectAuditRow("op", "Hole", "TSTHoleMachiningOp", null, null, null, review);
        var report = new AuditReport(1, "part.stcp", "metric", 0, [op], [drill], []);
        var row = Assert.Single(ProjectToolPlan.Rows(report, new Dictionary<string, ProjectPlanGeometry> { ["op"] = new("op", WidthMm: tool) }));
        Assert.Null(row.Error);
        Assert.Single(row.Hits);
    }

    [Theory]
    [InlineData("Drill", 0)]
    [InlineData("Tool.DrillMill", 0)]
    [InlineData("Drill", double.NaN)]
    public void ATemplateLengthDoesNotVerifyALegacyDrill(string type, double shoulder)
    {
        var (reach, verified) = EncyIpc.LegacyReach(type, 2.4, 1.2, shoulder, 25.4);
        Assert.Equal(30.48, reach);
        Assert.False(verified);
        var tool = Installed with { Type = type, ReachMm = reach, ReachVerified = verified };
        Assert.False(EncyIpc.FitsInstalledTool(tool, false, Width, null, 10));
    }

    [Theory]
    [InlineData("Drill", 40, 35, 35)]
    [InlineData("Drill", 39, 0, 39)]
    [InlineData("Drill", 0, 30, 30)]
    [InlineData("EndMill", 40, 0, 40)]
    public void ExplicitLimitsAndMillingLengthsRemainUsable(string type, double working, double shoulder, double expected)
    {
        var (reach, verified) = EncyIpc.LegacyReach(type, 80, working, shoulder, 1);
        Assert.Equal(expected, reach);
        Assert.True(verified);
    }
}
