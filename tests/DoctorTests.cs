using ToolsMcp;
using Xunit;

/**
 * `tools-mcp doctor`: the first thing people will say is "it doesn't work for me". It checks the sign-in, that
 * tools.encycam.com accepts the token and whose it is, and that the server is registered in the editors.
 */
public class DoctorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tools-doc-" + Guid.NewGuid().ToString("N")[..8]);
    private string CursorConfig => Path.Combine(_dir, "mcp.json");
    private string CodexHome => Path.Combine(_dir, "codex");
    private string KimiHome => Path.Combine(_dir, "kimi");

    public DoctorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private async Task<(int Code, string Out)> Run(FakeToolsApi api, string? token = "tok",
        FakeProcessRunner? proc = null, bool cursorConfigured = true, string? codexConfig = null, TokenProvider? tokens = null)
    {
        if (cursorConfigured)
            File.WriteAllText(CursorConfig, """{"mcpServers":{"ency-tools":{"command":"tools-mcp"}}}""");
        if (codexConfig != null)
        {
            Directory.CreateDirectory(CodexHome);
            File.WriteAllText(Path.Combine(CodexHome, "config.toml"), codexConfig);
        }
        var lines = new List<string>();
        int code = await Doctor.Run(api, tokens ?? new FakeTokens(token),
            proc ?? new FakeProcessRunner().On("claude --version", stdout: "1.0")
                .On("claude mcp list", stdout: "ency-tools: tools-mcp - ✔ Connected"),
            CursorConfig, CodexHome, KimiHome, lines.Add);
        return (code, string.Join("\n", lines));
    }

    [Fact]
    public async Task DoctorNamesTheAccount()
    {
        var (code, output) = await Run(new FakeToolsApi());

        Assert.Equal(0, code);
        Assert.Contains("alice", output);
        Assert.DoesNotContain("✗", output);
    }

    [Fact]
    public async Task DoctorFailsWhenNotSignedIn()
    {
        var (code, output) = await Run(new FakeToolsApi(), token: null);

        Assert.Equal(1, code);
        Assert.Contains("tools-mcp login", output);
    }

    /** A sign-in service that is down is no reason to sign in again. */
    [Fact]
    public async Task ASilentSignInServiceIsNotAMissingSignIn()
    {
        var (code, output) = await Run(new FakeToolsApi(), tokens: new FailingTokens(new HttpRequestException("HTTP 503")));

        Assert.Equal(1, code);
        Assert.Contains("✗ the ENCY sign-in service did not answer: HTTP 503. The stored sign-in is kept - try again in a few minutes", output);
        Assert.DoesNotContain("login", output);
    }

    [Fact]
    public async Task ARejectedTokenIsNamed()
    {
        var api = new FakeToolsApi();
        api.Fail[nameof(IToolsApi.GetMe)] = new ToolsHttpException(401, "");

        var (code, output) = await Run(api);

        Assert.Equal(1, code);
        Assert.Contains("✗", output);
        Assert.Contains("login", output);
    }

    [Fact]
    public async Task ASiteThatIsBeingReleasedIsNamedByItsStatus()
    {
        var api = new FakeToolsApi();
        api.Fail[nameof(IToolsApi.GetMe)] = new ToolsHttpException(502, "<html><head><title>502 Bad Gateway</title></head></html>");
        Assert.Contains("✗ tools.encycam.com answered 502\n", (await Run(api)).Out);

        api.Fail[nameof(IToolsApi.GetMe)] = new UnreadableAnswerException(null);
        Assert.Contains("✗ tools.encycam.com sent an answer that cannot be read\n", (await Run(api)).Out);
    }

    [Theory]
    [InlineData("[mcp_servers.ency-tools]\ncommand = \"tools-mcp\"\n")]
    [InlineData("mcp_servers = { ency-tools = { command = \"tools-mcp\" } }\n")]
    public async Task CodexWithTheServerIsATick(string config)
    {
        var (code, output) = await Run(new FakeToolsApi(), codexConfig: config);
        Assert.Equal(0, code);
        Assert.Contains("✓ Codex", output);
    }

    [Fact]
    public async Task CodexWithoutTheServerPointsAtSetup()
    {
        var (code, output) = await Run(new FakeToolsApi(), codexConfig: "model = \"gpt-5\"\n");
        Assert.Equal(1, code);
        Assert.Contains("✗ Codex", output);
        Assert.Contains("tools-mcp setup", output);
    }

    /** Codex may not be installed: that is information, not a failure, just as with Claude Code. */
    [Fact]
    public async Task CodexAbsentIsInformationNotFailure()
    {
        var (code, output) = await Run(new FakeToolsApi());
        Assert.Equal(0, code);
        Assert.Contains("— Codex", output);
    }

    /** An entry that starts a program is ours, also by its full path; an address under our name is one Kimi cannot sign in to. */
    [Theory]
    [InlineData("""{"mcpServers":{"ency-tools":{"command":"tools-mcp"}}}""", 0, "✓ Kimi")]
    [InlineData("""{"mcpServers":{"ency-tools":{"command":"C:/tools/tools-mcp.exe"}}}""", 0, "✓ Kimi")]
    [InlineData("""{"mcpServers":{"ency-tools":{"url":"https://old.example/mcp"}}}""", 1, "✗ Kimi")]
    [InlineData("""{"mcpServers":{"notes":{"command":"notes"}}}""", 1, "✗ Kimi")]
    [InlineData("{ not json", 1, "✗ Kimi")]
    [InlineData(null, 1, "✗ Kimi")]
    public async Task KimiIsFineOnlyWhenItStartsTheProgram(string? kimiFile, int expected, string line)
    {
        Directory.CreateDirectory(KimiHome);
        if (kimiFile != null) File.WriteAllText(Path.Combine(KimiHome, "mcp.json"), kimiFile);

        var (code, output) = await Run(new FakeToolsApi());

        Assert.Equal(expected, code);
        Assert.Contains(line, output);
        Assert.Equal(expected == 1, output.Contains("tools-mcp setup"));
    }

    /** Kimi may not be installed: that is information, not a failure, just as with Codex. */
    [Fact]
    public async Task KimiAbsentIsInformationNotFailure()
    {
        var (code, output) = await Run(new FakeToolsApi());
        Assert.Equal(0, code);
        Assert.Contains("— Kimi", output);
    }

    [Fact]
    public async Task MissingCursorEntryPointsAtSetup()
    {
        var (code, output) = await Run(new FakeToolsApi(), cursorConfigured: false);
        Assert.Equal(1, code);
        Assert.Contains("setup", output);
    }

    /** Claude Code may not be installed: that is information, not a failure. */
    [Fact]
    public async Task ClaudeCodeAbsentIsInformationNotFailure()
    {
        var (code, output) = await Run(new FakeToolsApi(), proc: new FakeProcessRunner());
        Assert.Equal(0, code);
        Assert.Contains("Claude Code", output);
    }
}
