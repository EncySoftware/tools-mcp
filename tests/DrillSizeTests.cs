using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using CAMIPC.ModelFormerTypes;
using ToolsMcp;
using Xunit;

/**
 * Makers write the sizes in inches as they round them: for 21/64 in, 8.334375 mm in ENCY, the catalogues have 8.33, 8.3312 and
 * 8.334 mm. A drill that the site lists for a hole is one for that hole once it is installed, too.
 */
[SupportedOSPlatform("windows")]
public sealed class DrillSizeTests
{
    private readonly FakeEncy _ency = new() { MachineKit = true };

    private static AuditCutter Cutter(double diameter, string type = "Drill") =>
        new("T1", "Cutter", type, diameter, 40, 140, "A", 1, "machineMagazine", Identity: "id");
    private static ToolBinding Binding(double diameter, string type = "Drill", double reach = 40) =>
        new("T1", "id", "machineMagazine", "Cutter", type, "A", 1, diameter, reach, 140, null);
    private static EncyIpc.Installed Tool(double diameter, string type = "Drill") =>
        new("T1", "id", "Cutter", type, diameter, 40, 140, "A", 1, true);

    [Theory]
    [InlineData(8.334375, 8.33, true)]
    [InlineData(8.334375, 8.3312, true)]
    [InlineData(8.334375, 8.3344, true)]
    [InlineData(8.334375, 8.32, false)]
    [InlineData(8.334375, 8.34, false)]
    [InlineData(3.175, 3.17, true)]
    [InlineData(3.175, 3.18, true)]
    [InlineData(3.175, 3.2, false)]
    [InlineData(10, 10.005, true)]
    [InlineData(10, 9.995, true)]
    [InlineData(10, 10.0051, false)]
    [InlineData(1, 0.995, true)]
    // below 1 mm drills come in steps of 0.005 mm, and each of them is a size of its own
    [InlineData(0.79375, 0.794, true)]
    [InlineData(0.79375, 0.79, false)]
    [InlineData(0.1, 0.103, true)]
    [InlineData(0.1, 0.105, false)]
    [InlineData(0.995, 1, false)]
    public void ADrillIsOfTheHolesSizeAsTheSiteReadsIt(double hole, double drill, bool fits)
    {
        HoleReading[] holes = [new(hole, 10, "tip")];
        var review = ProjectToolAudit.Drill(holes, Cutter(drill));
        Assert.Equal(fits ? [] : ["diameterMismatch"], review.Reasons.Select(r => r.Code));
        Assert.Equal(fits, EncyIpc.FitsInstalledTool(Tool(drill), false, hole, null, 10));
        var change = new ProjectToolChange("op", "T1", "id", "tip", hole, 10);
        Assert.Equal(fits ? null : "The installed drill has the wrong type or diameter.", EncyIpc.GeometryConflict(change, null, holes, Binding(drill)));
    }

    /** What it reaches is worked out from its own diameter and point, not from those of the hole. */
    [Fact]
    public void TheReachIsThatOfTheDrillsOwnPoint()
    {
        double point = 8.33 / (2 * Math.Tan(Math.PI * 140 / 360));
        var review = ProjectToolAudit.Drill([new(8.334375, 20, "cylinder")], Cutter(8.33));
        Assert.Equal("fitsGeometry", review.Status);
        Assert.Equal(20 + point, review.RequiredReachMm!.Value, 9);
        HoleReading[] holes = [new(8.334375, 20, "through")];
        var change = new ProjectToolChange("op", "T1", "id", "through", 8.334375, 20, BreakthroughMm: 1);
        Assert.Null(EncyIpc.GeometryConflict(change, null, holes, Binding(8.33, reach: 21 + point + 0.0001)));
        Assert.Equal("Insufficient working reach.", EncyIpc.GeometryConflict(change, null, holes, Binding(8.33, reach: 21 + point - 0.0001)));
    }

    /** A mill has to go into its slot: ENCY makes no path for a wider one. */
    [Fact]
    public void AMillIsStillHeldAgainstItsSlotAndItsCornerAsItIs()
    {
        Assert.False(EncyIpc.FitsInstalledTool(Tool(8.0004, "EndMill"), true, 8, null, 30));
        Assert.False(EncyIpc.FitsInstalledTool(Tool(8.0004, "EndMill"), true, 20, 4, 30));
        var slot = new OperationBrief("slot", Width: 8, Depth: 30, NoInsideCorner: true);
        Assert.Equal(["exceedsWidth"], ProjectToolAudit.Mill(slot, Cutter(8.0004, "EndMill")).Reasons.Select(r => r.Code));
        var change = new ProjectToolChange("op", "T1", "id", "slot", 8, 30, NoInsideCorner: true);
        Assert.Equal("The installed end mill does not meet the milling geometry.",
            EncyIpc.GeometryConflict(change, slot, null, Binding(8.0004, "EndMill")));
    }

    /** A change asks for the hole it is made for, not for the size of the drill. */
    [Fact]
    public void ARequestIsStillExactlyThatOfItsHole()
    {
        var change = new ProjectToolChange("op", "T1", "id", "tip", 8.33, 10);
        Assert.Equal("The requested drill geometry conflicts with one or more assigned holes.",
            EncyIpc.GeometryConflict(change, null, [new(8.334375, 10, "tip")], Binding(8.33)));
    }

    // ------------------------------------------------------------------ in the open project, with its machine kit

    /**
     * A tool of the machine kit. ENCY keeps its sizes in single precision: 8.33 comes out of it as 8.329999923706055, 3.18 as
     * 3.180000066757202.
     */
    private void Kit(int id, double diameter, double? angle = 140, double reach = 45.3f, double? length = null)
    {
        var drill = new FakeEncy.Component($"guid-{id}", "TST.Drill", diameter, reach);
        if (angle is { } degrees) drill.Parameters["Angle"] = degrees;
        if (length is { } overall) drill.Parameters["Length"] = overall;
        _ency.Installed.Add(new(id, $"Drill {id}") { Cutter = drill });
    }

    /** The operation of the drilled holes is the one that is selected, with one hole to drill. */
    private void Hole(double diameter, THoleDrillTipCompensation tip = THoleDrillTipCompensation.hdtToolTip)
    {
        _ency.Selected = FakeEncy.Holes;
        _ency.Operations[1].Job.Add(new FakeHole(_ency, "Hole", diameter, 0, -20) { Tip = tip });
    }

    private AuditReport Audit() =>
        EncyIpc.Audit(_ency.Project("audit"), AssemblyLoadContext.Default, FakeEncy.ProjectPath, 7, "auto", forPlanning: true);

    /** The search among the installed tools, as the server asks the worker for it. */
    private JsonNode Fit(string mode, double width, double depth)
    {
        using var reply = new StringWriter();
        EncyIpc.MachineCommand(["machine-fit", "7", "metric", mode, width.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            depth.ToString("R", System.Globalization.CultureInfo.InvariantCulture), "0", ""], _ency.Project("machine-fit"),
            AssemblyLoadContext.Default, FakeEncy.ProjectPath, reply);
        return JsonNode.Parse(reply.ToString())!;
    }

    /** What the preview of a change has against it. */
    private string? ProblemOf(ProjectToolChange change)
    {
        using var preview = new StringWriter();
        _ency.Run(["tool-plan", "7", "preview"], new WorkerDesk(
            new StringReader(JsonSerializer.Serialize(new ToolPlanRequest(FakeEncy.ProjectPath, "metric", [change]), AuditOutput.Json)), preview,
            TextWriter.Null, new ApprovalWords(false), (_, _, _) => throw new InvalidOperationException("A preview asks nobody.")));
        return (string?)JsonNode.Parse(preview.ToString())!["rows"]![0]!["problem"];
    }

    [Theory]
    [InlineData(8.334375, 8.33f, 8.33)]
    [InlineData(3.175, 3.17f, 3.17)]
    [InlineData(3.175, 3.18f, 3.18)]
    public void ADrillOfTheMachineKitFitsItsHoleUnderItsOwnSize(double hole, float kept, double written)
    {
        Kit(7, kept);
        Hole(hole);
        _ency.Operations[1].NodeId = 7;

        var row = Audit().Operations.Single(o => o.OperationId == FakeEncy.Holes);
        Assert.Equal("fitsGeometry", row.Review.Status);
        Assert.Equal((written, 45.3), (row.AssignedTool!.DiameterMm, row.AssignedTool.ReachMm));

        var reply = Fit("cylinder", hole, 20);
        var installed = Assert.Single(reply["installed"]!.AsArray())!;
        Assert.Equal((written, 45.3), ((double)installed["DiameterMm"]!, (double)installed["ReachMm"]!));
        Assert.Equal(written, (double)reply["assignedTool"]!["DiameterMm"]!);
        Assert.True((bool)reply["assignedTool"]!["matchesGeometry"]!);
        Assert.Empty(reply["unverified"]!.AsArray());

        Assert.Null(ProblemOf(new(FakeEncy.Holes, "7", "guid-7", "cylinder", hole, 20)));
    }

    /** ENCY can lose a last bit of a number on its way, and a size that comes in full is not one of single precision. */
    [Theory]
    [InlineData(3.1800000667572, 3.18)]
    [InlineData(17.065625, 17.065625)] // 43/64 in: single precision would make 17.065624 of it
    public void ASizeOfTheKitIsReadAsItWasWritten(double given, double written)
    {
        Kit(7, given);
        Hole(written);
        Assert.Equal(written, (double)Assert.Single(Fit("cylinder", written, 20)["installed"]!.AsArray())!["DiameterMm"]!);
    }

    [Fact]
    public void ADrillOfTheHolesSizeThatLacksSomethingIsNamedAsSuch()
    {
        Kit(7, 8.33f, angle: null);
        Kit(8, 8.33f, reach: 50, length: 100); // ENCY's template: half the overall length, when a kit gave no usable one
        Hole(8.334375);
        var reply = Fit("cylinder", 8.334375, 20);
        Assert.Empty(reply["installed"]!.AsArray());
        Assert.Equal([("7", "missingPointAngle", 8.33), ("8", "templateWorkingLength", 8.33)],
            reply["unverified"]!.AsArray().Select(t => ((string)t!["ID"]!, (string)t["reasonCode"]!, (double)t["DiameterMm"]!)));
    }

    /** As the site and ENCY's window list them: a drill of the hole's own diameter before the ones its makers rounded to it. */
    [Fact]
    public void ADrillOfTheHolesOwnDiameterComesFirst()
    {
        Kit(7, 3.18f);
        Kit(8, 3.17f);
        Kit(9, 3.175f);
        Hole(3.175, THoleDrillTipCompensation.hdtNone);
        _ency.Operations[1].ToolId = null; // no tool yet, so the plan takes the one magazine there is
        Assert.Equal([3.175, 3.18, 3.17], Fit("tip", 3.175, 20)["installed"]!.AsArray().Select(t => (double)t!["DiameterMm"]!));
        var row = ProjectToolPlan.Rows(Audit(), new Dictionary<string, ProjectPlanGeometry>()).Single(r => r.Step.OperationId == FakeEncy.Holes);
        Assert.Equal(["9", "7", "8"], row.Hits.Select(h => h.Key.ToolId));
        SharedToolPlan.Select([row]);
        Assert.Equal("9", row.Selected!.Key.ToolId);
    }
}
