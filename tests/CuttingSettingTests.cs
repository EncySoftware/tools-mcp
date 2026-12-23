using System.Runtime.Versioning;
using Xunit;
using ToolsMcp;

[SupportedOSPlatform("windows")]
public class CuttingSettingTests
{
    [Fact]
    public void ArticleKeepsEachEndpointInItsUnit()
    {
        string[][] fields = [["Feed per revolution", "min. 0.12 mm/rev   ↔   max. 0.18 mm/rev"],
            ["Cutting speed", "90 m/min"], ["Feed per tooth", "2 mm/rev"]];
        var low = CuttingSetting.FromArticle(fields, false);
        var high = CuttingSetting.FromArticle(fields, true);
        Assert.True(CuttingSetting.IsPair(low));
        Assert.Equal(new CuttingSetting("mm/rev", 0.12), low[0]);
        Assert.Equal(new CuttingSetting("mm/rev", 0.18), high[0]);
        Assert.Equal(new CuttingSetting("m/min", 90), high[1]);
        Assert.Equal(90 / 0.3048, high[1].OperationValue(true), 9);
        Assert.Equal(0.18 / 25.4, high[0].OperationValue(true), 9);
    }

    [Theory]
    [InlineData(true, "rpm", "mm/tooth", 2100, 0.105, 0, 2)]
    // ENCY NB 3: the live DOOSAN operation returns 0 / CSS and 1 / RPM.
    [InlineData(false, "m/min", "mm/rev", 90, 0.12, 0, 1)]
    [InlineData(false, "rpm", "mm/min", 1000, 500, 1, 0)]
    public void AppliesSelectedFeedAndSpeed(bool milling, string speedUnit, string feedUnit,
        double speed, double feed, int speedMode, int feedMode)
    {
        CuttingSetting[] pair = [new(speedUnit, speed), new(feedUnit, feed)];
        var modes = new Dictionary<string, int>();
        var values = new Dictionary<string, double>();
        int commits = 0;
        CuttingSetting.Apply(pair, milling, false, _ => true, k => modes.GetValueOrDefault(k), (k, v) => modes[k] = v,
            k => values.GetValueOrDefault(k), (k, v) => values[k] = v, () => commits++);
        Assert.Equal(1, commits);
        Assert.Equal(speed, values[pair[0].Paths(milling).ValuePath]);
        Assert.Equal(feed, values[pair[1].Paths(milling).ValuePath]);
        Assert.Equal(speedMode, modes[pair[0].Paths(milling).ModePath]);
        Assert.Equal(feedMode, modes[pair[1].Paths(milling).ModePath]);
    }

    private static int Set(CuttingSetting[] pair, bool imperial, Dictionary<string, double> values, Func<double, double> kept)
    {
        var modes = new Dictionary<string, int>();
        int commits = 0;
        CuttingSetting.Apply(pair, true, imperial, _ => true, k => modes.GetValueOrDefault(k), (k, v) => modes[k] = v,
            k => FakeEncy.Carried(values.GetValueOrDefault(k)), (k, v) => values[k] = kept(FakeEncy.Carried(v)), () => commits++);
        return commits;
    }

    /** ENCY's interface passes seven digits: 200 m/min on a cutter of 10 mm are 6366.19772 rpm and come back as 6366.198. */
    [Theory]
    [InlineData(false, 6366.19772, 1273.239544)]
    [InlineData(true, 5000, 800)] // 31.49606299 in/min
    [InlineData(false, 1000.0005, 100.00005)] // no number loses more than one that begins with a 1
    public void WhatSevenDigitsLeaveOfAValueIsThatValue(bool imperial, double rpm, double feed)
    {
        var values = new Dictionary<string, double>();
        Assert.Equal(1, Set([new("rpm", rpm), new("mm/min", feed)], imperial, values, v => v));
        Assert.Equal(FakeEncy.Carried(rpm), values["ConditionsSection.Spindle.Speed.RPM"]);
    }

    [Theory]
    [InlineData(0.999998)] // 4999.99, which seven digits can tell from 5000
    [InlineData(1.000002)]
    public void AValueThatEncyHasChangedWasNotRetained(double change)
    {
        var values = new Dictionary<string, double>();
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            Set([new("rpm", 5000), new("mm/min", 800)], false, values, v => v == 5000 ? v * change : v));
        Assert.Contains("did not retain", refusal.Message);
        Assert.All(values.Values, v => Assert.Equal(0, v)); // what was there before
    }

    [Fact]
    public void RestoreAfterSecondWriteFails()
    {
        CuttingSetting[] pair = [new("rpm", 2000), new("mm/tooth", 0.105)];
        var modes = pair.ToDictionary(s => s.Paths(true).ModePath, s => 1);
        var values = pair.ToDictionary(s => s.Paths(true).ValuePath, s => 5d);
        bool failed = false;
        Assert.Throws<InvalidOperationException>(() => CuttingSetting.Apply(pair, true, false, _ => true,
            k => modes[k], (k,v) => modes[k] = v, k => values[k], (k,v) =>
            {
                if (!failed && k.EndsWith("ValuePerTooth")) { failed = true; throw new InvalidOperationException(); }
                values[k] = v;
            }, () => {}));
        Assert.All(modes.Values, v => Assert.Equal(1,v));
        Assert.All(values.Values, v => Assert.Equal(5d,v));
        Assert.Throws<InvalidOperationException>(() => pair[1].Paths(false));
    }
}