using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace ToolsMcp;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed partial class LocalEncyTools(IToolsApi api, TokenProvider tokens)
{
    /// <summary>Writing into the open project waits for the operator's own switch, as the batch apply does; previews still run.</summary>
    internal static string? WritesOff() => LiveProjectChangeTools.Enabled ? null :
        "ERROR: writing to the open ENCY project is disabled. Use the read-only tools and previews; the operator enables writes locally with " +
        LiveProjectChangeTools.Setting + "=1.";

    [McpServerTool(Name = "list_project_tools", ReadOnly = true), Description(
        "Reads installed tools from the current ENCY machine magazines. Returns the ENCY process id, project path, magazine, actual T position and component caption. If several ENCY processes are open, choose a processId.")]
    public Task<string> ListProjectTools(int? processId = null) => Run("list", processId, []);

    private const string Twice = " After a cancelled call it may give that call's reply and import nothing: a second import puts the tools in twice.";

    [McpServerTool(Name = "import_project_gtc"), Description(
        "Installs a local GTC zip into the specified open ENCY project in advanced tools mode. Creates a component library, modifies the open project and reports installed tools and skipped reasons. Use list_project_tools to identify the target; never assume a shelf T number is its magazine position. Does not save the project." + Twice + LiveProjectChangeTools.Asks)]
    public Task<string> ImportProjectGtc(int processId, string projectPath, string packagePath, string? magazine = null,
        CancellationToken cancellationToken = default)
        => WritesOff() is { } off ? Task.FromResult(off) : ImportPackage(processId, projectPath, packagePath, magazine, cancellationToken);

    /// <summary>Tells the worker that the package is of a shelf of the account.</summary>
    internal const string FromShelf = "shelf";

    private static Task<string> ImportPackage(int processId, string projectPath, string packagePath, string? magazine,
        CancellationToken cancellationToken, string input = "") =>
        Write("import", processId, [projectPath, packagePath, magazine ?? ""], new(null, "notApplied") { Package = Path.GetFileName(packagePath) },
            cancellationToken, input);

    [McpServerTool(Name = "list_tool_operations", ReadOnly = true), Description(
        "Shows the names and ids of operations that use a tool position in a specific magazine of the open ENCY project. Use the magazine name or caption and T number from list_project_tools.")]
    public Task<string> ListToolOperations(int processId, string magazine, int position) =>
        Run("operations", processId, [magazine, position.ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    [McpServerTool(Name = "apply_operation_cutting"), Description(
        "Apply a supplier's speed and feed from one article condition to a named ENCY operation. " +
        "Use get_cutting_data for the condition number and list_tool_operations for the operation id. " +
        "Supply the active operation's displayed measurement system (metric or imperial), the exact speed and feed units from the row, " +
        "and either minimum or maximum. Supply previewOnly=true for before/after preview. For a constrained pass use review_cutting_conditions, its conditionKey and the same context (fixed rpm/mm/min). acceptUnverified=true lets a partly checked condition through to the person, who sees what is unverified. Applying returns values re-read from ENCY after writing, without saving the project." + LiveProjectChangeTools.Asks)]
    public Task<string> ApplyOperationCutting(string id, int condition, string boundary, string speedUnit,
        string feedUnit, int processId, string projectPath, string operationId, string operationUnits,
        CuttingPass? context=null,string? conditionKey=null,string? personalCorrectionId=null,bool previewOnly=false,bool acceptUnverified=false,
        CancellationToken cancellationToken = default) =>
        !previewOnly && WritesOff() is { } off ? Task.FromResult(off) : Replies.WithToken(tokens, async token =>
        {
            if (Ids.Of(id) is not { } cid) return Ids.NotAComponent(id);
            if (boundary is not ("minimum" or "maximum") || operationUnits is not ("metric" or "imperial"))
                return "ERROR: specify minimum or maximum, and the operation units (metric or imperial).";
            IReadOnlyList<CuttingSetting> settings;
            CuttingSource source;
            string? limitSource=null;
            if(context!=null) {
                if(string.IsNullOrWhiteSpace(conditionKey)||speedUnit!="rpm"||feedUnit!="mm/min")
                    return "ERROR: supply the reviewed condition key; verified fixed pairs use rpm and mm/min.";
                var review=await api.ReviewCutting(cid,context with {OnlyCondition=condition,Offset=0,Size=1},token);
                var row=review["items"]?.AsArray().FirstOrDefault(r=>(string?)r?["key"]==conditionKey);
                // Where the upper limit comes from, or that there is nothing to compare with, in the site's own sentence.
                limitSource=(string?)review["limitSource"];
                string Refused(string why)=>$"ERROR: {why}"+(limitSource==null?"":" "+limitSource);
                if(row==null)return Refused("the requested condition has changed or conflicts with this pass.");
                if(!previewOnly&&!acceptUnverified&&(string?)row["status"]=="partial")
                    return "ERROR: confirm the unverified pass conditions before applying this row.";
                System.Text.Json.Nodes.JsonNode? pair;
                if(personalCorrectionId==null)pair=row["fixedPairs"]?.AsArray().FirstOrDefault(p=>(string?)p?["boundary"]==boundary);
                else pair = ReviewedCorrection(review["personalCorrections"]?.AsArray(), personalCorrectionId, conditionKey);
                if(pair==null)return Refused("no verified fixed pair for this boundary, correction and supplied limits.");
                settings=[new("rpm",(double)pair["rpm"]!),new("mm/min",(double)pair["feedMmMin"]!)];
                source=CuttingSource.Of(review,row,context,condition,boundary,personalCorrectionId==null?null:pair);
            } else {
                if(conditionKey!=null||personalCorrectionId!=null)return "ERROR: provide the matching pass context.";
                var rows = (await api.GetCompat(cid, token))?.ArticleCutting;
                if (rows == null || condition < 1 || condition > rows.Count) return "ERROR: unknown article condition.";
                settings = CuttingSetting.FromArticle(rows[condition - 1].Fields, boundary == "maximum")
                    .Where(s => s.Unit == speedUnit || s.Unit == feedUnit).ToList();
                if (!CuttingSetting.IsPair(settings) || speedUnit is not ("rpm" or "m/min"))
                    return "ERROR: select one available spindle or cutting speed and one available feed from the condition.";
                source = CuttingSource.Of(rows[condition - 1], condition, boundary);
            }
            string[] arguments = [projectPath, operationId, operationUnits,
                .. settings.SelectMany(s => new[] { s.Unit, s.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) })];
            string Limited(string reply) => With(reply, "limitSource", reply.StartsWith('{') ? limitSource : null);
            if (previewOnly) return Limited(await Run("cutting-preview", processId, arguments));
            if (source.Article == null && (await api.GetComponent(cid, token))?.Component is { } article)
                source = source with { Maker = article.Maker ?? article.KitName, Article = article.Name };
            return Limited(await Write("cutting", processId, arguments, new(operationId, "notApplied"), cancellationToken,
                System.Text.Json.JsonSerializer.Serialize(source, AuditOutput.Json)));
        });

    internal static JsonNode? ReviewedCorrection(JsonArray? corrections, string personalCorrectionId, string conditionKey)
    {
        if (Ids.Of(personalCorrectionId) is not { } id) return null;
        return corrections?.FirstOrDefault(p => Ids.Of((string?)p?["id"]) == id &&
            (string?)p?["conditionKey"] == conditionKey && (bool?)p?["withinSuppliedLimits"] == true);
    }

    [McpServerTool(Name = "install_shelf_in_project"), Description(
        "Imports a saved catalogue shelf into an open ENCY project in one call. Use a libraryId from list_libraries and the PID and exact project path from list_project_tools. Creates a component library, installs compatible tools, reports actual holders and positions. Does not save the project." + Twice + LiveProjectChangeTools.Asks)]
    public Task<string> InstallShelfInProject(string libraryId, int processId, string projectPath, string? magazine = null,
        CancellationToken cancellationToken = default) =>
        WritesOff() is { } off ? Task.FromResult(off) : Replies.WithToken(tokens, token => UnlessGivenUp(new(null, "notApplied"), cancellationToken, async () =>
        {
            if (Ids.Of(libraryId) is not { } id) return Ids.NotALibrary(libraryId);
            var shelf = await LibraryTools.BuildShelfGtc(api, id, token, cancellationToken);
            using var package = shelf.Package;
            var file = await SavedFiles.Save(package, null);
            var result = await ImportPackage(processId, projectPath, file, magazine, cancellationToken, FromShelf);
            return With(result, "package", $"{shelf.Summary} GTC: {file}");
        }));

    [McpServerTool(Name="get_selected_hole_features",ReadOnly=true),Description("Read ENCY-recognized holes and compound hole stages for selected model geometry before planning operations. Returns reported entrances, thread dimensions and feature-local axial levels in mm. Reads selected faces and recognized features without starting full-project recognition or modifying the model. For a project without a current operation, specify the displayed metric or imperial system.")]
    public Task<string> GetSelectedHoleFeatures(string operationUnits="auto",int? processId=null) =>
        Run("selected-hole-features",processId,[operationUnits]);

    [McpServerTool(Name = "get_drilling_operation", ReadOnly = true), Description(
        "Read the selected drilling operation, its hole dimensions, material if specified, operation id and project path. " +
         "Units default to the selected operation export; supply metric or imperial for older ENCY. Dimensions returned are mm. " +
        "Face-linked recognition returns simple or compound hole stages, entrance chamfers and thread dimensions when reported by ENCY. Step order follows the model. Unresolved dimensions or depth references require user input. " +
        "diameterMm is null, with diameterNote, where ENCY has a diameter it starts a hole with (10 in the units of the project, or 10 mm or 0.4 in) " +
        "and the model does not show a hole of that size, with no step of another diameter, in every place that has it.")]
    public Task<string> GetDrillingOperation(string operationUnits = "auto", int? processId = null) =>
        operationUnits is "auto" or "metric" or "imperial" ? Run("drill-context", processId, [operationUnits])
            : Task.FromResult("ERROR: specify metric or imperial.");

    [McpServerTool(Name = "audit_project_tools", ReadOnly = true), Description(
        "Review the tools assigned to every operation of the open ENCY project, without changing selection or assignments. " +
        "Reports per-operation geometry checks for drilling and milling, identical hole groups, reasons for mismatches, " +
         "unverified dimensions and questions grouped across operations. Auto verifies the native export of each operation; pass displayed metric or imperial units to skip exports. " +
        "The check covers geometry only; through holes use zero additional breakthrough. No catalogue login required.")]
    public async Task<string> AuditProjectTools(string operationUnits = "auto", int? processId = null,
        [Description("Optional personal library ID for comparison with project tools. Shelf numbers or names alone do not identify project tools.")] string? libraryId = null)
    {
        if (operationUnits is not ("auto" or "metric" or "imperial")) return "ERROR: specify auto, metric or imperial.";
        if (libraryId != null && Ids.Of(libraryId) == null) return Ids.NotALibrary(libraryId);
        var raw = await Run("audit", processId, [operationUnits]);
        if (libraryId == null || raw.StartsWith("ERROR:", StringComparison.Ordinal)) return raw;
        return await Replies.WithToken(tokens, async token => {
            var library = await api.GetLibrary(Ids.Of(libraryId)!, token);
            if (library == null) return $"ERROR: no library {libraryId}.";
            var report = System.Text.Json.JsonSerializer.Deserialize<AuditReport>(raw, AuditOutput.Json)!;
            var result = JsonNode.Parse(raw)!.AsObject();
            result["personalLibraryComparison"] = System.Text.Json.JsonSerializer.SerializeToNode(new {
                libraryId = library.Id, libraryName = library.Name, source = "personalLibrary",
                items = AuditOutput.Compare(library, report.ProjectInventory)
            }, AuditOutput.Json);
            return result.ToJsonString();
        });
    }

    [McpServerTool(Name = "export_project_setup_sheet"), Description(
        "Write a UTF-8 CSV tooling setup sheet for the open project to Downloads or an absolute output folder. Lists machine, setup, " +
        "operation, assigned magazine and T number, tool, adapters, working reach, source, geometry findings and missing fields. " +
        "Use metric or imperial according to the project. Leaves operation assignments and the project file untouched.")]
    public async Task<string> ExportProjectSetupSheet(string operationUnits = "auto", int? processId = null, string? outputFolder = null)
    {
        var raw = await AuditProjectTools(operationUnits, processId);
        if (raw.StartsWith("ERROR:", StringComparison.Ordinal)) return raw;
        try {
        var report = System.Text.Json.JsonSerializer.Deserialize<AuditReport>(raw, AuditOutput.Json)
            ?? throw new System.Text.Json.JsonException("The audit returned no report.");
        var filename = (Path.GetFileNameWithoutExtension(report.ProjectPath) is {Length: >0} name ? name : "Project") + "-setup.csv";
        var path = SavedFiles.Save(new DownloadedFile(filename, AuditOutput.SetupCsv(report)), outputFolder);
        return $"Saved {report.Operations.Count} operation rows: {path}" + (report.KitMillNote is { } look ? "\n" + look : "");
        } catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or ArgumentException) {
            return "ERROR: could not write the setup sheet: " + e.Message;
        }
    }

    [McpServerTool(Name="get_milling_operation", ReadOnly=true), Description("Read the selected ENCY milling operation. Recognized geometry can provide pocket/side height, inside radius and available cutter width in mm. widthSource identifies a rectangular inside contour, a rectangular pocket floor or parallel walls of a recognized slot. bottomRadiusMm comes from the recognized closed-bottom pocket; zero is a verified square floor corner, null requires clarification. Check bottomRadiusSource.")]
    public Task<string> GetMillingOperation(string operationUnits="auto",int? processId=null) =>
        Run("mill-context",processId,[operationUnits]);

    private static string[] GeometryArgs(string units,string mode,double width,double depth,double extra,double? radius) =>
        [units,mode,width.ToString("R",System.Globalization.CultureInfo.InvariantCulture),depth.ToString("R",System.Globalization.CultureInfo.InvariantCulture),
         extra.ToString("R",System.Globalization.CultureInfo.InvariantCulture),radius?.ToString("R",System.Globalization.CultureInfo.InvariantCulture)??""];

    [McpServerTool(Name="find_tools_for_selected_operation", ReadOnly=true), Description(
        "Search the selected project's installed magazine/tools first, then matching warehouse assemblies and catalogue cutters. " +
        "mode: tip/cylinder/through for drilling, slot/shoulder for milling. widthMm is the hole diameter or available milling width; " +
        "a drill within 0.005 mm of the hole's diameter (0.003 mm below 1 mm) counts as its size. " +
        "Omit unknown geometry to read it from the operation. Missing fields can reuse verified local answers; set useRemembered=false to ignore them. All dimensions in mm. operationUnits defaults to auto, read from the selected operation. Tools in unverified lack a value needed to confirm the fit. Use ID and Identity from installed for assignment.")]
    public async Task<string> FindToolsForSelectedOperation(string operationUnits = "auto", string? mode = null, double? widthMm = null,
        double? depthMm = null, int? processId = null, double? breakthroughMm = null, double? innerRadiusMm = null,
        string material = "", string? spindle = null, int page = 0, int size = 20, bool? noInsideCorner = null,
        double? bottomRadiusMm = null,double? passDepthMm = null,bool useRemembered=true)
    {
        if (ProjectToolPlan.HasNonFiniteDimensions(widthMm, depthMm, breakthroughMm, innerRadiusMm, bottomRadiusMm, passDepthMm))
            return "ERROR: search dimensions must be finite.";
        var raw = await Run("operation-context", processId, [operationUnits]);
        if (raw.StartsWith("ERROR", StringComparison.Ordinal)) return raw;
        var context = JsonNode.Parse(raw)!.AsObject();
        var brief = OperationBrief.FromContext(context, mode, widthMm, depthMm, breakthroughMm ?? 0, innerRadiusMm,
            noInsideCorner, material, spindle, page, size);
        if(bottomRadiusMm.HasValue && brief.BottomRadius.HasValue && Math.Abs(bottomRadiusMm.Value-brief.BottomRadius.Value)>ProjectToolAudit.ToleranceMm(brief.BottomRadius))
            return "ERROR: supplied floor radius conflicts with the recognized pocket.";
        if(bottomRadiusMm.HasValue) brief=brief with{BottomRadius=bottomRadiusMm,BottomRadiusSource="user"};
        if(passDepthMm.HasValue) brief=brief with{PassDepth=passDepthMm};
        var rememberedFields=new List<string>();
        if(useRemembered && context["projectPath"]?.GetValue<string>() is {} path && Path.IsPathFullyQualified(path) &&
           context["processId"]?.GetValue<int>() is int pid && context["operationId"]?.GetValue<string>() is {} id) {
            var units=context["operationUnits"]!.GetValue<string>();
            var lookup=await OperationAnswerStore.ForProject(path).ForSelection(path,id,pid,units,async ()=>{
                var data=await Run("audit",pid,[units]);
                return data.StartsWith("ERROR",StringComparison.Ordinal) ? null :
                    System.Text.Json.JsonSerializer.Deserialize<AuditReport>(data,AuditOutput.Json);
            });
            if(lookup.Error!=null)return lookup.Error;
            brief=OperationAnswerStore.FillMissing(brief,lookup.Answer,breakthroughMm.HasValue,rememberedFields);
        }
        return await Replies.WithToken(tokens, async token => {
            var result = await api.FindOperationTools(brief, token);
            result["operationId"] = context["operationId"]?.DeepClone();
            result["operationUnits"] = context["operationUnits"]?.DeepClone();
            result["unitsSource"] = context["unitsSource"]?.DeepClone();
            if(rememberedFields.Count>0)result["rememberedFields"]=System.Text.Json.JsonSerializer.SerializeToNode(rememberedFields);
            if(context["holes"] is JsonArray holes) {
                var features=holes.SelectMany(h=>h?["recognized"] as JsonArray ?? []).Where(h=>h!=null)
                    .DistinctBy(h=>h!["assignedNode"]?.ToString()+"|"+h["featureId"]?.ToString());
                result["recognizedHoleGeometry"]=new JsonArray(features.Select(h=>h!.DeepClone()).ToArray());
                // why the diameter is asked for, where ENCY has one of its own
                if(brief.Diameter==null && holes.Select(h=>h?["diameterNote"]?.GetValue<string>()).FirstOrDefault(n=>n!=null) is {} unset)
                    result["diameterNote"]=unset;
            }
            if (context.ContainsKey("features"))
                result["widthSource"] = brief.WidthSource;
            result["projectPath"] = context["projectPath"]?.DeepClone();
            if(brief.Operation=="pocket"){
                result["bottomRadiusSource"]=brief.BottomRadiusSource;
                result["installedFitScope"]="Catalogue only: this ENCY inventory does not verify installed cutter corner radii.";
                return result.ToJsonString();
            }
            if (result["status"]?.GetValue<string>() != "ready") return result.ToJsonString();
            var fit = await Run("machine-fit", context["processId"]?.GetValue<int>() ?? processId,
                GeometryArgs(context["operationUnits"]!.GetValue<string>(), brief.Bottom ?? brief.Operation!, (brief.Diameter ?? brief.Width)!.Value,
                    brief.Depth!.Value, brief.Breakthrough ?? 0, brief.InnerRadius));
            if (fit.StartsWith("ERROR", StringComparison.Ordinal)) return fit;
            var local = JsonNode.Parse(fit)!.AsObject();
            if (!JsonNode.DeepEquals(context["operationId"], local["operationId"]) ||
                !JsonNode.DeepEquals(context["projectPath"], local["projectPath"]))
                return "ERROR: selected operation changed during the search.";
            result["installed"] = local["installed"]?.DeepClone();
            result["assignedTool"] = local["assignedTool"]?.DeepClone();
            result["unverified"] = local["unverified"]?.DeepClone();
            if (local["kitMillNote"] is { } look) result["kitMillNote"] = look.DeepClone();
            return result.ToJsonString();
        });
    }

    [McpServerTool(Name="assign_installed_operation_tool"),Description("Assign an already installed project or magazine tool, without import. Confirm the target with the user. Repeat the exact search dimensions, ID and Identity from find_tools_for_selected_operation. With a tool of the project's list ENCY also overwrites the operation's speed, feed and coolant; the reply gives the old ones. Does not save the project." + LiveProjectChangeTools.Asks)]
    public Task<string> AssignInstalledOperationTool(int processId,string projectPath,string operationId,string toolId,string identity,
        string operationUnits,string mode,double widthMm,double depthMm,double breakthroughMm=0,double? innerRadiusMm=null,
        CancellationToken cancellationToken = default) =>
        ProjectToolPlan.HasNonFiniteDimensions(widthMm, depthMm, breakthroughMm, innerRadiusMm) ?
            Task.FromResult("ERROR: assignment dimensions must be finite.") :
        WritesOff() is { } off ? Task.FromResult(off) :
        Write("machine-assign",processId,[.. GeometryArgs(operationUnits,mode,widthMm,depthMm,breakthroughMm,innerRadiusMm),projectPath,operationId,toolId,identity],new(operationId,"notApplied"),cancellationToken);

    private const string Overwrites = " ENCY also overwrites the operation's speed, feed and coolant, and where the project already has this tool it replaces it "
        + "in every operation that uses it; the reply gives the old values and names those operations.";

    [McpServerTool(Name="assign_operation_mill"),Description("After user confirmation, assign the selected catalogue end mill or saved assembly to the selected milling operation. Use IDs from get_milling_operation and find_operation_mills. The tool file is asked in the units of the project: leave operationUnits at auto unless ENCY does not say them. Does not save the project." + Overwrites + LiveProjectChangeTools.Asks)]
    public Task<string> AssignOperationMill(int processId,string projectPath,string operationId,string componentId,string? libraryId=null,string? assemblyId=null,
        string operationUnits="auto", CancellationToken cancellationToken = default) =>
        AssignCutter(true,processId,projectPath,operationId,componentId,libraryId,assemblyId,operationUnits,cancellationToken);

    [McpServerTool(Name = "assign_operation_drill"), Description(
        "Import one selected drill or saved warehouse assembly and assign it to the selected ENCY drilling operation. " +
        "Confirm the change with the user first. Use the processId, projectPath and operationId from get_drilling_operation " +
        "and the componentId, optional libraryId and assemblyId from find_operation_drills. The tool file is asked in the units of the project: " +
        "leave operationUnits at auto unless ENCY does not say them. Does not save the project." + Overwrites + LiveProjectChangeTools.Asks)]
    public Task<string> AssignOperationDrill(int processId, string projectPath, string operationId, string componentId,
        string? libraryId = null, string? assemblyId = null, string operationUnits = "auto", CancellationToken cancellationToken = default) =>
        AssignCutter(false,processId,projectPath,operationId,componentId,libraryId,assemblyId,operationUnits,cancellationToken);

    internal static bool TryWarehouseIds(string? libraryId, string? assemblyId, out string? library, out string? assembly)
    {
        library = Ids.Of(libraryId);
        assembly = Ids.Of(assemblyId);
        return (libraryId == null && assemblyId == null) || (library != null && assembly != null);
    }

    private Task<string> AssignCutter(bool mill,int processId,string projectPath,string operationId,string componentId,string? libraryId,string? assemblyId,
        string operationUnits,CancellationToken cancellationToken) =>
        WritesOff() is { } off ? Task.FromResult(off) : Replies.WithToken(tokens, token => UnlessGivenUp(new(operationId, "notApplied"), cancellationToken, async () =>
        {
            if (Ids.Of(componentId) is not { } cid) return Ids.NotAComponent(componentId);
            if (string.IsNullOrWhiteSpace(projectPath)) return "ERROR: specify the project. " + ApprovedWrites.Unsaved;
            if (!Guid.TryParse(operationId, out _) || !TryWarehouseIds(libraryId, assemblyId, out var library, out var assembly))
                return "ERROR: specify the selected project and operation, and both warehouse IDs or neither.";
            if (operationUnits is not ("auto" or "metric" or "imperial")) return "ERROR: specify auto, metric or imperial.";
            // ENCY takes the numbers of a tool file as they stand, so the site is asked for the units of the project
            cancellationToken.ThrowIfCancellationRequested();
            var own = await Run("units", processId, [projectPath, operationId]);
            if (own.StartsWith("ERROR", StringComparison.Ordinal)) return own;
            if (operationUnits != "auto" && EncyIpc.OtherUnits(operationUnits, own.Length > 0 ? own : null) is { } other) return "ERROR: " + other;
            string units = own.Length > 0 ? own : operationUnits;
            if (units == "auto")
                return "ERROR: ENCY does not say the units of this project: give operationUnits, metric or imperial, as ENCY shows them.";
            string asked = units == "imperial" ? ToolFileUnits.Inches : ToolFileUnits.Millimetres;
            // millimetres are what the site sends unasked
            string? named = asked == ToolFileUnits.Inches ? asked : null;
            var file = mill ? await api.ExportMill(cid, library, assembly, token, cancellationToken, named)
                : await api.ExportDrill(cid, library, assembly, token, cancellationToken, named);
            if (ToolFileUnits.Of(file) != asked)
                return asked == ToolFileUnits.Inches && file.ToolUnits == null
                    ? "ERROR: this project is in inches and tools.encycam.com gives this tool file in millimetres only, so nothing was written: "
                        + "in inches, use a project with a machine kit and put the tool in with install_shelf_in_project or import_project_gtc, "
                        + "which ENCY converts itself."
                    : ToolFileUnits.Mismatch(file, asked, "written");
            var path = DrillFileCache.Store(file.Bytes);
            return await Write(mill ? "mill-assign" : "drill-assign", processId, [projectPath, operationId, path, units], new(operationId, "notApplied"),
                cancellationToken);
        }));

    /// <summary>The program that serves as the worker: this one, started again. The tests put one with their own ENCY here.</summary>
    internal static Func<ProcessStartInfo> Program { get; set; } = () =>
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!);
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        return start;
    };

    // Keep each installation's native DLLs and COM objects in a separate short-lived process.
    private static ProcessStartInfo Worker(string operation, int pid, string[] arguments)
    {
        var start = Program();
        start.UseShellExecute = false;
        start.RedirectStandardOutput = start.RedirectStandardError = start.CreateNoWindow = true;
        start.StandardOutputEncoding = start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        start.ArgumentList.Add("--ency-ipc");
        start.ArgumentList.Add(operation);
        start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var value in arguments) start.ArgumentList.Add(value);
        return start;
    }

    /// <summary>A call given up while its file is still coming writes nothing: said so, not as a site that did not answer.</summary>
    private static async Task<string> UnlessGivenUp(ChangeOutcome target, CancellationToken cancellationToken, Func<Task<string>> write)
    {
        try { return await write(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ApprovedWrites.Interrupted([target], "The call was cancelled.");
        }
    }

    /// <summary>The way of every command that changes the open project: its worker asks the person before it writes.</summary>
    private static async Task<string> Write(string operation, int pid, string[] arguments, IReadOnlyList<ChangeOutcome> targets, string input, CancellationToken cancellationToken)
    {
        try
        {
            var start = Worker(operation, pid, arguments);
            start.RedirectStandardInput = true;
            return await LiveBatchWorker.Run(start, input, targets, cancellationToken, ReadAgain);
        }
        catch (Exception e) { return "ERROR: " + LiveBatchWorker.Reason(e.Message); }

        async Task<IReadOnlyList<ChangeOutcome>> ReadAgain(IReadOnlyList<ChangeOutcome> begun)
        {
            string found = await Run("read-again", pid, [operation, .. arguments], $"{input}\n{JsonSerializer.Serialize(begun, AuditOutput.Json)}\n",
                LiveBatchWorker.Limits.Usual.ReadAgain);
            try { return JsonSerializer.Deserialize<ChangeOutcome[]>(found, AuditOutput.Json) ?? []; }
            catch (JsonException) { return begun.Select(b => ApprovedWrites.Unknown(b, found.Replace("ERROR: ", ""))).ToList(); }
        }
    }

    private static Task<string> Write(string operation, int pid, string[] arguments, ChangeOutcome target, CancellationToken cancellationToken, string input = "") =>
        Write(operation, pid, arguments, [target], input, cancellationToken);

    /// <summary>A reply with something more to say. One in JSON stays JSON.</summary>
    private static string With(string reply, string name, string? text)
    {
        if (text == null) return reply;
        if (!reply.StartsWith('{')) return $"{reply}\n{text}";
        var json = JsonNode.Parse(reply)!;
        json[name] = text;
        return json.ToJsonString(AuditOutput.Json);
    }

    private static async Task<string> Run(string operation, int? pid, string[] arguments, string? input = null, TimeSpan? limit = null)
    {
        try
        {
            if (pid == null)
            {
                var instances = Process.GetProcessesByName("ency");
                try
                {
                    if (instances.Length == 0) return "ERROR: open a project in ENCY first.";
                    var available = instances.Where(p => EncyIpc.CanConnect(p.Id)).ToArray();
                    if (available.Length == 0) return "ERROR: " + EncyInstallation.Unavailable;
                    if (available.Length > 1)
                        return "ERROR: select an ENCY processId: " + string.Join(", ", available.Select(p => $"{p.Id} {p.MainWindowTitle}"));
                    pid = available[0].Id;
                }
                finally { foreach (var p in instances) p.Dispose(); }
            }
            var start = Worker(operation, pid.Value, arguments);
            start.RedirectStandardInput = input != null;
            if (operation == "assembly-simulation") SimulationScratch.Sweep(Path.GetTempPath(), DateTime.UtcNow, TimeSpan.FromHours(1));
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("Could not start ENCY IPC.");
            var stdout = worker.StandardOutput.ReadToEndAsync();
            var stderr = worker.StandardError.ReadToEndAsync();
            async Task SendInput() {
                if (input == null) return;
                try { await worker.StandardInput.WriteAsync(input); }
                catch (IOException) { /* A worker can exit before reading; its own error is on stderr. */ }
                finally { worker.StandardInput.Close(); }
            }
            var write = SendInput();
            var usual = LiveBatchWorker.Limits.Usual;
            using var timeout = new CancellationTokenSource(limit ?? (operation == "assembly-simulation" ? usual.Simulation : usual.Ency));
            try { await worker.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!worker.HasExited) worker.Kill(entireProcessTree: operation == "assembly-simulation");
                await worker.WaitForExitAsync();
                return "ERROR: ENCY did not reply in time.";
            }
            await write;
            var reply = (await stdout).Trim();
            var detail = LiveBatchWorker.Reason(await stderr);
            if (worker.ExitCode == 0) return reply;
            return "ERROR: " + (detail.Length > 0 ? detail : $"ENCY IPC stopped ({worker.ExitCode}). Check the project before retrying.");
        }
        catch (Exception e) { return "ERROR: " + LiveBatchWorker.Reason(e.Message); }
    }
}
