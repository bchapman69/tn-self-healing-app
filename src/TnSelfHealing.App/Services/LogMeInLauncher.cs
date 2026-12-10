using System.Diagnostics;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.Services;

/// <summary>Starts the LogMeIn calling card. Any failure is thrown so the engine shows the phone number.</summary>
public sealed class LogMeInLauncher(string path) : ILogMeInLauncher
{
    public Task LaunchAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("The LogMeIn calling card is not installed.");
        }

        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })
            ?? throw new InvalidOperationException("The LogMeIn calling card did not start.");
        return Task.CompletedTask;
    }
}
