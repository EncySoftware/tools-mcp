using System.Net;
using System.Runtime.Versioning;
using ToolsMcp;
using Xunit;
using static TestIds;

/*
 * ENCY takes the numbers of a tool file as they stand, in the units of the open project: a file in millimetres makes a
 * 10 mm mill 10 inches across in an inch project. So a tool file is asked for in the units it is meant for, and the site
 * says in X-Tool-Units what it sent; a site from before that sends millimetres and says nothing.
 */
[SupportedOSPlatform("windows")]
public sealed class ToolFileUnitsTests : IDisposable
{
    private readonly FakeToolsApi _api = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("tools-mcp-units").FullName;

    public ToolFileUnitsTests() => _api.Libraries[G("L1")] = new Library(G("L1"), "DMU 50", default, default,
        [new LibraryItem(null, "T1", null, true, "Assembly", "Assembly", null, null, null,
            new LibraryAssembly(G("a1"), "T1", "P1", [], "MAIN", 110))]);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private Task<string> Export(string tool, string? units = null) => tool == "export_tool_list"
        ? new LibraryTools(_api, new FakeTokens()).ExportToolList(G("L1"), _folder, units)
        : new LibraryTools(_api, new FakeTokens()).ExportAssembly(G("L1"), G("a1"), _folder, units);

    private string[] Saved() => Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)!).Order().ToArray();

    [Theory]
    [InlineData("export_tool_list", "DMU 50.tom", "DMU 50 (inch).tom", true)]
    [InlineData("export_assembly", "T15.sc12tool", "T15 (inch).sc12tool", true)]
    [InlineData("export_tool_list", "DMU 50.tom", "DMU 50 (inch).tom", false)]
    [InlineData("export_assembly", "T15.sc12tool", "T15 (inch).sc12tool", false)]
    public async Task AFileInInchesStandsBesideTheOneInMillimetres(string tool, string metric, string inch, bool siteNamesIt)
    {
        _api.MarksInchNames = siteNamesIt;
        string reply = await Export(tool);
        Assert.Contains("millimetres", reply);
        Assert.Contains("units of the project", reply);
        _api.FileUnits = "inch";
        reply = await Export(tool, "inch");
        Assert.Contains("inches", reply);
        Assert.Contains("units of the project", reply);
        Assert.Equal([null, "inch"], _api.UnitsAsked);
        Assert.Equal(new[] { metric, inch }.Order(), Saved());
    }

    [Theory]
    [InlineData("export_tool_list")]
    [InlineData("export_assembly")]
    public async Task ASiteThatDoesNotSayTheUnitsGivesNoFileInInches(string tool)
    {
        string reply = await Export(tool, "inch");
        Assert.StartsWith("ERROR: ", reply);
        Assert.Contains("millimetres only", reply);
        Assert.Empty(Saved());
    }

    [Theory]
    [InlineData("export_tool_list", "inch", "mm")]
    [InlineData("export_tool_list", "mm", "inch")]
    [InlineData("export_assembly", "inch", "mm")]
    [InlineData("export_assembly", null, "inch")]
    public async Task AFileInOtherUnitsThanAskedIsNotSaved(string tool, string? asked, string sent)
    {
        _api.FileUnits = sent;
        string reply = await Export(tool, asked);
        Assert.StartsWith("ERROR: ", reply);
        Assert.Empty(Saved());
    }

    [Theory]
    [InlineData("export_tool_list")]
    [InlineData("export_assembly")]
    public async Task OtherUnitsThanTheTwoAreRefused(string tool)
    {
        Assert.Equal("ERROR: units must be mm or inch", await Export(tool, "cm"));
        Assert.Empty(_api.UnitsAsked);
    }

    [Fact]
    public async Task TheSiteIsAskedForTheUnitsAndTheyAreReadFromItsAnswer()
    {
        var inches = new Dictionary<string, string> { ["X-Tool-Units"] = "inch" };
        var stub = new StubHandler()
            .On("GET", "/api/mills/c1/tool.sc12tool", HttpStatusCode.OK, "m", headers: inches)
            .On("GET", "/api/drills/c1/tool.sc12tool", HttpStatusCode.OK, "d", headers: inches)
            .On("GET", "/api/me/libraries/L1/assemblies/A1/tool.sc12tool", HttpStatusCode.OK, "a", headers: inches)
            .On("GET", "/api/me/libraries/L1/tools.tom", HttpStatusCode.OK, "t", headers: inches);
        var api = StubHandler.Api(stub);

        Assert.Equal("inch", (await api.ExportMill("c1", null, null, "t", units: "inch")).ToolUnits);
        Assert.Equal("inch", (await api.ExportDrill("c1", "L1", "A1", "t", units: "inch")).ToolUnits);
        Assert.Equal("inch", (await api.ExportAssembly("L1", "A1", "t", units: "inch")).ToolUnits);
        Assert.Equal("inch", (await api.ExportToolList("L1", "t", units: "inch")).File.ToolUnits);
        Assert.All(stub.Requests, r => Assert.Contains("units=inch", r.Uri.Query));
        await api.ExportMill("c1", null, null, "t");
        Assert.DoesNotContain("units", stub.Requests[^1].Uri.Query);
    }

    [Theory]
    [InlineData(false, 12)]
    [InlineData(true, 0.472441)]
    public void TheToolFileSaysWhetherItIsInInches(bool inches, double diameter)
    {
        var file = ToolFile.Read(FakeEncy.ToolFile(_folder, inches: inches));
        Assert.Equal((inches, diameter), (file.Inches, file.Diameter));
    }

    [Theory]
    [InlineData(false, "Ø0.4724 in · stands out 3.2677 in · shank Ø0.4724 in · teeth: 4")]
    [InlineData(true, "Ø0,4724 дюйм · вылет 3,2677 дюйм · хвостовик Ø0,4724 дюйм · зубьев: 4")]
    public void TheWindowNamesTheSizesOfTheFileInItsUnits(bool russian, string sizes)
    {
        var file = ToolFile.Read(FakeEncy.ToolFile(_folder, inches: true));
        string text = new ApprovalWords(russian).ToolFromFile("Slot", "op", null, file, new(null, null, null, "imperial"), []);
        Assert.Contains(sizes, text);
    }
}
