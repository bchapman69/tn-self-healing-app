namespace TnSelfHealing.Api;

// Messages name the endpoint and status only. The device token must never reach a message.

/// <summary>Rewst rejected the device token (HTTP 401).</summary>
public sealed class RewstUnauthorizedException(string endpoint)
    : Exception($"Rewst rejected the device token on '{endpoint}' (401).")
{
    public string Endpoint { get; } = endpoint;
}

/// <summary>Rewst refused the call because the device is over its rate limit (HTTP 429).</summary>
public sealed class RewstRateLimitedException(string endpoint)
    : Exception($"Rewst rate-limited '{endpoint}' (429).")
{
    public string Endpoint { get; } = endpoint;
}

/// <summary>
/// Rewst was reached and refused the call with a 4xx other than 401 and 429: an action outside
/// the allowlist, an unknown or closed session, an unknown playbook.
/// </summary>
public sealed class RewstRejectedException(string endpoint, int statusCode)
    : Exception($"Rewst rejected '{endpoint}' ({statusCode}).")
{
    public string Endpoint { get; } = endpoint;

    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Rewst could not be used: timeout, connection failure, a 5xx or other unexpected status,
/// or a response body that does not parse.
/// </summary>
public sealed class RewstUnavailableException(string endpoint, string reason)
    : Exception($"Rewst '{endpoint}' unavailable: {reason}.")
{
    public string Endpoint { get; } = endpoint;
}
