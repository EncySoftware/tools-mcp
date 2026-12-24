using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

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
        // ---- Cursor
        try
        {
            write("Cursor: " + AddToJson(cursorConfigPath));
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            write(NotJson(cursorConfigPath, e));
            return 1;
        }

        // ---- Claude Code (optional; its CLI owns its own config)
        var version = await proc.Run("claude", "--version");
        if (version.Ok)
        {
            // --scope user: without it Claude Code remembers the server only for the folder setup ran in
            // (found in dmc-mcp, 2026-09-16).
            var add = await proc.Run("claude", $"mcp add --scope user {ServerName} -- {Command}");
            write(add.Ok
                ? $"Claude Code: {ServerName} registered"
                : $"Claude Code: could not register ({add.StdErr.Trim()}) - add it manually with "
                  + $"`claude mcp add --scope user {ServerName} -- {Command}`");
        }

        // ---- Codex (optional): only when it is on the machine - its folder, or its CLI on PATH
        if (Directory.Exists(codexHome) || (await proc.Run("codex", "--version")).Ok)
        {
            string codexConfig = CodexConfig.ConfigPath(codexHome);
            try
            {
                string there = $"Codex: {ServerName} is already configured in {codexConfig}";
                write(CodexConfig.Ensure(codexHome, ServerName, Command) switch
                {
                    CodexConfig.Change.Added => $"Codex: {ServerName} added to {codexConfig}",
                    CodexConfig.Change.TimeoutAdded => $"{there}; {CodexConfig.ToolTimeout} added, so that Codex waits while you approve "
                                                       + "a change in the window that asks you",
                    CodexConfig.Change.TimeoutToAdd => $"{there}. Add {CodexConfig.ToolTimeout} to it yourself: by default Codex gives a call "
                                                       + "60 seconds, too short to approve a change in the window that asks you",
                    _ => there,
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                write($"Codex: could not write {codexConfig} ({e.Message}) - add it manually with `codex mcp add {ServerName} -- {Command}` "
                      + $"where it is not there yet, and {CodexConfig.ToolTimeout} in its table");
            }
        }

        // ---- Kimi (optional): only when it is on the machine
        if (Directory.Exists(kimiHome))
        {
            string kimiConfig = KimiConfig.ConfigPath(kimiHome);
            try
            {
                write("Kimi: " + AddToJson(kimiConfig, kimi: true));
            }
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                write("Kimi: " + NotJson(kimiConfig, e));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                write($"Kimi: could not write {kimiConfig} ({e.Message}) - add {ServerName} with the command {Command} to it by hand "
                      + $"where it is not there yet, and {KimiConfig.ToolTimeout} in its entry");
            }
        }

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
        write("Done - restart your editor so it picks the server up, then ask it to find a tool.");
        return 0;
    }

    /** What the other entries hold stays readable: `&` in an address and Cyrillic in a path are not turned into codes. */
    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /**
     * Merges the server into an `mcp.json`, the file of Cursor and of Kimi, and says what was done. Kimi's entry also names the
     * time a call may take ({@link KimiConfig}; Cursor has no such setting): ours gets it where it has none, a value that is
     * there stays.
     */
    private static string AddToJson(string path, bool kimi = false)
    {
        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException("not a JSON object")
            : new JsonObject();
        if (root["mcpServers"] is not JsonObject servers)
            root["mcpServers"] = servers = new JsonObject();

        var before = servers[ServerName] as JsonObject;
        string done;
        if (before?["command"]?.ToString() == Command)
        {
            string there = $"{ServerName} is already configured in {path}";
            if (!kimi || before.ContainsKey(KimiConfig.TimeoutKey)) return there;
            before[KimiConfig.TimeoutKey] = KimiConfig.TimeoutMs;
            done = $"{there}; {KimiConfig.ToolTimeout} added, so that Kimi waits while you approve a change in the window that asks you";
        }
        else
        {
            var entry = new JsonObject { ["command"] = Command };
            // Beside another command of ours what the person set stays: the env, where writes may be switched on, and in Kimi
            // the time they chose. args and cwd were that command's.
            if (before?["command"] != null)
                foreach (string key in kimi ? new[] { "env", KimiConfig.TimeoutKey } : new[] { "env" })
                    if (before.ContainsKey(key)) entry[key] = before[key]?.DeepClone();
            if (kimi && !entry.ContainsKey(KimiConfig.TimeoutKey)) entry[KimiConfig.TimeoutKey] = KimiConfig.TimeoutMs;
            servers[ServerName] = entry;
            done = (before?["url"] ?? before?["command"]) is { } was
                ? $"{ServerName} in {path} now starts {Command} instead of {was}"
                : $"{ServerName} added to {path}";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, root.ToJsonString(Readable));
        return done;
    }

    private static string NotJson(string path, Exception e) =>
        $"{path} is not valid JSON ({e.Message}). Fix or delete it and run setup again - it was left untouched.";
}
