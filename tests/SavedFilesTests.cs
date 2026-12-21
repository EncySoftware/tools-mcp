using ToolsMcp;
using Xunit;

public class SavedFilesTests : IDisposable
{
    [Fact]
    public async Task ConcurrentSavesWithTheSameNameKeepEachPayloadAndExistingPartialFile()
    {
        Directory.CreateDirectory(_folder);
        string partial = Path.Combine(_folder, "Kit.mKit.part");
        File.WriteAllText(partial, "existing");
        var paths = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            SavedFiles.Save(new DownloadedFile("Kit.mKit", [(byte)i]), _folder))));
        Assert.Equal(paths.Length, paths.Distinct().Count());
        for (int i = 0; i < paths.Length; i++)
            Assert.Equal((byte)i, Assert.Single(File.ReadAllBytes(paths[i])));
        Assert.Equal("existing", File.ReadAllText(partial));
    }
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tools-saved-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    [Fact]
    public void SavesUnderTheServersNameInTheFolderGiven()
    {
        string path = SavedFiles.Save(new DownloadedFile("Drills_D1-20.mKit", [1, 2, 3]), _folder);

        Assert.Equal(Path.Combine(_folder, "Drills_D1-20.mKit"), path);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    /** A file the person already has is theirs: a second kit of the same name goes beside it. */
    [Fact]
    public void NeverOverwrites()
    {
        string first = SavedFiles.Save(new DownloadedFile("Kit.mKit", [1]), _folder);
        string second = SavedFiles.Save(new DownloadedFile("Kit.mKit", [2]), _folder);
        string third = SavedFiles.Save(new DownloadedFile("Kit.mKit", [3]), _folder);

        Assert.Equal(Path.Combine(_folder, "Kit (2).mKit"), second);
        Assert.Equal(Path.Combine(_folder, "Kit (3).mKit"), third);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(first));
    }

    /** Names come from the catalogue and from people: Ø, slashes, colons and quotes are all in them. */
    [Fact]
    public void MakesANameSafeForWindowsAndKeepsItsLetters()
    {
        Assert.Equal("Ø10 _ ER16_ _test_.mKit", SavedFiles.Safe("Ø10 / ER16: \"test\".mKit"));
        Assert.Equal("Токарка.mKit", SavedFiles.Safe("Токарка.mKit"));
    }

    [Fact]
    public void ReservedNamesAreEscapedBeforeTheirFirstExtension()
    {
        foreach (var name in new[] { "CON", "con.mKit", "PrN.sc12tool", "aux.data.zip", "NUL", "COM1.stp", "lpt9.png" })
            Assert.Equal("_" + name, SavedFiles.Safe(name));
        Assert.Equal("COM10.mKit", SavedFiles.Safe("COM10.mKit"));
        Assert.Equal("AUXILIARY.stp", SavedFiles.Safe("AUXILIARY.stp"));
    }

    [Fact]
    public void LongNamesLeaveRoomForTheExtensionAndCollisionSuffix()
    {
        var file = new DownloadedFile(new string('m', 300) + ".sc12tool", [1]);
        var first = Path.GetFileName(SavedFiles.Save(file, _folder));
        var second = Path.GetFileName(SavedFiles.Save(file, _folder));
        Assert.Equal(180, first.Length);
        Assert.Equal(180, second.Length);
        Assert.EndsWith(".sc12tool", first);
        Assert.EndsWith(" (2).sc12tool", second);
    }

    [Fact]
    public void LongUnicodeNamesFitTheHostedTemporaryFileWithoutSplittingACharacter()
    {
        string name = string.Concat(Enumerable.Repeat("Фреза🛠", 90)) + ".mKit";
        string safe = SavedFiles.Safe(name);
        Assert.EndsWith(".mKit", safe);
        Assert.True(new System.Text.UTF8Encoding(false, true).GetByteCount(safe + ".part") <= 255);
    }

    [Fact]
    public void DefaultFolderIsEncyToolsInDownloads()
    {
        Assert.EndsWith(Path.Combine("Downloads", "ENCY tools"), SavedFiles.DefaultFolder);
    }

    [Fact]
    public void AHomeFolderIsExpanded()
    {
        string name = "tools-home-" + Guid.NewGuid().ToString("N")[..8];
        string path = SavedFiles.Save(new DownloadedFile("Kit.mKit", [1]), "~/" + name);
        try
        {
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), name, "Kit.mKit"), path);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    /** A relative folder lands inside whatever folder the agent's server runs in - often the person's project. */
    [Fact]
    public void ARelativeFolderIsRefused()
    {
        var e = Assert.Throws<ArgumentException>(() => SavedFiles.Save(new DownloadedFile("Kit.mKit", [1]), "kits/new"));
        Assert.Contains("full path", e.Message);
    }
}
