using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ToolsMcp;

/**
 * `tools-mcp setup` wires this server into the person's editor and signs them in, so getting started is two commands
 * (install, setup) instead of hand-editing JSON and remembering `login`.
 *
 * Cursor's config is shared with every other MCP server the person uses, so the file is merged, never rewritten.
 * Claude Code is registered through its own CLI when that CLI is present, and Codex through its config.toml when
 * Codex is on the machine ({@link CodexConfig}). The same as dmc-mcp's setup, which these were taken from.
 * Kimi has a file like Cursor's and is added to it when Kimi is on the machine ({@link KimiConfig}).
 */
public static class SetupCommand
{
    public const string ServerName = Brand.McpServerName;
    public const string Command = Brand.Cli;

    public static string DefaultCursorConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cursor", "mcp.json");

    public static async Task<int> Run(string cursorConfigPath, string codexHome, string kimiHome, IProcessRunner proc,
                                     Func<bool> hasLogin, Func<Task<int>> login,
                                     bool noLogin, Action<string> write)
    {
        // the editors by whether the server is set up in them now: the last line names them
        List<string> done = [], failed = [];
        void Count(string client, bool ok) => (ok ? done : failed).Add(client);

        // ---- Cursor: where its file cannot be taken, the other editors are set up all the same
        bool cursor = SetUpJson("Cursor", cursorConfigPath, kimi: false, write);
        Count("Cursor", cursor);

        // ---- Claude Code (optional; its CLI owns its own config)
        var version = await proc.Run("claude", "--version");
        if (version.Ok)
        {
            // --scope user: without it Claude Code remembers the server only for the folder setup ran in
            // (found in dmc-mcp, 2026-09-16).
            var add = await proc.Run("claude", $"mcp add --scope user {ServerName} -- {Command}");
            // its CLI will not add a name it has already: whose entry that is, only the CLI can say
            var (said, ok) = add.Ok ? ($"{ServerName} registered", true)
                : (add.StdErr + add.StdOut).Contains($"{ServerName} already exists") ? await AlreadyInClaude(proc)
                : ($"could not register ({add.StdErr.Trim()}) - add it manually with "
                   + $"`claude mcp add --scope user {ServerName} -- {Command}`", false);
            write($"Claude Code: {said}");
            Count("Claude Code", ok);
        }

        // ---- Codex (optional): only when it is on the machine - its folder, or its CLI on PATH
        if (Directory.Exists(codexHome) || (await proc.Run("codex", "--version")).Ok)
        {
            string codexConfig = CodexConfig.ConfigPath(codexHome);
            try
            {
                string there = $"Codex: {ServerName} is already configured in {codexConfig}";
                var change = CodexConfig.Ensure(codexHome, ServerName, Command, out int line);
                write(change switch
                {
                    CodexConfig.Change.Added => $"Codex: {ServerName} added to {codexConfig}",
                    CodexConfig.Change.TimeoutAdded => $"{there}; {CodexConfig.ToolTimeout} added, so that Codex waits while you approve "
                                                       + "a change in the window that asks you",
                    CodexConfig.Change.TimeoutToAdd => $"{there}. Add {CodexConfig.ToolTimeout} to it yourself: by default Codex gives a call "
                                                       + "60 seconds, too short to approve a change in the window that asks you",
                    CodexConfig.Change.TimeoutNotWritten => $"{there}, but the file could not be written: add {CodexConfig.ToolTimeout} to its "
                        + "table yourself, as by default Codex gives a call 60 seconds, too short to approve a change in the window that asks you",
                    CodexConfig.Change.ByHand => $"Codex: {codexConfig} was left as it is, it cannot take a table of its own for "
                        + $"{ServerName} - add {ServerName} = {{ command = \"{Command}\", {CodexConfig.ToolTimeout} }} to its mcp_servers yourself",
                    CodexConfig.Change.Broken => $"Codex: {codexConfig} is not valid TOML (a string or bracket on line {line} has no "
                        + "match) - it was left as it is. Fix it and run setup again.",
                    CodexConfig.Change.NotUtf8 => $"Codex: {codexConfig} is not UTF-8, which Codex cannot read - it was left as it is. "
                        + $"Save it as UTF-8, then run setup again or add [mcp_servers.{ServerName}] with command = \"{Command}\" and "
                        + $"{CodexConfig.ToolTimeout} yourself.",
                    _ => there,
                });
                Count("Codex", change is not (CodexConfig.Change.ByHand or CodexConfig.Change.Broken or CodexConfig.Change.NotUtf8));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                write($"Codex: could not write {codexConfig} ({e.Message}) - add it manually with `codex mcp add {ServerName} -- {Command}` "
                      + $"where it is not there yet, and {CodexConfig.ToolTimeout} in its table");
                Count("Codex", false);
            }
        }

        // ---- Kimi (optional): only when it is on the machine
        if (Directory.Exists(kimiHome)) Count("Kimi", SetUpJson("Kimi", KimiConfig.ConfigPath(kimiHome), kimi: true, write));

        // ---- sign-in: setup is the one moment the person is at a terminal
        if (!noLogin && !hasLogin())
        {
            write("");
            write("One more thing: sign in to tools.encycam.com with the same account as the site (in the browser; "
                  + "the password is not stored).");
            int code = await login();
            if (code != 0) return code;
        }

        write("");
        write(LastLine(done, failed));
        return cursor ? 0 : 1;
    }

    /**
     * The entry Claude Code has under our name already is the person's and stays as it is: what to say of it, and whether it
     * is this program. `claude mcp get` shows the one Claude Code starts in this folder, with its scope and a "Command:" or
     * a "URL:" line; one of the folder, local or of its .mcp.json, takes the place of the user's there.
     */
    private static async Task<(string Said, bool Ours)> AlreadyInClaude(IProcessRunner proc)
    {
        var got = await proc.Run("claude", $"mcp get {ServerName}");
        string Line(string key) => Regex.Match(got.StdOut, $@"(?m)^[ \t]*{key}:[ \t]*(\S.*?)\s*$").Groups[1].Value;
        string command = Line("Command"), address = Line("URL");
        // by name or by path, as the person or another installer wrote it
        if (Path.GetFileNameWithoutExtension(command.Replace('\\', '/')).Equals(Command, StringComparison.OrdinalIgnoreCase))
            return ($"{ServerName} is already registered", true);
        if (command == "" && address == "")
            return ($"{ServerName} is registered already, but what it starts could not be read - it was left as it is. "
                    + $"`claude mcp get {ServerName}` shows it.", false);
        string starts = $"{command} {Line("Args")}".TrimEnd();
        string what = command == "" ? $"is for the address {address}" : $"starts {starts}";
        string left = $"{what}, not the {Command} program - it was left as it is.";
        // "Scope: User config (...)": the word ahead is what `claude mcp remove -s` takes, where it takes one
        string scope = Line("Scope").Split(' ')[0].ToLowerInvariant();
        string remove = $"`claude mcp remove {ServerName} -s {scope}`";
        string shared = scope == "project" ? ", which edits the .mcp.json that others of the project get too," : "";
        return (scope switch
        {
            "user" => $"{ServerName} is registered already and {left} To register the program instead, remove that entry with "
                      + $"{remove} and run setup again.",
            "local" or "project" => $"in this folder a {scope} entry of {ServerName} takes the place of your user one and {left} "
                                    + $"Remove it with {remove} here{shared} and run setup again.",
            _ => $"{ServerName} is registered already and {left} `claude mcp get {ServerName}` shows which entry that is.",
        }, false);
    }

    /** "Done" where nothing failed. Else what was set up and what was not, by the names used above. */
    private static string LastLine(List<string> done, List<string> failed)
    {
        const string picks = "so it picks the server up, then ask it to find a tool.";
        if (failed.Count == 0) return "Done - restart your editor " + picks;
        string not = $"Not set up: {string.Join(", ", failed)} - see above.";
        return done.Count == 0 ? not : $"Set up: {string.Join(", ", done)}. {not} Restart your editor {picks}";
    }

    /** What the other entries hold stays readable: `&` in an address and Cyrillic in a path are not turned into codes. */
    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /** Written back as UTF-8, the letters of another code page would be lost: such a file is not read at all. */
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /**
     * Sets the server up in an `mcp.json`, the file of Cursor and of Kimi, and says what was done there, or why nothing was:
     * false then. What setup cannot keep as it is, it leaves alone.
     */
    private static bool SetUpJson(string client, string path, bool kimi, Action<string> write)
    {
        try
        {
            write($"{client}: {AddToJson(path, kimi)}");
            return true;
        }
        catch (DecoderFallbackException) // an ArgumentException too, so ahead of those
        {
            write($"{client}: {path} is not UTF-8. Save it as UTF-8 and run setup again - it was left untouched.");
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            write($"{client}: {path} is not valid JSON ({e.Message}). Fix or delete it and run setup again - it was left untouched.");
        }
        catch (InvalidDataException e)
        {
            write($"{client}: {e.Message}. Fix or remove it and run setup again - the file was left untouched.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            string entry = $"\"command\": \"{Command}\"" + (kimi ? ", " + KimiConfig.ToolTimeout : "");
            write($"{client}: could not write {path} ({e.Message}) - make its {ServerName} entry {{{entry}}} by hand, "
                  + "keeping the other keys of yours in it, such as \"env\", \"disabled\" or \"cwd\".");
        }
        return false;
    }

    /**
     * Merges the server into the file and says what was done. Another command under our name, or an address, gives way to the
     * program. Kimi's entry also names the time a call may take ({@link KimiConfig}; Cursor has no such setting): ours gets it
     * where it has none, a value that is there stays.
     */
    private static string AddToJson(string path, bool kimi)
    {
        byte[]? read = File.Exists(path) ? File.ReadAllBytes(path) : null;
        // the mark of UTF-8 that a file begins with stays in what is written back
        bool mark = read != null && read.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var root = read != null
            ? JsonNode.Parse(StrictUtf8.GetString(read).TrimStart('\uFEFF')) as JsonObject
              ?? throw new JsonException("not a JSON object")
            : new JsonObject();
        if (root["mcpServers"] is not JsonObject servers)
        {
            if (root["mcpServers"] != null) throw new InvalidDataException($"mcpServers in {path} is not an object");
            root["mcpServers"] = servers = new JsonObject();
        }

        var before = servers[ServerName] as JsonObject;
        if (before == null && servers[ServerName] != null) throw new InvalidDataException($"{ServerName} in {path} is not an object");

        void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToJsonString(Readable), new UTF8Encoding(mark));
        }

        if (before?["command"]?.ToString() == Command)
        {
            string there = $"{ServerName} is already configured in {path}";
            if (!kimi || before.ContainsKey(KimiConfig.TimeoutKey)) return there;
            before[KimiConfig.TimeoutKey] = KimiConfig.TimeoutMs;
            // the server is set up without the time too: a file that cannot be written costs only that
            try { Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"{there}, but the file could not be written: add {KimiConfig.ToolTimeout} to its entry yourself, as by "
                       + "default Kimi gives a call 60 seconds, too short to approve a change in the window that asks you";
            }
            return $"{there}; {KimiConfig.ToolTimeout} added, so that Kimi waits while you approve a change in the window that asks you";
        }

        string? was = (before?["url"] ?? before?["command"])?.ToString();
        // What the person set beside another command stays: the env, where writes may be switched on, what they switched
        // off. Only args and cwd were that command's. An entry for an address has nothing to keep.
        var entry = before;
        if (entry == null || entry["url"] != null) servers[ServerName] = entry = new JsonObject();
        entry.Remove("args");
        entry.Remove("cwd");
        entry["command"] = Command;
        if (kimi && !entry.ContainsKey(KimiConfig.TimeoutKey)) entry[KimiConfig.TimeoutKey] = KimiConfig.TimeoutMs;
        Save();
        return was != null
            ? $"{ServerName} in {path} now starts {Command} instead of {was}"
            : $"{ServerName} added to {path}";
    }
}
