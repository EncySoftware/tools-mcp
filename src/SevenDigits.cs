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
}
