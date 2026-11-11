using FactoryBuilder.Core.PackMl;

namespace FactoryBuilder.Core.Logistics;

public enum E84TransferDirection
{
    None = 0,
    Load = 1,
    Unload = 2
}

public enum E84HandoffStep
{
    Idle = 0,
    Step1_CsAndValid = 1,
    Step2_WaitTrReq = 2,
    Step3_WaitBusy = 3,
    Step4_TransferActive = 4,
    Step5_WaitCompt = 5,
    Completed = 6,
    TimeoutError = 7,
    SafetyInterlockAborted = 8
}

public sealed record E84SignalSnapshot(
    // Active Vehicle -> Equipment (OHT / AGV)
    bool Valid,
    bool Cs0,
    bool Cs1,
    bool TrReq,
    bool Busy,
    bool Compt,
    bool Cont,
    // Passive Equipment -> Vehicle (LoadPort)
    bool LReq,
    bool UReq,
    bool Ready,
    bool HoAvbl,
    bool Es);

public sealed record E84WaveformSample(
    long Seq,
    string StepLabel,
    int BitMask);

public sealed record E84PortStatusSnapshot(
    string PortId,
    string VehicleType,
    string Direction,
    string Step,
    string ActiveTimerName,
    double ActiveTimerElapsedMs,
    double ActiveTimerLimitMs,
    double HoistProgressPct,
    bool CarrierPresent,
    string CurrentCarrierId,
    bool LightCurtainTripped,
    bool InjectTpTimeout,
    bool AutoStartLotOnLoad,
    int TotalLoadsCompleted,
    int TotalUnloadsCompleted,
    string LastEventMessage,
    E84SignalSnapshot Signals,
    IReadOnlyList<E84WaveformSample> Waveform,
    IReadOnlyList<string> TransitionLogs);

/// <summary>
/// SEMI E84-1109 Enhanced Carrier Handoff Parallel I/O (PIO) State Machine &amp; TP1~TP5 Watchdog Simulator.
/// </summary>
public sealed class SemiE84Handshaker
{
    private readonly Lock _sync = new();
    private readonly List<E84WaveformSample> _waveform = [];
    private readonly List<string> _logs = [];

    // Active (OHT/AGV -> LoadPort)
    private bool _valid;
    private bool _cs0;
    private bool _cs1;
    private bool _trReq;
    private bool _busy;
    private bool _compt;
    private bool _cont;

    // Passive (LoadPort -> OHT/AGV)
    private bool _lReq;
    private bool _uReq;
    private bool _ready;
    private bool _hoAvbl = true;
    private bool _es = true;

    private E84TransferDirection _direction = E84TransferDirection.None;
    private E84HandoffStep _step = E84HandoffStep.Idle;
    private bool _autoVehicleSequence;
    private double _stepElapsedMs;
    private double _tpElapsedMs;
    private double _hoistProgressPct;
    private double _waveformSampleAccumMs;
    private long _waveSeq;
    private int _lastRecordedMask = -1;
    private int _carrierSeq = 301;
    private string _pendingCarrierId = "";

    public string PortId { get; } = "LP1";
    public string VehicleType { get; private set; } = "OHT";
    public bool CarrierPresent { get; private set; } = true;
    public string CurrentCarrierId { get; private set; } = "FOUP-300A";
    public bool LightCurtainTripped { get; private set; }
    public bool InjectTpTimeout { get; set; }
    public bool AutoStartLotOnLoad { get; set; } = true;
    public double TpTimeoutLimitMs { get; set; } = 2000.0;
    public int TotalLoadsCompleted { get; private set; } = 1;
    public int TotalUnloadsCompleted { get; private set; }
    public string LastEventMessage { get; private set; } = "LP1 Ready (HO_AVBL=1, ES=1)";

    public SemiE84Handshaker(string domain = "Semiconductor")
    {
        ConfigureDomain(domain);
        CaptureWaveformPointUnsafe(force: true);
        AddLogUnsafe("SEMI E84 PIO initialized (HO_AVBL=1, ES=1).");
    }

    public void ConfigureDomain(string domain)
    {
        lock (_sync)
        {
            var isBattery = domain.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
                            domain.Contains("Inline", StringComparison.OrdinalIgnoreCase);
            VehicleType = isBattery ? "AGV" : "OHT";
            if (_step == E84HandoffStep.Idle && CarrierPresent)
            {
                CurrentCarrierId = isBattery ? $"TRAY-{_carrierSeq:D3}B" : $"FOUP-{_carrierSeq:D3}A";
            }
        }
    }

    public (bool Accepted, string Message) StartAutomatedHandoff(E84TransferDirection direction, string? carrierIdOverride = null)
    {
        lock (_sync)
        {
            if (direction == E84TransferDirection.None)
            {
                return (false, "Invalid E84 transfer direction.");
            }
            if (!_hoAvbl || !_es || LightCurtainTripped)
            {
                return (false, "E84 인터락 차단 상태(HO_AVBL=0 또는 ES=0)입니다. 광학 안전 커튼 및 비상정지를 해제하십시오.");
            }
            if (_step is not E84HandoffStep.Idle and not E84HandoffStep.Completed)
            {
                return (false, $"현재 E84 핸드셰이크가 진행 또는 알람 상태입니다 ({_step}). 먼저 초기화(Reset)하십시오.");
            }
            if (direction == E84TransferDirection.Unload && !CarrierPresent)
            {
                return (false, "로드포트(LP1)에 반출할 캐리어(FOUP/Tray)가 없습니다. 먼저 Load 반입을 수행하십시오.");
            }

            ClearActiveSignalsUnsafe();
            _direction = direction;
            _autoVehicleSequence = true;
            _step = E84HandoffStep.Step1_CsAndValid;
            _stepElapsedMs = 0;
            _tpElapsedMs = 0;
            _hoistProgressPct = direction == E84TransferDirection.Load ? 0.0 : 100.0;

            var prefix = VehicleType == "AGV" ? "TRAY" : "FOUP";
            _pendingCarrierId = !string.IsNullOrWhiteSpace(carrierIdOverride)
                ? carrierIdOverride.Trim()
                : $"{prefix}-{++_carrierSeq:D3}A";

            // Step 1: Vehicle asserts CS_0 + VALID
            _cs0 = true;
            _valid = true;
            LastEventMessage = $"[{VehicleType} -> {PortId}] {direction} 시작: CS_0=1, VALID=1 수신";
            AddLogUnsafe(LastEventMessage);
            CaptureWaveformPointUnsafe(force: true);
            return (true, LastEventMessage);
        }
    }

    public (bool Accepted, string Message) SetLightCurtain(bool tripped)
    {
        lock (_sync)
        {
            LightCurtainTripped = tripped;
            if (tripped)
            {
                _hoAvbl = false;
                _es = false;
                LastEventMessage = "광학 안전 커튼(Light Curtain) 침입 감지! ES=0, HO_AVBL=0 즉시 차단";
                AddLogUnsafe(LastEventMessage);
            }
            else if (_step != E84HandoffStep.SafetyInterlockAborted && _step != E84HandoffStep.TimeoutError)
            {
                _hoAvbl = true;
                _es = true;
                LastEventMessage = "광학 안전 커튼 정상 복귀 (HO_AVBL=1, ES=1)";
                AddLogUnsafe(LastEventMessage);
            }
            CaptureWaveformPointUnsafe(force: true);
            return (true, LastEventMessage);
        }
    }

    public (bool Accepted, string Message) ResetError(bool estopLatched = false)
    {
        lock (_sync)
        {
            if (LightCurtainTripped || estopLatched)
            {
                return (false, "안전 커튼 감지 또는 E-Stop 래치 상태에서는 E84 포트를 리셋할 수 없습니다.");
            }

            ClearActiveSignalsUnsafe();
            _lReq = false;
            _uReq = false;
            _ready = false;
            _hoAvbl = true;
            _es = true;
            _direction = E84TransferDirection.None;
            _step = E84HandoffStep.Idle;
            _autoVehicleSequence = false;
            _stepElapsedMs = 0;
            _tpElapsedMs = 0;
            InjectTpTimeout = false;

            LastEventMessage = "E84 PIO 상태 초기화 완료 (Idle, HO_AVBL=1, ES=1)";
            AddLogUnsafe(LastEventMessage);
            CaptureWaveformPointUnsafe(force: true);
            return (true, LastEventMessage);
        }
    }

    public (bool Accepted, string Message) SetManualSignal(string signalName, bool value)
    {
        lock (_sync)
        {
            switch (signalName.ToUpperInvariant())
            {
                case "VALID": _valid = value; break;
                case "CS_0": case "CS0": _cs0 = value; break;
                case "CS_1": case "CS1": _cs1 = value; break;
                case "TR_REQ": case "TRREQ": _trReq = value; break;
                case "BUSY": _busy = value; break;
                case "COMPT": _compt = value; break;
                case "CONT": _cont = value; break;
                default: return (false, $"Unknown E84 active signal '{signalName}'.");
            }
            AddLogUnsafe($"Manual PIO Pin {signalName.ToUpperInvariant()} = {(value ? "ON(1)" : "OFF(0)")}");
            CaptureWaveformPointUnsafe(force: true);
            return (true, $"{signalName.ToUpperInvariant()}={(value ? 1 : 0)}");
        }
    }

    public void Step(
        double dtMs,
        bool estopLatched,
        out int? raisedAlarmCode,
        out string? raisedAlarmDetail,
        out bool completedLoadTriggerAutoLot)
    {
        raisedAlarmCode = null;
        raisedAlarmDetail = null;
        completedLoadTriggerAutoLot = false;

        lock (_sync)
        {
            // Safety Interlock Check (Light Curtain or Hardware E-Stop)
            if (estopLatched || LightCurtainTripped)
            {
                _hoAvbl = false;
                _es = false;

                if (_step is not E84HandoffStep.Idle and not E84HandoffStep.SafetyInterlockAborted and not E84HandoffStep.TimeoutError)
                {
                    _lReq = false;
                    _uReq = false;
                    _ready = false;
                    _autoVehicleSequence = false;
                    _step = E84HandoffStep.SafetyInterlockAborted;
                    LastEventMessage = $"E84 핸드오프 중 비상 차단 발생! ({(LightCurtainTripped ? "Light Curtain 침입" : "E-Stop")}) -> ES=0, HO_AVBL=0";
                    AddLogUnsafe(LastEventMessage);
                    CaptureWaveformPointUnsafe(force: true);

                    raisedAlarmCode = 5002;
                    raisedAlarmDetail = LastEventMessage;
                    return;
                }
            }
            else if (_step == E84HandoffStep.Idle)
            {
                _hoAvbl = true;
                _es = true;
            }

            if (_step is E84HandoffStep.Idle or E84HandoffStep.TimeoutError or E84HandoffStep.SafetyInterlockAborted)
            {
                SamplePeriodicWaveformUnsafe(dtMs);
                return;
            }

            _stepElapsedMs += dtMs;
            _tpElapsedMs += dtMs;

            var activeTpName = GetActiveTpTimerNameUnsafe();
            var activeTpLimit = GetActiveTpLimitMsUnsafe();

            if (activeTpName != "None" && _tpElapsedMs > activeTpLimit)
            {
                _lReq = false;
                _uReq = false;
                _ready = false;
                _hoAvbl = false;
                _autoVehicleSequence = false;
                _step = E84HandoffStep.TimeoutError;
                LastEventMessage = $"SEMI E84 {activeTpName} 타임아웃 초과 ({_tpElapsedMs:F0}ms > {activeTpLimit:F0}ms)! 반송 중단 및 안전 락 전환";
                AddLogUnsafe(LastEventMessage);
                CaptureWaveformPointUnsafe(force: true);

                raisedAlarmCode = 5001;
                raisedAlarmDetail = $"{activeTpName} timeout ({_tpElapsedMs:F0}ms > {activeTpLimit:F0}ms) on {PortId}";
                return;
            }

            switch (_step)
            {
                case E84HandoffStep.Step1_CsAndValid:
                    if (_cs0 && _valid && _stepElapsedMs >= 120.0)
                    {
                        if (_direction == E84TransferDirection.Load) _lReq = true;
                        else _uReq = true;

                        _step = E84HandoffStep.Step2_WaitTrReq;
                        _stepElapsedMs = 0;
                        _tpElapsedMs = 0; // Starts TP1
                        LastEventMessage = $"[LP1 -> {VehicleType}] {(_direction == E84TransferDirection.Load ? "L_REQ=1" : "U_REQ=1")} 응답 출력 (TP1 감시 시작)";
                        AddLogUnsafe(LastEventMessage);
                        CaptureWaveformPointUnsafe(force: true);
                    }
                    break;

                case E84HandoffStep.Step2_WaitTrReq:
                    // If InjectTpTimeout is active, vehicle fails to assert TR_REQ so TP1 expires!
                    if (_autoVehicleSequence && !InjectTpTimeout && _stepElapsedMs >= 160.0)
                    {
                        _trReq = true;
                    }
                    if (_trReq)
                    {
                        _ready = true;
                        _step = E84HandoffStep.Step3_WaitBusy;
                        _stepElapsedMs = 0;
                        _tpElapsedMs = 0; // Starts TP2
                        LastEventMessage = $"[{VehicleType}] TR_REQ=1 수신 -> [LP1] 클램프 확인 후 READY=1 출력 (TP2 감시 시작)";
                        AddLogUnsafe(LastEventMessage);
                        CaptureWaveformPointUnsafe(force: true);
                    }
                    break;

                case E84HandoffStep.Step3_WaitBusy:
                    if (_autoVehicleSequence && !InjectTpTimeout && _stepElapsedMs >= 150.0)
                    {
                        _busy = true;
                    }
                    if (_busy)
                    {
                        _step = E84HandoffStep.Step4_TransferActive;
                        _stepElapsedMs = 0;
                        _tpElapsedMs = 0; // Starts TP3 / TP4
                        LastEventMessage = $"[{VehicleType}] BUSY=1 물리 호이스트/포크 반송 진행 중 (TP3/TP4 감시)";
                        AddLogUnsafe(LastEventMessage);
                        CaptureWaveformPointUnsafe(force: true);
                    }
                    break;

                case E84HandoffStep.Step4_TransferActive:
                    if (_autoVehicleSequence && !InjectTpTimeout)
                    {
                        var ratio = Math.Clamp(_stepElapsedMs / 420.0, 0.0, 1.0);
                        _hoistProgressPct = _direction == E84TransferDirection.Load
                            ? Math.Round(ratio * 100.0, 1)
                            : Math.Round((1.0 - ratio) * 100.0, 1);

                        if (ratio >= 0.70)
                        {
                            if (_direction == E84TransferDirection.Load && (!CarrierPresent || CurrentCarrierId != _pendingCarrierId))
                            {
                                CarrierPresent = true;
                                CurrentCarrierId = _pendingCarrierId;
                                _lReq = false; // Carrier placed -> L_REQ drops per SEMI E84
                                CaptureWaveformPointUnsafe(force: true);
                            }
                            else if (_direction == E84TransferDirection.Unload && CarrierPresent)
                            {
                                CarrierPresent = false;
                                CurrentCarrierId = "EMPTY";
                                _uReq = false; // Carrier lifted -> U_REQ drops per SEMI E84
                                CaptureWaveformPointUnsafe(force: true);
                            }
                        }

                        if (ratio >= 1.0)
                        {
                            _busy = false;
                            _compt = true;
                        }
                    }

                    if (!_busy && _compt)
                    {
                        _lReq = false;
                        _uReq = false;
                        _ready = false; // Equipment drops READY upon seeing COMPT=1
                        _step = E84HandoffStep.Step5_WaitCompt;
                        _stepElapsedMs = 0;
                        _tpElapsedMs = 0; // Starts TP5
                        LastEventMessage = $"[{VehicleType}] BUSY=0, COMPT=1 완료 신호 -> [LP1] READY=0 해제 (TP5 감시)";
                        AddLogUnsafe(LastEventMessage);
                        CaptureWaveformPointUnsafe(force: true);
                    }
                    break;

                case E84HandoffStep.Step5_WaitCompt:
                    if (_autoVehicleSequence && !InjectTpTimeout && _stepElapsedMs >= 140.0)
                    {
                        ClearActiveSignalsUnsafe();
                    }
                    if (!_valid && !_compt && !_trReq && !_cs0)
                    {
                        var finishedDir = _direction;
                        if (finishedDir == E84TransferDirection.Load)
                        {
                            TotalLoadsCompleted++;
                            completedLoadTriggerAutoLot = AutoStartLotOnLoad;
                            LastEventMessage = $"✅ SEMI E84 Load 반입 완료 ({CurrentCarrierId}, 누적 {TotalLoadsCompleted}회)";
                        }
                        else
                        {
                            TotalUnloadsCompleted++;
                            LastEventMessage = $"✅ SEMI E84 Unload 반출 완료 (누적 {TotalUnloadsCompleted}회)";
                        }

                        _direction = E84TransferDirection.None;
                        _autoVehicleSequence = false;
                        _step = E84HandoffStep.Idle;
                        _stepElapsedMs = 0;
                        _tpElapsedMs = 0;
                        AddLogUnsafe(LastEventMessage);
                        CaptureWaveformPointUnsafe(force: true);
                    }
                    break;
            }

            SamplePeriodicWaveformUnsafe(dtMs);
        }
    }

    public E84PortStatusSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new E84PortStatusSnapshot(
                PortId,
                VehicleType,
                _direction.ToString(),
                _step.ToString(),
                GetActiveTpTimerNameUnsafe(),
                Math.Round(_tpElapsedMs, 0),
                Math.Round(GetActiveTpLimitMsUnsafe(), 0),
                _hoistProgressPct,
                CarrierPresent,
                CurrentCarrierId,
                LightCurtainTripped,
                InjectTpTimeout,
                AutoStartLotOnLoad,
                TotalLoadsCompleted,
                TotalUnloadsCompleted,
                LastEventMessage,
                new E84SignalSnapshot(_valid, _cs0, _cs1, _trReq, _busy, _compt, _cont, _lReq, _uReq, _ready, _hoAvbl, _es),
                _waveform.ToList(),
                _logs.AsEnumerable().Reverse().Take(25).ToList());
        }
    }

    private string GetActiveTpTimerNameUnsafe() => _step switch
    {
        E84HandoffStep.Step2_WaitTrReq => "TP1",
        E84HandoffStep.Step3_WaitBusy => "TP2",
        E84HandoffStep.Step4_TransferActive => (_lReq || _uReq) ? "TP3" : "TP4",
        E84HandoffStep.Step5_WaitCompt => "TP5",
        _ => "None"
    };

    private double GetActiveTpLimitMsUnsafe() => _step switch
    {
        E84HandoffStep.Step4_TransferActive => TpTimeoutLimitMs * 1.5,
        E84HandoffStep.Step2_WaitTrReq or E84HandoffStep.Step3_WaitBusy or E84HandoffStep.Step5_WaitCompt => TpTimeoutLimitMs,
        _ => 0.0
    };

    private void ClearActiveSignalsUnsafe()
    {
        _valid = false;
        _cs0 = false;
        _cs1 = false;
        _trReq = false;
        _busy = false;
        _compt = false;
        _cont = false;
    }

    private void SamplePeriodicWaveformUnsafe(double dtMs)
    {
        _waveformSampleAccumMs += dtMs;
        if (_waveformSampleAccumMs >= 60.0)
        {
            _waveformSampleAccumMs = 0;
            CaptureWaveformPointUnsafe(force: false);
        }
    }

    private void CaptureWaveformPointUnsafe(bool force)
    {
        var mask =
            (_cs0 ? (1 << 0) : 0) |
            (_valid ? (1 << 1) : 0) |
            (_lReq ? (1 << 2) : 0) |
            (_uReq ? (1 << 3) : 0) |
            (_trReq ? (1 << 4) : 0) |
            (_ready ? (1 << 5) : 0) |
            (_busy ? (1 << 6) : 0) |
            (_compt ? (1 << 7) : 0) |
            (_hoAvbl ? (1 << 8) : 0) |
            (_es ? (1 << 9) : 0);

        if (!force && mask == _lastRecordedMask && _waveform.Count > 24)
        {
            // Still advance slowly during idle only when needed, avoid flooding identical idle frames unless < 40 pts
            if (_step == E84HandoffStep.Idle && _waveform.Count >= 60) return;
        }

        _lastRecordedMask = mask;
        _waveform.Add(new E84WaveformSample(++_waveSeq, _step.ToString(), mask));
        if (_waveform.Count > 90)
        {
            _waveform.RemoveAt(0);
        }
    }

    private void AddLogUnsafe(string msg)
    {
        _logs.Add($"[{DateTime.UtcNow:HH:mm:ss.fff}] {msg}");
        if (_logs.Count > 80) _logs.RemoveAt(0);
    }
}

public sealed record LivePrimaryCellMetrics(
    string EquipmentId,
    string EquipmentName,
    string Domain,
    PackMlState PackMlState,
    string SemiE10State,
    string GemControlState,
    string ActiveRecipeId,
    int CompletedCount,
    double LastCycleTactMs,
    double OeePct,
    double FdcHealthPct,
    string? ActiveAlarmText);

public sealed record FleetCellSnapshot(
    string CellId,
    string CellName,
    string ProcessRole,
    bool IsLivePrimary,
    string PackMlState,
    string SemiE10State,
    string GemControlState,
    string ActiveRecipeId,
    string CarrierId,
    int WipCount,
    int CompletedCount,
    double CycleTactMs,
    double Uph,
    double OeePct,
    double FdcHealthPct,
    bool IsBottleneck,
    string? ActiveAlarm);

public sealed record AmhsVehicleSnapshot(
    string VehicleId,
    string VehicleKind,
    string State,
    double BayPositionPct,
    string CarryingId,
    string TargetStop);

public sealed record FleetLineDashboardSnapshot(
    string LineId,
    string Domain,
    string LineStatus,
    double TotalLineUph,
    double FleetAvgOeePct,
    double LineBalanceEfficiencyPct,
    int TotalWipUnits,
    string BottleneckCellId,
    string BottleneckSummary,
    IReadOnlyList<FleetCellSnapshot> Cells,
    IReadOnlyList<AmhsVehicleSnapshot> Vehicles,
    IReadOnlyList<string> FleetEvents);

/// <summary>
/// Multi-Cell Inline/Bay Fleet Supervisor combining Live Primary EquipmentController telemetry (CELL-02)
/// with Upstream &amp; Downstream Peer Digital Twins, AMHS OHT/AGV tracking, and Theory-of-Constraints Bottleneck Analytics.
/// </summary>
public sealed class MultiCellFleetSupervisor
{
    private sealed class PeerCellState
    {
        public required string CellId { get; init; }
        public required string CellName { get; set; }
        public required string ProcessRole { get; set; }
        public string PackMlState { get; set; } = "Execute";
        public string SemiE10State { get; set; } = "PRD";
        public string GemControlState { get; set; } = "OnlineRemote";
        public string ActiveRecipeId { get; set; } = "RCP_QFN_8x8_STD";
        public string CarrierId { get; set; } = "FOUP-299A";
        public int WipCount { get; set; } = 6;
        public int CompletedCount { get; set; } = 18;
        public double NominalTactMs { get; set; } = 1720.0;
        public double CurrentTactMs { get; set; } = 1720.0;
        public double OeePct { get; set; } = 86.5;
        public double FdcHealthPct { get; set; } = 96.4;
        public string? ActiveAlarm { get; set; }
        public double CycleAccumMs { get; set; }
    }

    private sealed class VehicleState
    {
        public required string VehicleId { get; init; }
        public required string Kind { get; set; }
        public double BayPosPct { get; set; }
        public double SpeedPctPerSec { get; set; }
        public string CarryingId { get; set; } = "EMPTY";
        public string TargetStop { get; set; } = "STOCKER";
    }

    private readonly Lock _sync = new();
    private readonly List<PeerCellState> _peers = [];
    private readonly List<VehicleState> _vehicles = [];
    private readonly List<string> _events = [];
    private string _domain = "Semiconductor";
    private string _lineId = "FAB2-BAY04-BONDING";
    private int _primaryWipBuffer = 8;

    public MultiCellFleetSupervisor(string domain, string activeRecipeId)
    {
        InitializeTopologyUnsafe(domain, activeRecipeId);
    }

    public void ReconfigureDomain(string domain, string activeRecipeId)
    {
        lock (_sync)
        {
            InitializeTopologyUnsafe(domain, activeRecipeId);
        }
    }

    private void InitializeTopologyUnsafe(string domain, string activeRecipeId)
    {
        _domain = domain;
        var isBattery = domain.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
                        domain.Contains("Inline", StringComparison.OrdinalIgnoreCase);

        _lineId = isBattery ? "GIGA-LINE02-STACKING" : "FAB2-BAY04-PACKAGING";
        _peers.Clear();
        _vehicles.Clear();

        if (isBattery)
        {
            _peers.Add(new PeerCellState
            {
                CellId = "CELL-01",
                CellName = "ElectrodeNotcher_01",
                ProcessRole = "전단 전극 노칭기 (Upstream)",
                ActiveRecipeId = activeRecipeId,
                CarrierId = "TRAY-201B",
                WipCount = 12,
                CompletedCount = 42,
                NominalTactMs = 1580.0,
                CurrentTactMs = 1595.0,
                OeePct = 89.4,
                FdcHealthPct = 97.2
            });
            // CELL-02 is LIVE Primary Controller!
            _peers.Add(new PeerCellState
            {
                CellId = "CELL-03",
                CellName = "UltrasonicTabWelder_03",
                ProcessRole = "초음파 탭 용접기 (Downstream 1)",
                ActiveRecipeId = activeRecipeId,
                CarrierId = "TRAY-203B",
                WipCount = 7,
                CompletedCount = 39,
                NominalTactMs = 1940.0,
                CurrentTactMs = 1955.0,
                OeePct = 84.1,
                FdcHealthPct = 93.8
            });
            _peers.Add(new PeerCellState
            {
                CellId = "CELL-04",
                CellName = "EolHipotsInspection_04",
                ProcessRole = "절연저항·치수 EOL 검사기 (Downstream 2)",
                ActiveRecipeId = activeRecipeId,
                CarrierId = "TRAY-204B",
                WipCount = 5,
                CompletedCount = 38,
                NominalTactMs = 1660.0,
                CurrentTactMs = 1670.0,
                OeePct = 91.2,
                FdcHealthPct = 98.5
            });

            _vehicles.Add(new VehicleState { VehicleId = "AGV-01", Kind = "AGV", BayPosPct = 38.0, SpeedPctPerSec = 9.5, CarryingId = "TRAY-301B", TargetStop = "CELL-02 (LP1)" });
            _vehicles.Add(new VehicleState { VehicleId = "AGV-02", Kind = "AGV", BayPosPct = 76.0, SpeedPctPerSec = 11.0, CarryingId = "EMPTY", TargetStop = "CELL-04" });
        }
        else
        {
            _peers.Add(new PeerCellState
            {
                CellId = "CELL-01",
                CellName = "ArPlasmaCleaner_01",
                ProcessRole = "전단 플라즈마 표면세정 (Upstream)",
                ActiveRecipeId = activeRecipeId,
                CarrierId = "FOUP-298A",
                WipCount = 10,
                CompletedCount = 34,
                NominalTactMs = 1620.0,
                CurrentTactMs = 1635.0,
                OeePct = 88.7,
                FdcHealthPct = 97.6
            });
            // CELL-02 is LIVE Primary Controller!
            _peers.Add(new PeerCellState
            {
                CellId = "CELL-03",
                CellName = "AuWireBonder_03",
                ProcessRole = "골드 와이어 본더 (Downstream 1)",
                ActiveRecipeId = activeRecipeId,
                CarrierId = "FOUP-296A",
                WipCount = 9,
                CompletedCount = 31,
                NominalTactMs = 1980.0,
                CurrentTactMs = 1995.0,
                OeePct = 83.6,
                FdcHealthPct = 94.1
            });
            _peers.Add(new PeerCellState
            {
                CellId = "CELL-04",
                CellName = "3DAoiMetrology_04",
                ProcessRole = "후단 3D AOI 비전 검사 (Downstream 2)",
                ActiveRecipeId = activeRecipeId,
                CarrierId = "FOUP-295A",
                WipCount = 6,
                CompletedCount = 30,
                NominalTactMs = 1540.0,
                CurrentTactMs = 1550.0,
                OeePct = 90.8,
                FdcHealthPct = 98.9
            });

            _vehicles.Add(new VehicleState { VehicleId = "OHT-01", Kind = "OHT", BayPosPct = 38.0, SpeedPctPerSec = 12.0, CarryingId = "FOUP-301A", TargetStop = "CELL-02 (LP1)" });
            _vehicles.Add(new VehicleState { VehicleId = "OHT-02", Kind = "OHT", BayPosPct = 82.0, SpeedPctPerSec = 10.5, CarryingId = "FOUP-294A", TargetStop = "STOCKER" });
        }

        AddEventUnsafe($"플릿 라인 토폴로지 초기화 완료: {_lineId} (총 4대 설비 연동)");
    }

    public void Step(double dtMs, LivePrimaryCellMetrics primary, E84PortStatusSnapshot e84)
    {
        lock (_sync)
        {
            foreach (var peer in _peers)
            {
                if (peer.PackMlState == "Execute" && peer.ActiveAlarm is null)
                {
                    peer.SemiE10State = "PRD";
                    peer.CycleAccumMs += dtMs;
                    if (peer.CycleAccumMs >= peer.NominalTactMs)
                    {
                        peer.CycleAccumMs -= peer.NominalTactMs;
                        peer.CompletedCount++;
                        // Subtle deterministic jitter around nominal tact
                        var wave = Math.Sin(peer.CompletedCount * 0.7) * 18.0;
                        peer.CurrentTactMs = Math.Round(peer.NominalTactMs + wave, 1);

                        if (peer.CellId == "CELL-01" && _primaryWipBuffer < 25)
                        {
                            _primaryWipBuffer++;
                        }
                        else if (peer.WipCount > 1)
                        {
                            peer.WipCount--;
                            if (peer.CellId == "CELL-03")
                            {
                                var c4 = _peers.FirstOrDefault(p => p.CellId == "CELL-04");
                                if (c4 is not null && c4.WipCount < 25) c4.WipCount++;
                            }
                        }
                        else
                        {
                            peer.WipCount = 6; // Batch replenished by AMHS
                        }
                    }
                }
                else if (peer.ActiveAlarm is not null)
                {
                    peer.SemiE10State = "UDT";
                }
                else
                {
                    peer.SemiE10State = "SBY";
                }
            }

            // Update AMHS OHT / AGV vehicles along overhead/floor bay track (CELL-01 @ 15%, CELL-02 @ 40%, CELL-03 @ 65%, CELL-04 @ 88%)
            for (var i = 0; i < _vehicles.Count; i++)
            {
                var v = _vehicles[i];
                if (i == 0 && e84.Step != "Idle")
                {
                    // Lock Vehicle #1 right at CELL-02 LoadPort (40% bay coordinate) during active E84 handoff!
                    v.BayPosPct = 40.0;
                    v.TargetStop = $"CELL-02 ({e84.PortId} {e84.Step})";
                    v.CarryingId = e84.CarrierPresent ? e84.CurrentCarrierId : "TRANSFER";
                }
                else
                {
                    v.BayPosPct += v.SpeedPctPerSec * (dtMs / 1000.0);
                    if (v.BayPosPct > 100.0)
                    {
                        v.BayPosPct -= 100.0;
                    }
                    v.TargetStop = v.BayPosPct switch
                    {
                        < 25.0 => "CELL-01",
                        < 50.0 => "CELL-02 (LIVE)",
                        < 75.0 => "CELL-03",
                        < 92.0 => "CELL-04",
                        _ => "BAY STOCKER"
                    };
                }
            }
        }
    }

    public (bool Accepted, string Message, PackMlCommand? PrimaryPackMlCmd, string? PrimaryRecipeId) ApplyFleetCommand(
        string command,
        string? targetCellId = null,
        string? recipeId = null)
    {
        lock (_sync)
        {
            var normCmd = (command ?? "").Trim().ToUpperInvariant();
            var targetAll = string.IsNullOrWhiteSpace(targetCellId) || targetCellId.Equals("ALL", StringComparison.OrdinalIgnoreCase);

            IEnumerable<PeerCellState> TargetPeers() =>
                targetAll
                    ? _peers
                    : _peers.Where(p => p.CellId.Equals(targetCellId, StringComparison.OrdinalIgnoreCase));

            var touchesPrimary = targetAll || string.Equals(targetCellId, "CELL-02", StringComparison.OrdinalIgnoreCase);

            switch (normCmd)
            {
                case "START_ALL":
                case "START":
                    foreach (var p in TargetPeers())
                    {
                        if (p.ActiveAlarm is null)
                        {
                            p.PackMlState = "Execute";
                            p.SemiE10State = "PRD";
                        }
                    }
                    AddEventUnsafe($"라인 일괄 운전 기동(START) 지령 하달 (대상: {(targetAll ? "전 설비 CELL-01~04" : targetCellId)})");
                    return (true, "라인 일괄 가동(START) 명령이 전송되었습니다.", touchesPrimary ? PackMlCommand.Start : null, null);

                case "HOLD_ALL":
                case "HOLD":
                    foreach (var p in TargetPeers())
                    {
                        if (p.PackMlState == "Execute")
                        {
                            p.PackMlState = "Held";
                            p.SemiE10State = "SBY";
                        }
                    }
                    AddEventUnsafe($"라인 일괄 일시정지(HOLD) 지령 하달 (대상: {(targetAll ? "전 설비 CELL-01~04" : targetCellId)})");
                    return (true, "라인 일괄 일시정지(HOLD) 명령이 전송되었습니다.", touchesPrimary ? PackMlCommand.Hold : null, null);

                case "UNHOLD_ALL":
                case "UNHOLD":
                    foreach (var p in TargetPeers())
                    {
                        if (p.PackMlState == "Held" && p.ActiveAlarm is null)
                        {
                            p.PackMlState = "Execute";
                            p.SemiE10State = "PRD";
                        }
                    }
                    AddEventUnsafe($"라인 일괄 재개(UNHOLD) 지령 하달 (대상: {(targetAll ? "전 설비 CELL-01~04" : targetCellId)})");
                    return (true, "라인 일괄 재개(UNHOLD) 명령이 전송되었습니다.", touchesPrimary ? PackMlCommand.Unhold : null, null);

                case "RESET_ALL":
                case "RESET":
                    foreach (var p in TargetPeers())
                    {
                        p.ActiveAlarm = null;
                        p.PackMlState = "Idle";
                        p.SemiE10State = "SBY";
                    }
                    AddEventUnsafe($"라인 일괄 리셋(RESET) 지령 하달 (대상: {(targetAll ? "전 설비 CELL-01~04" : targetCellId)})");
                    return (true, "라인 일괄 리셋(RESET) 완료.", touchesPrimary ? PackMlCommand.Reset : null, null);

                case "BROADCAST_RECIPE":
                    if (string.IsNullOrWhiteSpace(recipeId))
                    {
                        return (false, "배포할 레시피 ID를 지정하십시오.", null, null);
                    }
                    foreach (var p in TargetPeers())
                    {
                        p.ActiveRecipeId = recipeId;
                    }
                    AddEventUnsafe($"라인 전 설비 레시피 동기화 배포 완료: '{recipeId}'");
                    return (true, $"전 설비 레시피 '{recipeId}' 동기화 완료.", null, touchesPrimary ? recipeId : null);

                case "INJECT_PEER_DOWN":
                {
                    var peerId = string.IsNullOrWhiteSpace(targetCellId) || targetCellId == "CELL-02" ? "CELL-03" : targetCellId;
                    var peer = _peers.FirstOrDefault(p => p.CellId.Equals(peerId, StringComparison.OrdinalIgnoreCase));
                    if (peer is null) return (false, $"대상 설비 '{peerId}'를 찾을 수 없습니다.", null, null);

                    peer.ActiveAlarm = $"#2901 {peer.CellName} Servo Overload / Interlock Hold";
                    peer.PackMlState = "Aborted";
                    peer.SemiE10State = "UDT";
                    peer.FdcHealthPct = 61.5;
                    AddEventUnsafe($"⚠️ [{peer.CellId}] 설비 다운 이벤트 발생: {peer.ActiveAlarm} -> 후단 병목 전환");
                    return (true, $"[{peer.CellId}] 설비 고장(UDT) 시뮬레이션 주입 완료.", null, null);
                }

                case "CLEAR_PEER_DOWN":
                {
                    foreach (var p in TargetPeers())
                    {
                        p.ActiveAlarm = null;
                        p.FdcHealthPct = 96.8;
                        p.PackMlState = "Execute";
                        p.SemiE10State = "PRD";
                    }
                    AddEventUnsafe("✅ 주변 셀 고장 복구 및 라인 정상 재가동(Execute) 전환 완료");
                    return (true, "주변 설비 알람 해제 및 정상 가동 복구 완료.", null, null);
                }

                default:
                    return (false, $"지원하지 않는 플릿 지령입니다: '{command}'", null, null);
            }
        }
    }

    public FleetLineDashboardSnapshot GetSnapshot(LivePrimaryCellMetrics primary, E84PortStatusSnapshot e84)
    {
        lock (_sync)
        {
            var effectivePrimaryTact = primary.LastCycleTactMs > 50.0 ? primary.LastCycleTactMs : 1810.0;
            var primaryUph = primary.PackMlState == PackMlState.Execute && primary.ActiveAlarmText is null
                ? Math.Round(3_600_000.0 / effectivePrimaryTact, 1)
                : 0.0;

            var rawCells = new List<(string Id, string Name, string Role, bool IsPrimary, string PackMl, string E10, string Gem, string Recipe, string Carrier, int Wip, int Done, double Tact, double Uph, double Oee, double Health, string? Alarm)>();

            var c1 = _peers.FirstOrDefault(p => p.CellId == "CELL-01");
            if (c1 is not null)
            {
                var uph1 = c1.PackMlState == "Execute" && c1.ActiveAlarm is null ? Math.Round(3_600_000.0 / c1.CurrentTactMs, 1) : 0.0;
                rawCells.Add((c1.CellId, c1.CellName, c1.ProcessRole, false, c1.PackMlState, c1.SemiE10State, c1.GemControlState, c1.ActiveRecipeId, c1.CarrierId, c1.WipCount, c1.CompletedCount, c1.CurrentTactMs, uph1, c1.OeePct, c1.FdcHealthPct, c1.ActiveAlarm));
            }

            // CELL-02: Live Primary EquipmentController!
            rawCells.Add((
                "CELL-02",
                $"{primary.EquipmentName} [LIVE]",
                "핵심 메인 공정 설비 (실시간 제어 코어)",
                true,
                primary.PackMlState.ToString(),
                primary.SemiE10State,
                primary.GemControlState,
                primary.ActiveRecipeId,
                e84.CurrentCarrierId,
                _primaryWipBuffer,
                primary.CompletedCount,
                Math.Round(effectivePrimaryTact, 1),
                primaryUph,
                Math.Round(primary.OeePct, 1),
                Math.Round(primary.FdcHealthPct, 1),
                primary.ActiveAlarmText));

            foreach (var p in _peers.Where(x => x.CellId != "CELL-01"))
            {
                var uphP = p.PackMlState == "Execute" && p.ActiveAlarm is null ? Math.Round(3_600_000.0 / p.CurrentTactMs, 1) : 0.0;
                rawCells.Add((p.CellId, p.CellName, p.ProcessRole, false, p.PackMlState, p.SemiE10State, p.GemControlState, p.ActiveRecipeId, p.CarrierId, p.WipCount, p.CompletedCount, p.CurrentTactMs, uphP, p.OeePct, p.FdcHealthPct, p.ActiveAlarm));
            }

            // Bottleneck identification (Theory of Constraints):
            // 1. Any cell in UDT / Alarm (`ActiveAlarm != null`) is an immediate zero-UPH line blocker!
            // 2. Otherwise, the cell with the highest CycleTactMs (lowest capacity UPH) is the line bottleneck.
            var alarmedCell = rawCells.FirstOrDefault(c => c.Alarm is not null);
            string bottleneckId;
            string bottleneckSummary;
            if (alarmedCell.Id is not null)
            {
                bottleneckId = alarmedCell.Id;
                bottleneckSummary = $"{alarmedCell.Id} ({alarmedCell.Name}) 알람 정지로 인한 라인 블로킹 — {alarmedCell.Alarm}";
            }
            else
            {
                var slowest = rawCells.OrderByDescending(c => c.Tact).First();
                bottleneckId = slowest.Id;
                bottleneckSummary = $"{slowest.Id} ({slowest.Name}) 최고 택트타임 {slowest.Tact:F0}ms (제약 용량 {Math.Round(3_600_000.0 / slowest.Tact, 0)} UPH)";
            }

            var maxTact = rawCells.Max(c => c.Tact);
            var avgTact = rawCells.Average(c => c.Tact);
            var lineBalancePct = maxTact > 0 ? Math.Round((avgTact / maxTact) * 100.0, 1) : 100.0;

            // Effective line UPH is bounded by the minimum active UPH across series inline cells (or bottleneck capacity if running)
            var anyDown = rawCells.Any(c => c.Alarm is not null);
            var allRunning = rawCells.All(c => c.PackMl == "Execute" && c.Alarm is null);
            var effectiveLineUph = anyDown
                ? 0.0
                : (allRunning
                    ? rawCells.Min(c => c.Uph)
                    : Math.Round(3_600_000.0 / maxTact, 1));

            var lineStatus = anyDown
                ? "DOWN_ALARM"
                : (allRunning ? "RUNNING" : (rawCells.Any(c => c.PackMl == "Held") ? "PARTIAL_HOLD" : "STANDBY"));

            var cellSnapshots = rawCells.Select(c => new FleetCellSnapshot(
                c.Id,
                c.Name,
                c.Role,
                c.IsPrimary,
                c.PackMl,
                c.E10,
                c.Gem,
                c.Recipe,
                c.Carrier,
                c.Wip,
                c.Done,
                c.Tact,
                c.Uph,
                c.Oee,
                c.Health,
                c.Id == bottleneckId,
                c.Alarm)).ToList();

            var vehicleSnapshots = _vehicles.Select((v, idx) => new AmhsVehicleSnapshot(
                v.VehicleId,
                v.Kind,
                idx == 0 && e84.Step != "Idle" ? $"PIO_{e84.Step}" : "CRUISING",
                Math.Round(v.BayPosPct, 1),
                v.CarryingId,
                v.TargetStop)).ToList();

            return new FleetLineDashboardSnapshot(
                _lineId,
                _domain,
                lineStatus,
                effectiveLineUph,
                Math.Round(rawCells.Average(c => c.Oee), 1),
                lineBalancePct,
                rawCells.Sum(c => c.Wip),
                bottleneckId,
                bottleneckSummary,
                cellSnapshots,
                vehicleSnapshots,
                _events.AsEnumerable().Reverse().Take(20).ToList());
        }
    }

    private void AddEventUnsafe(string text)
    {
        _events.Add($"[{DateTime.UtcNow:HH:mm:ss}] {text}");
        if (_events.Count > 60) _events.RemoveAt(0);
    }
}
