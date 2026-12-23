using System.IO.Pipelines;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ToolsMcp;
using Xunit;

/*
 * The SDK passes over a name it does not know inside an object, so a limit given as maxRpm instead of machineMaxRpm was
 * not kept and nobody said so; and a call without a required argument got only "An error occurred invoking ...".
 */
[Collection("environment")] // the local server reads the switch of the writes as it is built
[SupportedOSPlatform("windows")]
public sealed class CallArgumentsTests
{
    private const string Component = "0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9";

    [Fact]
    public async Task WhatTheSdkPassesOverIsRefusedByName()
    {
        var toServer = new Pipe();
        var fromServer = new Pipe();
        var builder = LocalServer.Builder([], mcp =>
        {
            mcp.WithStreamServerTransport(toServer.Reader.AsStream(), fromServer.Writer.AsStream());
            if (!OperatingSystem.IsWindows()) mcp.WithTools<LocalEncyTools>();
        });
        builder.Services.AddSingleton<IToolsApi>(new FakeToolsApi());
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
            return message["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? message.ToJsonString();
        }
        Task<string> Call(string tool, object arguments) => Ask("tools/call", new { name = tool, arguments });

        await Ask("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        await Send(new { jsonrpc = "2.0", method = "notifications/initialized" });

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
        await host.StopAsync();
    }
}
