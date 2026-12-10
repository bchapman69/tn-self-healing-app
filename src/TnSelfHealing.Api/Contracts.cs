using System.Text.Json.Serialization;

namespace TnSelfHealing.Api;

// Wire types for the Rewst webhooks in docs/build-spec.md. Every session/* request carries
// OccurredAt, set only when an offline-queued call is replayed. Response fields are JsonRequired:
// System.Text.Json would otherwise fill a missing constructor parameter with a default.

public sealed record OkResponse([property: JsonRequired] bool Ok);

public sealed record ManifestRequest(string ClientVersion);

public sealed record ManifestResponse(
    [property: JsonRequired] int Version,
    [property: JsonRequired] string MinClientVersion,
    [property: JsonRequired] List<PlaybookEntry> Playbooks);

public sealed record PlaybookEntry(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Label,
    [property: JsonRequired] string Category,
    [property: JsonRequired] bool Offline,
    [property: JsonRequired] int TimeoutSec,
    [property: JsonRequired] CwClassification Cw,
    [property: JsonRequired] List<PlaybookStep> Steps);

/// <summary>ConnectWise ticket type, subtype and item for a playbook.</summary>
public sealed record CwClassification(
    [property: JsonRequired] string Type,
    [property: JsonRequired] string SubType,
    [property: JsonRequired] string Item);

/// <summary>
/// One step of a playbook. <see cref="Script"/> is set for <see cref="RunKind.Local"/> steps;
/// <see cref="Action"/> and <see cref="Params"/> for <see cref="RunKind.Rewst"/> steps.
/// </summary>
public sealed record PlaybookStep(
    [property: JsonRequired] string Say,
    [property: JsonRequired] RunKind Run,
    string? Script = null,
    string? Action = null,
    Dictionary<string, string>? Params = null);

public sealed record ContactInfo(string Name, string Email, string Phone);

/// <param name="RequestId">
/// Chosen by the client once per session and reused by every retry or replay of this call. Rewst
/// returns the original session and ticket for a repeated id, so a retry never opens a second ticket.
/// </param>
public sealed record SessionStartRequest(
    string PlaybookId,
    string Description,
    ContactInfo User,
    string Hostname,
    [property: JsonRequired] string RequestId,
    DateTimeOffset? OccurredAt = null);

public sealed record SessionStartResponse([property: JsonRequired] string SessionId, [property: JsonRequired] long TicketId);

public sealed record SessionStepRequest(
    string SessionId,
    string Step,
    StepStatus Status,
    string Output,
    DateTimeOffset? OccurredAt = null);

public sealed record SessionActionRequest(
    string SessionId,
    string Action,
    Dictionary<string, string>? Params = null,
    DateTimeOffset? OccurredAt = null);

public sealed record SessionActionResponse([property: JsonRequired] string RunId);

public sealed record SessionActionStatusRequest(string RunId, DateTimeOffset? OccurredAt = null);

public sealed record SessionActionStatusResponse([property: JsonRequired] ActionState State, string? Output = null);

public sealed record SessionCloseRequest(
    string SessionId,
    SessionOutcome Outcome,
    int DurationSec,
    DateTimeOffset? OccurredAt = null);
