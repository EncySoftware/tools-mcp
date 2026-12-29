using System.Globalization;
using System.Text.Json;

namespace ToolsMcp;

/// <summary>
/// What every tool says, the same way: prose for a person and the ids an agent needs next. An error starts with
/// "ERROR:" and carries its fix, and no exception escapes - an agent reads a reply, not a stack trace.
/// </summary>
internal static class Replies
{
    public const string InEncy = "In ENCY: Tools catalogue → My warehouse → Add to project for assemblies or Install library for components.";

    /// <summary>Runs a tool's body with the person's token, and turns every way it can go wrong into a reply.</summary>
    public static async Task<string> WithToken(TokenProvider tokens, Func<string, Task<string>> body)
    {
        string? token;
        try { token = await tokens.GetAccessToken(); }
        catch (Exception e) { return "ERROR: " + NoToken(e); }
        if (token == null) return "ERROR: not signed in - " + tokens.SignInFix;
        try { return await body(token); }
        catch (ToolsHttpException e) { return Explain(e, tokens.SignInFix); }
        catch (UnreadableAnswerException e) { return "ERROR: " + e.Message; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return "ERROR: tools.encycam.com did not answer: " + e.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "ERROR: could not write the file: " + e.Message;
        }
        catch (Exception e) { return "ERROR: " + e.Message; }
    }

    /// <summary>
    /// Why there is no token, when nobody refused the sign-in: the service that renews it is busy or out of reach, and
    /// signing in again would not help, or the file it is kept in cannot be used.
    /// </summary>
    public static string NoToken(Exception e) => e is IOException or UnauthorizedAccessException
        ? "could not read or save the stored sign-in: " + e.Message
        : $"the ENCY sign-in service did not answer: {(e is JsonException ? "its answer holds no token" : e.Message.TrimEnd('.'))}. "
          + "The stored sign-in is kept - try again in a few minutes";

    /// <summary>
    /// A refusal in words: 401 is a sign-in to renew (signInFix says how), 429 a site that has only to be asked again;
    /// anything else is the server's own reason.
    /// </summary>
    public static string Explain(ToolsHttpException e, string signInFix)
    {
        if (e.Status == 401) return "ERROR: the sign-in has expired or was refused - " + signInFix;
        if (IsNotFound(e)) return "ERROR: not found - an id is wrong, or it names something this account cannot see";
        return "ERROR: " + Reason(e) + (e.Status == Busy ? " - ask again in a minute" : "");
    }

    private const int Busy = 429;

    /// <summary>Why the site refused. Its own words for a busy site ("too many concurrent analog searches") tell a person nothing.</summary>
    public static string Reason(ToolsHttpException e) => e.Status == Busy ? "the catalogue is busy with other requests right now"
        : ServerMessage(e.Body) is { Length: > 0 } reason ? reason : "tools.encycam.com answered " + e.Status;

    /// <summary>
    /// The site's 404 for an id, which it gives for one that names nothing and for one that names what the account may not
    /// see. Its words for the two have differed by route and by release: the difference is not for a reply to pass on.
    /// </summary>
    public static bool IsNotFound(ToolsHttpException e) =>
        e.Status == 404 && !IsPage(e.Body) && ServerMessage(e.Body) is "" or "404 NOT_FOUND" or "not found" or "component not found";

    /// <summary>While the site is released the web server answers in its place, with a page: that is for a browser, and says nothing of the request.</summary>
    private static bool IsPage(string body) => body.AsSpan().TrimStart().StartsWith("<");

    /// <summary>The "message" of the backend's error JSON ({"status":400,"message":"…"}), else the body itself unless it is a page.</summary>
    public static string ServerMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } message)
                return message;
        }
        catch (JsonException) { }
        if (IsPage(body)) return "";
        string trimmed = body.Trim();
        return trimmed.Length > 300 ? trimmed[..300] : trimmed;
    }

    /// <summary>One component on one line, with its id - the handle every other tool takes.</summary>
    public static string Line(Component c)
    {
        var parts = new List<string>();
        if (c.Maker != null) parts.Add(c.Maker);
        parts.Add(c.KitName);
        parts.Add(c.Section);
        if (c.DiameterMm is { } d) parts.Add("Ø" + Mm(d) + " mm");
        if (c.LengthMm is { } l) parts.Add("L " + Mm(l) + " mm");
        // SA-11 TS-04: an insert is no ENCY component of its own; picked with the holder it seats in, it gives the
        // holder its corner radius
        // an ENCY 2 row goes into a .db of its own library and nowhere else: no library on the site takes it (CAM-2510)
        bool shelved = c.CanSaveToLibrary ?? c.EncyVersion != 2;
        parts.Add(c.Pullable
            ? c.EncyVersion == 2 ? "goes into a .db kit of its ENCY 2 library alone; no library or assembly takes it"
                : shelved ? "can go into a kit" : "can go into a kit, but no library or assembly takes it"
            : c.Section.StartsWith("INS", StringComparison.OrdinalIgnoreCase)
                ? "goes into a kit with its holder (pick both: the holder takes its corner radius)"
                : "cannot go into a kit");
        var files = new List<string>();
        if (c.Model) files.Add("model");
        if (c.Drawing) files.Add("drawing");
        if (c.Picture) files.Add("photo");
        if (files.Count > 0) parts.Add(string.Join("|", files));
        return $"{c.Name} [id {c.Id}] - " + string.Join(", ", parts);
    }

    /** 10, not 10.0; 7.5, not 7,5 - whatever the machine's culture. */
    public static string Mm(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
