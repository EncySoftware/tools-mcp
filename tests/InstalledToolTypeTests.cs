using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

/*
 * A tool list gives a tool's type as ENCY's class, TSTMillAxisTool.EndMill. A machine kit gives the name of ENCY's tag,
 * always English: "End mill", "Ball nose", "Drill".
 */
[SupportedOSPlatform("windows")]
public class InstalledToolTypeTests
{
    [Theory]
    [InlineData("TSTMillAxisTool.EndMill", true)]
    [InlineData("EndMill", true)]
    [InlineData("End mill", true)]
    [InlineData("TSTMillAxisTool.BallMill", false)]
    [InlineData("TSTMillAxisTool.TorusMill", false)]
    [InlineData("Ball nose", false)]
    [InlineData("Corner radius mill", false)]
    [InlineData("Double radius mill", false)]
    [InlineData("Taper mill", false)]
    [InlineData("Thread mill", false)]
    [InlineData("Chamfer mill", false)]
    [InlineData("Slot mill", false)]
    [InlineData("Lollipop mill", false)]
    public void OnlyASquareEndMillIsOne(string type, bool expected) =>
        Assert.Equal(expected, InstalledToolType.IsSquareEndMill(type));

    [Theory]
    [InlineData("TSTMillAxisTool.Drill", true)]
    [InlineData("Drill", true)]
    [InlineData("DrillMill", true)]
    [InlineData("SpotDrillMill", false)]
    [InlineData("CenterDrillMill", false)]
    [InlineData("Stage drill", false)]
    [InlineData("Center drill", false)]
    [InlineData("Spot drill", false)]
    [InlineData("Reamer", false)]
    public void OnlyAStandardDrillIsOne(string type, bool expected) =>
        Assert.Equal(expected, InstalledToolType.IsStandardDrill(type));

    private readonly FakeEncy _ency = new() { MachineKit = true };

    /** A shoulder of 30 by 8 beside a D20 end mill with 45 mm of reach, among the tools of the machine kit. */
    [Fact]
    public void AnEndMillOfTheMachineKitIsFoundAndCanBeAssigned()
    {
        _ency.Installed.Add(new(7, "End mill D20") { Cutter = new("guid-7", "End mill", 20, 45) });
        _ency.Installed.Add(new(8, "Ball nose D20") { Cutter = new("guid-8", "Ball nose", 20, 45) });
        _ency.Installed.Add(new(9, "Torus D20") { Cutter = new("guid-9", "Corner radius mill", 20, 45) });

        using var reply = new StringWriter();
        EncyIpc.MachineCommand(["machine-fit", "7", "metric", "shoulder", "30", "8", "0", ""], _ency.Project("machine-fit"),
            AssemblyLoadContext.Default, FakeEncy.ProjectPath, reply);
        var found = Assert.Single(JsonNode.Parse(reply.ToString())!["installed"]!.AsArray())!;
        Assert.Equal("7", (string?)found["ID"]);

        var shoulder = new OperationBrief("shoulder", Width: 30, Depth: 8, NoInsideCorner: true);
        var cutter = new AuditCutter("7", "End mill D20", "End mill", 20, 45, null, "Turret", 7, "machineMagazine", Identity: "guid-7");
        Assert.Equal("fitsGeometry", ProjectToolAudit.Mill(shoulder, cutter).Status);

        var change = new ProjectToolChange("op", "7", "guid-7", "shoulder", 30, 8, NoInsideCorner: true);
        var binding = new ToolBinding("7", "guid-7", "machineMagazine", "End mill D20", "End mill", "Turret", 7, 20, 45, null, null);
        Assert.Null(EncyIpc.GeometryConflict(change, shoulder, null, binding));
    }
}
