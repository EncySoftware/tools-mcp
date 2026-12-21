using ToolsMcp;
using Xunit;

public class BrowserLoginTests
{
    [Theory]
    [InlineData("code=private-code&state=wrong&error=private-error", "did not match")]
    [InlineData("code=private-code", "did not match")]
    [InlineData("state=right&error=private-error&code=private-code", "declined")]
    [InlineData("state=right&code=%20", "without a code")]
    public async Task InvalidCallbacksFailWithoutExchangingOrEchoingInput(string query, string reason)
    {
        var cb = BrowserLogin.Read(new Uri("http://localhost/callback?" + query));
        var log = new List<string>();
        string? page = null;
        var result = await BrowserLogin.CompleteCallback(cb, "right",
            _ => throw new InvalidOperationException("unexpected exchange"), log.Add,
            html => { page = html; return Task.CompletedTask; });

        Assert.Null(result);
        Assert.Contains(reason, Assert.Single(log));
        Assert.Contains("Sign-in failed", page);
        Assert.DoesNotContain("private-", page + log[0]);
    }

    [Theory]
    [InlineData(null, "Sign-in failed")]
    [InlineData("private-token", "Signed in to ENCY tools")]
    public async Task BrowserReportsSuccessOnlyAfterSuccessfulExchange(string? token, string expected)
    {
        string? page = null;
        var result = await BrowserLogin.CompleteCallback(new("private-code", "right", null), "right",
            code =>
            {
                Assert.Null(page);
                Assert.Equal("private-code", code);
                return Task.FromResult(token);
            }, _ => { }, html => { page = html; return Task.CompletedTask; });
        Assert.Equal(token, result);
        Assert.Contains(expected, page);
        Assert.DoesNotContain("private-", page);
    }

    /** PKCE S256, and offline_access - without it the refresh token dies with the browser session. */
    [Fact]
    public void TheAuthorizeUrlCarriesPkceAndOfflineAccess()
    {
        string url = BrowserLogin.AuthorizeUrl(
            "https://webservices.encycam.com/keycloak/realms/licsys/protocol/openid-connect/auth",
            Brand.KeycloakClient, "http://localhost:5000/callback", "state",
            BrowserLogin.ChallengeFor(BrowserLogin.NewVerifier()));

        Assert.Contains("client_id=tools-encycam", url);
        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("offline_access", url);
    }
}
