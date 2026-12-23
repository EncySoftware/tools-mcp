using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using ToolsMcp;
using Xunit;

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
}
