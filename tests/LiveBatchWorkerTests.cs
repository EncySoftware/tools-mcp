using System.Diagnostics;
using System.Text.Json.Nodes;
using ToolsMcp;
using Xunit;

public class LiveBatchWorkerTests
{
    private const int IpcSeconds = 5;

    // Run this same test assembly as a small child process. Shell startup must not
    // consume the IPC deadline before the first progress message is sent.
    private static ProcessStartInfo Helper(bool approve) => Helper(approve ? "--approve" : "--wait");

    internal static ProcessStartInfo Helper(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(LiveBatchWorkerTests).Assembly.Location },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static int Main(string[] args)
    {
#pragma warning disable CA1416 // ENCY is in memory here, so this worker runs wherever the tests do
        if (args is ["--ency-ipc", ..]) return LiveWriteToolsTests.Worker(args[1..]);
#pragma warning restore CA1416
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

    private const string Input = "{}";
    private static readonly ChangeOutcome[] Targets = [new("0f8fad5b-d9cb-469f-a165-70867728950e", "notApplied")];

    [Fact] public async Task HumanWaitCanExceedTheIpcTimeBudget()
    {
        Assert.Equal(LiveBatchWorker.Proceed, await LiveBatchWorker.Run(Helper(approve: true), Input, Targets,
            CancellationToken.None, TimeSpan.FromSeconds(IpcSeconds), TimeSpan.FromSeconds(20)));
    }

    [Fact] public async Task UnansweredApprovalExpiresBeforeAnyWrite()
    {
        var report = JsonNode.Parse(await LiveBatchWorker.Run(Helper(approve: false), Input, Targets,
            CancellationToken.None, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(150)))!;
        Assert.Equal("declined",(string?)report["status"]);
        Assert.StartsWith("Nobody answered",(string?)report["detail"]);
        Assert.Equal("notApplied",(string?)report["outcomes"]![0]!["status"]);
    }

    [Fact] public async Task TheReasonAWorkerStopsForReachesTheReply()
    {
        var report = JsonNode.Parse(await LiveBatchWorker.Run(Helper("--fail"), Input, Targets,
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
            ApprovedWrites.Checkpoint + "{\"operationId\":\"1\",\"status\":\"starting\"}\nENCY is busy.\n"));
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
            Input,Targets,new CancellationToken(canceled:true)))!;
        Assert.Equal("notApplied",(string?)report["status"]);
        Assert.Equal("notApplied",(string?)report["outcomes"]![0]!["status"]);
    }
}
