using System.ComponentModel;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ToolsMcp;
using Xunit;

/** What the next call says of a call whose reply never left the server. */
[SupportedOSPlatform("windows")]
public class UnheardRepliesTests
{
    [Theory]
    [InlineData(12, "after 12 s", false)]
    [InlineData(59.9, "after 60 s", true)]
    [InlineData(1800, "after 30 min", false)]
    public void OnlyACallCancelledAfterAboutAMinuteIsPutDownToTheClientsLimit(double seconds, string after, bool limit)
    {
        string note = UnheardReplies.Note("import_project_gtc", TimeSpan.FromSeconds(seconds), "Done.");
        Assert.StartsWith("NOTE: an earlier call of import_project_gtc was cancelled " + after, note);
        Assert.EndsWith("\nDone.", note);
        Assert.Equal(limit, note.Contains("The client's own time limit probably ended it: the README says under \"Change the open ENCY project\""));
    }

    /** A command added later is easy to forget here: all that ask in a window, and the simulation. */
    [Fact]
    public void KeptAreTheRepliesOfEveryWriteAndOfTheSimulation()
    {
        var writes = typeof(ServeCommand).Assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttribute<DescriptionAttribute>()?.Description.EndsWith(LiveProjectChangeTools.Asks) == true)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name!).ToList();
        Assert.Equal(7, writes.Count);
        Assert.Equal(writes.Append("simulate_project_tool_assemblies").Order(), UnheardReplies.Commands.Order());
    }

    /** A preview writes nothing: a reply that waits rides on it, and its own cancel holds no write back and keeps no note. */
    [Fact]
    public async Task APreviewIsNoWrite()
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());
        var calls = new Calls(server);
        await calls.Cancelled("import_project_gtc");

        Assert.Equal("NOTE, made", await calls.Made("apply_operation_cutting", preview: true));
        calls.Clock.Pass(5); // the note is read by now

        // the preview goes on in ENCY after its cancel
        var running = new TaskCompletionSource();
        using var cancel = new CancellationTokenSource();
        var preview = calls.Call("apply_operation_cutting", cancel.Token, running.Task, preview: true);
        cancel.Cancel();
        Assert.Equal("made", await calls.Made("import_project_gtc"));
        running.SetResult();
        await preview;
        Assert.Equal("made", await calls.Made("import_project_gtc"));
    }

    /** A write refused into a call that is cancelled reaches nobody: the note waits for a call that is heard. */
    [Fact]
    public async Task ARefusalNobodyHearsKeepsTheNote()
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());
        var calls = new Calls(server);
        await calls.Cancelled("import_project_gtc");

        await calls.Call("import_project_gtc", new CancellationToken(canceled: true));

        Assert.Equal("NOTE, made", await calls.Made("list_libraries"));
    }

    /**
     * An agent sends the calls of one turn before it has read any of their replies. So a write that comes right after a reply
     * with a note is not made either; one that comes once there has been time to read it is.
     */
    [Fact]
    public async Task AWriteRightAfterTheRefusalThatCarriedTheNoteIsNotMade()
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());
        var calls = new Calls(server);
        await calls.Cancelled("import_project_gtc");

        var first = await calls.Call("import_project_gtc");
        Assert.True(first.IsError);
        Assert.StartsWith("NOTE: ", Said(first));
        calls.Clock.Pass(1);
        var second = await calls.Call("install_shelf_in_project");
        Assert.True(second.IsError);
        Assert.Equal("ERROR: this call was not made. Read the note of the reply before this one first. "
            + "If the write is still needed, call again in a few seconds.", Said(second));
        // a refusal carries no note, so it starts no time of its own
        calls.Clock.Pass(3);
        Assert.True((await calls.Call("import_project_gtc")).IsError);
        calls.Clock.Pass(1);
        Assert.Equal("made", await calls.Made("import_project_gtc"));
    }

    [Fact]
    public async Task AWriteRightAfterAReplyThatCarriedTheNoteIsNotMade()
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());
        var calls = new Calls(server);
        await calls.Cancelled("import_project_gtc");

        Assert.Equal("NOTE, made", await calls.Made("list_libraries"));
        Assert.True((await calls.Call("import_project_gtc")).IsError);
        // reading goes on, and so does a preview
        Assert.Equal("made", await calls.Made("list_libraries"));
        Assert.Equal("made", await calls.Made("apply_operation_cutting", preview: true));
        calls.Clock.Pass(5);
        Assert.Equal("made", await calls.Made("import_project_gtc"));
    }

    /** A simulation writes nothing into the project: neither a note that waits nor one just given holds it back. */
    [Fact]
    public async Task ASimulationIsNotHeldByANote()
    {
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions());
        var calls = new Calls(server);
        await calls.Cancelled("import_project_gtc");

        Assert.Equal("NOTE, made", await calls.Made("simulate_project_tool_assemblies"));
        Assert.Equal("made", await calls.Made("simulate_project_tool_assemblies"));
    }

    private static string Said(CallToolResult result) => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    /** Calls through the filter, as the server makes them. A call that reaches its tool replies "made". */
    private sealed class Calls(McpServer server)
    {
        public TickingClock Clock { get; } = new();
        private UnheardReplies? _replies;
        private int _id;

        public async Task<CallToolResult> Call(string tool, CancellationToken cancel = default, Task? runs = null, bool preview = false,
            Action? starts = null)
        {
            var given = new CallToolRequestParams
            {
                Name = tool,
                Arguments = new Dictionary<string, JsonElement> { ["previewOnly"] = JsonSerializer.SerializeToElement(preview) },
            };
            var request = new RequestContext<CallToolRequestParams>(server,
                new JsonRpcRequest { Method = RequestMethods.ToolsCall, Id = new RequestId(++_id) }, given);
            return await (_replies ??= new(Clock)).Filter(async (_, _) =>
            {
                starts?.Invoke();
                if (runs != null) await runs;
                return new CallToolResult { Content = [new TextContentBlock { Text = "made" }] };
            })(request, cancel);
        }

        /** What the caller reads: "NOTE" for a note of an earlier call, and the reply of this one. */
        public async Task<string> Made(string tool, bool preview = false) =>
            string.Join(", ", (await Call(tool, preview: preview)).Content.OfType<TextContentBlock>()
                .Select(t => t.Text.StartsWith("NOTE: ", StringComparison.Ordinal) ? "NOTE" : t.Text));

        /** A call that is cancelled while its tool runs. */
        public async Task Cancelled(string tool)
        {
            using var cancel = new CancellationTokenSource();
            await Call(tool, cancel.Token, starts: cancel.Cancel);
        }
    }
}
