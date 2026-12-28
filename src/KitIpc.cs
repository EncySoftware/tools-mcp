using System.Text.Json;

namespace ToolsMcp;

internal static partial class EncyIpc
{
    private static string KitFile(string raw)
    {
        if (!Path.IsPathFullyQualified(raw) || raw.Any(char.IsControl) ||
            !Path.GetExtension(raw).Equals(".mKit", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply an absolute path to a local .mKit file.");
        string file = Path.GetFullPath(raw);
        if (OperatingSystem.IsWindows() && (file.StartsWith(@"\\", StringComparison.Ordinal) ||
            file.AsSpan(2).Contains(':') || new DriveInfo(Path.GetPathRoot(file)!).DriveType is not (DriveType.Fixed or DriveType.Removable)))
            throw new ArgumentException("Use a local drive for kit files.");
        return file;
    }

    private static Handle KitManager(Handle app) => app.Object("GetMachineKitManager");

    private static Handle Framework(Handle app) => app.Object("get_ComponentsFramework");

    private static void RequireKitMethod(Type type, string method)
    {
        if (type.GetMethod(method) == null)
            throw new NotSupportedException($"This installation of ENCY does not expose {type.Name}.{method}. Use a build with this kit API.");
    }

    internal static int KitCommand(string command, int pid, Handle app, Handle project, string path, WorkerDesk desk)
    {
        var query = JsonSerializer.Deserialize<KitQuery>(desk.In.ReadLine() ?? "", AuditOutput.Json)
            ?? throw new ArgumentException("Missing kit query.");
        if (query.Error() is { } problem) throw new ArgumentException(problem);
        object result = command == "kit-libraries" ? Libraries(app, query) : InspectKit(app, project, query);
        desk.Out.WriteLine(JsonSerializer.Serialize(new { processId = pid, projectPath = path, result }, AuditOutput.Json));
        return 0;
    }

    private static object Libraries(Handle app, KitQuery query)
    {
        var framework = Framework(app);
        var registry = framework.Object("get_LibraryManager");
        int total = registry.Count("GetCount");
        var libraries = new List<object>();
        for (int i = query.Offset; i < total && libraries.Count < query.Size; i++)
        {
            var info = registry.Object("GetItem", i);
            libraries.Add(new { name = info.Text("get_Name"), kitPath = info.Text("get_Path"), enabled = info.Count("GetEnabled") != 0 });
        }
        var manager = app.Type.GetMethod("GetMachineKitManager")?.ReturnType;
        var kit = manager?.GetMethod("OpenKit")?.ReturnType;
        return new
        {
            total, query.Offset, libraries, hasMore = query.Offset < total - libraries.Count,
            capabilities = new
            {
                registerLibrary = framework.Type.GetMethod("RegisterLibrary") != null,
                inspectFile = kit != null,
                machinePreview = manager?.GetMethod("CreateKitFromMachine") != null,
                connectorPlacement = kit?.GetMethod("GetPlugMatrix") != null && kit.GetMethod("GetSocketMatrix") != null
            }
        };
    }

    private static object InspectKit(Handle app, Handle project, KitQuery query)
    {
        var manager = KitManager(app);
        Handle? machine = null;
        string? file = query.KitPath;
        if (file == null)
        {
            machine = project.Object("get_MachineInformation");
            string schema = machine.Text("get_SchemaFilePath");
            if (Path.IsPathFullyQualified(schema))
            {
                string beside = KitFile(Path.ChangeExtension(schema, ".mKit"));
                if (File.Exists(beside)) file = beside;
            }
        }
        // A live library.GetKit() can save pending edits on release. Inspect the separate, read-only snapshot.
        // CreateKitFromMachine only accepts machines that do not already have a kit.
        if (file == null) RequireKitMethod(manager.Type, "CreateKitFromMachine");
        var kit = file == null ? manager.Object("CreateKitFromMachine", machine!.Value)
            : manager.Object("OpenKit", KitFile(file), true);
        try
        {
            var ids = kit.Object("GetComponents");
            int total = ids.Count("Count");
            var components = new List<object>();
            if (query.ComponentId is { } id)
                components.Add(ComponentDetail(kit, id));
            else
                for (int i = query.Offset; i < total && components.Count < query.Size; i++)
                {
                    string key = ids.Text("Get", i);
                    // IDs in a new in-memory preview may not survive the next call.
                    components.Add(file == null ? ComponentDetail(kit, key)
                        : new { componentId = key, name = kit.Text("GetName", key) });
                }
            return new
            {
                source = file == null ? "machineSchemaPreview" : "fileSnapshot",
                kitPath = kit.Text("get_FileName"), total, components, query.Offset,
                hasMore = query.ComponentId == null && query.Offset < total - components.Count
            };
        }
        finally { kit.Call("Close", []); }
    }

    private static object ComponentDetail(Handle kit, string id)
    {
        object Connection(string key) => new
        {
            id = key, name = kit.Text("GetName", key), code = kit.Text("GetConnectionCode", key),
            type = kit.Call("GetConnectionType", [key]).Value?.ToString()
        };
        object Placement(string? socket)
        {
            try { return KitPlacement.Read(kit, id, socket); }
            catch (Exception e) when (ReadError(e)) { return new { unavailable = e.GetBaseException().Message }; }
        }

        string name = kit.Text("GetName", id);
        string plug = kit.Text("GetPlug", id);
        return new
        {
            componentId = id, name, remoteId = kit.Text("GetRemoteID", id),
            type = Optional(() => kit.Call("GetComponentType", [id]).Value?.ToString()),
            modelId = Optional(() => kit.Text("GetComponentModel", id)),
            plug = new { connection = plug.Length == 0 ? null : Connection(plug), placement = Placement(null) },
            sockets = kit.Strings("GetSockets", id).Select(socketId => new
            {
                socketId, connections = kit.Strings("GetSocketConnections", id, socketId).Select(Connection).ToArray(),
                placement = Placement(socketId)
            }).ToArray()
        };
    }

    private static void SameKitProject(Handle app, string path)
    {
        if (!string.Equals(app.Object("GetActiveProject").Text("GetFilePath"), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The active ENCY project changed.");
    }

    private static ProjectWrite RegisterKit(string[] args, Handle app, string path, ApprovalWords words)
    {
        if (!string.Equals(path, args[2], StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The active ENCY project changed.");
        string file = KitFile(args[3]);
        var framework = Framework(app);
        RequireKitMethod(framework.Type, "RegisterLibrary");
        bool Registered() => framework.Object("get_LibraryManager").Count("IndexOfPath", file) >= 0;
        PlannedWrite Read()
        {
            SameKitProject(app, path);
            string hash = Sha256(file);
            return new(null, Path.GetFileName(file), ProjectToolChangePlan.Digest(new { path, file, hash }),
                Registered() ? "registered" : "missing", "registered", hash, words.RegisterKit(file)) { LibraryChange = true };
        }

        string Write()
        {
            var library = framework.Object("RegisterLibrary", file);
            if (!file.Equals(library.Text("get_Path"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ENCY returned a different library.");
            return "registered";
        }

        return new(Read, Write, () => $"Registered personal ENCY library: {file}")
        {
            Already = () => $"This file is already registered in ENCY: {file}"
        };
    }

    private static ProjectWrite CopyKit(string[] args, Handle app, string path, ApprovalWords words, KitEdit edit)
    {
        edit.Validate();
        if (!string.Equals(path, args[2], StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The active ENCY project changed.");
        string source = KitFile(args[3]), destination = KitFile(edit.OutputPath);
        var manager = KitManager(app);
        string digest = "";
        KitPlacement? after = null;
        KitPlacement Placement(Handle kit) => KitPlacement.Read(kit, edit.ComponentId, edit.SocketId);

        PlannedWrite Read()
        {
            SameKitProject(app, path);
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new IOException("Choose a new output file. Existing kits cannot be overwritten.");
            if (!Directory.Exists(Path.GetDirectoryName(destination))) throw new DirectoryNotFoundException("Choose an existing folder.");
            digest = Sha256(source);
            var kit = manager.Object("OpenKit", source, true);
            try
            {
                string name = kit.Text("GetName", edit.ComponentId);
                var before = Placement(kit);
                string stamp = ProjectToolChangePlan.Digest(new { path, source, digest, destination, edit, before });
                return new(null, Path.GetFileName(destination), stamp, "missing", null, digest,
                    words.CopyKit(source, destination, name, edit, before)) { LibraryChange = true };
            }
            finally { kit.Call("Close", []); }
        }

        string? Write()
        {
            string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".tools-mcp-{Guid.NewGuid():N}.mKit");
            // Copy only the bytes. A read-only source must not make the scratch file undeletable.
            using var input = File.OpenRead(source);
            var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output) input.CopyTo(output);
                if (Sha256(temp) != digest) throw new IOException("The source kit changed. Inspect it again.");
                var copy = manager.Object("OpenKit", temp, false);
                try
                {
                    if (copy.Count("get_IsReadOnly") != 0 || !temp.Equals(copy.Text("get_FileName"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("ENCY did not open a writable session on the copy.");
                    KitPlacement.Set(copy, edit.ComponentId, edit.SocketId, edit.Matrix, edit.Origin);
                    copy.Call("Save", []);
                }
                finally { copy.Call("Close", []); }

                var check = manager.Object("OpenKit", temp, true);
                try { after = Placement(check); }
                finally { check.Call("Close", []); }
                if (!after.Matches(edit.Matrix, edit.Origin))
                    throw new InvalidOperationException("The saved placement differs from the requested one.");
                File.Move(temp, destination, overwrite: false);
                return null;
            }
            finally { File.Delete(temp); }
        }

        return new(Read, Write, () => JsonSerializer.Serialize(new
        {
            status = "savedCopy", kitPath = destination, edit.ComponentId, edit.SocketId, placement = after
        }, AuditOutput.Json));
    }
}
