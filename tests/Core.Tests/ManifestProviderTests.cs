using TnSelfHealing.Api;
using TnSelfHealing.Core;

namespace Core.Tests;

public sealed class ManifestProviderTests
{
    private static World ManifestWorld(string minClientVersion = "1.0.0")
    {
        var world = new World(
            [
                World.Playbook("good.local", 60, false, World.Local("Run", "good.ps1")),
                World.Playbook("good.offline", 60, true, World.Local("Run", "good.ps1")),
                World.Playbook("good.rewst", 60, false, World.RewstAction("Act", "printer.queue")),
                World.Playbook("bad.traversal", 60, true, World.Local("Run", "../evil.ps1")),
                World.Playbook("bad.subdir", 60, true, World.Local("Run", "sub/x.ps1")),
                World.Playbook("bad.backslash", 60, true, World.Local("Run", @"sub\x.ps1")),
                World.Playbook("bad.extension", 60, true, World.Local("Run", "good.sh")),
                World.Playbook("bad.missing", 60, true, World.Local("Run", "absent.ps1")),
                World.Playbook("bad.noscript", 60, true, new PlaybookStep("Run", RunKind.Local)),
                World.Playbook("good.task", 60, true, World.NetworkReset("Reset")),
                World.Playbook("bad.task.script", 60, true, new PlaybookStep("Run", RunKind.Task, "good.ps1")),
                World.Playbook("bad.task.action", 60, true, new PlaybookStep("Run", RunKind.Task, Action: "printer.queue")),
                World.Playbook("bad.task.params", 60, true, new PlaybookStep("Run", RunKind.Task, Params: new Dictionary<string, string> { ["a"] = "b" })),
                World.Playbook("bad.noaction", 60, false, new PlaybookStep("Act", RunKind.Rewst)),
                World.Playbook("bad.nosteps", 60, true),
            ],
            minClientVersion);
        File.WriteAllText(Path.Combine(world.ScriptsDir, "good.ps1"), "exit 0");
        File.WriteAllText(Path.Combine(world.ScriptsDir, "good.sh"), "exit 0");
        return world;
    }

    [Fact]
    public async Task Online_it_offers_only_valid_playbooks_and_caches_the_manifest()
    {
        using var world = ManifestWorld();

        var result = await world.Manifest().LoadAsync(rewstReachable: true);

        Assert.Equal(ManifestSource.Online, result.Source);
        Assert.Equal(["good.local", "good.offline", "good.rewst", "good.task"], result.Playbooks.Select(p => p.Id));
        Assert.True(File.Exists(world.CachePath));
        Assert.False(File.Exists(world.CachePath + ".tmp"));
    }

    [Fact]
    public async Task Offline_it_reads_the_cache_and_offers_only_offline_playbooks()
    {
        using var world = ManifestWorld();
        await world.Manifest().LoadAsync(rewstReachable: true);
        world.Network.Down = true;

        var unreachable = await world.Manifest().LoadAsync(rewstReachable: true);
        var knownOffline = await world.Manifest().LoadAsync(rewstReachable: false);

        Assert.Equal(ManifestSource.Cache, unreachable.Source);
        Assert.Equal(["good.offline", "good.task"], unreachable.Playbooks.Select(p => p.Id));
        Assert.Equal(["good.offline", "good.task"], knownOffline.Playbooks.Select(p => p.Id));
    }

    [Fact]
    public async Task Offline_with_no_cache_offers_nothing()
    {
        using var world = ManifestWorld();
        world.Network.Down = true;

        var result = await world.Manifest().LoadAsync(rewstReachable: true);

        Assert.Equal(ManifestSource.None, result.Source);
        Assert.Empty(result.Playbooks);
        Assert.False(result.UpdateRequired);
    }

    [Fact]
    public async Task A_corrupt_cache_is_ignored()
    {
        using var world = ManifestWorld();
        File.WriteAllText(world.CachePath, "{ not json");

        var result = await world.Manifest().LoadAsync(rewstReachable: false);

        Assert.Equal(ManifestSource.None, result.Source);
    }

    [Theory]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":null}""")]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":[{"id":"a","label":"b","category":"c","offline":true,"timeoutSec":9,"cw":{"type":"t","subType":"s","item":"i"},"steps":[{"run":"local","script":"good.ps1"}]}]}""")]
    [InlineData("""{"version":1,"minClientVersion":"1.0.0","playbooks":[{"id":"a","label":"b","category":"c","offline":true,"timeoutSec":9,"cw":{"type":"t","subType":"s","item":"i"},"steps":null}]}""")]
    public async Task A_cache_that_fails_the_completeness_checks_counts_as_no_cache(string cache)
    {
        using var world = ManifestWorld();
        File.WriteAllText(world.CachePath, cache);

        var result = await world.Manifest().LoadAsync(rewstReachable: false);

        Assert.Equal(ManifestSource.None, result.Source);
        Assert.Empty(result.Playbooks);
    }

    [Fact]
    public async Task A_minClientVersion_above_the_app_means_update_required_and_nothing_offered()
    {
        using var world = ManifestWorld(minClientVersion: "9.0.0");

        var result = await world.Manifest().LoadAsync(rewstReachable: true);

        Assert.True(result.UpdateRequired);
        Assert.Empty(result.Playbooks);
    }

    [Fact]
    public async Task An_unauthorized_device_is_reported_not_hidden_by_the_cache()
    {
        using var world = ManifestWorld();
        await world.Manifest().LoadAsync(rewstReachable: true);

        await Assert.ThrowsAsync<RewstUnauthorizedException>(() =>
            world.Manifest(world.Client("not-a-device")).LoadAsync(rewstReachable: true));
    }
}
