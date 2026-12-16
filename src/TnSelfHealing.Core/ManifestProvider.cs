using System.Text.Json;
using TnSelfHealing.Api;

namespace TnSelfHealing.Core;

public enum ManifestSource
{
    /// <summary>Fetched from Rewst just now.</summary>
    Online,

    /// <summary>Read from the cache file because Rewst was not reachable.</summary>
    Cache,

    /// <summary>No manifest at all: not reachable and nothing cached.</summary>
    None,
}

/// <param name="Playbooks">The playbooks to offer, already validated.</param>
/// <param name="UpdateRequired">The manifest's minClientVersion is above this app; go straight to the handoff.</param>
public sealed record ManifestResult(IReadOnlyList<PlaybookEntry> Playbooks, ManifestSource Source, bool UpdateRequired);

/// <summary>Loads the playbooks to offer: from Rewst when reachable, otherwise from the cache.</summary>
public sealed class ManifestProvider(
    IRewstClient client,
    string cachePath,
    string scriptsDirectory,
    Version appVersion,
    IAppLog? log = null)
{
    private readonly IAppLog _log = log ?? NullAppLog.Instance;

    /// <exception cref="RewstUnauthorizedException">This device is not set up; the caller shows the support phone number.</exception>
    public async Task<ManifestResult> LoadAsync(bool rewstReachable, CancellationToken cancellationToken = default)
    {
        ManifestResponse? manifest = null;
        var source = ManifestSource.None;

        if (rewstReachable)
        {
            try
            {
                manifest = await client.GetManifestAsync(new ManifestRequest(appVersion.ToString()), cancellationToken);
                source = ManifestSource.Online;
                WriteCache(manifest);
            }
            catch (Exception ex) when (ex is RewstUnavailableException or RewstRateLimitedException or RewstRejectedException)
            {
                _log.Info($"Manifest fetch failed ({ex.GetType().Name}); using the cache.");
            }
        }

        if (manifest is null)
        {
            manifest = ReadCache();
            source = manifest is null ? ManifestSource.None : ManifestSource.Cache;
        }

        if (manifest is null)
        {
            return new ManifestResult([], ManifestSource.None, UpdateRequired: false);
        }

        if (Version.TryParse(manifest.MinClientVersion, out var minimum) && minimum > appVersion)
        {
            return new ManifestResult([], source, UpdateRequired: true);
        }

        var offered = manifest.Playbooks
            .Where(p => source == ManifestSource.Online || p.Offline)
            .Where(IsValid)
            .ToList();
        return new ManifestResult(offered, source, UpdateRequired: false);
    }

    private bool IsValid(PlaybookEntry playbook)
    {
        var problem = Problem(playbook);
        if (problem is not null)
        {
            _log.Info($"Dropped playbook '{playbook.Id}': {problem}.");
        }

        return problem is null;
    }

    private string? Problem(PlaybookEntry playbook)
    {
        if (string.IsNullOrWhiteSpace(playbook.Id))
        {
            return "no id";
        }

        if (playbook.Steps.Count == 0)
        {
            return "no steps";
        }

        foreach (var step in playbook.Steps)
        {
            switch (step.Run)
            {
                case RunKind.Local:
                    if (!ScriptNames.IsBareScriptName(step.Script))
                    {
                        return $"step '{step.Say}' has a script that is not a bare .ps1 file name";
                    }

                    if (!File.Exists(Path.Combine(scriptsDirectory, step.Script!)))
                    {
                        return $"script '{step.Script}' is not installed";
                    }

                    break;
                case RunKind.Rewst:
                    if (string.IsNullOrWhiteSpace(step.Action))
                    {
                        return $"step '{step.Say}' has no action";
                    }

                    break;
                case RunKind.Task:
                    // The task is fixed, so a step that names a script, an action or parameters is not one we wrote.
                    if (step.Script is not null || step.Action is not null || step.Params is not null)
                    {
                        return $"step '{step.Say}' is a task step but carries a script, action or params";
                    }

                    break;
                default:
                    return $"step '{step.Say}' uses an unknown run kind";
            }
        }

        return null;
    }

    private ManifestResponse? ReadCache()
    {
        try
        {
            using var stream = File.OpenRead(cachePath);
            var cached = JsonSerializer.Deserialize(stream, RewstJsonContext.Default.ManifestResponse);

            // Same completeness rules as a live response: an edited or damaged cache counts as none.
            if (cached is not null && !ResponseChecks.IsComplete(cached))
            {
                _log.Info("The manifest cache is incomplete and was ignored.");
                return null;
            }

            return cached;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            if (ex is not FileNotFoundException and not DirectoryNotFoundException)
            {
                _log.Info("The manifest cache could not be read and was ignored.");
            }

            return null;
        }
    }

    // Temp file plus rename, so a crash never leaves a half-written cache.
    private void WriteCache(ManifestResponse manifest)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(cachePath));
            if (directory is not null)
            {
                Directory.CreateDirectory(directory);
            }

            var temp = cachePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(manifest, RewstJsonContext.Default.ManifestResponse));
            File.Move(temp, cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Info("The manifest cache could not be written.");
        }
    }
}
