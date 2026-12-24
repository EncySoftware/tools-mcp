using System.Text;
using System.Text.RegularExpressions;

namespace ToolsMcp;

/**
 * Codex — the CLI, the IDE extension and the app alike — reads its MCP servers from one TOML file,
 * `$CODEX_HOME/config.toml`, `~/.codex/config.toml` by default. It is the author's file and holds
 * their own settings, so ours is appended as one table and the rest is never rewritten; a server
 * already there under our name, in any TOML spelling, gets no more than the time a call may take.
 * A file that no table can be added to is left as it is, and so is one that is no TOML or not UTF-8.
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
    internal static string ToolTimeout => $"tool_timeout_sec = {(int)LiveBatchWorker.ClientLimit.TotalSeconds}";

    public enum Change { Added, None, TimeoutAdded, TimeoutToAdd, TimeoutNotWritten, ByHand, Broken, NotUtf8 }

    /** The table of the servers, however its name is written. */
    private const string Servers = @"(?:""mcp_servers""|'mcp_servers'|mcp_servers)";

    /**
     * `[mcp_servers.ency-tools]`, a dotted `mcp_servers.ency-tools.command = …`, `ency-tools = { … }` under `[mcp_servers]`,
     * or an entry of `mcp_servers = { … }`.
     */
    public static bool HasServer(string toml, string name)
    {
        string n = Regex.Escape(name);
        if (Regex.IsMatch(toml, $@"(?m)^[ \t]*\[[ \t]*{Servers}[ \t]*\.[ \t]*(""{n}""|'{n}'|{n})[ \t]*\]")) return true;
        if (Regex.IsMatch(toml, $@"(?m)^[ \t]*{Servers}[ \t]*\.[ \t]*(""{n}""|'{n}'|{n})[ \t]*[.=]")) return true;
        var table = Regex.Match(toml, $@"(?ms)^[ \t]*\[[ \t]*{Servers}[ \t]*\][^\n]*\n(.*?)(?=^[ \t]*\[|\z)");
        if (table.Success && Regex.IsMatch(table.Groups[1].Value, $@"(?m)^[ \t]*(""{n}""|'{n}'|{n})[ \t]*[.=]")) return true;
        return OwnLines(toml, out _) is { } lines && ServersValue(toml, lines) is int at && Entries(toml, at).Any(e => e.Key[0] == name);
    }

    /** Decoded and encoded byte for byte, a mark at the start included: anything else would lose letters when written back. */
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    /**
     * Adds the server, or to a server that is there already the time a call may take, and says what was done. Where the file
     * is no TOML, `line` is the line that shows it.
     */
    public static Change Ensure(string home, string name, string command, out int line)
    {
        line = 0;
        string path = ConfigPath(home);
        byte[] bytes = File.Exists(path) ? File.ReadAllBytes(path) : [];
        string text;
        try { text = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) // Codex reads UTF-8 only, and ours, if it is there, is all that can be said of
        {
            return HasServer(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), name) ? Change.TimeoutToAdd : Change.NotUtf8;
        }
        int mark = text.StartsWith('\uFEFF') ? 1 : 0;
        string toml = text[mark..];
        if (HasServer(toml, name)) return AddTimeout(path, text, mark, name);
        if (OwnLines(toml, out int at) is not { } lines)
        {
            line = 1 + toml.AsSpan(0, at).Count('\n');
            return Change.Broken;
        }
        if (!TakesTable(toml, lines)) return Change.ByHand;

        // Keep the file's own line endings: Codex reads either, a diff of the author's file should not.
        string nl = toml.Contains("\r\n") ? "\r\n" : "\n";
        var sb = new StringBuilder(text);
        if (toml.Length > 0)
        {
            if (!toml.EndsWith('\n')) sb.Append(nl);
            sb.Append(nl);
        }
        sb.Append($"[mcp_servers.{name}]{nl}command = \"{command}\"{nl}{ToolTimeout}{nl}");

        Directory.CreateDirectory(home);
        File.WriteAllBytes(path, Utf8.GetBytes(sb.ToString()));
        return Change.Added;
    }

    /**
     * A table of ours that names no time of its own gets one, in a line after its header. Nothing else in the file changes;
     * where that is not certain, or ours is written some other way, the file is left alone.
     */
    private static Change AddTimeout(string path, string text, int mark, string name)
    {
        string toml = text[mark..], n = Regex.Escape(name);

        var lines = OwnLines(toml, out _);
        if (lines == null) return Change.TimeoutToAdd;
        var header = new Regex($@"\G[ \t]*\[[ \t]*{Servers}[ \t]*\.[ \t]*(""{n}""|'{n}'|{n})[ \t]*\]");
        int at = lines.FindIndex(line => header.IsMatch(toml, line));
        if (at < 0 && ServersValue(toml, lines) is int servers) // `mcp_servers = { … }`: the time stands in our entry there
            return Entries(toml, servers).Any(e => e.Key[0] == name && NamesTime(toml, e)) ? Change.None : Change.TimeoutToAdd;
        if (at < 0) // an inline table or dotted keys: our name is the key that begins the line, not a part of another's
            return Regex.IsMatch(toml, $@"(?m)^[ \t]*({Servers}[ \t]*\.[ \t]*)?(""{n}""|'{n}'|{n})[ \t]*[.=][^#\r\n]*tool_timeout_sec")
                ? Change.None : Change.TimeoutToAdd;
        var key = new Regex(@"\G[ \t]*(""tool_timeout_sec""|'tool_timeout_sec'|tool_timeout_sec)[ \t]*[.=]");
        var table = new Regex(@"\G[ \t]*\[");
        for (int i = at + 1; i < lines.Count && !table.IsMatch(toml, lines[i]); i++)
            if (key.IsMatch(toml, lines[i])) return Change.None;

        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        int after = at + 1 < lines.Count ? lines[at + 1] : toml.Length;
        string added = (after == toml.Length && !toml.EndsWith('\n') ? nl : "") + ToolTimeout + nl;
        try { File.WriteAllBytes(path, Utf8.GetBytes(text.Insert(mark + after, added))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Change.TimeoutNotWritten; }
        return Change.TimeoutAdded;
    }

    /**
     * Whether a `[mcp_servers.…]` table can follow what the file holds. `mcp_servers` written as a value or as an array of
     * tables takes none: a table added after either would cost the person all their settings, as Codex reads none of a file
     * that is no TOML.
     */
    private static bool TakesTable(string toml, List<int> lines)
    {
        if (ServersValue(toml, lines) != null) return false;
        var array = new Regex($@"\G[ \t]*\[\[[ \t]*{Servers}[ \t]*\]\]");
        return !lines.Any(line => array.IsMatch(toml, line));
    }

    /** Where the value of `mcp_servers = …` begins, the one key written before the first table, or null. */
    private static int? ServersValue(string toml, List<int> lines)
    {
        var table = new Regex(@"\G[ \t]*\[");
        var key = new Regex($@"\G[ \t]*{Servers}[ \t]*=[ \t]*");
        foreach (int line in lines)
        {
            if (table.IsMatch(toml, line)) break;
            var found = key.Match(toml, line);
            if (found.Success) return found.Index + found.Length;
        }
        return null;
    }

    /** A key in an inline table, dotted parts and quoted ones alike, up to its value. */
    private static readonly Regex Key = new(
        @"\G(?<part>""(?:[^""\\\r\n]|\\.)*""|'[^'\r\n]*'|[A-Za-z0-9_-]+)(?:[ \t]*\.[ \t]*(?<part>""(?:[^""\\\r\n]|\\.)*""|'[^'\r\n]*'|[A-Za-z0-9_-]+))*[ \t]*=[ \t]*");

    /** The entries of the inline table that opens at `open`, at its own level: each key and where its value begins. */
    private static IEnumerable<(string[] Key, int Value)> Entries(string toml, int open)
    {
        if (open >= toml.Length || toml[open] != '{') yield break;
        int depth = 0;
        bool next = false; // a key comes next
        for (int i = open; i < toml.Length; i++)
        {
            char c = toml[i];
            if (c == '#') { while (i + 1 < toml.Length && toml[i + 1] != '\n') i++; continue; }
            if (next && !char.IsWhiteSpace(c))
            {
                next = false;
                var found = Key.Match(toml, i);
                if (found.Success)
                {
                    yield return (found.Groups["part"].Captures.Select(part => part.Value.Trim('"', '\'')).ToArray(), found.Index + found.Length);
                    i = found.Index + found.Length - 1;
                    continue;
                }
            }
            if (c is '"' or '\'') { i = StringEnd(toml, i); if (i < 0) yield break; }
            else if (c is '[' or '{') next = ++depth == 1;
            else if (c is ']' or '}') { if (--depth == 0) yield break; }
            else if (c == ',') next = depth == 1;
        }
    }

    /** Whether our entry of `mcp_servers = { … }` names the time, inside its own table or as a dotted key. */
    private static bool NamesTime(string toml, (string[] Key, int Value) entry) =>
        entry.Key.Length > 1 ? entry.Key[1] == "tool_timeout_sec"
            : Entries(toml, entry.Value).Any(e => e.Key[0] == "tool_timeout_sec");

    /** The last character of the string that opens at `start`, or -1 where it does not close. */
    private static int StringEnd(string toml, int start)
    {
        char mark = toml[start];
        int length = string.CompareOrdinal(toml, start, new string(mark, 3), 0, 3) == 0 ? 3 : 1;
        string end = new(mark, length);
        for (int i = start + length; i < toml.Length; i++)
        {
            if (mark == '"' && toml[i] == '\\') i++;
            else if (string.CompareOrdinal(toml, i, end, 0, length) == 0)
            {
                int last = i + length - 1;
                // a string of several lines may end in one or two marks of its own before the ones that close it
                for (int own = 0; length == 3 && own < 2 && last + 1 < toml.Length && toml[last + 1] == mark; own++) last++;
                return last;
            }
            else if (length == 1 && toml[i] == '\n') return -1;
        }
        return -1;
    }

    /**
     * Where the lines begin that stand outside every string, array and inline table: only such a line can be a table's header
     * or a key. Null where the text does not close what it opens, or closes what it did not: `broken` is where that shows.
     */
    private static List<int>? OwnLines(string toml, out int broken)
    {
        var lines = new List<int>();
        var open = new Stack<int>(); // where each bracket that is not closed yet stands
        broken = -1;
        for (int i = 0; i < toml.Length; i++)
        {
            if ((i == 0 || toml[i - 1] == '\n') && open.Count == 0) lines.Add(i);
            char c = toml[i];
            if (c is '"' or '\'')
            {
                int end = StringEnd(toml, i);
                if (end < 0) { broken = i; return null; }
                i = end;
            }
            else if (c == '#') { while (i + 1 < toml.Length && toml[i + 1] != '\n') i++; }
            else if (c is '[' or '{') open.Push(i);
            else if (c is ']' or '}' && !open.TryPop(out _)) { broken = i; return null; }
        }
        if (open.Count == 0) return lines;
        broken = open.Last(); // the outermost of them
        return null;
    }
}
