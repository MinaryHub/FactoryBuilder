using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace FactoryBuilder.Core.Management;

/// <summary>파일을 반쯤 쓴 상태로 남기지 않는 저장: 임시 파일에 다 쓰고 디스크에 내린 뒤 이름만 바꾼다.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string content, bool keepBackup = false)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(new UTF8Encoding(false).GetBytes(content));
                fs.Flush(flushToDisk: true);
            }
            if (keepBackup && File.Exists(full)) File.Copy(full, full + ".bak", overwrite: true);
            try
            {
                File.Move(tmp, full, overwrite: true);
            }
            catch (IOException) when (File.Exists(full))
            {
                // 파일 하나만 마운트한 컨테이너에서는 이름 바꾸기가 막힌다. 백업이 있으니 그 자리에 직접 쓴다.
                File.WriteAllText(full, content, new UTF8Encoding(false));
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}

/// <summary>한 줄에 JSON 하나씩 덧붙이는 이력 파일. 쓰기는 백그라운드에서 하므로 제어 스캔이 디스크를 기다리지 않는다.</summary>
internal sealed class JsonLinesFile : IDisposable
{
    private readonly string? _path;
    private readonly Channel<string>? _channel;
    private readonly Task? _worker;
    private int _pending;
    private int _disposed;

    /// <summary>마지막 쓰기 실패 이유 (디스크 가득 참 등). 정상이면 null.</summary>
    public string? LastError { get; private set; }

    public JsonLinesFile(string? path)
    {
        _path = path;
        if (path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        _worker = Task.Run(DrainAsync);
    }

    public IReadOnlyList<string> ReadAll()
    {
        if (_path is null || !File.Exists(_path)) return [];
        try { return File.ReadAllLines(_path, Encoding.UTF8); }
        catch (IOException ex) { LastError = ex.Message; return []; }
    }

    public void Append(string line)
    {
        if (_channel is null || Volatile.Read(ref _disposed) != 0) return;
        Interlocked.Increment(ref _pending);
        if (!_channel.Writer.TryWrite(line)) Interlocked.Decrement(ref _pending);
    }

    /// <summary>오래된 줄을 덜어 낸 내용으로 파일을 바꾼다 (기동 시에만 부른다).</summary>
    public void Rewrite(IEnumerable<string> lines)
    {
        if (_path is null) return;
        try { AtomicFile.WriteAllText(_path, string.Concat(lines.Select(l => l + "\n"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LastError = ex.Message; }
    }

    private async Task DrainAsync()
    {
        var batch = new StringBuilder(1024);
        while (await _channel!.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            var count = 0;
            while (batch.Length < 65536 && _channel.Reader.TryRead(out var line))
            {
                batch.Append(line).Append('\n');
                count++;
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await File.AppendAllTextAsync(_path!, batch.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);
                    LastError = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LastError = ex.Message;
                    if (attempt >= 3) break;
                    await Task.Delay(100 * (attempt + 1)).ConfigureAwait(false);
                }
            }
            Interlocked.Add(ref _pending, -count);
        }
    }

    public void Flush(int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Volatile.Read(ref _pending) > 0 && Environment.TickCount64 < deadline) Thread.Sleep(5);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _channel?.Writer.TryComplete();
        try { _worker?.Wait(3000); } catch { /* 종료 중 */ }
    }
}

public sealed record AlarmHistoryEntry(
    long Id,
    string EquipmentId,
    int Code,
    string Name,
    string Severity,
    string Message,
    string SourceContext,
    string PackMlState,
    string RecipeId,
    DateTime OccurredAtUtc,
    DateTime? ClearedAtUtc = null,
    string? ClearedBy = null)
{
    [JsonIgnore]
    public double? DurationMs => ClearedAtUtc is { } c ? Math.Max(0, (c - OccurredAtUtc).TotalMilliseconds) : null;
}

public sealed record AlarmStatisticRow(
    int Code,
    string Name,
    string Severity,
    int Count,
    double TotalDurationMs,
    double AvgDurationMs,
    DateTime LastOccurredAtUtc);

public sealed record AlarmStatistics(
    int TotalCount,
    int ActiveCount,
    double TotalDurationMs,
    IReadOnlyList<AlarmStatisticRow> ByCode);

/// <summary>알람 발생·해제 이력. 발생 한 줄, 해제 한 줄을 덧붙이고 재시작하면 합쳐 읽는다.</summary>
public sealed class AlarmHistoryStore : IDisposable
{
    private const int MaxEntries = 20_000;
    public const string ClearedByRestart = "Restart";
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _sync = new();
    private readonly SortedDictionary<long, AlarmHistoryEntry> _entries = [];
    private readonly JsonLinesFile _file;

    public string? LastWriteError => _file.LastError;

    public AlarmHistoryStore(string? storageDirectory)
    {
        _file = new JsonLinesFile(string.IsNullOrWhiteSpace(storageDirectory) ? null : Path.Combine(storageDirectory, "alarm_history.jsonl"));
        var lines = _file.ReadAll();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var e = JsonSerializer.Deserialize<AlarmHistoryEntry>(line, Json);
                if (e is not null) _entries[e.Id] = e; // 같은 번호면 나중 줄(해제)이 이긴다
            }
            catch (JsonException) { /* 정전으로 잘린 마지막 줄은 건너뛴다 */ }
        }
        // 프로그램이 꺼질 때 남아 있던 알람은 언제 풀렸는지 알 수 없다. 해제 시각을 지어내지 않고 이유만 적는다.
        foreach (var open in _entries.Values.Where(e => e.ClearedAtUtc is null && e.ClearedBy is null).ToList())
        {
            _entries[open.Id] = open with { ClearedBy = ClearedByRestart };
        }
        TrimLocked();
        if (lines.Count > Math.Max(1000, _entries.Count * 3)) _file.Rewrite(_entries.Values.Select(e => JsonSerializer.Serialize(e, Json)));
    }

    public void RecordRaised(ActiveAlarmEntry alarm, string equipmentId, string packMlState, string recipeId)
    {
        var entry = new AlarmHistoryEntry(alarm.OccurrenceId, equipmentId, alarm.Code, alarm.Name, alarm.Severity, alarm.Message,
            alarm.SourceContext, packMlState, recipeId, alarm.OccurredAtUtc);
        lock (_sync)
        {
            // 다른 스레드에서 해제가 먼저 기록됐으면 덮어쓰지 않는다
            if (!_entries.TryAdd(entry.Id, entry)) return;
            TrimLocked();
            _file.Append(JsonSerializer.Serialize(entry, Json));
        }
    }

    public void RecordCleared(AlarmClearedNotice notice, string equipmentId)
    {
        lock (_sync)
        {
            var a = notice.Alarm;
            var entry = _entries.GetValueOrDefault(a.OccurrenceId)
                        ?? new AlarmHistoryEntry(a.OccurrenceId, equipmentId, a.Code, a.Name, a.Severity, a.Message, a.SourceContext, "", "", a.OccurredAtUtc);
            entry = entry with { ClearedAtUtc = notice.ClearedAtUtc, ClearedBy = notice.ClearedBy };
            _entries[entry.Id] = entry;
            _file.Append(JsonSerializer.Serialize(entry, Json));
        }
    }

    private void TrimLocked()
    {
        while (_entries.Count > MaxEntries) _entries.Remove(_entries.Keys.First());
    }

    public IReadOnlyList<AlarmHistoryEntry> Query(DateTime? fromUtc = null, DateTime? toUtc = null, int? code = null, string? severity = null, string? text = null, int limit = 200)
    {
        lock (_sync)
        {
            return Filter(fromUtc, toUtc)
                .Where(e => code is null || e.Code == code)
                .Where(e => string.IsNullOrWhiteSpace(severity) || e.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase))
                .Where(e => string.IsNullOrWhiteSpace(text) ||
                            e.Message.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                            e.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                            e.SourceContext.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                            e.Code.ToString(CultureInfo.InvariantCulture) == text.Trim())
                .OrderByDescending(e => e.OccurredAtUtc)
                .Take(Math.Clamp(limit, 1, MaxEntries))
                .ToList();
        }
    }

    public AlarmStatistics GetStatistics(DateTime? fromUtc = null, DateTime? toUtc = null)
    {
        lock (_sync)
        {
            var list = Filter(fromUtc, toUtc).ToList();
            var rows = list.GroupBy(e => e.Code)
                .Select(g =>
                {
                    var last = g.MaxBy(e => e.OccurredAtUtc)!;
                    var closed = g.Where(e => e.DurationMs is not null).ToList();
                    var total = closed.Sum(e => e.DurationMs!.Value);
                    return new AlarmStatisticRow(g.Key, last.Name, last.Severity, g.Count(), Math.Round(total), closed.Count > 0 ? Math.Round(total / closed.Count) : 0, last.OccurredAtUtc);
                })
                .OrderByDescending(r => r.Count).ThenByDescending(r => r.TotalDurationMs)
                .ToList();
            return new AlarmStatistics(list.Count, list.Count(e => e.ClearedAtUtc is null && e.ClearedBy is null), rows.Sum(r => r.TotalDurationMs), rows);
        }
    }

    private IEnumerable<AlarmHistoryEntry> Filter(DateTime? fromUtc, DateTime? toUtc) =>
        _entries.Values.Where(e => (fromUtc is null || e.OccurredAtUtc >= fromUtc) && (toUtc is null || e.OccurredAtUtc < toUtc));

    public string ExportCsv(DateTime? fromUtc = null, DateTime? toUtc = null)
    {
        var sb = new StringBuilder("OccurredAtUtc,ClearedAtUtc,DurationSec,Code,Name,Severity,Message,Source,PackMlState,Recipe,ClearedBy,EquipmentId\n");
        foreach (var e in Query(fromUtc, toUtc, limit: MaxEntries))
        {
            sb.AppendJoin(',',
                Csv.Cell(e.OccurredAtUtc.ToString("O")), Csv.Cell(e.ClearedAtUtc?.ToString("O") ?? ""),
                e.DurationMs is { } d ? (d / 1000).ToString("F1", CultureInfo.InvariantCulture) : "",
                e.Code, Csv.Cell(e.Name), Csv.Cell(e.Severity), Csv.Cell(e.Message), Csv.Cell(e.SourceContext),
                Csv.Cell(e.PackMlState), Csv.Cell(e.RecipeId), Csv.Cell(e.ClearedBy ?? ""), Csv.Cell(e.EquipmentId)).Append('\n');
        }
        return sb.ToString();
    }

    public void Flush() => _file.Flush();
    public void Dispose() => _file.Dispose();
}

public static class Csv
{
    /// <summary>CSV 한 칸. 엑셀이 수식으로 실행하지 않도록 =,+,-,@ 로 시작하는 글은 앞에 '를 붙인다.</summary>
    public static string Cell(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) value = "'" + value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}

/// <summary>한 번의 운전(시작 → 완료·정지·비상정지) 실적.</summary>
public sealed record ProductionRunRecord(
    long Id,
    string EquipmentId,
    string RecipeId,
    int TargetQuantity,
    DateTime StartedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? EndedAtUtc,
    string EndReason,
    int GoodCount,
    int NgCount,
    double ExecuteMs,
    double HeldMs,
    double TactSumMs)
{
    [JsonIgnore] public int TotalCount => GoodCount + NgCount;
    [JsonIgnore] public double AvgTactMs => TotalCount > 0 ? Math.Round(TactSumMs / TotalCount, 1) : 0;
}

/// <summary>한 시간 단위 생산 수량 (UTC 정시 기준). 일자·교대별 합계는 화면이 현지 시각으로 묶는다.</summary>
public sealed record ProductionHourBucket(DateTime HourUtc, string EquipmentId, string RecipeId, int GoodCount, int NgCount, double ExecuteMs);

/// <summary>생산 실적: 운전별 기록과 시간대별 수량. 재시작해도 남는다.</summary>
public sealed class ProductionHistoryStore : IDisposable
{
    private const int MaxRuns = 5_000;
    private const int MaxBuckets = 24 * 400; // 약 13개월
    private static readonly TimeSpan PersistEvery = TimeSpan.FromSeconds(30);

    private sealed record Line(ProductionRunRecord? Run, ProductionHourBucket? Hour);

    private readonly Lock _sync = new();
    private readonly SortedDictionary<long, ProductionRunRecord> _runs = [];
    private readonly Dictionary<(DateTime Hour, string Eq, string Rcp), ProductionHourBucket> _hours = [];
    private readonly HashSet<(DateTime, string, string)> _dirtyHours = [];
    private readonly JsonLinesFile _file;
    private readonly TimeProvider _clock;
    private ProductionRunRecord? _current;
    private long _lastPersist;

    public string? LastWriteError => _file.LastError;

    public ProductionHistoryStore(string? storageDirectory, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _file = new JsonLinesFile(string.IsNullOrWhiteSpace(storageDirectory) ? null : Path.Combine(storageDirectory, "production_history.jsonl"));
        var lines = _file.ReadAll();
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                var line = JsonSerializer.Deserialize<Line>(raw);
                if (line?.Run is { } r) _runs[r.Id] = r;
                if (line?.Hour is { } h) _hours[(h.HourUtc, h.EquipmentId, h.RecipeId)] = h;
            }
            catch (JsonException) { /* 잘린 줄 */ }
        }
        // 운전 중에 프로그램이 꺼진 기록: 마지막으로 저장된 시각까지만 확실하다
        foreach (var open in _runs.Values.Where(r => r.EndedAtUtc is null).ToList())
        {
            _runs[open.Id] = open with { EndedAtUtc = open.UpdatedAtUtc, EndReason = "Interrupted" };
        }
        while (_runs.Count > MaxRuns) _runs.Remove(_runs.Keys.First());
        foreach (var old in _hours.Keys.OrderBy(k => k.Hour).Take(Math.Max(0, _hours.Count - MaxBuckets)).ToList()) _hours.Remove(old);
        if (lines.Count > Math.Max(500, (_runs.Count + _hours.Count) * 3))
        {
            _file.Rewrite(_runs.Values.Select(r => JsonSerializer.Serialize(new Line(r, null)))
                .Concat(_hours.Values.OrderBy(h => h.HourUtc).Select(h => JsonSerializer.Serialize(new Line(null, h)))));
        }
        _lastPersist = _clock.GetTimestamp();
    }

    public ProductionRunRecord? CurrentRun { get { lock (_sync) return _current; } }

    public void BeginRun(string equipmentId, string recipeId, int targetQuantity)
    {
        lock (_sync)
        {
            if (_current is not null) EndRunLocked("Replaced");
            var now = _clock.GetUtcNow().UtcDateTime;
            var id = Math.Max(now.Ticks, _runs.Count > 0 ? _runs.Keys.Last() + 1 : 0);
            _current = new ProductionRunRecord(id, equipmentId, recipeId, targetQuantity, now, now, null, "", 0, 0, 0, 0, 0);
            PersistLocked();
        }
    }

    public void RecordUnit(string equipmentId, string recipeId, bool good, double tactMs)
    {
        lock (_sync)
        {
            if (_current is not null)
            {
                _current = _current with
                {
                    GoodCount = _current.GoodCount + (good ? 1 : 0),
                    NgCount = _current.NgCount + (good ? 0 : 1),
                    TactSumMs = _current.TactSumMs + Math.Max(0, tactMs)
                };
            }
            UpdateHourLocked(equipmentId, recipeId, h => h with { GoodCount = h.GoodCount + (good ? 1 : 0), NgCount = h.NgCount + (good ? 0 : 1) });
        }
    }

    /// <summary>스캔마다 불러 운전·일시정지 시간을 쌓는다. 디스크에는 30초에 한 번만 내린다.</summary>
    public void AccumulateTime(double dtMs, bool executing, bool held)
    {
        lock (_sync)
        {
            if (_current is null) return;
            if (executing)
            {
                _current = _current with { ExecuteMs = _current.ExecuteMs + dtMs };
                UpdateHourLocked(_current.EquipmentId, _current.RecipeId, h => h with { ExecuteMs = h.ExecuteMs + dtMs });
            }
            else if (held) _current = _current with { HeldMs = _current.HeldMs + dtMs };
            if (_clock.GetElapsedTime(_lastPersist) >= PersistEvery) PersistLocked();
        }
    }

    public void EndRun(string reason)
    {
        lock (_sync) EndRunLocked(reason);
    }

    private void EndRunLocked(string reason)
    {
        if (_current is null) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        var done = _current with { EndedAtUtc = now, UpdatedAtUtc = now, EndReason = reason, ExecuteMs = Math.Round(_current.ExecuteMs), HeldMs = Math.Round(_current.HeldMs) };
        _current = done;
        PersistLocked();
        _current = null;
        while (_runs.Count > MaxRuns) _runs.Remove(_runs.Keys.First());
    }

    private void UpdateHourLocked(string eq, string rcp, Func<ProductionHourBucket, ProductionHourBucket> change)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        var key = (hour, eq, rcp);
        _hours[key] = change(_hours.GetValueOrDefault(key) ?? new ProductionHourBucket(hour, eq, rcp, 0, 0, 0));
        _dirtyHours.Add(key);
    }

    private void PersistLocked()
    {
        _lastPersist = _clock.GetTimestamp();
        if (_current is not null)
        {
            _current = _current with { UpdatedAtUtc = _clock.GetUtcNow().UtcDateTime };
            _runs[_current.Id] = _current;
            _file.Append(JsonSerializer.Serialize(new Line(_current, null)));
        }
        foreach (var key in _dirtyHours) _file.Append(JsonSerializer.Serialize(new Line(null, _hours[key])));
        _dirtyHours.Clear();
    }

    public IReadOnlyList<ProductionRunRecord> QueryRuns(DateTime? fromUtc = null, DateTime? toUtc = null, int limit = 100)
    {
        lock (_sync)
        {
            if (_current is not null) _runs[_current.Id] = _current;
            return _runs.Values.Reverse()
                .Where(r => (fromUtc is null || r.StartedAtUtc >= fromUtc) && (toUtc is null || r.StartedAtUtc < toUtc))
                .Take(Math.Clamp(limit, 1, MaxRuns))
                .ToList();
        }
    }

    public IReadOnlyList<ProductionHourBucket> QueryHours(DateTime? fromUtc = null, DateTime? toUtc = null)
    {
        lock (_sync)
        {
            return _hours.Values
                .Where(h => (fromUtc is null || h.HourUtc >= fromUtc) && (toUtc is null || h.HourUtc < toUtc))
                .OrderBy(h => h.HourUtc).ToList();
        }
    }

    public string ExportRunsCsv(DateTime? fromUtc = null, DateTime? toUtc = null)
    {
        var sb = new StringBuilder("StartedAtUtc,EndedAtUtc,Recipe,Target,Good,NG,AvgTactMs,ExecuteSec,HeldSec,EndReason,EquipmentId\n");
        foreach (var r in QueryRuns(fromUtc, toUtc, MaxRuns))
        {
            sb.AppendJoin(',',
                Csv.Cell(r.StartedAtUtc.ToString("O")), Csv.Cell(r.EndedAtUtc?.ToString("O") ?? ""), Csv.Cell(r.RecipeId), r.TargetQuantity, r.GoodCount, r.NgCount,
                r.AvgTactMs.ToString("F1", CultureInfo.InvariantCulture), (r.ExecuteMs / 1000).ToString("F1", CultureInfo.InvariantCulture),
                (r.HeldMs / 1000).ToString("F1", CultureInfo.InvariantCulture), Csv.Cell(r.EndReason), Csv.Cell(r.EquipmentId)).Append('\n');
        }
        return sb.ToString();
    }

    public void Flush()
    {
        lock (_sync) PersistLocked();
        _file.Flush();
    }

    public void Dispose()
    {
        lock (_sync) PersistLocked();
        _file.Dispose();
    }
}

/// <summary>껐다 켜도 이어져야 하는 작은 상태 (설비별 사용 중 레시피).</summary>
public sealed class RuntimeStateStore
{
    private sealed class State
    {
        public Dictionary<string, string> ActiveRecipes { get; set; } = [];
    }

    private readonly Lock _sync = new();
    private readonly string? _path;
    private readonly State _state = new();

    public RuntimeStateStore(string? storageDirectory)
    {
        if (string.IsNullOrWhiteSpace(storageDirectory)) return;
        _path = Path.Combine(storageDirectory, "runtime_state.json");
        if (!File.Exists(_path)) return;
        try { _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? new State(); }
        catch (Exception ex) when (ex is JsonException or IOException) { /* 손상되면 처음 상태로 시작 */ }
        _state.ActiveRecipes ??= [];
    }

    public string? GetActiveRecipe(string equipmentId)
    {
        lock (_sync) return _state.ActiveRecipes.GetValueOrDefault(equipmentId);
    }

    public void SetActiveRecipe(string equipmentId, string recipeId)
    {
        lock (_sync)
        {
            if (_state.ActiveRecipes.GetValueOrDefault(equipmentId) == recipeId) return;
            _state.ActiveRecipes[equipmentId] = recipeId;
            if (_path is null) return;
            try { AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 저장 못 해도 운전은 계속한다 */ }
        }
    }
}
