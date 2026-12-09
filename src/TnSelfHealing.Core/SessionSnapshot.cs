using TnSelfHealing.Api;

namespace TnSelfHealing.Core;

public enum SessionPhase
{
    NotStarted,
    Starting,
    Running,
    AwaitingAnswer,
    Escalating,
    Finished,
}

public enum StepState
{
    Pending,
    Running,
    Succeeded,
    Failed,
}

/// <summary>What happened at the end of a run, for the UI to act on.</summary>
public enum Handoff
{
    None,

    /// <summary>The LogMeIn calling card was launched.</summary>
    LogMeIn,

    /// <summary>The user must phone support: this device isn't set up, or LogMeIn could not be launched.</summary>
    SupportPhone,
}

public sealed record StepProgress(string Say, StepState State);

/// <summary>An immutable view of the run, with plain-language text for the UI.</summary>
/// <param name="TicketId">The ConnectWise ticket number, once Rewst has created it.</param>
/// <param name="TicketPending">The run is offline: the ticket will be created when the PC is back online.</param>
/// <param name="RewstOffline">Rewst is not reachable; the UI shows the support phone number if the PC stays offline.</param>
public sealed record SessionSnapshot(
    SessionPhase Phase,
    IReadOnlyList<StepProgress> Steps,
    string Message,
    long? TicketId,
    bool TicketPending,
    bool RewstOffline,
    SessionOutcome? Outcome,
    Handoff Handoff)
{
    public static SessionSnapshot Initial { get; } = new(
        SessionPhase.NotStarted, [], "", null, false, false, null, Handoff.None);
}
