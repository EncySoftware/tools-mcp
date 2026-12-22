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
        const string isDefault = " (default 1×diameterMm)";
        string plan = _tools.PlanLinkedOperations("pocket", diameterMm: 10, widthMm: 40, innerRadiusMm: 5);

        Assert.Contains("width 40 mm, depth 10 mm" + isDefault + ", inner corner radius R5 mm", plan);
        Assert.Equal(_tools.PlanLinkedOperations("pocket", 10, depthMm: 10, widthMm: 40, innerRadiusMm: 5), plan.Replace(isDefault, ""));
        Assert.Contains("operation=\"pocket\", width=40, depth=10, bottomRadius=0, noInsideCorner=true, passDepth=10", plan);
        Assert.Contains("operation=\"pocket\", width=10, depth=10, innerRadius=5", plan);
        Assert.Contains("operation=\"shoulder\", width=10, depth=10, innerRadius=5", plan);
    }

    [Fact]
    public void ExplicitPocketDepthOverridesTheDefaultAndBoundsEachRoughingPass()
    {
        string plan = _tools.PlanLinkedOperations("pocket", diameterMm: 10, depthMm: 3.125, widthMm: 40, innerRadiusMm: 5);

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

    /** A depth or a tolerance nobody gave read as the drawing's: the plan says which of its values are its own. */
    [Theory]
    [InlineData("tapping", "thread depth 20 mm (default 2×D)")]
    [InlineData("threadmilling", "thread depth 20 mm (default 2×D)")]
    [InlineData("reaming", "Ø10 H7 (default), through, depth 20 mm (default 2×D)")]
    [InlineData("internal_turning", "finished bore Ø10 mm, through, depth 20 mm (default 2×D)")]
    [InlineData("pocket", "width 10 mm, depth 10 mm (default 1×diameterMm)")]
    public void ThePlanSaysWhichValuesNobodyGave(string operation, string expected)
    {
        Assert.Contains(expected, _tools.PlanLinkedOperations(operation, 10, throughHole: true).Split(Environment.NewLine)[0]);

        string given = _tools.PlanLinkedOperations(operation, 10, depthMm: 20, pitchMm: 1.5, throughHole: true, tolerance: "H7");
        Assert.DoesNotContain("default", given);
    }

    /** What goes into the next call is the value alone. */
    [Fact]
    public void ADefaultToleranceGoesToTheSearchAsItIs()
    {
        string plan = _tools.PlanLinkedOperations("reaming", 10);

        Assert.Contains("tolerance=\"H7\", depth=20,", plan);
        Assert.Contains("Step 3 — Ream: Ø10 H7, blind, depth 20 mm", plan);
        Assert.Contains("Ø10 H8, blind, depth 20 mm (default 2×D)", _tools.PlanLinkedOperations("reaming", 10, tolerance: " H8 "));
    }

    /** The drills a machinist takes, by DIN 336: makers publish these as a tap's pilot, not nominal minus pitch. */
    private const string TapDrills =
        "1x0.25 0.75, 1.1x0.25 0.85, 1.2x0.25 0.95, 1.4x0.3 1.1, 1.6x0.35 1.25, 1.8x0.35 1.45, 2x0.4 1.6, "
        + "2.2x0.45 1.75, 2.5x0.45 2.05, 3x0.5 2.5, 3.5x0.6 2.9, 4x0.7 3.3, 4.5x0.75 3.7, 5x0.8 4.2, 6x1 5, 7x1 6, "
        + "8x1.25 6.8, 9x1.25 7.8, 10x1.5 8.5, 11x1.5 9.5, 12x1.75 10.2, 14x2 12, 16x2 14, 18x2.5 15.5, 20x2.5 17.5, "
        + "22x2.5 19.5, 24x3 21, 27x3 24, 30x3.5 26.5, 33x3.5 29.5, 36x4 32, 39x4 35, 42x4.5 37.5, 45x4.5 40.5, "
        + "48x5 43, 52x5 47, 56x5.5 50.5, 60x5.5 54.5, 64x6 58, "
        + "6x0.75 5.2, 7x0.75 6.2, 8x0.75 7.2, 9x0.75 8.2, 10x0.75 9.2, 10x1.25 8.8, 12x1.25 10.8, 14x1.25 12.8, "
        // the rest is nominal minus pitch, to 0.05 mm
        + "8x1 7, 10x1 9, 12x1.5 10.5, 16x1.5 14.5, 3x0.35 2.65, 0.7x0.175 0.55";

    [Theory]
    [InlineData("tapping")]
    [InlineData("threadmilling")]
    public void AMetricThreadStartsFromItsStandardTapDrill(string operation)
    {
        foreach (string row in TapDrills.Split(", "))
        {
            string[] parts = row.Split('x', ' ');
            double Number(int i) => double.Parse(parts[i], System.Globalization.CultureInfo.InvariantCulture);
            string plan = _tools.PlanLinkedOperations(operation, Number(0), depthMm: 5, pitchMm: Number(1), throughHole: true);

            Assert.True(plan.Contains($"operation=\"drilling\", diameter={parts[2]}, depth=5,"), $"{row}: {plan}");
            Assert.True(plan.Contains($"operation=\"countersinking\"") && plan.Contains($", pilotDiameter={parts[2]}, includedAngle=90)"),
                $"{row}: {plan}");
            Assert.True(plan.Contains($", bottom=\"through\", pilotDiameter={parts[2]})"), $"{row}: {plan}");
        }
    }

    [Theory]
    [InlineData("tapping", 8.0, 0.02)]
    [InlineData("threadmilling", 0.08, 0.005)]
    public void APilotAsLargeAsTheThreadIsNotPlanned(string operation, double diameter, double pitch)
    {
        string plan = _tools.PlanLinkedOperations(operation, diameter, pitchMm: pitch);

        Assert.StartsWith("ERROR:", plan);
        Assert.DoesNotContain("find_tools_for_operation", plan);
    }

    /** Makers publish 3.8, 5.8, 15.8 and 19.8 as a reamer's pilot: two tenths on the diameter from 4 to 20 mm. */
    [Theory]
    [InlineData(3.0, "2.9", "0.1")]
    [InlineData(3.5, "3.35", "0.15")]
    [InlineData(4.0, "3.8", "0.2")]
    [InlineData(6.0, "5.8", "0.2")]
    [InlineData(10.0, "9.8", "0.2")]
    [InlineData(16.0, "15.8", "0.2")]
    [InlineData(20.0, "19.8", "0.2")]
    [InlineData(22.0, "21.7", "0.3")]
    [InlineData(30.0, "29.6", "0.4")]
    public void AReamerLeavesTheAllowanceMakersPublish(double diameter, string pilot, string allowance)
    {
        string plan = _tools.PlanLinkedOperations("reaming", diameter, depthMm: 25, throughHole: true, tolerance: "H7");

        Assert.Contains($"operation=\"drilling\", diameter={pilot}, depth=25,", plan);
        Assert.Contains($", pilotDiameter={pilot}, includedAngle=90)", plan);
        Assert.Contains($", bottom=\"through\", pilotDiameter={pilot})", plan);
        Assert.Contains($"reaming allowance {allowance} mm on the diameter - check it against the reamer maker's", plan);
    }

    /** A width says nothing about the corners: 40 mm was read as R10, or as R20 when given twice. Roughing needs no radius. */
    [Theory]
    [InlineData(40.0, null)]
    [InlineData(40.0, 40.0)]
    [InlineData(6.0, 30.0)]
    public void APocketsCornerRadiusIsAskedForAndNotInvented(double diameter, double? width)
    {
        string plan = _tools.PlanLinkedOperations("pocket", diameter, depthMm: 12, widthMm: width);

        Assert.Contains("inner corner radius not given", plan);
        Assert.Contains("innerRadiusMm", plan);
        Assert.Contains($"operation=\"pocket\", width={width ?? diameter:0}, depth=12, bottomRadius=0, noInsideCorner=true", plan);
        Assert.DoesNotContain("innerRadius=", plan);
        Assert.DoesNotContain("Step 2", plan);
        Assert.DoesNotMatch(@"R\d", plan);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-3.0)]
    [InlineData(double.NaN)]
    [InlineData(20.5)]
    public void ACornerNoPocketOfThatWidthCanHaveIsRefused(double radius)
    {
        string plan = _tools.PlanLinkedOperations("pocket", 40, depthMm: 12, innerRadiusMm: radius);

        Assert.StartsWith("ERROR:", plan);
        Assert.Contains("innerRadiusMm", plan);
    }
}
