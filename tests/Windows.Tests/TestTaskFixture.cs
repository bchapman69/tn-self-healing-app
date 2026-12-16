using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;

namespace Windows.Tests;

/// <summary>
/// Registers a throwaway SYSTEM task (no trigger, IgnoreNew like the real one) that runs a tiny script, and
/// removes it on dispose. The script appends a line to a log, records that it started and how often it ran,
/// sleeps for the time in sleep.txt and exits with the code in exit.txt, so a test chooses both by writing them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TestTaskFixture : IDisposable
{
    public const string LogLine = "test reset ran";

    private readonly string _directory = Directory.CreateTempSubdirectory("tnsh-task-").FullName;

    public TestTaskFixture(bool register = true)
    {
        Name = "TNSH Test Reset " + Guid.NewGuid().ToString("N");
        LogPath = Path.Combine(_directory, "logs", "network-reset.log");
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        ExitCode = 0;
        SleepSeconds = 0;

        var script = Path.Combine(_directory, "reset.ps1");
        File.WriteAllText(
            script,
            $"""
            Add-Content -LiteralPath '{LogPath}' -Value '{LogLine}' -Encoding ASCII
            Add-Content -LiteralPath '{RunsPath}' -Value 'run' -Encoding ASCII
            Set-Content -LiteralPath '{StartedPath}' -Value 'started' -Encoding ASCII
            Start-Sleep -Seconds ([int](Get-Content -LiteralPath '{SleepPath}' -Raw))
            exit ([int](Get-Content -LiteralPath '{ExitPath}' -Raw))
            """);

        if (register)
        {
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var xmlPath = Path.Combine(_directory, "task.xml");
            File.WriteAllText(
                xmlPath,
                $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <Principals>
                    <Principal id="Author">
                      <UserId>S-1-5-18</UserId>
                      <RunLevel>HighestAvailable</RunLevel>
                    </Principal>
                  </Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>
                    <Enabled>true</Enabled>
                  </Settings>
                  <Actions Context="Author">
                    <Exec>
                      <Command>{SecurityElement.Escape(powershell)}</Command>
                      <Arguments>-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{SecurityElement.Escape(script)}"</Arguments>
                    </Exec>
                  </Actions>
                </Task>
                """,
                System.Text.Encoding.Unicode);
            Schtasks($"/Create /TN \"{Name}\" /XML \"{xmlPath}\" /F");
        }
    }

    public string Name { get; }

    public string LogPath { get; }

    public string RunsPath => Path.Combine(_directory, "runs.txt");

    public string StartedPath => Path.Combine(_directory, "started.txt");

    private string ExitPath => Path.Combine(_directory, "exit.txt");

    private string SleepPath => Path.Combine(_directory, "sleep.txt");

    public int ExitCode
    {
        set => File.WriteAllText(ExitPath, value.ToString());
    }

    public int SleepSeconds
    {
        set => File.WriteAllText(SleepPath, value.ToString());
    }

    /// <summary>How many times the script has started.</summary>
    public int Runs => File.Exists(RunsPath) ? File.ReadAllLines(RunsPath).Length : 0;

    /// <summary>Starts the task the way anything else would, outside the code under test.</summary>
    public void StartExternally() => Schtasks($"/Run /TN \"{Name}\"");

    public void Disable() => Schtasks($"/Change /TN \"{Name}\" /DISABLE");

    public void Dispose()
    {
        // The task may be mid-run; end it before deleting, and ignore a task that was never registered.
        Schtasks($"/End /TN \"{Name}\"", throwOnFailure: false);
        Schtasks($"/Delete /TN \"{Name}\" /F", throwOnFailure: false);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // The script may still hold a file for a moment; a leftover temp folder is harmless.
        }
    }

    // Only the exit code is used, never the text, so the Windows language does not matter.
    private static void Schtasks(string arguments, bool throwOnFailure = true)
    {
        using var process = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (throwOnFailure && process.ExitCode != 0)
        {
            throw new InvalidOperationException($"schtasks {arguments.Split(' ')[0]} failed with exit code {process.ExitCode}.");
        }
    }
}
