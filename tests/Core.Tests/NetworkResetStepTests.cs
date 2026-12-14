using TnSelfHealing.Api;
using TnSelfHealing.Core;

namespace Core.Tests;

/// <summary>A step of kind task through the real engine, with only the SYSTEM task faked.</summary>
public sealed class NetworkResetStepTests
{
    private static PlaybookEntry Network(int timeoutSec = 60) =>
        World.Playbook("network.reset", timeoutSec, offline: true, World.NetworkReset("Resetting the network"));

    private static Task Start(SessionEngine engine, PlaybookEntry playbook, bool reachable) =>
        engine.StartAsync(playbook, "No internet", World.Contact, "ACME-PC-1", reachable);

    [Fact]
    public async Task Online_the_task_runs_and_its_log_lines_become_the_step_note()
    {
        var playbook = Network();
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset { Result = new ScriptResult(0, "Step 1 done\nStep 2 done") };

        var engine = world.Engine(networkReset: reset);
        await world.DriveAsync(Start(engine, playbook, reachable: true));
        await engine.AnswerAsync(fixedIt: true);

        Assert.Equal(1, reset.Runs);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(
            [("Resetting the network", StepStatus.Started), ("Resetting the network", StepStatus.Success)],
            session.Steps.Select(s => (s.Step, s.Status)));
        Assert.Equal("Step 1 done\nStep 2 done", session.Steps[1].Output);
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
    }

    [Fact]
    public async Task Offline_the_task_still_runs_and_the_session_is_queued()
    {
        var playbook = Network();
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset();

        var engine = world.Engine(networkReset: reset);
        await world.DriveAsync(Start(engine, playbook, reachable: false));

        Assert.Equal(1, reset.Runs);
        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);
        Assert.All(engine.Current.Steps, s => Assert.Equal(StepState.Succeeded, s.State));
        Assert.True(engine.Current.TicketPending);
        Assert.Empty(world.Mock.State.Snapshot());

        await engine.AnswerAsync(fixedIt: true);
        world.Network.Down = false;
        var replay = await world.Queue.ReplayAsync(world.Client());

        Assert.Equal(4, replay.Sent);
        Assert.Equal(SessionOutcome.Fixed, Assert.Single(world.Mock.State.Snapshot()).Outcome);
    }

    [Fact]
    public async Task A_failing_task_escalates_with_its_exit_code_and_log()
    {
        var playbook = Network();
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset { Result = new ScriptResult(1, "adapter would not restart") };

        var engine = world.Engine(networkReset: reset);
        await world.DriveAsync(Start(engine, playbook, reachable: true));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal(StepStatus.Failed, session.Steps[1].Status);
        Assert.Contains("the network reset exited with code 1", session.Steps[1].Output);
        Assert.Contains("adapter would not restart", session.Steps[1].Output);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task A_task_that_is_not_installed_fails_the_step_with_that_reason()
    {
        var playbook = Network();
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset { Throws = new NetworkResetException("the network reset task is not installed") };

        var engine = world.Engine(networkReset: reset);
        await world.DriveAsync(Start(engine, playbook, reachable: true));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Contains("the network reset task is not installed", session.Steps[1].Output);
    }

    [Fact]
    public async Task An_unexpected_error_from_the_task_fails_the_step_without_leaking_its_message()
    {
        var playbook = Network();
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset { Throws = new InvalidOperationException("secret detail") };

        var engine = world.Engine(networkReset: reset);
        await world.DriveAsync(Start(engine, playbook, reachable: true));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Contains("the network reset could not be run", session.Steps[1].Output);
        Assert.DoesNotContain("secret detail", session.Steps[1].Output);
    }

    [Fact]
    public async Task The_time_limit_stops_waiting_for_a_task_that_does_not_finish_and_escalates()
    {
        var playbook = Network(timeoutSec: 2);
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset { Hang = true };

        var engine = world.Engine(networkReset: reset);
        await world.DriveAsync(Start(engine, playbook, reachable: true), TimeSpan.FromSeconds(1));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Contains("time limit", session.Steps[1].Output);
        Assert.True(reset.Cancelled);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task Abandoning_stops_waiting_for_the_task_and_closes_the_session_abandoned()
    {
        var playbook = Network();
        using var world = new World([playbook]);
        var reset = new FakeNetworkReset { Hang = true };
        var engine = world.Engine(networkReset: reset);
        var run = Start(engine, playbook, reachable: true);
        await World.WaitForAsync(() => reset.Runs == 1);

        await engine.AbandonAsync();
        await run;

        Assert.True(reset.Cancelled);
        Assert.Equal(SessionOutcome.Abandoned, Assert.Single(world.Mock.State.Snapshot()).Outcome);
        Assert.Equal(0, world.Launcher.Launches);
    }
}
