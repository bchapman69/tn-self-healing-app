namespace TnSelfHealing.App.Services;

/// <summary>Per-user files live under %LOCALAPPDATA%; scripts sit next to the exe in the install folder.</summary>
public sealed class AppPaths(string dataDirectory, string scriptsDirectory)
{
    public string ManifestCache => Path.Combine(dataDirectory, "manifest-cache.json");

    public string OfflineQueue => Path.Combine(dataDirectory, "offline-queue.jsonl");

    public string LastContact => Path.Combine(dataDirectory, "last-contact.json");

    public string Log => Path.Combine(dataDirectory, "self-healing.log");

    public string Scripts => scriptsDirectory;

    public static AppPaths Default() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThrottleNet", "SelfHealing"),
        Path.Combine(AppContext.BaseDirectory, "scripts"));
}
