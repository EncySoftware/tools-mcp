using ToolsMcp;
using Xunit;

public class EngineeringRegressionTests
{
    private readonly EngineeringTools _tools = new();

    [Theory]
    [InlineData(30.0)]
    [InlineData(10.0)]
    public void MissingHolderDiameterCannotConfirmMagazineClearance(double limit)
    {
        string reply = _tools.CheckAssemblyClearance(10, 20, 25, machineMaxToolDiameterMm: limit);

        Assert.StartsWith("Assembly Clearance Check: WARN", reply);
        Assert.Contains("[WARN] Magazine diameter:", reply);
        Assert.Contains("maxHolderDiameterMm", reply);
        Assert.DoesNotContain("Assembly max diameter", reply);
    }

    [Theory]
    [InlineData(31.0, 10.0, null, "FAIL")]
    [InlineData(10.0, 31.0, null, "FAIL")]
    [InlineData(10.0, 10.0, 40.0, "FAIL")]
    [InlineData(10.0, 10.0, 30.0, "PASS")]
    [InlineData(10.0, 10.0, 29.0, "PASS")]
    public void AnyKnownExcessFailsAndTheDiameterLimitIsInclusive(
        double cutter, double shank, double? holder, string expected)
    {
        string reply = _tools.CheckAssemblyClearance(cutter, 20, 65, shankDiameterMm: shank,
            maxHolderDiameterMm: holder, machineMaxToolDiameterMm: 30);

        Assert.StartsWith($"Assembly Clearance Check: {expected}", reply);
        Assert.Contains($"[{expected}] Magazine diameter:", reply);
    }

    [Fact]
    public void NoMagazineLimitNeedsNoHolderMeasurement()
    {
        string reply = _tools.CheckAssemblyClearance(10, 20, 25);

        Assert.StartsWith("Assembly Clearance Check: PASS", reply);
        Assert.DoesNotContain("Magazine diameter", reply);
    }

    [Theory]
    [InlineData(45.0, "FAIL")]
    [InlineData(70.0, "WARN")]
    public void GaugeShorterThanStickoutCannotConfirmMagazineLength(double limit, string expected)
    {
        string reply = _tools.CheckAssemblyClearance(10, 50, 25, gaugeLengthMm: 40, machineMaxToolLengthMm: limit);

        Assert.StartsWith("Assembly Clearance Check: FAIL", reply);
        Assert.Contains("[FAIL] Gauge length:", reply);
        Assert.Contains($"[{expected}] Magazine length:", reply);
        Assert.DoesNotContain("[PASS] Magazine length:", reply);
    }

    [Fact]
    public void PocketDepthDefaultsToItsDiameterForEveryStep()
    {
        string plan = _tools.PlanLinkedOperations("pocket", diameterMm: 10, widthMm: 40);

        Assert.Equal(_tools.PlanLinkedOperations("pocket", 10, depthMm: 10, widthMm: 40), plan);
        Assert.Contains("width 40 mm, depth 10 mm", plan);
        Assert.Contains("operation=\"pocket\", width=40, depth=10, bottomRadius=0, noInsideCorner=true, passDepth=10", plan);
        Assert.Contains("operation=\"pocket\", width=10, depth=10, innerRadius=5", plan);
        Assert.Contains("operation=\"shoulder\", width=10, depth=10, innerRadius=5", plan);
    }

    [Fact]
    public void ExplicitPocketDepthOverridesTheDefaultAndBoundsEachRoughingPass()
    {
        string plan = _tools.PlanLinkedOperations("pocket", diameterMm: 10, depthMm: 3.125, widthMm: 40);

        Assert.Contains("depth=3.125, bottomRadius=0, noInsideCorner=true, passDepth=3.125", plan);
        Assert.Contains("operation=\"shoulder\", width=10, depth=3.125", plan);
    }

    [Theory]
    [InlineData("tapping", 8.0, "thread depth 16 mm (default 2×D)")]
    [InlineData("threadmilling", 8.0, "thread depth 16 mm (default 2×D)")]
    [InlineData("reaming", 9.876, "depth=19.752")]
    [InlineData("internal_turning", 10.125, "axialReach=20.25")]
    [InlineData(" POCKET ", 10.125, "depth=10.125")]
    public void OmittedDepthUsesTheDocumentedDiameterMultiple(string operation, double diameter, string expected)
    {
        string plan = _tools.PlanLinkedOperations(operation, diameter, throughHole: true);

        Assert.Contains(expected, plan);
    }
}
