using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ToolsMcp;

/// <summary>How much is logged, as the environment and the command line set it.</summary>
internal static class LogLevels
{
    /**
     * A level the log does not know stopped the server as it was built, and an editor showed a dead server without a word.
     * Each such setting is taken out, so that the default level stands, and named on stderr: stdout is the protocol's.
     */
    public static void DropUnknown(IConfiguration configuration, TextWriter say)
    {
        foreach (var (key, value) in configuration.GetSection("Logging").AsEnumerable().ToList())
        {
            if (string.IsNullOrEmpty(value) || IsOne(value) || !IsLevel(key)) continue;
            configuration[key] = null;
            say.WriteLine($"tools-mcp: {key.Replace(":", "__")}={value} is not a log level, the default one is used. "
                          + $"The levels are {string.Join(", ", Enum.GetNames<LogLevel>())}.");
        }
    }

    // The log reads 10, or a list, as a level too, one that does not exist or that nobody named, and may then say nothing.
    private static bool IsOne(string value) =>
        !value.Contains(',') && Enum.TryParse<LogLevel>(value, true, out var level) && Enum.IsDefined(level);

    // Logging:LogLevel:..., Logging:<provider>:LogLevel:..., and the console's threshold for stderr
    private static bool IsLevel(string key)
    {
        var parts = key.Split(':');
        return parts.Length > 2 && Same(parts[1], "LogLevel") || parts.Length > 3 && Same(parts[2], "LogLevel")
               || Same(key, "Logging:Console:LogToStandardErrorThreshold");

        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }
}
