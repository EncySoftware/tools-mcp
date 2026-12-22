using System.Globalization;
using System.Text.RegularExpressions;

namespace ToolsMcp;

internal sealed record CuttingSetting(string Unit, double Value)
{
    public override string ToString() => FormattableString.Invariant($"{Value:G} {Unit}");

    private static readonly Dictionary<string, string> Units = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Rotational speed"] = "rpm", ["Cutting speed"] = "m/min",
        ["Feed per tooth"] = "mm/tooth", ["Feed per revolution"] = "mm/rev", ["Feed rate"] = "mm/min"
    };

    internal static IReadOnlyList<CuttingSetting> FromArticle(IEnumerable<string[]> fields, bool upper)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        static double Parse(Group group) => double.Parse(group.Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        var settings = new List<CuttingSetting>();
        foreach (var field in fields)
        {
            if (field.Length != 2 || field[0] == null || field[1] == null ||
                !Units.TryGetValue(field[0].Replace('\u00a0', ' ').Trim(), out var unit)) continue;
            string text = field[1].Replace('\u00a0', ' ').Trim();
            string number = @"([0-9]+(?:[.,][0-9]+)?)\s*" + Regex.Escape(unit);
            var range = Regex.Match(text, @"^min\.\s*" + number + @"\s*↔\s*max\.\s*" + number + "$", options);
            double value;
            if (range.Success)
            {
                double low = Parse(range.Groups[1]), high = Parse(range.Groups[2]);
                if (!double.IsFinite(high) || low > high) continue;
                value = upper ? high : low;
            }
            else
            {
                var single = Regex.Match(text, @"^(?:(min|max)\.\s*)?" + number + "$", options);
                if (!single.Success) continue;
                // A supplier's one-sided limit does not specify the opposite endpoint.
                var bound = single.Groups[1];
                if (bound.Success && !bound.Value.Equals(upper ? "max" : "min", StringComparison.OrdinalIgnoreCase)) continue;
                value = Parse(single.Groups[2]);
            }
            if (value > 0 && double.IsFinite(value)) settings.Add(new(unit, value));
        }
        return settings;
    }

    internal (string ModePath, int Mode, string ValuePath) Paths(bool milling) => (milling, Unit) switch
    {
        (true, "rpm") => ("ConditionsSection.Spindle.Speed.Mode", 0, "ConditionsSection.Spindle.Speed.RPM"),
        (true, "m/min") => ("ConditionsSection.Spindle.Speed.Mode", 1, "ConditionsSection.Spindle.Speed.CuttingSpeed"),
        (true, "mm/min") => MillFeed(0, "ValuePerMinut"),
        (true, "mm/rev") => MillFeed(1, "ValuePerRevolution"),
        (true, "mm/tooth") => MillFeed(2, "ValuePerTooth"),
        (false, "rpm") => ("SpindleSpeed.LatheSpindleSpeedType", 1, "SpindleSpeed.SpeedRPM"),
        (false, "m/min") => ("SpindleSpeed.LatheSpindleSpeedType", 0, "SpindleSpeed.LinearSpeed"),
        (false, "mm/min") => ("CutFeed.LatheFeedMeasurement", 0, "CutFeed.ValuePerMinut"),
        (false, "mm/rev") => ("CutFeed.LatheFeedMeasurement", 1, "CutFeed.ValuePerRevolution"),
        _ => throw new InvalidOperationException($"Unsupported feed or speed unit for this operation: {Unit}")
    };

    private static (string, int, string) MillFeed(int mode, string field) =>
        ("ConditionsSection.Feeds.WorkFeed.Measurement", mode, "ConditionsSection.Feeds.WorkFeed.Value." + field);

    internal static bool IsPair(IReadOnlyList<CuttingSetting> pair) => pair.Count == 2
        && pair.Count(s => s.Unit is "rpm" or "m/min") == 1 && pair.Count(s => s.Unit.StartsWith("mm/")) == 1;

    internal double OperationValue(bool imperial) => !imperial || Unit == "rpm" ? Value
        : Unit == "m/min" ? Value / 0.3048 : Value / 25.4;

    /// <summary>The metric value of a number that stands in an operation of an inch project.</summary>
    internal CuttingSetting OfInches() => this with { Value = Metric(Value, imperial: true) };

    private double Metric(double own, bool imperial) => SevenDigits.Metric(own, 1 / (this with { Value = 1 }).OperationValue(imperial));

    internal static (CuttingSetting? Speed,CuttingSetting? Feed) Read(bool mill,bool imperial,Func<string,bool> exists,
        Func<string,int> mode,Func<string,double> read)
    {
        CuttingSetting? speed=null,feed=null;
        foreach(string unit in new[]{"rpm","m/min","mm/min","mm/rev","mm/tooth"}) {
            if(!mill && unit=="mm/tooth")continue;
            var one=new CuttingSetting(unit,1);var p=one.Paths(mill);
            if(!exists(p.ModePath)||!exists(p.ValuePath)||mode(p.ModePath)!=p.Mode)continue;
            var v=one.Metric(read(p.ValuePath),imperial);if(!double.IsFinite(v))continue;
            if(unit is "rpm" or "m/min")speed=new(unit,v);else feed=new(unit,v);
        }
        return (speed,feed);
    }

    internal static void Apply(IReadOnlyList<CuttingSetting> pair, bool milling, bool imperial,
        Func<string,bool> exists, Func<string,int> getMode, Action<string,int> setMode,
        Func<string,double> getValue, Action<string,double> setValue, Action commit)
    {
        if (!IsPair(pair) || pair.Any(s => !double.IsFinite(s.Value) || s.Value <= 0))
            throw new ArgumentException("Select one positive feed and one positive speed.");
        var changes = pair.Select(s =>
        {
            var paths = s.Paths(milling);
            if (!exists(paths.ModePath) || !exists(paths.ValuePath))
                throw new InvalidOperationException($"Operation does not support {s.Unit}.");
            return (paths.ModePath, paths.Mode, paths.ValuePath, Value: s.OperationValue(imperial),
                oldMode: getMode(paths.ModePath), oldValue: getValue(paths.ValuePath));
        }).ToArray();
        try
        {
            foreach (var c in changes)
            {
                setMode(c.ModePath, c.Mode);
                setValue(c.ValuePath, c.Value);
            }
            commit();
            foreach (var c in changes)
                if (getMode(c.ModePath) != c.Mode || !SevenDigits.Same(getValue(c.ValuePath), c.Value))
                    throw new InvalidOperationException("ENCY did not retain the selected cutting conditions.");
        }
        catch (Exception failure)
        {
            try
            {
                foreach (var c in changes)
                {
                    setValue(c.ValuePath, c.oldValue);
                    setMode(c.ModePath, c.oldMode);
                }
                commit();
            }
            catch (Exception rollback)
            {
                // An error from ENCY comes in a wrapper whose own text says nothing.
                throw new AggregateException("Check the operation: restoring its original values failed.", failure.GetBaseException(), rollback.GetBaseException());
            }
            throw;
        }
    }
}
