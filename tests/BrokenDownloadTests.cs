using System.Net;
using System.Net.Sockets;
using System.Text;
using ToolsMcp;
using Xunit;
using static TestIds;

/**
 * A file that stops coming halfway: the connection drops, or stays open with nothing more on it. Over a real connection,
 * since it is HttpClient that names the first and nobody that names the second.
 */
public sealed class BrokenDownloadTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tools-broken-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    /** A site whose every answer is the start of a file: 10 bytes of 1000, and then a hang-up or silence. */
    private sealed class HalfSite : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _closing = new();
        private readonly List<TcpClient> _clients = [];
        private readonly Task _serving;

        public HalfSite(bool hangsUp, HttpStatusCode status = HttpStatusCode.OK)
        {
            _listener.Start();
            _serving = Serve(hangsUp, (int)status);
        }

        public ToolsApi Api => new(new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/api") { Patience = TimeSpan.FromMilliseconds(300) };

        private async Task Serve(bool hangsUp, int status)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_closing.Token);
                    var stream = client.GetStream();
                    await stream.ReadAsync(new byte[8192], _closing.Token);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status} x\r\nContent-Type: application/zip\r\nContent-Length: 1000\r\n\r\n0123456789"), _closing.Token);
                    if (hangsUp) client.Client.Shutdown(SocketShutdown.Send);
                    _clients.Add(client);
                }
            }
            catch (OperationCanceledException) { }
        }

        public void Dispose()
        {
            _closing.Cancel();
            _serving.GetAwaiter().GetResult();
            _clients.ForEach(client => client.Dispose());
            _listener.Stop();
        }
    }

    [Theory]
    [InlineData(true, "The response ended prematurely")]
    [InlineData(false, "no data came for")]
    public async Task ABrokenDownloadIsNotBlamedOnTheDiskAndLeavesNoFile(bool hangsUp, string reason)
    {
        using var site = new HalfSite(hangsUp);
        var tools = new BuildTools(site.Api, new FakeTokens());

        string kit = await tools.BuildKit("Mills", [G("c1")], folder: _folder).WaitAsync(TimeSpan.FromSeconds(10));
        string gtc = await tools.BuildGtcPackage("Mills", [G("c1")], _folder).WaitAsync(TimeSpan.FromSeconds(10));

        foreach (string reply in new[] { kit, gtc })
        {
            Assert.StartsWith("ERROR: the download from tools.encycam.com broke off: " + reason, reply);
            Assert.EndsWith(". Nothing was saved - try again", reply);
        }
        Assert.Empty(Directory.Exists(_folder) ? Directory.GetFiles(_folder) : []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABrokenPackageBecomesNoLink(bool hangsUp)
    {
        using var site = new HalfSite(hangsUp);
        var store = new DownloadStore(_folder, () => DateTimeOffset.UtcNow);
        using var package = await site.Api.BuildGtcPackage("Mills", ["c1"], "t");

        await Assert.ThrowsAsync<BrokenDownloadException>(() =>
            store.KeepGtc(package, "user:anna", store.Usual).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Empty(Directory.GetDirectories(_folder));
    }

    /** The site's refusal of a file is a body too, and one that never ends held the tool for good. */
    [Fact]
    public async Task ARefusalThatStandsStillIsGivenUp()
    {
        using var site = new HalfSite(hangsUp: false, HttpStatusCode.BadGateway);

        string reply = await new BuildTools(site.Api, new FakeTokens()).BuildKit("Mills", [G("c1")], folder: _folder)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("ERROR: tools.encycam.com did not answer", reply);
    }

    /** What the disk refuses is still the disk's. */
    [Fact]
    public async Task AFolderThatCannotBeMadeIsTheDisksFault()
    {
        Directory.CreateDirectory(_folder);
        string file = Path.Combine(_folder, "not-a-folder");
        File.WriteAllText(file, "");

        string reply = await new BuildTools(new FakeToolsApi(), new FakeTokens()).BuildKit("Mills", [G("c1")], folder: file);

        Assert.StartsWith("ERROR: could not write the file: ", reply);
    }
}
