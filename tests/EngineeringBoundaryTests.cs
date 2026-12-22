using ToolsMcp;
using Xunit;

public class EngineeringBoundaryTests
{
    private readonly EngineeringTools _tools = new();

    [Theory]
    [InlineData(24, "FAIL")]
    [InlineData(25, "WARN")]
    [InlineData(40, "WARN")]
    public void MissingGaugeLengthOnlyAllowsAStickoutCheck(double limit, string expected)
    {
        string reply = _tools.CheckAssemblyClearance(10, 25, 30, machineMaxToolLengthMm: limit);
        Assert.StartsWith($"Assembly Clearance Check: {expected}", reply);
        Assert.Contains($"[{expected}] Magazine length:", reply);
        Assert.Contains("stickout", reply, StringComparison.OrdinalIgnoreCase);
        if (expected == "WARN") Assert.Contains("gaugeLengthMm", reply);
    }

    [Fact]
    public void KnownGaugeLengthAtTheLimitStillPasses()
    {
        string reply = _tools.CheckAssemblyClearance(10, 25, 30, gaugeLengthMm: 60, machineMaxToolLengthMm: 60);
        Assert.StartsWith("Assembly Clearance Check: PASS", reply);
        Assert.Contains("[PASS] Magazine length:", reply);
    }

    [Theory]
    [InlineData(10.0, 5.0, "5")]
    [InlineData(20.0, 5.0, "5")]
    [InlineData(null, 2.5, "2.5")]
    [InlineData(20.0, 0.8, "0.8")]
    public void ThePocketKeepsTheRequestedCornerWhateverItsWidth(double? width, double radius, string expectedRadius)
    {
        string reply = _tools.PlanLinkedOperations("pocket", 10, depthMm: 6, widthMm: width, innerRadiusMm: radius);
        Assert.Contains($"inner corner radius R{expectedRadius} mm", reply);
        Assert.Contains($"innerRadius={expectedRadius})", reply);
        Assert.DoesNotContain("not given", reply);
    }

    [Theory]
    [InlineData("tapping", 0.1, 0.099)]
    [InlineData("threadmilling", 0.1, 0.099)]
    public void ZeroOrNegativePilotDiameterCannotBecomeASearch(string operation, double diameter, double? pitch)
    {
        var reply = _tools.PlanLinkedOperations(operation, diameter, pitchMm: pitch);
        Assert.StartsWith("ERROR:", reply);
        Assert.Contains("positive pilot diameter", reply);
        Assert.DoesNotContain("find_tools_for_operation", reply);
    }

    [Theory]
    [InlineData(0.005)]
    [InlineData(0.001)]
    public void RoundingCannotEraseTheReamingAllowance(double diameter)
    {
        var reply = _tools.PlanLinkedOperations("reaming", diameter);
        Assert.StartsWith("ERROR:", reply);
        Assert.DoesNotContain("find_tools_for_operation", reply);
    }
}
