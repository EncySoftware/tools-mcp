using ToolsMcp;
using Xunit;

public class InternalTurningPlanTests
{
    [Theory]
    [InlineData(20.0, "16", "19.5", "1.75", "0.25")]
    [InlineData(1.5, "1.12", "1.35", "0.115", "0.075")]
    [InlineData(1.0, "0.75", "0.9", "0.075", "0.05")]
    [InlineData(40.0, "34", "39.5", "2", "0.25")]
    public void EachBoringPassUsesItsStartingBoreAndRadialCut(
        double diameter, string pilot, string roughTarget, string roughCut, string finishCut)
    {
        string plan = new EngineeringTools().PlanLinkedOperations("internal_turning", diameter, depthMm: 40);

        Assert.Contains($"operation=\"drilling\", diameter={pilot}, depth=42, bottom=\"cylinder\"", plan);
        Assert.Contains($"open Ø{pilot} mm to Ø{roughTarget} mm ({finishCut} mm/side finish stock)", plan);
        const string turning = "find_tools_for_operation(operation=\"turning\", side=\"internal\", hand=\"right\", ";
        Assert.Contains($"{turning}diameter={pilot}, depth={roughCut}, axialReach=40)", plan);
        Assert.Contains($"{turning}diameter={roughTarget}, depth={finishCut}, axialReach=40)", plan);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.001)]
    [InlineData(0.0301)]
    public void RejectsDiametersTooSmallForDistinctPasses(double diameter)
    {
        string plan = new EngineeringTools().PlanLinkedOperations("internal_turning", diameter, depthMm: 1);
        Assert.StartsWith("ERROR:", plan);
        Assert.DoesNotContain("find_tools_for_operation", plan);
    }
}
