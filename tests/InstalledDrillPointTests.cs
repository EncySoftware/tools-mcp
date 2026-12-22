using System.Runtime.Versioning;
using ToolsMcp;
using Xunit;

[SupportedOSPlatform("windows")]
public class InstalledDrillPointTests
{
    [Theory]
    [InlineData("TSTMillAxisTool.Drill", true)]
    [InlineData("DrillMill", true)]
    [InlineData("SpotDrillMill", false)]
    [InlineData("CenterDrillMill", false)]
    public void RecognizesOnlyStandardDrills(string type, bool expected) =>
        Assert.Equal(expected, InstalledDrillPoint.IsStandardDrill(type));

    [Fact] public void ReadsOnlyAdvertisedDrillParameters()
    {
        Assert.Null(InstalledDrillPoint.ReadAngle(["HelixAngle", "PL"], _ => throw new Exception()));
        Assert.Equal(118, InstalledDrillPoint.ReadAngle(["Angle"], key => key == "Angle" ? 118 : throw new Exception()));
        var parameters = new Dictionary<string,double> { ["Angle"] = 0, ["sig"] = 130 };
        Assert.Equal(130, InstalledDrillPoint.ReadAngle(parameters.Keys.ToList(), key => parameters[key]));
    }

    [Fact] public void PointAllowanceIsUsedForFilteringAndAssignment()
    {
        Assert.Equal(46, InstalledDrillPoint.RequiredDepth(10, 40, 1, 90)!.Value, 8);
        Assert.Equal(41, InstalledDrillPoint.RequiredDepth(10, 40, 1, 180));
        foreach (var missing in new double?[] { null, 0, -1, 181, double.NaN, double.PositiveInfinity })
            Assert.Null(InstalledDrillPoint.RequiredDepth(10, 40, 1, missing));
    }

    [Fact]
    public void ACataloguePointAngleWinsOverTheTemplatesAngle()
    {
        // ENCY's drill template always has Angle (120° unless the kit set one); SIG and Point angle come from the catalogue
        Assert.Equal(140, InstalledDrillPoint.ReadAngle(["Angle", "SIG"], k => k == "SIG" ? 140 : 120));
        Assert.Equal(135, InstalledDrillPoint.ReadAngle(["Angle", "Point angle"], k => k == "Point angle" ? 135 : 120));
        Assert.Equal(118, InstalledDrillPoint.ReadAngle(["Angle"], _ => 118));
    }

    [Fact]
    public void HalfTheOverallLengthIsTheTemplatesWorkingLengthNotTheDrills()
    {
        Assert.True(InstalledDrillPoint.TemplateReach(40, 80));
        Assert.False(InstalledDrillPoint.TemplateReach(29, 80));
        Assert.False(InstalledDrillPoint.TemplateReach(40.001, 80));
        // 4 5/32 in: ENCY's interface leaves seven digits of 105.56875 mm and seven of its half
        Assert.True(InstalledDrillPoint.TemplateReach(FakeEncy.Carried(105.56875 / 2), FakeEncy.Carried(105.56875)));
        Assert.False(InstalledDrillPoint.TemplateReach(40, 0));
    }
}
