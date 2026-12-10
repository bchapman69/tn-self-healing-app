using System.Runtime.Versioning;
using TnSelfHealing.App.Services;

namespace Windows.Tests;

[SupportedOSPlatform("windows")]
public sealed class LogMeInLauncherTests
{
    [Fact]
    public async Task A_path_that_does_not_exist_throws_file_not_found()
    {
        var launcher = new LogMeInLauncher(Path.Combine(Path.GetTempPath(), "tnsh-no-such-card", "card.exe"));

        await Assert.ThrowsAsync<FileNotFoundException>(() => launcher.LaunchAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_path_throws_file_not_found(string path)
    {
        var launcher = new LogMeInLauncher(path);

        await Assert.ThrowsAsync<FileNotFoundException>(() => launcher.LaunchAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_real_executable_starts_without_throwing()
    {
        // hostname.exe prints the computer name and exits at once.
        var launcher = new LogMeInLauncher(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "hostname.exe"));

        await launcher.LaunchAsync(CancellationToken.None);
    }
}
