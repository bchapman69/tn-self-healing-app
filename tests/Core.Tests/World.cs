using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using TnSelfHealing.Api;
using TnSelfHealing.Core;

namespace Core.Tests;

/// <summary>Stands in for the network only: can drop every call, or drop them after a given one.</summary>
public sealed class FlakyHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public bool Down { get; set; }

    /// <summary>Path of every request that reached the mock, in order.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Rewst handles the next call to this path, but the response never reaches the client.</summary>
    public string? LoseNextResponseTo { get; set; }

    /// <summary>When set, the network goes down right after the first request this returns true for.</summary>
    public Func<HttpRequestMessage, bool>? DownAfter { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
        {
            throw new HttpRequestException("network down");
        }

        var response = await base.SendAsync(request, cancellationToken);
        Requests.Add(request.RequestUri!.AbsolutePath);
        if (request.RequestUri.AbsolutePath == LoseNextResponseTo)
        {
            LoseNextResponseTo = null;
            throw new HttpRequestException("response lost");
        }

        if (DownAfter?.Invoke(request) == true)
        {
            Down = true;
        }

        return response;
    }
}

/// <summary>A clock that forwards to another and remembers the delay of every timer created on it.</summary>
public sealed class TimerRecordingClock(TimeProvider inner) : TimeProvider
{
    private readonly List<TimeSpan> _delays = [];

    public IReadOnlyList<TimeSpan> Delays
    {
        get
        {
            lock (_delays)
            {
                return [.. _delays];
            }
        }
    }

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_delays)
        {
            _delays.Add(dueTime);
        }

        return inner.CreateTimer(callback, state, dueTime, period);
    }
}

/// <summary>The signature check is the boundary a test may replace: approves files by content hash.</summary>
public sealed class HashVerifier : ISignatureVerifier
{
    private readonly HashSet<string> _approved = [];

    public void Approve(string path) => _approved.Add(Hash(path));

    public bool Verify(string path) => File.Exists(path) && _approved.Contains(Hash(path));

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

public sealed class RecordingLauncher : ILogMeInLauncher
{
    public int Launches { get; private set; }

    /// <summary>Runs at the moment LogMeIn is launched, so a test can look at what Rewst knows by then.</summary>
    public Action? OnLaunch { get; set; }

    public Task LaunchAsync(CancellationToken cancellationToken)
    {
        Launches++;
        OnLaunch?.Invoke();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Stands in for the SYSTEM task, the one boundary a step of kind task crosses. It answers with a set
/// result or exception, or hangs until cancelled the way a task that never finishes would.
/// </summary>
public sealed class FakeNetworkReset : INetworkResetTask
{
    public ScriptResult Result { get; set; } = new(0, "reset ok");

    public Exception? Throws { get; set; }

    public bool Hang { get; set; }

    public int Runs { get; private set; }

    public bool Cancelled { get; private set; }

    public async Task<ScriptResult> RunAsync(CancellationToken cancellationToken)
    {
        Runs++;
        if (Hang)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }

        return Throws is null ? Result : throw Throws;
    }
}

/// <summary>Everything an engine test needs: the mock, a client over it, scripts, queue, clock.</summary>
public sealed class World : IDisposable
{
    public static readonly Version AppVersion = new(1, 0, 0);

    private readonly string _root = Directory.CreateTempSubdirectory("tnsh-test-").FullName;

    public World(IEnumerable<PlaybookEntry> playbooks, string minClientVersion = "1.0.0", params string[] failingActions)
    {
        ScriptsDir = Directory.CreateDirectory(Path.Combine(_root, "scripts")).FullName;
        var manifestPath = Path.Combine(_root, "mock-manifest.json");
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(new ManifestResponse(1, minClientVersion, playbooks.ToList()), RewstJsonContext.Default.ManifestResponse));

        Mock = new TestMock(failingActions).WithManifest(manifestPath);
        Network = new FlakyHandler(Mock.Server.CreateHandler());
        Queue = new OfflineQueue(QueuePath);
    }

    public string ScriptsDir { get; }

    public string QueuePath => Path.Combine(_root, "queue.jsonl");

    public string CachePath => Path.Combine(_root, "manifest-cache.json");

    public TestMock Mock { get; }

    public FlakyHandler Network { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));

    public HashVerifier Verifier { get; } = new();

    public RecordingLauncher Launcher { get; } = new();

    public OfflineQueue Queue { get; }

    public RewstClient Client(string token = TestMock.Token) =>
        new(new HttpClient(Network), new Uri("http://localhost"), token, allowInsecureHttp: true);

    public SessionEngine Engine(
        IRewstClient? client = null,
        IScriptRunner? runner = null,
        INetworkResetTask? networkReset = null,
        OfflineQueue? queue = null,
        ISignatureVerifier? verifier = null,
        TimeProvider? time = null) =>
        new(client ?? Client(), verifier ?? Verifier, runner ?? new ProcessScriptRunner("/bin/sh", []), networkReset ?? new FakeNetworkReset(), Launcher, queue ?? Queue, time ?? Time, ScriptsDir);

    public ManifestProvider Manifest(IRewstClient? client = null) =>
        new(client ?? Client(), CachePath, ScriptsDir, AppVersion);

    /// <summary>Writes a shell script into the scripts directory and, unless told not to, approves it.</summary>
    public string Script(string name, string body, bool signed = true)
    {
        var path = Path.Combine(ScriptsDir, name);
        File.WriteAllText(path, body);
        if (signed)
        {
            Verifier.Approve(path);
        }

        return path;
    }

    /// <summary>A path inside the world's temp directory, for scripts to leave evidence in.</summary>
    public string Marker(string name) => Path.Combine(_root, name);

    public void Dispose()
    {
        Mock.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    public static ContactInfo Contact { get; } = new("Pat Lee", "pat@acme.test", "555-0100");

    public static PlaybookEntry Playbook(string id, int timeoutSec = 60, bool offline = false, params PlaybookStep[] steps) =>
        new(id, id + " label", "Other", offline, timeoutSec, new CwClassification("Break-Fix", "Other", "Other"), steps.ToList());

    public static PlaybookStep Local(string say, string script) => new(say, RunKind.Local, script);

    public static PlaybookStep NetworkReset(string say) => new(say, RunKind.Task);

    public static PlaybookStep RewstAction(string say, string action, Dictionary<string, string>? parameters = null) =>
        new(say, RunKind.Rewst, Action: action, Params: parameters);

    /// <summary>
    /// Moves the fake clock forward while <paramref name="task"/> runs, so time limits and polling
    /// delays pass without sleeping. Real I/O (processes, HTTP) still takes real time.
    /// </summary>
    public async Task DriveAsync(Task task, TimeSpan clockStep)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(60))
            {
                throw new TimeoutException("The task did not finish.");
            }

            Time.Advance(clockStep);
            await Task.Delay(5);
        }

        await task;
    }

    // A small default step keeps the playbook's time limit far (in real time) from a run that is merely slow.
    public Task DriveAsync(Task task) => DriveAsync(task, TimeSpan.FromMilliseconds(10));

    /// <summary>
    /// True while the process named in <paramref name="pidFile"/> is alive. A zombie counts as dead:
    /// in the dev container nothing reaps orphans, so a killed grandchild stays listed in /proc.
    /// </summary>
    public static bool IsRunning(string pidFile)
    {
        var stat = $"/proc/{File.ReadAllText(pidFile).Trim()}/stat";
        if (!File.Exists(stat))
        {
            return false;
        }

        try
        {
            var text = File.ReadAllText(stat);
            return text[(text.LastIndexOf(')') + 2)..].StartsWith('Z') is false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Waits until the process named in <paramref name="pidFile"/> is gone; the OS may take a moment after a kill.</summary>
    public static async Task WaitUntilGoneAsync(string pidFile) =>
        await WaitForAsync(() => !IsRunning(pidFile), TimeSpan.FromSeconds(5));

    /// <summary>Waits until a script has written its process id to <paramref name="pidFile"/>.</summary>
    public static async Task WaitForPidAsync(string pidFile) =>
        await WaitForAsync(() => File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0);

    public static async Task WaitForAsync(Func<bool> condition, TimeSpan? limit = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > (limit ?? TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("The condition never became true.");
            }

            await Task.Delay(10);
        }
    }
}
