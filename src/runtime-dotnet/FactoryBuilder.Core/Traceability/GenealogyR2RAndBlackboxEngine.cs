using FactoryBuilder.Core.Analytics;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Core.Traceability;

// =================================================================================================
// 1. RFID / 2D BCR Carrier Verification & Electronic Device History Record (e-DHR / Genealogy)
// =================================================================================================

public sealed record UnitGenealogyRecord(
    long Id,
    string UnitSerialId,
    string CarrierId,
    string LotId,
    string SubstrateCoord,
    string EquipmentId,
    string RecipeId,
    DateTime TimestampUtc,
    double RawVisionDxMm,
    double RawVisionDyMm,
    double AppliedR2ROffsetXUm,
    double AppliedR2ROffsetYUm,
    double ResidualErrorUm,
    double BondTactMs,
    double PeakVacuumKpa,
    double ServoTorquePct,
    string Verdict);

public sealed record CarrierRfidTagSnapshot(
    string PortId,
    string CarrierId,
    string LotId,
    string MaterialGrade,
    string RfidUidHex,
    string VerificationStatus,
    string LastHostAction,
    int ValidSlotCount,
    bool HasCrossSlotFault,
    IReadOnlyList<int> SlotMap,
    DateTime LastReadUtc);

public sealed class RfidAndGenealogyManager
{
    private readonly Lock _sync = new();
    private string _carrierId = "FOUP-301A";
    private string _lotId = "LOT-2611-HBM3E-01";
    private string _materialGrade = "300mm Si Wafer (HBM3E Base Die)";
    private string _rfidUidHex = "E0-04-01-50-9A-3F-C2-11";
    private string _verificationStatus = "VERIFIED_PROCEED";
    private string _lastHostAction = "S3F17 ProceedWithCarrier (CAACK=0x00)";
    private bool _hasCrossSlotFault;
    private int[] _slotMap = Enumerable.Repeat(1, 25).ToArray();
    private DateTime _lastReadUtc = DateTime.UtcNow;
    private int _serialCounter;
    private bool _isBatteryDomain;

    public RfidAndGenealogyManager(string domain = "Semiconductor")
    {
        ConfigureDomain(domain);
    }

    public void ConfigureDomain(string domain)
    {
        lock (_sync)
        {
            _isBatteryDomain = domain.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
                               domain.Contains("Inline", StringComparison.OrdinalIgnoreCase);
            if (_isBatteryDomain)
            {
                _carrierId = "TRAY-301B";
                _lotId = "LOT-2611-NCM811-08";
                _materialGrade = "Pouch Cell NCM811 (48-Slot Magazine)";
                _rfidUidHex = "E0-04-02-88-B1-44-09-7E";
            }
            else
            {
                _carrierId = "FOUP-301A";
                _lotId = "LOT-2611-HBM3E-01";
                _materialGrade = "300mm Si Wafer (HBM3E Base Die)";
                _rfidUidHex = "E0-04-01-50-9A-3F-C2-11";
            }
        }
    }

    public CarrierRfidTagSnapshot ScanCarrierTag(
        string carrierId,
        string? lotIdOverride = null,
        bool injectCrossSlot = false)
    {
        lock (_sync)
        {
            _carrierId = string.IsNullOrWhiteSpace(carrierId) ? (_isBatteryDomain ? "TRAY-301B" : "FOUP-301A") : carrierId.Trim();
            var suffix = Math.Abs(_carrierId.GetHashCode(StringComparison.Ordinal)) % 90 + 10;
            _lotId = !string.IsNullOrWhiteSpace(lotIdOverride)
                ? lotIdOverride.Trim()
                : (_isBatteryDomain ? $"LOT-2611-NCM-{suffix:D2}" : $"LOT-2611-WAF-{suffix:D2}");

            var hashBytes = BitConverter.GetBytes(_carrierId.GetHashCode(StringComparison.Ordinal));
            _rfidUidHex = $"E0-04-01-50-{hashBytes[0]:X2}-{hashBytes[1]:X2}-{hashBytes[2]:X2}-{hashBytes[3]:X2}";

            _slotMap = Enumerable.Repeat(1, 25).ToArray();
            _slotMap[24] = 0; // Top slot empty witness slot
            _hasCrossSlotFault = injectCrossSlot;
            if (injectCrossSlot)
            {
                _slotMap[6] = 2; // 2 = Cross-Slotted / Double-Slotted Wafer detected by optical mapper!
                _verificationStatus = "HOLD_CROSS_SLOTTED";
                _lastHostAction = "Optical Mapper Detected Cross-Slot (#7)";
            }
            else
            {
                _verificationStatus = "TAG_READ_WAITING_HOST";
                _lastHostAction = "RFID Read OK -> Awaiting S3F17 ProceedWithCarrier";
            }

            _lastReadUtc = DateTime.UtcNow;
            return GetTagSnapshotUnsafe();
        }
    }

    public (bool Accepted, byte Caack, int? AlarmCode, string Detail) ApplyHostCarrierAction(
        string carrierAction,
        string carrierId,
        IReadOnlyList<int>? hostSlotMap = null)
    {
        lock (_sync)
        {
            var action = (carrierAction ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(carrierId))
            {
                _carrierId = carrierId.Trim();
            }

            if (hostSlotMap is { Count: > 0 })
            {
                _slotMap = hostSlotMap.Take(25).ToArray();
                _hasCrossSlotFault = _slotMap.Any(s => s == 2);
            }

            if (action.Equals("CancelCarrier", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("CancelCarrierAtPort", StringComparison.OrdinalIgnoreCase))
            {
                _verificationStatus = "CANCELLED_BY_HOST";
                _lastHostAction = $"S3F17 {action} -> Carrier Locked";
                return (true, 0x00, 6001, $"MES 호스트가 캐리어('{_carrierId}') 반송 취소(CancelCarrier)를 지시하여 작업이 차단되었습니다.");
            }

            if (_hasCrossSlotFault)
            {
                _verificationStatus = "REJECTED_CROSS_SLOT";
                _lastHostAction = "S3F18 CAACK=0x03 (SlotMap Cross-Slot Error)";
                return (false, 0x03, 6001, $"캐리어('{_carrierId}') 슬롯맵 교차 적재(Cross-Slot #7) 감지로 S3F17 ProceedWithCarrier 거부됨!");
            }

            if (action.Equals("ProceedWithCarrier", StringComparison.OrdinalIgnoreCase))
            {
                _verificationStatus = "VERIFIED_PROCEED";
                _lastHostAction = $"S3F17 ProceedWithCarrier ('{_carrierId}', {_lotId}) -> CAACK=0x00";
                return (true, 0x00, null, $"캐리어 '{_carrierId}' ({_lotId}) 슬롯맵 검증 승인 완료 (ProceedWithCarrier).");
            }

            return (false, 0x01, null, $"지원하지 않는 S3F17 CarrierAction: '{action}'");
        }
    }

    public bool IsCarrierClearedForProduction
    {
        get
        {
            lock (_sync)
            {
                return !_hasCrossSlotFault &&
                       !_verificationStatus.StartsWith("CANCELLED", StringComparison.OrdinalIgnoreCase) &&
                       !_verificationStatus.StartsWith("REJECTED", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public UnitGenealogyRecord CreateUnitRecord(
        string equipmentId,
        string recipeId,
        int row,
        int col,
        double rawVisionDxMm,
        double rawVisionDyMm,
        double appliedR2RXUm,
        double appliedR2RYUm,
        double residualErrorUm,
        double tactMs,
        double peakVacKpa,
        double servoTorquePct,
        bool passed)
    {
        lock (_sync)
        {
            var seq = ++_serialCounter;
            var prefix = _isBatteryDomain ? "CELL" : "DIE";
            var cleanCarrier = _carrierId.Replace("FOUP-", "F", StringComparison.OrdinalIgnoreCase)
                                         .Replace("TRAY-", "T", StringComparison.OrdinalIgnoreCase);
            var serial = $"{prefix}-{cleanCarrier}-R{row:D2}C{col:D2}-{seq:D4}";
            var coord = $"R{row:D2}C{col:D2}";

            return new UnitGenealogyRecord(
                0,
                serial,
                _carrierId,
                _lotId,
                coord,
                equipmentId,
                recipeId,
                DateTime.UtcNow,
                Math.Round(rawVisionDxMm, 4),
                Math.Round(rawVisionDyMm, 4),
                Math.Round(appliedR2RXUm, 2),
                Math.Round(appliedR2RYUm, 2),
                Math.Round(residualErrorUm, 2),
                Math.Round(tactMs, 1),
                Math.Round(peakVacKpa, 2),
                Math.Round(servoTorquePct, 2),
                passed ? "BIN1_GOOD" : "BIN9_NG");
        }
    }

    public CarrierRfidTagSnapshot GetTagSnapshot()
    {
        lock (_sync) return GetTagSnapshotUnsafe();
    }

    private CarrierRfidTagSnapshot GetTagSnapshotUnsafe() => new(
        "LP1",
        _carrierId,
        _lotId,
        _materialGrade,
        _rfidUidHex,
        _verificationStatus,
        _lastHostAction,
        _slotMap.Count(s => s == 1),
        _hasCrossSlotFault,
        _slotMap.ToList(),
        _lastReadUtc);
}

// =================================================================================================
// 2. Run-to-Run (R2R) EWMA Closed-Loop Advanced Process Control (APC) Engine
// =================================================================================================

public sealed record R2RCyclePoint(
    int CycleIndex,
    DateTime TimestampUtc,
    double ThermalDriftXUm,
    double ThermalDriftYUm,
    double UncompensatedErrorUm,
    double AppliedOffsetXUm,
    double AppliedOffsetYUm,
    double ResidualErrorXUm,
    double ResidualErrorYUm,
    double ResidualRadialUm,
    bool ClampTriggered);

public sealed record R2RControllerSnapshot(
    bool Enabled,
    bool InjectThermalDrift,
    double LambdaGain,
    double GuardbandLimitUm,
    double CurrentOffsetXUm,
    double CurrentOffsetYUm,
    double CurrentOffsetThetaDeg,
    double AccumulatedThermalXUm,
    double AccumulatedThermalYUm,
    double AvgUncompensatedUm,
    double AvgResidualUm,
    double ErrorReductionPct,
    int TotalCompensatedCycles,
    bool IsClampAlarmLatched,
    IReadOnlyList<R2RCyclePoint> History);

public sealed class RunToRunApcController
{
    private readonly Lock _sync = new();
    private readonly List<R2RCyclePoint> _history = [];
    private int _cycleSeq;
    private double _offsetXUm;
    private double _offsetYUm;
    private double _offsetThetaDeg;
    private double _thermalDriftXUm;
    private double _thermalDriftYUm;
    private bool _clampLatched;

    public bool Enabled { get; set; } = true;
    public bool InjectThermalDrift { get; set; }
    public double LambdaGain { get; set; } = 0.55;
    public double GuardbandLimitUm { get; set; } = 220.0; // +/- 220 um safety clamp
    public double DriftRateXUmPerCycle { get; set; } = 14.5;
    public double DriftRateYUmPerCycle { get; set; } = -9.5;

    public RunToRunApcController()
    {
        SeedWarmBaseline();
    }

    private void SeedWarmBaseline()
    {
        // Seed 8 baseline points showing quiet steady-state precision so Studio chart is immediately informative
        var baseTs = DateTime.UtcNow.AddSeconds(-40);
        for (var i = 1; i <= 8; i++)
        {
            var rawX = Math.Sin(i * 0.9) * 11.0 + 18.0;
            var rawY = Math.Cos(i * 0.7) * 8.0 - 10.0;
            var offX = -16.5;
            var offY = 9.2;
            var resX = rawX + offX;
            var resY = rawY + offY;
            var uncompRad = Math.Sqrt(rawX * rawX + rawY * rawY);
            var resRad = Math.Sqrt(resX * resX + resY * resY);

            _history.Add(new R2RCyclePoint(
                ++_cycleSeq,
                baseTs.AddSeconds(i * 4),
                Math.Round(rawX, 2),
                Math.Round(rawY, 2),
                Math.Round(uncompRad, 2),
                offX,
                offY,
                Math.Round(resX, 2),
                Math.Round(resY, 2),
                Math.Round(resRad, 2),
                false));
        }
        _offsetXUm = 0.0;
        _offsetYUm = 0.0;
    }

    /// <summary>
    /// Computes the current thermal drift disturbance and applies active R2R feed-forward compensation
    /// before/during vision-guided bonding, then updates next-cycle EWMA offset.
    /// </summary>
    public (double EffectiveDxMm, double EffectiveDyMm, double AppliedOffsetXUm, double AppliedOffsetYUm, double ResidualRadialUm, bool ExceededGuardband, string? ClampDetail)
        EvaluateAndStepCycle(double baseVisionDxMm, double baseVisionDyMm, double baseDThetaDeg)
    {
        lock (_sync)
        {
            if (InjectThermalDrift)
            {
                _thermalDriftXUm += DriftRateXUmPerCycle;
                _thermalDriftYUm += DriftRateYUmPerCycle;
            }
            else
            {
                // Natural thermal relaxation back toward ambient
                _thermalDriftXUm *= 0.85;
                _thermalDriftYUm *= 0.85;
            }

            var rawXUm = baseVisionDxMm * 1000.0 + _thermalDriftXUm;
            var rawYUm = baseVisionDyMm * 1000.0 + _thermalDriftYUm;
            var uncompRadialUm = Math.Sqrt(rawXUm * rawXUm + rawYUm * rawYUm);

            var appliedXUm = Enabled ? _offsetXUm : 0.0;
            var appliedYUm = Enabled ? _offsetYUm : 0.0;

            var residualXUm = rawXUm + appliedXUm;
            var residualYUm = rawYUm + appliedYUm;
            var residualRadialUm = Math.Sqrt(residualXUm * residualXUm + residualYUm * residualYUm);

            var clampHit = false;
            string? clampMsg = null;

            if (Enabled)
            {
                var gain = Math.Clamp(LambdaGain, 0.05, 0.95);
                var nextX = _offsetXUm - gain * residualXUm;
                var nextY = _offsetYUm - gain * residualYUm;
                var nextTheta = _offsetThetaDeg - gain * baseDThetaDeg;

                if (Math.Abs(nextX) > GuardbandLimitUm || Math.Abs(nextY) > GuardbandLimitUm)
                {
                    clampHit = true;
                    _clampLatched = true;
                    clampMsg = $"R2R 자동 보정량 가드밴드 초과! 요구치=({nextX:F1}, {nextY:F1})um > 한계 ±{GuardbandLimitUm:F0}um";
                    nextX = Math.Clamp(nextX, -GuardbandLimitUm, GuardbandLimitUm);
                    nextY = Math.Clamp(nextY, -GuardbandLimitUm, GuardbandLimitUm);
                }

                _offsetXUm = Math.Round(nextX, 2);
                _offsetYUm = Math.Round(nextY, 2);
                _offsetThetaDeg = Math.Round(Math.Clamp(nextTheta, -1.5, 1.5), 4);
            }

            var pt = new R2RCyclePoint(
                ++_cycleSeq,
                DateTime.UtcNow,
                Math.Round(_thermalDriftXUm, 2),
                Math.Round(_thermalDriftYUm, 2),
                Math.Round(uncompRadialUm, 2),
                Math.Round(appliedXUm, 2),
                Math.Round(appliedYUm, 2),
                Math.Round(residualXUm, 2),
                Math.Round(residualYUm, 2),
                Math.Round(residualRadialUm, 2),
                clampHit);

            _history.Add(pt);
            if (_history.Count > 80) _history.RemoveAt(0);

            return (
                residualXUm / 1000.0,
                residualYUm / 1000.0,
                appliedXUm,
                appliedYUm,
                Math.Round(residualRadialUm, 2),
                clampHit,
                clampMsg);
        }
    }

    public void ResetOffsets(bool clearHistory = false)
    {
        lock (_sync)
        {
            _offsetXUm = 0;
            _offsetYUm = 0;
            _offsetThetaDeg = 0;
            _thermalDriftXUm = 0;
            _thermalDriftYUm = 0;
            _clampLatched = false;
            InjectThermalDrift = false;
            if (clearHistory)
            {
                _history.Clear();
                _cycleSeq = 0;
            }
        }
    }

    public R2RControllerSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var avgUncomp = _history.Count > 0 ? Math.Round(_history.Average(p => p.UncompensatedErrorUm), 2) : 0.0;
            var avgRes = _history.Count > 0 ? Math.Round(_history.Average(p => p.ResidualRadialUm), 2) : 0.0;
            var reduction = avgUncomp > 0.5
                ? Math.Round(Math.Clamp((1.0 - avgRes / avgUncomp) * 100.0, -100.0, 99.9), 1)
                : 0.0;

            return new R2RControllerSnapshot(
                Enabled,
                InjectThermalDrift,
                LambdaGain,
                GuardbandLimitUm,
                _offsetXUm,
                _offsetYUm,
                _offsetThetaDeg,
                Math.Round(_thermalDriftXUm, 2),
                Math.Round(_thermalDriftYUm, 2),
                avgUncomp,
                avgRes,
                reduction,
                _cycleSeq,
                _clampLatched,
                _history.ToList());
        }
    }
}

// =================================================================================================
// 3. Post-Mortem Blackbox Flight Recorder & 3D Digital Twin Time-Travel Replay Engine
// =================================================================================================

public sealed record BlackboxAxisPoint(string Id, double ActualPos, double TargetPos, bool IsBusy);
public sealed record BlackboxCylinderPoint(string Id, double StrokeRatio, bool IsFwd, bool IsBwd);
public sealed record BlackboxVacuumPoint(string Id, bool IsVacSensor, double PressureKpa);
public sealed record BlackboxSignalPoint(string Id, bool Value);
public sealed record BlackboxUnitPoint(string UnitId, string ActiveStateId, string ActiveStateName);

public sealed record BlackboxFrameSnapshot(
    long ScanSeq,
    double RelativeOffsetMs,
    DateTime TimestampUtc,
    string PackMlState,
    bool EStopLatched,
    ulong DiMask,
    ulong DoMask,
    IReadOnlyList<BlackboxAxisPoint> Axes,
    IReadOnlyList<BlackboxCylinderPoint> Cylinders,
    IReadOnlyList<BlackboxVacuumPoint> Vacuums,
    IReadOnlyList<BlackboxSignalPoint> HandshakeSignals,
    IReadOnlyList<BlackboxSignalPoint> IoStates,
    IReadOnlyList<BlackboxUnitPoint> Units);

public sealed record BlackboxIncidentSummary(
    string IncidentId,
    DateTime CapturedAtUtc,
    int TriggerAlarmCode,
    string TriggerTitle,
    string TriggerDetail,
    string EquipmentId,
    string RecipeId,
    int FrameCount,
    double PreWindowMs,
    double PostWindowMs,
    int TriggerFrameIndex);

public sealed record BlackboxIncidentCapsule(
    BlackboxIncidentSummary Summary,
    IReadOnlyList<BlackboxFrameSnapshot> Frames);

public sealed class BlackboxFlightRecorder
{
    private readonly Lock _sync = new();
    private readonly Queue<BlackboxFrameSnapshot> _rollingBuffer = new();
    private readonly List<BlackboxIncidentCapsule> _incidents = [];

    private readonly int _maxRollingFrames;
    private readonly int _postTriggerFramesTarget;
    private PendingIncidentCapture? _pending;
    private long _frameCounter;
    private int _incidentSeq;
    private double _sampleAccumMs;

    private sealed class PendingIncidentCapture
    {
        public required string IncidentId { get; init; }
        public required DateTime TriggerUtc { get; init; }
        public required int AlarmCode { get; init; }
        public required string Title { get; init; }
        public required string Detail { get; init; }
        public required string EquipmentId { get; init; }
        public required string RecipeId { get; init; }
        public required List<BlackboxFrameSnapshot> RawFrames { get; init; }
        public required int TriggerIndex { get; init; }
        public int RemainingPostFrames { get; set; }
    }

    public BlackboxFlightRecorder(int maxRollingFrames = 160, int postTriggerFrames = 15)
    {
        _maxRollingFrames = Math.Max(30, maxRollingFrames);
        _postTriggerFramesTarget = Math.Max(4, postTriggerFrames);
    }

    public void RecordCyclicFrame(
        EquipmentRuntimeContext ctx,
        string packMlState,
        IReadOnlyList<(string UnitId, string StateId, string StateName)> unitStates,
        IReadOnlyDictionary<string, double>? cylinderStrokeRatios,
        IReadOnlyDictionary<string, double>? vacuumPressuresKpa,
        double dtMs)
    {
        lock (_sync)
        {
            _sampleAccumMs += dtMs;
            // Sample every 20ms (50Hz uniform high-resolution kinematic & I/O capture -> 160 frames = 3.2s pre-crash + 300ms post-crash)
            if (_sampleAccumMs < 20.0)
            {
                return;
            }
            var stepMs = _sampleAccumMs;
            _sampleAccumMs = 0;

            var frame = BuildFrameSnapshotUnsafe(ctx, packMlState, unitStates, cylinderStrokeRatios, vacuumPressuresKpa, stepMs);
            _rollingBuffer.Enqueue(frame);
            while (_rollingBuffer.Count > _maxRollingFrames)
            {
                _rollingBuffer.Dequeue();
            }

            if (_pending is not null)
            {
                _pending.RawFrames.Add(frame);
                _pending.RemainingPostFrames--;
                if (_pending.RemainingPostFrames <= 0)
                {
                    FinalizePendingCapsuleUnsafe();
                }
            }
        }
    }

    public string TriggerCapture(
        int alarmCode,
        string title,
        string detail,
        string equipmentId,
        string recipeId,
        bool freezeImmediately = false)
    {
        lock (_sync)
        {
            // If a pending capture is already finalizing for the exact same alarm burst, return its ID
            if (_pending is not null && !freezeImmediately)
            {
                return _pending.IncidentId;
            }

            if (_pending is not null)
            {
                FinalizePendingCapsuleUnsafe();
            }

            var id = $"INC-{++_incidentSeq:D4}";
            var snapshotList = _rollingBuffer.ToList();
            var trigIdx = Math.Max(0, snapshotList.Count - 1);

            _pending = new PendingIncidentCapture
            {
                IncidentId = id,
                TriggerUtc = DateTime.UtcNow,
                AlarmCode = alarmCode,
                Title = title,
                Detail = detail,
                EquipmentId = equipmentId,
                RecipeId = recipeId,
                RawFrames = snapshotList,
                TriggerIndex = trigIdx,
                RemainingPostFrames = freezeImmediately ? 0 : _postTriggerFramesTarget
            };

            if (freezeImmediately)
            {
                FinalizePendingCapsuleUnsafe();
            }

            return id;
        }
    }

    public IReadOnlyList<BlackboxIncidentSummary> GetIncidentSummaries()
    {
        lock (_sync)
        {
            return _incidents.Select(c => c.Summary).Reverse().ToList();
        }
    }

    public BlackboxIncidentCapsule? GetIncidentCapsule(string? incidentId = null)
    {
        lock (_sync)
        {
            if (_incidents.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(incidentId))
            {
                return _incidents[^1];
            }
            return _incidents.FirstOrDefault(c => c.Summary.IncidentId.Equals(incidentId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int RollingFrameCount
    {
        get { lock (_sync) return _rollingBuffer.Count; }
    }

    private void FinalizePendingCapsuleUnsafe()
    {
        if (_pending is null) return;
        var raw = _pending.RawFrames;
        var trigIdx = Math.Clamp(_pending.TriggerIndex, 0, Math.Max(0, raw.Count - 1));

        // Normalize RelativeOffsetMs so frame[trigIdx] is t = 0.0 ms!
        // Cumulative step durations stored temporarily in RelativeOffsetMs
        var cumulative = new double[raw.Count];
        for (var i = 1; i < raw.Count; i++)
        {
            var delta = raw[i].RelativeOffsetMs > 0 ? raw[i].RelativeOffsetMs : 20.0;
            cumulative[i] = cumulative[i - 1] + delta;
        }
        var trigTime = raw.Count > 0 ? cumulative[trigIdx] : 0.0;

        var normalized = new List<BlackboxFrameSnapshot>(raw.Count);
        for (var i = 0; i < raw.Count; i++)
        {
            normalized.Add(raw[i] with { RelativeOffsetMs = Math.Round(cumulative[i] - trigTime, 1) });
        }

        var preMs = normalized.Count > 0 ? Math.Abs(normalized[0].RelativeOffsetMs) : 0.0;
        var postMs = normalized.Count > 0 ? Math.Max(0.0, normalized[^1].RelativeOffsetMs) : 0.0;

        var summary = new BlackboxIncidentSummary(
            _pending.IncidentId,
            _pending.TriggerUtc,
            _pending.AlarmCode,
            _pending.Title,
            _pending.Detail,
            _pending.EquipmentId,
            _pending.RecipeId,
            normalized.Count,
            preMs,
            postMs,
            trigIdx);

        _incidents.Add(new BlackboxIncidentCapsule(summary, normalized));
        if (_incidents.Count > 12)
        {
            _incidents.RemoveAt(0);
        }

        _pending = null;
    }

    private BlackboxFrameSnapshot BuildFrameSnapshotUnsafe(
        EquipmentRuntimeContext ctx,
        string packMlState,
        IReadOnlyList<(string UnitId, string StateId, string StateName)> unitStates,
        IReadOnlyDictionary<string, double>? cylinderStrokes,
        IReadOnlyDictionary<string, double>? vacuumPressures,
        double stepDeltaMs)
    {
        var axes = ctx.Axes.Values.Select(a => new BlackboxAxisPoint(
            a.Spec.Id,
            Math.Round(a.ActualPos, 2),
            Math.Round(a.TargetPos, 2),
            a.IsBusy)).ToList();

        var cyls = ctx.Cylinders.Values.Select(c =>
        {
            var ratio = cylinderStrokes is not null && cylinderStrokes.TryGetValue(c.Spec.Id, out var sr)
                ? Math.Round(sr, 2)
                : (c.IsFwd ? 1.0 : 0.0);
            return new BlackboxCylinderPoint(c.Spec.Id, ratio, c.IsFwd, c.IsBwd);
        }).ToList();

        var vacs = ctx.Vacuums.Values.Select(v =>
        {
            var kpa = vacuumPressures is not null && vacuumPressures.TryGetValue(v.Spec.Id, out var p)
                ? Math.Round(p, 1)
                : (v.IsVacuumOk ? -82.0 : 0.0);
            return new BlackboxVacuumPoint(v.Spec.Id, v.IsVacuumOk, kpa);
        }).ToList();

        var hs = ctx.Project.HandshakeSignals.Select(s => new BlackboxSignalPoint(s.Id, ctx.ReadSignal(s.Id))).ToList();
        var ios = ctx.Project.IoPoints.Select(io => new BlackboxSignalPoint(
            io.Id,
            io.Direction.Equals("DI", StringComparison.OrdinalIgnoreCase)
                ? ctx.Bus.ReadDi(io.Channel)
                : ctx.Bus.ReadDo(io.Channel))).ToList();

        var units = unitStates.Select(u => new BlackboxUnitPoint(u.UnitId, u.StateId, u.StateName)).ToList();

        return new BlackboxFrameSnapshot(
            ++_frameCounter,
            stepDeltaMs, // Replaced with signed offset around trigger upon finalization
            DateTime.UtcNow,
            packMlState,
            ctx.Bus.IsEStopLatched,
            ctx.Bus.ReadDiMask(),
            ctx.Bus.ReadDoMask(),
            axes,
            cyls,
            vacs,
            hs,
            ios,
            units);
    }
}
