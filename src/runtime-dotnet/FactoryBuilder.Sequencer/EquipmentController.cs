using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Core.Safety;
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
    private readonly IReadOnlyDictionary<string, CustomSequenceHook> _hooks;
    private readonly Dictionary<string, FsmStateSpec> _states;

    private FsmStateSpec _currentState;
    private bool _entryExecuted;
    private bool _customHookCompleted;
    private double _stepElapsedMs;
    private double _cycleElapsedMs;

    public string UnitId => _spec.Id;
    public string ActiveStateId => _currentState.Id;
    public string ActiveStateName => _currentState.Name;
    public double StepElapsedMs => Math.Round(_stepElapsedMs, 1);
    public int CompletedCycles { get; private set; }
    public double LastCycleTimeMs { get; private set; }

    public event Action<string, string, string>? StateTransitioned; // (unitId, fromId, toId)

    public FsmUnitRunner(
        UnitSpec spec,
        EquipmentRuntimeContext ctx,
        VirtualPlantSimulator? sim,
        IReadOnlyDictionary<string, CustomSequenceHook> hooks)
    {
        _spec = spec;
        _ctx = ctx;
        _sim = sim;
        _hooks = hooks;
        _states = spec.States.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        _currentState = _states[spec.InitialStateId];
    }

    public void ResetToInitial(bool resetCounters = false)
    {
        _currentState = _states[_spec.InitialStateId];
        _entryExecuted = false;
        _customHookCompleted = false;
        _stepElapsedMs = 0;
        _cycleElapsedMs = 0;
        if (resetCounters)
        {
            CompletedCycles = 0;
            LastCycleTimeMs = 0;
        }
    }

    public void ReenterCurrentState()
    {
        _entryExecuted = false;
        _stepElapsedMs = 0;
    }

    /// <summary>
    /// Steps the FSM by dtMs. Returns true if an alarm paused/halted execution.
    /// </summary>
    public bool Tick(double dtMs, out int? raisedAlarmCode)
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
            }
        }
        else
        {
            _stepElapsedMs += dtMs;
        }

        // Check dwell completion if this state is a recipe dwell
        var dwellTargetMs = _currentState.Action.Command == "DwellRecipeParam"
            ? _ctx.Recipes.GetParam(_currentState.Action.Argument, 50.0)
            : 0.0;
        var dwellDone = _stepElapsedMs >= dwellTargetMs;

        // Evaluate outgoing transitions
        foreach (var tr in _currentState.Transitions)
        {
            if (EquipmentExpressionEvaluator.EvaluateBoolean(tr.Condition, _ctx, dwellDone, _customHookCompleted))
            {
                var prevId = _currentState.Id;
                _currentState = _states[tr.ToStateId];
                _entryExecuted = false;
                _customHookCompleted = false;
                _stepElapsedMs = 0;
                StateTransitioned?.Invoke(UnitId, prevId, _currentState.Id);
                return false;
            }
        }

        // Evaluate state timeout
        if (_currentState.TimeoutMs > 0 && _stepElapsedMs >= _currentState.TimeoutMs)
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
                if (!_hooks.TryGetValue(action.Target, out var hook))
                    return CommandResult.Rejected($"Custom C# hook '{action.Target}' is not registered.");
                var res = hook(_ctx, _sim, action.Argument);
                if (!res.Succeeded)
                    return CommandResult.Rejected(res.Detail ?? "Custom hook failed", res.AlarmCode);
                _customHookCompleted = true;
                return CommandResult.Ok(res.Detail ?? "Hook OK");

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
    public PackMlStateMachine PackMl { get; } = new();
    public IReadOnlyList<FsmUnitRunner> Units { get; private set; } = [];
    public bool SimulationEnabled { get; set; } = true;

    public EquipmentController(EquipmentProject project, FactoryBuilder.Core.Hal.IProcessImageBus bus)
    {
        RegisterBuiltInHooks();
        Context = new EquipmentRuntimeContext(project, bus);
        Simulator = new VirtualPlantSimulator(Context);
        RebuildUnits();

        PackMl.StateChanged += (from, to) => LogEvent("PackML", $"State transition: {from} -> {to}");
        Context.Alarms.AlarmRaised += alm => LogEvent("ALARM", $"[{alm.Code}] {alm.Name}: {alm.Message}");
    }

    public IReadOnlyList<RuntimeEventLog> RecentLogs
    {
        get { lock (_sync) return _logs.TakeLast(80).Reverse().ToList(); }
    }

    public void ReloadProject(EquipmentProject updatedProject)
    {
        lock (_sync)
        {
            PackMl.TryApplyCommand(PackMlCommand.Stop, out _);
            Context.Bus.ClearEStop();
            Context = new EquipmentRuntimeContext(updatedProject, Context.Bus);
            Simulator = new VirtualPlantSimulator(Context);
            Context.Alarms.AlarmRaised += alm => LogEvent("ALARM", $"[{alm.Code}] {alm.Name}: {alm.Message}");
            RebuildUnits();
            LogEvent("System", $"Reloaded equipment project '{updatedProject.Equipment.Id}'.");
        }
    }

    public CommandResult SendPackMlCommand(PackMlCommand cmd)
    {
        lock (_sync)
        {
            if (cmd == PackMlCommand.Start)
            {
                // Pre-start master safety check
                var guard = Context.Interlocks.CheckCommandAllowed("*", "SystemExecute");
                if (!guard.Accepted) return guard;
            }

            if (!PackMl.TryApplyCommand(cmd, out var reason))
            {
                return CommandResult.Rejected(reason ?? "Command rejected.");
            }

            HandlePackMlTransientImmediate();
            return CommandResult.Ok($"PackML -> {PackMl.CurrentState}");
        }
    }

    public void StepCycle(double dtMs)
    {
        lock (_sync)
        {
            Context.Bus.TickScan();

            if (SimulationEnabled)
            {
                Simulator.StepPhysics(dtMs / 1000.0);
            }

            // Always run L1 Safety Watchdog when active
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
                    var haltedByAlarm = unit.Tick(dtMs, out _);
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

                // Check Lot Target completion
                var targetLot = (int)Context.Recipes.GetParam("TargetLotQuantity", 0);
                if (targetLot > 0 && Units.Count > 0 && Units.All(u => u.CompletedCycles >= targetLot))
                {
                    SetTowerLampGreen(false);
                    PackMl.NotifyLotCompleted();
                    LogEvent("Lot", $"Target Lot Quantity ({targetLot} pcs) completed!");
                }
            }
        }
    }

    private void HandlePackMlTransientImmediate()
    {
        switch (PackMl.CurrentState)
        {
            case PackMlState.Resetting:
                if (!Simulator.Faults.EmoPressed && !Simulator.Faults.SafetyDoorOpen)
                {
                    Context.Bus.ClearEStop();
                }
                Context.Alarms.ClearAll();
                foreach (var axis in Context.Axes.Values)
                {
                    axis.HomeImmediate(0.0);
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
                PackMl.CompleteTransientState(); // -> Idle
                break;

            case PackMlState.Starting:
                SetTowerLampGreen(true);
                PackMl.CompleteTransientState(); // -> Execute
                break;

            case PackMlState.Holding:
                foreach (var axis in Context.Axes.Values) axis.Stop();
                SetTowerLampGreen(false);
                PackMl.CompleteTransientState(); // -> Held
                break;

            case PackMlState.Unholding:
                Context.Alarms.ClearAll();
                foreach (var unit in Units) unit.ReenterCurrentState();
                SetTowerLampGreen(true);
                PackMl.CompleteTransientState(); // -> Execute
                break;

            case PackMlState.Aborting:
                Context.Bus.TripEStop();
                SetTowerLampGreen(false);
                PackMl.CompleteTransientState(); // -> Aborted
                break;

            case PackMlState.Clearing:
                if (!Simulator.Faults.EmoPressed && !Simulator.Faults.SafetyDoorOpen)
                {
                    Context.Bus.ClearEStop();
                }
                Context.Alarms.ClearAll();
                PackMl.CompleteTransientState(); // -> Stopped
                break;
        }
    }

    private void RebuildUnits()
    {
        var runners = new List<FsmUnitRunner>();
        foreach (var u in Context.Project.Units)
        {
            var runner = new FsmUnitRunner(u, Context, Simulator, _customHooks);
            runner.StateTransitioned += (unitId, from, to) =>
                LogEvent($"Seq:{unitId}", $"{from} -> {to}");
            runners.Add(runner);
        }
        Units = runners;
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
            var simulatedDx = sim?.Faults.ForceVisionAlignNg == true ? 0.42 : 0.03;

            if (ctx.IoBySymbol.TryGetValue("DO_VisionTrigger", out var trigOff))
            {
                ctx.Bus.WriteDo(trigOff.Channel, false);
            }

            if (Math.Abs(simulatedDx) > tol)
            {
                return new CustomHookOutcome(false, 3001, $"Vision dx={simulatedDx:F3}mm > tol={tol:F3}mm");
            }

            if (ctx.Axes.TryGetValue("Axis_Theta", out var theta))
            {
                var moveRes = theta.MoveNamed("Pos_Aligned");
                if (!moveRes.Accepted)
                {
                    return new CustomHookOutcome(false, moveRes.AlarmCode ?? 3001, moveRes.Message);
                }
            }

            return new CustomHookOutcome(true, null, $"Aligned dx={simulatedDx:F3}mm");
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
        Context.Bus.Dispose();
    }
}
