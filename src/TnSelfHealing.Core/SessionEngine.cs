using System.Text;
using TnSelfHealing.Api;

namespace TnSelfHealing.Core;

/// <summary>
/// Drives one self-healing run: ticket, playbook steps, the "did that fix it?" answer and the
/// handoff. The UI only calls it and renders <see cref="Current"/>.
/// </summary>
public sealed class SessionEngine(
    IRewstClient client,
    ISignatureVerifier verifier,
    IScriptRunner runner,
    INetworkResetTask networkReset,
    ILogMeInLauncher launcher,
    OfflineQueue queue,
    TimeProvider time,
    string scriptsDirectory,
    IAppLog? log = null)
{
    public const int MaxRunSeconds = 120;
    public static readonly TimeSpan ActionPollInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan AbandonCloseTimeout = TimeSpan.FromSeconds(3);

    // The server truncates notes at 4,000 characters; stay under it so the end of a summary survives.
    private const int MaxNoteLength = 3_900;

    private readonly IAppLog _log = log ?? NullAppLog.Instance;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _runFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(string Say, bool Ok, string Output)> _tried = [];

    private SessionSnapshot _snapshot = SessionSnapshot.Initial;
    private CancellationTokenSource? _abandon;
    private bool _started;
    private string _sessionId = "";
    private DateTimeOffset _startedAt;
    private bool _queueing;
    private bool _rewstDead;
    private bool _rewstRejected;
    private string _requestId = "";
    private bool _closing;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action<SessionSnapshot>? Changed;

    public SessionSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>
    /// Creates the ticket and runs the playbook until it needs the user's answer or has escalated.
    /// Offline (<paramref name="rewstReachable"/> false) only a playbook marked offline may run.
    /// </summary>
    public async Task StartAsync(
        PlaybookEntry playbook,
        string description,
        ContactInfo contact,
        string hostname,
        bool rewstReachable,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(playbook);
        if (!rewstReachable && !playbook.Offline)
        {
            throw new ArgumentException("Only an offline playbook can run while Rewst is unreachable.", nameof(playbook));
        }

        lock (_gate)
        {
            if (_started)
            {
                throw new InvalidOperationException("A SessionEngine runs one session.");
            }

            _started = true;
            _abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        try
        {
            await RunAsync(playbook, description, contact, hostname, rewstReachable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GiveUp(ex);
        }
        finally
        {
            _runFinished.TrySetResult();
        }
    }

    /// <summary>
    /// The user answered "Did that fix it?". Only the first answer counts; a later one, or one that
    /// arrives while the run is being abandoned, waits for the close already under way and returns.
    /// </summary>
    public async Task AnswerAsync(bool fixedIt)
    {
        if (!TryBeginClose(requireAnswerPhase: true))
        {
            await _closed.Task;
            return;
        }

        try
        {
            if (fixedIt)
            {
                await DeliverAsync(Close(SessionOutcome.Fixed), softCancel: false, CancellationToken.None);
                Finish(SessionOutcome.Fixed, Handoff.None, "Great. Your ticket has been closed.");
            }
            else
            {
                await EscalateAsync("The user said the problem was not fixed.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GiveUp(ex);
        }
        finally
        {
            EndClose();
        }
    }

    /// <summary>The user closed the app mid-run. Nothing keeps running after this returns.</summary>
    public async Task AbandonAsync()
    {
        CancellationTokenSource? abandon;
        lock (_gate)
        {
            if (_snapshot.Phase == SessionPhase.Finished)
            {
                return;
            }

            abandon = _abandon;
        }

        if (abandon is null)
        {
            Finish(null, Handoff.None, "");
            return;
        }

        await abandon.CancelAsync();
        await _runFinished.Task;

        if (!TryBeginClose(requireAnswerPhase: false))
        {
            await _closed.Task;
            return;
        }

        try
        {
            using var closeLimit = new CancellationTokenSource(AbandonCloseTimeout, time);
            await DeliverAsync(Close(SessionOutcome.Abandoned), softCancel: true, closeLimit.Token);
            Finish(SessionOutcome.Abandoned, Handoff.None, "The session was closed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GiveUp(ex);
        }
        finally
        {
            EndClose();
        }
    }

    /// <summary>
    /// Whichever of answer, abandon and the run's own escalation gets here first owns the close;
    /// the others must not close or hand off a second time.
    /// </summary>
    private bool TryBeginClose(bool requireAnswerPhase)
    {
        lock (_gate)
        {
            if (_closing || _snapshot.Phase == SessionPhase.Finished)
            {
                return false;
            }

            if (requireAnswerPhase && _snapshot.Phase != SessionPhase.AwaitingAnswer)
            {
                throw new InvalidOperationException("There is no question to answer.");
            }

            _closing = true;
            return true;
        }
    }

    private void EndClose() => _closed.TrySetResult();

    /// <summary>The backstop: an unexpected failure must not leave a run that still looks live.</summary>
    private void GiveUp(Exception ex)
    {
        _log.Info($"The session ended unexpectedly ({ex.GetType().Name}).");
        if (Current.Phase != SessionPhase.Finished)
        {
            Finish(null, Handoff.SupportPhone, "Something went wrong. Please call support.");
        }
    }

    private async Task RunAsync(PlaybookEntry playbook, string description, ContactInfo contact, string hostname, bool rewstReachable)
    {
        var abandon = _abandon!.Token;
        Update(s => s with
        {
            Phase = SessionPhase.Starting,
            Steps = playbook.Steps.Select(step => new StepProgress(step.Say, StepState.Pending)).ToList(),
            Message = "Opening your ticket…",
            RewstOffline = !rewstReachable,
        });

        _startedAt = time.GetUtcNow();
        _requestId = Guid.NewGuid().ToString("N");
        var start = new SessionStartRequest(playbook.Id, description, contact, hostname, _requestId);

        if (rewstReachable)
        {
            try
            {
                var started = await client.StartSessionAsync(start, abandon);
                _sessionId = started.SessionId;
                Update(s => s with { TicketId = started.TicketId });
            }
            catch (OperationCanceledException)
            {
                Finish(null, Handoff.None, "");
                return;
            }
            catch (RewstUnauthorizedException)
            {
                _log.Info("Rewst rejected this device's token.");
                Finish(null, Handoff.SupportPhone, "This PC isn't set up for self-healing. Please call support.");
                return;
            }
            catch (Exception ex) when (ex is RewstRateLimitedException or RewstRejectedException)
            {
                _log.Info($"Rewst did not open a session ({ex.GetType().Name}); handing off without one.");
                await HandOffAsync(null);
                return;
            }
            catch (RewstUnavailableException)
            {
                rewstReachable = false;
            }
        }

        if (!rewstReachable)
        {
            _queueing = true;
            _sessionId = "local-" + Guid.NewGuid().ToString("N");
            await TryQueueAsync(() => queue.AppendStartAsync(_sessionId, start with { OccurredAt = time.GetUtcNow() }));
            Update(s => s with { TicketPending = true, RewstOffline = true });
        }

        // The clock starts once the ticket exists, so a slow session/start does not eat the playbook's time.
        var limitSeconds = playbook.TimeoutSec > 0 ? Math.Min(playbook.TimeoutSec, MaxRunSeconds) : MaxRunSeconds;
        using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(limitSeconds), time);
        using var runToken = CancellationTokenSource.CreateLinkedTokenSource(abandon, timeLimit.Token);

        string? failure;
        try
        {
            failure = await RunStepsAsync(playbook, timeLimit, limitSeconds, runToken.Token);
        }
        catch (OperationCanceledException) when (abandon.IsCancellationRequested)
        {
            return;
        }

        if (failure is not null)
        {
            if (!TryBeginClose(requireAnswerPhase: false))
            {
                return;
            }

            try
            {
                await EscalateAsync(failure);
            }
            finally
            {
                EndClose();
            }

            return;
        }

        Update(s => s with { Phase = SessionPhase.AwaitingAnswer, Message = "Did that fix it?" });
    }

    private async Task<string?> RunStepsAsync(PlaybookEntry playbook, CancellationTokenSource timeLimit, int limitSeconds, CancellationToken runToken)
    {
        var abandon = _abandon!.Token;
        Update(s => s with { Phase = SessionPhase.Running });

        for (var i = 0; i < playbook.Steps.Count; i++)
        {
            var step = playbook.Steps[i];
            SetStep(i, StepState.Running, step.Say + "…");

            await DeliverAsync(Step(step.Say, StepStatus.Started, ""), softCancel: false, abandon);

            StepResult result;
            try
            {
                result = await ExecuteAsync(step, runToken);
            }
            catch (OperationCanceledException) when (timeLimit.IsCancellationRequested && !abandon.IsCancellationRequested)
            {
                result = StepResult.Fail("", $"the time limit of {limitSeconds} seconds was reached");
            }

            _tried.Add((step.Say, result.Ok, result.Output));
            await DeliverAsync(
                Step(step.Say, result.Ok ? StepStatus.Success : StepStatus.Failed, result.Ok ? result.Output : $"{result.Reason}\n{result.Output}".Trim()),
                softCancel: false,
                abandon);
            SetStep(i, result.Ok ? StepState.Succeeded : StepState.Failed, step.Say);

            if (!result.Ok)
            {
                return $"{step.Say}: {result.Reason}";
            }

            if (_rewstRejected)
            {
                return "Rewst refused a ticket update.";
            }
        }

        return null;
    }

    private async Task<StepResult> ExecuteAsync(PlaybookStep step, CancellationToken cancellationToken)
    {
        switch (step.Run)
        {
            case RunKind.Local:
                return await RunLocalAsync(step, cancellationToken);
            case RunKind.Rewst:
                return await RunRewstActionAsync(step, cancellationToken);
            case RunKind.Task:
                return await RunNetworkResetAsync(cancellationToken);
            default:
                return StepResult.Fail("", "this kind of step is not supported");
        }
    }

    private async Task<StepResult> RunLocalAsync(PlaybookStep step, CancellationToken cancellationToken)
    {
        if (!ScriptNames.IsBareScriptName(step.Script))
        {
            return StepResult.Fail("", "the step has an invalid script name");
        }

        // The verified path is the exact path that runs.
        var path = Path.Combine(scriptsDirectory, step.Script!);

        bool signed;
        try
        {
            signed = verifier.Verify(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Info($"Script '{step.Script}' could not be verified ({ex.GetType().Name}).");
            return StepResult.Fail("", "the script could not be verified");
        }

        if (!signed)
        {
            _log.Info($"Script '{step.Script}' failed its signature check and was not run.");
            return StepResult.Fail("", "script failed its signature check");
        }

        try
        {
            var result = await runner.RunAsync(path, cancellationToken);
            return result.ExitCode == 0
                ? StepResult.Success(result.Output)
                : StepResult.Fail(result.Output, $"the script exited with code {result.ExitCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Info($"Script '{step.Script}' could not be run ({ex.GetType().Name}).");
            return StepResult.Fail("", "the script could not be started");
        }
    }

    // Local, so it runs with Rewst unreachable; that is what the network playbook is for.
    private async Task<StepResult> RunNetworkResetAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await networkReset.RunAsync(cancellationToken);
            return result.ExitCode == 0
                ? StepResult.Success(result.Output)
                : StepResult.Fail(result.Output, $"the network reset exited with code {result.ExitCode}");
        }
        catch (NetworkResetException ex)
        {
            return StepResult.Fail("", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Info($"The network reset task could not be run ({ex.GetType().Name}).");
            return StepResult.Fail("", "the network reset could not be run");
        }
    }

    private async Task<StepResult> RunRewstActionAsync(PlaybookStep step, CancellationToken cancellationToken)
    {
        if (_queueing || _rewstDead)
        {
            return StepResult.Fail("", "Rewst is not reachable");
        }

        try
        {
            var run = await client.StartActionAsync(new SessionActionRequest(_sessionId, step.Action!, step.Params), cancellationToken);
            while (true)
            {
                var status = await client.GetActionStatusAsync(new SessionActionStatusRequest(run.RunId), cancellationToken);
                switch (status.State)
                {
                    case ActionState.Success:
                        return StepResult.Success(status.Output ?? "");
                    case ActionState.Failed:
                        return StepResult.Fail(status.Output ?? "", "the action failed");
                }

                await Task.Delay(ActionPollInterval, time, cancellationToken);
            }
        }
        catch (RewstRejectedException)
        {
            return StepResult.Fail("", "Rewst refused the action");
        }
        catch (RewstUnavailableException)
        {
            _queueing = true;
            return StepResult.Fail("", "Rewst is not reachable");
        }
        catch (Exception ex) when (ex is RewstUnauthorizedException or RewstRateLimitedException)
        {
            _rewstDead = true;
            return StepResult.Fail("", "Rewst is not accepting calls from this device");
        }
    }

    private async Task EscalateAsync(string reason)
    {
        Update(s => s with { Phase = SessionPhase.Escalating, Message = "Handing you over to a technician…" });
        _log.Info($"Escalating: {reason}");

        await DeliverAsync(Step("Escalated to a technician", StepStatus.Failed, Summary(reason)), softCancel: false, CancellationToken.None);
        await DeliverAsync(Close(SessionOutcome.Escalated), softCancel: false, CancellationToken.None);

        if (_queueing && !await RewstBackAsync())
        {
            // LogMeIn needs the same connection Rewst does, so there is nobody to hand off to.
            Finish(SessionOutcome.Escalated, Handoff.SupportPhone, "Your PC looks to be offline. Please call support.");
            return;
        }

        await HandOffAsync(SessionOutcome.Escalated);
    }

    /// <summary>
    /// When calls were queued: checks whether Rewst answers again and, if so, sends the queue so the
    /// ticket exists before LogMeIn's duplicate check looks for it. False means still offline.
    /// </summary>
    private async Task<bool> RewstBackAsync()
    {
        try
        {
            await client.HealthAsync();
        }
        catch (RewstUnavailableException)
        {
            return false;
        }
        catch (Exception ex) when (ex is RewstUnauthorizedException or RewstRateLimitedException)
        {
            // Rewst answered, so the PC is online and LogMeIn can connect, but nothing can be replayed.
            return true;
        }

        try
        {
            var replay = await queue.ReplayAsync(client);
            // Only Unavailable means offline: a refusal or a rate limit came from a Rewst that answered.
            return !replay.Stopped || replay.Unauthorized || replay.RateLimited;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Info($"The offline queue could not be replayed ({ex.GetType().Name}).");
            return true;
        }
    }

    private async Task HandOffAsync(SessionOutcome? outcome)
    {
        var launched = true;
        try
        {
            await launcher.LaunchAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Info($"LogMeIn could not be launched ({ex.GetType().Name}).");
            launched = false;
        }

        Finish(
            outcome,
            launched ? Handoff.LogMeIn : Handoff.SupportPhone,
            launched ? "A technician will take it from here." : "Please call support.");
    }

    private string Summary(string reason)
    {
        var text = new StringBuilder($"Self Healing could not finish: {reason}\nSteps tried:\n");
        foreach (var (say, ok, output) in _tried)
        {
            text.Append("- ").Append(say).Append(": ").AppendLine(ok ? "succeeded" : "failed");
            if (output.Length > 0)
            {
                text.AppendLine(output);
            }
        }

        var summary = text.ToString().TrimEnd();
        return summary.Length > MaxNoteLength ? summary[..MaxNoteLength] : summary;
    }

    private SessionStepRequest Step(string step, StepStatus status, string output) =>
        new(_sessionId, step, status, output);

    private SessionCloseRequest Close(SessionOutcome outcome) =>
        new(_sessionId, outcome, (int)Math.Max(0, (time.GetUtcNow() - _startedAt).TotalSeconds));

    /// <summary>Sends a call to Rewst, or appends it to the offline queue when Rewst cannot take it.</summary>
    private async Task DeliverAsync(object call, bool softCancel, CancellationToken cancellationToken)
    {
        if (_rewstDead)
        {
            return;
        }

        if (!_queueing)
        {
            try
            {
                switch (call)
                {
                    case SessionStepRequest step:
                        await client.PostStepAsync(step, cancellationToken);
                        break;
                    case SessionCloseRequest close:
                        await client.CloseSessionAsync(close, cancellationToken);
                        break;
                }

                return;
            }
            catch (RewstUnavailableException)
            {
                _queueing = true;
                Update(s => s with { RewstOffline = true });
            }
            catch (OperationCanceledException) when (softCancel)
            {
                _queueing = true;
            }
            catch (Exception ex) when (ex is RewstUnauthorizedException or RewstRateLimitedException)
            {
                _rewstDead = true;
                _log.Info("Rewst stopped accepting calls from this device; the ticket will not be updated.");
                return;
            }
            catch (RewstRejectedException)
            {
                _rewstRejected = true;
                _log.Info("Rewst refused a ticket update.");
                return;
            }
        }

        var now = time.GetUtcNow();
        switch (call)
        {
            case SessionStepRequest step:
                await TryQueueAsync(() => queue.AppendStepAsync(step with { OccurredAt = now }));
                break;
            case SessionCloseRequest close:
                await TryQueueAsync(() => queue.AppendCloseAsync(close with { OccurredAt = now }));
                break;
        }
    }

    // A queue that cannot be written (disk full, folder locked) must not stop the run: the user still
    // gets the handoff, the ticket just misses that note.
    private async Task TryQueueAsync(Func<Task> append)
    {
        try
        {
            await append();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Info($"The offline queue could not be written ({ex.GetType().Name}).");
        }
    }

    private void SetStep(int index, StepState state, string message) =>
        Update(s => s with
        {
            Steps = s.Steps.Select((step, i) => i == index ? step with { State = state } : step).ToList(),
            Message = message,
        });

    private void Finish(SessionOutcome? outcome, Handoff handoff, string message) =>
        Update(s => s with { Phase = SessionPhase.Finished, Outcome = outcome, Handoff = handoff, Message = message });

    private void Update(Func<SessionSnapshot, SessionSnapshot> change)
    {
        SessionSnapshot next;
        lock (_gate)
        {
            next = _snapshot = change(_snapshot);
        }

        Changed?.Invoke(next);
    }

    private readonly record struct StepResult(bool Ok, string Output, string Reason)
    {
        public static StepResult Success(string output) => new(true, output, "");

        public static StepResult Fail(string output, string reason) => new(false, output, reason);
    }
}
