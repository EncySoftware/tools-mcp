using System.Globalization;
using ToolsMcp;
using Xunit;

public class ArticleBoundaryTests
{
    [Theory]
    [InlineData(false, 0.125)]
    [InlineData(true, 0.35)]
    public void SupplierFieldsAcceptNonbreakingSpacesCommasAndMixedCase(bool upper, double expected)
    {
        string[][] fields = [[" fEEd\u00a0Per TOOTH ", "MIN.\u00a00,125\u00a0MM/TOOTH ↔ Max. 0.35 mm/tooth"],
                             ["CUTTING SPEED", "95,5 M/MIN"]];
        var pair = CuttingSetting.FromArticle(fields, upper);
        Assert.True(CuttingSetting.IsPair(pair));
        Assert.Equal(new CuttingSetting("mm/tooth", expected), pair[0]);
        Assert.Equal(new CuttingSetting("m/min", 95.5), pair[1]);
    }

    [Theory]
    [InlineData(false, 800)]
    [InlineData(true, 2100)]
    public void MissingEndpointsAreNeverInvented(bool upper, double expected)
    {
        string[][] fields = [["ROTATIONAL SPEED", "min. 800 RPM"], ["Rotational speed", "MAX.2100rpm"]];
        Assert.Equal(new CuttingSetting("rpm", expected), Assert.Single(CuttingSetting.FromArticle(fields, upper)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsWrongUnitsReversedRangesNonFiniteAndZero(bool upper)
    {
        string[][] fields = [["Feed rate", "0 mm/min"], ["Feed per tooth", "10 mm/rev"],
            ["Cutting speed", "min. 2 m/min ↔ max. 1 m/min"], ["Rotational speed", new string('9', 400) + " rpm"],
            ["Feed rate", "1.1,2 mm/min"], ["Feed rate", "min. 2 mm/min extra"]];
        Assert.Empty(CuttingSetting.FromArticle(fields, upper));
    }

    [Fact]
    public void DecimalOutputDoesNotDependOnWindowsLocale()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            Assert.Equal("0.125 mm/rev", new CuttingSetting("mm/rev", 0.125).ToString());
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
