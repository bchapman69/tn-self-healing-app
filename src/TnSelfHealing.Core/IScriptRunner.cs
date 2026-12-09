namespace TnSelfHealing.Core;

/// <param name="Output">Standard output (stderr appended under a marker), at most 4,000 characters.</param>
public sealed record ScriptResult(int ExitCode, string Output);

public interface IScriptRunner
{
    /// <summary>
    /// Runs the script at <paramref name="path"/> and waits for the script process to end. Cancelling
    /// kills the whole process tree and waits for the script process, then throws
    /// <see cref="OperationCanceledException"/>; its descendants are gone shortly after, not at that instant.
    /// </summary>
    Task<ScriptResult> RunAsync(string path, CancellationToken cancellationToken);
}
