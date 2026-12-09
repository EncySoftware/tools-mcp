using System.Security.Cryptography;
using System.Text;

namespace ToolsMcp;

/// <summary>
/// Who a call on the hosted server runs as: the person whose access token the request carries, and every tools.encycam.com
/// call of the request then carries that token. There is no key and no account of the server's own (unlike dmc-mcp): a
/// shared account would put everyone's tools into one account's libraries. The door sets the caller for the length of
/// one HTTP request; the tools read <see cref="Current"/> through CallerTokens. It lives in an AsyncLocal, never in a
/// field of a singleton, and the holder is emptied when the request ends, so work that outlives the request keeps
/// neither the person nor the token. The token is never shown: ToString and every message use the name, caches use
/// <see cref="TokenHash"/>.
/// </summary>
public sealed class Caller
{
    private Caller(string? accessToken, string name, string owner, string tokenHash)
    {
        AccessToken = accessToken;
        Name = name;
        Owner = owner;
        TokenHash = tokenHash;
    }

    /** The person's access token, for tools.encycam.com calls of this request only. */
    public string? AccessToken { get; }

    /** For messages: the token's preferred_username (or email, or subject). */
    public string Name { get; }

    /**
     * Whose files and calls: "user:" and an HMAC of issuer and subject - the same person with any of their tokens. Its key
     * is drawn when the process starts and is never written anywhere (privacy policy, WEB-345): nobody who knows an account
     * id can work out its mark, and a restart gives everyone a new one, which the log's 14 days and a link's hour allow.
     */
    public string Owner { get; }

    /** SHA-256 of the token: what a per-token cache is keyed by, never the token itself. Empty for the server. */
    public string TokenHash { get; }

    public bool IsUser => AccessToken != null;

    /**
     * The names the token gives the person - its preferred_username and email - for a <see cref="WideShare"/> to know them
     * by. Held for the request only and never written to a log.
     */
    public IReadOnlyList<string> Names { get; private init; } = [];

    /** A person who came in with their own token; issuer and subject come from the checked token, names from its claims. */
    internal static Caller Person(string accessToken, string name, string issuer, string subject, IEnumerable<string?>? names = null) =>
        new(accessToken, name, "user:" + Mark(issuer + "\n" + subject), Sha256(accessToken))
        {
            Names = (names ?? [name]).OfType<string>().Where(n => n.Length > 0).Distinct().ToList(),
        };

    public override string ToString() => IsUser ? "the person " + Name : Name;

    private static readonly byte[] MarkKey = RandomNumberGenerator.GetBytes(32);

    private static string Mark(string s) =>
        Convert.ToHexString(HMACSHA256.HashData(MarkKey, Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static string Sha256(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    // --------------------------------------------------------------------- the current request's caller

    private sealed class Holder
    {
        public Caller? Caller;
    }

    private static readonly AsyncLocal<Holder?> Ambient = new();

    /** The caller of the request this code runs for; null outside a request (stdio, background services). */
    public static Caller? Current => Ambient.Value?.Caller;

    /** Makes caller current for what follows in this async flow, until the returned scope is disposed. */
    public static IDisposable Enter(Caller caller)
    {
        var holder = new Holder { Caller = caller };
        Ambient.Value = holder;
        return new Scope(holder);
    }

    private sealed class Scope(Holder holder) : IDisposable
    {
        // Emptied, not swapped: a context captured during the request still points at this holder.
        public void Dispose() => holder.Caller = null;
    }
}
