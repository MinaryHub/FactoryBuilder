using FactoryBuilder.Core.Analytics;
using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Diagnostics;
using FactoryBuilder.Core.Logistics;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.MotionAndRt;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Core.Production;
using FactoryBuilder.Core.Safety;
using FactoryBuilder.Core.Traceability;
using FactoryBuilder.Core.Vision;
using FactoryBuilder.Drivers;
using FactoryBuilder.Drivers.Protocols;
using FactoryBuilder.Sequencer.Diagnostics;
using FactoryBuilder.Sequencer.Scripting;
using FactoryBuilder.SimEngine;

namespace FactoryBuilder.Sequencer;

public sealed record CustomHookOutcome(bool Succeeded, int? AlarmCode = null, string? Detail = null);

public delegate CustomHookOutcome CustomSequenceHook(
    EquipmentRuntimeContext ctx,
    VirtualPlantSimulator? sim,
    string argument);

public sealed class FsmUnitRunner
{
    private readonly UnitSpec _spec;
    private readonly EquipmentRuntimeContext _ctx;
    private readonly VirtualPlantSimulator? _sim;
    private readonly RoslynScriptCompiler _scriptCompiler;
    private readonly Action<string> _scriptLogger;
    private readonly IReadOnlyDictionary<string, CustomSequenceHook> _hooks;
    private readonly VisionPipelineService? _vision;
    private readonly Dictionary<string, FsmStateSpec> _states;
    private readonly HashSet<string> _breakpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (double TotalMs, double LastMs, double MaxMs, int Hits)> _stepStats = new(StringComparer.OrdinalIgnoreCase);

    private FsmStateSpec _currentState;
    private bool _entryExecuted;
    private bool _customHookCompleted;
    private double _stepElapsedMs;
    private double _cycleElapsedMs;
    private bool _stepGateGranted;
    private bool _entrySucceeded;      // 이번 방문에서 진입 동작이 끝까지 받아들여졌는가
    private bool _cycleCounted;        // 이번 방문에서 완료 수량을 이미 셌는가
    private bool _retryAfterAlarm;     // 알람으로 멈춘 뒤의 재개인가 (작업자 일시정지 뒤의 재개와 구분)
    private double _dwellTargetMs;
    private double? _relativeMoveTarget; // 상대 이동의 최종 목표. 중간에 멈췄다 재개해도 같은 곳으로 간다

    public string UnitId => _spec.Id;
    public string UnitName => _spec.Name;
    public string ActiveStateId => _currentState.Id;
    public string ActiveStateName => _currentState.Name;
    public double StepElapsedMs => Math.Round(_stepElapsedMs, 1);
    public int CompletedCycles { get; private set; }
    public double LastCycleTimeMs { get; private set; }
    public bool HasCycleCompleteNode { get; }
    public bool IsStepPaused { get; private set; }

    /// <summary>이 유닛의 현재 스텝이 알람으로 멈췄으면 그 알람 코드.</summary>
    public int? FaultAlarmCode { get; private set; }
    public IReadOnlyCollection<string> Breakpoints => _breakpoints;

    public event Action<string, string, string>? StateTransitioned;
    public event Action<string, int, double>? UnitCycleCompleted;

    public FsmUnitRunner(
        UnitSpec spec,
        EquipmentRuntimeContext ctx,
        VirtualPlantSimulator? sim,
        RoslynScriptCompiler scriptCompiler,
        Action<string> scriptLogger,
        IReadOnlyDictionary<string, CustomSequenceHook> hooks,
        VisionPipelineService? vision = null)
    {
        _spec = spec;
        _ctx = ctx;
        _sim = sim;
        _scriptCompiler = scriptCompiler;
        _scriptLogger = scriptLogger;
        _hooks = hooks;
        _vision = vision;
        _states = spec.States.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        _currentState = _states[spec.InitialStateId];
        HasCycleCompleteNode = spec.States.Any(s => s.NodeType.Equals("CycleComplete", StringComparison.OrdinalIgnoreCase));
    }

    public bool ToggleBreakpoint(string stateId)
    {
        if (!_states.ContainsKey(stateId)) return false;
        if (!_breakpoints.Add(stateId))
        {
            _breakpoints.Remove(stateId);
            if (ActiveStateId.Equals(stateId, StringComparison.OrdinalIgnoreCase))
            {
                IsStepPaused = false;
            }
            return false;
        }
        return true;
    }

    public void GrantSingleStepAdvance()
    {
        _stepGateGranted = true;
        IsStepPaused = false;
    }

    public void ClearStepPause()
    {
        IsStepPaused = false;
        _stepGateGranted = false;
    }

    public void ResetToInitial(bool resetCounters = false)
    {
        EnterState(_states[_spec.InitialStateId]);
        _cycleElapsedMs = 0;
        IsStepPaused = false;
        _stepGateGranted = false;
        if (resetCounters)
        {
            CompletedCycles = 0;
            LastCycleTimeMs = 0;
            _stepStats.Clear();
        }
    }

    public IReadOnlyList<StepTimingStat> GetStepTimings() =>
        _spec.States
            .Where(s => _stepStats.ContainsKey(s.Id))
            .Select(s =>
            {
                var st = _stepStats[s.Id];
                return new StepTimingStat(
                    UnitId,
                    s.Id,
                    s.Name,
                    Math.Round(st.LastMs, 1),
                    Math.Round(st.TotalMs / Math.Max(1, st.Hits), 1),
                    Math.Round(st.MaxMs, 1),
                    st.Hits);
            })
            .ToList();

    private void EnterState(FsmStateSpec state)
    {
        _currentState = state;
        _entryExecuted = false;
        _entrySucceeded = false;
        _cycleCounted = false;
        _retryAfterAlarm = false;
        _customHookCompleted = false;
        _relativeMoveTarget = null;
        _dwellTargetMs = 0;
        _stepElapsedMs = 0;
        FaultAlarmCode = null;
    }

    /// <summary>
    /// 일시정지에서 재개: 멈춘 스텝을 이어 간다. 축·실린더·진공 명령은 일시정지 때 멈췄을 수 있어 다시 보내지만,
    /// 이미 끝난 신호 쓰기·수량 집계·스크립트는 되풀이하지 않는다 (같은 제품을 두 번 세거나 자재를 두 번 요청하지 않도록).
    /// 알람 뒤의 재시도라면 스크립트·출력은 다시 실행한다.
    /// </summary>
    public void ReenterCurrentState()
    {
        _entryExecuted = false;
        _stepElapsedMs = 0;
        IsStepPaused = false;
        FaultAlarmCode = null;
    }

    /// <summary>알람으로 멈춘 스텝을 건너뛰고 다음 스텝으로 간다. 다음 스텝이 여럿이면 toStateId로 고른다.</summary>
    public bool TrySkipCurrentState(string? toStateId, out string message)
    {
        var next = string.IsNullOrWhiteSpace(toStateId)
            ? _currentState.Transitions.FirstOrDefault()
            : _currentState.Transitions.FirstOrDefault(t => t.ToStateId.Equals(toStateId, StringComparison.OrdinalIgnoreCase));
        if (next is null || !_states.TryGetValue(next.ToStateId, out var target))
        {
            message = $"'{_currentState.Name}' 다음으로 갈 스텝이 없습니다.";
            return false;
        }
        var prev = _currentState;
        EnterState(target);
        StateTransitioned?.Invoke(UnitId, prev.Id, target.Id);
        message = $"{UnitName}: '{prev.Name}'을(를) 건너뛰고 '{target.Name}'(으)로 갑니다.";
        return true;
    }

    private bool ShouldRunEntryAction()
    {
        // '알람 띄우고 멈춤' 스텝은 작업자가 확인하고 재개하면 다음으로 넘어간다
        if (_retryAfterAlarm && _currentState.Action.Command == "RaiseAlarm") return false;
        if (!_entrySucceeded) return true; // 처음 들어왔거나 지난번에 거부됨
        return _currentState.Action.Command switch
        {
            "MoveAxisNamed" or "MoveAxisAbs" or "MoveAxisRel" or "CylinderActuate" or "VacuumActuate" => true,
            "InvokeCustomHook" or "SetOutput" or "SetAnalog" => _retryAfterAlarm,
            _ => false
        };
    }

    public bool Tick(double dtMs, bool globalSingleStepMode, out int? raisedAlarmCode)
    {
        raisedAlarmCode = null;
        _cycleElapsedMs += dtMs;

        if (!_entryExecuted)
        {
            _entryExecuted = true;
            _stepElapsedMs = 0;

            if (ShouldRunEntryAction())
            {
                _customHookCompleted = false;
                var entryRes = ExecuteEntryAction(_currentState.Action);
                if (!entryRes.Accepted)
                {
                    // 알람 코드가 없으면 '스텝 동작 거부'로라도 알린다. 이유 없이 일시정지만 되면 조치할 수 없다.
                    var rejectCode = entryRes.AlarmCode is > 0 ? entryRes.AlarmCode.Value
                        : _currentState.TimeoutAlarmCode > 0 ? _currentState.TimeoutAlarmCode
                        : EquipmentController.AlarmStepRejected;
                    return RaiseStepAlarm(rejectCode, entryRes.Message, out raisedAlarmCode);
                }
                _entrySucceeded = true;
            }
            _retryAfterAlarm = false;

            if (!_cycleCounted && _currentState.NodeType.Equals("CycleComplete", StringComparison.OrdinalIgnoreCase))
            {
                _cycleCounted = true;
                CompletedCycles++;
                LastCycleTimeMs = Math.Round(_cycleElapsedMs, 1);
                _cycleElapsedMs = 0;
                UnitCycleCompleted?.Invoke(UnitId, CompletedCycles, LastCycleTimeMs);
            }
        }
        else if (!IsStepPaused)
        {
            _stepElapsedMs += dtMs;
        }

        var scope = new ExpressionScope(_stepElapsedMs >= _dwellTargetMs, _customHookCompleted, _stepElapsedMs);

        foreach (var tr in _currentState.Transitions)
        {
            if (EquipmentExpressionEvaluator.EvaluateBoolean(tr.Condition, _ctx, scope))
            {
                var hitBreakpoint = _breakpoints.Contains(_currentState.Id);
                if ((globalSingleStepMode || hitBreakpoint) && !_stepGateGranted)
                {
                    IsStepPaused = true;
                    return false;
                }

                _stepGateGranted = false;
                IsStepPaused = false;
                var prevId = _currentState.Id;
                var finishedMs = Math.Max(dtMs, _stepElapsedMs);
                if (_stepStats.TryGetValue(prevId, out var curStat))
                {
                    _stepStats[prevId] = (curStat.TotalMs + finishedMs, finishedMs, Math.Max(curStat.MaxMs, finishedMs), curStat.Hits + 1);
                }
                else
                {
                    _stepStats[prevId] = (finishedMs, finishedMs, finishedMs, 1);
                }

                EnterState(_states[tr.ToStateId]);
                StateTransitioned?.Invoke(UnitId, prevId, _currentState.Id);
                return false;
            }
        }

        if (!IsStepPaused && _currentState.TimeoutMs > 0 && _stepElapsedMs >= _currentState.TimeoutMs)
        {
            var code = _currentState.TimeoutAlarmCode > 0 ? _currentState.TimeoutAlarmCode : EquipmentController.AlarmStepTimeout;
            var waiting = string.Join(" 또는 ", _currentState.Transitions.Select(t => t.Condition).Where(c => !string.IsNullOrWhiteSpace(c)));
            return RaiseStepAlarm(code, $"'{_currentState.Name}' {_currentState.TimeoutMs}ms 시간 초과{(waiting.Length > 0 ? $" — 기다린 조건: {waiting}" : "")}", out raisedAlarmCode);
        }

        return false;
    }

    private bool RaiseStepAlarm(int code, string detail, out int? raisedAlarmCode)
    {
        _ctx.Alarms.Raise(code, $"{UnitId}.{_currentState.Id}", detail);
        raisedAlarmCode = code;
        FaultAlarmCode = code;
        _retryAfterAlarm = true;
        return true;
    }

    private CommandResult StartMove(StateActionSpec action, bool relative)
    {
        if (!_ctx.Axes.TryGetValue(action.Target, out var axis)) return CommandResult.Rejected($"축 '{action.Target}'이(가) 없습니다.");
        var (posText, velText) = StepArgument.SplitMove(action.Argument);
        if (!EquipmentExpressionEvaluator.TryEvaluateNumber(posText, _ctx, out var pos, out var posError))
            return CommandResult.Rejected($"{action.Target} 이동 {(relative ? "거리" : "위치")} 오류: {posError}");
        var velocity = axis.Spec.MaxVelocity;
        if (velText is not null)
        {
            if (!EquipmentExpressionEvaluator.TryEvaluateNumber(velText, _ctx, out velocity, out var velError)) return CommandResult.Rejected($"{action.Target} 이동 속도 오류: {velError}");
            if (velocity <= 0) return CommandResult.Rejected($"{action.Target} 이동 속도는 0보다 커야 합니다 (계산값 {velocity}).");
        }
        if (relative) pos = _relativeMoveTarget ??= axis.ActualPos + pos;
        return axis.MoveAbsolute(pos, velocity);
    }

    private CommandResult ExecuteEntryAction(StateActionSpec action)
    {
        switch (action.Command)
        {
            case "None":
            case "IncrementCycleCount":
                return CommandResult.Ok();

            case "DwellRecipeParam":
                _dwellTargetMs = _ctx.Recipes.GetParam(action.Argument, 50.0);
                return CommandResult.Ok();

            case "Dwell":
                if (!EquipmentExpressionEvaluator.TryEvaluateNumber(action.Argument, _ctx, out var dwell, out var dwellError))
                    return CommandResult.Rejected($"대기 시간 오류: {dwellError}");
                _dwellTargetMs = Math.Max(0, dwell);
                return CommandResult.Ok();

            case "SetSignal":
                var val = action.Argument.Equals("true", StringComparison.OrdinalIgnoreCase) || action.Argument == "1";
                return _ctx.WriteSignal(action.Target, val)
                    ? CommandResult.Ok($"Signal {action.Target} = {val}")
                    : CommandResult.Rejected($"핸드셰이크 신호 '{action.Target}'이(가) 없습니다.");

            case "SetOutput":
                if (StepArgument.ParseOnOff(action.Argument) is not { } on)
                    return CommandResult.Rejected($"출력 값 '{action.Argument}'은(는) On 또는 Off여야 합니다.");
                return _ctx.WriteDigitalOutput(action.Target, on);

            case "SetAnalog":
                if (!EquipmentExpressionEvaluator.TryEvaluateNumber(action.Argument, _ctx, out var aoVal, out var aoError))
                    return CommandResult.Rejected($"아날로그 출력 값 오류: {aoError}");
                return _ctx.WriteAnalogOutput(action.Target, aoVal)
                    ? CommandResult.Ok($"AO {action.Target} = {aoVal:F2}")
                    : CommandResult.Rejected($"아날로그 출력 '{action.Target}' 쓰기 거부 (미정의 또는 비상정지 상태).");

            case "MoveAxisNamed":
                if (!_ctx.Axes.TryGetValue(action.Target, out var axis))
                    return CommandResult.Rejected($"축 '{action.Target}'이(가) 없습니다.");
                return axis.MoveNamed(action.Argument);

            case "MoveAxisAbs":
                return StartMove(action, relative: false);

            case "MoveAxisRel":
                return StartMove(action, relative: true);

            case "CylinderActuate":
                if (!_ctx.Cylinders.TryGetValue(action.Target, out var cyl))
                    return CommandResult.Rejected($"실린더 '{action.Target}'이(가) 없습니다.");
                return action.Argument.Equals("Fwd", StringComparison.OrdinalIgnoreCase)
                    ? cyl.ActuateFwd()
                    : cyl.ActuateBwd();

            case "VacuumActuate":
                if (!_ctx.Vacuums.TryGetValue(action.Target, out var vac))
                    return CommandResult.Rejected($"진공 패드 '{action.Target}'이(가) 없습니다.");
                if (action.Argument.Equals("Off", StringComparison.OrdinalIgnoreCase)) return vac.TurnOff();
                return action.Argument.Equals("Suction", StringComparison.OrdinalIgnoreCase)
                    ? vac.SuctionOn()
                    : vac.ReleaseWithBlow();

            case "JudgePart":
                var judged = EquipmentExpression.Parse(action.Argument);
                if (!judged.Succeeded || judged.Root is null) return CommandResult.Rejected($"양품 판정 조건 오류: {judged.Error ?? "조건이 비어 있습니다."}");
                _ctx.EnqueuePartJudgement(EquipmentExpressionEvaluator.EvaluateBoolean(action.Argument, _ctx));
                return CommandResult.Ok();

            case "RaiseAlarm":
                return int.TryParse(action.Target, out var raiseCode) && raiseCode > 0
                    ? CommandResult.Rejected(string.IsNullOrWhiteSpace(action.Argument) ? _currentState.Name : action.Argument, raiseCode)
                    : CommandResult.Rejected($"알람 코드 '{action.Target}'이(가) 숫자가 아닙니다.");

            case "InvokeCustomHook":
                // Priority 1: Dynamic Roslyn C# Script if ScriptPreview contains executable C# code
                if (!string.IsNullOrWhiteSpace(action.ScriptPreview) &&
                    (action.Target.Equals("RoslynDynamicScript", StringComparison.OrdinalIgnoreCase) ||
                     !_hooks.ContainsKey(action.Target)))
                {
                    var (compiled, report) = _scriptCompiler.GetOrCompile(action.ScriptPreview);
                    if (compiled is null)
                    {
                        var firstErr = report.Diagnostics.FirstOrDefault();
                        var errMsg = firstErr is not null
                            ? $"Roslyn Error (L{firstErr.Line}:{firstErr.Column}) {firstErr.Code}: {firstErr.Message}"
                            : "Roslyn compilation failed.";
                        return CommandResult.Rejected(errMsg, _currentState.TimeoutAlarmCode > 0 ? _currentState.TimeoutAlarmCode : 3001);
                    }

                    try
                    {
                        var execCtx = new ScriptExecutionContext(_ctx, _sim, _scriptLogger, _vision);
                        var scriptRes = compiled.Execute(execCtx);
                        if (!scriptRes.Succeeded)
                        {
                            return CommandResult.Rejected(scriptRes.Message, scriptRes.AlarmCode);
                        }
                        _customHookCompleted = true;
                        return CommandResult.Ok(scriptRes.Message);
                    }
                    catch (Exception ex)
                    {
                        return CommandResult.Rejected($"Script runtime exception: {ex.Message}", 3001);
                    }
                }

                // Priority 2: Pre-registered native C# delegate hook
                if (_hooks.TryGetValue(action.Target, out var hook))
                {
                    CustomHookOutcome res;
                    try
                    {
                        res = hook(_ctx, _sim, action.Argument);
                    }
                    catch (Exception ex)
                    {
                        return CommandResult.Rejected($"내장 동작 '{action.Target}' 실행 중 오류: {ex.Message}", 3001);
                    }
                    if (!res.Succeeded)
                        return CommandResult.Rejected(res.Detail ?? "Custom hook failed", res.AlarmCode);
                    _customHookCompleted = true;
                    return CommandResult.Ok(res.Detail ?? "Hook OK");
                }

                return CommandResult.Rejected($"Custom C# hook '{action.Target}' is not registered and no script body was provided.");

            default:
                // 모르는 동작을 성공으로 넘기면 실제로는 아무것도 하지 않은 채 다음 스텝으로 간다
                return CommandResult.Rejected($"알 수 없는 동작 '{action.Command}'입니다.");
        }
    }
}

public sealed record RuntimeEventLog(DateTime TimestampUtc, string Category, string Message);

public sealed class EquipmentController : IDisposable
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, CustomSequenceHook> _customHooks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RuntimeEventLog> _logs = [];

    public EquipmentRuntimeContext Context { get; private set; }
    public VirtualPlantSimulator Simulator { get; private set; }
    public RoslynScriptCompiler ScriptCompiler { get; } = new();
    public FieldDriverManager Drivers { get; }
    public AuditHistoryStore AuditStore { get; }
    public VisionPipelineService Vision { get; }
    public FdcAnalyticsService Analytics { get; }
    public SubstrateMapManager WaferMap { get; }
    public SemiE10OeeTracker OeeTracker { get; }
    public IoForceCommissioningManager Commissioning { get; }
    public SemiE84Handshaker E84Port { get; }
    public MultiCellFleetSupervisor FleetSupervisor { get; }
    public RfidAndGenealogyManager Genealogy { get; }
    public RunToRunApcController R2RController { get; }
    public BlackboxFlightRecorder Blackbox { get; } = new(160, 15);
    public LinuxRtKernelAndWatchdogMonitor RtMonitor { get; } = new();
    public HighSpeedTraceBuffer TraceBuffer { get; } = new(500);
    public PackMlStateMachine PackMl { get; } = new();

    /// <summary>알람 발생·해제 이력 (재시작 후에도 유지).</summary>
    public AlarmHistoryStore AlarmHistory { get; }

    /// <summary>운전별·시간대별 생산 실적 (재시작 후에도 유지).</summary>
    public ProductionHistoryStore Production { get; }

    private readonly RuntimeStateStore _runtimeState;

    /// <summary>
    /// 프로젝트의 오류 때문에 운전을 시작하면 안 되는 이유 (Host가 검증 결과를 넣는다). 비어 있지 않으면 [시작]을 거부한다.
    /// </summary>
    public IReadOnlyList<string> StartBlockers { get; set; } = [];
    public IReadOnlyList<FsmUnitRunner> Units { get; private set; } = [];
    public bool SimulationEnabled { get; set; } = true;

    /// <summary>실장비 모드 (프로젝트 equipment.plantMode=Real 또는 환경변수 FB_PLANT_MODE=Real).</summary>
    public bool RealPlantMode { get; private set; }

    /// <summary>실장비 I/O 설정 문제 (주소 오류 등). 화면과 로그에 보여 준다.</summary>
    public IReadOnlyList<string> RealIoProblems { get; private set; } = [];

    /// <summary>실장비 입력 통신이 이 시간 넘게 응답이 없으면 끊김으로 본다.</summary>
    public TimeSpan RealIoStaleAfter { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>통신 시작 직후 첫 연결을 기다리는 시간 (이 동안은 끊김으로 보지 않음).</summary>
    public TimeSpan RealIoStartupGrace { get; set; } = TimeSpan.FromSeconds(3);

    private long _realIoStartedTimestamp;
    private IReadOnlyList<PlcPositioningAxis> _plcAxes = [];
    private int[] _aoChannels = [];
    private bool _realIoFaultActive;
    private readonly System.Threading.Channels.Channel<Action> _persistChannel =
        System.Threading.Channels.Channel.CreateUnbounded<Action>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _persistWorker;
    private int _pendingPersistCount;

    /// <summary>
    /// true면 BangDB 히스토리안 기록을 백그라운드 Channel 워커로 비동기 처리해 제어 스캔(StepCycle) 지터를 방지한다.
    /// Host 런타임에서 true로 켜며, 동기 결정론 테스트에서는 기본 false로 유지한다.
    /// </summary>
    public bool AsyncPersistence { get; set; }

    public const int AlarmRealIoLost = 8100;
    public const int AlarmAxisNotHomed = 8200;
    public const int AlarmPlcHeartbeatLost = 8101;
    public const int AlarmRetractFailed = 8203;
    public const int AlarmScanFault = 9001;
    public const int AlarmStepRejected = 9002;
    public const int AlarmStepTimeout = 9999;

    public static bool ResolveRealPlantMode(EquipmentProject project)
    {
        if (project.ForceSimulation) return false;
        var env = Environment.GetEnvironmentVariable("FB_PLANT_MODE");
        var mode = string.IsNullOrWhiteSpace(env) ? project.Equipment.PlantMode : env;
        return string.Equals(mode?.Trim(), "Real", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 실장비/가상 모드를 적용한다. 실장비 모드에서는 가상 설비가 입력을 쓰지 않고, 프로젝트의 입력은 통신에서 받기 전까지 OFF/0,
    /// 출력은 처음 켤 때 OFF/0으로 둔다. 축은 원점이 잡혀야 움직인다.
    /// </summary>
    private void ApplyPlantMode(bool coldStart)
    {
        var wasReal = RealPlantMode;
        RealPlantMode = ResolveRealPlantMode(Context.Project);
        SimulationEnabled = !RealPlantMode;
        Context.RealPlantMode = RealPlantMode;
        Analytics.RealPlantMode = RealPlantMode;
        ConfigureHeartbeat();
        _aoChannels = Context.Project.IoPoints.Where(p => p.Direction == "AO").Select(p => p.Channel).Distinct().ToArray();
        // 가상 → 실장비로 바뀌는 순간에는 가상 운전에서 켜져 있던 출력이 실제 장비로 나가면 안 된다: 모두 OFF/0으로 시작
        var resetOutputs = coldStart || (RealPlantMode && !wasReal);
        foreach (var axis in Context.Axes.Values) axis.RequireHomedForMotion = RealPlantMode;

        if (RealPlantMode && resetOutputs)
        {
            // 가상 운전에서 남은 "원점 완료" 표시를 지운다. 실장비 축 상태는 모션 드라이버가 알려 준 값만 믿는다.
            foreach (var axis in Context.Axes.Values)
            {
                var snap = Context.Bus.ReadAxis(axis.Spec.AxisIndex);
                Context.Bus.WriteAxisFeedback(axis.Spec.AxisIndex, snap.ActualPos, 0.0, FactoryBuilder.Core.Hal.AxisStatusFlags.None);
            }
        }

        if (RealPlantMode)
        {
            foreach (var io in Context.Project.IoPoints)
            {
                if (io.Direction == "DI") Context.Bus.WriteDi(io.Channel, false);
                else if (io.Direction == "DO" && resetOutputs) Context.Bus.WriteDo(io.Channel, false);
                else if (io.Direction == "AI") Context.Bus.WriteAi(io.Channel, 0.0);
                else if (io.Direction == "AO" && resetOutputs) Context.Bus.WriteAo(io.Channel, 0.0);
            }
        }

        var problems = Drivers.ConfigureRealIo(Context.Project, RealPlantMode).ToList();
        _plcAxes = RealPlantMode ? Drivers.BuildPlcAxes(Context.Project, Context.Bus, problems) : [];
        foreach (var axis in Context.Axes.Values)
        {
            axis.MotionProvider = _plcAxes.FirstOrDefault(p => p.AxisId == axis.Spec.Id);
        }
        RealIoProblems = problems;
        _realIoStartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _realIoFaultActive = false;
        foreach (var problem in RealIoProblems) LogEvent("RealIO", problem);
        if (RealPlantMode) LogEvent("System", "실장비 모드: 가상 설비를 끄고 통신 드라이버 입력만 사용합니다.");
    }

    private void RunOrEnqueuePersistence(Action work)
    {
        if (!AsyncPersistence)
        {
            work();
            return;
        }
        Interlocked.Increment(ref _pendingPersistCount);
        if (!_persistChannel.Writer.TryWrite(work))
        {
            Interlocked.Decrement(ref _pendingPersistCount);
        }
    }

    /// <summary>비동기 영속화 큐(BangDB + 감사 로그)의 대기 작업을 모두 반영할 때까지 기다린다.</summary>
    public void FlushPersistence(int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Volatile.Read(ref _pendingPersistCount) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }
        AuditStore.Flush();
        AlarmHistory.Flush();
        Production.Flush();
    }

    private async Task DrainPersistenceLoopAsync()
    {
        try
        {
            await foreach (var work in _persistChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { work(); }
                catch (Exception ex) { LogEvent("Persistence", $"비동기 기록 오류: {ex.Message}"); }
                finally { Interlocked.Decrement(ref _pendingPersistCount); }
            }
        }
        catch { /* clean shutdown */ }
    }

    private void ExchangeRealInputs()
    {
        var faults = Drivers.ApplyRealInputs(Context.Bus, RealIoStaleAfter);
        var inGrace = System.Diagnostics.Stopwatch.GetElapsedTime(_realIoStartedTimestamp) < RealIoStartupGrace;
        if (faults.Count == 0)
        {
            if (_realIoFaultActive) LogEvent("RealIO", "실장비 I/O 통신이 복구되었습니다.");
            _realIoFaultActive = false;
            return;
        }
        if (inGrace || _realIoFaultActive) return;

        // 입력을 믿을 수 없으면 설비를 계속 움직이면 안 된다: 알람 + 비상정지
        _realIoFaultActive = true;
        var detail = string.Join(" / ", faults);
        Context.Alarms.Raise(AlarmRealIoLost, "RealIO", detail);
        AuditStore.Append("RealIoLost", Context.Project.Equipment.Id, detail);
        LogEvent("RealIO", detail);
        if (PackMl.CurrentState is not (PackMlState.Aborted or PackMlState.Aborting))
        {
            PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
            HandlePackMlTransientImmediate();
        }
    }
    public bool SingleStepMode { get; private set; }

    public EquipmentController(
        EquipmentProject project,
        FactoryBuilder.Core.Hal.IProcessImageBus bus,
        string? auditStorageDirectory = null,
        bool enableHistorianNetworkEndpoints = false)
    {
        var initialReal = ResolveRealPlantMode(project);
        var seedDemo = !initialReal && Environment.GetEnvironmentVariable("FB_SEED_DEMO_DATA") == "1";
        _persistWorker = Task.Run(DrainPersistenceLoopAsync);

        AuditStore = new AuditHistoryStore(auditStorageDirectory);
        AlarmHistory = new AlarmHistoryStore(auditStorageDirectory);
        Production = new ProductionHistoryStore(auditStorageDirectory);
        _runtimeState = new RuntimeStateStore(auditStorageDirectory);
        Vision = new VisionPipelineService(project.Equipment.Id, auditStorageDirectory);
        Analytics = new FdcAnalyticsService(project.Equipment.Id, auditStorageDirectory, enableHistorianNetworkEndpoints);
        WaferMap = new SubstrateMapManager(project.Equipment.Id, project.Equipment.Domain);
        OeeTracker = new SemiE10OeeTracker(seedWarmShiftBaseline: seedDemo);
        Commissioning = new IoForceCommissioningManager(project, realPlantMode: initialReal);
        E84Port = new SemiE84Handshaker(project.Equipment.Domain);
        Genealogy = new RfidAndGenealogyManager(project.Equipment.Domain);
        R2RController = new RunToRunApcController();
        Drivers = new FieldDriverManager(project.FieldDrivers);
        RegisterBuiltInHooks();
        Context = new EquipmentRuntimeContext(project, bus);
        if (_runtimeState.GetActiveRecipe(project.Equipment.Id) is { } lastRecipe) Context.Recipes.SelectRecipe(lastRecipe);
        FleetSupervisor = new MultiCellFleetSupervisor(project.Equipment.Domain, Context.Recipes.ActiveRecipe.Id);
        Simulator = new VirtualPlantSimulator(Context);
        ApplyPlantMode(coldStart: true);
        ScriptCompiler.Prepare(StepScriptsOf(project));
        RebuildUnits();

        PackMl.StateChanged += (from, to) =>
        {
            LogEvent("PackML", $"State transition: {from} -> {to}");
            Drivers.NotifyPackMlStateChanged(from.ToString(), to.ToString(), Context.Recipes.ActiveRecipe.Id, ProductionCount);
            TrackProductionRun(from, to);
        };
        SubscribeContextEvents();
    }

    private void SubscribeContextEvents()
    {
        var equipmentId = Context.Project.Equipment.Id;
        Context.Alarms.AlarmRaised += OnAlarmRaised;
        Context.Alarms.AlarmCleared += notice => AlarmHistory.RecordCleared(notice, equipmentId);
        Context.Recipes.ActiveRecipeChanged += recipe => _runtimeState.SetActiveRecipe(equipmentId, recipe.Id);
    }

    /// <summary>운전 시작부터 완료·정지·비상정지까지를 한 건의 실적으로 묶는다. 일시정지 뒤 재개는 같은 운전이다.</summary>
    private void TrackProductionRun(PackMlState from, PackMlState to)
    {
        if (to == PackMlState.Starting)
        {
            Production.BeginRun(Context.Project.Equipment.Id, Context.Recipes.ActiveRecipe.Id, (int)Context.Recipes.GetParam("TargetLotQuantity", 0));
        }
        else if (to is PackMlState.Complete or PackMlState.Stopped or PackMlState.Aborting)
        {
            Production.EndRun(to switch
            {
                PackMlState.Complete => "Complete",
                PackMlState.Aborting => "Aborted",
                _ => "Stopped"
            });
        }
        if (to != PackMlState.Execute) CycleStopRequested = false;
    }

    /// <summary>레시피를 바꾼다. 운전·일시정지·전이 중에는 거부한다 — 어디서 요청했든(화면·상위 시스템·라인 관리) 같은 규칙이다.</summary>
    public bool TrySelectRecipe(string recipeId, out string message)
    {
        lock (_sync)
        {
            if (!CanSwitchRecipe(out message)) return false;
            if (!Context.Recipes.SelectRecipe(recipeId))
            {
                message = $"레시피 '{recipeId}'가 없습니다.";
                return false;
            }
            message = $"레시피를 '{recipeId}'(으)로 바꿨습니다.";
            return true;
        }
    }

    /// <summary>[완료 후 정지]가 걸려 있는가: 지금 만드는 제품이 끝나면 일시정지한다.</summary>
    public bool CycleStopRequested { get; private set; }
    private int _cycleStopFromCount;

    /// <summary>
    /// 완료 후 정지를 걸거나 취소한다. 다음 제품이 완성되는 순간 일시정지(Held)로 가므로 공정 중인 자재와 신호가 그대로 남고,
    /// [재개]로 이어서 생산하거나 [정지]로 끝낼 수 있다.
    /// </summary>
    public CommandResult RequestCycleStop(bool enabled)
    {
        lock (_sync)
        {
            if (!enabled)
            {
                CycleStopRequested = false;
                LogEvent("Operator", "완료 후 정지를 취소했습니다.");
                return CommandResult.Ok("완료 후 정지를 취소했습니다.");
            }
            if (PackMl.CurrentState != PackMlState.Execute) return CommandResult.Rejected("자동 운전 중에만 [완료 후 정지]를 걸 수 있습니다.");
            if (!Units.Any(u => u.HasCycleCompleteNode)) return CommandResult.Rejected("프로젝트에 '사이클 완료' 스텝이 없어 제품이 끝나는 시점을 알 수 없습니다. [정지]나 [일시정지]를 쓰세요.");
            CycleStopRequested = true;
            _cycleStopFromCount = ProductionCount;
            LogEvent("Operator", "완료 후 정지를 걸었습니다. 지금 만드는 제품이 끝나면 일시정지합니다.");
            return CommandResult.Ok("지금 만드는 제품이 끝나면 일시정지합니다.");
        }
    }

    /// <summary>
    /// 알람으로 멈춘 스텝을 건너뛴다. 그 스텝에서 난 알람의 조치 목록에 'Ignore'가 있을 때만 된다.
    /// 다음 스텝의 인터락은 그대로 적용된다. 건너뛴 뒤에도 일시정지 상태이며 [재개]를 눌러야 움직인다.
    /// </summary>
    public CommandResult SkipFaultedStep(string unitId, string? toStateId = null)
    {
        lock (_sync)
        {
            if (PackMl.CurrentState != PackMlState.Held) return CommandResult.Rejected("일시정지 상태에서만 스텝을 건너뛸 수 있습니다.");
            var unit = Units.FirstOrDefault(u => u.UnitId.Equals(unitId, StringComparison.OrdinalIgnoreCase));
            if (unit is null) return CommandResult.Rejected($"유닛 '{unitId}'가 없습니다.");
            if (unit.FaultAlarmCode is not { } code) return CommandResult.Rejected($"'{unit.UnitName}'은(는) 알람으로 멈춘 스텝이 없습니다.");
            var alarm = Context.Alarms.ActiveAlarms.FirstOrDefault(a => a.Code == code);
            if (alarm is null || !alarm.RecoveryOptions.Contains("Ignore", StringComparer.OrdinalIgnoreCase))
                return CommandResult.Rejected($"알람 #{code}은(는) 건너뛸 수 없는 알람입니다. 원인을 없앤 뒤 [재개]하세요. (허용하려면 알람 설정의 조치에 '무시(Ignore)'를 추가)", code);
            if (!unit.TrySkipCurrentState(toStateId, out var message)) return CommandResult.Rejected(message);
            Context.Alarms.AcknowledgeOne(code, "SkipStep");
            LogEvent("Operator", message);
            return CommandResult.Ok(message);
        }
    }

    /// <summary>수동 조작이 되는 상태: 시퀀스와 수동 명령이 같은 출력을 다투지 않는 때.</summary>
    public bool IsManualAllowed(out string reason)
    {
        var state = PackMl.CurrentState;
        if (state is PackMlState.Stopped or PackMlState.Idle or PackMlState.Held or PackMlState.Complete or PackMlState.Aborted)
        {
            reason = "";
            return true;
        }
        reason = $"자동 운전 중({state})에는 수동 조작을 할 수 없습니다. [일시정지] 또는 [정지]를 누른 뒤 사용하세요.";
        return false;
    }

    /// <summary>
    /// 화면에서 누른 수동 조작 하나를 실행한다. 상태 확인과 실행을 한 번에 하므로 그 사이에 자동 운전이 시작될 수 없다.
    /// 인터락과 소프트 리밋은 자동 운전과 똑같이 적용된다.
    /// </summary>
    public CommandResult ExecuteManualCommand(string? kind, string? target, string? argument)
    {
        target ??= "";
        argument ??= "";
        lock (_sync)
        {
            // 축 정지는 멈추는 쪽이라 언제나 받는다
            if (kind != "AxisStop" && !IsManualAllowed(out var busy)) return CommandResult.Rejected(busy);

            if (kind is "AxisMoveNamed" or "AxisMoveAbs" or "AxisMoveRel" or "AxisHome" or "AxisStop")
            {
                if (!Context.Axes.TryGetValue(target, out var axis)) return CommandResult.Rejected($"축 '{target}'이(가) 없습니다.");
                switch (kind)
                {
                    case "AxisMoveNamed":
                        return axis.MoveNamed(argument);
                    case "AxisStop":
                        axis.Stop();
                        axis.MotionProvider?.CancelHoming();
                        return CommandResult.Ok($"{target} 정지");
                    case "AxisHome":
                        return HomeAxisManually(axis);
                }
                var (posText, velText) = StepArgument.SplitMove(argument);
                if (!EquipmentExpressionEvaluator.TryEvaluateNumber(posText, Context, out var pos, out var posError)) return CommandResult.Rejected($"이동 위치: {posError}");
                var velocity = axis.Spec.MaxVelocity * 0.5;
                if (velText is not null && !EquipmentExpressionEvaluator.TryEvaluateNumber(velText, Context, out velocity, out var velError)) return CommandResult.Rejected($"이동 속도: {velError}");
                return axis.MoveAbsolute(kind == "AxisMoveRel" ? axis.ActualPos + pos : pos, velocity);
            }

            switch (kind)
            {
                case "Cylinder":
                    if (!Context.Cylinders.TryGetValue(target, out var cylinder)) return CommandResult.Rejected($"실린더 '{target}'이(가) 없습니다.");
                    return argument.ToLowerInvariant() switch
                    {
                        "fwd" => cylinder.ActuateFwd(),
                        "bwd" => cylinder.ActuateBwd(),
                        _ => CommandResult.Rejected($"실린더 동작은 Fwd 또는 Bwd여야 합니다 (받은 값 '{argument}').")
                    };
                case "Vacuum":
                    if (!Context.Vacuums.TryGetValue(target, out var vacuum)) return CommandResult.Rejected($"진공 패드 '{target}'이(가) 없습니다.");
                    return argument.ToLowerInvariant() switch
                    {
                        "suction" => vacuum.SuctionOn(),
                        "release" => vacuum.ReleaseWithBlow(),
                        "off" => vacuum.TurnOff(),
                        _ => CommandResult.Rejected($"진공 동작은 Suction, Release, Off 중 하나여야 합니다 (받은 값 '{argument}').")
                    };
                case "DigitalOut":
                    return StepArgument.ParseOnOff(argument) is { } on
                        ? Context.WriteDigitalOutput(target, on)
                        : CommandResult.Rejected($"출력 값은 On 또는 Off여야 합니다 (받은 값 '{argument}').");
                case "AnalogOut":
                    if (!double.TryParse(argument, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                        return CommandResult.Rejected("올바른 아날로그 출력 숫자를 입력하세요.");
                    return Context.WriteAnalogOutput(target, value)
                        ? CommandResult.Ok($"AO {target} = {value:F2}")
                        : CommandResult.Rejected($"아날로그 출력 '{target}' 쓰기 거부 (미정의 또는 비상정지 상태).");
                default:
                    return CommandResult.Rejected($"모르는 수동 조작입니다: {kind}");
            }
        }
    }

    private CommandResult HomeAxisManually(ServoAxisDevice axis)
    {
        if (Context.Bus.IsEStopLatched) return CommandResult.Rejected($"{axis.Spec.Id} 원점 복귀 거부: 비상정지가 걸려 있습니다.");
        var guard = Context.Interlocks.CheckCommandAllowed(axis.Spec.Id, "Home");
        if (!guard.Accepted) return guard;
        if (!RealPlantMode)
        {
            axis.HomeImmediate();
            return CommandResult.Ok($"{axis.Spec.Id} 원점 완료 (가상)");
        }
        if (axis.MotionProvider is not { SupportsHoming: true } provider) return CommandResult.Rejected($"{axis.Spec.Id} 원점 복귀는 서보 드라이브·모션 컨트롤러에서 해야 합니다.");
        if (axis.IsHomed) return CommandResult.Ok($"{axis.Spec.Id}은(는) 이미 원점이 잡혀 있습니다.");
        provider.StartHoming();
        return CommandResult.Ok($"{axis.Spec.Id} 원점 복귀 시작");
    }

    /// <summary>수동으로 시작한 원점 복귀가 제한 시간을 넘기면 요청을 거두고 알람을 낸다 (초기화 중의 원점은 초기화 순서가 감시한다).</summary>
    private void WatchManualHoming()
    {
        if (PackMl.CurrentState == PackMlState.Resetting) return;
        foreach (var axis in _plcAxes)
        {
            if (!axis.HomingInProgress || axis.HomingElapsed <= axis.HomeTimeout) continue;
            axis.CancelHoming();
            Context.Alarms.Raise(AlarmHomingTimeout, "Homing", $"{axis.AxisId} ({axis.HomeTimeout.TotalSeconds:0.#}초)");
        }
    }

    /// <summary>실장비 모드에서는 실제 DI 센서 상태로, 가상 모드에서는 시뮬레이터 상태로 실린더 텔레메트리를 돌려준다.</summary>
    public IReadOnlyList<CylinderTwinTelemetry> GetCylinderTelemetry()
    {
        if (!RealPlantMode) return Simulator.GetCylinderTelemetry();
        return Context.Project.Devices
            .Where(d => d.Kind.Equals("DoubleActingCylinder", StringComparison.OrdinalIgnoreCase))
            .Select(d =>
            {
                var cyl = Context.Cylinders[d.Id];
                var stroke = cyl.IsFwd ? 1.0 : (cyl.IsBwd ? 0.0 : 0.5);
                return new CylinderTwinTelemetry(d.Id, stroke, cyl.IsFwd, cyl.IsBwd);
            })
            .ToList();
    }

    /// <summary>실장비 모드에서는 실제 진공 센서(DI) 상태로, 가상 모드에서는 시뮬레이터 상태로 진공 텔레메트리를 돌려준다.</summary>
    public IReadOnlyList<VacuumTwinTelemetry> GetVacuumTelemetry()
    {
        if (!RealPlantMode) return Simulator.GetVacuumTelemetry();
        return Context.Project.Devices
            .Where(d => d.Kind.Equals("VacuumPad", StringComparison.OrdinalIgnoreCase))
            .Select(d =>
            {
                var vac = Context.Vacuums[d.Id];
                // 압력 센서(AI)를 연결하지 않았으면 압력을 지어내지 않는다. 화면은 센서 ON/OFF만 보여 준다.
                var measured = d.Bindings.TryGetValue("pressureAi", out var ai) && Context.IoBySymbol.TryGetValue(ai, out var point) && point.Direction == "AI";
                return new VacuumTwinTelemetry(d.Id, measured ? Math.Round(Context.ReadIoAnalog(d.Bindings["pressureAi"]), 2) : 0.0, vac.IsVacuumOk, measured);
            })
            .ToList();
    }

    public IReadOnlyList<RuntimeEventLog> RecentLogs
    {
        get { lock (_sync) return _logs.TakeLast(100).Reverse().ToList(); }
    }

    public int ProductionCount
    {
        get
        {
            var countingUnits = Units.Where(u => u.HasCycleCompleteNode).ToList();
            return countingUnits.Count > 0 ? countingUnits.Min(u => u.CompletedCycles) : 0;
        }
    }

    public IReadOnlyList<StepTimingStat> GetAllStepTimings()
    {
        lock (_sync)
        {
            return Units.SelectMany(u => u.GetStepTimings()).ToList();
        }
    }

    public void SetSingleStepMode(bool enabled)
    {
        lock (_sync)
        {
            SingleStepMode = enabled;
            if (!enabled)
            {
                foreach (var u in Units) u.ClearStepPause();
            }
            LogEvent("Debug", $"Single-Step debug mode {(enabled ? "ENABLED" : "DISABLED")}.");
        }
    }

    public void StepNext(string? unitId = null)
    {
        lock (_sync)
        {
            var targets = string.IsNullOrWhiteSpace(unitId)
                ? Units
                : Units.Where(u => u.UnitId.Equals(unitId, StringComparison.OrdinalIgnoreCase));

            foreach (var u in targets)
            {
                u.GrantSingleStepAdvance();
            }
            LogEvent("Debug", $"Granted single-step advance ({unitId ?? "All Units"}).");
        }
    }

    public bool ToggleBreakpoint(string unitId, string stateId)
    {
        lock (_sync)
        {
            var unit = Units.FirstOrDefault(u => u.UnitId.Equals(unitId, StringComparison.OrdinalIgnoreCase));
            if (unit is null) return false;
            var added = unit.ToggleBreakpoint(stateId);
            LogEvent("Debug", $"Breakpoint {(added ? "SET" : "CLEARED")} on {unitId}.{stateId}");
            return added;
        }
    }

    /// <summary>
    /// 프로젝트를 다시 읽어도(저장·열기·복원) 안전한 상태: 설비가 움직이지 않는 상태만 허용한다.
    /// 운전·일시정지·전이 중에 시퀀스를 바꾸면 사이클 중간에서 멈추거나 출력이 바뀐다.
    /// </summary>
    public static readonly IReadOnlySet<PackMlState> ReloadAllowedStates = new HashSet<PackMlState>
    {
        PackMlState.Stopped, PackMlState.Idle, PackMlState.Complete, PackMlState.Aborted
    };

    public bool CanReloadProject(out string reason)
    {
        var state = PackMl.CurrentState;
        if (ReloadAllowedStates.Contains(state))
        {
            reason = "";
            return true;
        }
        reason = $"설비가 움직이는 중({state})에는 프로젝트를 저장·전환할 수 없습니다. [정지]를 누른 뒤 다시 시도하세요. 편집 내용은 화면에 그대로 남아 있습니다.";
        return false;
    }

    public bool CanSwitchRecipe(out string reason)
    {
        var state = PackMl.CurrentState;
        if (ReloadAllowedStates.Contains(state))
        {
            reason = "";
            return true;
        }
        reason = $"설비가 운전·일시정지·전이 중({state})에는 레시피를 변경할 수 없습니다. [정지] 후 변경하세요.";
        return false;
    }

    private static IEnumerable<string> StepScriptsOf(EquipmentProject project) => project.Units
        .SelectMany(u => u.States)
        .Where(st => st.Action.Command == "InvokeCustomHook" && !string.IsNullOrWhiteSpace(st.Action.ScriptPreview))
        .Select(st => st.Action.ScriptPreview);

    public void ReloadProject(EquipmentProject updatedProject)
    {
        // 오래 걸리는 컴파일은 잠금 밖에서 끝낸다. 잠금 안에서 하면 그동안 제어 스캔이 멈춘다.
        RoslynScriptCompiler.Precompile(StepScriptsOf(updatedProject));
        lock (_sync)
        {
            if (!CanReloadProject(out var reason))
            {
                throw new InvalidOperationException(reason);
            }
            // 새 구성을 먼저 만들어 본다. 여기서 실패하면 지금 돌고 있는 구성은 그대로 남는다.
            VerifyConstructible(updatedProject);
            var previousAlarms = Context.Alarms.ActiveAlarms;
            var sameEquipment = Context.Project.Equipment.Id.Equals(updatedProject.Equipment.Id, StringComparison.OrdinalIgnoreCase);
            var previousRecipe = sameEquipment ? Context.Recipes.ActiveRecipe.Id : _runtimeState.GetActiveRecipe(updatedProject.Equipment.Id);

            PackMl.TryApplyCommand(PackMlCommand.Stop, out _);
            // 비상정지 래치는 유지한다. 저장으로 비상정지가 풀리면 안 된다(해제는 원인 제거 후 Clear/Reset으로만).
            ScriptCompiler.ResetAndUnloadCache();
            ScriptCompiler.Prepare(StepScriptsOf(updatedProject));
            // 출력(DO)은 현재 상태 그대로 둔다. 다시 읽는다고 밸브가 움직이면 안 된다.
            Context = new EquipmentRuntimeContext(updatedProject, Context.Bus, initializeOutputs: false);
            // 저장했다고 쓰던 레시피가 첫 번째로 되돌아가면 다른 조건으로 생산하게 된다
            if (previousRecipe is not null && !Context.Recipes.SelectRecipe(previousRecipe) && sameEquipment)
                LogEvent("Recipe", $"쓰던 레시피 '{previousRecipe}'가 새 프로젝트에 없어 '{Context.Recipes.ActiveRecipe.Id}'(으)로 바뀌었습니다.");
            if (sameEquipment) Context.Alarms.CarryOver(previousAlarms);
            Simulator = new VirtualPlantSimulator(Context, initializeOutputs: false);
            Vision.SwitchEquipment(updatedProject.Equipment.Id);
            Analytics.EnsureBaselineSeedIfEmpty(updatedProject.Equipment.Id);
            WaferMap.ResetMap(updatedProject.Equipment.Id, updatedProject.Equipment.Domain);
            Commissioning.RebuildTrackers(updatedProject, realPlantMode: ResolveRealPlantMode(updatedProject));
            E84Port.ConfigureDomain(updatedProject.Equipment.Domain);
            Genealogy.ConfigureDomain(updatedProject.Equipment.Domain);
            FleetSupervisor.ReconfigureDomain(updatedProject.Equipment.Domain, Context.Recipes.ActiveRecipe.Id);
            Drivers.Rebuild(updatedProject.FieldDrivers);
            ApplyPlantMode(coldStart: false);
            SubscribeContextEvents();
            _runtimeState.SetActiveRecipe(updatedProject.Equipment.Id, Context.Recipes.ActiveRecipe.Id);
            RebuildUnits();
            AuditStore.Append("ProjectReload", updatedProject.Equipment.Id, $"Hot-reloaded {updatedProject.Units.Count} units, {updatedProject.FieldDrivers.Count} drivers.");
            LogEvent("System", $"Reloaded equipment project '{updatedProject.Equipment.Id}'.");
        }
    }

    /// <summary>
    /// 이 프로젝트로 제어기를 만들 수 있는지 시험한다 (실제 설비·통신은 건드리지 않는다). 만들 수 없으면 예외를 낸다.
    /// 저장하기 전에 부르면, 저장 뒤 다음 기동에서 프로그램이 켜지지 않는 일을 막을 수 있다.
    /// </summary>
    public static void VerifyConstructible(EquipmentProject project)
    {
        using var probeBus = new FactoryBuilder.Core.Hal.ManagedProcessImageBus();
        var ctx = new EquipmentRuntimeContext(project, probeBus);
        using var compiler = new RoslynScriptCompiler();
        foreach (var unit in project.Units) _ = new FsmUnitRunner(unit, ctx, null, compiler, _ => { }, new Dictionary<string, CustomSequenceHook>());
    }

    public IReadOnlyList<LadderRungSnapshot> GetLadderRungs()
    {
        lock (_sync)
        {
            return LadderLogicCompiler.EvaluateInterlockRungs(Context);
        }
    }

    public bool SetGemControlState(GemControlState newState)
    {
        lock (_sync)
        {
            var ok = Drivers.SetGemControlState(
                newState,
                PackMl.CurrentState.ToString(),
                Context.Recipes.ActiveRecipe.Id,
                ProductionCount);
            if (ok)
            {
                AuditStore.Append("GemControlState", newState.ToString(), $"SECS/GEM Control State switched to {newState}.");
                LogEvent("SECS/GEM", $"Control State -> {newState}");
            }
            return ok;
        }
    }

    public SecsHostCommandResult ExecuteHostRemoteCommand(string rcmd, IReadOnlyDictionary<string, string>? cpParams = null)
    {
        lock (_sync)
        {
            var res = Drivers.DispatchHostRemoteCommand(rcmd, cpParams, (cmd, prms) =>
            {
                switch (cmd)
                {
                    case "PP-SELECT":
                    case "PP_SELECT":
                        var ppid = prms.GetValueOrDefault("PPID") ?? prms.Values.FirstOrDefault() ?? "";
                        if (string.IsNullOrWhiteSpace(ppid))
                        {
                            return (0x03, "Missing PPID parameter.");
                        }
                        if (!CanSwitchRecipe(out var switchRefused))
                        {
                            return (0x02, switchRefused);
                        }
                        if (!Context.Recipes.SelectRecipe(ppid))
                        {
                            return (0x03, $"Unknown PPID '{ppid}'.");
                        }
                        AuditStore.Append("HostPpSelect", ppid, $"MES Host selected recipe '{ppid}' via S2F41.");
                        LogEvent("SECS/GEM", $"Host RCMD PP-SELECT -> '{ppid}' (HCACK=0x00)");
                        return (0x00, $"Selected recipe '{ppid}'.");

                    case "START":
                        if (PackMl.CurrentState is PackMlState.Stopped or PackMlState.Complete)
                        {
                            var preReset = SendPackMlCommandInternal(PackMlCommand.Reset);
                            if (!preReset.Accepted) return (0x02, preReset.Message);
                        }
                        if (PackMl.CurrentState == PackMlState.Resetting)
                        {
                            // 실장비는 원점 복귀에 시간이 걸린다. 끝난 뒤 다시 START를 보내야 한다 (HCACK 0x02 = 지금은 할 수 없음).
                            return (0x02, "원점 초기화를 시작했습니다. 원점 복귀가 끝나 Idle이 되면 START를 다시 보내세요.");
                        }
                        var startRes = SendPackMlCommandInternal(PackMlCommand.Start);
                        if (!startRes.Accepted) return (0x02, startRes.Message);
                        AuditStore.Append("HostRcmd", "START", $"MES Host started production via S2F41 (Recipe={Context.Recipes.ActiveRecipe.Id}).");
                        return (0x00, startRes.Message);

                    case "STOP":
                        var stopRes = SendPackMlCommandInternal(PackMlCommand.Stop);
                        return stopRes.Accepted ? ((byte)0x00, stopRes.Message) : ((byte)0x02, stopRes.Message);

                    case "PAUSE":
                    case "HOLD":
                        var holdRes = SendPackMlCommandInternal(PackMlCommand.Hold);
                        return holdRes.Accepted ? ((byte)0x00, holdRes.Message) : ((byte)0x02, holdRes.Message);

                    case "RESUME":
                    case "UNHOLD":
                        var unholdRes = SendPackMlCommandInternal(PackMlCommand.Unhold);
                        return unholdRes.Accepted ? ((byte)0x00, unholdRes.Message) : ((byte)0x02, unholdRes.Message);

                    case "ABORT":
                        var abortRes = SendPackMlCommandInternal(PackMlCommand.Abort);
                        return abortRes.Accepted ? ((byte)0x00, abortRes.Message) : ((byte)0x02, abortRes.Message);

                    case "CLEAR":
                    case "RESET":
                        if (PackMl.CurrentState == PackMlState.Aborted)
                        {
                            PackMl.TryApplyCommand(PackMlCommand.Clear, out _);
                            HandlePackMlTransientImmediate();
                        }
                        var rstRes = SendPackMlCommandInternal(PackMlCommand.Reset);
                        return rstRes.Accepted ? ((byte)0x00, rstRes.Message) : ((byte)0x02, rstRes.Message);

                    default:
                        return (0x01, $"Unsupported RCMD '{cmd}'.");
                }
            });

            if (!res.Accepted)
            {
                LogEvent("SECS/GEM", res.Message);
            }
            return res;
        }
    }

    public SecsRecipeTransferResult DownloadHostRecipeS7F3(
        string ppid,
        string? displayName,
        IReadOnlyDictionary<string, double> parameters,
        bool selectImmediately = false)
    {
        lock (_sync)
        {
            return Drivers.DispatchHostRecipeDownloadS7F3(ppid, displayName, parameters, spec =>
            {
                // 쓰는 중인 레시피의 내용이 바뀌거나 레시피가 바뀌는 것은 설비가 서 있을 때만 허용한다
                var affectsActive = selectImmediately || spec.Id.Equals(Context.Recipes.ActiveRecipe.Id, StringComparison.OrdinalIgnoreCase);
                if (affectsActive && !CanSwitchRecipe(out var refused)) return (0x01, refused); // ACKC7 1: 허용되지 않음
                Context.Recipes.UpsertRecipe(spec, activate: selectImmediately);
                var existingIdx = Context.Project.Recipes.FindIndex(r => string.Equals(r.Id, spec.Id, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0) Context.Project.Recipes[existingIdx] = spec;
                else Context.Project.Recipes.Add(spec);

                AuditStore.Append("HostS7F3Recipe", spec.Id, $"Installed Host PP '{spec.Id}' ({spec.Parameters.Count} params).");
                LogEvent("SECS/GEM", $"S7F3 Recipe '{spec.Id}' installed ({spec.Parameters.Count} params).");
                return (0x00, $"Installed PPID '{spec.Id}' ({spec.Parameters.Count} parameters).");
            });
        }
    }

    public CommandResult SendPackMlCommand(PackMlCommand cmd)
    {
        lock (_sync)
        {
            return SendPackMlCommandInternal(cmd);
        }
    }

    private CommandResult SendPackMlCommandInternal(PackMlCommand cmd)
    {
        if (cmd == PackMlCommand.Start)
        {
            if (StartBlockers.Count > 0)
            {
                return CommandResult.Rejected(
                    $"프로젝트에 오류가 {StartBlockers.Count}건 있어 자동 운전을 시작할 수 없습니다: {string.Join(" / ", StartBlockers.Take(3).Select(b => b.TrimEnd('.', ' ')))}{(StartBlockers.Count > 3 ? " …" : "")}. Studio의 [검증] 탭에서 고친 뒤 저장하세요.");
            }

            if (RealPlantMode && Commissioning.ActiveForceCount > 0)
            {
                return CommandResult.Rejected(
                    $"실장비 모드에서는 I/O 강제(Force) {Commissioning.ActiveForceCount}건이 켜진 상태로 자동 운전할 수 없습니다. [전체 강제 해제] 후 다시 시작하세요.",
                    1001);
            }

            if (!Genealogy.IsCarrierClearedForProduction)
            {
                Context.Alarms.Raise(6001, "LP1.RFID_CMS", "캐리어 슬롯맵 교차 적재(Cross-Slot) 또는 호스트 취소 상태여서 착공이 차단되었습니다.");
                return CommandResult.Rejected("캐리어 검증 불합격(#6001): 슬롯맵 교차 적재 또는 호스트 취소 상태입니다.", 6001);
            }

            var guard = Context.Interlocks.CheckCommandAllowed("*", "SystemExecute");
            if (!guard.Accepted) return guard;
        }

        if (!PackMl.TryApplyCommand(cmd, out var reason))
        {
            return CommandResult.Rejected(reason ?? "Command rejected.");
        }
        if (cmd == PackMlCommand.Stop)
        {
            // 정지: 진행 중인 모든 축 이동·원점 요청을 멈추고 운전 램프를 끈다
            foreach (var ax in Context.Axes.Values)
            {
                ax.Stop();
                ax.MotionProvider?.CancelHoming();
            }
            foreach (var u in Units) u.ClearStepPause();
            SetTowerLampGreen(false);
        }

        _lastRecoveryRefusal = null;
        HandlePackMlTransientImmediate();
        if (_lastRecoveryRefusal is not null)
        {
            return CommandResult.Rejected(_lastRecoveryRefusal, Context.Alarms.ActiveAlarms.LastOrDefault()?.Code);
        }
        return CommandResult.Ok($"PackML -> {PackMl.CurrentState}");
    }

    public SecsCarrierActionResult ExecuteHostCarrierActionS3F17(
        string carrierAction,
        string? carrierId = null,
        IReadOnlyList<int>? slotMap = null)
    {
        lock (_sync)
        {
            var tag = Genealogy.GetTagSnapshot();
            var effCarrier = string.IsNullOrWhiteSpace(carrierId) ? tag.CarrierId : carrierId.Trim();
            var effSlots = slotMap ?? tag.SlotMap;
            int? pendingAlarm = null;

            var res = Drivers.DispatchCarrierActionS3F17(
                carrierAction,
                effCarrier,
                tag.LotId,
                effSlots,
                (act, cid, slots) =>
                {
                    var (accepted, caack, almCode, detail) = Genealogy.ApplyHostCarrierAction(act, cid, slots);
                    pendingAlarm = almCode;
                    return (accepted, caack, detail);
                });

            if (pendingAlarm.HasValue)
            {
                Context.Alarms.Raise(pendingAlarm.Value, "LP1.S3F17", res.Message);
                if (PackMl.CurrentState == PackMlState.Execute)
                {
                    PackMl.TryApplyCommand(PackMlCommand.Hold, out _);
                    HandlePackMlTransientImmediate();
                }
            }
            else if (res.Accepted)
            {
                Drivers.NotifySecsGemEvent(8712, "SlotMapVerified", PackMl.CurrentState.ToString(), Context.Recipes.ActiveRecipe.Id, ProductionCount);
                AuditStore.Append("CarrierS3F17", effCarrier, $"S3F17 {carrierAction} -> CAACK=0x{res.CaackCode:X2} ({res.Message})");
                LogEvent("SECS/GEM", $"S3F17 {carrierAction} '{effCarrier}' verified (CAACK=0x00).");
            }

            return res;
        }
    }

    public (CarrierRfidTagSnapshot Tag, SecsCarrierActionResult? HostResult) ScanCarrierRfidAndVerify(
        string? carrierId = null,
        bool injectCrossSlot = false,
        bool autoHostProceed = true)
    {
        lock (_sync)
        {
            var cid = string.IsNullOrWhiteSpace(carrierId) ? E84Port.CurrentCarrierId : carrierId.Trim();
            var tag = Genealogy.ScanCarrierTag(cid, injectCrossSlot: injectCrossSlot);
            Drivers.NotifySecsGemEvent(8710, "CarrierTagRead", PackMl.CurrentState.ToString(), Context.Recipes.ActiveRecipe.Id, ProductionCount);
            AuditStore.Append("RfidScan", tag.CarrierId, $"RFID UID={tag.RfidUidHex}, Lot={tag.LotId}, CrossSlot={injectCrossSlot}");
            LogEvent("RFID", $"Read tag '{tag.CarrierId}' (Lot={tag.LotId}, UID={tag.RfidUidHex}, CrossSlot={injectCrossSlot}).");

            SecsCarrierActionResult? hostRes = null;
            if (autoHostProceed)
            {
                hostRes = ExecuteHostCarrierActionS3F17("ProceedWithCarrier", tag.CarrierId, tag.SlotMap);
            }

            return (Genealogy.GetTagSnapshot(), hostRes);
        }
    }

    public string ManualFreezeBlackbox(string? reason = null)
    {
        lock (_sync)
        {
            var note = string.IsNullOrWhiteSpace(reason) ? "엔지니어 수동 블랙박스 스냅샷 동결" : reason.Trim();
            var incId = Blackbox.TriggerCapture(
                0,
                "MANUAL_SNAPSHOT",
                note,
                Context.Project.Equipment.Id,
                Context.Recipes.ActiveRecipe.Id,
                freezeImmediately: true);
            AuditStore.Append("BlackboxFreeze", incId, note);
            LogEvent("Blackbox", $"Incident capsule '{incId}' frozen ({note}).");
            return incId;
        }
    }

    public FleetLineDashboardSnapshot GetFleetDashboardSnapshot()
    {
        lock (_sync)
        {
            var e84Snap = E84Port.GetSnapshot();
            return FleetSupervisor.GetSnapshot(BuildLivePrimaryMetricsUnsafe(), e84Snap);
        }
    }

    public (bool Accepted, string Message) DispatchFleetCommand(string command, string? targetCellId = null, string? recipeId = null)
    {
        lock (_sync)
        {
            var affectsThisCell = string.IsNullOrWhiteSpace(targetCellId) || targetCellId.Equals("ALL", StringComparison.OrdinalIgnoreCase) || targetCellId.Equals("CELL-02", StringComparison.OrdinalIgnoreCase);
            if (affectsThisCell && !string.IsNullOrWhiteSpace(recipeId) && command.Contains("RECIPE", StringComparison.OrdinalIgnoreCase) && !CanSwitchRecipe(out var recipeRefused))
            {
                return (false, recipeRefused);
            }
            var (accepted, msg, primaryCmd, primaryRecipe) = FleetSupervisor.ApplyFleetCommand(command, targetCellId, recipeId);
            if (!accepted) return (false, msg);

            if (!string.IsNullOrWhiteSpace(primaryRecipe) && !TrySelectRecipe(primaryRecipe, out var recipeMessage))
            {
                return (false, recipeMessage);
            }

            if (primaryCmd.HasValue)
            {
                if (primaryCmd.Value == PackMlCommand.Start && PackMl.CurrentState is PackMlState.Stopped or PackMlState.Complete)
                {
                    SendPackMlCommandInternal(PackMlCommand.Reset);
                }
                else if (primaryCmd.Value == PackMlCommand.Reset && PackMl.CurrentState == PackMlState.Aborted)
                {
                    // Clearing 처리에서 안전 조건을 확인한 뒤에만 비상정지를 푼다
                    PackMl.TryApplyCommand(PackMlCommand.Clear, out _);
                    HandlePackMlTransientImmediate();
                }

                SendPackMlCommandInternal(primaryCmd.Value);
            }

            AuditStore.Append("FleetDispatch", targetCellId ?? "ALL", $"{command} -> {msg}");
            LogEvent("Fleet", msg);
            return (true, msg);
        }
    }

    private LivePrimaryCellMetrics BuildLivePrimaryMetricsUnsafe()
    {
        var countUnit = Units.FirstOrDefault(u => u.HasCycleCompleteNode);
        var tact = countUnit?.LastCycleTimeMs ?? 0.0;
        var oeeSnap = OeeTracker.GetSnapshot(Context.Alarms.ActiveAlarms);
        var fdcSnap = Analytics.GetHealthSnapshot();
        var topAlarm = Context.Alarms.ActiveAlarms.FirstOrDefault();

        return new LivePrimaryCellMetrics(
            Context.Project.Equipment.Id,
            Context.Project.Equipment.Name,
            Context.Project.Equipment.Domain,
            PackMl.CurrentState,
            oeeSnap.CurrentE10State,
            Drivers.GetGemControlState().ToString(),
            Context.Recipes.ActiveRecipe.Id,
            ProductionCount,
            tact,
            oeeSnap.OeePct,
            fdcSnap.OverallHealthScore,
            topAlarm is null ? null : $"#{topAlarm.Code} {topAlarm.Name}");
    }

    /// <summary>제어 스캔 중 난 예외 횟수. 0이 아니면 프로그램이나 프로젝트에 문제가 있다.</summary>
    public long ScanFaultCount { get; private set; }

    public void StepCycle(double dtMs)
    {
        lock (_sync)
        {
            if (_shutdownPrepared) return; // 마지막 출력을 내보낸 뒤에는 시퀀스가 더 움직이면 안 된다
            try
            {
                StepCycleBody(dtMs);
            }
            catch (Exception ex)
            {
                // 예외로 스캔이 끝나 버리면 출력이 마지막 상태로 남은 채 감시도 멈춘다. 비상정지로 세우고 스캔은 계속 돈다.
                HandleScanFault(ex);
            }
            finally
            {
                UpdateSignalTower(dtMs);
                // 스캔이 어느 지점에서 끝나든(중간 return 포함) 최종 출력 상태(256 DO + 32 AO)를 실장비 드라이버에 넘긴다
                if (RealPlantMode) PublishRealOutputs();
            }
        }
    }

    private void HandleScanFault(Exception ex)
    {
        ScanFaultCount++;
        Context.Bus.TripEStop();
        foreach (var axis in Context.Axes.Values) axis.Stop();
        var detail = $"{ex.GetType().Name}: {ex.Message}";
        if (ScanFaultCount == 1 || ScanFaultCount % 1000 == 0) Console.Error.WriteLine($"[Runtime] 제어 스캔 오류 #{ScanFaultCount}: {ex}");
        try
        {
            Context.Alarms.Raise(AlarmScanFault, "Runtime.Scan", detail);
            if (PackMl.CurrentState is not (PackMlState.Aborted or PackMlState.Aborting))
            {
                PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
                HandlePackMlTransientImmediate();
            }
        }
        catch (Exception nested)
        {
            Console.Error.WriteLine($"[Runtime] 스캔 오류 처리 중 또 오류: {nested.Message}");
        }
    }

    // ---- PC ↔ PLC 생존 신호 ------------------------------------------------------------

    private static readonly TimeSpan HeartbeatHalfPeriod = TimeSpan.FromMilliseconds(500);
    private int? _heartbeatDoCh, _plcHeartbeatDiCh;
    private TimeSpan _plcHeartbeatTimeout;
    private bool _heartbeatOn, _plcHeartbeatLast, _plcHeartbeatFault;
    private long _heartbeatTs, _plcHeartbeatTs;

    private void ConfigureHeartbeat()
    {
        var eq = Context.Project.Equipment;
        int? Channel(string? id, string dir) => !string.IsNullOrWhiteSpace(id) && Context.IoBySymbol.TryGetValue(id, out var io) && io.Direction == dir ? io.Channel : null;
        _heartbeatDoCh = Channel(eq.HeartbeatDo, "DO");
        _plcHeartbeatDiCh = Channel(eq.PlcHeartbeatDi, "DI");
        _plcHeartbeatTimeout = TimeSpan.FromMilliseconds(Math.Max(500, eq.PlcHeartbeatTimeoutMs));
        _heartbeatTs = _plcHeartbeatTs = System.Diagnostics.Stopwatch.GetTimestamp();
        _plcHeartbeatFault = false;
    }

    private void CheckPlcHeartbeat()
    {
        if (_plcHeartbeatDiCh is not { } ch) return;
        var now = Context.Bus.ReadDi(ch);
        if (now != _plcHeartbeatLast)
        {
            _plcHeartbeatLast = now;
            _plcHeartbeatTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_plcHeartbeatFault) LogEvent("RealIO", "PLC 생존 신호가 돌아왔습니다.");
            _plcHeartbeatFault = false;
            return;
        }
        if (_plcHeartbeatFault || System.Diagnostics.Stopwatch.GetElapsedTime(_realIoStartedTimestamp) < RealIoStartupGrace) return;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_plcHeartbeatTs) < _plcHeartbeatTimeout) return;
        _plcHeartbeatFault = true;
        Context.Alarms.Raise(AlarmPlcHeartbeatLost, "RealIO.Heartbeat", $"{Context.Project.Equipment.PlcHeartbeatDi} {_plcHeartbeatTimeout.TotalMilliseconds:F0}ms 동안 변화 없음");
        if (PackMl.CurrentState is not (PackMlState.Aborted or PackMlState.Aborting))
        {
            PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
            HandlePackMlTransientImmediate();
        }
    }

    private void PublishRealOutputs()
    {
        foreach (var ax in _plcAxes) ax.UpdateOutputs();
        // 생존 신호와 적색등·부저는 설비를 움직이지 않으므로 비상정지(모든 출력 차단) 중에도 내보낸다
        List<(int Channel, bool Value)>? overlay = null;
        if (_heartbeatDoCh is { } hb)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(_heartbeatTs) >= HeartbeatHalfPeriod)
            {
                _heartbeatOn = !_heartbeatOn;
                _heartbeatTs = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            (overlay ??= []).Add((hb, _heartbeatOn));
        }
        if (LampChannel("DO_TowerLampRed") is { } red) (overlay ??= []).Add((red, SignalTower.Red));
        if (LampChannel("DO_TowerLampBuzzer") is { } buzzer) (overlay ??= []).Add((buzzer, SignalTower.Buzzer));
        Drivers.PublishRealOutputs(Context.Bus, _aoChannels, overlay);
    }

    private bool _shutdownPrepared;

    /// <summary>
    /// 프로그램 종료 전에 부른다. 실장비면 축을 세우고 출력을 모두 끈 뒤(설정이 Hold면 그대로) PLC에 전달될 때까지 기다린다.
    /// 부른 뒤에는 스캔이 아무 일도 하지 않는다.
    /// </summary>
    public void PrepareForShutdown()
    {
        lock (_sync)
        {
            if (_shutdownPrepared) return;
            _shutdownPrepared = true;
            Production.EndRun("Shutdown");
            if (!RealPlantMode) return;
            foreach (var axis in Context.Axes.Values)
            {
                axis.Stop();
                axis.MotionProvider?.CancelHoming();
            }
            if (Context.Project.Equipment.OutputsOnShutdown.Equals("Hold", StringComparison.OrdinalIgnoreCase))
            {
                LogEvent("System", "종료: 설정에 따라 실장비 출력을 마지막 상태로 둡니다.");
                PublishRealOutputs();
            }
            else
            {
                Context.Bus.TripEStop();
                PublishRealOutputs();
            }
        }
        // 통신 스레드가 마지막 출력을 PLC에 쓰고 확인할 시간을 준다
        Drivers.WaitForOutputsSent(TimeSpan.FromSeconds(1.5));
    }

    // ---- 신호탑 ----------------------------------------------------------------------

    public sealed record SignalTowerState(bool Red, bool Yellow, bool Green, bool Buzzer);

    /// <summary>
    /// 신호탑 상태: 적색 = 알람·비상정지, 황색 = 대기·일시정지·초기화, 녹색 = 자동 운전, 부저 = 확인하지 않은 알람.
    /// I/O에 DO_TowerLampRed / Yellow / Green / Buzzer 가 있으면 그 출력으로 내보낸다.
    /// </summary>
    public SignalTowerState SignalTower { get; private set; } = new(false, false, false, false);
    private long _buzzerSilencedOccurrence;

    /// <summary>부저만 끈다. 알람은 그대로 남는다. 새 알람이 나면 다시 울린다.</summary>
    public void SilenceBuzzer()
    {
        lock (_sync)
        {
            _buzzerSilencedOccurrence = Context.Alarms.ActiveAlarms.Select(a => a.OccurrenceId).DefaultIfEmpty(0).Max();
        }
    }

    private int? LampChannel(string symbol) => Context.IoBySymbol.TryGetValue(symbol, out var io) && io.Direction == "DO" ? io.Channel : null;

    private void UpdateSignalTower(double dtMs)
    {
        var alarms = Context.Alarms.ActiveAlarms;
        var stopping = alarms.Where(a => a.Severity != "Warning").ToList();
        var state = PackMl.CurrentState;
        var executing = state is PackMlState.Execute or PackMlState.Starting or PackMlState.Unholding;
        SignalTower = new SignalTowerState(
            Red: stopping.Count > 0 || state is PackMlState.Aborted or PackMlState.Aborting,
            Yellow: !executing && state is not (PackMlState.Aborted or PackMlState.Aborting) || alarms.Any(a => a.Severity == "Warning"),
            Green: executing,
            Buzzer: stopping.Any(a => a.OccurrenceId > _buzzerSilencedOccurrence));
        void Lamp(string symbol, bool on)
        {
            if (LampChannel(symbol) is { } ch && Context.Bus.ReadDo(ch) != on) Context.Bus.WriteDo(ch, on);
        }
        Lamp("DO_TowerLampRed", SignalTower.Red);
        Lamp("DO_TowerLampYellow", SignalTower.Yellow);
        Lamp("DO_TowerLampBuzzer", SignalTower.Buzzer);
    }

    private void StepCycleBody(double dtMs)
    {
        {
            Context.Bus.TickScan();

            if (RealPlantMode)
            {
                ExchangeRealInputs();
                CheckPlcHeartbeat();
                WatchManualHoming();
                foreach (var ax in _plcAxes)
                {
                    ax.UpdateFeedback();
                    if (ax.AlarmActive && !Context.Alarms.ActiveAlarms.Any(x => x.Code == AlarmAxisFault))
                    {
                        Context.Alarms.Raise(AlarmAxisFault, $"Axis:{ax.AxisId}", ax.AxisId);
                        if (PackMl.CurrentState == PackMlState.Execute)
                        {
                            PackMl.TryApplyCommand(PackMlCommand.Hold, out _);
                            HandlePackMlTransientImmediate();
                        }
                    }
                }
                if (PackMl.CurrentState == PackMlState.Resetting) ContinueRealReset();
            }
            else if (SimulationEnabled)
            {
                Simulator.StepPhysics(dtMs / 1000.0);
            }

            // Apply active I/O Force Overrides after physics step & measure pneumatic/vacuum response latency
            Commissioning.ApplyCyclicOverridesAndMeasureTiming(Context, dtMs);

            // Step SEMI E84 OHT/AGV Parallel I/O Handshake & TP1~TP5 Watchdog
            E84Port.Step(
                dtMs,
                Context.Bus.IsEStopLatched,
                out var e84AlarmCode,
                out var e84AlarmDetail,
                out var triggerAutoLotStart);

            if (e84AlarmCode.HasValue)
            {
                Context.Alarms.Raise(e84AlarmCode.Value, "LP1.E84", e84AlarmDetail);
                if (PackMl.CurrentState == PackMlState.Execute)
                {
                    PackMl.TryApplyCommand(PackMlCommand.Hold, out _);
                    HandlePackMlTransientImmediate();
                }
            }
            else if (triggerAutoLotStart)
            {
                var eq = Context.Project.Equipment;
                WaferMap.ResetMap(eq.Id, eq.Domain);
                Drivers.NotifySecsGemEvent(8701, "E84_CarrierLoaded", PackMl.CurrentState.ToString(), Context.Recipes.ActiveRecipe.Id, ProductionCount);
                ScanCarrierRfidAndVerify(E84Port.CurrentCarrierId, injectCrossSlot: false, autoHostProceed: true);
                LogEvent("E84", $"Carrier '{E84Port.CurrentCarrierId}' docked via {E84Port.VehicleType} -> RFID/S3F17 verified & Auto-Lot initialized.");

                if (PackMl.CurrentState is PackMlState.Stopped or PackMlState.Complete)
                {
                    SendPackMlCommandInternal(PackMlCommand.Reset);
                }
                if (PackMl.CurrentState == PackMlState.Idle && !Context.Alarms.HasAnyAlarm && !Context.Bus.IsEStopLatched)
                {
                    SendPackMlCommandInternal(PackMlCommand.Start);
                }
            }

            // Step Multi-Cell Line Fleet Supervisor & AMHS Bay Vehicles
            FleetSupervisor.Step(dtMs, BuildLivePrimaryMetricsUnsafe(), E84Port.GetSnapshot());

            // Accumulate SEMI E10 Equipment State Time (PRD / SBY / ENG / SDT / UDT)
            OeeTracker.AccumulateScan(
                dtMs,
                PackMl.CurrentState,
                Context.Alarms.HasAnyAlarm,
                Context.Bus.IsEStopLatched,
                SingleStepMode || Commissioning.ActiveForceCount > 0);

            // Cyclic Fieldbus / PLC / Motion / SECS-GEM Driver Poll
            Drivers.StepDrivers(Context, dtMs);

            // Capture 100Hz Digital Storage Oscilloscope Sample
            var cylinders = GetCylinderTelemetry();
            var vacuums = GetVacuumTelemetry();
            TraceBuffer.CaptureCycle(Context, vacuums.FirstOrDefault()?.PressureKpa ?? 0.0, cylinders.FirstOrDefault()?.StrokeRatio ?? 0.0, PackMl.CurrentState.ToString(), dtMs);

            // Step L1 Real-Time Scan Jitter Histogram & Hardware Watchdog Petter (/dev/watchdog)
            // 이 함수는 시퀀스 주기(dtMs)마다 불린다 — 예전에는 고속 주기(2ms)와 비교해 늘 초과였고, 그 값을 가짜로 바꿔 보여 줬다
            var (_, jitterExceeded, jitterMsg) = RtMonitor.StepScanAndKickWatchdog(dtMs);
            if (jitterExceeded && !string.IsNullOrWhiteSpace(jitterMsg))
            {
                Context.Alarms.Raise(7001, "HAL.RTWatchdog", jitterMsg);
            }

            // Capture 50Hz Blackbox Flight Recorder Kinematic & I/O Frame
            var cylMap = cylinders.ToDictionary(c => c.Id, c => c.StrokeRatio, StringComparer.OrdinalIgnoreCase);
            var vacMap = vacuums.ToDictionary(v => v.Id, v => v.PressureKpa, StringComparer.OrdinalIgnoreCase);
            var unitTuples = Units.Select(u => (u.UnitId, u.ActiveStateId, u.ActiveStateName)).ToList();
            Blackbox.RecordCyclicFrame(Context, PackMl.CurrentState.ToString(), unitTuples, cylMap, vacMap, dtMs);

            // 비상정지 인터락(EMO·안전문 등)은 운전 중이 아니어도 항상 감시한다. 대기·정지 중에 EMO를 눌러도 래치가 걸려야 한다.
            if (PackMl.CurrentState is not (PackMlState.Aborted or PackMlState.Aborting or PackMlState.Clearing))
            {
                var emergency = Context.Interlocks.EvaluateEmergencyInterlocks();
                if (emergency is not null)
                {
                    PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
                    HandlePackMlTransientImmediate();
                    return;
                }
            }

            Production.AccumulateTime(dtMs, PackMl.CurrentState == PackMlState.Execute, PackMl.CurrentState == PackMlState.Held);

            // 수동 이동 중에도 이동 인터락이 깨지면 그 축을 세운다. 원점 복귀 중에는 아직 위치를 믿을 수 없어 제외한다.
            if (PackMl.CurrentState is PackMlState.Stopped or PackMlState.Idle or PackMlState.Held or PackMlState.Complete)
            {
                Context.Interlocks.StopAxesMovingAgainstInterlock();
            }

            if (PackMl.CurrentState is PackMlState.Execute or PackMlState.Starting or PackMlState.Unholding)
            {
                var tripped = Context.Interlocks.EvaluateCyclicSafetyWatchdog();
                if (tripped is not null)
                {
                    if (tripped.EmergencyAbort)
                    {
                        PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
                        HandlePackMlTransientImmediate();
                    }
                    else
                    {
                        PackMl.TryApplyCommand(PackMlCommand.Hold, out _);
                        HandlePackMlTransientImmediate();
                    }
                    return;
                }
            }

            if (PackMl.CurrentState == PackMlState.Execute)
            {
                foreach (var unit in Units)
                {
                    var haltedByAlarm = unit.Tick(dtMs, SingleStepMode, out _);
                    if (haltedByAlarm)
                    {
                        if (Context.Alarms.HasCriticalAbort)
                        {
                            PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
                        }
                        else
                        {
                            PackMl.TryApplyCommand(PackMlCommand.Hold, out _);
                        }
                        HandlePackMlTransientImmediate();
                        return;
                    }
                }

                var targetLot = (int)Context.Recipes.GetParam("TargetLotQuantity", 0);
                var countingUnits = Units.Where(u => u.HasCycleCompleteNode).ToList();
                if (targetLot > 0 && countingUnits.Count > 0 && countingUnits.All(u => u.CompletedCycles >= targetLot))
                {
                    SetTowerLampGreen(false);
                    PackMl.NotifyLotCompleted();
                    var eqId = Context.Project.Equipment.Id;
                    var rcpId = Context.Recipes.ActiveRecipe.Id;
                    Drivers.NotifyLotCompleted(rcpId, targetLot);
                    var avgTact = countingUnits.Average(u => u.LastCycleTimeMs > 0 ? u.LastCycleTimeMs : 1500.0);
                    RunOrEnqueuePersistence(() =>
                    {
                        var lotRec = Analytics.RecordLotCompleted(eqId, rcpId, targetLot, targetLot, avgTact);
                        var summary = $"Completed {targetLot} pcs under recipe '{rcpId}' (Cpk={lotRec.VisionCpk:F2}, Health={lotRec.FdcHealthScore:F1}%).";
                        AuditStore.Append("LotCompleted", rcpId, summary);
                        LogEvent("Lot", summary);
                    });
                }
                else if (CycleStopRequested && ProductionCount > _cycleStopFromCount)
                {
                    CycleStopRequested = false;
                    LogEvent("Operator", $"완료 후 정지: {ProductionCount}번째 제품이 끝나 일시정지했습니다.");
                    PackMl.TryApplyCommand(PackMlCommand.Hold, out _);
                    HandlePackMlTransientImmediate();
                }
            }
        }
    }

    private void HandlePackMlTransientImmediate()
    {
        switch (PackMl.CurrentState)
        {
            case PackMlState.Resetting:
                // 비상정지 원인(EMO·안전문 등)이 실제 입력에 남아 있으면 리셋하지 않고 비상정지 상태로 되돌린다.
                if (!TryClearEStopSafely(out var resetBlockedBy))
                {
                    RefuseRecoveryWhileUnsafe("Reset", resetBlockedBy);
                    break;
                }
                if (RealPlantMode)
                {
                    // 실장비 모드에서는 가짜 원점을 잡지 않는다. 원점 복귀를 지원하는 축(PLC 위치결정)은 원점 요청을 보내고
                    // 완료될 때까지 Resetting에 머문다(스캔마다 ContinueRealHoming). 지원하지 않는 축이 원점 미완료면 거부한다.
                    var unhomedAxes = Context.Axes.Values.Where(a => !a.IsHomed).ToList();
                    var cannotHome = unhomedAxes.Where(a => a.MotionProvider is not { SupportsHoming: true }).Select(a => a.Spec.Id).ToList();
                    if (cannotHome.Count > 0)
                    {
                        var why = $"축 원점이 잡혀 있지 않습니다: {string.Join(", ", cannotHome)}. 이 축은 위치결정 연결(motion)이 없어 원점 복귀를 보낼 수 없습니다. 서보 드라이브·모션 컨트롤러에서 원점을 잡거나 [실장비 연결]에서 축 연결을 설정하세요.";
                        Context.Alarms.Raise(AlarmAxisNotHomed, "ResetRefused", string.Join(", ", cannotHome));
                        _lastRecoveryRefusal = why;
                        PackMl.RevertResetToStopped();
                        break;
                    }
                    _realReset = BuildRealResetPlan(unhomedAxes);
                    ContinueRealReset();
                    break; // 끝날 때까지 Resetting 유지 (스캔마다 이어서 진행)
                }
                FinishReset();
                break;

            case PackMlState.Starting:
                SetTowerLampGreen(true);
                PackMl.CompleteTransientState();
                break;

            case PackMlState.Holding:
                foreach (var axis in Context.Axes.Values) axis.Stop();
                SetTowerLampGreen(false);
                PackMl.CompleteTransientState();
                break;

            case PackMlState.Unholding:
                Context.Alarms.ClearAll("Unhold");
                foreach (var unit in Units) unit.ReenterCurrentState();
                SetTowerLampGreen(true);
                PackMl.CompleteTransientState();
                break;

            case PackMlState.Aborting:
                foreach (var ax in Context.Axes.Values)
                {
                    ax.Stop();
                    ax.MotionProvider?.CancelHoming();
                }
                Context.Bus.TripEStop();
                SetTowerLampGreen(false);
                PackMl.CompleteTransientState();
                break;

            case PackMlState.Clearing:
                if (!TryClearEStopSafely(out var clearBlockedBy))
                {
                    RefuseRecoveryWhileUnsafe("Clear", clearBlockedBy);
                    break;
                }
                Context.Alarms.ClearAll("Clear");
                PackMl.CompleteTransientState();
                break;
        }
    }

    public const int AlarmHomingTimeout = 8201;
    public const int AlarmAxisFault = 8202;

    /// <summary>실장비 원점 초기화의 한 단계. Start가 거부되면 그 이유로 중단하고, Done이 될 때까지 Timeout만큼 기다린다.</summary>
    private sealed record ResetPhase(
        string Title,
        Func<CommandResult> Start,
        Func<IReadOnlyList<string>> Pending,
        TimeSpan Timeout,
        int TimeoutAlarm);

    private Queue<ResetPhase>? _realReset;
    private ResetPhase? _currentResetPhase;
    private long _resetPhaseStartedTs;

    /// <summary>
    /// 실장비 초기화 순서: ① 먼저 후진할 실린더(retractBeforeHoming) → ② 축 원점(homeOrder 작은 것부터) → ③ 나머지 실린더 후진.
    /// 각 단계는 센서로 끝난 것을 확인한 뒤 다음으로 간다. 한꺼번에 움직이면 기구끼리 부딪칠 수 있다.
    /// </summary>
    private Queue<ResetPhase> BuildRealResetPlan(IReadOnlyList<ServoAxisDevice> unhomedAxes)
    {
        _currentResetPhase = null;
        var plan = new Queue<ResetPhase>();

        void AddRetract(IReadOnlyList<DoubleActingCylinderDevice> cylinders, string title)
        {
            if (cylinders.Count == 0) return;
            plan.Enqueue(new ResetPhase(
                title,
                () =>
                {
                    foreach (var cyl in cylinders)
                    {
                        var res = cyl.ActuateBwd();
                        if (!res.Accepted) return res;
                    }
                    return CommandResult.Ok();
                },
                () => cylinders.Where(c => !c.IsBwd).Select(c => c.Spec.Id).ToList(),
                TimeSpan.FromMilliseconds(Math.Max(500, cylinders.Max(c => c.Spec.Timing.TimeoutMs))),
                AlarmRetractFailed));
        }

        AddRetract(Context.Cylinders.Values.Where(c => c.Spec.RetractBeforeHoming).ToList(), "실린더 먼저 후진");
        foreach (var group in unhomedAxes.GroupBy(a => a.Spec.HomeOrder).OrderBy(g => g.Key))
        {
            var axes = group.ToList();
            plan.Enqueue(new ResetPhase(
                $"원점 복귀 {string.Join(", ", axes.Select(a => a.Spec.Id))}",
                () =>
                {
                    foreach (var axis in axes)
                    {
                        var guard = Context.Interlocks.CheckCommandAllowed(axis.Spec.Id, "Home");
                        if (!guard.Accepted) return guard;
                    }
                    foreach (var axis in axes) axis.MotionProvider!.StartHoming();
                    return CommandResult.Ok();
                },
                () => axes.Where(a => !a.IsHomed).Select(a => a.Spec.Id).ToList(),
                _plcAxes.Where(p => axes.Any(a => a.Spec.Id == p.AxisId)).Select(p => p.HomeTimeout).DefaultIfEmpty(TimeSpan.FromSeconds(60)).Max(),
                AlarmHomingTimeout));
        }
        AddRetract(Context.Cylinders.Values.Where(c => !c.Spec.RetractBeforeHoming).ToList(), "실린더 후진");
        return plan;
    }

    /// <summary>실장비 원점 초기화 진행 (Resetting 중 스캔마다). 모두 끝나면 초기화를 마치고, 막히거나 시간을 넘기면 정지로 되돌린다.</summary>
    private void ContinueRealReset()
    {
        while (true)
        {
            if (_currentResetPhase is null)
            {
                if (_realReset is null || !_realReset.TryDequeue(out var next))
                {
                    _realReset = null;
                    FinishReset();
                    return;
                }
                _currentResetPhase = next;
                _resetPhaseStartedTs = System.Diagnostics.Stopwatch.GetTimestamp();
                LogEvent("Homing", next.Title);
                var started = next.Start();
                if (!started.Accepted)
                {
                    AbandonRealReset($"원점 초기화를 진행할 수 없습니다 ({next.Title}): {started.Message}");
                    return;
                }
            }

            var pending = _currentResetPhase.Pending();
            if (pending.Count == 0)
            {
                _currentResetPhase = null;
                continue;
            }
            if (System.Diagnostics.Stopwatch.GetElapsedTime(_resetPhaseStartedTs) > _currentResetPhase.Timeout)
            {
                var ids = string.Join(", ", pending);
                var phase = _currentResetPhase;
                AbandonRealReset($"{phase.Title} 시간 초과: {ids}");
                Context.Alarms.Raise(phase.TimeoutAlarm, "Homing", $"{ids} ({phase.Timeout.TotalSeconds:0.#}초)");
            }
            return;
        }
    }

    private void AbandonRealReset(string reason)
    {
        foreach (var axis in Context.Axes.Values)
        {
            axis.MotionProvider?.CancelHoming();
            axis.Stop();
        }
        _realReset = null;
        _currentResetPhase = null;
        _lastRecoveryRefusal = reason;
        LogEvent("Homing", reason);
        PackMl.RevertResetToStopped();
    }

    /// <summary>원점 초기화의 마무리: 알람·신호 초기화, 가상 원점, 진공·실린더 원위치, 유닛 초기화.</summary>
    private void FinishReset()
    {
        Context.Alarms.ClearAll();
        Context.ResetSignalsToDefault();
        Context.ClearPartJudgements();
        if (!RealPlantMode)
        {
            foreach (var axis in Context.Axes.Values)
            {
                axis.HomeImmediate(0.0);
            }
        }
        foreach (var vac in Context.Vacuums.Values)
        {
            vac.AllOff();
        }
        if (!RealPlantMode)
        {
            foreach (var cyl in Context.Cylinders.Values) cyl.ActuateBwd();
        }
        foreach (var unit in Units)
        {
            unit.ResetToInitial(resetCounters: true);
        }
        SetTowerLampGreen(false);
        PackMl.CompleteTransientState();
    }

    /// <summary>
    /// 비상정지 래치는 프로젝트의 비상정지 인터락(EmergencyAbort=true) 조건이 모두 정상일 때만 푼다.
    /// 조건은 실제 입력(DI_EmoOk, DI_SafetyDoorClosed 등)을 본다. 가상 설비에서는 시뮬레이터가 같은 입력을 쓴다.
    /// 소프트웨어 래치는 하드웨어 안전 회로를 대신하지 않는다 — 감시·표시용이다.
    /// </summary>
    public bool TryClearEStopSafely(out string blockedBy)
    {
        var unsafeRules = Context.Project.Interlocks
            .Where(r => r.EmergencyAbort && !EquipmentExpressionEvaluator.EvaluateBoolean(r.GuardExpression, Context))
            .ToList();
        if (unsafeRules.Count > 0)
        {
            blockedBy = string.Join(", ", unsafeRules.Select(r => $"{r.Name} ({r.GuardExpression})"));
            return false;
        }
        blockedBy = "";
        Context.Bus.ClearEStop();
        return true;
    }

    private string? _lastRecoveryRefusal;

    private void RefuseRecoveryWhileUnsafe(string command, string blockedBy)
    {
        _lastRecoveryRefusal = $"비상정지 원인이 남아 있어 해제하지 않았습니다: {blockedBy}. 원인을 없앤 뒤 다시 [알람 해제]를 누르세요.";
        var rule = Context.Project.Interlocks.First(r => r.EmergencyAbort && !EquipmentExpressionEvaluator.EvaluateBoolean(r.GuardExpression, Context));
        Context.Alarms.Raise(rule.AlarmCode, $"{command}Refused", $"비상정지 원인이 남아 있어 {command}을(를) 거부했습니다: {blockedBy}");
        AuditStore.Append("RecoveryRefused", command, blockedBy);
        LogEvent("Safety", $"{command} refused: {blockedBy}");
        PackMl.TryApplyCommand(PackMlCommand.Abort, out _);
        HandlePackMlTransientImmediate();
    }

    private void OnAlarmRaised(ActiveAlarmEntry alm)
    {
        AlarmHistory.RecordRaised(alm, Context.Project.Equipment.Id, PackMl.CurrentState.ToString(), Context.Recipes.ActiveRecipe.Id);
        Blackbox.TriggerCapture(alm.Code, alm.Name, alm.Message, Context.Project.Equipment.Id, Context.Recipes.ActiveRecipe.Id);
        Drivers.NotifyAlarmRaised(alm);
        AuditStore.Append("AlarmRaised", $"#{alm.Code} {alm.Name}", $"{alm.Severity}: {alm.Message} ({alm.SourceContext})");
        LogEvent("ALARM", $"[{alm.Code}] {alm.Name}: {alm.Message}");
    }

    private void RebuildUnits()
    {
        var runners = new List<FsmUnitRunner>();
        foreach (var u in Context.Project.Units)
        {
            var runner = new FsmUnitRunner(
                u,
                Context,
                Simulator,
                ScriptCompiler,
                msg => LogEvent($"Script:{u.Id}", msg),
                _customHooks,
                Vision);
            runner.StateTransitioned += (unitId, from, to) =>
                LogEvent($"Seq:{unitId}", $"{from} -> {to}");
            runner.UnitCycleCompleted += OnUnitCycleCompleted;
            runners.Add(runner);
        }
        Units = runners;
    }

    private void OnUnitCycleCompleted(string unitId, int cycleSeq, double tactMs)
    {
        var judged = Context.DequeuePartJudgement();
        if (RealPlantMode)
        {
            RecordRealUnitCompleted(unitId, cycleSeq, tactMs, judged != false);
            return;
        }

        var vis = Vision.LatestRecord;
        var recentScope = TraceBuffer.GetSamples(60);
        var peakVac = recentScope.Count > 0 ? recentScope.Min(s => s.VacuumKpa) : -82.0;
        if (peakVac > -10.0) peakVac = -82.0; // Default nominal if vacuum channel was idle in conveyor cell

        var passed = judged ?? vis?.Passed != false;
        var rawDx = vis?.OffsetDxMm ?? 0.0;
        var rawDy = vis?.OffsetDyMm ?? 0.0;
        var rawDTheta = vis?.OffsetDThetaDeg ?? 0.0;

        var effDx = rawDx;
        var effDy = rawDy;
        var primaryCountingUnit = Units.FirstOrDefault(u => u.HasCycleCompleteNode);
        if (primaryCountingUnit is null || string.Equals(primaryCountingUnit.UnitId, unitId, StringComparison.OrdinalIgnoreCase))
        {
            var r2r = R2RController.EvaluateAndStepCycle(rawDx, rawDy, rawDTheta);
            effDx = r2r.EffectiveDxMm;
            effDy = r2r.EffectiveDyMm;

            if (r2r.ExceededGuardband)
            {
                Context.Alarms.Raise(6002, "APC.R2R", r2r.ClampDetail);
            }

            var dieCell = WaferMap.RecordDieCompleted(
                passed,
                effDx,
                effDy,
                tactMs,
                passed ? "Good Bonded (Bin 1)" : (vis?.VerdictCode ?? "Process NG"));
            OeeTracker.RecordUnitProcessed(passed);
            Production.RecordUnit(Context.Project.Equipment.Id, Context.Recipes.ActiveRecipe.Id, passed, tactMs);

            var fdcSnap = Analytics.GetHealthSnapshot();
            var servoTorque = fdcSnap.Channels.FirstOrDefault(c => c.ParameterName.Contains("Torque", StringComparison.OrdinalIgnoreCase))?.LatestValue ?? 34.5;
            var genRec = Genealogy.CreateUnitRecord(
                Context.Project.Equipment.Id,
                Context.Recipes.ActiveRecipe.Id,
                dieCell?.Row ?? 0,
                dieCell?.Col ?? cycleSeq,
                rawDx,
                rawDy,
                r2r.AppliedOffsetXUm,
                r2r.AppliedOffsetYUm,
                r2r.ResidualRadialUm,
                tactMs,
                peakVac,
                servoTorque,
                passed);
            RunOrEnqueuePersistence(() => Analytics.Historian.InsertUnitGenealogy(genRec));
        }

        var eqId = Context.Project.Equipment.Id;
        var rcpId = Context.Recipes.ActiveRecipe.Id;
        var verdict = passed ? "OK" : "NG";
        RunOrEnqueuePersistence(() =>
        {
            var (_, anomalies) = Analytics.RecordCompletedCycle(
                eqId,
                rcpId,
                cycleSeq,
                tactMs,
                effDx,
                effDy,
                rawDTheta,
                38.0,
                peakVac,
                verdict: verdict);

            foreach (var anom in anomalies)
            {
                LogEvent("FDC", $"[{anom.Severity}] {anom.ParameterName}={anom.ObservedValue} (Z={anom.ZScore:F1}): {anom.Diagnosis}");
                AuditStore.Append("FdcAnomaly", anom.ParameterName, $"{anom.RuleViolated}: {anom.Diagnosis}");
                if (anom.Severity == "Critical")
                {
                    Context.Alarms.Raise(4001, $"FDC.{anom.ParameterName}", $"{anom.ParameterName}={anom.ObservedValue} (Z={anom.ZScore:F1})");
                }
            }
        });
    }

    /// <summary>
    /// 실장비 제품 1개 완료. 실제로 잰 값만 남긴다: 택트, 양품/불량 판정, 압력 센서가 연결돼 있으면 진공압.
    /// 비전 오차·토크·진동처럼 재지 않은 값은 '측정 안 됨'으로 저장한다 (모의 값이 품질 기록에 섞이면 안 된다).
    /// </summary>
    private void RecordRealUnitCompleted(string unitId, int cycleSeq, double tactMs, bool passed)
    {
        const double none = MeasuredValue.NotMeasured;
        var primary = Units.FirstOrDefault(u => u.HasCycleCompleteNode);
        if (primary is not null && !string.Equals(primary.UnitId, unitId, StringComparison.OrdinalIgnoreCase)) return;

        var eqId = Context.Project.Equipment.Id;
        var rcpId = Context.Recipes.ActiveRecipe.Id;
        var vacuum = GetVacuumTelemetry().FirstOrDefault(v => v.PressureMeasured);
        double? peakVac = null;
        if (vacuum is not null && TraceBuffer.GetSamples(60) is { Count: > 0 } trace) peakVac = trace.Min(x => x.VacuumKpa);

        var die = WaferMap.RecordDieCompleted(passed, 0.0, 0.0, tactMs, passed ? "Good (Bin 1)" : "NG");
        OeeTracker.RecordUnitProcessed(passed);
        Production.RecordUnit(eqId, rcpId, passed, tactMs);
        var genRec = Genealogy.CreateUnitRecord(eqId, rcpId, die?.Row ?? 0, die?.Col ?? cycleSeq, none, none, none, none, none, tactMs, peakVac ?? none, none, passed);
        RunOrEnqueuePersistence(() =>
        {
            Analytics.Historian.InsertUnitGenealogy(genRec);
            Analytics.RecordMeasuredCycle(eqId, rcpId, cycleSeq, tactMs, peakVac, passed ? "OK" : "NG");
        });
    }

    /// <summary>스텝의 '사용자 동작(InvokeCustomHook)'에서 이름으로 부를 C# 동작을 등록한다. 같은 이름이 있으면 바꾼다.</summary>
    public void RegisterHook(string name, CustomSequenceHook hook)
    {
        lock (_sync) _customHooks[name] = hook;
    }

    private void RegisterBuiltInHooks()
    {
        _customHooks["VisionAlignCorrection"] = (ctx, sim, toleranceKey) =>
        {
            // 이 훅은 모의 영상으로 계산한다. 실제 제품을 모의 결과로 합격시키면 안 된다.
            if (ctx.RealPlantMode) return new CustomHookOutcome(false, 3001, ScriptExecutionContext.RealVisionUnavailable);

            if (ctx.IoBySymbol.TryGetValue("DO_VisionTrigger", out var trig))
            {
                ctx.Bus.WriteDo(trig.Channel, true);
            }

            var tol = ctx.Recipes.GetParam(string.IsNullOrWhiteSpace(toleranceKey) ? "VisionToleranceMm" : toleranceKey, 0.15);
            var forceNg = sim?.Faults.ForceVisionAlignNg == true;
            var rec = Vision.RunInspection(
                ctx.Project.Equipment.Id,
                "HookVisionAlign",
                toleranceMm: tol,
                shiftPxU: forceNg ? 24.5 : null,
                shiftPxV: forceNg ? -18.0 : null,
                angleDeg: forceNg ? 2.15 : null,
                injectSurfaceDefect: forceNg);

            if (ctx.IoBySymbol.TryGetValue("DO_VisionTrigger", out var trigOff))
            {
                ctx.Bus.WriteDo(trigOff.Channel, false);
            }

            if (!rec.Passed)
            {
                var ngDie = WaferMap.RecordDieCompleted(false, rec.OffsetDxMm, rec.OffsetDyMm, 0.0, $"Vision NG ({rec.VerdictCode})");
                OeeTracker.RecordUnitProcessed(false);
                var ngRadUm = Math.Sqrt(rec.OffsetDxMm * rec.OffsetDxMm + rec.OffsetDyMm * rec.OffsetDyMm) * 1000.0;
                var ngGen = Genealogy.CreateUnitRecord(
                    ctx.Project.Equipment.Id,
                    ctx.Recipes.ActiveRecipe.Id,
                    ngDie?.Row ?? 0,
                    ngDie?.Col ?? 0,
                    rec.OffsetDxMm,
                    rec.OffsetDyMm,
                    0.0,
                    0.0,
                    ngRadUm,
                    0.0,
                    -80.0,
                    35.0,
                    passed: false);
                RunOrEnqueuePersistence(() => Analytics.Historian.InsertUnitGenealogy(ngGen));
                AuditStore.Append("VisionNg", rec.InspectionId, $"{rec.VerdictCode}: {rec.VerdictDetail}");
                return new CustomHookOutcome(false, 3001, rec.VerdictDetail);
            }

            if (ctx.Axes.TryGetValue("Axis_Theta", out var theta))
            {
                var moveRes = theta.MoveNamed("Pos_Aligned");
                if (!moveRes.Accepted)
                {
                    return new CustomHookOutcome(false, moveRes.AlarmCode ?? 3001, moveRes.Message);
                }
            }

            return new CustomHookOutcome(true, null, rec.VerdictDetail);
        };
    }

    private void SetTowerLampGreen(bool on)
    {
        if (Context.IoBySymbol.TryGetValue("DO_TowerLampGreen", out var lamp))
        {
            Context.Bus.WriteDo(lamp.Channel, on);
        }
    }

    public void LogEvent(string category, string message)
    {
        lock (_sync)
        {
            _logs.Add(new RuntimeEventLog(DateTime.UtcNow, category, message));
            if (_logs.Count > 300) _logs.RemoveAt(0);
        }
    }

    public void Dispose()
    {
        _persistChannel.Writer.TryComplete();
        try { _persistWorker.Wait(3000); } catch { /* ignore */ }
        AuditStore.Dispose();
        AlarmHistory.Dispose();
        Production.Dispose();
        RtMonitor.Dispose();
        Analytics.Historian.Dispose();
        Drivers.Dispose();
        ScriptCompiler.Dispose();
        Context.Bus.Dispose();
    }
}
