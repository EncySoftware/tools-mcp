using System.IO.Pipelines;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using ToolsMcp;
using Xunit;

/*
 * The SDK passes over a name it does not know inside an object, so a limit given as maxRpm instead of machineMaxRpm was
 * not kept and nobody said so; and a call without a required argument got only "An error occurred invoking ...". A name
 * that is no argument of the tool was passed over just so.
 */
[Collection("environment")] // the local server reads the switch of the writes as it is built
[SupportedOSPlatform("windows")]
public sealed class CallArgumentsTests
{
    private const string Component = "0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9";

    /** The local server on two pipes: the body calls its tools, and reads each reply as the text of all its parts. */
    private static async Task WithServer(Func<Func<string, object, Task<string>>, Task> body, FakeToolsApi? api = null)
    {
        var toServer = new Pipe();
        var fromServer = new Pipe();
        var builder = LocalServer.Builder([], mcp =>
        {
            mcp.WithStreamServerTransport(toServer.Reader.AsStream(), fromServer.Writer.AsStream());
            if (!OperatingSystem.IsWindows()) mcp.WithTools<LocalEncyTools>();
        });
        builder.Services.AddSingleton<IToolsApi>(api ?? new FakeToolsApi());
        builder.Services.AddSingleton<TokenProvider>(new FakeTokens());
        using var host = builder.Build();
        await host.StartAsync();
        using var client = new StreamWriter(toServer.Writer.AsStream()) { AutoFlush = true };
        using var server = new StreamReader(fromServer.Reader.AsStream());
        int id = 0;

        Task Send(object message) => client.WriteAsync(JsonSerializer.Serialize(message) + "\n");
        async Task<string> Ask(string method, object with)
        {
            await Send(new { jsonrpc = "2.0", id = ++id, method, @params = with });
            var message = JsonNode.Parse((await server.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)))!)!;
            return message["result"]?["content"] is JsonArray parts
                ? string.Join('\n', parts.Select(part => part!["text"]?.GetValue<string>()))
                : message.ToJsonString();
        }

        await Ask("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
        await body((tool, arguments) => Ask("tools/call", new { name = tool, arguments }));
        await host.StopAsync();
    }

    [Fact]
    public Task WhatTheSdkPassesOverIsRefusedByName() => WithServer(async Call =>
    {
        Assert.Equal("ERROR: give processId, projectPath, operationId, operationUnits.", await Call("get_operation_cutting_context", new { }));
        Assert.Equal("ERROR: give operationId.",
            await Call("get_operation_cutting_context", new { processId = 1, projectPath = "C:/p.stcp", operationUnits = "metric" }));
        Assert.StartsWith("ERROR: context takes no maxRpm, depthMm; it takes material, operation, apMm, aeMm, ",
            await Call("review_cutting_conditions", new { id = Component, context = new { maxRpm = 100, depthMm = 2 } }));
        Assert.StartsWith("ERROR: context takes no widthMm; it takes ", await Call("apply_operation_cutting", new
        {
            id = Component, condition = 1, boundary = "maximum", speedUnit = "rpm", feedUnit = "mm/min", processId = 1,
            projectPath = "C:/p.stcp", operationId = Component, operationUnits = "metric", context = new { widthMm = 3 },
        }));
        Assert.StartsWith("ERROR: customTools[0] takes no diameter; it takes family, diameterMm, ", await Call("build_kit",
            new { name = "K", componentIds = Array.Empty<string>(), customTools = new[] { new { family = "drill", diameter = 6, lengthMm = 60 } } }));
        Assert.Equal("ERROR: assemblies[0].setup.stickout takes no value; it takes mm, source.", await Call("add_to_library", new
        {
            id = Component,
            assemblies = new[] { new { componentIds = new[] { Component }, setup = new { stickout = new { value = 40, source = "measured" } } } },
        }));
        // a name of an object's own, given beside it: the limit would not be kept
        Assert.Equal("ERROR: machineMaxRpm belongs in context.", await Call("apply_operation_cutting", new
        {
            id = Component, condition = 1, boundary = "maximum", speedUnit = "rpm", feedUnit = "mm/min", processId = 1,
            projectPath = "C:/p.stcp", operationId = Component, operationUnits = "metric", machineMaxRpm = 3000,
        }));
        Assert.Equal("ERROR: diameterMm belongs in customTools[].",
            await Call("build_kit", new { name = "K", componentIds = Array.Empty<string>(), diameterMm = 6 }));
        // another name is passed over, as before
        Assert.DoesNotContain("belongs", await Call("review_cutting_conditions", new { id = Component, note = "x" }));
        // a name in other letter case is the same one to the SDK
        Assert.DoesNotContain("takes no", await Call("review_cutting_conditions", new { id = Component, context = new { MachineMaxRpm = 100 } }));
    });

    /**
     * A write ran without a name it did not know: previewonly for previewOnly asked for a write, and components for
     * componentIds made an empty library. Nothing is done now, and the reply gives the names.
     */
    [Fact]
    public Task AToolThatChangesSomethingDoesNothingWithANameThatIsNoArgumentOfIt()
    {
        var api = new FakeToolsApi();
        return WithServer(async Call =>
        {
            const string library = " It takes: name, componentIds, customTools, force. Call it again with the right names.";
            Assert.Equal("ERROR: Nothing was done: 'components' is no argument of create_library." + library,
                await Call("create_library", new { name = "Mills", components = new[] { Component } }));
            // the name of an argument is taken only as it is written, and the one that was meant is named
            Assert.Equal("ERROR: Nothing was done: 'ComponentIds' (did you mean componentIds?) is no argument of create_library."
                + library, await Call("create_library", new { name = "Drills", ComponentIds = new[] { Component } }));
            // two of them, one with an underscore, and what the call needs is among them
            Assert.Equal("ERROR: Nothing was done: 'Name' (did you mean name?), 'component_ids' (did you mean componentIds?) are no "
                + "arguments of create_library." + library,
                await Call("create_library", new { Name = "Mills", component_ids = new[] { Component } }));
            Assert.StartsWith("ERROR: Nothing was done: 'previewonly' (did you mean previewOnly?) is no argument of "
                + "apply_operation_cutting. It takes: ", await Call("apply_operation_cutting", new
                {
                    id = Component, condition = 1, boundary = "maximum", speedUnit = "rpm", feedUnit = "mm/min", processId = 1,
                    projectPath = "C:/p.stcp", operationId = Component, operationUnits = "metric", previewonly = true,
                }));
            // a name of one of the objects, where a required argument is missing as well
            Assert.StartsWith("ERROR: Nothing was done: 'diameterMm' (belongs in customTools[]) is no argument of build_kit. It takes: ",
                await Call("build_kit", new { diameterMm = 6 }));
            // one that belongs in an object beside one that does not: both are told
            string both = await Call("apply_operation_cutting", new
            {
                id = Component, condition = 1, boundary = "maximum", speedUnit = "rpm", feedUnit = "mm/min", processId = 1,
                projectPath = "C:/p.stcp", operationId = Component, operationUnits = "metric", machineMaxRpm = 3000, note = "x",
            });
            Assert.StartsWith("ERROR: Nothing was done: 'note' is no argument of apply_operation_cutting. It takes: ", both);
            Assert.EndsWith(" Call it again with the right names. machineMaxRpm belongs in context.", both);
            // a measured length under another name would be lost
            Assert.Equal("ERROR: Nothing was done: 'gaugeLength' is no argument of create_assembly. It takes: id, componentIds, "
                + "customTool, number, place, spindle, gaugeLengthMm, name, setup. Call it again with the right names.",
                await Call("create_assembly", new { id = Component, componentIds = new[] { Component }, gaugeLength = 100 }));
            // a plain name that a client adds is refused as any other
            Assert.StartsWith("ERROR: Nothing was done: 'sessionId' is no argument of create_library.",
                await Call("create_library", new { name = "Mills", sessionId = "7" }));
            // an underscore ahead of an argument of the tool: the argument was meant
            Assert.StartsWith("ERROR: Nothing was done: '_preview_only' (did you mean previewOnly?) is no argument of "
                + "apply_operation_cutting. It takes: ", await Call("apply_operation_cutting", new
                {
                    id = Component, condition = 1, boundary = "maximum", speedUnit = "rpm", feedUnit = "mm/min", processId = 1,
                    projectPath = "C:/p.stcp", operationId = Component, operationUnits = "metric", _preview_only = true,
                }));
            Assert.Empty(api.Calls);

            // with its own names it runs, and nothing is said of them
            string made = await Call("create_library", new { name = "Taps", force = false });
            Assert.StartsWith("Created 'Taps'", made);
            Assert.DoesNotContain("NOTE", made);
            // what a client marks as its own, by the protocol's convention, the assistant cannot take out
            string marked = await Call("create_library", new { name = "Reamers", _meta = new { progressToken = 1 }, _progressToken = 2 });
            Assert.StartsWith("Created 'Reamers'", marked);
            Assert.DoesNotContain("NOTE", marked);
        }, api);
    }

    /** A tool that only reads runs without such a name, and the reply ends by naming it. */
    [Fact]
    public Task AToolThatOnlyReadsRunsAndNamesItAtTheEnd() => WithServer(async Call =>
    {
        Assert.EndsWith("\nNOTE: 'libraryName' is no argument of show_library and was passed over; it takes: id.",
            await Call("show_library", new { id = Component, libraryName = "Mills" }));
        // two of them, in the reply that refuses the call for what it lacks
        Assert.Equal("ERROR: give id.\nNOTE: 'Id', 'name' are no arguments of show_library and were passed over; it takes: id.",
            await Call("show_library", new { Id = Component, name = "Mills" }));
        // a client's own is not named; one that is an argument but for its underscore is
        Assert.DoesNotContain("NOTE", await Call("show_library", new { id = Component, _meta = new { progressToken = 1 } }));
        Assert.EndsWith("\nNOTE: '_id' is no argument of show_library and was passed over; it takes: id.",
            await Call("show_library", new { id = Component, _id = Component }));
        // a tool that takes nothing
        Assert.EndsWith("\nNOTE: 'all' is no argument of list_libraries and was passed over; it takes none.",
            await Call("list_libraries", new { all = true }));
    });

    /** The hint decides: a tool that only reads and does not say so would refuse, one that writes and says it reads would run. */
    [Fact]
    public void EveryToolSaysWhetherItOnlyReads()
    {
        var changing = typeof(ServeCommand).Assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()).OfType<McpServerToolAttribute>()
            .Where(tool => !tool.ReadOnly).Select(tool => tool.Name!).ToHashSet();
        Assert.Equal(new[]
        {
            "add_to_library", "apply_operation_cutting", "apply_project_tool_changes", "assign_installed_operation_tool",
            "assign_operation_drill", "assign_operation_mill", "build_custom_tool", "build_gtc_package", "build_kit",
            "copy_kit_with_connector", "create_assembly", "create_library", "delete_library", "download_kit", "export_assembly", "export_library",
            "export_project_setup_sheet", "export_shelf_gtc", "export_tool_list", "import_project_gtc", "install_shelf_in_project",
            "register_ency_library", "remember_project_tool_answers", "remove_from_library", "rename_library", "save_component_file",
            "save_personal_cutting_setting", "simulate_project_tool_assemblies", "update_assembly",
        }, changing.Order(StringComparer.Ordinal));
        // so no write into the open project runs with such a name, and no reply kept after a cancel is one of such a call
        Assert.Subset(changing, UnheardReplies.Commands);
    }
}
