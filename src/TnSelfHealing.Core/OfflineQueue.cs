using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TnSelfHealing.Api;

namespace TnSelfHealing.Core;

/// <summary>
/// One line of the queue file. Kinds: "record" (a Rewst call waiting to be sent), "sent" (that record
/// was accepted), "mapped" (a local session id's real id, kept while its later records wait) and
/// "dropped" (Rewst rejected the session, so its remaining records are discarded).
/// </summary>
public sealed class QueueLine
{
    public string Kind { get; set; } = "";

    public string? RecordId { get; set; }

    /// <summary>"start", "step" or "close" for a record.</summary>
    public string? Call { get; set; }

    /// <summary>The session id the engine used when the call was made: local for an offline start.</summary>
    public string? Session { get; set; }

    public string? RealSessionId { get; set; }

    public long? TicketId { get; set; }

    public SessionStartRequest? Start { get; set; }

    public SessionStepRequest? Step { get; set; }

    public SessionCloseRequest? Close { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(QueueLine))]
internal sealed partial class QueueJsonContext : JsonSerializerContext;

/// <param name="Sent">Records Rewst accepted during this replay.</param>
/// <param name="Dropped">Records discarded because Rewst rejected their session.</param>
/// <param name="Stopped">Replay ended early (Rewst unreachable, rate limited or rejecting the token); the rest is kept.</param>
/// <param name="Unauthorized">The device token was refused.</param>
/// <param name="RateLimited">Rewst answered 429: it is reachable, but refused to take more now.</param>
public sealed record ReplayResult(int Sent, int Dropped, bool Stopped, bool Unauthorized, bool RateLimited);

/// <summary>
/// Append-only JSON-lines file of Rewst calls made while Rewst was unreachable. Each line is flushed to
/// disk before <c>Append*</c> returns. A replayed record is marked sent right after Rewst accepts it,
/// so a crash cannot resend it; the file is rewritten without finished records at the end of a replay.
/// </summary>
public sealed class OfflineQueue(string path, IAppLog? log = null)
{
    private readonly IAppLog _log = log ?? NullAppLog.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task AppendStartAsync(string localSessionId, SessionStartRequest request) =>
        await AppendAsync(new QueueLine { Kind = "record", Call = "start", Session = localSessionId, Start = request });

    public async Task AppendStepAsync(SessionStepRequest request) =>
        await AppendAsync(new QueueLine { Kind = "record", Call = "step", Session = request.SessionId, Step = request });

    public async Task AppendCloseAsync(SessionCloseRequest request) =>
        await AppendAsync(new QueueLine { Kind = "record", Call = "close", Session = request.SessionId, Close = request });

    /// <summary>True when records are waiting to be sent.</summary>
    public async Task<bool> HasPendingAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return Load().Pending.Count > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ReplayResult> ReplayAsync(IRewstClient client, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = Load();
            int sent = 0, dropped = 0;
            bool stopped = false, unauthorized = false, rateLimited = false;

            foreach (var record in state.Pending)
            {
                var session = record.Session ?? "";
                if (state.Dropped.Contains(session))
                {
                    WriteLine(new QueueLine { Kind = "sent", RecordId = record.RecordId });
                    dropped++;
                    continue;
                }

                try
                {
                    await SendAsync(client, record, state, cancellationToken);
                    sent++;
                }
                catch (RewstRejectedException)
                {
                    _log.Info($"Rewst rejected a queued {record.Call}; the rest of that session was dropped.");
                    state.Dropped.Add(session);
                    WriteLine(new QueueLine { Kind = "dropped", Session = session });
                    WriteLine(new QueueLine { Kind = "sent", RecordId = record.RecordId });
                    dropped++;
                }
                catch (RewstUnauthorizedException)
                {
                    stopped = unauthorized = true;
                    break;
                }
                catch (RewstRateLimitedException)
                {
                    stopped = rateLimited = true;
                    break;
                }
                catch (RewstUnavailableException)
                {
                    stopped = true;
                    break;
                }
            }

            Compact();
            return new ReplayResult(sent, dropped, stopped, unauthorized, rateLimited);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SendAsync(IRewstClient client, QueueLine record, QueueState state, CancellationToken cancellationToken)
    {
        var session = record.Session ?? "";
        var realSession = state.Mapped.GetValueOrDefault(session, session);

        switch (record.Call)
        {
            case "start":
                var started = await client.StartSessionAsync(record.Start!, cancellationToken);
                state.Mapped[session] = started.SessionId;
                WriteLine(new QueueLine
                {
                    Kind = "sent",
                    RecordId = record.RecordId,
                    Session = session,
                    RealSessionId = started.SessionId,
                    TicketId = started.TicketId,
                });
                return;
            case "step":
                await client.PostStepAsync(record.Step! with { SessionId = realSession }, cancellationToken);
                break;
            case "close":
                await client.CloseSessionAsync(record.Close! with { SessionId = realSession }, cancellationToken);
                break;
            default:
                throw new InvalidOperationException("Unknown queued call.");
        }

        WriteLine(new QueueLine { Kind = "sent", RecordId = record.RecordId });
    }

    private async Task AppendAsync(QueueLine line)
    {
        line.RecordId = Guid.NewGuid().ToString("N");
        await _gate.WaitAsync();
        try
        {
            WriteLine(line);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void WriteLine(QueueLine line)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(line, QueueJsonContext.Default.QueueLine) + "\n");
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private QueueState Load()
    {
        var state = new QueueState();
        if (!File.Exists(path))
        {
            return state;
        }

        var records = new List<QueueLine>();
        foreach (var text in File.ReadAllLines(path, Encoding.UTF8))
        {
            QueueLine? line;
            try
            {
                line = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize(text, QueueJsonContext.Default.QueueLine);
            }
            catch (JsonException)
            {
                // A line cut short by a crash mid-write.
                _log.Info("Skipped an unreadable line in the offline queue.");
                continue;
            }

            switch (line?.Kind)
            {
                case "record":
                    records.Add(line);
                    break;
                case "sent":
                    state.Sent.Add(line.RecordId ?? "");
                    RememberMapping(state, line);
                    break;
                case "mapped":
                    RememberMapping(state, line);
                    break;
                case "dropped":
                    state.Dropped.Add(line.Session ?? "");
                    break;
            }
        }

        state.Pending = records.Where(r => !state.Sent.Contains(r.RecordId ?? "")).ToList();
        return state;
    }

    private static void RememberMapping(QueueState state, QueueLine line)
    {
        if (line.Session is not null && line.RealSessionId is not null)
        {
            state.Mapped[line.Session] = line.RealSessionId;
        }
    }

    // Rewrites the file with only what is still needed: pending records, plus the id mappings and
    // drops that those records depend on. Written to a temp file and renamed.
    private void Compact()
    {
        var state = Load();
        if (!File.Exists(path))
        {
            return;
        }

        if (state.Pending.Count == 0)
        {
            File.Delete(path);
            return;
        }

        var sessions = state.Pending.Select(r => r.Session ?? "").ToHashSet();
        var lines = new List<QueueLine>();
        lines.AddRange(state.Mapped
            .Where(m => sessions.Contains(m.Key))
            .Select(m => new QueueLine { Kind = "mapped", Session = m.Key, RealSessionId = m.Value }));
        lines.AddRange(state.Dropped
            .Where(sessions.Contains)
            .Select(s => new QueueLine { Kind = "dropped", Session = s }));
        lines.AddRange(state.Pending);

        var temp = path + ".tmp";
        File.WriteAllLines(temp, lines.Select(l => JsonSerializer.Serialize(l, QueueJsonContext.Default.QueueLine)), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    private sealed class QueueState
    {
        public List<QueueLine> Pending { get; set; } = [];

        public HashSet<string> Sent { get; } = [];

        public HashSet<string> Dropped { get; } = [];

        public Dictionary<string, string> Mapped { get; } = [];
    }
}
