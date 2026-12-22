using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ToolsMcp;

// Stdin stays open until the operator answers. An orphaned helper cannot proceed from approval to a write.
internal static class LiveBatchWorker
{
    internal static readonly TimeSpan OperatorLimit = TimeSpan.FromMinutes(30);
    internal const string Waiting = "MCP_BATCH_WAITING_FOR_OPERATOR";
    internal const string Approved = "MCP_BATCH_OPERATOR_APPROVED";
    internal const string Proceed = "MCP_BATCH_PROCEED";

    internal static bool RequestConsent(TextReader supervisor, TextWriter progress, Func<Func<bool>,bool> show)
    {
        progress.WriteLine(Waiting);
        progress.Flush();
        // Console.In may be a synchronized TextReader whose ReadLineAsync blocks the calling thread.
        var permission = Task.Run(supervisor.ReadLine);
        if (!show(() => permission.IsCompleted)) return false;
        progress.WriteLine(Approved);
        progress.Flush();
        return permission.GetAwaiter().GetResult() == Proceed;
    }

    /// <summary>Runs the worker of a command that writes: passes on the person's yes and gives the reply, whatever becomes of the worker.</summary>
    /// <param name="input">One line for the worker, before anyone is asked.</param>
    /// <param name="targets">What the command is to change, as far as the server knows it.</param>
    internal static async Task<string> Run(ProcessStartInfo start, string input, IReadOnlyList<ChangeOutcome> targets, CancellationToken cancellation,
        TimeSpan? ipcTimeout = null, TimeSpan? operatorTimeout = null)
    {
        var limit = ipcTimeout ?? TimeSpan.FromMinutes(4);
        if (cancellation.IsCancellationRequested) return ApprovedWrites.Interrupted(targets, "", "The call was cancelled.");
        using var deadline = new CancellationTokenSource(limit);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token,cancellation);
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Could not start ENCY IPC.");
        var stdout = worker.StandardOutput.ReadToEndAsync();
        var diagnostics = new StringBuilder();
        int awaitingOperator = 0;
        string? unanswered = null;
        var write = SendRequest();
        async Task ReadProgress()
        {
            bool waiting = false;
            while (await worker.StandardError.ReadLineAsync() is { } line)
            {
                if (line == Waiting && !waiting) {
                    waiting = true;
                    Volatile.Write(ref awaitingOperator, 1);
                    deadline.CancelAfter(operatorTimeout ?? OperatorLimit);
                } else if (line == Approved && waiting) {
                    waiting = false;
                    Volatile.Write(ref awaitingOperator, 0);
                    deadline.CancelAfter(limit);
                    if (!stop.IsCancellationRequested) {
                        try {
                            await write;
                            if (!stop.IsCancellationRequested) await worker.StandardInput.WriteLineAsync(Proceed);
                        }
                        catch (IOException) { /* A closed pipe cannot authorize the write. */ }
                        catch (ObjectDisposedException) when (stop.IsCancellationRequested) { }
                    }
                } else diagnostics.AppendLine(line);
            }
        }
        async Task SendRequest()
        {
            try { await worker.StandardInput.WriteLineAsync(input); }
            catch (IOException) { /* The helper may exit during startup. */ }
        }
        var progress = ReadProgress();
        try { await worker.WaitForExitAsync(stop.Token); }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref awaitingOperator) == 1)
            {
                unanswered = cancellation.IsCancellationRequested ? "notApplied" : "declined";
                worker.StandardInput.Close(); // EOF closes our own dialog at its next timer tick.
                await Task.WhenAny(worker.WaitForExitAsync(),Task.Delay(TimeSpan.FromSeconds(2)));
            }
            try { if (!worker.HasExited) worker.Kill(entireProcessTree:true); }
            catch (InvalidOperationException) when (worker.HasExited) { }
            await worker.WaitForExitAsync();
        }
        await Task.WhenAll(write,progress);
        string reply = (await stdout).Trim();
        string said = diagnostics.ToString();
        if (unanswered != null) return ApprovedWrites.Interrupted(targets, said,
            unanswered == "declined" ? "Nobody answered in the window in time." : "The call was cancelled.", unanswered);
        if (worker.ExitCode == 0 && reply.Length > 0) return reply;
        return ApprovedWrites.Interrupted(targets, said, Reason(said));
    }

    private const int ReasonLength = 300;
    private static readonly Regex InProfile = ProfilePaths();

    private static Regex ProfilePaths()
    {
        const string name = @"[^\\/:*?""<>|\r\n]";
        // Anyone's folder under Users: a longer path first, then the folder alone.
        string folder = $@"[a-z]:[\\/]users[\\/]{name}+(?=[\\/])", alone = @"[a-z]:[\\/]users[\\/][^\\/:*?""<>|\s]+";
        // This person's own folder can be anywhere, and its name can hold spaces.
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 3)
        {
            home = Regex.Escape(home);
            folder = $@"{home}(?=[\\/])|{folder}|{home}(?=[\s.,;:)""'\]]|$)";
        }
        // The rest of the path ends where the next one starts: "a.stcp to C:\..." is two of them.
        return new($@"(?:{folder}|{alone})(?<rest>(?:[\\/](?:(?![a-z]:[\\/]){name})*)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>What the worker said before it stopped: one short line, with only the file's name left of a path in a person's profile.</summary>
    internal static string Reason(string stderr)
    {
        var lines = stderr.Split('\n').Where(l => !l.StartsWith(ApprovedWrites.Checkpoint, StringComparison.Ordinal));
        string text = InProfile.Replace(string.Join('\n', lines), path =>
        {
            string rest = path.Groups["rest"].Value;
            string file = rest[(rest.LastIndexOfAny(['\\', '/']) + 1)..];
            return file.Length == 0 || char.IsWhiteSpace(file[0]) ? "~" + file : file;
        });
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= ReasonLength ? text : text[..ReasonLength].TrimEnd() + "…";
    }
}
