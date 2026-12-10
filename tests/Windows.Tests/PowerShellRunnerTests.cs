using System.Diagnostics;
using System.Runtime.Versioning;
using TnSelfHealing.Core;

namespace Windows.Tests;

/// <summary>The production runner against the powershell.exe that ships with Windows.</summary>
[SupportedOSPlatform("windows")]
public sealed class PowerShellRunnerTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _dir = Directory.CreateTempSubdirectory("tnsh runner (1) ").FullName;
    private readonly ProcessScriptRunner _runner = ProcessScriptRunner.WindowsPowerShell();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Script(string body, string name = "s.ps1")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, body);
        return path;
    }

    [Fact]
    public async Task Exit_zero_is_reported_as_zero_with_its_output()
    {
        var result = await _runner.RunAsync(Script("Write-Output 'hello'\nexit 0"), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.Output.Trim());
    }

    [Fact]
    public async Task A_non_zero_exit_code_comes_back_unchanged()
    {
        var result = await _runner.RunAsync(Script("Write-Output 'bad'\nexit 3"), CancellationToken.None);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("bad", result.Output.Trim());
    }

    [Fact]
    public async Task Output_is_capped_at_4000_characters()
    {
        var result = await _runner.RunAsync(Script("Write-Output ('x' * 6000)\nexit 0"), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ProcessScriptRunner.MaxOutputLength, result.Output.Length);
        Assert.All(result.Output.TrimEnd(), c => Assert.Equal('x', c));
    }

    [Fact]
    public async Task Error_output_is_appended_under_the_marker()
    {
        var result = await _runner.RunAsync(
            Script("[Console]::Error.WriteLine('oops')\nWrite-Output 'fine'\nexit 0"),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("fine", result.Output, StringComparison.Ordinal);
        Assert.Contains("--- stderr ---", result.Output, StringComparison.Ordinal);
        Assert.Contains("oops", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_path_with_spaces_runs()
    {
        var path = Script("Write-Output 'spaced'\nexit 0", "a script name.ps1");

        var result = await _runner.RunAsync(path, CancellationToken.None);

        Assert.Contains(' ', path);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("spaced", result.Output.Trim());
    }

    [Fact]
    public async Task Cancelling_kills_the_script_and_the_process_it_started()
    {
        var scriptPid = Path.Combine(_dir, "script.pid");
        var childPid = Path.Combine(_dir, "child.pid");
        var path = Script($$"""
            $PID | Out-File -Encoding ascii -LiteralPath '{{scriptPid}}'
            $child = Start-Process -FilePath powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep 120' -PassThru -WindowStyle Hidden
            $child.Id | Out-File -Encoding ascii -LiteralPath '{{childPid}}'
            Start-Sleep 120
            """);

        using var cancel = new CancellationTokenSource();
        var running = _runner.RunAsync(path, cancel.Token);
        var ids = await WaitForIds(scriptPid, childPid);
        Assert.All(ids, id => Assert.True(IsRunning(id), $"Process {id} should be running before the cancel."));

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        foreach (var id in ids)
        {
            Assert.True(await WaitUntilGone(id), $"Process {id} survived the cancel.");
        }
    }

    private static async Task<int[]> WaitForIds(params string[] files)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            var ids = new List<int>();
            foreach (var file in files)
            {
                // The script may still be writing the file.
                if (File.Exists(file) && TryReadId(file, out var id))
                {
                    ids.Add(id);
                }
            }

            if (ids.Count == files.Length)
            {
                return [.. ids];
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("The script did not report its process ids.");
    }

    private static bool TryReadId(string file, out int id)
    {
        try
        {
            return int.TryParse(File.ReadAllText(file).Trim(), out id);
        }
        catch (IOException)
        {
            id = 0;
            return false;
        }
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitUntilGone(int id)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning(id))
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }
}
