using System.IO;
using System.Security.Cryptography;

namespace ToolsMcp;

internal static class DrillFileCache
{
    /** A test keeps its files in a folder of its own, never beside the person's. */
    internal static readonly AsyncLocal<string?> InsteadOfAppData = new();

    // The path does not decide which tool this is to ENCY: the site's file names its own origin, and a file that comes from the same
    // cutter or assembly replaces the tool that is in the project, changed or not. The hash keeps identical exports to one file.
    internal static string Store(byte[] bytes)
    {
        var folder = InsteadOfAppData.Value ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EncyToolsCatalog", "drill-files");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(bytes)) + ".sc12tool");
        if (!File.Exists(path))
        {
            string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { /* Another caller completed the same export. */ }
            }
            finally { File.Delete(temporary); }
        }
        using var stored = File.OpenRead(path);
        if (stored.Length != bytes.Length || !SHA256.HashData(stored).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
            throw new IOException("The cached drill file did not match the catalogue export.");
        return path;
    }
}
