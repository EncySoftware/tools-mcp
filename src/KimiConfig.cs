using System.Text.Json;
using System.Text.Json.Nodes;

namespace ToolsMcp;

/**
 * Kimi Code reads its MCP servers from `$KIMI_CODE_HOME/mcp.json`, `~/.kimi-code/mcp.json` by default, a file of the same
 * shape as Cursor's. The older Kimi CLI, started by the same `kimi`, keeps its own in `~/.kimi`: whether Kimi Code is on
 * the machine is told by its folder, not by the command.
 *
 * <p>Asked for 2026-12-23: Kimi cannot sign in to the hosted server by its address, so there the local program is the only way.
 */
public static class KimiConfig
{
    public static string DefaultHome =>
        Environment.GetEnvironmentVariable("KIMI_CODE_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kimi-code");

    public static string ConfigPath(string home) => Path.Combine(home, "mcp.json");

    /** The key of an entry that says how long a call of its server may take, in milliseconds: without it Kimi gives 60 seconds. */
    internal const string TimeoutKey = "toolTimeoutMs";

    /** The time a call of this server is to have in Kimi: a write into the open project waits up to 30 minutes for a person. */
    internal static int TimeoutMs => (int)LiveBatchWorker.ClientLimit.TotalMilliseconds;

    /** The line of the entry, as the person reads it. */
    internal static string ToolTimeout => $"\"{TimeoutKey}\": {TimeoutMs}";

    /** Whether the server is there as a program to start; an address under its name is one Kimi cannot sign in to. */
    public static bool StartsServer(string home, string name)
    {
        string path = ConfigPath(home);
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["mcpServers"]?[name]?["command"] != null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            return false; // a broken file counts as a missing entry
        }
    }
}
