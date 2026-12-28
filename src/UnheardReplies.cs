using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/**
 * No reply to a cancelled call leaves the server, yet a command that changes the open project may have written by then, and
 * the speeds that ENCY overwrote stand only in its reply. So the next call of any tool gives it, once. A write asked for
 * before that, or right after it, is not made: it is most often the same one again, and a package imported twice puts its
 * tools in twice.
 */
internal sealed class UnheardReplies(TimeProvider? clock = null)
{
    /** Their reply says what happened and cannot be asked for again: every write into the open project, and the simulation. */
    internal static readonly HashSet<string> Commands =
    [
        "import_project_gtc", "register_ency_library", "copy_kit_with_connector", "install_shelf_in_project", "apply_operation_cutting", "assign_installed_operation_tool",
        "assign_operation_mill", "assign_operation_drill", "apply_project_tool_changes", Simulation,
    ];

    private const string Simulation = "simulate_project_tool_assemblies";

    /**
     * How long after a reply carried a note a write is still not made. An agent sends the calls of one turn before it has read
     * any of their replies, so a second write among them would find no note waiting and be made.
     */
    private static readonly TimeSpan Reading = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentQueue<string> _notes = new();
    private int _ending; // cancelled writes whose reply is still being made
    private long _told = long.MinValue; // the clock when a reply last carried a note

    public McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancel) =>
        {
            // a preview reads only and can be asked for again, so it counts as neither
            bool command = request.Params is { } call && Commands.Contains(call.Name) && !Preview(call);
            // a simulation changes nothing in the project, and runs on for minutes after its cancel
            bool writes = command && request.Params!.Name != Simulation;
            if (writes && (Volatile.Read(ref _ending) > 0 || !_notes.IsEmpty || ToldJustNow()))
                return NotMade(cancel.IsCancellationRequested);
            long started = _clock.GetTimestamp();
            TimeSpan? cancelled = null;
            var registration = cancel.Register(() =>
            {
                cancelled = _clock.GetElapsedTime(started);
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
                    var note = Note(request.Params!.Name, cancelled ?? _clock.GetElapsedTime(started),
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
        while (!_notes.IsEmpty)
        {
            // the time first: a write that finds no note waiting any more must find it set
            Interlocked.Exchange(ref _told, _clock.GetTimestamp());
            if (_notes.TryDequeue(out var note)) notes.Add(new TextContentBlock { Text = note });
        }
        return notes;
    }

    private bool ToldJustNow() => Interlocked.Read(ref _told) is var told && told != long.MinValue
        && _clock.GetElapsedTime(told) < Reading;

    private static bool Preview(CallToolRequestParams call) => call.Name == "apply_operation_cutting"
        && call.Arguments?.TryGetValue("previewOnly", out var said) == true && said.ValueKind == JsonValueKind.True;

    private CallToolResult NotMade(bool givenUp)
    {
        // the reply of a call that is cancelled already is never sent, and the note would be lost with it
        var notes = givenUp ? [] : Taken();
        string why = notes.Count > 0 ? "Read the above first, and call again only if it is still needed."
            : Volatile.Read(ref _ending) > 0 ? "An earlier write was cancelled and is still finishing. Call again in a minute: the reply then says what became of it."
            : "Read the note of the reply before this one first. If the write is still needed, call again in a few seconds.";
        return new() { IsError = true, Content = [.. notes, new TextContentBlock { Text = "ERROR: this call was not made. " + why }] };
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
