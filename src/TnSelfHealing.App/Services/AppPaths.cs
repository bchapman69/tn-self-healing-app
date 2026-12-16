namespace TnSelfHealing.App.Services;

/// <summary>Per-user files live under %LOCALAPPDATA%; scripts and the network reset log sit in the install folder next to the exe.</summary>
public sealed class AppPaths(string dataDirectory, string scriptsDirectory, string? installDirectory = null)
{
    public string ManifestCache => Path.Combine(dataDirectory, "manifest-cache.json");

    public string OfflineQueue => Path.Combine(dataDirectory, "offline-queue.jsonl");

    public string LastContact => Path.Combine(dataDirectory, "last-contact.json");

    public string Log => Path.Combine(dataDirectory, "self-healing.log");

    public string Scripts => scriptsDirectory;

    /// <summary>Written by the SYSTEM network reset task; users can read it but not change it.</summary>
    public string NetworkResetLog => Path.Combine(installDirectory ?? AppContext.BaseDirectory, "logs", "network-reset.log");

    public static AppPaths Default() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThrottleNet", "SelfHealing"),
        Path.Combine(AppContext.BaseDirectory, "scripts"));
}
