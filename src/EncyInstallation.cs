namespace ToolsMcp;

/// <summary>Both the process picker and the worker check the installation before using its IPC DLLs.</summary>
internal static class EncyInstallation
{
    internal const string TrustedExeSetting = "TOOLS_MCP_TRUSTED_ENCY_EXE";
    internal const string Unavailable =
        "Open ENCY under Program Files/ENCY Software, or set " + TrustedExeSetting +
        " in the local MCP environment to the full path of a trusted portable Bin64/ency.exe and restart MCP. " +
        "The installation must include CAMIPC.Helper.dll and CAMIPC.Helper.Cam.dll.";

    // The operator may opt in to one additional installation. No tool parameter can select a DLL directory.
    internal static string? BinDirectory(string executable, string programFiles, string? trustedExe)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\", StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(executable), "ency.exe", comparison))
            return null;

        var bin = Path.GetDirectoryName(Path.GetFullPath(executable));
        if (bin == null || !string.Equals(Path.GetFileName(bin), "Bin64", comparison))
            return null;
        if (Path.IsPathFullyQualified(programFiles) &&
            bin.StartsWith(Path.Combine(programFiles, "ENCY Software") + Path.DirectorySeparatorChar, comparison))
            return bin;

        if (string.IsNullOrWhiteSpace(trustedExe) || !Path.IsPathFullyQualified(trustedExe)
            || !string.Equals(Path.Combine(bin, "ency.exe"), trustedExe.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar), comparison))
            return null;
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(bin)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            return null;
        return bin;
    }

    internal static string? Check(string executable, string programFiles, string? trustedExe)
    {
        var bin = BinDirectory(executable, programFiles, trustedExe);
        if (bin == null || !File.Exists(Path.Combine(bin, "CAMIPC.Helper.dll"))
            || !File.Exists(Path.Combine(bin, "CAMIPC.Helper.Cam.dll")))
            return null;
        return bin;
    }
}
