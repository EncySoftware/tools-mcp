using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

public class LiveBatchWorkerTests
{
    private const int IpcSeconds = 5;

    // Run this same test assembly as a small child process. Shell startup must not
    // consume the IPC deadline before the first progress message is sent.
    private static ProcessStartInfo Helper(bool approve) =>
        new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(LiveBatchWorkerTests).Assembly.Location, approve ? "--approve" : "--wait" },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };

    private static int Main(string[] args)
    {
        if (args is not ["--approve"] and not ["--wait"]) return 2;
        if (Console.ReadLine() == null) return 2;
        Console.Error.WriteLine(LiveBatchWorker.Waiting);
        if (args[0] == "--approve")
        {
            Thread.Sleep(TimeSpan.FromSeconds(IpcSeconds + 1));
            Console.Error.WriteLine(LiveBatchWorker.Approved);
        }

        if (Console.ReadLine() is not { } acknowledgement) return 2;
        Console.WriteLine(acknowledgement);
        return 0;
    }

    private static readonly string Input = JsonSerializer.Serialize(new ToolPlanRequest("part.stcp", "metric",
        [new(Guid.NewGuid().ToString(),"42","id","through",10,40)], "preview", true),AuditOutput.Json);

    [Fact] public async Task HumanWaitCanExceedTheIpcTimeBudget()
    {
        Assert.Equal(LiveBatchWorker.Proceed, await LiveBatchWorker.Run(Helper(approve: true), Input,
            CancellationToken.None, TimeSpan.FromSeconds(IpcSeconds), TimeSpan.FromSeconds(20)));
    }

    [Fact] public async Task UnansweredApprovalExpiresBeforeAnyWrite()
    {
        var report = JsonNode.Parse(await LiveBatchWorker.Run(Helper(approve: false), Input,
            CancellationToken.None, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(150)))!;
        Assert.Equal("notApplied",(string?)report["status"]);
        Assert.Equal("notApplied",(string?)report["outcomes"]![0]!["status"]);
    }

    [Theory]
    [InlineData(false,"MCP_BATCH_PROCEED",false)]
    [InlineData(true,"",false)]
    [InlineData(true,"MCP_BATCH_PROCEED",true)]
    public void BothDesktopAndSupervisorMustApprove(bool operatorAccepted,string acknowledgement,bool expected)
    {
        using var input=new StringReader(acknowledgement);
        using var progress=new StringWriter();
        Assert.Equal(expected,LiveBatchWorker.RequestConsent(input,progress,_=>operatorAccepted));
        Assert.Contains(LiveBatchWorker.Waiting,progress.ToString());
        Assert.Equal(operatorAccepted,progress.ToString().Contains(LiveBatchWorker.Approved));
    }

    [Fact] public async Task CancelledCallDoesNotStartItsWorker()
    {
        var report=JsonNode.Parse(await LiveBatchWorker.Run(new ProcessStartInfo("no-such-program"),
            Input,new CancellationToken(canceled:true)))!;
        Assert.Equal("notApplied",(string?)report["status"]);
        Assert.Equal("notApplied",(string?)report["outcomes"]![0]!["status"]);
    }
}
