using TnSelfHealing.Api;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.Services;

/// <summary>What the Rewst-backed flow needs. Absent when the device settings are missing.</summary>
public sealed record RewstServices(
    IRewstClient Client,
    ManifestProvider Manifest,
    OfflineQueue Queue,
    Func<SessionEngine> NewEngine,
    ILogMeInLauncher Launcher);

public sealed class AppDependencies
{
    /// <summary>Null when the PC is not set up (no token or base URL).</summary>
    public RewstServices? Rewst { get; init; }

    public required string SupportPhone { get; init; }

    public required string Hostname { get; init; }

    public required IContactStore Contacts { get; init; }

    public required IContactPrefill Prefill { get; init; }

    public required IUiDispatcher Dispatcher { get; init; }

    public required IAppLog Log { get; init; }
}
