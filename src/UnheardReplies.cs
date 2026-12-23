using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/**
 * No reply to a cancelled call leaves the server, yet a command that changes the open project may have written by then, and
 * the speeds that ENCY overwrote stand only in its reply. So the next call of any tool gives it, once. A write asked for
 * before that is not made: it is most often the same one again, and a package imported twice puts its tools in twice.
 */
internal sealed class UnheardReplies
{
    /** Their reply says what happened and cannot be asked for again: every write into the open project, and the simulation. */
    internal static readonly HashSet<string> Commands =
    [
        "import_project_gtc", "install_shelf_in_project", "apply_operation_cutting", "assign_installed_operation_tool",
        "assign_operation_mill", "assign_operation_drill", "apply_project_tool_changes", Simulation,
    ];

    private const string Simulation = "simulate_project_tool_assemblies";

    private readonly ConcurrentQueue<string> _notes = new();
    private int _ending; // cancelled writes whose reply is still being made

    public McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancel) =>
        {
            // a preview reads only and can be asked for again, so it counts as neither
            bool command = request.Params is { } call && Commands.Contains(call.Name) && !Preview(call);
            // a simulation changes nothing in the project, and runs on for minutes after its cancel
            bool writes = command && request.Params!.Name != Simulation;
            if (writes && (Volatile.Read(ref _ending) > 0 || !_notes.IsEmpty)) return NotMade(cancel.IsCancellationRequested);
            var watch = Stopwatch.StartNew();
            TimeSpan? cancelled = null;
            var registration = cancel.Register(() =>
            {
                cancelled = watch.Elapsed;
                if (writes) Interlocked.Increment(ref _ending);
            });
            try
            {
                var result = await next(request, cancel);
                if (!cancel.IsCancellationRequested)
                {
                    // ahead of the reply: a long one may be cut at its end
                    if (Taken() is { Count: > 0 } notes) result.Content = [.. notes, .. result.Content];
                }
                else if (command)
                {
                    var note = Note(request.Params!.Name, cancelled ?? watch.Elapsed,
                        string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
                    _notes.Enqueue(note);
                    // where the server ends before another call, the log is where it can be read
                    request.Services?.GetService<ILogger<UnheardReplies>>()?.LogWarning("{Note}", note);
                }
                return result;
            }
            finally
            {
                registration.Dispose(); // waits for the callback where it is running
                if (writes && cancelled != null) Interlocked.Decrement(ref _ending);
            }
        };

    private List<ContentBlock> Taken()
    {
        var notes = new List<ContentBlock>();
        while (_notes.TryDequeue(out var note)) notes.Add(new TextContentBlock { Text = note });
        return notes;
    }

    private static bool Preview(CallToolRequestParams call) => call.Name == "apply_operation_cutting"
        && call.Arguments?.TryGetValue("previewOnly", out var said) == true && said.ValueKind == JsonValueKind.True;

    private CallToolResult NotMade(bool givenUp)
    {
        // the reply of a call that is cancelled already is never sent, and the note would be lost with it
        var notes = givenUp ? [] : Taken();
        return new() { IsError = true, Content = [.. notes, new TextContentBlock { Text = "ERROR: this call was not made. " + (notes.Count > 0
            ? "Read the above first, and call again only if it is still needed."
            : "An earlier write was cancelled and is still finishing. Call again in a minute: the reply then says what became of it.") }] };
    }

    internal static string Note(string tool, TimeSpan ran, string reply) =>
        $"NOTE: an earlier call of {tool} was cancelled after "
        + (ran < TimeSpan.FromMinutes(2) ? $"{ran.TotalSeconds:0} s" : $"{ran.TotalMinutes:0} min") + ", so its reply did not reach you."
        // a client with a limit of its own most often sets a minute
        + (ran >= TimeSpan.FromSeconds(55) && ran <= TimeSpan.FromSeconds(70)
            ? " The client's own time limit probably ended it: the README says under \"Change the open ENCY project\" how to raise it."
            : "")
        + " Read what it replied before you call it again:\n" + reply;
}
