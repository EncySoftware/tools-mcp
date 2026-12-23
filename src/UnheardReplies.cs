using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/**
 * No reply to a cancelled call leaves the server, yet a command that changes the open project may have written by then, and
 * the speeds that ENCY overwrote stand only in its reply. So the next call of any tool gives it, once.
 */
internal sealed class UnheardReplies
{
    /** Their reply says what happened and cannot be asked for again: every write into the open project, and the simulation. */
    internal static readonly HashSet<string> Commands =
    [
        "import_project_gtc", "install_shelf_in_project", "apply_operation_cutting", "assign_installed_operation_tool",
        "assign_operation_mill", "assign_operation_drill", "apply_project_tool_changes", "simulate_project_tool_assemblies",
    ];

    private readonly ConcurrentQueue<string> _notes = new();

    public McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancel) =>
        {
            var watch = Stopwatch.StartNew();
            TimeSpan? cancelled = null;
            using var registration = cancel.Register(() => cancelled = watch.Elapsed);
            var result = await next(request, cancel);
            if (!cancel.IsCancellationRequested)
            {
                var notes = new List<ContentBlock>();
                while (_notes.TryDequeue(out var note)) notes.Add(new TextContentBlock { Text = note });
                // ahead of the reply: a long one may be cut at its end
                if (notes.Count > 0) result.Content = [.. notes, .. result.Content];
            }
            else if (request.Params?.Name is { } tool && Commands.Contains(tool))
            {
                var note = Note(tool, cancelled ?? watch.Elapsed, string.Join('\n', result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
                _notes.Enqueue(note);
                // where the server ends before another call, the log is where it can be read
                request.Services?.GetService<ILogger<UnheardReplies>>()?.LogWarning("{Note}", note);
            }
            return result;
        };

    internal static string Note(string tool, TimeSpan ran, string reply) =>
        $"NOTE: an earlier call of {tool} was cancelled after "
        + (ran < TimeSpan.FromMinutes(2) ? $"{ran.TotalSeconds:0} s" : $"{ran.TotalMinutes:0} min") + ", so its reply did not reach you."
        // a client with a limit of its own most often sets a minute
        + (ran >= TimeSpan.FromSeconds(55) && ran <= TimeSpan.FromSeconds(70)
            ? " The client's own time limit probably ended it: the README says under \"Change the open ENCY project\" how to raise it."
            : "")
        + " Read what it replied before you call it again:\n" + reply;
}
