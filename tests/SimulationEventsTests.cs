using System.Runtime.Versioning;
using ToolsMcp;
using Xunit;

// Keep the names of the installed interop interfaces. No ENCY process or COM installation is used.
namespace CAMIPC.Simulator;

public interface IEventHandler { int GetTimeOut(string id); }
public interface ICamIpcHandlerSimulatorStarted { void SimulatorStarted(string id); }
public interface ICamIpcHandlerSimulatorStoppedWithReason { void SimulatorStoppedWithReason(string id, End reason); }
public interface ICamIpcHandlerSimulatorCollisionFound { void SimulatorCollisionFound(string id, ICamIpcSimulatorCollision pair); }
public enum End { cssrFinished, cssrInterrupted, cssrError }
public interface ICamIpcSimulatorCollision
{
    SimulationEventsTests.Operation Operation { get; }
    int Node { get; }
    SimulationEventsTests.Body Body1 { get; }
    SimulationEventsTests.Body Body2 { get; }
}

[SupportedOSPlatform("windows")]
public sealed class SimulationEventsTests
{
    public sealed class Operation
    {
        public string GetId() => FakeEncy.Slot;
        public Operation McdTree => this;
        public int IndexOfNode(int node) => node;
    }

    public sealed record Body(string Kind, string Id, string Caption);
    public sealed class Pair(int index, Simulator sim) : ICamIpcSimulatorCollision
    {
        public Operation Operation => sim.InCall ? throw new Exception("Blocking call in progress") : new();
        public int Node => index;
        public Body Body1 => new("ccbkHolder", "13", "Chuck");
        public Body Body2 => new("ccbkFixture", "14", "Fixture");
    }

    public sealed class Simulator
    {
        public string Id = "";
        public IEventHandler? Handler;
        public bool Refuse, InCall, Detached;
        public double Minutes;
        public object GetDefaultListener() => this;
        public double GetOperationStartTime(Operation op) => Refuse ? throw new Exception("no timeline") : Minutes;
        public void RegisterHandler(string id, IEventHandler handler, object listener)
        {
            if (Refuse) throw new Exception("not available");
            Id = "sdk-instance " + id;
            Handler = handler;
        }
        public void UnregisterHandler(string id)
        {
            Detached = Id == "sdk-instance " + id;
            Handler = null;
        }
        public void Play(int collisions, End reason, bool start = true)
        {
            InCall = true;
            Assert.True(Handler!.GetTimeOut("") > 0);
            if (start) ((ICamIpcHandlerSimulatorStarted)Handler).SimulatorStarted(Id);
            for (int i = 0; i < collisions; ++i)
                ((ICamIpcHandlerSimulatorCollisionFound)Handler).SimulatorCollisionFound(Id, new Pair(i, this));
            ((ICamIpcHandlerSimulatorStoppedWithReason)Handler).SimulatorStoppedWithReason(Id, reason);
            InCall = false;
        }
    }

    private static SimulationEvents Observe(Simulator sim, Action run) =>
        new EncyIpc.SimulationObserver().Run(new(sim, typeof(Simulator)), new(sim, typeof(Simulator)), run);

    [Fact]
    public void TheCallbackDefersIpcAndKeepsABoundedSampleOfTheRun()
    {
        var sim = new Simulator();
        var result = Observe(sim, () => sim.Play(75, End.cssrFinished));
        Assert.True(sim.Detached);
        Assert.True(result.Finished);
        Assert.True(result.Truncated);
        Assert.Equal(75, result.CollisionCount);
        Assert.Equal(EncyIpc.SimulationObserver.SampleLimit, result.Samples.Count);
        Assert.Equal(FakeEncy.Slot, result.Samples[0].OperationId);
        Assert.Equal(0, result.Samples[0].NodeIndex);
        Assert.Equal("ccbkHolder", result.Samples[0].Body1?.Kind);
        Assert.Equal("Fixture", result.Samples[0].Body2?.Caption);
    }

    [Theory]
    [InlineData(true, End.cssrInterrupted, "stoppedEarly")]
    [InlineData(true, End.cssrError, "stoppedEarly")]
    [InlineData(false, End.cssrFinished, "incomplete")]
    public void AnUnfinishedRunCannotConfirmChecks(bool start, End reason, string status)
    {
        var sim = new Simulator();
        var result = Observe(sim, () => sim.Play(0, reason, start));
        Assert.True(sim.Detached);
        Assert.False(result.Finished);
        Assert.Equal(status, result.Status);
        Assert.Equal(reason.ToString(), result.StopReason);
    }

    [Fact]
    public void NoStopNotificationMeansNoConfirmationOrCount()
    {
        var sim = new Simulator();
        var result = new EncyIpc.SimulationObserver().Run(new(sim, typeof(Simulator)), new(sim, typeof(Simulator)),
            () => ((ICamIpcHandlerSimulatorStarted)sim.Handler!).SimulatorStarted(sim.Id), TimeSpan.Zero);
        Assert.True(sim.Detached);
        Assert.Equal("incomplete", result.Status);
        Assert.Null(result.CollisionCount);
    }

    public sealed class Technology
    {
        public Technology RootOperation => this;
        public bool Cleared { get; private set; }
        public void ResetSimulationStatus() => Cleared = true;
    }

    [Fact]
    public void FreshSimulationClearsTheWholeTreeWhenTheSdkSupportsIt()
    {
        var tech = new Technology();
        Assert.True(EncyIpc.ResetSimulationMarks(new(tech, typeof(Technology))));
        Assert.True(tech.Cleared);
        Assert.False(EncyIpc.ResetSimulationMarks(new(new object(), typeof(object))));
    }

    [Fact]
    public void ARefusedSubscriptionStillRunsButReportsNoCount()
    {
        var sim = new Simulator { Refuse = true };
        bool ran = false;
        var result = Observe(sim, () => ran = true);
        Assert.True(ran);
        Assert.Equal("registrationFailed", result.Status);
        Assert.Null(result.CollisionCount);
    }

    [Fact]
    public void TheHandlerIsDetachedWhenFastSimulationThrows()
    {
        var sim = new Simulator();
        Assert.Throws<IOException>(() => Observe(sim, () => throw new IOException()));
        Assert.True(sim.Detached);
    }

    [Fact]
    public void AnUnavailableTimelineIsDistinctFromZeroMinutes()
    {
        var sim = new Simulator();
        double? Start() => EncyIpc.StartMinutes(new(sim, typeof(Simulator)), new(new Operation(), typeof(Operation)));
        Assert.Equal(0d, Start());
        sim.Minutes = 1.234;
        Assert.Equal(1.234, Start());
        foreach (var invalid in new[] { -1d, double.NaN, double.PositiveInfinity })
        {
            sim.Minutes = invalid;
            Assert.Null(Start());
        }
        sim.Refuse = true;
        sim.Minutes = 0;
        Assert.Null(Start());
    }
}
