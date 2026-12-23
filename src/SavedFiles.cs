using System.Text;

namespace ToolsMcp;

/// <summary>
/// Where kits, libraries and a component's files land on the person's disk: their Downloads,
/// unless they name a folder. Nothing is ever written over: a file they already have is theirs.
/// </summary>
public static class SavedFiles
{
    /** Windows refuses these in a name on every disk; the rest of the world refuses '/'. */
    private static readonly HashSet<char> Invalid =
        new(Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*"));

    public static string DefaultFolder => InsteadOfDownloads.Value
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", Brand.DownloadsFolder);

    /** A test saves into a folder of its own, never into the person's Downloads. */
    internal static readonly AsyncLocal<string?> InsteadOfDownloads = new();

    /// <summary>Writes the file under a free name in the folder (created if missing) and returns its full path.
    /// It goes through a ".part" file, so a write cut short leaves nothing behind that looks like a kit.</summary>
    public static string Save(DownloadedFile file, string? folder)
    {
        return Save(file.FileName, folder, path => { File.WriteAllBytes(path, file.Bytes); return Task.CompletedTask; })
            .GetAwaiter().GetResult();
    }

    public static Task<string> Save(GtcPackage package, string? folder) =>
        Save(package.FileName, folder, path => package.WriteAsync(path, long.MaxValue));

    private static async Task<string> Save(string fileName, string? folder, Func<string, Task> write)
    {
        string dir = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : FolderOf(folder.Trim());
        Directory.CreateDirectory(dir);
        string name = Safe(fileName);
        string part = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await write(part).ConfigureAwait(false);
            // On Unix File.Move can check the destination and then rename in separate operations.
            // Serialize only the final name selection and move across MCP processes.
            using var publishing = new Mutex(false, "EncySoftware.ToolsMcp.PublishDownload");
            try { publishing.WaitOne(); }
            catch (AbandonedMutexException) { } // ownership passes to this writer
            try
            {
                for (int n = 1; ; n++)
                {
                    string path = Path.Combine(dir, n == 1 ? name : FitName(name, $" ({n})"));
                    if (File.Exists(path)) continue;
                    try
                    {
                        File.Move(part, path);
                        return path;
                    }
                    catch (IOException) when (File.Exists(path)) { }
                }
            }
            finally { publishing.ReleaseMutex(); }
        }
        catch
        {
            File.Delete(part);
            throw;
        }
    }

    /// <summary>
    /// A folder the person named: "~" is their home, and anything else must be a full path. A relative one resolved against
    /// the folder the agent's server runs in - often the person's project - and "~/Desktop" made a folder named "~" there
    /// (final review, 2026-10-22).
    /// </summary>
    private static string FolderOf(string folder)
    {
        if (folder == "~" || folder.StartsWith("~/", StringComparison.Ordinal) || folder.StartsWith("~\\", StringComparison.Ordinal))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), folder.Length > 2 ? folder[2..] : "");
        if (!Path.IsPathFullyQualified(folder))
            throw new ArgumentException($@"folder must be a full path, such as C:\Users\you\Desktop, or start with ~ - not '{folder}'");
        return Path.GetFullPath(folder);
    }

    /// <summary>The name with every character a disk refuses replaced by '_', and no trailing dots or spaces,
    /// which Windows strips on its own and then cannot find again.</summary>
    internal static string Safe(string name)
    {
        string safe = new string(name.Select(c => char.IsControl(c) || Invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (safe.Length == 0) return "download";
        // Windows recognises device names even with an extension or multiple dots.
        string first = safe.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (first is "CON" or "PRN" or "AUX" or "NUL"
            || (first.Length == 4 && first[3] is >= '1' and <= '9' && first[..3] is "COM" or "LPT"))
            safe = "_" + safe;
        return FitName(safe, "");
    }

    private static string FitName(string name, string suffix)
    {
        // Leave room for ".part" in the hosted store's 255-byte filename limit
        // and for the underscore it adds to dot-names. Never split a surrogate pair.
        int extra = name.StartsWith('.') ? 1 : 0;
        int chars = 180 - suffix.Length - extra;
        int bytes = 250 - Encoding.UTF8.GetByteCount(suffix) - extra;
        string ext = Path.GetExtension(name);
        if (ext.Length >= chars || Encoding.UTF8.GetByteCount(ext) >= bytes)
            ext = ""; // a suffix longer than the entire budget is part of the name
        chars -= ext.Length;
        bytes -= Encoding.UTF8.GetByteCount(ext);
        int end = 0;
        foreach (var rune in name.AsSpan(0, name.Length - ext.Length).EnumerateRunes())
        {
            if (end + rune.Utf16SequenceLength > chars || rune.Utf8SequenceLength > bytes) break;
            end += rune.Utf16SequenceLength;
            bytes -= rune.Utf8SequenceLength;
        }
        string fitted = (name[..end] + suffix + ext).TrimEnd('.', ' ');
        return fitted.Length == 0 ? "download" : fitted;
    }

}
