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

    [Theory]
    [InlineData("Drill", 0)]
    [InlineData("Tool.DrillMill", 0)]
    [InlineData("Drill", double.NaN)]
    public void ATemplateLengthDoesNotVerifyALegacyDrill(string type, double shoulder)
    {
        var (reach, verified) = EncyIpc.LegacyReach(type, 2.4, 1.2, shoulder, 25.4);
        Assert.Equal(Reach, reach);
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
