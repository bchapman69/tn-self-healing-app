using TnSelfHealing.Core;

namespace Core.Tests;

public sealed class ProcessScriptRunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tnsh-runner-").FullName;
    private readonly ProcessScriptRunner _runner = new("/bin/sh", []);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Script(string body, string name = "s.sh")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, body);
        return path;
    }

    [Fact]
    public async Task It_returns_the_exit_code_and_stdout_with_stderr_under_a_marker()
    {
        var result = await _runner.RunAsync(Script("echo out\necho err >&2\nexit 7"), CancellationToken.None);

        Assert.Equal(7, result.ExitCode);
        Assert.Equal("out\n\n--- stderr ---\nerr\n", result.Output);
    }

    [Fact]
    public async Task Output_is_capped_at_4000_characters_and_a_chatty_script_still_finishes()
    {
        var result = await _runner.RunAsync(
            Script("i=0\nwhile [ $i -lt 2000 ]; do echo 0123456789012345678901234567890123456789; i=$((i+1)); done"),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ProcessScriptRunner.MaxOutputLength, result.Output.Length);
    }

    [Fact]
    public async Task A_path_with_spaces_and_shell_characters_is_passed_as_one_argument()
    {
        var evidence = Path.Combine(_dir, "ran");
        var path = Script($"touch '{evidence}'", "a b; touch hacked.sh");

        var result = await _runner.RunAsync(path, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(evidence));
        Assert.False(File.Exists(Path.Combine(_dir, "hacked.sh.x")));
    }

    [Fact]
    public async Task Cancelling_kills_the_whole_process_tree_before_returning()
    {
        var parent = Path.Combine(_dir, "parent.pid");
        var child = Path.Combine(_dir, "child.pid");
        var path = Script($"echo $$ > '{parent}'\nsleep 300 &\necho $! > '{child}'\nwait");
        using var cts = new CancellationTokenSource();
        var run = _runner.RunAsync(path, cts.Token);
        await World.WaitForPidAsync(child);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await World.WaitUntilGoneAsync(parent);
        await World.WaitUntilGoneAsync(child);
    }

    [Fact]
    public async Task A_child_that_keeps_the_output_open_does_not_hold_the_run_past_the_grace_period()
    {
        var runner = new ProcessScriptRunner("/bin/sh", [], readerGrace: TimeSpan.FromMilliseconds(500));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await runner.RunAsync(Script("(sleep 30) &\necho launched\nexit 0"), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("launched\n", result.Output);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Cancelling_while_a_child_holds_the_output_open_returns_promptly()
    {
        var runner = new ProcessScriptRunner("/bin/sh", [], readerGrace: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(Script("(sleep 30) &\necho launched\nexit 0"), cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }
}
