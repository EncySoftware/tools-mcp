using System.Globalization;

namespace ToolsMcp;

/// <summary>
/// A wider share of the hosted server's links for the people named in TOOLS_MCP_WIDE_SHARE (the username or the email
/// their token gives), until the date in TOOLS_MCP_WIDE_SHARE_UNTIL: a week of bulk GTC imports that the usual 300 MB an
/// hour stalled (core team, 2026-12-09). The room is TOOLS_MCP_WIDE_SHARE_GB, 4 GB when left out. While it lasts the
/// server's total grows by the same room, so everyone else keeps theirs, and no link takes the disk below 5 GB free; when
/// the date passes it ends by itself. It is never given for good: names without the date stop the server.
/// </summary>
public sealed class WideShare
{
    private const long GB = 1024L * 1024 * 1024;

    /** The disk a link never takes below while the share lasts: the site, its database and other services use it too. */
    public const long KeepFree = 5 * GB;

    private WideShare(IReadOnlySet<string> names, DateTimeOffset until, long room)
    {
        Names = names;
        Until = until;
        Room = room;
    }

    /** What a named person's links may hold instead of the usual share; the server's total grows by as much. */
    public long Room { get; }

    /** Usernames and emails, matched in any case. */
    public IReadOnlySet<string> Names { get; }

    /** When it ends. */
    public DateTimeOffset Until { get; }

    /** The limits of the caller's call: the usual ones once it has ended; until then a grown total, and the room itself for a named person. */
    public DownloadStore.Room For(Caller caller, DownloadStore.Room usual, DateTimeOffset now)
    {
        if (now >= Until) return usual;
        var total = usual.Total + Room;
        return caller.Names.Any(Names.Contains)
            ? new DownloadStore.Room(Room, total, KeepFree)
            : usual with { Total = total, KeepFree = KeepFree };
    }

    /** From the environment: nothing without names, and an error for names without the date it ends or a room out of bounds. */
    public static (WideShare? Share, string? Error) Parse(string? names, string? until, string? gigabytes = null)
    {
        var list = (names ?? "").Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (list.Length == 0) return (null, null);
        if (!TryEnd(until, out var end))
            return (null, "set TOOLS_MCP_WIDE_SHARE_UNTIL to the date the wider share ends, like 2026-12-14 (UTC): it is never given for good");
        var gb = 4;
        if (!string.IsNullOrWhiteSpace(gigabytes)
            && !(int.TryParse(gigabytes.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out gb) && gb is >= 1 and <= 64))
            return (null, "TOOLS_MCP_WIDE_SHARE_GB must be a whole number of gigabytes from 1 to 64, like 16");
        return (new WideShare(new HashSet<string>(list, StringComparer.OrdinalIgnoreCase), end, gb * GB), null);
    }

    /** A date is its start in UTC; a time is taken with its offset. */
    private static bool TryEnd(string? text, out DateTimeOffset end)
    {
        end = default;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        return DateTimeOffset.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, utc, out end)
               || text.Contains('T') && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, utc, out end);
    }

    /** For the startup line: how many names, never which (privacy policy, WEB-345). */
    public override string ToString() =>
        $"a wider share of links ({Room / GB} GB) for {Names.Count} names until " +
        Until.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
}
