using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.Services;

/// <summary>
/// Starts the installed network reset task through the Task Scheduler COM API and waits for it. It needs only
/// the read and run rights the installer grants Authenticated Users. Results come from numeric state and
/// exit-code properties, never from schtasks text, so the Windows display language does not matter.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScheduledTaskNetworkReset(
    string taskName,
    string logPath,
    TimeSpan? pollInterval = null,
    TimeSpan? startTimeout = null) : INetworkResetTask
{
    public const int MaxOutputLength = 4_000;

    private const int HResultNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);
    private const int HResultAlreadyRunning = unchecked((int)0x8004131F);

    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
    private readonly TimeSpan _startTimeout = startTimeout ?? TimeSpan.FromSeconds(60);

    public async Task<ScriptResult> RunAsync(CancellationToken cancellationToken)
    {
        // Lines already in the log belong to earlier runs.
        var logOffset = LogLength();

        var before = await Task.Run(() => Read(), cancellationToken).ConfigureAwait(false);
        if (before.State == TaskState.Disabled)
        {
            throw new NetworkResetException("the network reset task is disabled");
        }

        var joinedRun = before.State is TaskState.Running or TaskState.Queued;
        if (!joinedRun)
        {
            joinedRun = await Task.Run(StartTask, cancellationToken).ConfigureAwait(false);
        }

        var finished = await WaitForFinishAsync(before.LastRun, joinedRun, cancellationToken).ConfigureAwait(false);
        return new ScriptResult(finished.Result, ReadLog(logOffset));
    }

    /// <summary>Starts the task; true when an instance was already running, so there is nothing new to start.</summary>
    private bool StartTask()
    {
        ITaskService? service = null;
        IRegisteredTask? task = null;
        try
        {
            service = TaskSchedulerNative.Connect();
            task = Open(service);
            task.Run(default, out var running);
            TaskSchedulerNative.ReleasePointer(running);
            return false;
        }
        catch (COMException ex) when (ex.HResult == HResultAlreadyRunning)
        {
            return true;
        }
        catch (COMException ex)
        {
            throw Unreachable(ex);
        }
        finally
        {
            TaskSchedulerNative.Release(task);
            TaskSchedulerNative.Release(service);
        }
    }

    private async Task<Observed> WaitForFinishAsync(double lastRunBefore, bool joinedRun, CancellationToken cancellationToken)
    {
        var waitedForStart = TimeSpan.Zero;
        var sawRunning = joinedRun;
        while (true)
        {
            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            var now = await Task.Run(() => Read(), cancellationToken).ConfigureAwait(false);

            if (now.State is TaskState.Running or TaskState.Queued)
            {
                sawRunning = true;
                continue;
            }

            // A run this call started has finished once it was seen running, or its start time moved. The
            // start time is only to the second, so a run too quick to catch running still shows by moving it.
            if (sawRunning || now.LastRun != lastRunBefore)
            {
                return now;
            }

            if (now.State == TaskState.Disabled)
            {
                throw new NetworkResetException("the network reset task is disabled");
            }

            waitedForStart += _pollInterval;
            if (waitedForStart >= _startTimeout)
            {
                throw new NetworkResetException("the network reset task did not start");
            }
        }
    }

    private Observed Read()
    {
        ITaskService? service = null;
        IRegisteredTask? task = null;
        try
        {
            service = TaskSchedulerNative.Connect();
            task = Open(service);
            task.GetState(out var state);
            task.GetLastRunTime(out var lastRun);
            task.GetLastTaskResult(out var result);
            return new Observed((TaskState)state, lastRun, result);
        }
        catch (COMException ex)
        {
            throw Unreachable(ex);
        }
        finally
        {
            TaskSchedulerNative.Release(task);
            TaskSchedulerNative.Release(service);
        }
    }

    private IRegisteredTask Open(ITaskService service)
    {
        try
        {
            return service.GetFolder("\\").GetTask(taskName);
        }
        catch (COMException ex) when (ex.HResult is HResultNotFound or HResultPathNotFound)
        {
            throw new NetworkResetException("the network reset task is not installed");
        }
    }

    private static NetworkResetException Unreachable(COMException ex) =>
        new($"the network reset task could not be reached (0x{ex.HResult:X8})");

    private long LogLength()
    {
        try
        {
            return new FileInfo(logPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    // The script moves a log over 512 KB aside, so a file shorter than the offset is a new file: read it all.
    private string ReadLog(long offset)
    {
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(stream.Length < offset ? 0 : offset, SeekOrigin.Begin);
            var buffer = new byte[MaxOutputLength];
            var count = 0;
            int read;
            while (count < buffer.Length && (read = stream.Read(buffer, count, buffer.Length - count)) > 0)
            {
                count += read;
            }

            return Encoding.ASCII.GetString(buffer, 0, count).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private readonly record struct Observed(TaskState State, double LastRun, int Result);
}
