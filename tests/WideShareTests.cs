using ToolsMcp;
using Xunit;

/**
 * A wider share of the hosted server's links for people named in TOOLS_MCP_WIDE_SHARE, until the date in
 * TOOLS_MCP_WIDE_SHARE_UNTIL: a week of bulk GTC imports that the usual 300 MB an hour stalled (core team, 2026-12-09).
 */
public sealed class WideShareTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tools-wide-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset End = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private DateTimeOffset _now = new(2026, 12, 9, 14, 0, 0, TimeSpan.Zero);
    private long _free = 100L * 1024 * MB; // the disk's free space before the store kept anything

    /** The disk's free space as the store reads it: less what the store holds now. */
    private long Free() => _free - (Directory.Exists(_root)
        ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
        : 0);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /** Links of the small store: 1 MB a file, 3 MB a person, 5 MB in all. */
    private LinkFiles Links(WideShare? wide) =>
        new(new DownloadStore(_root, () => _now, 1 * MB, 3 * MB, 5 * MB, Free), "https://tools.test", wide, () => _now);

    private static WideShare Share(string names) => WideShare.Parse(names, "2026-12-14").Share!;

    private static Caller Person(string sub, string username, string? email = null) =>
        Caller.Person("tok-" + sub, username, TestIssuer.Issuer, sub, [username, email]);

    /** Delivers n files of 1 MB as the person; how many were kept before the first refusal, and that refusal. */
    private static (int Kept, string? Refusal) Deliver(LinkFiles links, Caller person, int n)
    {
        using var _ = Caller.Enter(person);
        for (var i = 0; i < n; i++)
        {
            try { links.Deliver(new DownloadedFile($"b{i:000}-gtc.zip", new byte[MB]), null); }
            catch (DownloadStore.FullException e) { return (i, e.Message); }
        }
        return (n, null);
    }

    [Fact]
    public void ANamedPersonKeepsPastTheUsualShareAndTheUsualTotal()
    {
        var links = Links(Share("anna, someone@example.com"));
        Assert.Equal((7, null), Deliver(links, Person("sub-anna", "anna"), 7)); // 7 MB: past 3 MB a person and 5 MB in all
    }

    [Fact]
    public void EveryoneElseKeepsTheUsualShareAndTheirRoomWhileItLasts()
    {
        var links = Links(Share("anna"));
        Deliver(links, Person("sub-anna", "anna"), 7);
        var boris = Person("sub-boris", "boris", "boris@example.com");
        Assert.Equal((3, "your links hold 3 MB - wait for older ones to expire (1 hour)"), Deliver(links, boris, 4));
    }

    [Fact]
    public void WhenTheDatePassesTheUsualShareIsBack()
    {
        var links = Links(Share("anna"));
        _now = End - TimeSpan.FromMinutes(30);
        var anna = Person("sub-anna", "anna");
        Assert.Equal((4, null), Deliver(links, anna, 4));
        _now = End + TimeSpan.FromMinutes(1); // the four links still live for half an hour, now over the usual 3 MB
        Assert.Equal((0, "your links hold 3 MB - wait for older ones to expire (1 hour)"), Deliver(links, anna, 1));
    }

    [Fact]
    public void WithoutAWiderShareEveryoneHasTheUsualOne() =>
        Assert.Equal((3, "your links hold 3 MB - wait for older ones to expire (1 hour)"),
            Deliver(Links(null), Person("sub-anna", "anna"), 4));

    /** He was not sure which of his names the realm gives: any of them, by username or email, in any case. */
    [Theory]
    [InlineData("anna", null)]
    [InlineData("Anna", null)]
    [InlineData("annie", "ANNA@example.org")]
    [InlineData("anna@example.com", "anna@example.com")]
    public void TheNameIsTheTokensUsernameOrEmailInAnyCase(string username, string? email)
    {
        var links = Links(Share("anna anna@example.com;anna@example.org"));
        Assert.Equal((4, null), Deliver(links, Person("sub-anna", username, email), 4));
    }

    [Fact]
    public void ANameNotOnTheListIsNotEnough()
    {
        var links = Links(Share("anna@example.com"));
        Assert.Equal(3, Deliver(links, Person("sub-x", "anna", "anna@example.net"), 4).Kept);
    }

    [Fact]
    public void ItIsNeverGivenForGood()
    {
        foreach (var until in new[] { null, "", "next week", "14.12.2026" })
        {
            var (share, error) = WideShare.Parse("anna", until);
            Assert.Null(share);
            Assert.Equal("set TOOLS_MCP_WIDE_SHARE_UNTIL to the date the wider share ends, like 2026-12-14 (UTC): it is never given for good", error);
        }
        Assert.Equal((null, null), WideShare.Parse(null, "2026-12-14"));
        Assert.Equal((null, null), WideShare.Parse(" , ", null));
    }

    /** "Make sure it is enough" (2026-12-09): the room is set in TOOLS_MCP_WIDE_SHARE_GB, 4 GB when left out. */
    [Fact]
    public void ItsRoomIsSetInGigabytes()
    {
        Assert.Equal(4L * 1024 * MB, Share("anna").Room);
        Assert.Equal(4L * 1024 * MB, WideShare.Parse("anna", "2026-12-14", " ").Share!.Room);
        var wide = WideShare.Parse("anna", "2026-12-14", "20").Share!;
        Assert.Equal(20L * 1024 * MB, wide.Room);
        Assert.StartsWith("a wider share of links (20 GB) for 1 names", wide.ToString());
        foreach (var gb in new[] { "0", "-1", "65", "4.5", "4GB", "lots" })
            Assert.Equal((null, "TOOLS_MCP_WIDE_SHARE_GB must be a whole number of gigabytes from 1 to 64, like 16"),
                WideShare.Parse("anna", "2026-12-14", gb));
    }

    /** The disk is the site's and its database's too: while the share lasts no link takes it below 5 GB free. */
    [Fact]
    public void ItNeverTakesTheDiskBelowFiveGigabytesFree()
    {
        var links = Links(Share("anna"));
        _free = 5L * 1024 * MB + MB; // one more megabyte fits
        Assert.Equal((1, "the server's file space is full - try again later"), Deliver(links, Person("sub-anna", "anna"), 2));
        _free -= 1;
        Assert.Equal((0, "the server's file space is full - try again later"),
            Deliver(links, Person("sub-boris", "boris", "boris@example.com"), 1));
    }

    [Fact]
    public void ItEndsAtTheStartOfTheDateInUtcOrAtTheGivenTime()
    {
        Assert.Equal(End, WideShare.Parse("anna", "2026-12-14").Share!.Until);
        Assert.Equal(End, WideShare.Parse("anna", "2026-12-14T03:00:00+03:00").Share!.Until);
    }

    /** The startup line says it is on, and till when - but names nobody (privacy policy, WEB-345). */
    [Fact]
    public void ItIsDescribedWithoutTheNames()
    {
        var text = Share("anna, anna@example.com, anna@example.org").ToString();
        Assert.Equal("a wider share of links (4 GB) for 3 names until 2026-12-14 00:00 UTC", text);
        Assert.DoesNotContain("anna", text);
    }
}
