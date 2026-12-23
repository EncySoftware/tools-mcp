using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using ToolsMcp;
using Xunit;

[Collection("environment")] // one test sets variables of the process
public class LocalServerTests
{
    /**
     * A stdio server stands in the project the person has open. The full host builder read appsettings.json there and
     * watched the folder with all under it: renaming a folder of 30,000 files cost seconds of processor and held the
     * files meanwhile, and a settings file of somebody's own that did not parse stopped the server from starting.
     */
    [Fact]
    public void TheLocalServerReadsNoFileAndWatchesNoFolder()
    {
        var builder = LocalServer.Builder([]);

        Assert.DoesNotContain(((IConfigurationRoot)builder.Configuration).Providers, p => p is FileConfigurationProvider);
    }

    /** What stays of the full builder: the log on stderr, as stdout is the protocol alone, and a stop on Ctrl+C. */
    [Fact]
    public void TheLocalServerLogsToStderrAndStopsOnCtrlC()
    {
        using var host = LocalServer.Builder([]).Build();

        Assert.Contains(host.Services.GetServices<ILoggerProvider>(), p => p is ConsoleLoggerProvider);
        Assert.Equal(LogLevel.Trace, host.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.LogToStandardErrorThreshold);
        Assert.IsType<ConsoleLifetime>(host.Services.GetRequiredService<IHostLifetime>());
    }

    /** An editor's environment sets how much is logged, as it did under the full builder; where the log goes is the server's. */
    [Fact]
    public void TheEnvironmentSetsTheLogLevelButNotWhereTheLogGoes()
    {
        var given = new Dictionary<string, string>
        {
            // the most there is: the tests of the hosted server, run beside this one, lose nothing by it
            ["Logging__LogLevel__Default"] = "Trace",
            ["Logging__Console__LogToStandardErrorThreshold"] = "None",
        };
        var before = given.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        HostApplicationBuilder builder;
        foreach (var (name, value) in given) Environment.SetEnvironmentVariable(name, value);
        try { builder = LocalServer.Builder([]); }
        finally { foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value); }
        using var host = builder.Build();

        Assert.True(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Hosting.Lifetime").IsEnabled(LogLevel.Debug));
        Assert.Equal(LogLevel.Trace, host.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.LogToStandardErrorThreshold);
    }
}
