namespace ToolsMcp;

internal static class InstalledDrillPoint
{
    internal static bool IsStandardDrill(string type)
    {
        string name = type.Split('.').Last();
        return name.Equals("Drill", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("DrillMill", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a drill of this diameter is one for a hole of that one, both in mm. Makers write the sizes in inches as they
    /// round them: for 21/64 in, 8.334375 mm in ENCY, the catalogues have 8.33, 8.3312 and 8.334 mm. Below 1 mm drills come
    /// in steps of 0.005 mm, which stay sizes of their own. The site searches by the same rule, so a drill it lists for a
    /// hole is one for that hole here too. Of drills only: a mill has to go into its slot.
    /// </summary>
    internal static bool IsHoleSize(double drillMm, double holeMm) =>
        Math.Abs(drillMm - holeMm) <= (holeMm < 1 ? 0.003 : 0.005) + 1e-9;

    // The ENCY drill template stores Angle in degrees, 120° when a kit set none: the catalogue's SIG or Point angle
    // comes first. Read only keys advertised by this component.
    internal static double? ReadAngle(IReadOnlyList<string> keys, Func<string, double> read)
    {
        foreach (string alias in new[] { "SIG", "Point angle", "Angle" })
        {
            string? key = keys.FirstOrDefault(k => k.Equals(alias, StringComparison.OrdinalIgnoreCase));
            if (key == null) continue;
            double degrees = read(key);
            if (ValidAngle(degrees)) return degrees;
        }
        return null;
    }

    /// <summary>ENCY's drill template answers half the overall length as the working length when a kit gave none.</summary>
    internal static bool TemplateReach(double workingLength, double length) =>
        double.IsFinite(length) && length > 0 && SevenDigits.Same(workingLength, length / 2);

    internal static bool ValidAngle(double? degrees) => degrees is > 0 and <= 180;

    internal static double? RequiredDepth(double diameter, double depth, double breakthrough, double? degrees)
    {
        if (!ValidAngle(degrees)) return null;
        double point = degrees == 180 ? 0 : diameter / (2 * Math.Tan(Math.PI * degrees!.Value / 360));
        return depth + breakthrough + point;
    }
}
