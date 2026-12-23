using System.ComponentModel;
using System.Reflection;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;
using ToolsMcp;
using Xunit;

/** What the next call says of a call whose reply never left the server. */
[SupportedOSPlatform("windows")]
public class UnheardRepliesTests
{
    [Theory]
    [InlineData(12, "after 12 s", false)]
    [InlineData(59.9, "after 60 s", true)]
    [InlineData(1800, "after 30 min", false)]
    public void OnlyACallCancelledAfterAboutAMinuteIsPutDownToTheClientsLimit(double seconds, string after, bool limit)
    {
        string note = UnheardReplies.Note("import_project_gtc", TimeSpan.FromSeconds(seconds), "Done.");
        Assert.StartsWith("NOTE: an earlier call of import_project_gtc was cancelled " + after, note);
        Assert.EndsWith("\nDone.", note);
        Assert.Equal(limit, note.Contains("The client's own time limit probably ended it: the README says under \"Change the open ENCY project\""));
    }

    /** A command added later is easy to forget here: all that ask in a window, and the simulation. */
    [Fact]
    public void KeptAreTheRepliesOfEveryWriteAndOfTheSimulation()
    {
        var writes = typeof(ServeCommand).Assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttribute<DescriptionAttribute>()?.Description.EndsWith(LiveProjectChangeTools.Asks) == true)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name!).ToList();
        Assert.Equal(7, writes.Count);
        Assert.Equal(writes.Append("simulate_project_tool_assemblies").Order(), UnheardReplies.Commands.Order());
    }
}
