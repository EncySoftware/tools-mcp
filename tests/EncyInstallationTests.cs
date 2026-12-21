using ToolsMcp;
using Xunit;

public class EncyInstallationTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "EncyInstallationTests");
    private static readonly string Programs = Path.Combine(Root, "Program Files");
    private static readonly string Portable = Path.Combine(Root, "Portable ENCY", "Bin64", "ency.exe");

    [Fact]
    public void InstalledEncyStillWorksWithOrWithoutAnExtraInstallation()
    {
        var bin = Path.Combine(Programs, "ENCY Software", "ENCY 3", "Bin64");
        var exe = Path.Combine(bin, "ENCY.EXE");
        Assert.Equal(bin, EncyInstallation.BinDirectory(exe, Programs, null));
        Assert.Equal(bin, EncyInstallation.BinDirectory(exe, Programs, Portable));
        Assert.Null(EncyInstallation.BinDirectory(
            Path.Combine(Programs, "ENCY Software Old", "Bin64", "ency.exe"), Programs, null));
        Assert.Null(EncyInstallation.BinDirectory(
            Path.Combine(Programs, "ENCY Software", "..", "unrelated", "Bin64", "ency.exe"), Programs, null));
    }

    [Fact]
    public void PortableTrustNamesExactlyOneExecutable()
    {
        Assert.Null(EncyInstallation.BinDirectory(Portable, Programs, null));
        Assert.Null(EncyInstallation.BinDirectory(Portable, Programs, Path.GetDirectoryName(Portable)));
        Assert.Null(EncyInstallation.BinDirectory(Portable, Programs, Path.Combine("Bin64", "ency.exe")));
        var other = Path.Combine(Root, "Other", "Bin64", "ency.exe");
        Assert.Null(EncyInstallation.BinDirectory(other, Programs, Portable));
        Assert.Null(EncyInstallation.BinDirectory(Portable, Programs, Portable + ";" + other));
        Assert.Null(EncyInstallation.BinDirectory(@"\\server\share\Bin64\ency.exe", Programs, @"\\server\share\Bin64\ency.exe"));
        Assert.Equal(Path.GetDirectoryName(Portable), EncyInstallation.BinDirectory(Portable, Programs, Portable.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("Bin32", "ency.exe")]
    [InlineData("Bin64", "another.exe")]
    [InlineData("Bin64", "ency.exe.bak")]
    public void AnExplicitPathCannotChangeTheRequiredLayout(string directory, string name)
    {
        var exe = Path.Combine(Root, directory, name);
        Assert.Null(EncyInstallation.BinDirectory(exe, Programs, exe));
    }

    [Fact]
    public void DiscoveryAndWorkerRequireBothHelpers()
    {
        var temp = Directory.CreateTempSubdirectory("tools-mcp-");
        try
        {
            var bin = temp.CreateSubdirectory("Bin64").FullName;
            var exe = Path.Combine(bin, "ency.exe");
            File.WriteAllBytes(exe, []);
            Assert.Null(EncyInstallation.Check(exe, Programs, exe));
            File.WriteAllBytes(Path.Combine(bin, "CAMIPC.Helper.dll"), []);
            Assert.Null(EncyInstallation.Check(exe, Programs, exe));
            File.WriteAllBytes(Path.Combine(bin, "CAMIPC.Helper.Cam.dll"), []);
            Assert.Null(EncyInstallation.Check(exe, Programs, null));
            Assert.Equal(bin, EncyInstallation.Check(exe, Programs, exe));
        }
        finally { temp.Delete(true); }
    }
}
