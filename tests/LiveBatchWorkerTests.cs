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
    private static ProcessStartInfo Helper(bool approve) => Helper(approve ? "--approve" : "--wait");

    private static ProcessStartInfo Helper(string mode) =>
        new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(LiveBatchWorkerTests).Assembly.Location, mode },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };

    private static int Main(string[] args)
    {
        if (args is not ["--approve"] and not ["--wait"] and not ["--fail"]) return 2;
        if (Console.ReadLine() == null) return 2;
        if (args[0] == "--fail")
        {
            Console.Error.WriteLine("Active project changed.");
            return 1;
        }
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

    [Fact] public async Task TheReasonAWorkerStopsForReachesTheReply()
    {
        var report = JsonNode.Parse(await LiveBatchWorker.Run(Helper("--fail"), Input,
            CancellationToken.None, TimeSpan.FromSeconds(20)))!;
        Assert.Equal("notApplied",(string?)report["status"]);
        Assert.StartsWith("Active project changed.",(string?)report["detail"]);
    }

    [Fact] public void TheReasonIsOneShortLineWithoutFoldersOfAProfile()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal("Cannot load CAMIPC.Helper.dll. Check it.", LiveBatchWorker.Reason(
            $"Cannot load {Path.Combine(home, "AppData", "Local", "ENCY 3", "CAMIPC.Helper.dll")}.\r\n  Check it.\r\n"));
        Assert.Equal("Could not copy a.stcp to b c.stcp", LiveBatchWorker.Reason(
            @"Could not copy C:\Users\anna\Documents\a.stcp to c:/users/anna/Parts/b c.stcp"));
        Assert.Equal("No access to ~ or ~", LiveBatchWorker.Reason($@"No access to {home} or C:\Users\anna"));
        Assert.Equal(@"Cannot load C:\Program Files\ENCY\Bin64\x.dll", LiveBatchWorker.Reason(@"Cannot load C:\Program Files\ENCY\Bin64\x.dll"));
        // what the worker reported about the changes themselves is not a reason
        Assert.Equal("ENCY is busy.", LiveBatchWorker.Reason(
            ProjectToolChangePlan.CheckpointPrefix + "{\"operationId\":\"1\",\"status\":\"starting\"}\nENCY is busy.\n"));
        var cut = LiveBatchWorker.Reason(new string('x', 5000));
        Assert.InRange(cut.Length, 200, 301);
        Assert.EndsWith("…", cut);
        Assert.Equal("", LiveBatchWorker.Reason(" \r\n"));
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
