using System.Net;
using System.Text.Json;

namespace ToolsMcp;

/// <summary>
/// `tools-mcp login` signs in once through the browser (scope offline_access) and stores ONLY the
/// refresh token under %APPDATA%. Afterwards fresh access tokens are minted on demand.
/// TOOLS_TOKEN, when set, overrides everything: a CI/debug escape hatch. An access token lives
/// minutes, so it is no way to hand a session in.
/// </summary>
public class TokenProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /** The HTTP client for Keycloak's token endpoint, replaced in tests. */
    internal HttpClient Client { get; init; } = Http;

    /** One refresh at a time: Keycloak rotates refresh tokens, so a second refresh with the same token fails. */
    private readonly SemaphoreSlim _refreshing = new(1, 1);

    private readonly string _tokenEndpoint =
        Environment.GetEnvironmentVariable("TOOLS_KEYCLOAK_TOKEN_ENDPOINT")
        ?? $"{Brand.KeycloakUrl}realms/{Brand.KeycloakRealm}/protocol/openid-connect/token";

    private readonly string _clientId =
        Environment.GetEnvironmentVariable("TOOLS_CLIENT_ID") ?? Brand.KeycloakClient;

    // A reader must never see the previous access token with the next token's lifetime.
    private sealed record CachedToken(string Access, DateTimeOffset Until);
    private volatile CachedToken? _cached;

    /** How a person signs in again, for the replies that ask it of them; the hosted server says it its own way (CallerTokens). */
    public virtual string SignInFix => "run tools-mcp login";

    /** TOOLS_AUTH_FILE points the token file elsewhere; tests use it. */
    public static string AuthFilePath =>
        Environment.GetEnvironmentVariable("TOOLS_AUTH_FILE") is { Length: > 0 } file
            ? file
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Brand.AuthFolder, "auth.json");

    /// <summary>A fresh access token: the environment override, then the cache, then one minted from the stored
    /// refresh token. Null when the person never signed in or Keycloak refused the refresh; either way the
    /// remedy is `tools-mcp login`. A Keycloak that is busy, out of reach or answers without a token refused nothing, and
    /// a sign-in file that cannot be read is not a missing one: those are exceptions, and Replies.NoToken says them.</summary>
    public virtual async Task<string?> GetAccessToken()
    {
        var env = Environment.GetEnvironmentVariable("TOOLS_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var cached = _cached;
        if (cached != null && DateTimeOffset.UtcNow < cached.Until) return cached.Access;

        // An agent can call two tools at once. Both find the cache expired; the first refreshes and the
        // second waits, then takes what the first cached.
        await _refreshing.WaitAsync();
        try
        {
            cached = _cached;
            if (cached != null && DateTimeOffset.UtcNow < cached.Until) return cached.Access;

            string path = Path.GetFullPath(AuthFilePath);
            if (!File.Exists(path)) return null;
            using var fileLock = await LockAuthFile(path);
            var stored = ReadStored(path);
            if (stored.Refresh == null) return null;

            // Refresh with the client that ISSUED the token: a refresh token belongs to its client.
            using var resp = await Client.PostAsync(_tokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = stored.ClientId ?? _clientId,
                ["refresh_token"] = stored.Refresh,
            }));
            if (resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) return null;
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode}", null, resp.StatusCode);
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            // Keycloak rotates refresh tokens: keep the newest one.
            if (TextOf(doc.RootElement, "refresh_token") is { Length: > 0 } newRefresh)
                SaveRefreshToken(path, newRefresh, stored.ClientId ?? _clientId);
            if (TextOf(doc.RootElement, "access_token") is not { Length: > 0 } access)
                throw new JsonException("no access_token in the answer");
            int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 300;
            _cached = new CachedToken(access, DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, expiresIn - 60d)));
            return access;
        }
        finally { _refreshing.Release(); }
    }

    /**
     * Sign in through the ENCY sign-in page in a browser: this tool has no business seeing anyone's password, and
     * two-factor and SSO only work there. It is the only way: the site's client has Direct Access Grants off.
     */
    public async Task<int> LoginBrowser()
    {
        string? refresh = await BrowserLogin.SignIn(_tokenEndpoint, _clientId, OpenInBrowser, Console.Error.WriteLine, Http);
        if (refresh == null) return 1;
        string path = Path.GetFullPath(AuthFilePath);
        string dir = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var fileLock = await LockAuthFile(path);
        SaveRefreshToken(path, refresh, _clientId);
        Console.WriteLine("Signed in to " + Brand.Product + ". Tokens are minted automatically from now on (stored: "
                          + AuthFilePath + ").");
        return 0;
    }

    private static Task OpenInBrowser(string url)
    {
        try
        {
            // UseShellExecute hands the URL to the default browser rather than trying to execute it.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            // Not fatal: the address was printed, and pasting it by hand works the same.
            Console.Error.WriteLine("Could not open the browser (" + e.Message + ") - open the address above.");
        }
        return Task.CompletedTask;
    }

    private record Stored(string? Refresh, string? ClientId);

    // All editors lock the same persistent sidecar. Replacing auth.json leaves the lock in place;
    // closing the handle (including process exit) releases it.
    private static async Task<FileStream> LockAuthFile(string path)
    {
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35 && wait.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(50);
            }
        }
    }

    /** The sign-in the file holds, none where it holds something else. A file that cannot be read is neither: it throws. */
    private static Stored ReadStored(string path)
    {
        string text = File.ReadAllText(path);
        try
        {
            using var doc = JsonDocument.Parse(text);
            return new Stored(TextOf(doc.RootElement, "refresh_token"), TextOf(doc.RootElement, "client_id"));
        }
        catch (JsonException) { return new Stored(null, null); }
    }

    /** A field's text; null where there is no such field, no text in it, or no object to look in. */
    private static string? TextOf(JsonElement json, string field) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    /**
     * The refresh token is an offline session: whoever reads the file acts as the account. On Unix the file is the
     * owner's alone (0600) and a folder created for it 0700; under the usual umask 022 they came out
     * world-readable in dmc-mcp.
     */
    private static void SaveRefreshToken(string path, string refresh, string clientId)
    {
        var json = JsonSerializer.Serialize(new { refresh_token = refresh, client_id = clientId });
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var file = new FileStream(temporary, options))
            using (var writer = new StreamWriter(file))
                writer.Write(json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
