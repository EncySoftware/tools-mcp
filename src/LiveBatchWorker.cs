using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ToolsMcp;

// Stdin stays open until the operator answers. An orphaned helper cannot proceed from approval to a write.
internal static class LiveBatchWorker
{
    internal static readonly TimeSpan OperatorLimit = TimeSpan.FromMinutes(30);
    /// <summary>
    /// The time a client is to give a call of this server: the person's time to answer and a minute more. `setup` writes it
    /// for the clients that otherwise end a call after 60 seconds, Codex and Kimi.
    /// </summary>
    internal static readonly TimeSpan ClientLimit = OperatorLimit + TimeSpan.FromSeconds(60);
    /// <summary>
    /// How long the server waits: for ENCY, for the person's answer, for a write that had begun when the call ended, for the reading after it,
    /// and for a simulation in a copy of ENCY. Rest is the worker's own: how long it waits before a reading for ENCY to finish with its calls.
    /// </summary>
    internal sealed record Limits(TimeSpan Ency, TimeSpan Person, TimeSpan Finish, TimeSpan Rest, TimeSpan ReadAgain, TimeSpan Simulation)
    {
        internal static Limits Usual { get; set; } = new(TimeSpan.FromMinutes(4), OperatorLimit, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(16));
    }

    /// <summary>Hears each line of a worker once the server has taken it in. For the tests: nothing else shows them that moment.</summary>
    internal static AsyncLocal<Action<string>?> Heard { get; } = new();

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

    /// <summary>Whether the call has ended since the go-ahead: the server closes the worker's input when it stops waiting.</summary>
    internal static Func<bool> Ended(TextReader supervisor)
    {
        var line = Task.Run(supervisor.ReadLine);
        return () => line.IsCompleted;
    }

    /// <summary>Runs the worker of a command that writes: passes on the person's yes and gives the reply, whatever becomes of the worker.</summary>
    /// <param name="input">One line for the worker, before anyone is asked.</param>
    /// <param name="targets">What the command is to change, as far as the server knows it.</param>
    /// <param name="readAgain">Settles, by the project itself, the writes that had begun when the worker ended.</param>
    internal static async Task<string> Run(ProcessStartInfo start, string input, IReadOnlyList<ChangeOutcome> targets, CancellationToken cancellation,
        Func<IReadOnlyList<ChangeOutcome>, Task<IReadOnlyList<ChangeOutcome>>>? readAgain = null, Limits? limits = null)
    {
        limits ??= Limits.Usual;
        const string cancelled = "The call was cancelled.";
        if (cancellation.IsCancellationRequested) return ApprovedWrites.Interrupted(targets, cancelled);
        using var deadline = new CancellationTokenSource(limits.Ency);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token,cancellation);
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Could not start ENCY IPC.");
        var stdout = worker.StandardOutput.ReadToEndAsync();
        var diagnostics = new StringBuilder();
        int awaitingOperator = 0;
        bool released = false, unanswered = false;
        string? ended = null; // why the server stopped waiting
        var write = SendRequest();
        async Task ReadProgress()
        {
            bool waiting = false;
            while (await worker.StandardError.ReadLineAsync() is { } line)
            {
                if (line == Waiting && !waiting) {
                    waiting = true;
                    Volatile.Write(ref awaitingOperator, 1);
                    deadline.CancelAfter(limits.Person);
                } else if (line == Approved && waiting) {
                    waiting = false;
                    Volatile.Write(ref awaitingOperator, 0);
                    deadline.CancelAfter(limits.Ency);
                    if (!stop.IsCancellationRequested) {
                        try {
                            await write;
                            if (!stop.IsCancellationRequested) {
                                Volatile.Write(ref released, true);
                                await worker.StandardInput.WriteLineAsync(Proceed);
                            }
                        }
                        catch (IOException) { /* A closed pipe cannot authorize the write. */ }
                        catch (InvalidOperationException) when (stop.IsCancellationRequested) { /* closed under the pen */ }
                    }
                } else diagnostics.AppendLine(line);
                Heard.Value?.Invoke(line);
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
            unanswered = Volatile.Read(ref awaitingOperator) == 1;
            ended = cancellation.IsCancellationRequested ? cancelled : unanswered ? "Nobody answered in the window in time." : "ENCY did not answer in time.";
            if (unanswered || Volatile.Read(ref released))
            {
                // EOF closes our own dialog at its next timer tick. After the go-ahead it lets the write in hand finish and begins no other.
                try { worker.StandardInput.Close(); }
                catch (Exception e) when (e is IOException or InvalidOperationException) { }
                await Task.WhenAny(worker.WaitForExitAsync(),Task.Delay(unanswered ? TimeSpan.FromSeconds(2) : limits.Finish));
            }
            try { if (!worker.HasExited) worker.Kill(entireProcessTree:true); }
            catch (InvalidOperationException) when (worker.HasExited) { }
            await worker.WaitForExitAsync();
        }
        await Task.WhenAll(write,progress);
        string reply = (await stdout).Trim();
        if (!unanswered && worker.ExitCode == 0 && reply.Length > 0) return reply;
        string said = diagnostics.ToString();
        var outcomes = ApprovedWrites.LastKnown(targets, said);
        var begun = outcomes.Where(o => o.Status == "starting").ToList();
        // ENCY finishes a write it was given, whatever becomes of the worker: only the project can tell how this one ended.
        if (begun.Count > 0) outcomes = ApprovedWrites.Settled(outcomes, readAgain == null ? [] : await readAgain(begun));
        string reason = ended ?? (Reason(said) is { Length: > 0 } last ? last : $"The ENCY worker stopped ({worker.ExitCode}).");
        return ApprovedWrites.Interrupted(outcomes, reason, unanswered && !cancellation.IsCancellationRequested ? "declined" : "notApplied");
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
