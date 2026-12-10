using TnSelfHealing.Core;

namespace TnSelfHealing.App.Services;

/// <summary>
/// The local log. It records only what the engine passes it (step names, exception types):
/// never tokens, passwords or file contents. Starts afresh once it passes 1 MB.
/// </summary>
public sealed class FileAppLog(string path, TimeProvider time) : IAppLog
{
    private const long MaxBytes = 1_000_000;
    private readonly object _lock = new();

    public void Info(string message)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    File.Delete(path);
                }

                File.AppendAllText(path, $"{time.GetUtcNow():O} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never break a run.
            }
        }
    }
}
