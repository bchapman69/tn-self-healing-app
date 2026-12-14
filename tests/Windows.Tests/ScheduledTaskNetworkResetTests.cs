using System.Diagnostics;
using System.Runtime.Versioning;
using TnSelfHealing.App.Services;
using TnSelfHealing.Core;

namespace Windows.Tests;

/// <summary>
/// The real Task Scheduler COM path against a throwaway SYSTEM task. CI runs as admin; the standard-user rights
/// (read and run, no write) are the installer's task ACL and are checked on the VM.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(ScheduledTaskCollection.Name)]
public sealed class ScheduledTaskNetworkResetTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    private static ScheduledTaskNetworkReset Reset(TestTaskFixture task) =>
        new(task.Name, task.LogPath, Poll);

    private static async Task WaitForStartAsync(TestTaskFixture task)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(task.StartedPath))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), "The task never started.");
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task A_successful_run_reports_exit_0_and_only_the_lines_this_run_wrote()
    {
        using var task = new TestTaskFixture();
        File.WriteAllText(task.LogPath, "line from an earlier run\n");

        var result = await Reset(task).RunAsync(CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(TestTaskFixture.LogLine, result.Output);
        Assert.Equal(1, task.Runs);
    }

    [Fact]
    public async Task A_failing_run_reports_the_exit_code_of_the_script()
    {
        using var task = new TestTaskFixture();
        task.ExitCode = 3;

        var result = await Reset(task).RunAsync(CancellationToken.None);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal(TestTaskFixture.LogLine, result.Output);
    }

    [Fact]
    public async Task Two_runs_in_a_row_each_report_their_own_result()
    {
        using var task = new TestTaskFixture();
        var reset = Reset(task);
        task.ExitCode = 2;

        var first = await reset.RunAsync(CancellationToken.None);
        task.ExitCode = 0;
        var second = await reset.RunAsync(CancellationToken.None);

        Assert.Equal(2, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(TestTaskFixture.LogLine, second.Output);
        Assert.Equal(2, task.Runs);
    }

    [Fact]
    public async Task A_task_that_is_not_installed_fails_with_that_message()
    {
        using var task = new TestTaskFixture(register: false);

        var ex = await Assert.ThrowsAsync<NetworkResetException>(() => Reset(task).RunAsync(CancellationToken.None));

        Assert.Equal("the network reset task is not installed", ex.Message);
    }

    [Fact]
    public async Task A_run_already_under_way_is_joined_not_started_again()
    {
        using var task = new TestTaskFixture();
        task.SleepSeconds = 4;
        task.ExitCode = 5;
        task.StartExternally();
        await WaitForStartAsync(task);

        var result = await Reset(task).RunAsync(CancellationToken.None);

        Assert.Equal(5, result.ExitCode);
        Assert.Equal(1, task.Runs);
    }

    [Fact]
    public async Task A_missing_log_still_reports_the_exit_code_with_empty_output()
    {
        using var task = new TestTaskFixture();
        task.ExitCode = 4;
        var reset = new ScheduledTaskNetworkReset(task.Name, Path.Combine(Path.GetTempPath(), "tnsh-no-such-dir", "network-reset.log"), Poll);

        var result = await reset.RunAsync(CancellationToken.None);

        Assert.Equal(4, result.ExitCode);
        Assert.Equal("", result.Output);
    }

    [Fact]
    public async Task Cancelling_stops_the_wait_and_leaves_the_task_running()
    {
        using var task = new TestTaskFixture();
        task.SleepSeconds = 20;
        using var cancel = new CancellationTokenSource();

        var run = Reset(task).RunAsync(cancel.Token);
        await WaitForStartAsync(task);
        var watch = Stopwatch.StartNew();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "Cancelling should not wait for the task.");
        Assert.Equal(1, task.Runs);
    }

    [Fact]
    public async Task A_disabled_task_fails_with_that_message_and_does_not_run()
    {
        using var task = new TestTaskFixture();
        task.Disable();

        var ex = await Assert.ThrowsAsync<NetworkResetException>(() => Reset(task).RunAsync(CancellationToken.None));

        Assert.Equal("the network reset task is disabled", ex.Message);
        Assert.Equal(0, task.Runs);
    }
}

/// <summary>These tests start real scheduled tasks and time them, so they never run alongside each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ScheduledTaskCollection
{
    public const string Name = "ScheduledTask";
}
