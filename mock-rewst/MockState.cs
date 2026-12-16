using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Primitives;
using TnSelfHealing.Api;

public sealed class MockDevice(string token, string company, bool disabledInConfig)
{
    public string Token { get; } = token;

    public string Company { get; } = company;

    public bool Disabled { get; set; } = disabledInConfig;

    /// <summary>Accepted session starts in the last 24 hours.</summary>
    public List<DateTimeOffset> Starts { get; } = [];

    /// <summary>The session started for each requestId, so a repeated start returns the original.</summary>
    public Dictionary<string, SessionRecord> StartsByRequestId { get; } = [];
}

public sealed class StepRecord
{
    public string Step { get; set; } = "";

    public StepStatus Status { get; set; }

    public string Output { get; set; } = "";

    public DateTimeOffset? OccurredAt { get; set; }
}

public sealed class ActionRecord
{
    public string RunId { get; set; } = "";

    public string Action { get; set; } = "";

    public Dictionary<string, string>? Params { get; set; }

    public DateTimeOffset? OccurredAt { get; set; }

    public int Polls { get; set; }
}

public sealed class SessionRecord
{
    public string SessionId { get; set; } = "";

    public long TicketId { get; set; }

    public string Company { get; set; } = "";

    public string PlaybookId { get; set; } = "";

    public string Description { get; set; } = "";

    public ContactInfo? User { get; set; }

    public string Hostname { get; set; } = "";

    /// <summary>When the mock created the session; a replayed start's <see cref="OccurredAt"/> is earlier.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? OccurredAt { get; set; }

    public List<StepRecord> Steps { get; set; } = [];

    public List<ActionRecord> Actions { get; set; } = [];

    public bool Closed { get; set; }

    public SessionOutcome? Outcome { get; set; }

    public int? DurationSec { get; set; }

    public DateTimeOffset? ClosedOccurredAt { get; set; }
}

/// <summary>Body of the mock-only stand-in for the Rewst LogMeIn workflow's first step.</summary>
public sealed record LogMeInSessionRequest(string Company, string Email);

/// <param name="Attached">True when the session joined an existing Self Healing ticket; false when a new ticket was created.</param>
public sealed record LogMeInSessionResponse(long TicketId, bool Attached);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<SessionRecord>))]
[JsonSerializable(typeof(LogMeInSessionRequest))]
[JsonSerializable(typeof(LogMeInSessionResponse))]
public sealed partial class MockJsonContext : JsonSerializerContext;

/// <summary>In-memory state of the mock. Every access goes through <see cref="Gate"/>.</summary>
public sealed class MockState
{
    public const int MaxSessionsPerHour = 6;
    public const int MaxSessionsPerDay = 20;

    /// <summary>How recent an open Self Healing ticket must be for a LogMeIn session to attach to it.</summary>
    public static readonly TimeSpan LogMeInDuplicateWindow = TimeSpan.FromMinutes(30);

    private readonly IConfiguration _config;
    private long _lastTicketId = 1_000_000;

    public MockState(IConfiguration config, TimeProvider clock)
    {
        _config = config;
        Clock = clock;
        LoadDevices();
        // Reloading config re-enables rate-limited devices, as the spec's review step would.
        ChangeToken.OnChange(config.GetReloadToken, () =>
        {
            lock (Gate)
            {
                LoadDevices();
            }
        });
    }

    public object Gate { get; } = new();

    public TimeProvider Clock { get; }

    public IConfiguration Config => _config;

    public Dictionary<string, MockDevice> Devices { get; private set; } = [];

    public Dictionary<string, SessionRecord> Sessions { get; } = [];

    public long NextTicketId() => ++_lastTicketId;

    /// <summary>The device for a token, or null when the token is unknown or disabled.</summary>
    public MockDevice? Authenticate(string? token)
    {
        lock (Gate)
        {
            return token is not null && Devices.TryGetValue(token, out var device) && !device.Disabled
                ? device
                : null;
        }
    }

    public List<SessionRecord> Snapshot()
    {
        lock (Gate)
        {
            // Round-tripping through JSON gives the caller an independent copy.
            var json = JsonSerializer.Serialize(Sessions.Values.ToList(), MockJsonContext.Default.ListSessionRecord);
            return JsonSerializer.Deserialize(json, MockJsonContext.Default.ListSessionRecord)!;
        }
    }

    public ManifestResponse ReadManifest()
    {
        var path = _config["MockRewst:ManifestPath"]
            ?? throw new InvalidOperationException("MockRewst:ManifestPath is not set.");
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, RewstJsonContext.Default.ManifestResponse)
            ?? throw new InvalidOperationException("The manifest file is empty.");
    }

    public string[] PrintersFor(string company) =>
        _config.GetSection($"MockRewst:Printers:{company}").Get<string[]>() ?? [];

    public bool IsFailingAction(string action) =>
        (_config.GetSection("MockRewst:FailingActions").Get<string[]>() ?? []).Contains(action);

    private void LoadDevices()
    {
        var configured = _config.GetSection("MockRewst:Devices").GetChildren()
            .Select(d => new MockDevice(
                d["Token"] ?? "",
                d["Company"] ?? "",
                bool.TryParse(d["Disabled"], out var disabled) && disabled))
            .Where(d => d.Token.Length > 0);
        Devices = configured.ToDictionary(d => d.Token);
    }
}
