using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace ToolsMcp;

/// <summary>The time a simulation has, counted from the start of its worker. The server stops the worker after Limits.Simulation.</summary>
/// <param name="Work">For calculating and simulating together.</param>
/// <param name="Answer">For a copy of ENCY that is not busy to take the settings back.</param>
/// <param name="Restart">For a fresh copy to start and take the settings when the first one is still busy.</param>
/// <param name="Close">For a copy to end by itself. ENCY's own waiting for that ends after 40 seconds, so a copy on its way out is not stopped.</param>
internal sealed record SimulationLimits(Stopwatch Clock, TimeSpan Work, TimeSpan Answer, TimeSpan Restart, TimeSpan Close)
{
    internal static SimulationLimits Usual(Stopwatch clock) =>
        new(clock, TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(45));
    internal TimeSpan Left => Work - Clock.Elapsed;
}

/// <summary>
/// The person's own simulation parameters while a simulation has them changed. ENCY saves such a parameter the moment it is set and
/// takes it at its next start, so a run that is stopped halfway would leave its values to the person. The note on the disk outlives
/// the run: the next one puts back what it names.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SimulatorSettings : IDisposable
{
    /// <param name="Changed">What the simulation has changed and still has to be put back. Once it is Back, what still has to be said.</param>
    /// <param name="On">The day of that simulation.</param>
    private sealed record Note(string Installation, string[] Changed, DateOnly On, bool Back = false);

    // Holder first: ENCY has no machine check without it.
    private static readonly (string Name, bool Needed, string Caption)[] Switches = [
        ("CheckHolderCollisions", true, "holder collision detection"), ("CheckMachineCollisions", true, "machine collision detection"),
        ("BreakOnErrors", false, "stop at error/collision/gouge"), ("BreakOnEndOfOperation", false, "stop at end of operation"),
        ("BreakOnStopCommand", false, "stop at optional stop command")];

    /// <summary>The file with the notes. A simulation keeps it open and locked as long as it runs.</summary>
    internal static string Notes { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EncySoftware", "ToolsMcp", "simulator-settings.json");

    private readonly string _installation;
    private readonly FileStream _notes;
    private bool _kept; // the note is this run's own

    /// <summary>One simulation at a time: a second one would take the values of the first for the person's.</summary>
    /// <param name="installation">The folder of the programs of the ENCY that simulates.</param>
    internal SimulatorSettings(string installation)
    {
        _installation = installation;
        Directory.CreateDirectory(Path.GetDirectoryName(Notes)!);
        try { _notes = Open(); }
        catch (IOException) { throw new InvalidOperationException("Another simulation is running on this computer. Wait until it has finished."); }
    }

    private static FileStream Open()
    {
        for (int tries = 1; ; tries++)
        {
            try { return new FileStream(Notes, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (tries < 10) { Thread.Sleep(100); } // a reply or a virus scanner may be reading it
        }
    }

    public void Dispose() => _notes.Dispose();

    /// <summary>Writes down which of the person's values a simulation will change. That has to be on the disk before the first of them changes.</summary>
    internal void Keep(EncyIpc.Handle simulator)
    {
        string[] changed = Switches.Where(s => IsOn(simulator, s.Name) != s.Needed).Select(s => s.Name).ToArray();
        if (changed.Length == 0) return;
        Write(_notes, [.. Others(), new(_installation, changed, DateOnly.FromDateTime(DateTime.Now))]);
        _kept = true;
    }

    /// <summary>Sets what a simulation needs.</summary>
    internal void Set(EncyIpc.Handle simulator)
    {
        foreach (var s in Switches) simulator.Call("set_" + s.Name, [s.Needed]);
    }

    /// <summary>
    /// Puts back what a simulation has changed, this one or one that was stopped. A value the person has chosen since cannot be told
    /// from what a stopped one has left, so it goes too. That is why the next reply names what was put back from an old note.
    /// </summary>
    internal void PutBack(EncyIpc.Handle simulator)
    {
        if (Read(_notes).FirstOrDefault(IsMine) is not { } note) return;
        var back = Switches.Where(s => note.Changed.Contains(s.Name) && IsOn(simulator, s.Name) == s.Needed).ToList();
        foreach (var s in back) simulator.Call("set_" + s.Name, [!s.Needed]);
        Write(_notes, _kept || back.Count == 0 ? Others() : [.. Others(), note with { Changed = back.Select(s => s.Name).ToArray(), Back = true }]);
    }

    /// <summary>
    /// What the reply has to say of the person's parameters: what a stopped simulation has left changed, every time until it is put back,
    /// and what a later one has put back, once. Null when there is nothing.
    /// </summary>
    internal static string? LeftBehind()
    {
        try
        {
            if (!File.Exists(Notes)) return null;
            using var file = Open();
            var notes = Read(file);
            if (notes.Any(n => n.Back)) Write(file, notes.Where(n => !n.Back));
            return notes.Count == 0 ? null : string.Join("\n", notes.Select(Words));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // one is running and puts them back itself
    }

    private static string Words(Note note)
    {
        string own = string.Join(", ", Switches.Where(s => note.Changed.Contains(s.Name)).Select(s => s.Caption + (s.Needed ? " off" : " on")));
        return note.Back
            ? $"A simulation on {note.On:O} was stopped and left simulation parameters of {Ency(note)} changed. They are back now as the person had them then: {own}. "
                + "If the person has set them anew since, they have to do it again."
            : $"A simulation on {note.On:O} ended before it could put the simulation parameters of {Ency(note)} back. The person had: {own}. "
                + "The next simulation in that ENCY puts them back and names them, even if the person has set them anew by then.";
    }

    // the folder that holds Bin64: "ENCY 3", "ENCY NB 3"
    private static string Ency(Note note) => Path.GetFileName(Path.GetDirectoryName(note.Installation)) ?? "ENCY";

    private bool IsMine(Note note) => !note.Back && note.Installation.Equals(_installation, StringComparison.OrdinalIgnoreCase);
    private List<Note> Others() => Read(_notes).Where(n => !IsMine(n)).ToList();

    private static bool IsOn(EncyIpc.Handle simulator, string name) => simulator.Count("get_" + name) != 0;

    private static List<Note> Read(FileStream file)
    {
        file.Position = 0;
        try
        {
            var notes = file.Length == 0 ? [] : JsonSerializer.Deserialize<List<Note>>(file, AuditOutput.Json) ?? [];
            return notes.Where(n => Directory.Exists(n.Installation)).ToList(); // an ENCY that is no longer installed needs nothing back
        }
        catch (JsonException) { return []; } // cut off while it was written: nothing was changed yet
    }

    private static void Write(FileStream file, IEnumerable<Note> notes)
    {
        file.SetLength(0);
        JsonSerializer.Serialize(file, notes, AuditOutput.Json);
        file.Flush(flushToDisk: true);
    }
}
