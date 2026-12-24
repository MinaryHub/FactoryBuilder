using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FactoryBuilder.Core.MotionAndRt;
using FactoryBuilder.Core.Traceability;

namespace FactoryBuilder.Core.Analytics;

public sealed record CycleSpcSample(
    long Id,
    DateTime TimestampUtc,
    string EquipmentId,
    string RecipeId,
    int LotSeq,
    double CycleTactMs,
    double VisionDxMm,
    double VisionDyMm,
    double VisionDThetaDeg,
    double BondZPosMm,
    double PeakVacuumKpa,
    double ServoTorquePct,
    double VibrationRmsG,
    string Verdict);

public sealed record LotHistorySummary(
    long Id,
    DateTime TimestampUtc,
    string EquipmentId,
    string RecipeId,
    int TargetQty,
    int CompletedQty,
    double AvgTactMs,
    double EstimatedUph,
    double VisionCpk,
    double FdcHealthScore);

public sealed record FdcAnomalyRecord(
    long Id,
    DateTime TimestampUtc,
    string EquipmentId,
    string ParameterName,
    double ObservedValue,
    double BaselineMean,
    double ZScore,
    double EwmaValue,
    string Severity,
    string RuleViolated,
    string Diagnosis);

public sealed record BangDbRuntimeDiagnostics(
    ulong CommitSeq,
    string IntegrityStatus,
    string? WebConsoleUrl,
    string? WireTcpAddress,
    long WalSizeBytes,
    ulong TotalCommits);

/// <summary>
/// Embedded Relational &amp; Time-Series Historian powered by BangDB (github.com/knoxxr/bangdb)
/// using single-file B+Tree + Write-Ahead Logging (WAL) durability, optional loopback Web Console
/// &amp; /v1 BangDB Manager API, and automatic ephemeral fallback when storageRoot is null.
/// </summary>
public sealed class BangDbHistorianDb : IDisposable
{
    private readonly Lock _sync = new();
    private Process? _proc;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private bool _disposed;

    // Fast in-memory fallback when storageRoot is null (stateless qualification runs)
    private readonly List<CycleSpcSample> _memSamples = [];
    private readonly List<LotHistorySummary> _memLots = [];
    private readonly List<FdcAnomalyRecord> _memAnomalies = [];
    private readonly List<UnitGenealogyRecord> _memGenealogy = [];
    private long _memSeq;

    public string BackendEngine { get; private set; } = "In-Memory Ephemeral Store";
    public string? DatabaseFilePath { get; }
    public string? WebConsoleUrl { get; private set; }
    public string? WireTcpAddress { get; private set; }
    public bool IsBangDbActive => _proc is { HasExited: false } && _stdin is not null && _stdout is not null;

    public BangDbHistorianDb(string? storageRoot, bool enableNetworkEndpoints = false)
    {
        if (string.IsNullOrWhiteSpace(storageRoot))
        {
            return;
        }

        string targetDbSpec;
        if (storageRoot.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            targetDbSpec = ":memory:";
            DatabaseFilePath = null;
        }
        else
        {
            var dir = Path.Combine(storageRoot, "historian");
            Directory.CreateDirectory(dir);
            DatabaseFilePath = Path.Combine(dir, "factory_historian.bangdb");
            targetDbSpec = DatabaseFilePath;
        }

        TryInitializeBangDb(targetDbSpec, enableNetworkEndpoints);
    }

    private void TryInitializeBangDb(string dbSpec, bool enableNetworkEndpoints)
    {
        var exePath = ResolveBangDbExecutable();
        if (exePath is null)
        {
            BackendEngine = "In-Memory Fallback (bangdb_historian.exe not found)";
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            };
            psi.ArgumentList.Add("-db");
            psi.ArgumentList.Add(dbSpec);
            if (enableNetworkEndpoints)
            {
                var netCfg = ServerNetworkBindResolver.Resolve();
                psi.ArgumentList.Add("-http");
                psi.ArgumentList.Add($"{netCfg.BangDbBindHost}:{netCfg.BangDbHttpPort}");
                psi.ArgumentList.Add("-listen");
                psi.ArgumentList.Add($"{netCfg.BangDbBindHost}:{netCfg.BangDbWirePort}");
            }

            var proc = Process.Start(psi);
            if (proc is null)
            {
                BackendEngine = "In-Memory Fallback (Failed to start BangDB process)";
                return;
            }

            // Drain stderr asynchronously to prevent pipe buffer deadlocks
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginErrorReadLine();

            var handshakeLine = proc.StandardOutput.ReadLine();
            if (string.IsNullOrWhiteSpace(handshakeLine))
            {
                SafeTerminate(proc);
                BackendEngine = "In-Memory Fallback (Empty BangDB handshake)";
                return;
            }

            using var doc = JsonDocument.Parse(handshakeLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var errEl) ? errEl.GetString() : "unknown";
                SafeTerminate(proc);
                BackendEngine = $"In-Memory Fallback (BangDB open error: {err})";
                return;
            }

            _proc = proc;
            _stdin = proc.StandardInput;
            _stdout = proc.StandardOutput;

            var ver = root.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "0.7" : "0.7";
            // Keep concise version e.g. "0.7.73 (ed8e7bd)"
            var commaIdx = ver.IndexOf(',', StringComparison.Ordinal);
            if (commaIdx > 0 && ver.EndsWith(')'))
            {
                ver = ver[..commaIdx] + ")";
            }

            WebConsoleUrl = root.TryGetProperty("httpUrl", out var httpEl) && !string.IsNullOrWhiteSpace(httpEl.GetString())
                ? httpEl.GetString()
                : null;
            WireTcpAddress = root.TryGetProperty("tcpAddr", out var tcpEl) && !string.IsNullOrWhiteSpace(tcpEl.GetString())
                ? tcpEl.GetString()
                : null;

            InitializeSchema();

            var modeTag = dbSpec == ":memory:" ? "In-Memory Engine" : "B+Tree WAL";
            BackendEngine = $"BangDB v{ver} ({modeTag})";
        }
        catch (Exception ex)
        {
            CleanupHandlesUnsafe();
            BackendEngine = $"In-Memory Fallback ({ex.GetType().Name})";
        }
    }

    private static string? ResolveBangDbExecutable()
    {
        var exeName = OperatingSystem.IsWindows() ? "bangdb_historian.exe" : "bangdb_historian";
        var direct = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(direct))
        {
            return direct;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
        {
            var repoCandidate = Path.Combine(dir.FullName, "src", "bangdb", "bin", exeName);
            if (File.Exists(repoCandidate))
            {
                return repoCandidate;
            }
        }

        return null;
    }

    private void InitializeSchema()
    {
        const string ddl = """
            CREATE TABLE IF NOT EXISTS cycle_spc_samples (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_utc TEXT NOT NULL,
                equipment_id TEXT NOT NULL,
                recipe_id TEXT NOT NULL,
                lot_seq INTEGER NOT NULL,
                cycle_tact_ms REAL NOT NULL,
                vision_dx_mm REAL NOT NULL,
                vision_dy_mm REAL NOT NULL,
                vision_dtheta_deg REAL NOT NULL,
                bond_z_pos_mm REAL NOT NULL,
                peak_vacuum_kpa REAL NOT NULL,
                servo_torque_pct REAL NOT NULL,
                vibration_rms_g REAL NOT NULL,
                verdict TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_spc_equip_id ON cycle_spc_samples(equipment_id, id);

            CREATE TABLE IF NOT EXISTS lot_summaries (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_utc TEXT NOT NULL,
                equipment_id TEXT NOT NULL,
                recipe_id TEXT NOT NULL,
                target_qty INTEGER NOT NULL,
                completed_qty INTEGER NOT NULL,
                avg_tact_ms REAL NOT NULL,
                uph REAL NOT NULL,
                cpk_vision REAL NOT NULL,
                fdc_health_score REAL NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_lot_equip_id ON lot_summaries(equipment_id, id);

            CREATE TABLE IF NOT EXISTS fdc_anomaly_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_utc TEXT NOT NULL,
                equipment_id TEXT NOT NULL,
                parameter_name TEXT NOT NULL,
                observed_val REAL NOT NULL,
                baseline_mean REAL NOT NULL,
                z_score REAL NOT NULL,
                ewma_val REAL NOT NULL,
                severity TEXT NOT NULL,
                rule_violated TEXT NOT NULL,
                diagnosis TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_fdc_equip_id ON fdc_anomaly_events(equipment_id, id);

            CREATE TABLE IF NOT EXISTS unit_genealogy_records (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                unit_serial_id TEXT NOT NULL,
                carrier_id TEXT NOT NULL,
                lot_id TEXT NOT NULL,
                substrate_coord TEXT NOT NULL,
                equipment_id TEXT NOT NULL,
                recipe_id TEXT NOT NULL,
                ts_utc TEXT NOT NULL,
                raw_vision_dx_mm REAL NOT NULL,
                raw_vision_dy_mm REAL NOT NULL,
                applied_r2r_x_um REAL NOT NULL,
                applied_r2r_y_um REAL NOT NULL,
                residual_err_um REAL NOT NULL,
                bond_tact_ms REAL NOT NULL,
                peak_vacuum_kpa REAL NOT NULL,
                servo_torque_pct REAL NOT NULL,
                verdict TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_genealogy_serial ON unit_genealogy_records(unit_serial_id);
            CREATE INDEX IF NOT EXISTS idx_genealogy_equip_id ON unit_genealogy_records(equipment_id, id);
            """;

        ExecNonQuery(ddl);
    }

    public long InsertCycleSample(CycleSpcSample sample)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                var assigned = sample with { Id = ++_memSeq };
                _memSamples.Add(assigned);
                if (_memSamples.Count > 2000) _memSamples.RemoveAt(0);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO cycle_spc_samples
                (ts_utc, equipment_id, recipe_id, lot_seq, cycle_tact_ms, vision_dx_mm, vision_dy_mm, vision_dtheta_deg, bond_z_pos_mm, peak_vacuum_kpa, servo_torque_pct, vibration_rms_g, verdict)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """;

            return ExecInsert(sql, [
                sample.TimestampUtc.ToString("O"),
                sample.EquipmentId,
                sample.RecipeId,
                sample.LotSeq,
                sample.CycleTactMs,
                sample.VisionDxMm,
                sample.VisionDyMm,
                sample.VisionDThetaDeg,
                sample.BondZPosMm,
                sample.PeakVacuumKpa,
                sample.ServoTorquePct,
                sample.VibrationRmsG,
                sample.Verdict
            ]);
        }
    }

    public long InsertLotSummary(LotHistorySummary lot)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                var assigned = lot with { Id = ++_memSeq };
                _memLots.Add(assigned);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO lot_summaries
                (ts_utc, equipment_id, recipe_id, target_qty, completed_qty, avg_tact_ms, uph, cpk_vision, fdc_health_score)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                """;

            return ExecInsert(sql, [
                lot.TimestampUtc.ToString("O"),
                lot.EquipmentId,
                lot.RecipeId,
                lot.TargetQty,
                lot.CompletedQty,
                lot.AvgTactMs,
                lot.EstimatedUph,
                lot.VisionCpk,
                lot.FdcHealthScore
            ]);
        }
    }

    public long InsertFdcAnomaly(FdcAnomalyRecord anomaly)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                var assigned = anomaly with { Id = ++_memSeq };
                _memAnomalies.Add(assigned);
                if (_memAnomalies.Count > 500) _memAnomalies.RemoveAt(0);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO fdc_anomaly_events
                (ts_utc, equipment_id, parameter_name, observed_val, baseline_mean, z_score, ewma_val, severity, rule_violated, diagnosis)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """;

            return ExecInsert(sql, [
                anomaly.TimestampUtc.ToString("O"),
                anomaly.EquipmentId,
                anomaly.ParameterName,
                anomaly.ObservedValue,
                anomaly.BaselineMean,
                anomaly.ZScore,
                anomaly.EwmaValue,
                anomaly.Severity,
                anomaly.RuleViolated,
                anomaly.Diagnosis
            ]);
        }
    }

    /// <summary>
    /// Queries chronological SPC samples (oldest -&gt; newest) for the given equipment up to <paramref name="limit"/>.
    /// </summary>
    public IReadOnlyList<CycleSpcSample> QueryRecentSpcSamples(string equipmentId, int limit = 80)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                return _memSamples
                    .Where(s => s.EquipmentId.Equals(equipmentId, StringComparison.OrdinalIgnoreCase))
                    .TakeLast(limit)
                    .ToList();
            }

            const string sql = """
                SELECT id, ts_utc, equipment_id, recipe_id, lot_seq, cycle_tact_ms, vision_dx_mm, vision_dy_mm, vision_dtheta_deg, bond_z_pos_mm, peak_vacuum_kpa, servo_torque_pct, vibration_rms_g, verdict
                FROM cycle_spc_samples
                WHERE equipment_id = ?
                ORDER BY id DESC
                LIMIT ?
                """;

            using var doc = SendCommand("query", sql, [equipmentId, limit]);
            var rowsEl = doc.RootElement.GetProperty("rows");
            var list = new List<CycleSpcSample>(rowsEl.GetArrayLength());
            foreach (var r in rowsEl.EnumerateArray())
            {
                DateTime.TryParse(GetStr(r[1]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts);
                list.Add(new CycleSpcSample(
                    GetInt64(r[0]),
                    ts,
                    GetStr(r[2]),
                    GetStr(r[3]),
                    (int)GetInt64(r[4]),
                    GetDouble(r[5]),
                    GetDouble(r[6]),
                    GetDouble(r[7]),
                    GetDouble(r[8]),
                    GetDouble(r[9]),
                    GetDouble(r[10]),
                    GetDouble(r[11]),
                    GetDouble(r[12]),
                    GetStr(r[13])));
            }

            list.Reverse(); // Chronological oldest -> newest for control charts
            return list;
        }
    }

    public IReadOnlyList<LotHistorySummary> QueryRecentLots(string equipmentId, int limit = 25)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                return _memLots
                    .Where(l => l.EquipmentId.Equals(equipmentId, StringComparison.OrdinalIgnoreCase))
                    .TakeLast(limit)
                    .Reverse()
                    .ToList();
            }

            const string sql = """
                SELECT id, ts_utc, equipment_id, recipe_id, target_qty, completed_qty, avg_tact_ms, uph, cpk_vision, fdc_health_score
                FROM lot_summaries
                WHERE equipment_id = ?
                ORDER BY id DESC
                LIMIT ?
                """;

            using var doc = SendCommand("query", sql, [equipmentId, limit]);
            var rowsEl = doc.RootElement.GetProperty("rows");
            var list = new List<LotHistorySummary>(rowsEl.GetArrayLength());
            foreach (var r in rowsEl.EnumerateArray())
            {
                DateTime.TryParse(GetStr(r[1]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts);
                list.Add(new LotHistorySummary(
                    GetInt64(r[0]),
                    ts,
                    GetStr(r[2]),
                    GetStr(r[3]),
                    (int)GetInt64(r[4]),
                    (int)GetInt64(r[5]),
                    GetDouble(r[6]),
                    GetDouble(r[7]),
                    GetDouble(r[8]),
                    GetDouble(r[9])));
            }
            return list;
        }
    }

    public IReadOnlyList<FdcAnomalyRecord> QueryRecentAnomalies(string equipmentId, int limit = 30)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                return _memAnomalies
                    .Where(a => a.EquipmentId.Equals(equipmentId, StringComparison.OrdinalIgnoreCase))
                    .TakeLast(limit)
                    .Reverse()
                    .ToList();
            }

            const string sql = """
                SELECT id, ts_utc, equipment_id, parameter_name, observed_val, baseline_mean, z_score, ewma_val, severity, rule_violated, diagnosis
                FROM fdc_anomaly_events
                WHERE equipment_id = ?
                ORDER BY id DESC
                LIMIT ?
                """;

            using var doc = SendCommand("query", sql, [equipmentId, limit]);
            var rowsEl = doc.RootElement.GetProperty("rows");
            var list = new List<FdcAnomalyRecord>(rowsEl.GetArrayLength());
            foreach (var r in rowsEl.EnumerateArray())
            {
                DateTime.TryParse(GetStr(r[1]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts);
                list.Add(new FdcAnomalyRecord(
                    GetInt64(r[0]),
                    ts,
                    GetStr(r[2]),
                    GetStr(r[3]),
                    GetDouble(r[4]),
                    GetDouble(r[5]),
                    GetDouble(r[6]),
                    GetDouble(r[7]),
                    GetStr(r[8]),
                    GetStr(r[9]),
                    GetStr(r[10])));
            }
            return list;
        }
    }

    public (long TotalSpcRows, long TotalLotRows, long TotalFdcRows, long DbFileSizeBytes) GetStorageDiagnostics()
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                return (_memSamples.Count, _memLots.Count, _memAnomalies.Count, 0);
            }

            const string countSql = """
                SELECT
                    (SELECT COUNT(*) FROM cycle_spc_samples),
                    (SELECT COUNT(*) FROM lot_summaries),
                    (SELECT COUNT(*) FROM fdc_anomaly_events)
                """;

            using var doc = SendCommand("query", countSql, null);
            var rowsEl = doc.RootElement.GetProperty("rows");
            long spc = 0, lots = 0, fdc = 0;
            if (rowsEl.GetArrayLength() > 0)
            {
                var first = rowsEl[0];
                spc = GetInt64(first[0]);
                lots = GetInt64(first[1]);
                fdc = GetInt64(first[2]);
            }

            long size = 0;
            if (DatabaseFilePath is not null)
            {
                if (File.Exists(DatabaseFilePath))
                {
                    size += new FileInfo(DatabaseFilePath).Length;
                }
                var walPath = DatabaseFilePath + "-wal";
                if (File.Exists(walPath))
                {
                    size += new FileInfo(walPath).Length;
                }
            }

            return (spc, lots, fdc, size);
        }
    }

    public BangDbRuntimeDiagnostics GetBangDbRuntimeDiagnostics()
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                return new BangDbRuntimeDiagnostics(0, "ephemeral", null, null, 0, 0);
            }

            using var doc = SendRawCommand(new { op = "stats" });
            var root = doc.RootElement;
            var seq = root.TryGetProperty("seq", out var seqEl) ? seqEl.GetUInt64() : 0UL;
            var integrity = root.TryGetProperty("integrity", out var intEl) ? intEl.GetString() ?? "ok" : "ok";
            long walBytes = 0;
            ulong commits = 0;
            if (root.TryGetProperty("stats", out var statsEl) && statsEl.ValueKind == JsonValueKind.Object)
            {
                if (statsEl.TryGetProperty("WALBytes", out var wb)) walBytes = wb.GetInt64();
                if (statsEl.TryGetProperty("Commits", out var cm)) commits = cm.GetUInt64();
            }

            return new BangDbRuntimeDiagnostics(seq, integrity, WebConsoleUrl, WireTcpAddress, walBytes, commits);
        }
    }

    public string ExportSpcSamplesCsv(string equipmentId, int limit = 500)
    {
        lock (_sync)
        {
            if (IsBangDbActive)
            {
                const string sql = """
                    SELECT
                        id AS Id,
                        ts_utc AS TimestampUtc,
                        equipment_id AS EquipmentId,
                        recipe_id AS RecipeId,
                        lot_seq AS LotSeq,
                        cycle_tact_ms AS CycleTactMs,
                        vision_dx_mm AS VisionDxMm,
                        vision_dy_mm AS VisionDyMm,
                        vision_dtheta_deg AS VisionDThetaDeg,
                        bond_z_pos_mm AS BondZPosMm,
                        peak_vacuum_kpa AS PeakVacuumKpa,
                        servo_torque_pct AS ServoTorquePct,
                        vibration_rms_g AS VibrationRmsG,
                        verdict AS Verdict
                    FROM (
                        SELECT * FROM cycle_spc_samples
                        WHERE equipment_id = ?
                        ORDER BY id DESC
                        LIMIT ?
                    ) AS recent_spc
                    ORDER BY Id ASC
                    """;

                using var doc = SendCommand("export_csv", sql, [equipmentId, limit]);
                var csvBody = doc.RootElement.TryGetProperty("csv", out var csvEl) ? csvEl.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(csvBody))
                {
                    return MeasuredValue.BlankOutInCsv(csvBody);
                }
            }
        }

        var rows = QueryRecentSpcSamples(equipmentId, limit);
        var sb = new StringBuilder();
        sb.AppendLine("Id,TimestampUtc,EquipmentId,RecipeId,LotSeq,CycleTactMs,VisionDxMm,VisionDyMm,VisionDThetaDeg,BondZPosMm,PeakVacuumKpa,ServoTorquePct,VibrationRmsG,Verdict");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Id},{r.TimestampUtc:O},{r.EquipmentId},{r.RecipeId},{r.LotSeq},{r.CycleTactMs:F1},{r.VisionDxMm:F4},{r.VisionDyMm:F4},{r.VisionDThetaDeg:F3},{r.BondZPosMm:F2},{r.PeakVacuumKpa:F2},{r.ServoTorquePct:F2},{r.VibrationRmsG:F4},{r.Verdict}"));
        }
        return MeasuredValue.BlankOutInCsv(sb.ToString());
    }

    public long InsertUnitGenealogy(UnitGenealogyRecord rec)
    {
        lock (_sync)
        {
            if (!IsBangDbActive)
            {
                var assigned = rec with { Id = ++_memSeq };
                _memGenealogy.Add(assigned);
                if (_memGenealogy.Count > 2000) _memGenealogy.RemoveAt(0);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO unit_genealogy_records
                (unit_serial_id, carrier_id, lot_id, substrate_coord, equipment_id, recipe_id, ts_utc, raw_vision_dx_mm, raw_vision_dy_mm, applied_r2r_x_um, applied_r2r_y_um, residual_err_um, bond_tact_ms, peak_vacuum_kpa, servo_torque_pct, verdict)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """;

            return ExecInsert(sql, [
                rec.UnitSerialId,
                rec.CarrierId,
                rec.LotId,
                rec.SubstrateCoord,
                rec.EquipmentId,
                rec.RecipeId,
                rec.TimestampUtc.ToString("O"),
                rec.RawVisionDxMm,
                rec.RawVisionDyMm,
                rec.AppliedR2ROffsetXUm,
                rec.AppliedR2ROffsetYUm,
                rec.ResidualErrorUm,
                rec.BondTactMs,
                rec.PeakVacuumKpa,
                rec.ServoTorquePct,
                rec.Verdict
            ]);
        }
    }

    public IReadOnlyList<UnitGenealogyRecord> QueryUnitGenealogy(string equipmentId, string? searchQuery = null, int limit = 60)
    {
        lock (_sync)
        {
            var q = (searchQuery ?? "").Trim();
            if (!IsBangDbActive)
            {
                return _memGenealogy
                    .Where(r => r.EquipmentId.Equals(equipmentId, StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrEmpty(q) ||
                                 r.UnitSerialId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 r.CarrierId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 r.LotId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 r.SubstrateCoord.Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(r => r.Id)
                    .Take(limit)
                    .ToList();
            }

            string sql;
            object?[] args;
            if (string.IsNullOrEmpty(q))
            {
                sql = """
                    SELECT id, unit_serial_id, carrier_id, lot_id, substrate_coord, equipment_id, recipe_id, ts_utc, raw_vision_dx_mm, raw_vision_dy_mm, applied_r2r_x_um, applied_r2r_y_um, residual_err_um, bond_tact_ms, peak_vacuum_kpa, servo_torque_pct, verdict
                    FROM unit_genealogy_records
                    WHERE equipment_id = ?
                    ORDER BY id DESC
                    LIMIT ?
                    """;
                args = [equipmentId, limit];
            }
            else
            {
                var pattern = $"%{q}%";
                sql = """
                    SELECT id, unit_serial_id, carrier_id, lot_id, substrate_coord, equipment_id, recipe_id, ts_utc, raw_vision_dx_mm, raw_vision_dy_mm, applied_r2r_x_um, applied_r2r_y_um, residual_err_um, bond_tact_ms, peak_vacuum_kpa, servo_torque_pct, verdict
                    FROM unit_genealogy_records
                    WHERE equipment_id = ?
                      AND (unit_serial_id LIKE ? OR carrier_id LIKE ? OR lot_id LIKE ? OR substrate_coord LIKE ?)
                    ORDER BY id DESC
                    LIMIT ?
                    """;
                args = [equipmentId, pattern, pattern, pattern, pattern, limit];
            }

            using var doc = SendCommand("query", sql, args);
            var rowsEl = doc.RootElement.GetProperty("rows");
            var list = new List<UnitGenealogyRecord>(rowsEl.GetArrayLength());
            foreach (var r in rowsEl.EnumerateArray())
            {
                DateTime.TryParse(GetStr(r[7]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts);
                list.Add(new UnitGenealogyRecord(
                    GetInt64(r[0]),
                    GetStr(r[1]),
                    GetStr(r[2]),
                    GetStr(r[3]),
                    GetStr(r[4]),
                    GetStr(r[5]),
                    GetStr(r[6]),
                    ts,
                    GetDouble(r[8]),
                    GetDouble(r[9]),
                    GetDouble(r[10]),
                    GetDouble(r[11]),
                    GetDouble(r[12]),
                    GetDouble(r[13]),
                    GetDouble(r[14]),
                    GetDouble(r[15]),
                    GetStr(r[16])));
            }
            return list;
        }
    }

    public string ExportUnitGenealogyCsv(string equipmentId, int limit = 500)
    {
        var rows = QueryUnitGenealogy(equipmentId, null, limit);
        var sb = new StringBuilder();
        sb.AppendLine("Id,UnitSerialId,CarrierId,LotId,SubstrateCoord,EquipmentId,RecipeId,TimestampUtc,RawVisionDxMm,RawVisionDyMm,AppliedR2ROffsetXUm,AppliedR2ROffsetYUm,ResidualErrorUm,BondTactMs,PeakVacuumKpa,ServoTorquePct,Verdict");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Id},{r.UnitSerialId},{r.CarrierId},{r.LotId},{r.SubstrateCoord},{r.EquipmentId},{r.RecipeId},{r.TimestampUtc:O},{r.RawVisionDxMm:F4},{r.RawVisionDyMm:F4},{r.AppliedR2ROffsetXUm:F2},{r.AppliedR2ROffsetYUm:F2},{r.ResidualErrorUm:F2},{r.BondTactMs:F1},{r.PeakVacuumKpa:F2},{r.ServoTorquePct:F2},{r.Verdict}"));
        }
        return MeasuredValue.BlankOutInCsv(sb.ToString());
    }

    private void ExecNonQuery(string sql, object?[]? args = null)
    {
        using var _ = SendCommand("exec", sql, args);
    }

    private long ExecInsert(string sql, object?[] args)
    {
        using var doc = SendCommand("exec", sql, args);
        return doc.RootElement.TryGetProperty("lastInsertId", out var idEl) ? idEl.GetInt64() : 0;
    }

    private JsonDocument SendCommand(string op, string sql, object?[]? args) =>
        SendRawCommand(new { op, sql, args });

    private JsonDocument SendRawCommand(object payload)
    {
        if (!IsBangDbActive)
        {
            throw new InvalidOperationException("BangDB historian process is not active.");
        }

        var json = JsonSerializer.Serialize(payload);
        _stdin!.WriteLine(json);
        _stdin.Flush();

        var line = _stdout!.ReadLine();
        if (string.IsNullOrWhiteSpace(line))
        {
            throw new InvalidOperationException("BangDB historian closed unexpected stdout pipe.");
        }

        var doc = JsonDocument.Parse(line);
        if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
        {
            var errMsg = doc.RootElement.TryGetProperty("error", out var errEl)
                ? errEl.GetString()
                : "Unknown BangDB error";
            doc.Dispose();
            throw new InvalidOperationException($"BangDB error: {errMsg}");
        }

        return doc;
    }

    private static string GetStr(JsonElement el) =>
        el.ValueKind == JsonValueKind.Null ? "" : el.ToString();

    private static long GetInt64(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number when el.TryGetInt64(out var i) => i,
        JsonValueKind.Number => (long)el.GetDouble(),
        JsonValueKind.String when long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) => s,
        _ => 0L
    };

    private static double GetDouble(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number => el.GetDouble(),
        JsonValueKind.String when double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0.0
    };

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupHandlesUnsafe();
        }
    }

    private void CleanupHandlesUnsafe()
    {
        if (_proc is not null)
        {
            try
            {
                if (!_proc.HasExited && _stdin is not null)
                {
                    _stdin.WriteLine("{\"op\":\"close\"}");
                    _stdin.Flush();
                    _stdin.Close();
                    _ = _stdout?.ReadLine();
                }
            }
            catch
            {
                // Ignore broken pipe during shutdown
            }

            SafeTerminate(_proc);
        }

        _stdin = null;
        _stdout = null;
        _proc = null;
    }

    private static void SafeTerminate(Process proc)
    {
        try
        {
            if (!proc.HasExited && !proc.WaitForExit(3000))
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1000);
            }
        }
        catch
        {
            // Ignore exit race
        }
        finally
        {
            proc.Dispose();
        }
    }
}
