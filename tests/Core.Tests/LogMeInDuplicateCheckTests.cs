using System.Net.Http.Json;
using System.Text.Json;
using TnSelfHealing.Api;

namespace Core.Tests;

public sealed class LogMeInDuplicateCheckTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    [Fact]
    public async Task A_session_inside_the_window_attaches_to_the_open_ticket()
    {
        using var mock = new TestMock();
        var started = await mock.Client().StartSessionAsync(TestMock.StartRequest());
        mock.Clock.Advance(Window - TimeSpan.FromSeconds(1));

        var result = await CheckAsync(mock, TestMock.Company, "pat@acme.test");

        Assert.True(result.Attached);
        Assert.Equal(started.TicketId, result.TicketId);
    }

    [Fact]
    public async Task An_occurredAt_older_than_the_creation_time_still_matches_while_inside_the_window()
    {
        using var mock = new TestMock();
        var started = await mock.Client().StartSessionAsync(TestMock.StartRequest(mock.Clock.GetUtcNow().AddMinutes(-20)));
        mock.Clock.Advance(TimeSpan.FromMinutes(9));

        var result = await CheckAsync(mock, TestMock.Company, "pat@acme.test");

        Assert.True(result.Attached);
        Assert.Equal(started.TicketId, result.TicketId);
    }

    [Fact]
    public async Task A_ticket_older_than_30_minutes_does_not_match_and_a_new_ticket_is_created()
    {
        using var mock = new TestMock();
        var started = await mock.Client().StartSessionAsync(TestMock.StartRequest());
        mock.Clock.Advance(Window + TimeSpan.FromSeconds(1));

        var result = await CheckAsync(mock, TestMock.Company, "pat@acme.test");

        Assert.False(result.Attached);
        Assert.NotEqual(started.TicketId, result.TicketId);
    }

    [Fact]
    public async Task Age_counts_from_occurredAt_even_when_the_ticket_was_created_just_now()
    {
        using var mock = new TestMock();
        var started = await mock.Client().StartSessionAsync(TestMock.StartRequest(mock.Clock.GetUtcNow().AddMinutes(-45)));

        var result = await CheckAsync(mock, TestMock.Company, "pat@acme.test");

        Assert.False(result.Attached);
        Assert.NotEqual(started.TicketId, result.TicketId);
    }

    [Fact]
    public async Task A_ticket_closed_as_fixed_does_not_match()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var started = await client.StartSessionAsync(TestMock.StartRequest());
        await client.CloseSessionAsync(new SessionCloseRequest(started.SessionId, SessionOutcome.Fixed, 5));

        var result = await CheckAsync(mock, TestMock.Company, "pat@acme.test");

        Assert.False(result.Attached);
    }

    [Theory]
    [InlineData(SessionOutcome.Escalated)]
    [InlineData(SessionOutcome.Abandoned)]
    public async Task A_ticket_left_open_by_the_outcome_still_matches(SessionOutcome outcome)
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var started = await client.StartSessionAsync(TestMock.StartRequest());
        await client.CloseSessionAsync(new SessionCloseRequest(started.SessionId, outcome, 5));

        var result = await CheckAsync(mock, TestMock.Company, "pat@acme.test");

        Assert.True(result.Attached);
        Assert.Equal(started.TicketId, result.TicketId);
    }

    [Theory]
    [InlineData(TestMock.Company, "someone.else@acme.test")]
    [InlineData("other-company", "pat@acme.test")]
    public async Task A_different_email_or_company_does_not_match(string company, string email)
    {
        using var mock = new TestMock();
        await mock.Client().StartSessionAsync(TestMock.StartRequest());

        var result = await CheckAsync(mock, company, email);

        Assert.False(result.Attached);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_missing_email_never_matches(string email)
    {
        using var mock = new TestMock();
        var request = TestMock.StartRequest() with { User = new ContactInfo("Pat Lee", email, "555-0100") };
        var started = await mock.Client().StartSessionAsync(request);

        var result = await CheckAsync(mock, TestMock.Company, email);

        Assert.False(result.Attached);
        Assert.NotEqual(started.TicketId, result.TicketId);
    }

    [Fact]
    public async Task The_email_is_compared_ignoring_case()
    {
        using var mock = new TestMock();
        var started = await mock.Client().StartSessionAsync(TestMock.StartRequest());

        var result = await CheckAsync(mock, TestMock.Company, "PAT@Acme.TEST");

        Assert.True(result.Attached);
        Assert.Equal(started.TicketId, result.TicketId);
    }

    [Fact]
    public async Task Replayed_starts_count_toward_the_rate_limit_at_arrival_not_at_occurredAt()
    {
        using var mock = new TestMock();
        var client = mock.Client();
        var longAgo = mock.Clock.GetUtcNow().AddHours(-3);
        for (var i = 0; i < MockState.MaxSessionsPerHour; i++)
        {
            await client.StartSessionAsync(TestMock.StartRequest(longAgo));
        }

        await Assert.ThrowsAsync<RewstRateLimitedException>(() => client.StartSessionAsync(TestMock.StartRequest()));
    }

    private static async Task<LogMeInSessionResponse> CheckAsync(TestMock mock, string company, string email)
    {
        using var http = mock.CreateClient();
        using var response = await http.PostAsJsonAsync("/_mock/logmein-session", new LogMeInSessionRequest(company, email));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<LogMeInSessionResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
    }
}
