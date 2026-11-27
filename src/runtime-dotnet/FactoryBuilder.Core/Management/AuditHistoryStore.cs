using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace FactoryBuilder.Core.Management;

public sealed record AuditRecord(
    DateTime TimestampUtc,
    string EventType,
    string Subject,
    string Detail,
    string Actor = "System");

/// <summary>
/// Append-only persistent JSONL Audit Trail &amp; Production History store (air-gapped offline safe).
/// Disk writes are offloaded onto an asynchronous background Channel worker so the real-time scan loop
/// never blocks on filesystem I/O.
/// </summary>
public sealed class AuditHistoryStore : IDisposable
{
    private readonly string? _filePath;
    private readonly List<AuditRecord> _records = [];
    private readonly Lock _sync = new();
    private readonly Channel<string>? _writeChannel;
    private readonly Task? _writerTask;
    private int _pendingWrites;
    private bool _disposed;

    public AuditHistoryStore(string? storageDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(storageDirectory))
        {
            Directory.CreateDirectory(storageDirectory);
            _filePath = Path.Combine(storageDirectory, "equipment_audit.jsonl");
            LoadExisting();
            _writeChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            _writerTask = Task.Run(DrainWriteLoopAsync);
        }
    }

    public IReadOnlyList<AuditRecord> RecentRecords
    {
        get { lock (_sync) return _records.TakeLast(150).Reverse().ToList(); }
    }

    public void Append(string eventType, string subject, string detail, string? actor = null)
    {
        var effActor = string.IsNullOrWhiteSpace(actor) ? "System" : actor.Trim();
        var rec = new AuditRecord(DateTime.UtcNow, eventType, subject, detail, effActor);
        string? serialized = null;
        lock (_sync)
        {
            _records.Add(rec);
            if (_records.Count > 1000)
            {
                _records.RemoveAt(0);
            }
            if (_writeChannel is not null && !_disposed)
            {
                serialized = JsonSerializer.Serialize(rec) + Environment.NewLine;
            }
        }

        if (serialized is not null && _writeChannel is not null)
        {
            Interlocked.Increment(ref _pendingWrites);
            if (!_writeChannel.Writer.TryWrite(serialized))
            {
                Interlocked.Decrement(ref _pendingWrites);
            }
        }
    }

    /// <summary>대기 중인 비동기 파일 쓰기를 모두 디스크에 반영한다 (종료·테스트 검증용).</summary>
    public void Flush()
    {
        if (_writeChannel is null || _writerTask is null) return;
        var deadline = Environment.TickCount64 + 3000;
        while (Volatile.Read(ref _pendingWrites) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }
    }

    private async Task DrainWriteLoopAsync()
    {
        if (_writeChannel is null || _filePath is null) return;
        var batch = new StringBuilder(1024);
        try
        {
            while (await _writeChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                var count = 0;
                while (batch.Length < 16384 && _writeChannel.Reader.TryRead(out var line))
                {
                    batch.Append(line);
                    count++;
                }
                if (count > 0)
                {
                    try
                    {
                        await File.AppendAllTextAsync(_filePath, batch.ToString(), Encoding.UTF8).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore transient file lock errors during non-critical telemetry write
                    }
                    finally
                    {
                        Interlocked.Add(ref _pendingWrites, -count);
                    }
                }
            }
        }
        catch
        {
            // Clean shutdown
        }
    }

    public string ExportCsv()
    {
        lock (_sync)
        {
            var sb = new StringBuilder();
            sb.AppendLine("TimestampUtc,Actor,EventType,Subject,Detail");
            foreach (var r in _records)
            {
                sb.AppendLine($"\"{r.TimestampUtc:O}\",\"{EscapeCsv(r.Actor)}\",\"{EscapeCsv(r.EventType)}\",\"{EscapeCsv(r.Subject)}\",\"{EscapeCsv(r.Detail)}\"");
            }
            return sb.ToString();
        }
    }

    private void LoadExisting()
    {
        if (_filePath is null || !File.Exists(_filePath)) return;
        try
        {
            foreach (var line in File.ReadLines(_filePath).TakeLast(200))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var rec = JsonSerializer.Deserialize<AuditRecord>(line);
                if (rec is not null) _records.Add(rec);
            }
        }
        catch
        {
            // Ignore malformed tail lines
        }
    }

    private static string EscapeCsv(string s) => s.Replace("\"", "\"\"");

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _writeChannel?.Writer.TryComplete();
        try { _writerTask?.Wait(3000); } catch { /* ignore */ }
    }
}
