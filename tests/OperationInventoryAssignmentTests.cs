using System.Runtime.Versioning;
using ToolsMcp;
using Xunit;

[SupportedOSPlatform("windows")]
public class OperationInventoryAssignmentTests
{
    private static readonly EncyIpc.Installed Node = new("7", "machine", "Magazine cutter", "EndMill",
        10, 35, null, "Magazine", 12, true);
    private static readonly EncyIpc.Installed Legacy = new("7", "project", "Project cutter", "EndMill",
        12, 30, null, "Connector", 12, false);

    [Fact]
    public void MagazineAssignmentMatchesTheNodeEvenIfALegacyIdCoincides()
    {
        Assert.Same(Node, EncyIpc.AssignedTool([Node], "7", null));
        Assert.Same(Node, EncyIpc.AssignedTool([Legacy, Node], "7", "7"));
    }

    [Fact]
    public void LegacyAssignmentMatchesOnlyAProjectTool()
    {
        Assert.Same(Legacy, EncyIpc.AssignedTool([Node, Legacy], null, "7"));
        Assert.Null(EncyIpc.AssignedTool([Node], null, "7"));
    }

    [Fact]
    public void UnresolvedAssignmentsNeverFallBackToTheOtherNamespaceOrPosition()
    {
        Assert.Null(EncyIpc.AssignedTool([Legacy], "7", "7"));
        Assert.Null(EncyIpc.AssignedTool([Node, Legacy], "12", null));
        Assert.Null(EncyIpc.AssignedTool([Node, Legacy], null, null));
    }
}
