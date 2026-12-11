using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TnSelfHealing.Api;

namespace Core.Tests;

/// <summary>A clock the tests move by hand.</summary>
public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>The mock Rewst app hosted in-process, so the real client talks to the real mock code.</summary>
public sealed class TestMock : WebApplicationFactory<Program>
{
    public const string Token = "test-device-token";
    public const string SecondToken = "second-device-token";
    public const string Company = "acme";
    public const string Printer = "Front Office Printer";

    private readonly Dictionary<string, string?> _settings;

    public TestMock(params string[] failingActions)
    {
        _settings = new()
        {
            ["MockRewst:ManifestPath"] = Path.Combine(AppContext.BaseDirectory, "manifest.sample.json"),
            ["MockRewst:Devices:0:Token"] = Token,
            ["MockRewst:Devices:0:Company"] = Company,
            ["MockRewst:Devices:1:Token"] = "disabled-token",
            ["MockRewst:Devices:1:Company"] = Company,
            ["MockRewst:Devices:1:Disabled"] = "true",
            ["MockRewst:Devices:2:Token"] = SecondToken,
            ["MockRewst:Devices:2:Company"] = Company,
            [$"MockRewst:Printers:{Company}:0"] = Printer,
        };
        for (var i = 0; i < failingActions.Length; i++)
        {
            _settings[$"MockRewst:FailingActions:{i}"] = failingActions[i];
        }
    }

    public ManualClock Clock { get; } = new();

    /// <summary>Serves this manifest file instead of the sample. Call before the first request.</summary>
    public TestMock WithManifest(string path)
    {
        _settings["MockRewst:ManifestPath"] = path;
        return this;
    }

    public MockState State => Services.GetRequiredService<MockState>();

    public RewstClient Client(string token = Token) =>
        new(CreateClient(), new Uri("http://localhost"), token, allowInsecureHttp: true);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(Clock));
    }

    public static SessionStartRequest StartRequest(DateTimeOffset? occurredAt = null, string? requestId = null) =>
        new(
            "outlook.restart",
            "Outlook stuck",
            new ContactInfo("Pat Lee", "pat@acme.test", "555-0100"),
            "ACME-PC-1",
            requestId ?? Guid.NewGuid().ToString("N"),
            occurredAt);
}
