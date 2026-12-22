using System.Reflection;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using ToolsMcp;
using Xunit;

/** The README's tables tell a person what they can ask for: a tool with no row is never asked for, one with two rows drifts apart. */
public class ReadmeTests
{
    [Fact]
    public void EveryToolHasOneRow()
    {
        var rows = File.ReadLines(Path.Combine(Root(), "README.md")).Select(l => Regex.Match(l, "^\\| `([a-z_]+)`"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).ToList();
        var tools = typeof(ServeCommand).Assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>().ToList();

        string Names(IEnumerable<string> of) => string.Join(", ", of);
        Assert.True(tools.Except(rows).ToList() is [], "no row in README.md: " + Names(tools.Except(rows)));
        Assert.True(rows.Except(tools).ToList() is [], "no such tool: " + Names(rows.Except(tools)));
        Assert.True(rows.Count == tools.Count, "more than one row: " + Names(rows.GroupBy(r => r).Where(g => g.Count() > 1).Select(g => g.Key)));
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "README.md"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("no README.md above " + AppContext.BaseDirectory);
    }
}
