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

    /**
     * A level the log does not know stopped the server as it was built, and an editor showed a dead server without a word.
     * It starts with the default level and says on stderr which value it did not understand; stdout stays the protocol's.
     */
    [Theory]
    [InlineData("Logging__LogLevel__Default", "warn")]
    [InlineData("Logging__LogLevel__Microsoft", "verbose")]
    [InlineData("Logging__Console__LogLevel__Default", "warn")]
    [InlineData("Logging__Console__LogToStandardErrorThreshold", "all")]
    // read as levels that do not exist, or as one the person did not name, and the log went silent
    [InlineData("Logging__LogLevel__Default", "10")]
    [InlineData("Logging__LogLevel__Default", "Warning,Error")]
    [InlineData("Logging__LogLevel__Default", "Debug,Warning")]
    [InlineData("Logging__Console__LogToStandardErrorThreshold", "-1")]
    public void ALevelTheLogDoesNotKnowIsNamedAndTheServerStarts(string name, string value)
    {
        var (before, output, error) = (Environment.GetEnvironmentVariable(name), Console.Out, Console.Error);
        StringWriter said = new(), protocol = new();
        Environment.SetEnvironmentVariable(name, value);
        Console.SetOut(protocol);
        Console.SetError(said);
        try
        {
            using var host = LocalServer.Builder([]).Build();
            var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Hosting.Lifetime");
            Assert.True(log.IsEnabled(LogLevel.Information));
            Assert.False(log.IsEnabled(LogLevel.Debug));
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
            Environment.SetEnvironmentVariable(name, before);
        }

        Assert.Contains($"{name}={value} is not a log level", said.ToString());
        Assert.DoesNotContain(value, protocol.ToString());
    }

    /** A level given by its number means to the log what its name does: it stays, and nothing is said of it. */
    [Fact]
    public void ALevelGivenByItsNumberStays()
    {
        const string name = "Logging__LogLevel__Default";
        var (before, error) = (Environment.GetEnvironmentVariable(name), Console.Error);
        var said = new StringWriter();
        Environment.SetEnvironmentVariable(name, "3");
        Console.SetError(said);
        try
        {
            using var host = LocalServer.Builder([]).Build();
            var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.Hosting.Lifetime");
            Assert.True(log.IsEnabled(LogLevel.Warning));
            Assert.False(log.IsEnabled(LogLevel.Information));
        }
        finally
        {
            Console.SetError(error);
            Environment.SetEnvironmentVariable(name, before);
        }

        Assert.DoesNotContain("is not a log level", said.ToString());
    }
}
