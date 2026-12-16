using System.Security;
using TnSelfHealing.Api;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.Services;

/// <summary>Wires the real services together from the device settings.</summary>
public static class AppComposition
{
    /// <summary>The scheduled task the installer registers; installer/Install-TnSelfHealing.ps1 uses the same name.</summary>
    public const string NetworkResetTaskName = "TN Self Healing Network Reset";

    public static AppDependencies Create()
    {
        var paths = AppPaths.Default();
        var log = new FileAppLog(paths.Log, TimeProvider.System);

#if DEBUG
        if (Dev.DevMode.IsEnabled)
        {
            return Dev.DevMode.Create(paths, log);
        }
#endif

        return Create(paths, log, ReadRegistrySettings);
    }

    /// <summary>The real wiring, with the settings source passed in so a failing read can be exercised.</summary>
    public static AppDependencies Create(AppPaths paths, IAppLog log, Func<DeviceSettings?> readSettings)
    {
        DeviceSettings? settings = null;
        try
        {
            settings = readSettings();
            ISignatureVerifier verifier = OperatingSystem.IsWindows()
                ? new AuthenticodeSignatureVerifier(PinnedThumbprints.Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                : new RefusingVerifier();
            IScriptRunner runner = ProcessScriptRunner.WindowsPowerShell();
            INetworkResetTask networkReset = OperatingSystem.IsWindows()
                ? new ScheduledTaskNetworkReset(NetworkResetTaskName, paths.NetworkResetLog)
                : new RefusingNetworkReset();

            return Build(
                settings,
                paths,
                log,
                verifier,
                runner,
                networkReset,
                settings is null ? new RefusingLauncher() : new LogMeInLauncher(settings.LogMeInPath),
                allowInsecureHttp: false,
                new WindowsContactPrefill());
        }
        catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException)
        {
            // An installer ACL mistake must lead to the not-set-up screen, not a crash before the window exists.
            log.Info($"The device settings could not be read ({ex.GetType().Name}); treating the PC as not set up.");
            return Build(
                new DeviceSettings("", "", settings?.SupportPhone ?? "", ""),
                paths,
                log,
                new RefusingVerifier(),
                new RefusingRunner(),
                new RefusingNetworkReset(),
                new RefusingLauncher(),
                allowInsecureHttp: false,
                new WindowsContactPrefill());
        }
    }

    private static DeviceSettings? ReadRegistrySettings() =>
        OperatingSystem.IsWindows() ? DeviceSettings.ReadFromRegistry() : null;

    /// <summary>Shared by the real and the dev composition; <paramref name="settings"/> null or incomplete means not set up.</summary>
    public static AppDependencies Build(
        DeviceSettings? settings,
        AppPaths paths,
        IAppLog log,
        ISignatureVerifier verifier,
        IScriptRunner runner,
        INetworkResetTask networkReset,
        ILogMeInLauncher launcher,
        bool allowInsecureHttp,
        IContactPrefill prefill)
    {
        RewstServices? rewst = null;
        if (settings is { IsSetUp: true })
        {
            try
            {
                var client = new RewstClient(
                    new HttpClient(),
                    new Uri(settings.RewstBaseUrl),
                    settings.DeviceToken,
                    allowInsecureHttp: allowInsecureHttp);
                var queue = new OfflineQueue(paths.OfflineQueue, log);
                var version = typeof(AppComposition).Assembly.GetName().Version ?? new Version(1, 0, 0);
                rewst = new RewstServices(
                    client,
                    new ManifestProvider(client, paths.ManifestCache, paths.Scripts, new Version(version.Major, version.Minor, Math.Max(version.Build, 0)), log),
                    queue,
                    () => new SessionEngine(client, verifier, runner, networkReset, launcher, queue, TimeProvider.System, paths.Scripts, log),
                    launcher);
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException)
            {
                log.Info("The device settings are not usable; treating the PC as not set up.");
            }
        }

        return new AppDependencies
        {
            Rewst = rewst,
            SupportPhone = settings?.SupportPhone ?? "",
            Hostname = Environment.MachineName,
            Contacts = new FileContactStore(paths.LastContact),
            Prefill = prefill,
            Dispatcher = new AvaloniaUiDispatcher(),
            Log = log,
        };
    }

    /// <summary>Used off Windows, where there is no certificate store to check: nothing is ever trusted.</summary>
    private sealed class RefusingVerifier : ISignatureVerifier
    {
        public bool Verify(string path) => false;
    }

    private sealed class RefusingLauncher : ILogMeInLauncher
    {
        public Task LaunchAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The LogMeIn calling card is not configured.");
    }

    private sealed class RefusingRunner : IScriptRunner
    {
        public Task<ScriptResult> RunAsync(string path, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Scripts cannot run on a PC that is not set up.");
    }

    private sealed class RefusingNetworkReset : INetworkResetTask
    {
        public Task<ScriptResult> RunAsync(CancellationToken cancellationToken) =>
            throw new NetworkResetException("the network reset task is not available on this PC");
    }
}
