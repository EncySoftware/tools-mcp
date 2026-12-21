using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;
using static TestIds;

[SupportedOSPlatform("windows")]
public class LocalEncyIdTests
{
    private static string Decorated(string id) => "  {" + id.ToUpperInvariant() + "}  ";

    [Fact]
    public void CorrectionMustMatchTheReviewedConditionAndLimitsAfterIdNormalization()
    {
        string id = G("cutting correction");
        var correction = new JsonObject { ["id"] = id, ["conditionKey"] = "case-A", ["withinSuppliedLimits"] = true };
        var rows = new JsonArray(correction);
        Assert.Same(correction, LocalEncyTools.ReviewedCorrection(rows, Decorated(id), "case-A"));
        correction["id"] = Decorated(id);
        Assert.Same(correction, LocalEncyTools.ReviewedCorrection(rows, id, "case-A"));
        Assert.Null(LocalEncyTools.ReviewedCorrection(rows, id, "case-a"));
        Assert.Null(LocalEncyTools.ReviewedCorrection(rows, G("other"), "case-A"));
        correction["withinSuppliedLimits"] = false;
        Assert.Null(LocalEncyTools.ReviewedCorrection(rows, id, "case-A"));
        correction["withinSuppliedLimits"] = true;
        correction["id"] = "bad-id";
        Assert.Null(LocalEncyTools.ReviewedCorrection(rows, "bad-id", "case-A"));
    }

    [Fact]
    public void OptionalWarehousePairIsCanonicalOrAbsent()
    {
        string libraryId = G("l"), assemblyId = G("a");
        Assert.True(LocalEncyTools.TryWarehouseIds(Decorated(libraryId), Decorated(assemblyId), out var library, out var assembly));
        Assert.Equal(libraryId, library);
        Assert.Equal(assemblyId, assembly);
        Assert.True(LocalEncyTools.TryWarehouseIds(null, null, out library, out assembly));
        Assert.Null(library);
        Assert.Null(assembly);
        Assert.False(LocalEncyTools.TryWarehouseIds(libraryId, null, out _, out _));
        Assert.False(LocalEncyTools.TryWarehouseIds(null, assemblyId, out _, out _));
        Assert.False(LocalEncyTools.TryWarehouseIds("invalid", assemblyId, out _, out _));
        Assert.False(LocalEncyTools.TryWarehouseIds(" ", " ", out _, out _));
    }
}
