using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace TnSelfHealing.Core;

/// <summary>Runs a script as a child process: no shell, arguments passed as a list.</summary>
/// <param name="readerGrace">
/// How long to keep reading output after the script exits. A child the script left running
/// (a relaunched Outlook) can hold the output pipes open for as long as it lives.
/// </param>
public sealed class ProcessScriptRunner(
    string executable,
    IReadOnlyList<string> leadingArguments,
    TimeSpan? readerGrace = null) : IScriptRunner
{
    public const int MaxOutputLength = 4_000;
    public static readonly TimeSpan DefaultReaderGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The Windows PowerShell 5.1 that ships with Windows, by absolute path so a user-writable
    /// directory earlier on PATH cannot supply the interpreter. Signature checking is the app's job,
    /// so the execution policy is bypassed.
    /// </summary>
    public static ProcessScriptRunner WindowsPowerShell() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
        ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"]);

    public async Task<ScriptResult> RunAsync(string path, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in leadingArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(path);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();
        var stdout = new CappedText();
        var stderr = new CappedText();
        var readers = Task.WhenAll(stdout.ReadAsync(process.StandardOutput), stderr.ReadAsync(process.StandardError));

        using (cancellationToken.Register(static p => KillTree((Process)p!), process))
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);

            // Return what was captured once the grace period ends or the caller cancels, even if a
            // surviving child still holds the pipes. Disposing the process then ends the readers.
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(readers, Task.Delay(readerGrace ?? DefaultReaderGrace, grace.Token)).ConfigureAwait(false);
            await grace.CancelAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var output = stdout.Text;
            var errors = stderr.Text;
            if (errors.Length > 0)
            {
                output += "\n--- stderr ---\n" + errors;
            }

            return new ScriptResult(process.ExitCode, output.Length > MaxOutputLength ? output[..MaxOutputLength] : output);
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already exited.
        }
    }

    /// <summary>Collects up to the cap and keeps draining after it, so a chatty script never blocks on a full pipe.</summary>
    private sealed class CappedText
    {
        private readonly object _lock = new();
        private readonly StringBuilder _text = new();

        public string Text
        {
            get
            {
                lock (_lock)
                {
                    return _text.ToString();
                }
            }
        }

        public async Task ReadAsync(StreamReader reader)
        {
            var buffer = new char[1024];
            try
            {
                int read;
                while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    lock (_lock)
                    {
                        if (_text.Length < MaxOutputLength)
                        {
                            _text.Append(buffer, 0, Math.Min(read, MaxOutputLength - _text.Length));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The process was disposed while a surviving child still held the pipe.
            }
        }
    }
}
