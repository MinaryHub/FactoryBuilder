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

    public string UnitId => _spec.Id;
    public string UnitName => _spec.Name;
    public string ActiveStateId => _currentState.Id;
    public string ActiveStateName => _currentState.Name;
    public double StepElapsedMs => Math.Round(_stepElapsedMs, 1);
    public int CompletedCycles { get; private set; }
    public double LastCycleTimeMs { get; private set; }
    public bool HasCycleCompleteNode { get; }
    public bool IsStepPaused { get; private set; }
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
        _currentState = _states[_spec.InitialStateId];
        _entryExecuted = false;
        _customHookCompleted = false;
        _stepElapsedMs = 0;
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

    public void ReenterCurrentState()
    {
        _entryExecuted = false;
        _stepElapsedMs = 0;
        IsStepPaused = false;
    }

    public bool Tick(double dtMs, bool globalSingleStepMode, out int? raisedAlarmCode)
    {
        raisedAlarmCode = null;
        _cycleElapsedMs += dtMs;

        if (!_entryExecuted)
        {
            _entryExecuted = true;
            _customHookCompleted = false;
            _stepElapsedMs = 0;

            var entryRes = ExecuteEntryAction(_currentState.Action);
            if (!entryRes.Accepted)
            {
                raisedAlarmCode = entryRes.AlarmCode ?? _currentState.TimeoutAlarmCode;
                if (raisedAlarmCode is > 0)
                {
                    _ctx.Alarms.Raise(raisedAlarmCode.Value, $"{UnitId}.{_currentState.Id}", entryRes.Message);
                }
                return true;
            }

            if (_currentState.NodeType.Equals("CycleComplete", StringComparison.OrdinalIgnoreCase))
            {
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

        var dwellTargetMs = _currentState.Action.Command == "DwellRecipeParam"
            ? _ctx.Recipes.GetParam(_currentState.Action.Argument, 50.0)
            : 0.0;
        var dwellDone = _stepElapsedMs >= dwellTargetMs;

        foreach (var tr in _currentState.Transitions)
        {
            if (EquipmentExpressionEvaluator.EvaluateBoolean(tr.Condition, _ctx, dwellDone, _customHookCompleted))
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

                _currentState = _states[tr.ToStateId];
                _entryExecuted = false;
                _customHookCompleted = false;
                _stepElapsedMs = 0;
                StateTransitioned?.Invoke(UnitId, prevId, _currentState.Id);
                return false;
            }
        }

        if (!IsStepPaused && _currentState.TimeoutMs > 0 && _stepElapsedMs >= _currentState.TimeoutMs)
        {
            var code = _currentState.TimeoutAlarmCode > 0 ? _currentState.TimeoutAlarmCode : 9999;
            _ctx.Alarms.Raise(code, $"{UnitId}.{_currentState.Id}", $"Step timeout ({_currentState.TimeoutMs}ms)");
            raisedAlarmCode = code;
            return true;
        }

        return false;
    }

    private CommandResult ExecuteEntryAction(StateActionSpec action)
    {
        switch (action.Command)
        {
            case "None":
            case "DwellRecipeParam":
            case "IncrementCycleCount":
                return CommandResult.Ok();

            case "SetSignal":
                var val = action.Argument.Equals("true", StringComparison.OrdinalIgnoreCase) || action.Argument == "1";
                return _ctx.WriteSignal(action.Target, val)
                    ? CommandResult.Ok($"Signal {action.Target} = {val}")
                    : CommandResult.Rejected($"Handshake signal '{action.Target}' is undefined.");

            case "SetAnalog":
                double aoVal;
                if (action.Argument.StartsWith("Recipe.", StringComparison.OrdinalIgnoreCase))
                {
                    aoVal = _ctx.Recipes.GetParam(action.Argument[7..].Trim(), 0.0);
                }
                else if (!double.TryParse(action.Argument, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out aoVal))
                {
                    return CommandResult.Rejected($"아날로그 출력 값 '{action.Argument}'이(가) 숫자가 아닙니다.");
                }
                return _ctx.WriteAnalogOutput(action.Target, aoVal)
                    ? CommandResult.Ok($"AO {action.Target} = {aoVal:F2}")
                    : CommandResult.Rejected($"아날로그 출력 '{action.Target}' 쓰기 거부 (미정의 또는 비상정지 상태).");

            case "MoveAxisNamed":
                if (!_ctx.Axes.TryGetValue(action.Target, out var axis))
                    return CommandResult.Rejected($"Axis '{action.Target}' not found.");
                return axis.MoveNamed(action.Argument);

            case "CylinderActuate":
                if (!_ctx.Cylinders.TryGetValue(action.Target, out var cyl))
                    return CommandResult.Rejected($"Cylinder '{action.Target}' not found.");
                return action.Argument.Equals("Fwd", StringComparison.OrdinalIgnoreCase)
                    ? cyl.ActuateFwd()
                    : cyl.ActuateBwd();

            case "VacuumActuate":
                if (!_ctx.Vacuums.TryGetValue(action.Target, out var vac))
                    return CommandResult.Rejected($"Vacuum '{action.Target}' not found.");
                return action.Argument.Equals("Suction", StringComparison.OrdinalIgnoreCase)
                    ? vac.SuctionOn()
                    : vac.ReleaseWithBlow();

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
                    var res = hook(_ctx, _sim, action.Argument);
                    if (!res.Succeeded)
                        return CommandResult.Rejected(res.Detail ?? "Custom hook failed", res.AlarmCode);
                    _customHookCompleted = true;
                    return CommandResult.Ok(res.Detail ?? "Hook OK");
                }

                return CommandResult.Rejected($"Custom C# hook '{action.Target}' is not registered and no script body was provided.");

            default:
                return CommandResult.Ok();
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
        FleetSupervisor = new MultiCellFleetSupervisor(project.Equipment.Domain, Context.Recipes.ActiveRecipe.Id);
        Simulator = new VirtualPlantSimulator(Context);
        ApplyPlantMode(coldStart: true);
        RebuildUnits();

        PackMl.StateChanged += (from, to) =>
        {
            LogEvent("PackML", $"State transition: {from} -> {to}");
            Drivers.NotifyPackMlStateChanged(from.ToString(), to.ToString(), Context.Recipes.ActiveRecipe.Id, ProductionCount);
        };
        Context.Alarms.AlarmRaised += OnAlarmRaised;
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
                return new VacuumTwinTelemetry(d.Id, vac.IsVacuumOk ? -80.0 : 0.0, vac.IsVacuumOk);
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

    public void ReloadProject(EquipmentProject updatedProject)
    {
        lock (_sync)
        {
            if (!CanReloadProject(out var reason))
            {
                throw new InvalidOperationException(reason);
            }
            PackMl.TryApplyCommand(PackMlCommand.Stop, out _);
            // 비상정지 래치는 유지한다. 저장으로 비상정지가 풀리면 안 된다(해제는 원인 제거 후 Clear/Reset으로만).
            ScriptCompiler.ResetAndUnloadCache();
            // 출력(DO)은 현재 상태 그대로 둔다. 다시 읽는다고 밸브가 움직이면 안 된다.
            Context = new EquipmentRuntimeContext(updatedProject, Context.Bus, initializeOutputs: false);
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
            Context.Alarms.AlarmRaised += OnAlarmRaised;
            RebuildUnits();
            AuditStore.Append("ProjectReload", updatedProject.Equipment.Id, $"Hot-reloaded {updatedProject.Units.Count} units, {updatedProject.FieldDrivers.Count} drivers.");
            LogEvent("System", $"Reloaded equipment project '{updatedProject.Equipment.Id}'.");
        }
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
                        if (PackMl.CurrentState == PackMlState.Execute)
                        {
                            return (0x02, "Cannot switch recipe while PackML is in Execute.");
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
                            PackMl.TryApplyCommand(PackMlCommand.Reset, out _);
                            HandlePackMlTransientImmediate();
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
                Context.Recipes.UpsertRecipe(spec, activate: selectImmediately && PackMl.CurrentState != PackMlState.Execute);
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
            var (accepted, msg, primaryCmd, primaryRecipe) = FleetSupervisor.ApplyFleetCommand(command, targetCellId, recipeId);
            if (!accepted) return (false, msg);

            if (!string.IsNullOrWhiteSpace(primaryRecipe))
            {
                Context.Recipes.SelectRecipe(primaryRecipe);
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

    public void StepCycle(double dtMs)
    {
        lock (_sync)
        {
            try
            {
                StepCycleBody(dtMs);
            }
            finally
            {
                // 스캔이 어느 지점에서 끝나든(중간 return 포함) 최종 출력 상태(256 DO + 32 AO)를 실장비 드라이버에 넘긴다
                if (RealPlantMode)
                {
                    foreach (var ax in _plcAxes) ax.UpdateOutputs();
                    Drivers.PublishRealOutputs(Context.Bus, _aoChannels);
                }
            }
        }
    }

    private void StepCycleBody(double dtMs)
    {
        {
            Context.Bus.TickScan();

            if (RealPlantMode)
            {
                ExchangeRealInputs();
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
                if (PackMl.CurrentState == PackMlState.Resetting) ContinueRealHoming();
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
            TraceBuffer.CaptureCycle(Context, Simulator, PackMl.CurrentState.ToString(), dtMs);

            // Step L1 Real-Time Scan Jitter Histogram & Hardware Watchdog Petter (/dev/watchdog)
            // 이 함수는 시퀀스 주기(dtMs)마다 불린다 — 예전에는 고속 주기(2ms)와 비교해 늘 초과였고, 그 값을 가짜로 바꿔 보여 줬다
            var (_, jitterExceeded, jitterMsg) = RtMonitor.StepScanAndKickWatchdog(dtMs);
            if (jitterExceeded && !string.IsNullOrWhiteSpace(jitterMsg))
            {
                Context.Alarms.Raise(7001, "HAL.RTWatchdog", jitterMsg);
            }

            // Capture 50Hz Blackbox Flight Recorder Kinematic & I/O Frame
            var cylMap = GetCylinderTelemetry().ToDictionary(c => c.Id, c => c.StrokeRatio, StringComparer.OrdinalIgnoreCase);
            var vacMap = GetVacuumTelemetry().ToDictionary(v => v.Id, v => v.PressureKpa, StringComparer.OrdinalIgnoreCase);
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
                    if (unhomedAxes.Count > 0)
                    {
                        foreach (var a in unhomedAxes) a.MotionProvider!.StartHoming();
                        _realHomingStartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                        LogEvent("Homing", $"원점 복귀 요청: {string.Join(", ", unhomedAxes.Select(a => a.Spec.Id))}");
                        break; // Resetting 유지
                    }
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
                Context.Alarms.ClearAll();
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
                Context.Alarms.ClearAll();
                PackMl.CompleteTransientState();
                break;
        }
    }

    private long _realHomingStartedTimestamp;
    public const int AlarmHomingTimeout = 8201;
    public const int AlarmAxisFault = 8202;

    /// <summary>원점 초기화의 나머지 단계 (원점이 모두 잡힌 뒤): 알람·신호 초기화, 가상 원점, 진공·실린더 원위치, 유닛 초기화.</summary>
    private void FinishReset()
    {
        Context.Alarms.ClearAll();
        Context.ResetSignalsToDefault();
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
        foreach (var cyl in Context.Cylinders.Values)
        {
            cyl.ActuateBwd();
        }
        foreach (var unit in Units)
        {
            unit.ResetToInitial(resetCounters: true);
        }
        SetTowerLampGreen(false);
        PackMl.CompleteTransientState();
    }

    /// <summary>실장비 원점 복귀 진행 확인 (Resetting 중 스캔마다). 모두 끝나면 초기화를 마치고, 제한시간을 넘기면 정지로 되돌린다.</summary>
    private void ContinueRealHoming()
    {
        var pending = Context.Axes.Values.Where(a => !a.IsHomed).ToList();
        if (pending.Count == 0)
        {
            LogEvent("Homing", "모든 축 원점 복귀 완료.");
            FinishReset();
            return;
        }
        var timeout = _plcAxes.Where(p => pending.Any(a => a.Spec.Id == p.AxisId)).Select(p => p.HomeTimeout).DefaultIfEmpty(TimeSpan.FromSeconds(60)).Max();
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_realHomingStartedTimestamp) > timeout)
        {
            foreach (var a in pending) a.MotionProvider?.CancelHoming();
            var ids = string.Join(", ", pending.Select(a => a.Spec.Id));
            Context.Alarms.Raise(AlarmHomingTimeout, "Homing", $"{ids} ({timeout.TotalSeconds:F0}초)");
            LogEvent("Homing", $"원점 복귀 시간 초과: {ids}");
            PackMl.RevertResetToStopped();
        }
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
        var vis = Vision.LatestRecord;
        var recentScope = TraceBuffer.GetSamples(60);
        var peakVac = recentScope.Count > 0 ? recentScope.Min(s => s.VacuumKpa) : -82.0;
        if (peakVac > -10.0) peakVac = -82.0; // Default nominal if vacuum channel was idle in conveyor cell

        var passed = vis?.Passed != false;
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

    private void RegisterBuiltInHooks()
    {
        _customHooks["VisionAlignCorrection"] = (ctx, sim, toleranceKey) =>
        {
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
                Analytics.Historian.InsertUnitGenealogy(ngGen);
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
        RtMonitor.Dispose();
        Analytics.Historian.Dispose();
        Drivers.Dispose();
        ScriptCompiler.Dispose();
        Context.Bus.Dispose();
    }
}
