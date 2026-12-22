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

    /** Above 40 mm drills come in whole millimetres, and hardly any are larger than 100 mm. The bar takes the rest. */
    [Theory]
    [InlineData(120.0, "100", "119.5")]
    [InlineData(106.0, "100", "105.5")]
    [InlineData(105.0, "99", "104.5")]
    [InlineData(52.4, "46", "51.9")]
    [InlineData(1000.0, "100", "999.5")]
    public void ABoreIsPreDrilledOnlyWithADrillThatExists(double diameter, string pilot, string roughTarget)
    {
        string plan = new EngineeringTools().PlanLinkedOperations("internal_turning", diameter, depthMm: 40);

        Assert.Contains($"operation=\"drilling\", diameter={pilot}, depth=42,", plan);
        Assert.Contains($"open Ø{pilot} mm to Ø{roughTarget} mm", plan);
        Assert.Contains($"side=\"internal\", hand=\"right\", diameter={pilot}, depth=2, axialReach=40)", plan);
        // where the plan stops is what is known here, not what the catalogues hold today
        Assert.Equal(diameter > 106, plan.Contains(" (the drill search is planned up to Ø100 mm: the boring bar opens the rest in passes)",
            StringComparison.Ordinal));
        Assert.DoesNotContain("no larger drill", plan);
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
