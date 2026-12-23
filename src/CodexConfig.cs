using System.Text;
using System.Text.RegularExpressions;

namespace ToolsMcp;

/**
 * Codex — the CLI, the IDE extension and the app alike — reads its MCP servers from one TOML file,
 * `$CODEX_HOME/config.toml`, `~/.codex/config.toml` by default. It is the author's file and holds
 * their own settings, so ours is appended as one table and the rest is never rewritten; a server
 * already there under our name, in any TOML spelling, gets no more than the time a call may take.
 *
 * <p>Asked for 2026-10-02: Codex could not add the server itself — its sandbox would not let it
 * open its own config.toml — and `setup` only knew Cursor and Claude Code.
 */
public static class CodexConfig
{
    public static string DefaultHome =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    public static string ConfigPath(string home) => Path.Combine(home, "config.toml");

    /**
     * The time a call of this server is to have in Codex: a write into the open project waits up to 30 minutes for the
     * person's answer in its window, and Codex's own limit is 60 seconds.
     */
    internal static string ToolTimeout => $"tool_timeout_sec = {(int)LiveBatchWorker.OperatorLimit.TotalSeconds + 60}";

    public enum Change { Added, None, TimeoutAdded, TimeoutToAdd }

    /** `[mcp_servers.ency-tools]`, a dotted `mcp_servers.ency-tools.command = …`, or `ency-tools = { … }` under `[mcp_servers]`. */
    public static bool HasServer(string toml, string name)
    {
        string n = Regex.Escape(name);
        if (Regex.IsMatch(toml, $@"(?m)^[ \t]*\[[ \t]*mcp_servers[ \t]*\.[ \t]*(""{n}""|'{n}'|{n})[ \t]*\]")) return true;
        if (Regex.IsMatch(toml, $@"(?m)^[ \t]*mcp_servers[ \t]*\.[ \t]*(""{n}""|'{n}'|{n})[ \t]*[.=]")) return true;
        var table = Regex.Match(toml, @"(?ms)^[ \t]*\[[ \t]*mcp_servers[ \t]*\][^\n]*\n(.*?)(?=^[ \t]*\[|\z)");
        return table.Success
               && Regex.IsMatch(table.Groups[1].Value, $@"(?m)^[ \t]*(""{n}""|'{n}'|{n})[ \t]*[.=]");
    }

    /** Adds the server, or to a server that is there already the time a call may take, and says what was done. */
    public static Change Ensure(string home, string name, string command)
    {
        string path = ConfigPath(home);
        string text = File.Exists(path) ? File.ReadAllText(path) : "";
        if (HasServer(text, name)) return AddTimeout(path, name);

        // Keep the file's own line endings: Codex reads either, a diff of the author's file should not.
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var sb = new StringBuilder(text);
        if (text.Length > 0)
        {
            if (!text.EndsWith('\n')) sb.Append(nl);
            sb.Append(nl);
        }
        sb.Append($"[mcp_servers.{name}]{nl}command = \"{command}\"{nl}{ToolTimeout}{nl}");

        Directory.CreateDirectory(home);
        File.WriteAllText(path, sb.ToString());
        return Change.Added;
    }

    /**
     * A table of ours that names no time of its own gets one, in a line after its header. Nothing else in the file changes;
     * where that is not certain, or ours is written some other way, the file is left alone.
     */
    private static Change AddTimeout(string path, string name)
    {
        var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        string text;
        // decoded and encoded byte for byte, a mark at its start included: anything else would lose letters when written back
        try { text = utf8.GetString(File.ReadAllBytes(path)); }
        catch (DecoderFallbackException) { return Change.TimeoutToAdd; }
        int mark = text.StartsWith('\uFEFF') ? 1 : 0;
        string toml = text[mark..], n = Regex.Escape(name);

        var lines = OwnLines(toml);
        if (lines == null) return Change.TimeoutToAdd;
        var header = new Regex($@"\G[ \t]*\[[ \t]*mcp_servers[ \t]*\.[ \t]*(""{n}""|'{n}'|{n})[ \t]*\]");
        int at = lines.FindIndex(line => header.IsMatch(toml, line));
        if (at < 0) // an inline table or dotted keys: our name is the key that begins the line, not a part of another's
            return Regex.IsMatch(toml, $@"(?m)^[ \t]*(mcp_servers[ \t]*\.[ \t]*)?(""{n}""|'{n}'|{n})[ \t]*[.=][^#\r\n]*tool_timeout_sec")
                ? Change.None : Change.TimeoutToAdd;
        var key = new Regex(@"\G[ \t]*(""tool_timeout_sec""|'tool_timeout_sec'|tool_timeout_sec)[ \t]*[.=]");
        var table = new Regex(@"\G[ \t]*\[");
        for (int i = at + 1; i < lines.Count && !table.IsMatch(toml, lines[i]); i++)
            if (key.IsMatch(toml, lines[i])) return Change.None;

        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        int after = at + 1 < lines.Count ? lines[at + 1] : toml.Length;
        string added = (after == toml.Length && !toml.EndsWith('\n') ? nl : "") + ToolTimeout + nl;
        File.WriteAllBytes(path, utf8.GetBytes(text.Insert(mark + after, added)));
        return Change.TimeoutAdded;
    }

    /**
     * Where the lines begin that stand outside every string, array and inline table: only such a line can be a table's header
     * or a key. Null where the text does not close what it opens.
     */
    private static List<int>? OwnLines(string toml)
    {
        var lines = new List<int>();
        string quote = ""; // what ends the string the scan is in
        int depth = 0;
        for (int i = 0; i < toml.Length; i++)
        {
            if ((i == 0 || toml[i - 1] == '\n') && quote.Length == 0 && depth == 0) lines.Add(i);
            char c = toml[i];
            if (quote.Length > 0)
            {
                if (c == '\\' && quote[0] == '"') i++;
                else if (string.CompareOrdinal(toml, i, quote, 0, quote.Length) == 0) { i += quote.Length - 1; quote = ""; }
                else if (c == '\n' && quote.Length == 1) return null;
            }
            else if (c is '"' or '\'')
            {
                quote = new string(c, string.CompareOrdinal(toml, i, new string(c, 3), 0, 3) == 0 ? 3 : 1);
                i += quote.Length - 1;
            }
            else if (c == '#') { while (i + 1 < toml.Length && toml[i + 1] != '\n') i++; }
            else if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
        }
        return quote.Length == 0 && depth == 0 ? lines : null;
    }
}
