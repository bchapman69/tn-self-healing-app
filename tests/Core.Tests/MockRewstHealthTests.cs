using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using TnSelfHealing.Api;

namespace Core.Tests;

public sealed class MockRewstHealthTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Health_returns_ok()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/health", content: null);

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();
        Assert.True(body?.Ok);
    }
}
