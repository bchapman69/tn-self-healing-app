using TnSelfHealing.Api;
using TnSelfHealing.Core;

namespace Core.Tests;

public sealed class SessionEngineTests
{
    private static Task Start(SessionEngine engine, PlaybookEntry playbook, bool reachable = true) =>
        engine.StartAsync(playbook, "Outlook stuck", World.Contact, "ACME-PC-1", reachable);

    [Fact]
    public async Task A_fixed_run_makes_one_ticket_a_note_per_step_and_closes_fixed_without_LogMeIn()
    {
        var playbook = World.Playbook("test.two", 60, false, World.Local("First", "a.ps1"), World.Local("Second", "b.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo first-output");
        world.Script("b.ps1", "echo second-output");
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook));

        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);
        Assert.NotNull(engine.Current.TicketId);
        Assert.All(engine.Current.Steps, s => Assert.Equal(StepState.Succeeded, s.State));

        await engine.AnswerAsync(fixedIt: true);

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(
            [("First", StepStatus.Started), ("First", StepStatus.Success), ("Second", StepStatus.Started), ("Second", StepStatus.Success)],
            session.Steps.Select(s => (s.Step, s.Status)));
        Assert.Contains("first-output", session.Steps[1].Output);
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
        Assert.Equal(0, world.Launcher.Launches);
        Assert.Equal(SessionPhase.Finished, engine.Current.Phase);
        Assert.Equal(SessionOutcome.Fixed, engine.Current.Outcome);
    }

    [Fact]
    public async Task Answering_no_closes_escalated_and_launches_LogMeIn_once()
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook));

        await engine.AnswerAsync(fixedIt: false);

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal("Escalated to a technician", session.Steps[^1].Step);
        Assert.Contains("Only: succeeded", session.Steps[^1].Output);
        Assert.Equal(1, world.Launcher.Launches);
        Assert.Equal(Handoff.LogMeIn, engine.Current.Handoff);
    }

    [Fact]
    public async Task A_non_zero_exit_escalates_and_later_steps_do_not_run()
    {
        var playbook = World.Playbook("test.fail", 60, false, World.Local("Breaks", "a.ps1"), World.Local("Never", "b.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo about-to-fail\nexit 3");
        var later = world.Marker("later-ran");
        world.Script("b.ps1", $"touch '{later}'");
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook));

        Assert.False(File.Exists(later));
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal(StepStatus.Failed, session.Steps[1].Status);
        Assert.Contains("about-to-fail", session.Steps[1].Output);
        Assert.Contains("code 3", session.Steps[1].Output);
        Assert.DoesNotContain(session.Steps, s => s.Step == "Never");
        Assert.Equal(1, world.Launcher.Launches);
        Assert.Equal(StepState.Failed, engine.Current.Steps[0].State);
        Assert.Equal(StepState.Pending, engine.Current.Steps[1].State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unsigned_or_altered_script_never_runs_and_the_session_escalates(bool alteredAfterSigning)
    {
        var playbook = World.Playbook("test.sig", 60, false, World.Local("Guarded", "a.ps1"));
        using var world = new World([playbook]);
        var evidence = world.Marker("script-ran");
        var path = world.Script("a.ps1", $"touch '{evidence}'", signed: alteredAfterSigning);
        if (alteredAfterSigning)
        {
            File.AppendAllText(path, "\necho tampered");
        }

        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook));

        Assert.False(File.Exists(evidence));
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Contains("script failed its signature check", session.Steps[1].Output);
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task The_time_limit_kills_a_hanging_script_and_escalates()
    {
        var playbook = World.Playbook("test.hang", timeoutSec: 2, offline: false, World.Local("Hangs", "hang.ps1"));
        using var world = new World([playbook]);
        var parentPid = world.Marker("parent.pid");
        var childPid = world.Marker("child.pid");
        world.Script("hang.ps1", $"echo $$ > '{parentPid}'\nsleep 300 &\necho $! > '{childPid}'\nwait");
        var engine = world.Engine();

        // The clock only starts moving once the script has recorded its pids, so a loaded machine
        // cannot hit the limit before the script has even started.
        var run = Start(engine, playbook);
        await World.WaitForPidAsync(childPid);
        await world.DriveAsync(run);

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Contains("time limit", session.Steps[1].Output);
        await World.WaitUntilGoneAsync(parentPid);
        await World.WaitUntilGoneAsync(childPid);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task The_run_limit_is_the_smaller_of_timeoutSec_and_120_seconds()
    {
        var playbook = World.Playbook("test.cap", timeoutSec: 500, offline: false, World.Local("Hangs", "hang.ps1"));
        using var world = new World([playbook]);
        world.Script("hang.ps1", "sleep 300");
        var clock = new TimerRecordingClock(world.Time);
        var engine = world.Engine(time: clock);

        await world.DriveAsync(Start(engine, playbook), TimeSpan.FromSeconds(10));

        // The limit is the delay of the timer the engine sets, so this does not depend on how the
        // fake clock happened to be advanced while the run, the kill and the escalation took real time.
        Assert.Contains(TimeSpan.FromSeconds(120), clock.Delays);
        Assert.DoesNotContain(clock.Delays, delay => delay > TimeSpan.FromSeconds(120));
        Assert.Contains("the time limit of 120 seconds was reached", world.Mock.State.Snapshot().Single().Steps[1].Output);
        Assert.Equal(SessionOutcome.Escalated, engine.Current.Outcome);
    }

    [Fact]
    public async Task A_rewst_step_polls_until_the_action_succeeds()
    {
        var playbook = World.Playbook("test.rewst", 120, false, World.RewstAction("Clearing the queue", "printer.queue"));
        using var world = new World([playbook]);
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook), TimeSpan.FromMilliseconds(500));

        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(2, Assert.Single(session.Actions).Polls);
        Assert.Equal(StepStatus.Success, session.Steps[^1].Status);
    }

    [Fact]
    public async Task A_failing_rewst_action_escalates()
    {
        var playbook = World.Playbook("test.rewst", 120, false, World.RewstAction("Clearing the queue", "printer.queue"));
        using var world = new World([playbook], "1.0.0", "printer.queue");
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook), TimeSpan.FromMilliseconds(500));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(StepStatus.Failed, session.Steps[1].Status);
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task A_refused_rewst_action_escalates()
    {
        var playbook = World.Playbook("test.rewst", 120, false, World.RewstAction("Formatting", "disk.format"));
        using var world = new World([playbook]);
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Empty(session.Actions);
        Assert.Contains("refused", session.Steps[1].Output);
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task An_unknown_device_is_told_to_call_support_and_nothing_is_queued_or_launched()
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine(world.Client("not-a-device"));

        await world.DriveAsync(Start(engine, playbook));

        Assert.Equal(Handoff.SupportPhone, engine.Current.Handoff);
        Assert.Equal(SessionPhase.Finished, engine.Current.Phase);
        Assert.False(await world.Queue.HasPendingAsync());
        Assert.Equal(0, world.Launcher.Launches);
        Assert.Empty(world.Mock.State.Snapshot());
    }

    [Fact]
    public async Task A_rate_limited_device_is_handed_to_LogMeIn_without_a_session()
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var client = world.Client();
        for (var i = 0; i < 6; i++)
        {
            await client.StartSessionAsync(TestMock.StartRequest() with { PlaybookId = "test.one" });
        }

        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook));

        Assert.Equal(1, world.Launcher.Launches);
        Assert.Equal(Handoff.LogMeIn, engine.Current.Handoff);
        Assert.Null(engine.Current.Outcome);
        Assert.Equal(6, world.Mock.State.Snapshot().Count);
        Assert.False(await world.Queue.HasPendingAsync());
    }

    [Fact]
    public async Task A_playbook_Rewst_does_not_know_is_handed_to_LogMeIn_without_a_session()
    {
        var known = World.Playbook("test.known", 60, false, World.Local("Only", "a.ps1"));
        var unknown = World.Playbook("test.unknown", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([known]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, unknown));

        Assert.Equal(1, world.Launcher.Launches);
        Assert.Empty(world.Mock.State.Snapshot());
    }

    [Fact]
    public async Task Offline_the_run_has_no_ticket_number_and_is_queued_then_replayed_as_one_ticket()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook, reachable: false));

        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);
        Assert.True(engine.Current.TicketPending);
        Assert.Null(engine.Current.TicketId);
        Assert.True(engine.Current.RewstOffline);
        Assert.Empty(world.Mock.State.Snapshot());

        await engine.AnswerAsync(fixedIt: true);
        Assert.True(await world.Queue.HasPendingAsync());

        world.Network.Down = true;
        var whileDown = await world.Queue.ReplayAsync(world.Client());
        Assert.True(whileDown.Stopped);
        Assert.True(await world.Queue.HasPendingAsync());

        world.Network.Down = false;
        var replay = await world.Queue.ReplayAsync(world.Client());

        Assert.Equal(4, replay.Sent);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.NotNull(session.OccurredAt);
        Assert.All(session.Steps, s => Assert.NotNull(s.OccurredAt));
        Assert.NotNull(session.ClosedOccurredAt);
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
        Assert.False(File.Exists(world.QueuePath));

        var again = await world.Queue.ReplayAsync(world.Client());
        Assert.Equal(0, again.Sent);
        Assert.Single(world.Mock.State.Snapshot());
    }

    [Fact]
    public async Task Only_an_offline_playbook_may_start_while_rewst_is_unreachable()
    {
        var playbook = World.Playbook("test.online", 60, offline: false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        var engine = world.Engine();

        await Assert.ThrowsAsync<ArgumentException>(() => Start(engine, playbook, reachable: false));
    }

    [Fact]
    public async Task Replay_after_a_crash_does_not_create_a_second_ticket()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook, reachable: false));
        await engine.AnswerAsync(fixedIt: true);

        // The process dies on the first queued step, after the start record was accepted and marked.
        await Assert.ThrowsAsync<ProcessDiedException>(() =>
            world.Queue.ReplayAsync(new DiesOnStepClient(world.Client())));
        Assert.Single(world.Mock.State.Snapshot());

        var restarted = new OfflineQueue(world.QueuePath);
        var replay = await restarted.ReplayAsync(world.Client());

        Assert.Equal(3, replay.Sent);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(2, session.Steps.Count);
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
    }

    [Fact]
    public async Task Rewst_going_unavailable_mid_run_keeps_the_local_steps_going_and_queues_the_rest()
    {
        var playbook = World.Playbook("test.mid", 60, false, World.Local("One", "a.ps1"), World.Local("Two", "b.ps1"));
        using var world = new World([playbook]);
        var first = world.Marker("one-ran");
        var second = world.Marker("two-ran");
        world.Script("a.ps1", $"touch '{first}'");
        world.Script("b.ps1", $"touch '{second}'");
        world.Network.DownAfter = request => request.RequestUri!.AbsolutePath == "/session/step";
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook));

        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);
        Assert.True(engine.Current.RewstOffline);
        Assert.NotNull(engine.Current.TicketId);
        Assert.Single(world.Mock.State.Snapshot().Single().Steps);

        await engine.AnswerAsync(fixedIt: true);
        world.Network.Down = false;
        world.Network.DownAfter = null;
        await world.Queue.ReplayAsync(world.Client());

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(["One", "One", "Two", "Two"], session.Steps.Select(s => s.Step));
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
    }

    [Fact]
    public async Task Abandoning_mid_run_kills_the_script_and_closes_the_session_abandoned()
    {
        var playbook = World.Playbook("test.hang", 60, false, World.Local("Hangs", "hang.ps1"));
        using var world = new World([playbook]);
        var pid = world.Marker("hang.pid");
        world.Script("hang.ps1", $"echo $$ > '{pid}'\nexec sleep 300");
        var engine = world.Engine();
        var run = Start(engine, playbook);
        await World.WaitForPidAsync(pid);

        await engine.AbandonAsync();
        await run;

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Abandoned, session.Outcome);
        Assert.Equal(SessionOutcome.Abandoned, engine.Current.Outcome);
        await World.WaitUntilGoneAsync(pid);
        Assert.Equal(0, world.Launcher.Launches);
    }

    [Fact]
    public async Task Abandoning_while_rewst_is_unreachable_queues_the_close()
    {
        var playbook = World.Playbook("test.hang", 60, false, World.Local("Hangs", "hang.ps1"));
        using var world = new World([playbook]);
        var pid = world.Marker("hang.pid");
        world.Script("hang.ps1", $"echo $$ > '{pid}'\nexec sleep 300");
        var engine = world.Engine();
        var run = Start(engine, playbook);
        await World.WaitForPidAsync(pid);
        world.Network.Down = true;

        await engine.AbandonAsync();
        await run;

        Assert.True(await world.Queue.HasPendingAsync());
        world.Network.Down = false;
        await world.Queue.ReplayAsync(world.Client());
        Assert.Equal(SessionOutcome.Abandoned, world.Mock.State.Snapshot().Single().Outcome);
    }

    [Fact]
    public async Task Snapshots_are_published_for_every_change()
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine();
        var phases = new List<SessionPhase>();
        engine.Changed += snapshot => phases.Add(snapshot.Phase);

        await world.DriveAsync(Start(engine, playbook));

        Assert.Equal(SessionPhase.Starting, phases[0]);
        Assert.Equal(SessionPhase.AwaitingAnswer, phases[^1]);
        Assert.Contains(SessionPhase.Running, phases);
    }

    [Fact]
    public async Task A_script_that_leaves_a_child_holding_its_output_does_not_outlast_the_run()
    {
        var playbook = World.Playbook("test.child", timeoutSec: 3, offline: false, World.Local("Reopens", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "(sleep 20) &\necho launched\nexit 0");
        var engine = world.Engine();
        var begun = DateTime.UtcNow;

        // A slow fake clock: the grace period (2 s real) has to fit inside the 3 s limit.
        await world.DriveAsync(Start(engine, playbook), TimeSpan.FromMilliseconds(1));

        // Far below the child's 20 s life, far above the 2 s grace, so machine load cannot trip it.
        Assert.True(DateTime.UtcNow - begun < TimeSpan.FromSeconds(15));
        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);
        Assert.Equal(StepState.Succeeded, engine.Current.Steps[0].State);
        Assert.Contains("launched", world.Mock.State.Snapshot().Single().Steps[1].Output);
    }

    [Fact]
    public async Task An_interpreter_that_cannot_start_fails_the_step_and_escalates()
    {
        var playbook = World.Playbook("test.nointerp", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine(runner: new ProcessScriptRunner("/no/such/interpreter", []));

        await world.DriveAsync(Start(engine, playbook));

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Contains("the script could not be started", session.Steps[1].Output);
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal(SessionPhase.Finished, engine.Current.Phase);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task A_verifier_that_throws_fails_the_step_and_escalates()
    {
        var playbook = World.Playbook("test.badverifier", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        var evidence = world.Marker("ran");
        world.Script("a.ps1", $"touch '{evidence}'");
        var engine = world.Engine(verifier: new ThrowingVerifier());

        await world.DriveAsync(Start(engine, playbook));

        Assert.False(File.Exists(evidence));
        Assert.Contains("could not be verified", world.Mock.State.Snapshot().Single().Steps[1].Output);
        Assert.Equal(SessionPhase.Finished, engine.Current.Phase);
    }

    [Fact]
    public async Task An_unwritable_queue_does_not_stop_an_offline_run_or_leave_it_hanging()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var engine = world.Engine(queue: new OfflineQueue("/proc/no-such-dir/queue.jsonl"));

        await world.DriveAsync(Start(engine, playbook, reachable: false));
        Assert.Equal(SessionPhase.AwaitingAnswer, engine.Current.Phase);

        world.Network.Down = true;
        await engine.AnswerAsync(fixedIt: false);

        Assert.Equal(SessionPhase.Finished, engine.Current.Phase);
        Assert.Equal(Handoff.SupportPhone, engine.Current.Handoff);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Abandoning_right_after_an_answer_does_not_close_or_hand_off_twice(bool fixedIt)
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook));

        var answer = engine.AnswerAsync(fixedIt);
        await engine.AbandonAsync();
        await answer;

        var expected = fixedIt ? SessionOutcome.Fixed : SessionOutcome.Escalated;
        Assert.Equal(expected, engine.Current.Outcome);
        Assert.Equal(expected, world.Mock.State.Snapshot().Single().Outcome);
        Assert.Equal(1, world.Network.Requests.Count(path => path == "/session/close"));
        Assert.Equal(fixedIt ? 0 : 1, world.Launcher.Launches);
    }

    [Fact]
    public async Task Answering_after_an_abandon_has_started_changes_nothing()
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook));

        var abandon = engine.AbandonAsync();
        await engine.AnswerAsync(fixedIt: false);
        await abandon;

        Assert.Equal(SessionOutcome.Abandoned, engine.Current.Outcome);
        Assert.Equal(1, world.Network.Requests.Count(path => path == "/session/close"));
        Assert.Equal(0, world.Launcher.Launches);
    }

    [Fact]
    public async Task A_second_answer_is_a_no_op()
    {
        var playbook = World.Playbook("test.one", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook));

        await Task.WhenAll(engine.AnswerAsync(fixedIt: false), engine.AnswerAsync(fixedIt: false));
        await engine.AnswerAsync(fixedIt: true);

        Assert.Equal(SessionOutcome.Escalated, engine.Current.Outcome);
        Assert.Equal(1, world.Launcher.Launches);
        Assert.Equal(1, world.Network.Requests.Count(path => path == "/session/close"));
    }

    [Fact]
    public async Task Escalating_while_rewst_is_unreachable_shows_the_support_phone_and_does_not_launch_LogMeIn()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook, reachable: false));
        world.Network.Down = true;

        await engine.AnswerAsync(fixedIt: false);

        Assert.Equal(Handoff.SupportPhone, engine.Current.Handoff);
        Assert.Equal(SessionOutcome.Escalated, engine.Current.Outcome);
        Assert.Equal(0, world.Launcher.Launches);
        Assert.True(await world.Queue.HasPendingAsync());
    }

    [Fact]
    public async Task Escalating_after_rewst_is_back_replays_the_queue_before_launching_LogMeIn()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var ticketsWhenLaunched = -1;
        world.Launcher.OnLaunch = () => ticketsWhenLaunched = world.Mock.State.Snapshot().Count;
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook, reachable: false));
        Assert.Empty(world.Mock.State.Snapshot());

        await engine.AnswerAsync(fixedIt: false);

        Assert.Equal(1, ticketsWhenLaunched);
        Assert.Equal(Handoff.LogMeIn, engine.Current.Handoff);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Escalated, session.Outcome);
        Assert.Equal("Escalated to a technician", session.Steps[^1].Step);
        Assert.False(await world.Queue.HasPendingAsync());
    }

    [Fact]
    public async Task Escalating_when_rewst_is_back_but_rate_limits_the_replay_still_launches_LogMeIn()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook, reachable: false));
        var client = world.Client();
        for (var i = 0; i < 6; i++)
        {
            await client.StartSessionAsync(TestMock.StartRequest() with { PlaybookId = "test.net" });
        }

        await engine.AnswerAsync(fixedIt: false);

        Assert.Equal(Handoff.LogMeIn, engine.Current.Handoff);
        Assert.Equal(1, world.Launcher.Launches);
        Assert.True(await world.Queue.HasPendingAsync());
    }

    [Fact]
    public async Task A_start_whose_response_was_lost_and_then_queued_creates_one_ticket()
    {
        var playbook = World.Playbook("test.lost", 60, false, World.Local("Only", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo ok");
        world.Network.LoseNextResponseTo = "/session/start";
        var engine = world.Engine();

        await world.DriveAsync(Start(engine, playbook));
        await engine.AnswerAsync(fixedIt: true);

        // Rewst created the ticket but the app never heard; the run went offline and queued everything.
        Assert.Single(world.Mock.State.Snapshot());
        await world.Queue.ReplayAsync(world.Client());

        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
        Assert.Equal(2, session.Steps.Count);
    }

    [Fact]
    public async Task A_crash_between_rewst_accepting_a_start_and_the_sent_marker_creates_one_ticket()
    {
        var playbook = World.Playbook("test.net", 60, offline: true, World.Local("Reset", "a.ps1"));
        using var world = new World([playbook]);
        world.Script("a.ps1", "echo reset");
        var engine = world.Engine();
        await world.DriveAsync(Start(engine, playbook, reachable: false));
        await engine.AnswerAsync(fixedIt: true);

        await Assert.ThrowsAsync<ProcessDiedException>(() =>
            world.Queue.ReplayAsync(new DiesAfterStartClient(world.Client())));
        Assert.Single(world.Mock.State.Snapshot());

        var restarted = new OfflineQueue(world.QueuePath);
        var replay = await restarted.ReplayAsync(world.Client());

        Assert.Equal(4, replay.Sent);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal(SessionOutcome.Fixed, session.Outcome);
    }

    private sealed class ThrowingVerifier : ISignatureVerifier
    {
        public bool Verify(string path) => throw new InvalidOperationException("certificate store unavailable");
    }

    private sealed class DiesAfterStartClient(IRewstClient inner) : IRewstClient
    {
        public Task<OkResponse> HealthAsync(CancellationToken cancellationToken = default) => inner.HealthAsync(cancellationToken);

        public Task<ManifestResponse> GetManifestAsync(ManifestRequest request, CancellationToken cancellationToken = default) =>
            inner.GetManifestAsync(request, cancellationToken);

        public async Task<SessionStartResponse> StartSessionAsync(SessionStartRequest request, CancellationToken cancellationToken = default)
        {
            await inner.StartSessionAsync(request, cancellationToken);
            throw new ProcessDiedException();
        }

        public Task<OkResponse> PostStepAsync(SessionStepRequest request, CancellationToken cancellationToken = default) =>
            inner.PostStepAsync(request, cancellationToken);

        public Task<SessionActionResponse> StartActionAsync(SessionActionRequest request, CancellationToken cancellationToken = default) =>
            inner.StartActionAsync(request, cancellationToken);

        public Task<SessionActionStatusResponse> GetActionStatusAsync(SessionActionStatusRequest request, CancellationToken cancellationToken = default) =>
            inner.GetActionStatusAsync(request, cancellationToken);

        public Task<OkResponse> CloseSessionAsync(SessionCloseRequest request, CancellationToken cancellationToken = default) =>
            inner.CloseSessionAsync(request, cancellationToken);
    }

    private sealed class ProcessDiedException : Exception;

    private sealed class DiesOnStepClient(IRewstClient inner) : IRewstClient
    {
        public Task<OkResponse> HealthAsync(CancellationToken cancellationToken = default) => inner.HealthAsync(cancellationToken);

        public Task<ManifestResponse> GetManifestAsync(ManifestRequest request, CancellationToken cancellationToken = default) =>
            inner.GetManifestAsync(request, cancellationToken);

        public Task<SessionStartResponse> StartSessionAsync(SessionStartRequest request, CancellationToken cancellationToken = default) =>
            inner.StartSessionAsync(request, cancellationToken);

        public Task<OkResponse> PostStepAsync(SessionStepRequest request, CancellationToken cancellationToken = default) =>
            throw new ProcessDiedException();

        public Task<SessionActionResponse> StartActionAsync(SessionActionRequest request, CancellationToken cancellationToken = default) =>
            inner.StartActionAsync(request, cancellationToken);

        public Task<SessionActionStatusResponse> GetActionStatusAsync(SessionActionStatusRequest request, CancellationToken cancellationToken = default) =>
            inner.GetActionStatusAsync(request, cancellationToken);

        public Task<OkResponse> CloseSessionAsync(SessionCloseRequest request, CancellationToken cancellationToken = default) =>
            inner.CloseSessionAsync(request, cancellationToken);
    }
}
