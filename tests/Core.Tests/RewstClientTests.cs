using System.Diagnostics;
using System.Net;
using System.Text.Json;
using TnSelfHealing.Api;

namespace Core.Tests;

public sealed class RewstClientTests
{
    [Fact]
    public async Task Health_returns_ok()
    {
        using var mock = new TestMock();

        var response = await mock.Client().HealthAsync();

        Assert.True(response.Ok);
    }

    [Fact]
    public async Task Manifest_round_trips_the_sample_file()
    {
        using var mock = new TestMock();
        var expected = JsonSerializer.Deserialize(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "manifest.sample.json")),
            RewstJsonContext.Default.ManifestResponse)!;

        var actual = await mock.Client().GetManifestAsync(new ManifestRequest("1.0.0"));

        Assert.Equal(
            JsonSerializer.Serialize(expected, RewstJsonContext.Default.ManifestResponse),
            JsonSerializer.Serialize(actual, RewstJsonContext.Default.ManifestResponse));
        var playbook = Assert.Single(actual.Playbooks, p => p.Id == "outlook.restart");
        Assert.Equal(RunKind.Local, playbook.Steps[0].Run);
        Assert.Equal("outlook-close.ps1", playbook.Steps[0].Script);
        Assert.Equal("Break-Fix", playbook.Cw.Type);
    }

    [Fact]
    public async Task A_session_runs_from_start_to_close()
    {
        using var mock = new TestMock();
        var client = mock.Client();

        var started = await client.StartSessionAsync(TestMock.StartRequest());
        var first = await client.StartSessionAsync(TestMock.StartRequest());
        await client.PostStepAsync(new SessionStepRequest(started.SessionId, "Closing Outlook", StepStatus.Success, "done"));
        var run = await client.StartActionAsync(new SessionActionRequest(started.SessionId, "printer.queue"));
        var pending = await client.GetActionStatusAsync(new SessionActionStatusRequest(run.RunId));
        var finished = await client.GetActionStatusAsync(new SessionActionStatusRequest(run.RunId));
        await client.CloseSessionAsync(new SessionCloseRequest(started.SessionId, SessionOutcome.Fixed, 42));

        Assert.True(first.TicketId > started.TicketId);
        Assert.Equal(ActionState.Pending, pending.State);
        Assert.Equal(ActionState.Success, finished.State);
        var stored = mock.State.Snapshot().Single(s => s.SessionId == started.SessionId);
        Assert.Equal("acme", stored.Company);
        Assert.Equal("outlook.restart", stored.PlaybookId);
        Assert.Equal("Closing Outlook", Assert.Single(stored.Steps).Step);
        Assert.True(stored.Closed);
        Assert.Equal(SessionOutcome.Fixed, stored.Outcome);
        Assert.Equal(42, stored.DurationSec);
    }

    [Fact]
    public async Task A_repeated_requestId_returns_the_original_ticket_and_is_not_rate_limited()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var request = TestMock.StartRequest(requestId: "same-id");

        var first = await client.StartSessionAsync(request);
        for (var i = 0; i < 10; i++)
        {
            var again = await client.StartSessionAsync(request);
            Assert.Equal(first, again);
        }

        Assert.Single(mock.State.Snapshot());
        await client.StartSessionAsync(TestMock.StartRequest());
        Assert.Equal(2, mock.State.Snapshot().Count);
    }

    [Fact]
    public async Task The_same_requestId_from_another_device_opens_a_new_session()
    {
        using var mock = new TestMock();
        var request = TestMock.StartRequest(requestId: "same-id");

        var first = await mock.Client().StartSessionAsync(request);
        var other = await mock.Client(TestMock.SecondToken).StartSessionAsync(request);

        Assert.NotEqual(first.SessionId, other.SessionId);
        Assert.NotEqual(first.TicketId, other.TicketId);
        Assert.Equal(first, await mock.Client().StartSessionAsync(request));
    }

    [Fact]
    public async Task A_session_start_without_a_requestId_is_refused()
    {
        using var mock = new TestMock();
        using var http = mock.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/session/start")
        {
            Content = new StringContent(
                "{\"playbookId\":\"outlook.restart\",\"description\":\"d\",\"user\":{\"name\":\"a\",\"email\":\"b\",\"phone\":\"c\"},\"hostname\":\"h\"}",
                System.Text.Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add(RewstClient.DeviceHeader, TestMock.Token);

        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(mock.State.Snapshot());
    }

    [Fact]
    public async Task Unknown_playbook_is_refused_and_no_session_is_created()
    {
        using var mock = new TestMock();
        var request = TestMock.StartRequest() with { PlaybookId = "no.such" };

        var rejected = await Assert.ThrowsAsync<RewstRejectedException>(() => mock.Client().StartSessionAsync(request));

        Assert.Equal(400, rejected.StatusCode);

        Assert.Empty(mock.State.Snapshot());
    }

    [Fact]
    public async Task Unknown_and_disabled_tokens_get_401_and_nothing_is_stored()
    {
        using var mock = new TestMock();

        foreach (var token in new[] { "not-a-device", "disabled-token" })
        {
            var client = mock.Client(token);
            await Assert.ThrowsAsync<RewstUnauthorizedException>(() => client.HealthAsync());
            await Assert.ThrowsAsync<RewstUnauthorizedException>(() => client.StartSessionAsync(TestMock.StartRequest()));
        }

        Assert.Empty(mock.State.Snapshot());
    }

    [Fact]
    public async Task Seventh_session_in_an_hour_is_rate_limited()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        for (var i = 0; i < 6; i++)
        {
            await client.StartSessionAsync(TestMock.StartRequest());
        }

        await Assert.ThrowsAsync<RewstRateLimitedException>(() => client.StartSessionAsync(TestMock.StartRequest()));
        Assert.Equal(6, mock.State.Snapshot().Count);

        mock.Clock.Advance(TimeSpan.FromMinutes(61));
        await client.StartSessionAsync(TestMock.StartRequest());
    }

    [Fact]
    public async Task Twenty_first_session_in_a_day_disables_the_device()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        for (var batch = 0; batch < 4; batch++)
        {
            for (var i = 0; i < (batch < 3 ? 6 : 2); i++)
            {
                await client.StartSessionAsync(TestMock.StartRequest());
            }

            mock.Clock.Advance(TimeSpan.FromMinutes(61));
        }

        Assert.Equal(20, mock.State.Snapshot().Count);

        await Assert.ThrowsAsync<RewstUnauthorizedException>(() => client.StartSessionAsync(TestMock.StartRequest()));
        await Assert.ThrowsAsync<RewstUnauthorizedException>(() => client.HealthAsync());
        Assert.Equal(20, mock.State.Snapshot().Count);
    }

    [Fact]
    public async Task Actions_outside_the_allowlist_or_the_companys_printers_are_refused()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var session = await client.StartSessionAsync(TestMock.StartRequest());

        await Assert.ThrowsAsync<RewstRejectedException>(() =>
            client.StartActionAsync(new SessionActionRequest(session.SessionId, "disk.format")));
        await Assert.ThrowsAsync<RewstRejectedException>(() =>
            client.StartActionAsync(new SessionActionRequest(session.SessionId, "printer.queue", new() { ["x"] = "y" })));
        await Assert.ThrowsAsync<RewstRejectedException>(() =>
            client.StartActionAsync(new SessionActionRequest(session.SessionId, "printer.readd", new() { ["printer"] = "Someone Else's Printer" })));
        Assert.Empty(mock.State.Snapshot().Single().Actions);

        var run = await client.StartActionAsync(
            new SessionActionRequest(session.SessionId, "printer.readd", new() { ["printer"] = TestMock.Printer }));
        Assert.False(string.IsNullOrEmpty(run.RunId));
    }

    [Fact]
    public async Task A_configured_failing_action_reports_failed()
    {
        using var mock = new TestMock("printer.queue");
        var client = mock.Client();
        var session = await client.StartSessionAsync(TestMock.StartRequest());
        var run = await client.StartActionAsync(new SessionActionRequest(session.SessionId, "printer.queue"));

        var first = await client.GetActionStatusAsync(new SessionActionStatusRequest(run.RunId));
        var second = await client.GetActionStatusAsync(new SessionActionStatusRequest(run.RunId));

        Assert.Equal(ActionState.Pending, first.State);
        Assert.Equal(ActionState.Failed, second.State);
    }

    [Fact]
    public async Task Step_output_is_truncated_at_4000_characters()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var session = await client.StartSessionAsync(TestMock.StartRequest());

        await client.PostStepAsync(new SessionStepRequest(session.SessionId, "s", StepStatus.Success, new string('x', 5_000)));

        Assert.Equal(4_000, mock.State.Snapshot().Single().Steps.Single().Output.Length);
    }

    [Fact]
    public async Task A_closed_session_cannot_be_closed_again_and_an_unknown_one_is_refused()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var session = await client.StartSessionAsync(TestMock.StartRequest());
        await client.CloseSessionAsync(new SessionCloseRequest(session.SessionId, SessionOutcome.Escalated, 5));

        await Assert.ThrowsAsync<RewstRejectedException>(() =>
            client.CloseSessionAsync(new SessionCloseRequest(session.SessionId, SessionOutcome.Fixed, 6)));
        await Assert.ThrowsAsync<RewstRejectedException>(() =>
            client.CloseSessionAsync(new SessionCloseRequest("nope", SessionOutcome.Fixed, 6)));
        Assert.Equal(SessionOutcome.Escalated, mock.State.Snapshot().Single().Outcome);
    }

    [Fact]
    public async Task OccurredAt_is_stored_when_given()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var at = new DateTimeOffset(2026, 12, 8, 9, 30, 0, TimeSpan.Zero);
        var session = await client.StartSessionAsync(TestMock.StartRequest(at));
        await client.PostStepAsync(new SessionStepRequest(session.SessionId, "s", StepStatus.Started, "", at.AddSeconds(5)));
        await client.CloseSessionAsync(new SessionCloseRequest(session.SessionId, SessionOutcome.Abandoned, 9, at.AddSeconds(9)));

        var stored = mock.State.Snapshot().Single();

        Assert.Equal(at, stored.OccurredAt);
        Assert.Equal(at.AddSeconds(5), stored.Steps.Single().OccurredAt);
        Assert.Equal(at.AddSeconds(9), stored.ClosedOccurredAt);
    }

    [Fact]
    public void Json_is_camelCase_lowercase_enums_and_omits_a_null_OccurredAt()
    {
        var withoutTime = JsonSerializer.Serialize(
            new SessionCloseRequest("s1", SessionOutcome.Fixed, 3), RewstJsonContext.Default.SessionCloseRequest);
        var withTime = JsonSerializer.Serialize(
            new SessionCloseRequest("s1", SessionOutcome.Fixed, 3, DateTimeOffset.UnixEpoch), RewstJsonContext.Default.SessionCloseRequest);
        var step = JsonSerializer.Serialize(
            new PlaybookStep("Say", RunKind.Task, "a.ps1"), typeof(PlaybookStep), RewstJsonContext.Default);

        Assert.Equal("""{"sessionId":"s1","outcome":"fixed","durationSec":3}""", withoutTime);
        Assert.Contains("\"occurredAt\":\"1970-01-01T00:00:00+00:00\"", withTime);
        Assert.Equal("""{"say":"Say","run":"task","script":"a.ps1"}""", step);
    }

    [Fact]
    public async Task Health_timeout_surfaces_as_unavailable_within_the_shortened_timeout()
    {
        using var http = new HttpClient(new HangingHandler());
        var client = new RewstClient(http, new Uri("http://localhost"), "tok", healthTimeout: TimeSpan.FromMilliseconds(150), allowInsecureHttp: true);
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<RewstUnavailableException>(() => client.HealthAsync());

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_unavailable()
    {
        using var http = new HttpClient(new HangingHandler());
        var client = new RewstClient(http, new Uri("http://localhost"), "tok", allowInsecureHttp: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.HealthAsync(cts.Token));
    }

    [Fact]
    public async Task The_device_token_never_appears_in_any_exception()
    {
        const string secret = "tok-SECRET-1234567890";
        using var mock = new TestMock();
        var failures = new List<Exception>();

        async Task Collect(Func<Task> call)
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(call);
            failures.Add(ex);
        }

        await Collect(() => mock.Client(secret).HealthAsync());
        await Collect(() => HttpFailure(HttpStatusCode.TooManyRequests, secret));
        await Collect(() => HttpFailure(HttpStatusCode.BadRequest, secret));
        await Collect(() => HttpFailure(HttpStatusCode.InternalServerError, secret));
        await Collect(() => HttpFailure(HttpStatusCode.OK, secret, "<html>not json</html>"));
        await Collect(() => new RewstClient(new HttpClient(new ThrowingHandler()), new Uri("http://localhost"), secret, allowInsecureHttp: true).HealthAsync());
        await Collect(() => new RewstClient(new HttpClient(new HangingHandler()), new Uri("http://localhost"), secret,
            healthTimeout: TimeSpan.FromMilliseconds(50), allowInsecureHttp: true).HealthAsync());

        Assert.Equal(
            [typeof(RewstUnauthorizedException), typeof(RewstRateLimitedException), typeof(RewstRejectedException),
             typeof(RewstUnavailableException), typeof(RewstUnavailableException), typeof(RewstUnavailableException),
             typeof(RewstUnavailableException)],
            failures.Select(f => f.GetType()));
        Assert.All(failures, ex =>
        {
            Assert.DoesNotContain(secret, ex.Message);
            Assert.DoesNotContain(secret, ex.ToString());
        });
    }

    [Theory]
    [InlineData("http://rewst.example.com")]
    [InlineData("http://localhost:8089")]
    [InlineData("http://127.0.0.1:8089")]
    [InlineData("ftp://localhost")]
    public void Plain_http_and_other_schemes_are_rejected_by_default(string url)
    {
        using var http = new HttpClient();

        Assert.Throws<ArgumentException>(() => new RewstClient(http, new Uri(url), "tok"));
    }

    [Theory]
    [InlineData("https://rewst.example.com/webhooks", false)]
    [InlineData("http://localhost:8089", true)]
    [InlineData("http://mock-rewst:8080", true)]
    public void A_base_url_is_accepted_when_https_or_when_http_is_explicitly_allowed(string url, bool allowInsecureHttp)
    {
        using var http = new HttpClient();

        _ = new RewstClient(http, new Uri(url), "tok", allowInsecureHttp: allowInsecureHttp);
    }

    [Fact]
    public void Allowing_http_does_not_allow_other_schemes()
    {
        using var http = new HttpClient();

        Assert.Throws<ArgumentException>(() => new RewstClient(http, new Uri("ftp://localhost"), "tok", allowInsecureHttp: true));
    }

    [Fact]
    public async Task A_500_is_unavailable_not_rejected()
    {
        var ex = await Assert.ThrowsAsync<RewstUnavailableException>(() => HttpFailure(HttpStatusCode.InternalServerError, "tok"));

        Assert.Contains("500", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Other_4xx_statuses_are_rejected_with_the_status_code(HttpStatusCode status)
    {
        var ex = await Assert.ThrowsAsync<RewstRejectedException>(() => HttpFailure(status, "tok"));

        Assert.Equal((int)status, ex.StatusCode);
        Assert.Equal("health", ex.Endpoint);
    }

    [Fact]
    public async Task A_200_without_the_required_fields_is_unparseable()
    {
        var start = FixedClient(HttpStatusCode.OK, "{}");
        var manifest = FixedClient(HttpStatusCode.OK, "{}");

        var startEx = await Assert.ThrowsAsync<RewstUnavailableException>(() => start.StartSessionAsync(TestMock.StartRequest()));
        var manifestEx = await Assert.ThrowsAsync<RewstUnavailableException>(() => manifest.GetManifestAsync(new ManifestRequest("1.0.0")));

        Assert.Contains("unparseable response body", startEx.Message);
        Assert.Contains("unparseable response body", manifestEx.Message);
    }

    [Theory]
    [InlineData("""{"sessionId":null,"ticketId":5}""")]
    [InlineData("""{"sessionId":"","ticketId":5}""")]
    [InlineData("""{"ticketId":5}""")]
    public async Task A_session_start_response_without_a_usable_sessionId_is_unparseable(string body)
    {
        var client = FixedClient(HttpStatusCode.OK, body);

        var ex = await Assert.ThrowsAsync<RewstUnavailableException>(() => client.StartSessionAsync(TestMock.StartRequest()));

        Assert.Contains("unparseable response body", ex.Message);
    }

    [Theory]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":null}""")]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":[null]}""")]
    [InlineData("""{"version":1,"minClientVersion":null,"playbooks":[]}""")]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":[{"id":"a","label":"b","category":"c","offline":false,"timeoutSec":9,"cw":{"type":"t","subType":"s","item":"i"}}]}""")]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":[{"id":"a","label":"b","category":"c","offline":false,"timeoutSec":9,"cw":{"type":"t","subType":"s","item":"i"},"steps":null}]}""")]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":[{"id":"a","label":"b","category":"c","offline":false,"timeoutSec":9,"cw":null,"steps":[]}]}""")]
    public async Task An_incomplete_manifest_is_unparseable(string body)
    {
        var client = FixedClient(HttpStatusCode.OK, body);

        var ex = await Assert.ThrowsAsync<RewstUnavailableException>(() => client.GetManifestAsync(new ManifestRequest("1.0.0")));

        Assert.Contains("unparseable response body", ex.Message);
    }

    private static RewstClient FixedClient(HttpStatusCode status, string body, string token = "tok") =>
        new(new HttpClient(new FixedHandler(status, body)), new Uri("http://localhost"), token, allowInsecureHttp: true);

    private static Task HttpFailure(HttpStatusCode status, string token, string body = "") =>
        FixedClient(status, body, token).HealthAsync();

    // Stand-ins for the network only; the code under test is the real client.
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    private sealed class FixedHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
