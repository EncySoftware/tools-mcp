using System.Runtime.Versioning;
using System.Text.Json;
using ToolsMcp;
using Xunit;

[SupportedOSPlatform("windows")]
public class OperationDimensionValidationTests
{
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidOverrideNeverEntersTheSerializedPlan(double value)
    {
        var brief = new OperationBrief(Operation: "milling", Depth: 12);
        var op = new ProjectAuditRow("op", "Slot", "TST2DContouringOp", null, null, null,
            new("needsInput", ["width"], []), brief);
        var audit = new AuditReport(1, "part.stcp", "metric", 0, [op], [], []);
        ProjectPlanGeometry[] inputs = [
            new("op", WidthMm: value), new("op", DepthMm: value), new("op", InnerRadiusMm: value),
            new("op", BreakthroughMm: value), new("op", BottomRadiusMm: value), new("op", PassDepthMm: value)
        ];
        foreach (var input in inputs)
        {
            var rows = ProjectToolPlan.Rows(audit, new Dictionary<string, ProjectPlanGeometry> { ["op"] = input });
            var row = Assert.Single(rows);
            Assert.Equal("Invalid geometry override.", row.Error);
            Assert.Equal(brief, row.Step.Geometry);
            Assert.Empty(row.Hits);
            using var json = JsonDocument.Parse(ProjectToolPlan.Result(audit, rows));
            Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public async Task SearchAndAssignmentRejectNonFiniteInputsBeforeIpc(double value)
    {
        var tools = new LocalEncyTools(new FakeToolsApi(), new FakeTokens());
        Task<string> Assign(double width = 8, double depth = 12, double extra = 0, double? radius = null) =>
            tools.AssignInstalledOperationTool(-1, "part.stcp", "op", "T1", "id", "metric", "slot", width, depth, extra, radius);
        string[] results = [
            await tools.FindToolsForSelectedOperation(widthMm: value),
            await tools.FindToolsForSelectedOperation(depthMm: value),
            await tools.FindToolsForSelectedOperation(innerRadiusMm: value),
            await tools.FindToolsForSelectedOperation(breakthroughMm: value),
            await tools.FindToolsForSelectedOperation(bottomRadiusMm: value),
            await tools.FindToolsForSelectedOperation(passDepthMm: value),
            await Assign(width: value), await Assign(depth: value), await Assign(extra: value), await Assign(radius: value)
        ];
        Assert.All(results, result => {
            Assert.StartsWith("ERROR:", result);
            Assert.Contains("finite", result);
        });
    }
}
