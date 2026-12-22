using System.Net;
using ToolsMcp;
using Xunit;

/** These tests set process-wide environment variables, so they run one at a time. */
[Collection("environment")]
public class TokenProviderTests
{
    /** Our own token file: it is not shared with the extension, which keeps its own sign-in. */
    [Fact]
    public void AuthFileLivesInItsOwnFolder()
    {
        Assert.EndsWith(Path.Combine("tools-mcp", "auth.json"), TokenProvider.AuthFilePath);
    }

    [Fact]
    public async Task NoStoredSignInMeansNoToken()
    {
        using var auth = new AuthFile(null);
        var keycloak = new FakeKeycloak();

        Assert.Null(await new TokenProvider { Client = new HttpClient(keycloak) }.GetAccessToken());
        Assert.Equal(0, keycloak.Calls);
    }

    /** TOOLS_TOKEN is for CI and debugging: a ready token bypasses the stored sign-in and Keycloak. */
    [Fact]
    public async Task TheEnvironmentTokenWinsOverEverything()
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        Environment.SetEnvironmentVariable("TOOLS_TOKEN", " abc ");
        try
        {
            var keycloak = new FakeKeycloak();
            Assert.Equal("abc", await new TokenProvider { Client = new HttpClient(keycloak) }.GetAccessToken());
            Assert.Equal(0, keycloak.Calls);
        }
        finally { Environment.SetEnvironmentVariable("TOOLS_TOKEN", null); }
    }

    /** Keycloak rotates refresh tokens: the old one is spent, so the new one must be what is kept. */
    [Fact]
    public async Task ARefreshTokenIsExchangedAndTheRotatedOneIsSaved()
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak();

        Assert.Equal("a1", await new TokenProvider { Client = new HttpClient(keycloak) }.GetAccessToken());
        Assert.Equal("refresh_token", keycloak.LastForm["grant_type"]);
        Assert.Equal("tools-encycam", keycloak.LastForm["client_id"]);
        Assert.Equal("r1", keycloak.LastForm["refresh_token"]);
        Assert.Contains("\"r2\"", File.ReadAllText(auth.Path));
    }

    /** An agent calls two tools at once: one refresh, not two - rotation would spend the token under the second. */
    [Fact]
    public async Task TwoCallsAtOnceRefreshOnce()
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak { Delay = TimeSpan.FromMilliseconds(50) };
        var provider = new TokenProvider { Client = new HttpClient(keycloak) };

        var tokens = await Task.WhenAll(provider.GetAccessToken(), provider.GetAccessToken());

        Assert.All(tokens, t => Assert.Equal("a1", t));
        Assert.Equal(1, keycloak.Calls);
    }

    [Fact]
    public async Task ParallelReadersOfAnExpiredEntryUseTheSameNewTokenAndExpiry()
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak
        {
            Body = """{"access_token":"first","expires_in":60,"refresh_token":"r2"}""",
            Delay = TimeSpan.FromMilliseconds(20)
        };
        using var client = new HttpClient(keycloak);
        var provider = new TokenProvider { Client = client };
        Assert.Equal("first", await provider.GetAccessToken());

        // The first token is already inside the 60-second refresh window.
        keycloak.Body = """{"access_token":"second","expires_in":300,"refresh_token":"r3"}""";
        var tokens = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => provider.GetAccessToken()));
        Assert.All(tokens, token => Assert.Equal("second", token));
        Assert.Equal("second", await provider.GetAccessToken());
        Assert.Equal(2, keycloak.Calls);
        Assert.Equal("r2", keycloak.LastForm["refresh_token"]);
    }

    [Fact]
    public async Task IndependentProvidersReadTheRotatedTokenUnderTheSameFileLock()
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak { Delay = TimeSpan.FromMilliseconds(100) };
        using var client = new HttpClient(keycloak);
        var first = new TokenProvider { Client = client };
        var second = new TokenProvider { Client = client };
        await Task.WhenAll(first.GetAccessToken(), second.GetAccessToken());
        Assert.Equal(2, keycloak.Calls);
        Assert.Equal("r2", keycloak.LastForm["refresh_token"]);
    }

    /** A revoked or expired sign-in is the same to the person as none: sign in again. */
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task ARefusedRefreshMeansNotSignedIn(HttpStatusCode refusal)
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak { Status = refusal, Body = """{"error":"invalid_grant"}""" };

        Assert.Null(await new TokenProvider { Client = new HttpClient(keycloak) }.GetAccessToken());
    }

    /** Busy or broken, the sign-in service says nothing of the sign-in: a person told to sign in again does it for nothing. */
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "HTTP 429")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    [InlineData(HttpStatusCode.BadGateway, "HTTP 502")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "HTTP 503")]
    [InlineData(HttpStatusCode.OK, "its answer holds no token")]
    public async Task ABusySignInServiceIsNoRefusalAndTheSignInIsKept(HttpStatusCode status, string reason)
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak { Status = status, Body = "<html>Back soon</html>" };
        var provider = new TokenProvider { Client = new HttpClient(keycloak) };

        Assert.Equal($"ERROR: the ENCY sign-in service did not answer: {reason}. The stored sign-in is kept - try again in a few minutes",
            await new LibraryTools(new FakeToolsApi(), provider).ListLibraries());

        keycloak.Status = HttpStatusCode.OK;
        keycloak.Body = """{"access_token":"a1","expires_in":300,"refresh_token":"r2"}""";
        Assert.Equal("a1", await provider.GetAccessToken());
        Assert.Equal("r1", keycloak.LastForm["refresh_token"]);
    }

    /** A 200 that brings no token refuses nothing either. A refresh token it does bring has already replaced the old one. */
    [Theory]
    [InlineData("""{"expires_in":300,"refresh_token":"r2"}""", "r2")]
    [InlineData("""{"access_token":null,"refresh_token":"r2"}""", "r2")]
    [InlineData("""{"access_token":""}""", "r1")]
    [InlineData("""{"access_token":5}""", "r1")]
    [InlineData("[]", "r1")]
    public async Task AnAnswerWithoutATokenIsSaidToHoldNone(string body, string kept)
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak { Body = body };
        var provider = new TokenProvider { Client = new HttpClient(keycloak) };

        Assert.Equal("ERROR: the ENCY sign-in service did not answer: its answer holds no token. "
                     + "The stored sign-in is kept - try again in a few minutes",
            await new LibraryTools(new FakeToolsApi(), provider).ListLibraries());

        keycloak.Body = """{"access_token":"a1","expires_in":300}""";
        Assert.Equal("a1", await provider.GetAccessToken());
        Assert.Equal(kept, keycloak.LastForm["refresh_token"]);
    }

    /** A sign-in that is there and cannot be read is not a missing one: signing in again would meet the same file. */
    [Fact]
    public async Task ASignInFileThatCannotBeReadIsNamedAsThat()
    {
        using var auth = new AuthFile("""{"refresh_token":"r1","client_id":"tools-encycam"}""");
        var keycloak = new FakeKeycloak();
        var provider = new TokenProvider { Client = new HttpClient(keycloak) };

        using (new FileStream(auth.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.StartsWith("ERROR: could not read or save the stored sign-in: ",
                await new LibraryTools(new FakeToolsApi(), provider).ListLibraries());

        Assert.Equal(0, keycloak.Calls);
        Assert.Equal("a1", await provider.GetAccessToken());
    }

    /** One that can be read and holds no sign-in is none. */
    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"client_id":"tools-encycam"}""")]
    [InlineData("""{"refresh_token":5}""")]
    public async Task AFileThatHoldsNoSignInMeansNotSignedIn(string content)
    {
        using var auth = new AuthFile(content);
        var keycloak = new FakeKeycloak();

        Assert.Null(await new TokenProvider { Client = new HttpClient(keycloak) }.GetAccessToken());
        Assert.Equal(0, keycloak.Calls);
    }

    /** The file it is kept in is another matter: then nobody knows that it is kept. */
    [Fact]
    public async Task ASignInThatCannotBeSavedIsNotBlamedOnTheService()
    {
        var provider = new FailingTokens(new UnauthorizedAccessException("Access to the path is denied."));

        Assert.Equal("ERROR: could not read or save the stored sign-in: Access to the path is denied.",
            await new LibraryTools(new FakeToolsApi(), provider).ListLibraries());
    }
}

/** A temporary auth.json named by TOOLS_AUTH_FILE; null content means no file at all. */
internal sealed class AuthFile : IDisposable
{
    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tools-auth-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public AuthFile(string? content)
    {
        if (content != null) File.WriteAllText(Path, content);
        Environment.SetEnvironmentVariable("TOOLS_AUTH_FILE", Path);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TOOLS_AUTH_FILE", null);
        File.Delete(Path);
        File.Delete(Path + ".lock");
    }
}

/** Keycloak's token endpoint: counts the calls and keeps the last form it was sent. */
internal sealed class FakeKeycloak : HttpMessageHandler
{
    public int Calls;
    public Dictionary<string, string> LastForm { get; private set; } = new();
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public string Body { get; set; } = """{"access_token":"a1","expires_in":300,"refresh_token":"r2"}""";
    public TimeSpan Delay { get; init; } = TimeSpan.Zero;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        var form = await request.Content!.ReadAsStringAsync(ct);
        LastForm = form.Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        return new HttpResponseMessage(Status) { Content = new StringContent(Body) };
    }
}
