#if DEBUG
using TnSelfHealing.App.Services;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.Dev;

// Debug builds only: lets the flow be clicked through on a Linux workstation against the compose mock.
// Every type here is behind #if DEBUG so none of it exists in a Release build (a test checks that).

internal static class DevMode
{
    public static bool IsEnabled => Environment.GetEnvironmentVariable("TNSH_DEV") == "1";

    public static AppDependencies Create(AppPaths paths, IAppLog log)
    {
        var settings = new DeviceSettings(
            Environment.GetEnvironmentVariable("TNSH_DEVICE_TOKEN") ?? "",
            Environment.GetEnvironmentVariable("TNSH_REWST_BASE_URL") ?? "",
            Environment.GetEnvironmentVariable("TNSH_SUPPORT_PHONE") ?? "",
            "");
        return AppComposition.Build(
            settings,
            paths,
            log,
            new DevVerifier(),
            new DevRunner(),
            new DevNetworkReset(log),
            new DevLauncher(log),
            allowInsecureHttp: true,
            new DevPrefill());
    }
}

/// <summary>Approves every script.</summary>
internal sealed class DevVerifier : ISignatureVerifier
{
    public bool Verify(string path) => true;
}

/// <summary>Prints the script name and exits 0, or 1 when the name contains "fail".</summary>
internal sealed class DevRunner : IScriptRunner
{
    public Task<ScriptResult> RunAsync(string path, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(path);
        var exit = name.Contains("fail", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return Task.FromResult(new ScriptResult(exit, $"dev run of {name}"));
    }
}

/// <summary>Logs instead of starting the SYSTEM task, and succeeds.</summary>
internal sealed class DevNetworkReset(IAppLog log) : INetworkResetTask
{
    public Task<ScriptResult> RunAsync(CancellationToken cancellationToken)
    {
        log.Info("Dev mode: the network reset task would run here.");
        return Task.FromResult(new ScriptResult(0, "dev run of the network reset"));
    }
}

/// <summary>Logs instead of launching.</summary>
internal sealed class DevLauncher(IAppLog log) : ILogMeInLauncher
{
    public Task LaunchAsync(CancellationToken cancellationToken)
    {
        log.Info("Dev mode: LogMeIn would launch here.");
        return Task.CompletedTask;
    }
}

internal sealed class DevPrefill : IContactPrefill
{
    public SavedContact Get() => new("Dev User", "dev.user@example.com", "");
}
#endif
