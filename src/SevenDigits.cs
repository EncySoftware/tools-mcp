namespace ToolsMcp;

/// <summary>
/// ENCY's interface passes a number as text with seven digits, in the units of the project and both ways. It comes out up to half a unit
/// of the seventh digit off: 5e-7 of a number that begins with a 1, less of any other.
/// </summary>
internal static class SevenDigits
{
    /// <summary>How far from a number another one can be that stands for the same. Both may have gone through the interface.</summary>
    internal static double Slack(double value) => Math.Abs(value) * 1e-6;

    internal static bool Same(double passed, double value) => Math.Abs(passed - value) <= Slack(value);

    /// <summary>
    /// The distance between two numbers that came through the interface. It is no more exact than the larger of them, so it ends where that one does:
    /// from 3.1 to -17.3 are 20.4, and not 20.400000000000002.
    /// </summary>
    internal static double Distance(double from, double to)
    {
        double larger = Math.Max(Math.Abs(from), Math.Abs(to));
        return larger == 0 || !double.IsFinite(larger) ? from - to
            : Math.Round(from - to, Math.Clamp(6 - (int)Math.Floor(Math.Log10(larger)), 0, 15));
    }

    /// <summary>
    /// A number of an inch project in metric units. 6.8 mm come out as 0.2677165 in, and those are 6.7999991 mm: of all the numbers
    /// that the seven digits can stand for, the shortest is meant.
    /// </summary>
    internal static double Metric(double passed, double factor)
    {
        double exact = passed * factor;
        if (factor == 1 || passed == 0 || !double.IsFinite(exact)) return exact;
        double half = Math.Pow(10, Math.Floor(Math.Log10(Math.Abs(passed))) - 6) / 2 * factor;
        int decimals = 0;
        while (decimals < 15 && Math.Abs(Math.Round(exact, decimals) - exact) > half) decimals++;
        return Math.Round(exact, decimals);
    }
}
