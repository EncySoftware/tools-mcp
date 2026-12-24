using ToolsMcp;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

public class SetupCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mcp-setup-" + Guid.NewGuid().ToString("N"));
    private string CursorConfig => Path.Combine(_dir, "mcp.json");
    /** Absent unless a test creates it — most authors have no Codex. */
    private string CodexHome => Path.Combine(_dir, "codex");
    private string CodexConfig => Path.Combine(CodexHome, "config.toml");
    /** Absent unless a test creates it, as for Codex. */
    private string KimiHome => Path.Combine(_dir, "kimi");
    private string KimiFile => Path.Combine(KimiHome, "mcp.json");

    public SetupCommandTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<(int Code, string Out)> Run(FakeProcessRunner? proc = null, bool hasLogin = true,
                                                  bool noLogin = false, Action? onLogin = null)
    {
        var lines = new List<string>();
        int code = await SetupCommand.Run(CursorConfig, CodexHome, KimiHome, proc ?? new FakeProcessRunner(),
            () => hasLogin, () => { onLogin?.Invoke(); return Task.FromResult(0); }, noLogin, lines.Add);
        return (code, string.Join("\n", lines));
    }

    private static JsonElement Entry(string json, string name) =>
        JsonDocument.Parse(json).RootElement.GetProperty("mcpServers").GetProperty(name);

    private static string Server(string json, string name) => Entry(json, name).GetProperty("command").GetString()!;

    [Fact]
    public async Task WritesTheServerIntoAFreshConfig()
    {
        var (code, output) = await Run();

        Assert.Equal(0, code);
        Assert.Equal("tools-mcp", Server(File.ReadAllText(CursorConfig), "ency-tools"));
        Assert.Equal("Done - restart your editor so it picks the server up, then ask it to find a tool.", Last(output));
    }

    private static string Last(string output) => output.Split('\n')[^1];

    /** The last line names what was set up and what was not, and says Done only where nothing failed. */
    [Theory]
    [InlineData("Cursor", "Claude Code, Codex, Kimi", 1)]
    [InlineData("Claude Code", "Cursor, Codex, Kimi", 0)]
    [InlineData("Codex", "Cursor, Claude Code, Kimi", 0)]
    [InlineData("Kimi", "Cursor, Claude Code, Codex", 0)]
    public async Task TheLastLineSaysWhatWasNotSetUp(string failing, string others, int code)
    {
        Directory.CreateDirectory(CodexHome);
        Directory.CreateDirectory(KimiHome);
        if (failing == "Cursor") File.WriteAllText(CursorConfig, "{ not json");
        if (failing == "Kimi") File.WriteAllText(KimiFile, "{ not json");
        if (failing == "Codex")
        {
            File.WriteAllText(CodexConfig, "model = \"gpt-5\"\n");
            File.SetAttributes(CodexConfig, FileAttributes.ReadOnly);
        }
        var proc = new FakeProcessRunner().On("claude --version", stdout: "1.0.0")
            .On("claude mcp add", exit: failing == "Claude Code" ? 1 : 0, stderr: "no rights");
        try
        {
            var (exit, output) = await Run(proc);

            Assert.Equal(code, exit);
            Assert.Equal($"Set up: {others}. Not set up: {failing} - see above. Restart your editor so it picks the server up, "
                + "then ask it to find a tool.", Last(output));
            Assert.DoesNotContain("Done", output);
        }
        finally { if (failing == "Codex") File.SetAttributes(CodexConfig, FileAttributes.Normal); }
    }

    [Fact]
    public async Task WhereNothingCouldBeSetUpNothingAsksForARestart()
    {
        File.WriteAllText(CursorConfig, "{ not json");

        var (_, output) = await Run();

        Assert.Equal("Not set up: Cursor - see above.", Last(output));
    }

    private const string UserScope = "  Scope: User config (available in all your projects)\n";

    /** How `claude mcp get` shows a server, with the lines that say what it is in the middle. */
    private static FakeProcessRunner ClaudeThatHasTheServer(string lines, string scope = UserScope) => new FakeProcessRunner()
        .On("claude --version", stdout: "2.0.0")
        .On("claude mcp add", exit: 1, stderr: "MCP server ency-tools already exists in user config\n")
        .On("claude mcp get ency-tools", stdout: "ency-tools:\n" + scope + "  Status: \u2714 Connected\n" + lines
            + "\nTo remove this server, run: claude mcp remove ency-tools\n");

    /** Claude Code's CLI refuses to add a server it has: where that one is this program, it is set up and the last line is Done. */
    [Theory]
    [InlineData("tools-mcp", UserScope)]
    [InlineData("C:\\Users\\anna\\.dotnet\\tools\\tools-mcp.exe", UserScope)]
    [InlineData("/home/anna/.dotnet/tools/tools-mcp", UserScope)]
    // one of the folder that is this program counts as well
    [InlineData("tools-mcp", "  Scope: Local config (private to you in this project)\n")]
    public async Task AClaudeCodeThatHasTheServerAlreadyIsSetUp(string command, string scope)
    {
        var proc = ClaudeThatHasTheServer($"  Type: stdio\r\n  Command: {command}\r\n", scope);

        var (_, output) = await Run(proc);

        Assert.Contains("Claude Code: ency-tools is already registered", output);
        Assert.DoesNotContain("could not register", output);
        Assert.StartsWith("Done - ", Last(output));
    }

    /**
     * The name can be taken by something else, the hosted server's address say: what is there is said and left as it is, and
     * the last line does not call Claude Code set up. So too where the listing says nothing that can be read.
     */
    [Theory]
    [InlineData("  Type: http\n  URL: https://tools.encycam.com/mcp\n", "is for the address https://tools.encycam.com/mcp")]
    [InlineData("  Type: http\n  URL: https://example.com/tools-mcp\n", "is for the address https://example.com/tools-mcp")]
    [InlineData("  Type: stdio\n  Command: node\n  Args: old-server.js --port 1\n", "starts node old-server.js --port 1")]
    [InlineData("", "what it starts could not be read")]
    public async Task AClaudeCodeEntryThatIsNotThisProgramIsLeftAndSaid(string lines, string said)
    {
        var proc = ClaudeThatHasTheServer(lines);

        var (_, output) = await Run(proc);

        Assert.Contains("Claude Code: ency-tools is registered already", output);
        Assert.Contains(said, output);
        Assert.Contains("it was left as it is", output);
        Assert.StartsWith("Set up: Cursor. Not set up: Claude Code - see above.", Last(output));
        Assert.Equal(["claude --version", "claude mcp add --scope user ency-tools -- tools-mcp", "claude mcp get ency-tools"],
            proc.Calls.Where(c => c.StartsWith("claude ")));
    }

    /**
     * `claude mcp get` shows the entry Claude Code starts in the folder, and one of the folder, local or of its .mcp.json,
     * takes the user's place there. Taking out the user's would leave that one, so the scope shown is named; where the
     * listing names none that can be taken out, it is looked at first.
     */
    [Theory]
    [InlineData(UserScope, "ency-tools is registered already and starts other-server, not", "claude mcp remove ency-tools -s user")]
    [InlineData("  Scope: Local config (private to you in this project)\n",
        "in this folder a local entry of ency-tools takes the place of your user one and starts other-server, not",
        "claude mcp remove ency-tools -s local")]
    [InlineData("  Scope: Project config (shared via .mcp.json)\n",
        "in this folder a project entry of ency-tools takes the place of your user one and starts other-server, not",
        "claude mcp remove ency-tools -s project")]
    [InlineData("  Scope: Enterprise config (managed by your organization)\n",
        "ency-tools is registered already and starts other-server, not", "claude mcp get ency-tools")]
    [InlineData("", "ency-tools is registered already and starts other-server, not", "claude mcp get ency-tools")]
    public async Task TheEntryThatIsNotThisProgramIsTakenOutByItsOwnScope(string scope, string said, string command)
    {
        var (_, output) = await Run(ClaudeThatHasTheServer("  Type: stdio\n  Command: other-server\n", scope));

        Assert.Contains(said, output);
        Assert.Contains($"`{command}`", output);
        Assert.Equal(command.Contains("remove"), output.Contains("claude mcp remove"));
        // the file of the folder goes to everyone who has the project
        Assert.Equal(command.EndsWith("-s project"), output.Contains("which edits the .mcp.json that others of the project get too"));
        Assert.StartsWith("Set up: Cursor. Not set up: Claude Code - see above.", Last(output));
    }

    /** Somebody else's MCP servers must survive — this file is shared by every tool the author uses. */
    [Fact]
    public async Task SetupAddsEncyToolsToCursorAndKeepsOtherServers()
    {
        File.WriteAllText(CursorConfig, """
            {"mcpServers":{"dmc":{"command":"dmc-mcp"}},"someOtherSetting":42}
            """);

        await Run();

        string json = File.ReadAllText(CursorConfig);
        Assert.Equal("dmc-mcp", Server(json, "dmc"));
        Assert.Equal("tools-mcp", Server(json, "ency-tools"));
        Assert.Equal(42, JsonDocument.Parse(json).RootElement.GetProperty("someOtherSetting").GetInt32());
    }

    [Fact]
    public async Task RunningItTwiceChangesNothing()
    {
        await Run();
        string first = File.ReadAllText(CursorConfig);
        var (code, output) = await Run();

        Assert.Equal(0, code);
        Assert.Equal(first, File.ReadAllText(CursorConfig));
        Assert.Contains("already", output, StringComparison.OrdinalIgnoreCase);
    }

    /** A broken config is the author's file: report it, never overwrite it. */
    [Fact]
    public async Task RefusesToTouchAMalformedConfig()
    {
        File.WriteAllText(CursorConfig, "{ not json");
        var (code, output) = await Run();

        Assert.NotEqual(0, code);
        Assert.Equal("{ not json", File.ReadAllText(CursorConfig));
        Assert.Contains(CursorConfig, output);
    }

    [Fact]
    public async Task SetupRegistersWithClaudeForTheUser()
    {
        var proc = new FakeProcessRunner()
            .On("claude --version", stdout: "1.0.0")
            .On("claude mcp add");
        var (_, output) = await Run(proc);

        Assert.Contains("claude mcp add --scope user ency-tools -- tools-mcp", proc.Calls);
        Assert.Contains("Claude Code", output);
    }

    [Fact]
    public async Task SkipsClaudeCodeSilentlyWhenAbsent()
    {
        var (_, output) = await Run(new FakeProcessRunner());   // every call fails => no CLI
        Assert.DoesNotContain("Claude Code", output);
    }

    /**
     * Codex — the CLI, the IDE extension and the app alike — reads its servers from one
     * config.toml that also holds the author's own settings: ours goes in as one more table,
     * and everything that was there stays byte for byte.
     */
    [Fact]
    public async Task AddsTheServerToCodexKeepingEverythingElse()
    {
        Directory.CreateDirectory(CodexHome);
        const string mine = "model = \"gpt-5\"\r\n\r\n[mcp_servers.figma]\r\ncommand = \"figma-mcp\"\r\n";
        File.WriteAllText(CodexConfig, mine);

        var (code, output) = await Run();

        Assert.Equal(0, code);
        string toml = File.ReadAllText(CodexConfig);
        Assert.StartsWith(mine, toml);
        Assert.EndsWith("\r\n[mcp_servers.ency-tools]\r\ncommand = \"tools-mcp\"\r\ntool_timeout_sec = 1860\r\n", toml);
        Assert.Contains("Codex: ency-tools added", output);
    }

    [Fact]
    public async Task SetupAddsTheCodexEntry()
    {
        Directory.CreateDirectory(CodexHome);

        await Run();

        Assert.Equal("[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\ntool_timeout_sec = 1860\n", File.ReadAllText(CodexConfig));
    }

    [Fact]
    public async Task CodexTwiceChangesNothing()
    {
        Directory.CreateDirectory(CodexHome);
        await Run();
        string first = File.ReadAllText(CodexConfig);

        var (_, output) = await Run();

        Assert.Equal(first, File.ReadAllText(CodexConfig));
        Assert.Contains("Codex: ency-tools is already configured", output);
    }

    /**
     * A write waits up to 30 minutes for the person's answer in its window, and Codex gives a call 60 seconds: a table of ours
     * that names no time gets one after its header. The rest of the file stays byte for byte.
     */
    [Theory]
    [InlineData("[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\n",
        "[mcp_servers.ency-tools]\ntool_timeout_sec = 1860\ncommand = \"tools-mcp\"\n")]
    [InlineData("\uFEFFnote = \"caf\u00e9\"\r\n[ mcp_servers . \"ency-tools\" ] # [ours]\r\ncommand = \"tools-mcp\"\r\n# tool_timeout_sec = 5\r\n"
        + "args = [\r\n  \"[x]\",\r\n]\r\n[mcp_servers.ency-tools.env]\r\ntool_timeout_sec = \"5\"\r\n",
        "\uFEFFnote = \"caf\u00e9\"\r\n[ mcp_servers . \"ency-tools\" ] # [ours]\r\ntool_timeout_sec = 1860\r\ncommand = \"tools-mcp\"\r\n# tool_timeout_sec = 5\r\n"
        + "args = [\r\n  \"[x]\",\r\n]\r\n[mcp_servers.ency-tools.env]\r\ntool_timeout_sec = \"5\"\r\n")]
    [InlineData("[mcp_servers.ency-tools]", "[mcp_servers.ency-tools]\ntool_timeout_sec = 1860\n")]
    [InlineData("\uFEFF[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\n",
        "\uFEFF[mcp_servers.ency-tools]\ntool_timeout_sec = 1860\ncommand = \"tools-mcp\"\n")]
    [InlineData("[\"mcp_servers\".ency-tools]\ncommand = \"tools-mcp\"\n",
        "[\"mcp_servers\".ency-tools]\ntool_timeout_sec = 1860\ncommand = \"tools-mcp\"\n")]
    public async Task ATableOfOursThatNamesNoTimeGetsOne(string mine, string then)
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllBytes(CodexConfig, Encoding.UTF8.GetBytes(mine));

        var (_, output) = await Run();

        Assert.Equal(Encoding.UTF8.GetBytes(then), File.ReadAllBytes(CodexConfig));
        Assert.Contains("tool_timeout_sec = 1860 added", output);
    }

    /** Whatever time the person has chosen stays. */
    [Theory]
    [InlineData("[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\ntool_timeout_sec = 90\n")]
    [InlineData("[mcp_servers.ency-tools]\n\"tool_timeout_sec\" = 90\ncommand = \"tools-mcp\"\n")]
    [InlineData("[mcp_servers]\nency-tools = { command = \"tools-mcp\", tool_timeout_sec = 90 }\n")]
    [InlineData("mcp_servers.ency-tools.command = \"tools-mcp\"\nmcp_servers.ency-tools.tool_timeout_sec = 90\n")]
    public async Task ATimeThePersonHasChosenStays(string mine)
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(CodexConfig, mine);

        var (_, output) = await Run();

        Assert.Equal(mine, File.ReadAllText(CodexConfig));
        Assert.DoesNotContain("tool_timeout_sec", output);
    }

    /**
     * Typed by hand in the other TOML spellings, or not the TOML that a line can safely be put into — still ours, left as it is,
     * and the person hears what to add.
     */
    [Theory]
    [InlineData("[mcp_servers]\nency-tools = { command = \"tools-mcp\" }\n", "utf-8")]
    // the time of another server, whose name ends in ours or whose path holds it
    [InlineData("[mcp_servers]\nmy-ency-tools = { command = \"x\", tool_timeout_sec = 5 }\nency-tools = { command = \"tools-mcp\" }\n", "utf-8")]
    [InlineData("[mcp_servers]\nother = { command = \"C:/ency-tools/x\", tool_timeout_sec = 5 }\nency-tools = { command = \"tools-mcp\" }\n", "utf-8")]
    [InlineData("mcp_servers.ency-tools.command = \"tools-mcp\"\n", "utf-8")]
    // the servers under a quoted name: ours is still seen, and no second table is added
    [InlineData("\"mcp_servers\".ency-tools.command = \"tools-mcp\"\n", "utf-8")]
    [InlineData("['mcp_servers']\nency-tools = { command = \"tools-mcp\" }\n", "utf-8")]
    [InlineData("note = \"\"\"\n[mcp_servers.ency-tools]\n\"\"\"\n", "utf-8")]
    [InlineData("[mcp_servers.ency-tools]\nargs = [\n", "utf-8")]
    [InlineData("# caf\u00e9\n[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\n", "latin1")]
    public async Task AnEntryThatCannotBeWrittenIntoIsLeftAlone(string mine, string encoding)
    {
        Directory.CreateDirectory(CodexHome);
        byte[] bytes = Encoding.GetEncoding(encoding).GetBytes(mine);
        File.WriteAllBytes(CodexConfig, bytes);

        var (_, output) = await Run();

        Assert.Equal(bytes, File.ReadAllBytes(CodexConfig));
        Assert.Contains("Codex: ency-tools is already configured", output);
        Assert.Contains("Add tool_timeout_sec = 1860 to it yourself", output);
    }

    /**
     * `mcp_servers` written as a value or an array takes no table: a `[mcp_servers.ency-tools]` after it would make the file
     * no TOML, and Codex would start with none of the person's settings. Such a file is left as it is, and the person hears
     * what to add.
     */
    [Theory]
    [InlineData("mcp_servers = { a = { command = \"x\" } }\n")]
    [InlineData("model = \"gpt-5\"\r\nmcp_servers = {}\r\n\r\n[profiles.p]\r\nmodel = \"o3\"\r\n")]
    [InlineData("\"mcp_servers\" = { my-ency-tools = { command = \"x\", env = { ency-tools = \"1\" } } }\n")]
    [InlineData("mcp_servers = { a = { command = \"x\", args = [\"}\", \"ency-tools = 1\"] } } # ency-tools = here\n")]
    [InlineData("[[mcp_servers]]\nname = \"a\"\n")]
    public async Task AFileThatTakesNoTableIsLeftAlone(string mine)
    {
        Directory.CreateDirectory(CodexHome);
        byte[] bytes = Encoding.UTF8.GetBytes(mine);
        File.WriteAllBytes(CodexConfig, bytes);

        var (code, output) = await Run();

        Assert.Equal(0, code);
        Assert.Equal(bytes, File.ReadAllBytes(CodexConfig));
        Assert.Contains($"Codex: {CodexConfig} was left as it is", output);
        Assert.Contains("""add ency-tools = { command = "tools-mcp", tool_timeout_sec = 1860 } to its mcp_servers yourself""", output);
        Assert.StartsWith("Set up: Cursor. Not set up: Codex - see above.", Last(output));
    }

    /** A file that does not close what it opens is no TOML: Codex reads none of it. It is said to be broken, and where. */
    [Theory]
    [InlineData("note = \"no end\n", 1)]
    [InlineData("model = \"gpt-5\"\nargs = [\n  \"a\",\n", 2)]
    [InlineData("a = 1\r\nb = ]\r\n", 2)]
    [InlineData("# a note\nx = \"\"\"\nstill open\n", 2)]
    [InlineData("y = { a = 1\n[mcp_servers.figma]\ncommand = \"figma-mcp\"\n", 1)]
    public async Task ABrokenFileIsSaidToBeBroken(string mine, int line)
    {
        Directory.CreateDirectory(CodexHome);
        byte[] bytes = Encoding.UTF8.GetBytes(mine);
        File.WriteAllBytes(CodexConfig, bytes);

        var (code, output) = await Run();

        Assert.Equal(0, code);
        Assert.Equal(bytes, File.ReadAllBytes(CodexConfig));
        Assert.Contains($"Codex: {CodexConfig} is not valid TOML (a string or bracket on line {line} has no match) - it was left "
            + "as it is. Fix it and run setup again.", output);
        Assert.DoesNotContain("mcp_servers", output);
        Assert.StartsWith("Set up: Cursor. Not set up: Codex - see above.", Last(output));
    }

    /** Written back as UTF-8, the letters of another code page would come out as replacement marks: such a file is not written. */
    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("utf-16")]
    public async Task ACodexFileThatIsNotUtf8IsLeftAlone(string encoding)
    {
        Directory.CreateDirectory(CodexHome);
        var theirs = Encoding.GetEncoding(encoding);
        byte[] bytes = [.. theirs.GetPreamble(), .. theirs.GetBytes("# caf\u00e9\nmodel = \"gpt-5\"\n")];
        File.WriteAllBytes(CodexConfig, bytes);

        var (code, output) = await Run();

        Assert.Equal(0, code);
        Assert.Equal(bytes, File.ReadAllBytes(CodexConfig));
        Assert.Contains($"Codex: {CodexConfig} is not UTF-8, which Codex cannot read - it was left as it is. Save it as UTF-8, then "
            + "run setup again or add [mcp_servers.ency-tools] with command = \"tools-mcp\" and tool_timeout_sec = 1860 yourself.", output);
        Assert.StartsWith("Set up: Cursor. Not set up: Codex - see above.", Last(output));
    }

    /** The mark of UTF-8 that a file begins with stays in what is written back. */
    [Fact]
    public async Task AMarkAtTheStartStays()
    {
        Directory.CreateDirectory(CodexHome);
        Directory.CreateDirectory(KimiHome);
        byte[] mark = Encoding.UTF8.GetPreamble();
        File.WriteAllBytes(CursorConfig, [.. mark, .. """{"mcpServers":{}}"""u8]);
        File.WriteAllBytes(KimiFile, [.. mark, .. """{"mcpServers":{}}"""u8]);
        File.WriteAllBytes(CodexConfig, [.. mark, .. "model = \"gpt-5\"\n"u8]);

        await Run();

        byte[] opening = [.. mark, (byte)'{'];
        foreach (string file in new[] { CursorConfig, KimiFile })
        {
            byte[] written = File.ReadAllBytes(file);
            Assert.Equal(opening, written[..4]);
            Assert.Equal("tools-mcp", Server(Encoding.UTF8.GetString(written[3..]), "ency-tools"));
        }
        byte[] toml = [.. mark, .. "model = \"gpt-5\"\n\n[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\ntool_timeout_sec = 1860\n"u8];
        Assert.Equal(toml, File.ReadAllBytes(CodexConfig));
    }

    /** A file of nothing but the mark gets the table without an empty line ahead of it. */
    [Fact]
    public async Task AFileOfNothingButTheMarkGetsTheTable()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllBytes(CodexConfig, Encoding.UTF8.GetPreamble());

        await Run();

        byte[] toml = [.. Encoding.UTF8.GetPreamble(), .. "[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\ntool_timeout_sec = 1860\n"u8];
        Assert.Equal(toml, File.ReadAllBytes(CodexConfig));
    }

    /** Ours inside `mcp_servers = { … }` is there: nothing is added, and where it names no time the person hears to add one. */
    [Theory]
    [InlineData("mcp_servers = { ency-tools = { command = \"tools-mcp\" } }\n", true)]
    [InlineData("mcp_servers = { a = { args = [\"}\", \"{\"] }, \"ency-tools\" = { command = \"tools-mcp\" } }\n", true)]
    [InlineData("'mcp_servers' = { ency-tools.command = \"tools-mcp\" }\n", true)]
    [InlineData("mcp_servers = {\n  # ours\n  ency-tools = { command = \"tools-mcp\" },\n}\n", true)]
    [InlineData("mcp_servers = { ency-tools = { command = \"tools-mcp\", tool_timeout_sec = 90 } }\n", false)]
    [InlineData("mcp_servers = { ency-tools.command = \"tools-mcp\", ency-tools.tool_timeout_sec = 90 }\n", false)]
    public async Task OursInAnInlineTableIsLeftAlone(string mine, bool timeToAdd)
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(CodexConfig, mine);

        var (_, output) = await Run();

        Assert.Equal(mine, File.ReadAllText(CodexConfig));
        Assert.Contains("Codex: ency-tools is already configured", output);
        Assert.Equal(timeToAdd, output.Contains("Add tool_timeout_sec = 1860 to it yourself"));
        Assert.StartsWith("Done - ", Last(output));
    }

    /** Valid TOML that only looks unclosed, a string that ends in quotes of its own, gets its table as any other does. */
    [Fact]
    public async Task AStringThatEndsInQuotesKeepsNoTableOut()
    {
        Directory.CreateDirectory(CodexHome);
        const string mine = "note = \"\"\"a \"quoted\"\"\"\"\nother = ''''b''''\n[mcp_servers.figma]\ncommand = \"figma-mcp\"\n";
        File.WriteAllText(CodexConfig, mine);

        var (_, output) = await Run();

        Assert.Equal(mine + "\n[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\ntool_timeout_sec = 1860\n", File.ReadAllText(CodexConfig));
        Assert.Contains("Codex: ency-tools added", output);
    }

    /** A quote or a bracket in a comment opens nothing: such a file takes the table as any other does. */
    [Fact]
    public async Task ACommentKeepsNoTableOut()
    {
        Directory.CreateDirectory(CodexHome);
        const string mine = "# don't remove [this\nmodel = \"gpt-5\" # ] nor { \"this\n";
        File.WriteAllText(CodexConfig, mine);

        var (_, output) = await Run();

        Assert.Equal(mine + "\n[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\ntool_timeout_sec = 1860\n", File.ReadAllText(CodexConfig));
        Assert.Contains("Codex: ency-tools added", output);
    }

    /** A server whose name merely starts with ours is somebody else's. */
    [Fact]
    public async Task ASimilarlyNamedServerIsNotOurs()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(CodexConfig, "[mcp_servers.ency-tools-old]\ncommand = \"old\"\n");

        await Run();

        Assert.Contains("[mcp_servers.ency-tools]", File.ReadAllText(CodexConfig));
    }

    /** Codex's CLI on PATH but never started yet (no ~/.codex): the folder is its own — create it. */
    [Fact]
    public async Task RegistersWithCodexWhenOnlyItsCliIsThere()
    {
        var (_, output) = await Run(new FakeProcessRunner().On("codex --version", stdout: "codex-cli 0.50.0"));

        Assert.Contains("[mcp_servers.ency-tools]", File.ReadAllText(CodexConfig));
        Assert.Contains("Codex", output);
    }

    [Fact]
    public async Task SkipsCodexSilentlyWhenAbsent()
    {
        var (_, output) = await Run(new FakeProcessRunner());   // no ~/.codex, no codex CLI

        Assert.False(Directory.Exists(CodexHome));
        Assert.DoesNotContain("Codex", output);
    }

    /**
     * Kimi reads its servers from a `mcp.json` of its own, shared with every other server the person uses there:
     * their entries stay as they were typed, letters and addresses included.
     */
    [Fact]
    public async Task AddsTheServerToKimiKeepingEverythingElse()
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(KimiFile, """
            {"mcpServers":{"notes":{"url":"https://notes.example/mcp?a=1&b=2","cwd":"D:/Проекты"}},"someOtherSetting":42}
            """);

        var (code, output) = await Run();

        Assert.Equal(0, code);
        string json = File.ReadAllText(KimiFile);
        Assert.Equal("tools-mcp", Server(json, "ency-tools"));
        Assert.Contains("https://notes.example/mcp?a=1&b=2", json);
        Assert.Contains("D:/Проекты", json);
        Assert.Equal(42, JsonDocument.Parse(json).RootElement.GetProperty("someOtherSetting").GetInt32());
        Assert.Contains("Kimi: ency-tools added", output);
    }

    /**
     * Kimi installed, no server in it yet: the file is not there. Kimi ends a call after 60 seconds unless the entry says
     * otherwise, so the new one names the 31 minutes a write needs, in milliseconds.
     */
    [Fact]
    public async Task WritesTheFirstServerOfAKimi()
    {
        Directory.CreateDirectory(KimiHome);

        await Run();

        var entry = Entry(File.ReadAllText(KimiFile), "ency-tools");
        Assert.Equal("tools-mcp", entry.GetProperty("command").GetString());
        Assert.Equal(1860000, entry.GetProperty("toolTimeoutMs").GetInt32());
    }

    /**
     * 2026-12-23: a Kimi had our name on an address it could not sign in to. The program takes its place, as it does that of
     * any other command, and the person hears what was there.
     */
    [Theory]
    [InlineData("""{"url":"https://old.example/ency-tools/mcp"}""", "https://old.example/ency-tools/mcp")]
    [InlineData("""{"command":"D:/old/tools-mcp.exe","args":["--old"]}""", "D:/old/tools-mcp.exe")]
    public async Task AKimiEntryForAnythingElseGivesWayToTheProgram(string old, string was)
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(KimiFile, $$"""{"mcpServers":{"ency-tools":{{old}} } }""");

        var (_, output) = await Run();

        var entry = JsonNode.Parse(Entry(File.ReadAllText(KimiFile), "ency-tools").GetRawText());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"command":"tools-mcp","toolTimeoutMs":1860000}"""), entry),
            entry!.ToJsonString());
        Assert.Contains($"now starts tools-mcp instead of {was}", output);
    }

    /**
     * Another command gives way to the program, and takes only its args and folder with it: the rest is the person's, the env
     * where writing into the open project may be switched on, what they switched off. An address has nothing to keep.
     */
    [Theory]
    [InlineData("""
        {"command":"D:/tools/tools-mcp.exe","args":["--x"],"cwd":"D:/tools","env":{"TOOLS_MCP_ENABLE_LIVE_BATCH_CHANGES":"1"},
         "envFile":"D:/tools/.env","disabledTools":["build_kit"],"enabled":false}
        """,
        """
        {"command":"tools-mcp","env":{"TOOLS_MCP_ENABLE_LIVE_BATCH_CHANGES":"1"},
         "envFile":"D:/tools/.env","disabledTools":["build_kit"],"enabled":false}
        """,
        """
        {"command":"tools-mcp","env":{"TOOLS_MCP_ENABLE_LIVE_BATCH_CHANGES":"1"},
         "envFile":"D:/tools/.env","disabledTools":["build_kit"],"enabled":false,"toolTimeoutMs":1860000}
        """)]
    [InlineData("""{"url":"https://old.example/mcp","headers":{"Authorization":"x"},"env":{"A":"1"},"toolTimeoutMs":5}""",
        """{"command":"tools-mcp"}""",
        """{"command":"tools-mcp","toolTimeoutMs":1860000}""")]
    public async Task AnotherCommandLeavesWhatThePersonSet(string old, string cursor, string kimi)
    {
        Directory.CreateDirectory(KimiHome);
        string mine = $$"""{"mcpServers":{"ency-tools":{{old}} } }""";
        File.WriteAllText(CursorConfig, mine);
        File.WriteAllText(KimiFile, mine);

        await Run();

        AssertEntry(cursor, CursorConfig);
        AssertEntry(kimi, KimiFile);
    }

    [Fact]
    public async Task AKimiTimeThePersonHasChosenStaysWhenTheCommandIsReplaced()
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(KimiFile, """{"mcpServers":{"ency-tools":{"command":"D:/tools/tools-mcp.exe","toolTimeoutMs":90000}}}""");

        await Run();

        AssertEntry("""{"command":"tools-mcp","toolTimeoutMs":90000}""", KimiFile);
    }

    private static void AssertEntry(string expected, string file)
    {
        var entry = JsonNode.Parse(File.ReadAllText(file))!["mcpServers"]!["ency-tools"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), entry), $"{file}: {entry.ToJsonString()}");
    }

    /** An entry of ours that names no time, as 0.13.3 wrote it, gets one. Nothing else in it, or beside it, changes. */
    [Fact]
    public async Task AKimiEntryOfOursThatNamesNoTimeGetsOne()
    {
        Directory.CreateDirectory(KimiHome);
        const string mine = """
            {"mcpServers":{"ency-tools":{"command":"tools-mcp","args":["--x"],"env":{"A":"1"},"cwd":"D:/Проекты","enabled":false},
             "notes":{"command":"notes"}},"someOtherSetting":42}
            """;
        File.WriteAllText(KimiFile, mine);

        var (_, output) = await Run();

        var then = JsonNode.Parse(File.ReadAllText(KimiFile))!;
        var entry = then["mcpServers"]!["ency-tools"]!.AsObject();
        Assert.Equal(1860000, (int?)entry["toolTimeoutMs"]);
        entry.Remove("toolTimeoutMs");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(mine), then), then.ToJsonString());
        Assert.Contains("Kimi: ency-tools is already configured", output);
        Assert.Contains("\"toolTimeoutMs\": 1860000 added", output);
    }

    /** Whatever time the person has chosen stays: the file is not written. */
    [Fact]
    public async Task AKimiTimeThePersonHasChosenStays()
    {
        Directory.CreateDirectory(KimiHome);
        const string mine = """{ "mcpServers": { "ency-tools": { "command": "tools-mcp", "toolTimeoutMs": 90000 } } }""";
        File.WriteAllText(KimiFile, mine);

        var (_, output) = await Run();

        Assert.Equal(mine, File.ReadAllText(KimiFile));
        Assert.Contains("Kimi: ency-tools is already configured", output);
        Assert.DoesNotContain("toolTimeoutMs", output);
    }

    /** Cursor has no such setting: neither an entry it has nor a new one gets it. */
    [Theory]
    [InlineData("""{ "mcpServers": { "ency-tools": { "command": "tools-mcp" } } }""")]
    [InlineData(null)]
    public async Task CursorGetsNoTime(string? mine)
    {
        Directory.CreateDirectory(KimiHome);
        if (mine != null) File.WriteAllText(CursorConfig, mine);

        await Run();

        string cursor = File.ReadAllText(CursorConfig);
        Assert.DoesNotContain("toolTimeoutMs", cursor);
        if (mine != null) Assert.Equal(mine, cursor);
        Assert.Contains("\"toolTimeoutMs\": 1860000", File.ReadAllText(KimiFile));
    }

    [Fact]
    public async Task KimiTwiceChangesNothing()
    {
        Directory.CreateDirectory(KimiHome);
        await Run();
        string first = File.ReadAllText(KimiFile);

        var (_, output) = await Run();

        Assert.Equal(first, File.ReadAllText(KimiFile));
        Assert.Contains("Kimi: ency-tools is already configured", output);
    }

    /** A broken file is the person's: it stays, they hear of it, and the rest of the setup goes on. */
    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"mcpServers":{"ency-tools":{"url":"https://a.example"},"ency-tools":{"url":"https://b.example"}}}""")]
    public async Task ABrokenKimiFileIsLeftAloneAndTheSignInStillHappens(string mine)
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(KimiFile, mine);
        bool loggedIn = false;

        var (_, output) = await Run(hasLogin: false, onLogin: () => loggedIn = true);

        Assert.Equal(mine, File.ReadAllText(KimiFile));
        Assert.Contains(KimiFile + " is not valid JSON", output);
        Assert.True(loggedIn);
    }

    /** The person hears what the entry has to be, where the server is not there: nothing stands there now, or an address. */
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"mcpServers":{"ency-tools":{"url":"https://old.example/mcp"}}}""")]
    public async Task AKimiFileThatCannotBeWrittenIsNamedAndTheRestGoesOn(string mine)
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(KimiFile, mine);
        File.SetAttributes(KimiFile, FileAttributes.ReadOnly);
        try
        {
            var (code, output) = await Run();

            Assert.Equal(0, code);
            Assert.Contains("Kimi: could not write " + KimiFile, output);
            Assert.Contains("""make its ency-tools entry {"command": "tools-mcp", "toolTimeoutMs": 1860000} by hand, keeping the other keys of yours in it, such as "env", "disabled" or "cwd".""", output);
        }
        finally { File.SetAttributes(KimiFile, FileAttributes.Normal); }
    }

    /**
     * Where the file of ours cannot be written and only the time is not in it, the server is set up all the same: the last
     * line says Done, and the person hears which line to add.
     */
    [Theory]
    [InlineData("Codex", "[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\n", "tool_timeout_sec = 1860")]
    [InlineData("Kimi", """{"mcpServers":{"ency-tools":{"command":"tools-mcp"}}}""", "\"toolTimeoutMs\": 1860000")]
    public async Task ATimeThatCannotBeWrittenLeavesTheServerSetUp(string client, string mine, string line)
    {
        string home = client == "Codex" ? CodexHome : KimiHome, file = client == "Codex" ? CodexConfig : KimiFile;
        Directory.CreateDirectory(home);
        File.WriteAllText(file, mine);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            var (code, output) = await Run();

            Assert.Equal(0, code);
            Assert.Equal(mine, File.ReadAllText(file));
            Assert.Contains($"{client}: ency-tools is already configured in {file}, but the file could not be written: add {line} to its ",
                output);
            Assert.StartsWith("Done - ", Last(output));
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
    }

    /** A Cursor file that cannot be written, or read, costs Cursor its server and not the other editors theirs. */
    [Theory]
    [InlineData("{}", true)]
    [InlineData("{ not json", false)]
    public async Task ACursorFileThatCannotBeTakenDoesNotStopTheOthers(string mine, bool readOnly)
    {
        Directory.CreateDirectory(CodexHome);
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(CursorConfig, mine);
        if (readOnly) File.SetAttributes(CursorConfig, FileAttributes.ReadOnly);
        var proc = new FakeProcessRunner().On("claude --version", stdout: "1.0.0").On("claude mcp add");
        bool loggedIn = false;
        try
        {
            var (code, output) = await Run(proc, hasLogin: false, onLogin: () => loggedIn = true);

            Assert.Equal(1, code);
            Assert.Equal(mine, File.ReadAllText(CursorConfig));
            Assert.Contains(readOnly ? "Cursor: could not write " + CursorConfig : $"Cursor: {CursorConfig} is not valid JSON", output);
            if (readOnly) Assert.Contains("""make its ency-tools entry {"command": "tools-mcp"} by hand""", output);
            Assert.Contains("claude mcp add --scope user ency-tools -- tools-mcp", proc.Calls);
            Assert.True(File.Exists(CodexConfig));
            Assert.Equal("tools-mcp", Server(File.ReadAllText(KimiFile), "ency-tools"));
            Assert.True(loggedIn);
        }
        finally { File.SetAttributes(CursorConfig, FileAttributes.Normal); }
    }

    /**
     * Written back as UTF-8, the letters of another code page would come out as replacement marks: such a file is left as it
     * is, one that begins with the mark of UTF-8 too.
     */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileThatIsNotUtf8IsLeftAlone(bool mark)
    {
        Directory.CreateDirectory(KimiHome);
        byte[] Bytes(string json) => [.. mark ? Encoding.UTF8.GetPreamble() : [], .. Encoding.Latin1.GetBytes(json)];
        byte[] cursor = Bytes("""{"mcpServers":{"notes":{"command":"café"}}}""");
        byte[] kimi = Bytes("""{"mcpServers":{"ency-tools":{"command":"tools-mcp"},"notes":{"command":"café"}}}""");
        File.WriteAllBytes(CursorConfig, cursor);
        File.WriteAllBytes(KimiFile, kimi);

        var (code, output) = await Run();

        Assert.Equal(cursor, File.ReadAllBytes(CursorConfig));
        Assert.Equal(kimi, File.ReadAllBytes(KimiFile));
        Assert.Contains($"Cursor: {CursorConfig} is not UTF-8", output);
        Assert.Contains($"Kimi: {KimiFile} is not UTF-8", output);
        Assert.Equal(1, code);
    }

    /** A file that begins with the mark of UTF-8, as Windows editors may leave it, is read like any other. */
    [Fact]
    public async Task AMarkOfUtf8IsNoObstacle()
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(KimiFile, """{"mcpServers":{"notes":{"command":"café"}}}""", new UTF8Encoding(true));

        var (code, _) = await Run();

        Assert.Equal(0, code);
        Assert.Equal("café", Server(File.ReadAllText(KimiFile), "notes"));
        Assert.Equal("tools-mcp", Server(File.ReadAllText(KimiFile), "ency-tools"));
    }

    /** A list or a text where the servers, or our entry, should be is the person's: it is not written over. */
    [Theory]
    [InlineData("""{"mcpServers":[{"name":"notes"}]}""", "mcpServers")]
    [InlineData("""{"mcpServers":{"ency-tools":"tools-mcp --verbose"}}""", "ency-tools")]
    public async Task WhatIsNotAnObjectIsNotWrittenOver(string mine, string what)
    {
        Directory.CreateDirectory(KimiHome);
        File.WriteAllText(CursorConfig, mine);
        File.WriteAllText(KimiFile, mine);

        var (code, output) = await Run();

        Assert.Equal(mine, File.ReadAllText(CursorConfig));
        Assert.Equal(mine, File.ReadAllText(KimiFile));
        Assert.Contains($"Cursor: {what} in {CursorConfig} is not an object", output);
        Assert.Contains($"Kimi: {what} in {KimiFile} is not an object", output);
        Assert.Equal(1, code);
    }

    /** A null holds nothing of the person's: our entry goes there. */
    [Theory]
    [InlineData("""{"mcpServers":null}""")]
    [InlineData("""{"mcpServers":{"ency-tools":null}}""")]
    public async Task ANullIsNothingToKeep(string mine)
    {
        File.WriteAllText(CursorConfig, mine);

        var (code, _) = await Run();

        Assert.Equal(0, code);
        Assert.Equal("tools-mcp", Server(File.ReadAllText(CursorConfig), "ency-tools"));
    }

    [Fact]
    public async Task SkipsKimiSilentlyWhenAbsent()
    {
        var (_, output) = await Run();

        Assert.False(Directory.Exists(KimiHome));
        Assert.DoesNotContain("Kimi", output);
    }

    [Fact]
    public void KimiMayKeepItsFilesElsewhere()
    {
        string? before = Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
        try
        {
            Environment.SetEnvironmentVariable("KIMI_CODE_HOME", null);
            Assert.EndsWith(".kimi-code", KimiConfig.DefaultHome);
            Assert.True(Path.IsPathFullyQualified(KimiConfig.DefaultHome));
            Environment.SetEnvironmentVariable("KIMI_CODE_HOME", _dir);
            Assert.Equal(_dir, KimiConfig.DefaultHome);
        }
        finally { Environment.SetEnvironmentVariable("KIMI_CODE_HOME", before); }
    }

    [Fact]
    public async Task OffersTheStoreLoginWhenThereIsNone()
    {
        bool loggedIn = false;
        var (code, _) = await Run(hasLogin: false, onLogin: () => loggedIn = true);

        Assert.Equal(0, code);
        Assert.True(loggedIn, "setup is the one moment the author is at a terminal — log in here");
    }

    [Fact]
    public async Task DoesNotLoginWhenAlreadyLoggedInOrWhenAskedNotTo()
    {
        bool loggedIn = false;
        await Run(hasLogin: true, onLogin: () => loggedIn = true);
        Assert.False(loggedIn);

        await Run(hasLogin: false, noLogin: true, onLogin: () => loggedIn = true);
        Assert.False(loggedIn);
    }
}
