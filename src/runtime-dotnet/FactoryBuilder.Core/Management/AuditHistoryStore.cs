using System.Text;
using System.Text.Json;

namespace FactoryBuilder.Core.Management;

public sealed record AuditRecord(
    DateTime TimestampUtc,
    string EventType,
    string Subject,
    string Detail);

/// <summary>
/// Append-only persistent JSONL Audit Trail & Production History store (air-gapped offline safe).
/// </summary>
public sealed class AuditHistoryStore
{
    private readonly string? _filePath;
    private readonly List<AuditRecord> _records = [];
    private readonly Lock _sync = new();

    public AuditHistoryStore(string? storageDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(storageDirectory))
        {
            Directory.CreateDirectory(storageDirectory);
            _filePath = Path.Combine(storageDirectory, "equipment_audit.jsonl");
            LoadExisting();
        }
    }

    public IReadOnlyList<AuditRecord> RecentRecords
    {
        get { lock (_sync) return _records.TakeLast(150).Reverse().ToList(); }
    }

    public void Append(string eventType, string subject, string detail)
    {
        var rec = new AuditRecord(DateTime.UtcNow, eventType, subject, detail);
        lock (_sync)
        {
            _records.Add(rec);
            if (_records.Count > 1000)
            {
                _records.RemoveAt(0);
            }

            if (_filePath is not null)
            {
                try
                {
                    var line = JsonSerializer.Serialize(rec) + Environment.NewLine;
                    File.AppendAllText(_filePath, line, Encoding.UTF8);
                }
                catch
                {
                    // Ignore transient file lock errors during non-critical telemetry write
                }
            }
        }
    }

    public string ExportCsv()
    {
        lock (_sync)
        {
            var sb = new StringBuilder();
            sb.AppendLine("TimestampUtc,EventType,Subject,Detail");
            foreach (var r in _records)
            {
                sb.AppendLine($"\"{r.TimestampUtc:O}\",\"{EscapeCsv(r.EventType)}\",\"{EscapeCsv(r.Subject)}\",\"{EscapeCsv(r.Detail)}\"");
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
}
