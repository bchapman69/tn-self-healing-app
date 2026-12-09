namespace TnSelfHealing.Core;

public interface ILogMeInLauncher
{
    /// <summary>Starts the LogMeIn calling card so a technician can take over.</summary>
    Task LaunchAsync(CancellationToken cancellationToken);
}
