using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;

namespace ToolsMcp;

// The commands that change an open project. Every one of them passes through Approved first: there is no other way to a write.
internal static partial class EncyIpc
{
    /// <summary>A command that makes one change: what it would change as read just now, the change itself, and the reply once it is made.</summary>
    private sealed record ProjectWrite(Func<PlannedWrite> Read, Func<string?> Write, Func<string> Done)
    {
        /// <summary>What a later reading shows of the change, given the state before it, where comparing the two states is not enough.</summary>
        public Func<PlannedWrite, string, Finding>? Judge { get; init; }
        public Func<string?> Effects { get; init; } = () => null;
        /// <summary>The units of the project by the agent's word, where the numbers of the change rest on them.</summary>
        public string? Claimed { get; init; }
        /// <summary>The reply where nothing is left to change.</summary>
        public Func<string> Already { get; init; } = () => ApprovedWrites.Already;
    }

    internal static bool Writes(string[] args) =>
        args[0] is "import" or "kit-register" or "kit-copy" or "cutting" or "machine-assign" or "mill-assign" or "drill-assign" || args is ["tool-plan", _, "apply"];

    internal static int WriteCommand(string[] args, int pid, Handle app, Handle project, AssemblyLoadContext runtime, WorkerDesk desk)
    {
        if (!LiveProjectChangeTools.Enabled) throw new InvalidOperationException("Writing to the open ENCY project is disabled.");
        string path = project.Text("GetFilePath");
        if (args[0] == "tool-plan") return ToolPlanCommand(app, project, runtime, pid, path, args[2], desk);
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException(ApprovedWrites.Unsaved);
        (bool Read, string? Units) own = default;
        string? named = null; // ENCY's word on the units as the window showed them
        var write = SingleWrite(args, app, project, runtime, path, desk.Words, desk.In.ReadLine() ?? "", id => {
            // ENCY has to write an export for it. That is done once before anyone is asked, and once after the yes.
            if (!own.Read)
            {
                own = (true, OwnUnits(project, id));
                if (own.Units == null && named != null) throw new InvalidOperationException(ApprovedWrites.UnitsNotSaid);
            }
            return own.Units;
        });
        var row = write.Read();
        if (row.Problem != null) throw new InvalidOperationException(row.Problem);
        if (row.Now == row.Wanted)
        {
            desk.Out.WriteLine(ApprovedWrites.Reply("unchanged", row.Outcome("unchanged"), write.Already()));
            return 0;
        }
        // No ENCY lock is held while the person decides.
        if (Approved(desk, pid, path, [row], write.Effects(), own.Units == null ? write.Claimed : null) is not { } ended)
        {
            desk.Out.WriteLine(ApprovedWrites.Reply("declined", row.Outcome("notApplied"), ApprovedWrites.Declined));
            return 0;
        }
        // The project's units can have been changed while the window was open, and the numbers of the question and of the
        // change rest on them: the reading that follows asks for them again.
        (named, own) = (own.Units, default);
        using (new SoleWriter(pid))
        {
            var outcome = ApprovedWrites.Run([row], _ => ReadNow(write, row), _ => write.Write(), write.Judge, desk.Report, ended, () => AtRest(app)).Outcomes[0];
            desk.Out.WriteLine(outcome.Status == "applied" ? write.Done() : ApprovedWrites.Reply(outcome.Status, outcome, ApprovedWrites.Advice(outcome.Status)));
        }
        return 0;
    }

    /// <summary>The write behind a command. The server sends what the site says about the request; the arguments come from the agent.</summary>
    /// <param name="units">The units of an operation by ENCY's own word.</param>
    private static ProjectWrite SingleWrite(string[] args, Handle app, Handle project, AssemblyLoadContext runtime, string path, ApprovalWords words, string input,
        Func<string, string?> units) =>
        args[0] switch
        {
            "kit-register" => RegisterKit(args, app, path, words),
            "kit-copy" => CopyKit(args, app, path, words,
                JsonSerializer.Deserialize<KitEdit>(input, AuditOutput.Json) ?? throw new ArgumentException("Missing kit edit.")),
            "import" => PackageWrite(args, app, project, path, words, input == LocalEncyTools.FromShelf),
            "cutting" => CuttingWrite(args, app, project, runtime, path, words, units, input.Length == 0 ? null : JsonSerializer.Deserialize<CuttingSource>(input, AuditOutput.Json)),
            "machine-assign" => InstalledToolWrite(args, app, project, runtime, path, words, units),
            _ => ToolFileWrite(args, app, project, path, words, units)
        };

    /// <summary>
    /// Waits until ENCY has finished with the calls it was given. A call that got no answer in time is not withdrawn: it waits for ENCY's
    /// main window, while a reading is answered at once and overtakes it. So only after this is a reading the last word on a write.
    /// </summary>
    /// <returns>False when ENCY is still busy after the time it has for that, or cannot be asked.</returns>
    private static bool AtRest(Handle app)
    {
        var patience = LiveBatchWorker.Limits.Usual.Rest;
        var clock = Stopwatch.StartNew();
        for (bool free = false; ; Thread.Sleep(patience / 100))
        {
            // ENCY counts the calls in hand and in line, whoever has made them. One that is on its way is counted at the second question.
            if (Optional(() => (object)Convert.ToBoolean(app.Call("get_IsBusy", []).Value)) is not bool busy) return false;
            if (free && !busy) return true;
            free = !busy;
            if (busy && clock.Elapsed > patience) return false;
        }
    }

    /// <summary>Tells by the project what became of the writes a stopped worker had begun. It writes nothing.</summary>
    /// <param name="args">read-again, the process, and the command with its arguments.</param>
    internal static int ReadAgain(string[] args, int pid, Handle app, Handle project, AssemblyLoadContext runtime, WorkerDesk desk)
    {
        string[] command = [args[2], args[1], .. args[3..]];
        string path = project.Text("GetFilePath"), input = desk.In.ReadLine() ?? "";
        var begun = JsonSerializer.Deserialize<ChangeOutcome[]>(desk.In.ReadLine() ?? "", AuditOutput.Json) ?? [];
        bool atRest = AtRest(app); // before anything is read
        IEnumerable<ChangeOutcome> outcomes;
        if (command[0] == "tool-plan")
        {
            var request = JsonSerializer.Deserialize<ToolPlanRequest>(input, AuditOutput.Json) ?? throw new ArgumentException("Missing plan.");
            var changes = request.Changes.Where(c => begun.Any(b => b.OperationId == c.OperationId)).ToArray();
            var rows = RunToolPlan(app, project, runtime, pid, path, "preview", request with { Changes = changes }, speeds: xml => Speeds(xml, null)).Rows;
            outcomes = begun.Select(b => ApprovedWrites.Settle(ProjectToolChangePlan.Planned(rows.First(r => r.Change.OperationId == b.OperationId)), b, atRest));
        }
        else
        {
            var write = SingleWrite(command, app, project, runtime, path, desk.Words, input, _ => null);
            var now = write.Read();
            outcomes = begun.Select(b => ApprovedWrites.Settle(now, b, atRest, write.Judge));
        }
        desk.Out.WriteLine(JsonSerializer.Serialize(outcomes, AuditOutput.Json));
        return 0;
    }

    /// <summary>The one door to a write in an open project: the person's yes in the window, while the call is still alive.</summary>
    /// <param name="claimed">The units of the project where nobody but the agent has named them.</param>
    /// <returns>Null for a no. After a yes, whether the call has ended since.</returns>
    private static Func<bool>? Approved(WorkerDesk desk, int pid, string path, IReadOnlyList<PlannedWrite> rows, string? effects, string? claimed)
    {
        // From here on the server can name what was asked, whatever becomes of this worker.
        foreach (var row in rows) desk.Report(row.Outcome("notApplied"));
        var text = desk.Words.Window(path, rows, effects, claimed);
        return LiveBatchWorker.RequestConsent(desk.In, desk.Error, disconnected => desk.Ask(pid, text, disconnected)) ? LiveBatchWorker.Ended(desk.In) : null;
    }

    // What cannot be read any more is not what the window showed.
    private static PlannedWrite ReadNow(ProjectWrite write, PlannedWrite shown)
    {
        try { return write.Read(); }
        catch (Exception e) when (ReadError(e) || e is IOException) { return shown with { Stamp = "", Now = "", Target = "", Problem = e.GetBaseException().Message }; }
    }

    /// <summary>One tool plan or write at a time in an ENCY process.</summary>
    private sealed class SoleWriter : IDisposable
    {
        private readonly Mutex _guard;
        internal SoleWriter(int pid)
        {
            _guard = new Mutex(false, "EncySoftware.ToolsMcp.ToolPlan." + pid);
            bool acquired;
            try { acquired = _guard.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
            if (acquired) return;
            _guard.Dispose();
            throw new InvalidOperationException("Another change is being checked or applied to this ENCY process.");
        }
        public void Dispose() { _guard.ReleaseMutex(); _guard.Dispose(); }
    }

    private const string NotSelected = "The operation in the request is not the one selected in ENCY.";

    /// <summary>The operation a request names, in the project it names. Both are looked up anew each time.</summary>
    private static Handle NamedOperation(Handle app, Handle project, string path, string projectPath, string id)
    {
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(path, projectPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(app.Object("GetActiveProject").Text("GetFilePath"), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Active project changed.");
        var op = project.Object("GetTechnologist").Object("GetOperationById", id);
        if (!string.Equals(op.Text("GetId"), id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Operation is no longer present.");
        return op;
    }

    private static bool IsSelected(Handle project, string id) =>
        string.Equals(project.Object("GetTechnologist").Object("get_CurrentOperation").Text("GetId"), id, StringComparison.OrdinalIgnoreCase);

    private static string? ListedTool(Handle xml)
    {
        var tools = xml.Object("GetArray", "ToolSection.Tools");
        return tools.Count("get_TopItem") < 0 ? null : tools.Object("get_Itm", 0).Text("GetCalculatedString", "ToolID");
    }

    /// <summary>The tool an operation holds, named by the id it holds it with. Reads that one tool, not the whole inventory.</summary>
    private static ToolBinding? HeldTool(Handle project, string? nodeId, string? listId)
    {
        if (string.IsNullOrWhiteSpace(nodeId ?? listId)) return null;
        ToolBinding Named(string identity, string caption, string type, string magazine, int position) =>
            new(nodeId ?? listId!, identity, nodeId != null ? "machineMagazine" : "projectToolList", caption, type, magazine, position, null, null, null, null);
        return Optional(() => nodeId != null ? InMagazine() : InList()) ?? Named("", "", "", "", 0);

        ToolBinding? InMagazine()
        {
            var machine = project.Object("get_MachineTools");
            for (int i = 0, magazines = machine.Count("GetMagazinesCount"); i < magazines; i++)
            {
                var magazine = machine.Object("GetMagazine", i);
                for (int j = 0, tools = magazine.Count("GetToolsCount"); j < tools; j++)
                {
                    var node = magazine.Object("GetTool", j);
                    if (node.Count("get_NodeID").ToString(CultureInfo.InvariantCulture) != nodeId) continue;
                    return Named(Convert.ToString(node.Object("GetComponent").Call("get_ID", []).Value, CultureInfo.InvariantCulture) ?? "",
                        node.Text("GetCaption"), "", magazine.Text("GetName"), node.Count("GetPosition"));
                }
            }
            return null;
        }

        ToolBinding? InList()
        {
            var tools = project.Object("get_ToolsList");
            for (int i = 0, count = tools.Count("get_Count"); i < count; i++)
            {
                var tool = tools.Object("get_ToolInfo", i);
                if (tool.Text("get_ToolID") != listId) continue;
                return Binding(tool);
            }
            return null;
        }
    }

    /// <summary>The operations that hold a tool of the project's list. ENCY tells only which tool an operation has.</summary>
    private static List<OperationName> OperationsWith(Handle project, string toolId)
    {
        var tech = project.Object("GetTechnologist");
        var walk = tech.Object("GetOperations", Enum.ToObject(tech.Type.GetMethod("GetOperations")!.GetParameters()[0].ParameterType, 0));
        var found = new List<OperationName>();
        OperationTree.Walk(() => walk.Count("MoveToChild") != 0, () => walk.Count("MoveToSibling") != 0, () => walk.Count("MoveToParent") != 0,
            _ => walk.Object("Current"), (_, setup) => setup, (op, group) => {
                if (!group && Optional(() => ListedTool(op.Object("get_XMLProp"))) == toolId) found.Add(new(op.Text("GetId"), op.Text("GetName")));
            });
        return found;
    }

    private static readonly string[] ToolValues = ["Properties.Diameter", "Properties.Length", "Properties.WorkingLength", "Properties.ShoulderLength",
        "Properties.ShankDiameter", "Properties.TeethCount", "Properties.HolderName", "AxialOverhang"];

    // What a person sets in a tool by hand and loses with the tool. Each value is a question to ENCY, so they are asked only of a tool that the import can replace.
    private static readonly string[] SetByHand = ["Properties.Radius", "Properties.EndRadius", "Properties.EndDiameter", "Properties.Angle", "Properties.ShapeLength",
        "Properties.ShankTaperAngle", "Properties.MinCutDiameter", "Properties.ThreadPitch", "Properties.Hand", "Properties.ToolMaterial", "Properties.Construction",
        "Properties.Toolings(0).ToolingPoint", "Properties.Toolings(0).DeltaZ", "Properties.Toolings(0).LengthCorrector", "Properties.Toolings(0).RadiusCorrector",
        "Properties.Toolings(1).LengthCorrector", "Properties.Toolings(1).RadiusCorrector", "MaxPlungeAngle", "MountingAngle", "Durability", "ToolNotes"];

    /// <summary>The tools of the project's list, each with a digest of what an import can change in it.</summary>
    /// <param name="replaceable">Whether the import can put its tool in the place of this one.</param>
    private static List<ToolInList> ToolList(Handle project, Func<ToolBinding, bool> replaceable)
    {
        var tools = project.Object("get_ToolsList");
        var list = new List<ToolInList>();
        for (int i = 0, count = tools.Count("get_Count"); i < count; i++)
        {
            var tool = tools.Object("get_ToolInfo", i);
            var properties = tool.Object("get_ToolProperties");
            var binding = Binding(tool);
            list.Add(new(binding, ProjectToolChangePlan.Digest(new { binding, values = (replaceable(binding) ? [.. ToolValues, .. SetByHand] : ToolValues)
                .Select(key => Has(properties, key) ? properties.Text("GetCalculatedString", key) : null) }), []));
        }
        return list;
    }

    private static ToolBinding Binding(Handle tool) => new(tool.Text("get_ToolID"), tool.Text("get_ToolGUID"), "projectToolList", tool.Text("get_ToolCaption"),
        tool.Text("get_ToolType"), tool.Count("get_MagazineNumber").ToString(CultureInfo.InvariantCulture), tool.Count("get_ToolNumber"), null, null, null, null);

    /// <summary>What an import can change: the tool of the operation with its speed, feed and coolant, and every tool of the project's list, each by a digest.</summary>
    private sealed record ImportState(string? Tool, OperationSpeeds Speeds, Dictionary<string, string> List);

    private static ProjectWrite ToolFileWrite(string[] args, Handle app, Handle project, string path, ApprovalWords words, Func<string, string?> units)
    {
        // ENCY would put the tool into the list there, give it to no operation and tell only its log.
        if (project.Type.GetMethod("get_MachineTools") != null && project.Call("get_MachineTools", []).Value != null)
            throw new InvalidOperationException("The project has a machine kit, where ENCY gives an operation no tool from a file. "
                + "Install the tool with install_shelf_in_project or import_project_gtc, then use assign_installed_operation_tool.");
        bool mill = args[0] == "mill-assign";
        // the units the file was asked in: ENCY's own word, or the agent's where ENCY does not say
        string id = args[3], fileName = Path.GetFullPath(args[4]), claimed = args[5], operation = "", reply = "";
        if (!File.Exists(fileName) || !Path.GetExtension(fileName).Equals(".sc12tool", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Missing tool exchange file.");
        var listType = app.Type.GetMethod("ImportToolsFromFile")?.GetParameters()[0].ParameterType
            ?? throw new NotSupportedException("Update ENCY to assign a tool from a file.");
        ToolBinding? held = null;
        ToolFile? file = null;
        List<ToolInList> list = [];
        ImportState? state = null;
        bool Named(ToolBinding? tool) => string.Equals(tool?.Caption.Trim(), file!.Name, StringComparison.OrdinalIgnoreCase);

        PlannedWrite Read()
        {
            var op = NamedOperation(app, project, path, args[2], id);
            var xml = op.Object("get_XMLProp");
            operation = op.Text("GetName");
            file = ToolFile.Read(fileName);
            list = ToolList(project, Named);
            state = new(ListedTool(xml), Speeds(xml, units(id)), list.DistinctBy(t => t.Tool.Id).ToDictionary(t => t.Tool.Id, t => t.Digest));
            held = HeldTool(project, null, state.Tool);
            var sameName = list.Where(t => Named(t.Tool)).Select(t => t with { Operations = OperationsWith(project, t.Tool.Id) }).ToList();
            bool selected = IsSelected(project, id), suitable = SuitableCycle(xml, mill);
            var own = units(id);
            string? wrongUnits = file.Inches == ((own ?? claimed) == "imperial") ? null
                : $"The tool file is in {(file.Inches ? "inches" : "millimetres")} and the project in {(file.Inches ? "millimetres" : "inches")}.";
            // ENCY gives a new tool its id, so only the write can name the state it leaves.
            return new(id, operation, ProjectToolChangePlan.Digest(new { path, operation, type = xml.Text("get_Name"), selected, held, state.Speeds, sameName, file }),
                JsonSerializer.Serialize(state, AuditOutput.Json), null, file.Hash, words.ToolFromFile(operation, id, held, file, state.Speeds, sameName),
                !selected ? NotSelected : OtherUnits(claimed, own) ?? wrongUnits
                    ?? (suitable ? null : mill ? "Select a supported milling operation." : "Select a drilling operation first.")) { Speeds = state.Speeds };
        }

        string? Write()
        {
            var before = state!;
            var files = DispatchProxy.Create(listType, typeof(ToolFileList));
            ((ToolFileList)files).FileName = fileName;
            var tools = app.Strings("ImportToolsFromFile", files, id);
            if (tools.Count != 1 || string.IsNullOrWhiteSpace(tools[0])) throw new InvalidOperationException("ENCY did not report a single assigned tool.");
            Read(); // the project as ENCY has left it
            if (!string.Equals(state!.Tool, tools[0], StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Tool {tools[0]} was imported, but ENCY did not confirm the assignment to {id}.");
            reply = $"Assigned project tool {tools[0]} to {operation} [{id}]. {Changed(before)}";
            return null;
        }

        // What the import has changed besides the tool of the operation, for the reply: in ENCY nobody can see any more what was there.
        string Changed(ImportState before)
        {
            bool known = before.List.ContainsKey(state!.Tool!);
            string text = before.Speeds.Overwritten(state.Speeds, known ? KeptWithTheTool : "ENCY's defaults: the tool's file has no cutting data") + " " + OperationSpeeds.HowToSet;
            if (!known) return text;
            var others = Optional(() => OperationsWith(project, state.Tool!))?.Where(o => o.Id != id).Select(o => $"{o.Name} [{o.Id}]").ToList();
            return text + " The project already had this tool: ENCY replaced it, with its overhang and holder"
                + (others == null ? "; which other operations use it could not be read." : others.Count == 0 ? "." : $", also in {string.Join(", ", others)}.");
        }

        // The same tool once more keeps its id, so the id alone tells nothing.
        Finding Judge(PlannedWrite now, string earlier)
        {
            var before = JsonSerializer.Deserialize<ImportState>(earlier, AuditOutput.Json)!;
            var different = list.Where(t => !before.List.TryGetValue(t.Tool.Id, out var digest) || digest != t.Digest).ToList();
            bool another = before.Tool != state!.Tool, same = !another && OperationSpeeds.Same(before.Speeds, state.Speeds);
            if (Named(held) && (another || different.Any(t => t.Tool.Id == state.Tool))) return new(true, Changed(before));
            // Other speeds alone prove nothing: they can be the person's work of the same moments.
            if (!another && list.Any(t => Named(t.Tool)) && !different.Any(t => Named(t.Tool)))
                return new(null, "The project had a tool of this name before, and nothing that can be read in it shows whether ENCY has replaced it.") { Open = true };
            string? Left(string what, bool known) => string.Join("; ", different.Where(t => before.List.ContainsKey(t.Tool.Id) == known)
                .Select(t => new ApprovalWords(false).Tool(t.Tool))) is { Length: > 0 } tools ? $"{what} in the project's tool list: {tools}." : null;
            string text = string.Join(' ', new[] { same ? null : ApprovedWrites.Neither, Left("New", false), Left("Changed", true) }.OfType<string>());
            return new(same ? false : null, text.Length == 0 ? null : text);
        }

        return new(Read, Write, () => reply) { Judge = Judge, Claimed = claimed };
    }

    private static ProjectWrite InstalledToolWrite(string[] args, Handle app, Handle project, AssemblyLoadContext runtime, string path, ApprovalWords words,
        Func<string, string?> units)
    {
        var search = InstalledSearch.Of(args);
        string id = args[9], operation = "", overwritten = "";
        var assemblyType = OperationAssemblyType(project, runtime);
        Installed? choice = null;
        OperationSpeeds? speeds = null; // a machine kit leaves them alone

        PlannedWrite Read()
        {
            var op = NamedOperation(app, project, path, args[8], id);
            var xml = op.Object("get_XMLProp");
            operation = op.Text("GetName");
            var inventory = Inventory(project, search.Scale, search.NeedsAngle);
            choice = inventory.Where(search.Fits).SingleOrDefault(t => t.ID == args[10] && !string.IsNullOrWhiteSpace(t.Identity) && t.Identity == args[11]);
            var (node, listed) = Assignment(op, xml, assemblyType);
            var before = AssignedTool(inventory, node, listed) is { } held ? Binding(held) : HeldTool(project, node, listed);
            var after = choice == null ? null : Binding(choice);
            string? own = units(id);
            speeds = choice is { Node: false } ? Speeds(xml, own) : null;
            bool selected = IsSelected(project, id), suitable = SuitableCycle(xml, search.Mill);
            return new(id, operation, ProjectToolChangePlan.Digest(new { path, operation, type = xml.Text("get_Name"), selected, before, after, speeds }),
                before == null ? "none" : ProjectToolChangePlan.Digest(before), after == null ? null : ProjectToolChangePlan.Digest(after),
                ProjectToolChangePlan.Digest(after), words.ToolChange(operation, id, before, after, speeds),
                !selected ? NotSelected : OtherUnits(args[2], own) ?? (!suitable ? "Selected operation does not match the search."
                    : after == null ? "Installed tool or geometry changed." : null)) { Speeds = speeds };
        }

        string? Write()
        {
            // SetInstalled reads the assignment back.
            var op = NamedOperation(app, project, path, args[8], id);
            SetInstalled(project, runtime, op, id, choice!.ID, choice.Node);
            if (speeds is { } before)
                overwritten = $". {before.Overwritten(Optional(() => Speeds(op.Object("get_XMLProp"), before.Units)), KeptWithTheTool)} {OperationSpeeds.HowToSet}";
            return null;
        }

        return new(Read, Write, () => $"{operation} [{id}] → {choice!.Magazine} T#{choice.Position} {choice.Caption}{overwritten}")
        {
            Effects = () => words.SideEffects([choice!.Node ? "machineMagazine" : "projectToolList"], search.Mill && choice.Node),
            Claimed = args[2]
        };
    }

    private static bool Has(Handle xml, string key) => Convert.ToBoolean(xml.Call("get_PropExists", [key]).Value);
    private static double Float(Handle xml, string key) => Convert.ToDouble(xml.Call("GetFloat", [key]).Value);
    private static bool Mills(Handle xml) => Has(xml, "ConditionsSection.Spindle.Speed.Mode");

    private static (CuttingSetting? Speed, CuttingSetting? Feed) CuttingValues(Handle xml, bool imperial) =>
        CuttingSetting.Read(Mills(xml), imperial, key => Has(xml, key), key => xml.Count("GetInteger", key), key => Float(xml, key));

    private static readonly string[] Tubes = ["Flood", "Mist", "Tool", .. Enumerable.Range(4, 17).Select(n => "Coolant" + n)];

    /// <summary>What ENCY overwrites when it gives an operation a tool of the project's list.</summary>
    private static OperationSpeeds Speeds(Handle xml, string? units)
    {
        var (speed, feed) = CuttingValues(xml, imperial: false);
        string section = Mills(xml) ? "ConditionsSection.Coolant." : "Coolants.";
        bool[] tubes = Tubes.TakeWhile(t => Has(xml, section + t)).Select(t => Convert.ToBoolean(xml.Call("GetBoolean", [section + t]).Value)).ToArray();
        return new(speed, feed, tubes.Length == 0 ? null : Enumerable.Range(1, tubes.Length).Where(n => tubes[n - 1]).ToArray(), units);
    }

    private const string KeptWithTheTool = "which ENCY keeps with this tool";

    /// <summary>The speed and the feed of a request, which the operation has to know.</summary>
    private static List<CuttingSetting> RequestedCutting(string[] args, Handle xml)
    {
        var settings = new List<CuttingSetting>();
        for (int i = 5; i < args.Length; i += 2) settings.Add(new(args[i], double.Parse(args[i + 1], CultureInfo.InvariantCulture)));
        foreach (var requested in settings)
        {
            var p = requested.Paths(Mills(xml));
            if (!Has(xml, p.ModePath) || !Has(xml, p.ValuePath)) throw new InvalidOperationException("Operation does not support " + requested.Unit);
        }
        return settings;
    }

    private static string CuttingReport(string status, string[] args, string operation, (CuttingSetting? Speed, CuttingSetting? Feed) before,
        IReadOnlyList<CuttingSetting> requested, (CuttingSetting? Speed, CuttingSetting? Feed) after) =>
        JsonSerializer.Serialize(new { status, operationId = args[3], operation, operationUnits = args[4],
            before = new { before.Speed, before.Feed }, requested, actual = new { after.Speed, after.Feed }, readBack = status == "applied" }, AuditOutput.Json);

    private static ProjectWrite CuttingWrite(string[] args, Handle app, Handle project, AssemblyLoadContext runtime, string path, ApprovalWords words,
        Func<string, string?> units, CuttingSource? source)
    {
        if (args[4] is not ("metric" or "imperial")) throw new ArgumentException("Verify the project path, operation id and measurement system.");
        bool imperial = args[4] == "imperial";
        string id = args[3], operation = "";
        var assemblyType = OperationAssemblyType(project, runtime);
        IReadOnlyList<CuttingSetting> wanted = [];
        (CuttingSetting? Speed, CuttingSetting? Feed) before = default, now = default;
        Handle? op = null, xml = null;

        PlannedWrite Read()
        {
            op = NamedOperation(app, project, path, args[2], id);
            // Asked before the values are read: with its answer ENCY puts back what the operation works with. A change that was cut short leaves others there.
            string? own = units(id);
            xml = op.Object("get_XMLProp");
            operation = op.Text("GetName");
            wanted = RequestedCutting(args, xml);
            now = CuttingValues(xml, imperial);
            var (node, listed) = Assignment(op, xml, assemblyType);
            // The speeds belong to the tool as much as to the operation: another tool makes this another question.
            var tool = HeldTool(project, node, listed);
            bool there = wanted.All(w => new[] { now.Speed, now.Feed }.Any(n => n?.Unit == w.Unit && SevenDigits.Same(n.Value, w.Value)));
            string request = ProjectToolChangePlan.Digest(wanted), state = ProjectToolChangePlan.Digest(new { now.Speed, now.Feed });
            return new(id, operation, ProjectToolChangePlan.Digest(new { path, operation, type = xml.Text("get_Name"), tool, state }),
                there ? request : state, request, request, words.Cutting(operation, id, tool, now.Speed, now.Feed, wanted, imperial, source),
                !CuttingSetting.IsPair(wanted) || !wanted.All(w => double.IsFinite(w.Value) && w.Value > 0) ? "Select one positive feed and one positive speed."
                    : OtherUnits(args[4], own)) { Speeds = Speeds(xml, args[4]) with { Coolant = null } }; // the coolant stays
        }

        string? Write()
        {
            before = now;
            CuttingSetting.Apply(wanted, Mills(xml!), imperial, key => Has(xml!, key), key => xml!.Count("GetInteger", key),
                (key, v) => xml!.Call("SetInteger", [key, v]), key => Float(xml!, key), (key, v) => xml!.Call("SetFloat", [key, v]), () => {
                    op!.Call("LoadFromXmlProp", [xml!.Value]);
                    xml = op.Object("get_XMLProp"); // verify on a fresh operation pointer
                });
            return ProjectToolChangePlan.Digest(wanted);
        }

        return new(Read, Write, () => CuttingReport("applied", args, operation, before, wanted, now))
        {
            Claimed = args[4],
            Already = () => units(id) != null ? ApprovedWrites.Already
                : "The operation shows these values already, so nothing was written. ENCY did not tell whether it works with them: enter them once more in ENCY to be sure.",
            // The values stand in the operation as soon as they are set. ENCY works with them only after a call of its own.
            Judge = (now, before) => now.Now == before ? new(false) : now.Now == now.Wanted
                ? new(null, "The operation shows the new speed and feed, but ENCY may not have taken them over. Repeat the request: it asks again if ENCY has not.") { Open = true }
                : new(null, ApprovedWrites.Neither)
        };
    }

    /// <param name="shelf">The package is of a shelf of the account, whose parts the person knows by their names.</param>
    private static ProjectWrite PackageWrite(string[] args, Handle app, Handle project, string path, ApprovalWords words, bool shelf)
    {
        string zip = args[3], magazine = args[4], reply = "";
        if (!string.Equals(path, args[2], StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The active project has changed. Current project: {path}");
        if (!Path.IsPathFullyQualified(zip) || !File.Exists(zip) || !Path.GetExtension(zip).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Pass the absolute path to a local GTC .zip file.");
        var products = ImportedFiles.Products(zip, shelf);
        var nodes = new Dictionary<int, Handle>();
        List<int> Added(string before) => nodes.Keys.Except(before.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => int.Parse(id, CultureInfo.InvariantCulture))).Order().ToList();

        PlannedWrite Read()
        {
            if (!string.Equals(app.Object("GetActiveProject").Text("GetFilePath"), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Active project changed.");
            var tools = project.Object("get_MachineTools");
            nodes.Clear();
            for (int i = 0, magazines = tools.Count("GetMagazinesCount"); i < magazines; i++)
            {
                var place = tools.Object("GetMagazine", i);
                for (int j = 0, count = place.Count("GetToolsCount"); j < count; j++)
                {
                    var node = place.Object("GetTool", j);
                    nodes[node.Count("get_NodeID")] = node;
                }
            }
            string installed = string.Join(',', nodes.Keys.Order()), hash = Sha256(zip);
            return new(null, Path.GetFileName(zip), ProjectToolChangePlan.Digest(new { path, installed, magazine, hash }), installed, null, hash,
                words.Package(zip, magazine, products));
        }

        string? Write()
        {
            var result = project.Object("get_MachineTools").Object("ImportGTC", zip, "", magazine);
            var text = new StringBuilder().AppendLine($"ENCY PID {args[1]} | Project: {path}")
                .AppendLine($"Library: {result.Object("get_ComponentsLibrary").Text("get_Path")}");
            var n = result.Count("get_ToolsCount");
            text.AppendLine($"Installed: {n}");
            for (int i = 0; i < n; i++) text.AppendLine(Tool(result.Object("get_Tool", i)));
            var errors = result.Strings("GetInstallErrors");
            text.AppendLine($"Skipped: {errors.Count}");
            foreach (var error in errors) text.AppendLine(error);
            reply = text.ToString().TrimEnd();
            return null; // ENCY's own list of what it installed is the read-back
        }

        return new(Read, Write, () => reply)
        {
            Judge = (now, before) => Added(before) is { Count: > 0 } added
                ? new(true, "New in the magazines: " + string.Join("; ", added.Take(50).Select(id => Tool(nodes[id]))) + (added.Count > 50 ? $"; and {added.Count - 50} more" : ""))
                : now.Now == before ? new(false) : new(null, ApprovedWrites.Neither)
        };
    }

    private static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }
}
