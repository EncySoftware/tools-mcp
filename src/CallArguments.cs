using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ToolsMcp;

/// <summary>
/// The SDK passes over a name it does not know inside an object, so a limit given as maxRpm instead of machineMaxRpm was
/// not kept and nobody said so; a call without a required argument is answered "An error occurred invoking ..." and
/// nothing else. Both are refused here, by name. A name that is no argument of the tool the SDK passes over too: the call
/// runs without it, and the reply ends by naming it.
/// </summary>
internal static class CallArguments
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancel) =>
        {
            if (request.MatchedPrimitive is not McpServerTool tool) return await next(request, cancel);
            var arguments = request.Params?.Arguments;
            var result = Wrong(tool.ProtocolTool.InputSchema, arguments, out var told) is { } why
                ? new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "ERROR: " + why }] }
                : await next(request, cancel);
            // a part of its own, as a reply may be data that a line of text would break
            if (PassedOver(tool, arguments, told) is { } note) result.Content = [.. result.Content, new TextContentBlock { Text = note }];
            return result;
        };

    /** Why the call is refused, or null. `told`: the names that the reason speaks of, so that the line need not. */
    private static string? Wrong(JsonElement schema, IDictionary<string, JsonElement>? arguments, out List<string> told)
    {
        told = [];
        var missing = !schema.TryGetProperty("required", out var required) ? []
            : required.EnumerateArray().Select(r => r.GetString()!).Where(name => arguments?.ContainsKey(name) != true).ToList();
        if (missing.Count > 0) return $"give {string.Join(", ", missing)}.";
        if (arguments == null || !schema.TryGetProperty("properties", out var declared)) return null;
        // a name of one of the tool's objects, given beside it, would be passed over, and the limit in it with it
        var own = declared.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inside = Inside(schema, "").ToLookup(n => n.Name, n => n.Object, StringComparer.OrdinalIgnoreCase);
        told = arguments.Keys.Where(name => !own.Contains(name) && inside.Contains(name)).ToList();
        if (told.Count > 0)
            return string.Join("; ", told.Select(name => $"{name} belongs in {string.Join(" or ", inside[name].Distinct())}")) + ".";
        return arguments.Select(a => declared.TryGetProperty(a.Key, out var one) ? Unknown(one, a.Value, a.Key) : null).FirstOrDefault(w => w != null);
    }

    /**
     * The line that names what of the call no argument of the tool is, as written: the SDK takes none of it. A parameter the
     * tool takes and does not offer, the folder of the hosted server, is taken. What the refusal of the call speaks of
     * already is left out.
     */
    private static string? PassedOver(McpServerTool tool, IDictionary<string, JsonElement>? arguments, List<string> told)
    {
        if (arguments == null) return null;
        List<string> offered = tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var declared)
            ? declared.EnumerateObject().Select(p => p.Name).ToList() : [];
        var taken = tool.Metadata.OfType<MethodInfo>().SelectMany(method => method.GetParameters())
            .Where(p => p.ParameterType != typeof(CancellationToken)).Select(p => p.Name!).Concat(offered).ToHashSet();
        var passed = arguments.Keys.Where(name => !taken.Contains(name) && !told.Contains(name)).Select(name => $"'{name}'").ToList();
        if (passed.Count == 0) return null;
        return $"NOTE: {string.Join(", ", passed)} {(passed.Count == 1 ? "is no argument" : "are no arguments")} of "
            + $"{tool.ProtocolTool.Name} and {(passed.Count == 1 ? "was" : "were")} passed over; it takes"
            + (offered.Count > 0 ? $": {string.Join(", ", offered)}." : " none.");
    }

    /// <summary>The names that the objects within the arguments take, each with the path of its object.</summary>
    private static IEnumerable<(string Name, string Object)> Inside(JsonElement schema, string path)
    {
        if (schema.ValueKind != JsonValueKind.Object) yield break;
        if (schema.TryGetProperty("items", out var items))
            foreach (var found in Inside(items, path + "[]")) yield return found;
        if (!schema.TryGetProperty("properties", out var declared)) yield break;
        foreach (var property in declared.EnumerateObject())
        {
            if (path.Length > 0) yield return (property.Name, path);
            foreach (var found in Inside(property.Value, path.Length == 0 ? property.Name : $"{path}.{property.Name}")) yield return found;
        }
    }

    /// <summary>The first object in the value, or in the items of its lists, that has a name its schema does not.</summary>
    private static string? Unknown(JsonElement schema, JsonElement value, string path)
    {
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
            return value.EnumerateArray().Select((item, i) => Unknown(items, item, $"{path}[{i}]")).FirstOrDefault(w => w != null);
        if (value.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var declared)) return null;
        // the SDK takes a name in any letter case
        var known = declared.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var strange = value.EnumerateObject().Where(p => !known.ContainsKey(p.Name)).Select(p => p.Name).ToList();
        if (strange.Count > 0)
            return $"{path} takes no {string.Join(", ", strange)}; it takes {string.Join(", ", declared.EnumerateObject().Select(p => p.Name))}.";
        return value.EnumerateObject().Select(p => Unknown(known[p.Name], p.Value, $"{path}.{p.Name}")).FirstOrDefault(w => w != null);
    }
}
