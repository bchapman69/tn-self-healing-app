namespace TnSelfHealing.Core;

/// <summary>Thrown with a message that is safe to show the user and put in the ticket.</summary>
public sealed class NetworkResetException(string message) : Exception(message);

/// <summary>
/// The installed SYSTEM task that resets the network stack. It is fixed: nothing is passed to it,
/// and the app never decides what it runs.
/// </summary>
public interface INetworkResetTask
{
    /// <summary>
    /// Starts the task, or joins a run already under way, and waits for it to finish. The result carries
    /// the task's last result as the exit code and the log lines written meanwhile (at most 4,000 characters).
    /// Cancelling stops the wait and throws <see cref="OperationCanceledException"/>; the task itself keeps running.
    /// </summary>
    /// <exception cref="NetworkResetException">The task is missing, disabled, did not start, or could not be reached.</exception>
    Task<ScriptResult> RunAsync(CancellationToken cancellationToken);
}
