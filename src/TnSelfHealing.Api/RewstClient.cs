using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TnSelfHealing.Api;

public sealed class RewstClient : IRewstClient
{
    public const string DeviceHeader = "X-TNSH-Device";

    public static readonly TimeSpan DefaultHealthTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string _deviceToken;
    private readonly TimeSpan _healthTimeout;
    private readonly TimeSpan _callTimeout;

    /// <param name="baseUri">Must be https unless <paramref name="allowInsecureHttp"/> is true.</param>
    /// <param name="allowInsecureHttp">Accepts an http base URL, for the local mock only.</param>
    public RewstClient(
        HttpClient http,
        Uri baseUri,
        string deviceToken,
        TimeSpan? healthTimeout = null,
        TimeSpan? callTimeout = null,
        bool allowInsecureHttp = false)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceToken);

        if (!baseUri.IsAbsoluteUri || !(baseUri.Scheme == Uri.UriSchemeHttps
            || (allowInsecureHttp && baseUri.Scheme == Uri.UriSchemeHttp)))
        {
            throw new ArgumentException("The Rewst base URL must use https.", nameof(baseUri));
        }

        _http = http;
        // A trailing slash keeps any path segment of the base URL when endpoints are appended.
        _baseUri = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        _deviceToken = deviceToken;
        _healthTimeout = healthTimeout ?? DefaultHealthTimeout;
        _callTimeout = callTimeout ?? DefaultCallTimeout;
    }

    public Task<OkResponse> HealthAsync(CancellationToken cancellationToken = default) =>
        SendAsync("health", content: null, RewstJsonContext.Default.OkResponse, _ => true, _healthTimeout, cancellationToken);

    public Task<ManifestResponse> GetManifestAsync(ManifestRequest request, CancellationToken cancellationToken = default) =>
        SendAsync("manifest", JsonContent.Create(request, RewstJsonContext.Default.ManifestRequest),
            RewstJsonContext.Default.ManifestResponse, ResponseChecks.IsComplete, _callTimeout, cancellationToken);

    public Task<SessionStartResponse> StartSessionAsync(SessionStartRequest request, CancellationToken cancellationToken = default) =>
        SendAsync("session/start", JsonContent.Create(request, RewstJsonContext.Default.SessionStartRequest),
            RewstJsonContext.Default.SessionStartResponse, r => !string.IsNullOrEmpty(r.SessionId), _callTimeout, cancellationToken);

    public Task<OkResponse> PostStepAsync(SessionStepRequest request, CancellationToken cancellationToken = default) =>
        SendAsync("session/step", JsonContent.Create(request, RewstJsonContext.Default.SessionStepRequest),
            RewstJsonContext.Default.OkResponse, _ => true, _callTimeout, cancellationToken);

    public Task<SessionActionResponse> StartActionAsync(SessionActionRequest request, CancellationToken cancellationToken = default) =>
        SendAsync("session/action", JsonContent.Create(request, RewstJsonContext.Default.SessionActionRequest),
            RewstJsonContext.Default.SessionActionResponse, r => !string.IsNullOrEmpty(r.RunId), _callTimeout, cancellationToken);

    public Task<SessionActionStatusResponse> GetActionStatusAsync(SessionActionStatusRequest request, CancellationToken cancellationToken = default) =>
        SendAsync("session/action/status", JsonContent.Create(request, RewstJsonContext.Default.SessionActionStatusRequest),
            RewstJsonContext.Default.SessionActionStatusResponse, _ => true, _callTimeout, cancellationToken);

    public Task<OkResponse> CloseSessionAsync(SessionCloseRequest request, CancellationToken cancellationToken = default) =>
        SendAsync("session/close", JsonContent.Create(request, RewstJsonContext.Default.SessionCloseRequest),
            RewstJsonContext.Default.OkResponse, _ => true, _callTimeout, cancellationToken);

    private async Task<T> SendAsync<T>(
        string endpoint,
        HttpContent? content,
        JsonTypeInfo<T> responseType,
        Func<T, bool> isComplete,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where T : class
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, endpoint)) { Content = content };
        request.Headers.Add(DeviceHeader, _deviceToken);

        try
        {
            using var response = await _http.SendAsync(request, timeoutSource.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new RewstUnauthorizedException(endpoint);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new RewstRateLimitedException(endpoint);
            }

            var status = (int)response.StatusCode;
            if (status is >= 400 and < 500)
            {
                throw new RewstRejectedException(endpoint, status);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new RewstUnavailableException(endpoint, $"status {status}");
            }

            var stream = await response.Content.ReadAsStreamAsync(timeoutSource.Token).ConfigureAwait(false);
            var body = await JsonSerializer.DeserializeAsync(stream, responseType, timeoutSource.Token).ConfigureAwait(false);
            // JsonRequired catches a missing field; an explicit null needs the check here.
            return body is not null && isComplete(body)
                ? body
                : throw new RewstUnavailableException(endpoint, "unparseable response body");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RewstUnavailableException(endpoint, "timed out");
        }
        catch (HttpRequestException)
        {
            throw new RewstUnavailableException(endpoint, "connection failure");
        }
        catch (JsonException)
        {
            throw new RewstUnavailableException(endpoint, "unparseable response body");
        }
    }
}
