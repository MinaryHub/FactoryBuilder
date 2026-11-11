using System.Runtime.InteropServices;
using System.Text;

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

/// <summary>
/// Zero-NuGet Embedded Relational Time-Series Historian powered by OS Native SQLite3 (winsqlite3.dll / libsqlite3)
/// in Write-Ahead Logging (WAL) mode, with automatic in-memory fallback when running in ephemeral/stateless mode.
/// </summary>
public sealed class NativeSqliteHistorianDb : IDisposable
{
    private const int SQLITE_OK = 0;
    private const int SQLITE_ROW = 100;
    private const int SQLITE_DONE = 101;
    private static readonly IntPtr SQLITE_TRANSIENT = new(-1);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteOpen(IntPtr filenameUtf8, out IntPtr db);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteClose(IntPtr db);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteBusyTimeout(IntPtr db, int ms);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteExec(IntPtr db, IntPtr sqlUtf8, IntPtr callback, IntPtr arg, out IntPtr errMsg);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void FnSqliteFree(IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqlitePrepareV2(IntPtr db, IntPtr sqlUtf8, int nByte, out IntPtr stmt, out IntPtr tail);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteBindInt64(IntPtr stmt, int index, long value);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteBindDouble(IntPtr stmt, int index, double value);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteBindText(IntPtr stmt, int index, IntPtr utf8Val, int nByte, IntPtr destructor);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteStep(IntPtr stmt);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate long FnSqliteColumnInt64(IntPtr stmt, int iCol);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate double FnSqliteColumnDouble(IntPtr stmt, int iCol);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr FnSqliteColumnText(IntPtr stmt, int iCol);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int FnSqliteFinalize(IntPtr stmt);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr FnSqliteErrmsg(IntPtr db);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate long FnSqliteLastInsertRowId(IntPtr db);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr FnSqliteLibVersion();

    private readonly Lock _sync = new();
    private IntPtr _libHandle;
    private IntPtr _dbHandle;

    private FnSqliteOpen? _open;
    private FnSqliteClose? _close;
    private FnSqliteBusyTimeout? _busyTimeout;
    private FnSqliteExec? _exec;
    private FnSqliteFree? _free;
    private FnSqlitePrepareV2? _prepare;
    private FnSqliteBindInt64? _bindInt64;
    private FnSqliteBindDouble? _bindDouble;
    private FnSqliteBindText? _bindText;
    private FnSqliteStep? _step;
    private FnSqliteColumnInt64? _colInt64;
    private FnSqliteColumnDouble? _colDouble;
    private FnSqliteColumnText? _colText;
    private FnSqliteFinalize? _finalize;
    private FnSqliteErrmsg? _errmsg;
    private FnSqliteLastInsertRowId? _lastRowId;
    private FnSqliteLibVersion? _libVersion;

    // Fallback in-memory lists when storageRoot is null
    private readonly List<CycleSpcSample> _memSamples = [];
    private readonly List<LotHistorySummary> _memLots = [];
    private readonly List<FdcAnomalyRecord> _memAnomalies = [];
    private long _memSeq;

    public string BackendEngine { get; private set; } = "In-Memory Ephemeral Store";
    public string? DatabaseFilePath { get; }
    public bool IsNativeSqliteActive => _dbHandle != IntPtr.Zero;

    public NativeSqliteHistorianDb(string? storageRoot)
    {
        if (!string.IsNullOrWhiteSpace(storageRoot))
        {
            var dir = Path.Combine(storageRoot, "historian");
            Directory.CreateDirectory(dir);
            DatabaseFilePath = Path.Combine(dir, "factory_historian.db");
            TryInitializeNativeSqlite(DatabaseFilePath);
        }
    }

    private void TryInitializeNativeSqlite(string dbPath)
    {
        foreach (var candidate in new[] { "winsqlite3.dll", "sqlite3.dll", "libsqlite3.so.0", "libsqlite3.dylib" })
        {
            if (!NativeLibrary.TryLoad(candidate, out var h)) continue;

            _libHandle = h;
            _open = Bind<FnSqliteOpen>(h, "sqlite3_open");
            _close = Bind<FnSqliteClose>(h, "sqlite3_close_v2") ?? Bind<FnSqliteClose>(h, "sqlite3_close");
            _busyTimeout = Bind<FnSqliteBusyTimeout>(h, "sqlite3_busy_timeout");
            _exec = Bind<FnSqliteExec>(h, "sqlite3_exec");
            _free = Bind<FnSqliteFree>(h, "sqlite3_free");
            _prepare = Bind<FnSqlitePrepareV2>(h, "sqlite3_prepare_v2");
            _bindInt64 = Bind<FnSqliteBindInt64>(h, "sqlite3_bind_int64");
            _bindDouble = Bind<FnSqliteBindDouble>(h, "sqlite3_bind_double");
            _bindText = Bind<FnSqliteBindText>(h, "sqlite3_bind_text");
            _step = Bind<FnSqliteStep>(h, "sqlite3_step");
            _colInt64 = Bind<FnSqliteColumnInt64>(h, "sqlite3_column_int64");
            _colDouble = Bind<FnSqliteColumnDouble>(h, "sqlite3_column_double");
            _colText = Bind<FnSqliteColumnText>(h, "sqlite3_column_text");
            _finalize = Bind<FnSqliteFinalize>(h, "sqlite3_finalize");
            _errmsg = Bind<FnSqliteErrmsg>(h, "sqlite3_errmsg");
            _lastRowId = Bind<FnSqliteLastInsertRowId>(h, "sqlite3_last_insert_rowid");
            _libVersion = Bind<FnSqliteLibVersion>(h, "sqlite3_libversion");

            if (_open is not null && _exec is not null && _prepare is not null)
            {
                var pathPtr = AllocNullTerminatedUtf8(dbPath);
                try
                {
                    var rc = _open(pathPtr, out _dbHandle);
                    if (rc == SQLITE_OK && _dbHandle != IntPtr.Zero)
                    {
                        _busyTimeout?.Invoke(_dbHandle, 3000);
                        var ver = _libVersion is not null ? Marshal.PtrToStringUTF8(_libVersion()) ?? "3.x" : "3.x";
                        BackendEngine = $"Native SQLite {ver} ({candidate} WAL Mode)";
                        InitializeSchema();
                        return;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pathPtr);
                }
            }
        }
    }

    private static T? Bind<T>(IntPtr handle, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(handle, name, out var ptr)
            ? Marshal.GetDelegateForFunctionPointer<T>(ptr)
            : null;

    private void InitializeSchema()
    {
        const string ddl = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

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
            CREATE INDEX IF NOT EXISTS idx_spc_equip_id ON cycle_spc_samples(equipment_id, id DESC);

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
            CREATE INDEX IF NOT EXISTS idx_lot_equip_id ON lot_summaries(equipment_id, id DESC);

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
            CREATE INDEX IF NOT EXISTS idx_fdc_equip_id ON fdc_anomaly_events(equipment_id, id DESC);
            """;

        ExecNonQuery(ddl);
    }

    public long InsertCycleSample(CycleSpcSample sample)
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
            {
                var assigned = sample with { Id = ++_memSeq };
                _memSamples.Add(assigned);
                if (_memSamples.Count > 2000) _memSamples.RemoveAt(0);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO cycle_spc_samples
                (ts_utc, equipment_id, recipe_id, lot_seq, cycle_tact_ms, vision_dx_mm, vision_dy_mm, vision_dtheta_deg, bond_z_pos_mm, peak_vacuum_kpa, servo_torque_pct, vibration_rms_g, verdict)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13);
                """;

            var stmt = Prepare(sql);
            try
            {
                BindText(stmt, 1, sample.TimestampUtc.ToString("O"));
                BindText(stmt, 2, sample.EquipmentId);
                BindText(stmt, 3, sample.RecipeId);
                _bindInt64!(stmt, 4, sample.LotSeq);
                _bindDouble!(stmt, 5, sample.CycleTactMs);
                _bindDouble!(stmt, 6, sample.VisionDxMm);
                _bindDouble!(stmt, 7, sample.VisionDyMm);
                _bindDouble!(stmt, 8, sample.VisionDThetaDeg);
                _bindDouble!(stmt, 9, sample.BondZPosMm);
                _bindDouble!(stmt, 10, sample.PeakVacuumKpa);
                _bindDouble!(stmt, 11, sample.ServoTorquePct);
                _bindDouble!(stmt, 12, sample.VibrationRmsG);
                BindText(stmt, 13, sample.Verdict);

                var rc = _step!(stmt);
                if (rc != SQLITE_DONE)
                {
                    throw new InvalidOperationException($"SQLite insert cycle_spc_samples failed ({rc}): {GetLastError()}");
                }
                return _lastRowId?.Invoke(_dbHandle) ?? 0;
            }
            finally
            {
                _finalize!(stmt);
            }
        }
    }

    public long InsertLotSummary(LotHistorySummary lot)
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
            {
                var assigned = lot with { Id = ++_memSeq };
                _memLots.Add(assigned);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO lot_summaries
                (ts_utc, equipment_id, recipe_id, target_qty, completed_qty, avg_tact_ms, uph, cpk_vision, fdc_health_score)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9);
                """;

            var stmt = Prepare(sql);
            try
            {
                BindText(stmt, 1, lot.TimestampUtc.ToString("O"));
                BindText(stmt, 2, lot.EquipmentId);
                BindText(stmt, 3, lot.RecipeId);
                _bindInt64!(stmt, 4, lot.TargetQty);
                _bindInt64!(stmt, 5, lot.CompletedQty);
                _bindDouble!(stmt, 6, lot.AvgTactMs);
                _bindDouble!(stmt, 7, lot.EstimatedUph);
                _bindDouble!(stmt, 8, lot.VisionCpk);
                _bindDouble!(stmt, 9, lot.FdcHealthScore);

                _step!(stmt);
                return _lastRowId?.Invoke(_dbHandle) ?? 0;
            }
            finally
            {
                _finalize!(stmt);
            }
        }
    }

    public long InsertFdcAnomaly(FdcAnomalyRecord anomaly)
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
            {
                var assigned = anomaly with { Id = ++_memSeq };
                _memAnomalies.Add(assigned);
                if (_memAnomalies.Count > 500) _memAnomalies.RemoveAt(0);
                return assigned.Id;
            }

            const string sql = """
                INSERT INTO fdc_anomaly_events
                (ts_utc, equipment_id, parameter_name, observed_val, baseline_mean, z_score, ewma_val, severity, rule_violated, diagnosis)
                VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);
                """;

            var stmt = Prepare(sql);
            try
            {
                BindText(stmt, 1, anomaly.TimestampUtc.ToString("O"));
                BindText(stmt, 2, anomaly.EquipmentId);
                BindText(stmt, 3, anomaly.ParameterName);
                _bindDouble!(stmt, 4, anomaly.ObservedValue);
                _bindDouble!(stmt, 5, anomaly.BaselineMean);
                _bindDouble!(stmt, 6, anomaly.ZScore);
                _bindDouble!(stmt, 7, anomaly.EwmaValue);
                BindText(stmt, 8, anomaly.Severity);
                BindText(stmt, 9, anomaly.RuleViolated);
                BindText(stmt, 10, anomaly.Diagnosis);

                _step!(stmt);
                return _lastRowId?.Invoke(_dbHandle) ?? 0;
            }
            finally
            {
                _finalize!(stmt);
            }
        }
    }

    /// <summary>
    /// Queries chronological SPC samples (oldest -> newest) for the given equipment up to <paramref name="limit"/>.
    /// </summary>
    public IReadOnlyList<CycleSpcSample> QueryRecentSpcSamples(string equipmentId, int limit = 80)
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
            {
                return _memSamples
                    .Where(s => s.EquipmentId.Equals(equipmentId, StringComparison.OrdinalIgnoreCase))
                    .TakeLast(limit)
                    .ToList();
            }

            const string sql = """
                SELECT id, ts_utc, equipment_id, recipe_id, lot_seq, cycle_tact_ms, vision_dx_mm, vision_dy_mm, vision_dtheta_deg, bond_z_pos_mm, peak_vacuum_kpa, servo_torque_pct, vibration_rms_g, verdict
                FROM cycle_spc_samples
                WHERE equipment_id = ?1
                ORDER BY id DESC
                LIMIT ?2;
                """;

            var list = new List<CycleSpcSample>(limit);
            var stmt = Prepare(sql);
            try
            {
                BindText(stmt, 1, equipmentId);
                _bindInt64!(stmt, 2, limit);

                while (_step!(stmt) == SQLITE_ROW)
                {
                    DateTime.TryParse(ColText(stmt, 1), null, System.Globalization.DateTimeStyles.RoundtripKind, out var ts);
                    list.Add(new CycleSpcSample(
                        _colInt64!(stmt, 0),
                        ts,
                        ColText(stmt, 2),
                        ColText(stmt, 3),
                        (int)_colInt64(stmt, 4),
                        _colDouble!(stmt, 5),
                        _colDouble(stmt, 6),
                        _colDouble(stmt, 7),
                        _colDouble(stmt, 8),
                        _colDouble(stmt, 9),
                        _colDouble(stmt, 10),
                        _colDouble(stmt, 11),
                        _colDouble(stmt, 12),
                        ColText(stmt, 13)));
                }
            }
            finally
            {
                _finalize!(stmt);
            }

            list.Reverse(); // Return oldest -> newest for time-series charting
            return list;
        }
    }

    public IReadOnlyList<LotHistorySummary> QueryRecentLots(string equipmentId, int limit = 25)
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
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
                WHERE equipment_id = ?1
                ORDER BY id DESC
                LIMIT ?2;
                """;

            var list = new List<LotHistorySummary>(limit);
            var stmt = Prepare(sql);
            try
            {
                BindText(stmt, 1, equipmentId);
                _bindInt64!(stmt, 2, limit);

                while (_step!(stmt) == SQLITE_ROW)
                {
                    DateTime.TryParse(ColText(stmt, 1), null, System.Globalization.DateTimeStyles.RoundtripKind, out var ts);
                    list.Add(new LotHistorySummary(
                        _colInt64!(stmt, 0),
                        ts,
                        ColText(stmt, 2),
                        ColText(stmt, 3),
                        (int)_colInt64(stmt, 4),
                        (int)_colInt64(stmt, 5),
                        _colDouble!(stmt, 6),
                        _colDouble(stmt, 7),
                        _colDouble(stmt, 8),
                        _colDouble(stmt, 9)));
                }
            }
            finally
            {
                _finalize!(stmt);
            }
            return list;
        }
    }

    public IReadOnlyList<FdcAnomalyRecord> QueryRecentAnomalies(string equipmentId, int limit = 30)
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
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
                WHERE equipment_id = ?1
                ORDER BY id DESC
                LIMIT ?2;
                """;

            var list = new List<FdcAnomalyRecord>(limit);
            var stmt = Prepare(sql);
            try
            {
                BindText(stmt, 1, equipmentId);
                _bindInt64!(stmt, 2, limit);

                while (_step!(stmt) == SQLITE_ROW)
                {
                    DateTime.TryParse(ColText(stmt, 1), null, System.Globalization.DateTimeStyles.RoundtripKind, out var ts);
                    list.Add(new FdcAnomalyRecord(
                        _colInt64!(stmt, 0),
                        ts,
                        ColText(stmt, 2),
                        ColText(stmt, 3),
                        _colDouble!(stmt, 4),
                        _colDouble(stmt, 5),
                        _colDouble(stmt, 6),
                        _colDouble(stmt, 7),
                        ColText(stmt, 8),
                        ColText(stmt, 9),
                        ColText(stmt, 10)));
                }
            }
            finally
            {
                _finalize!(stmt);
            }
            return list;
        }
    }

    public (long TotalSpcRows, long TotalLotRows, long TotalFdcRows, long DbFileSizeBytes) GetStorageDiagnostics()
    {
        lock (_sync)
        {
            if (!IsNativeSqliteActive)
            {
                return (_memSamples.Count, _memLots.Count, _memAnomalies.Count, 0);
            }

            long spc = QueryScalarInt64("SELECT COUNT(*) FROM cycle_spc_samples;");
            long lots = QueryScalarInt64("SELECT COUNT(*) FROM lot_summaries;");
            long fdc = QueryScalarInt64("SELECT COUNT(*) FROM fdc_anomaly_events;");
            long size = DatabaseFilePath is not null && File.Exists(DatabaseFilePath)
                ? new FileInfo(DatabaseFilePath).Length
                : 0;
            return (spc, lots, fdc, size);
        }
    }

    public string ExportSpcSamplesCsv(string equipmentId, int limit = 500)
    {
        var rows = QueryRecentSpcSamples(equipmentId, limit);
        var sb = new StringBuilder();
        sb.AppendLine("Id,TimestampUtc,EquipmentId,RecipeId,LotSeq,CycleTactMs,VisionDxMm,VisionDyMm,VisionDThetaDeg,BondZPosMm,PeakVacuumKpa,ServoTorquePct,VibrationRmsG,Verdict");
        foreach (var r in rows)
        {
            sb.AppendLine($"{r.Id},{r.TimestampUtc:O},{r.EquipmentId},{r.RecipeId},{r.LotSeq},{r.CycleTactMs:F1},{r.VisionDxMm:F4},{r.VisionDyMm:F4},{r.VisionDThetaDeg:F3},{r.BondZPosMm:F2},{r.PeakVacuumKpa:F2},{r.ServoTorquePct:F2},{r.VibrationRmsG:F4},{r.Verdict}");
        }
        return sb.ToString();
    }

    private long QueryScalarInt64(string sql)
    {
        var stmt = Prepare(sql);
        try
        {
            return _step!(stmt) == SQLITE_ROW ? _colInt64!(stmt, 0) : 0;
        }
        finally
        {
            _finalize!(stmt);
        }
    }

    private void ExecNonQuery(string sql)
    {
        var ptr = AllocNullTerminatedUtf8(sql);
        try
        {
            var rc = _exec!(_dbHandle, ptr, IntPtr.Zero, IntPtr.Zero, out var errPtr);
            if (rc != SQLITE_OK)
            {
                var msg = errPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(errPtr) : GetLastError();
                if (errPtr != IntPtr.Zero) _free?.Invoke(errPtr);
                throw new InvalidOperationException($"SQLite DDL error ({rc}): {msg}");
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private IntPtr Prepare(string sql)
    {
        var utf8 = Encoding.UTF8.GetBytes(sql);
        var ptr = Marshal.AllocCoTaskMem(utf8.Length + 1);
        Marshal.Copy(utf8, 0, ptr, utf8.Length);
        Marshal.WriteByte(ptr, utf8.Length, 0);
        try
        {
            var rc = _prepare!(_dbHandle, ptr, utf8.Length + 1, out var stmt, out _);
            if (rc != SQLITE_OK || stmt == IntPtr.Zero)
            {
                throw new InvalidOperationException($"SQLite prepare failed ({rc}): {GetLastError()}");
            }
            return stmt;
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private void BindText(IntPtr stmt, int index, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value ?? "");
        var ptr = Marshal.AllocCoTaskMem(Math.Max(1, utf8.Length));
        if (utf8.Length > 0) Marshal.Copy(utf8, 0, ptr, utf8.Length);
        try
        {
            _bindText!(stmt, index, ptr, utf8.Length, SQLITE_TRANSIENT);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private string ColText(IntPtr stmt, int col)
    {
        var p = _colText!(stmt, col);
        return p != IntPtr.Zero ? Marshal.PtrToStringUTF8(p) ?? "" : "";
    }

    private string GetLastError() =>
        _errmsg is not null && _dbHandle != IntPtr.Zero
            ? Marshal.PtrToStringUTF8(_errmsg(_dbHandle)) ?? "Unknown SQLite error"
            : "SQLite handle closed";

    private static IntPtr AllocNullTerminatedUtf8(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var ptr = Marshal.AllocCoTaskMem(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_dbHandle != IntPtr.Zero)
            {
                try { _close?.Invoke(_dbHandle); } catch { }
                _dbHandle = IntPtr.Zero;
            }
            if (_libHandle != IntPtr.Zero)
            {
                NativeLibrary.Free(_libHandle);
                _libHandle = IntPtr.Zero;
            }
        }
    }
}
