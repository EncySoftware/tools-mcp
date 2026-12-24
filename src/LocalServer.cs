using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ToolsMcp;

/// <summary>The server an editor starts: the tools over the MCP protocol, on stdin and stdout.</summary>
internal static class LocalServer
{
    /**
     * An empty builder on purpose. The full one reads appsettings.json in the working folder and watches that folder, with
     * all under it, for a change of the file; a stdio server stands in the project the person has open, where a large
     * rename kept it busy and held the files. No file is read for configuration here.
     * The tests give a transport of their own, the two ends of a pipe, and a clock; without them the server is on stdin and
     * stdout, by the system's clock.
     */
    public static HostApplicationBuilder Builder(string[] args, Action<IMcpServerBuilder>? transport = null, TimeProvider? clock = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });

        // How much is logged can be set in the environment (Logging__LogLevel__Default).
        var environment = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        LogLevels.DropUnknown(environment, Console.Error);
        builder.Logging.AddConfiguration(environment.GetSection("Logging"));
        // stdout is the MCP protocol; logs go to stderr only, whatever the environment says.
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.Services.AddSingleton<IToolsApi, ToolsApi>();
        builder.Services.AddSingleton<TokenProvider>();
        builder.Services.AddSingleton<IFileSink>(LocalFiles.Instance);

        var mcp = builder.Services
            .AddMcpServer()
            // no reply leaves for a cancelled call, and a write may have been made: the next call gives what it replied
            // before it, as a call refused for its arguments takes no note away from the next one
            .WithRequestFilters(f => f.AddCallToolFilter(CallArguments.Filter).AddCallToolFilter(new UnheardReplies(clock).Filter))
            .WithTools<CatalogueTools>()
            .WithTools<SearchTools>()
            .WithTools<ComponentTools>()
            .WithTools<BuildTools>()
            .WithTools<LibraryTools>()
            .WithTools<AdvancedTools>()
            .WithTools<EngineeringTools>()
            .WithTools<WorkflowTools>();
        if (transport != null) transport(mcp);
        else mcp.WithStdioServerTransport();

        if (OperatingSystem.IsWindows())
        {
            mcp.WithTools<LocalEncyTools>();
            if (LiveProjectChangeTools.Enabled)
                mcp.WithTools<LiveProjectChangeTools>();
        }

        return builder;
    }
}
