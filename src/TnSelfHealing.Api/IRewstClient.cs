namespace TnSelfHealing.Api;

/// <summary>
/// The Rewst webhooks. Failures surface only as <see cref="RewstUnauthorizedException"/> (401),
/// <see cref="RewstRateLimitedException"/> (429), <see cref="RewstRejectedException"/> (any other 4xx:
/// Rewst was reached and refused the call) and <see cref="RewstUnavailableException"/> (timeout,
/// connection failure, 5xx, unparseable body: Rewst could not be used). Cancelling the caller's
/// token throws <see cref="OperationCanceledException"/>.
/// </summary>
public interface IRewstClient
{
    Task<OkResponse> HealthAsync(CancellationToken cancellationToken = default);

    Task<ManifestResponse> GetManifestAsync(ManifestRequest request, CancellationToken cancellationToken = default);

    Task<SessionStartResponse> StartSessionAsync(SessionStartRequest request, CancellationToken cancellationToken = default);

    Task<OkResponse> PostStepAsync(SessionStepRequest request, CancellationToken cancellationToken = default);

    Task<SessionActionResponse> StartActionAsync(SessionActionRequest request, CancellationToken cancellationToken = default);

    Task<SessionActionStatusResponse> GetActionStatusAsync(SessionActionStatusRequest request, CancellationToken cancellationToken = default);

    Task<OkResponse> CloseSessionAsync(SessionCloseRequest request, CancellationToken cancellationToken = default);
}
