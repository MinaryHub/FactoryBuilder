using System.Globalization;
using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Safety;

public sealed record HandshakeSignalSnapshot(string Id, string Description, bool Value);

public sealed class EquipmentRuntimeContext
{
    private readonly Dictionary<string, bool> _signalStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _signalSync = new();

    public EquipmentProject Project { get; }
    public IProcessImageBus Bus { get; }
    public AlarmManager Alarms { get; }
    public RecipeManager Recipes { get; }

    public IReadOnlyDictionary<string, HandshakeSignalSpec> SignalsBySymbol { get; }
    public IReadOnlyDictionary<string, IoPointSpec> IoBySymbol { get; }
    public IReadOnlyDictionary<string, ServoAxisDevice> Axes { get; }
    public IReadOnlyDictionary<string, DoubleActingCylinderDevice> Cylinders { get; }
    public IReadOnlyDictionary<string, VacuumPadDevice> Vacuums { get; }
    public InterlockEngine Interlocks { get; }

    /// <param name="initializeOutputs">
    /// false면 출력(DO)을 프로젝트 기본값으로 다시 쓰지 않는다. 운전 중 설비에서 프로젝트를 다시 읽을 때
    /// 밸브·솔레노이드가 예기치 않게 움직이지 않도록 핫리로드에서 사용한다.
    /// </param>
    public EquipmentRuntimeContext(EquipmentProject project, IProcessImageBus bus, bool initializeOutputs = true)
    {
        Project = project;
        Bus = bus;
        Alarms = new AlarmManager(project.Alarms);
        Recipes = new RecipeManager(project.Recipes);
        SignalsBySymbol = project.HandshakeSignals.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        IoBySymbol = project.IoPoints.ToDictionary(io => io.Id, StringComparer.OrdinalIgnoreCase);

        Interlocks = new InterlockEngine(this);

        var axes = new Dictionary<string, ServoAxisDevice>(StringComparer.OrdinalIgnoreCase);
        foreach (var ax in project.Axes)
        {
            axes[ax.Id] = new ServoAxisDevice(ax, bus, Interlocks.CheckCommandAllowed);
        }
        Axes = axes;

        var cyls = new Dictionary<string, DoubleActingCylinderDevice>(StringComparer.OrdinalIgnoreCase);
        var vacs = new Dictionary<string, VacuumPadDevice>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in project.Devices)
        {
            if (dev.Kind.Equals("DoubleActingCylinder", StringComparison.OrdinalIgnoreCase))
            {
                cyls[dev.Id] = new DoubleActingCylinderDevice(dev, IoBySymbol, bus, Interlocks.CheckCommandAllowed);
            }
            else if (dev.Kind.Equals("VacuumPad", StringComparison.OrdinalIgnoreCase))
            {
                vacs[dev.Id] = new VacuumPadDevice(dev, IoBySymbol, bus, Interlocks.CheckCommandAllowed);
            }
        }
        Cylinders = cyls;
        Vacuums = vacs;

        InitializeDefaultIo(initializeOutputs);
        ResetSignalsToDefault();
    }

    public void InitializeDefaultIo(bool includeOutputs = true)
    {
        foreach (var io in Project.IoPoints)
        {
            if (io.Direction == "DI") Bus.WriteDi(io.Channel, io.DefaultSimValue >= 0.5);
            else if (io.Direction == "DO" && includeOutputs) Bus.WriteDo(io.Channel, io.DefaultSimValue >= 0.5);
            else if (io.Direction == "AI") Bus.WriteAi(io.Channel, io.DefaultSimValue);
            else if (io.Direction == "AO" && includeOutputs) Bus.WriteAo(io.Channel, io.DefaultSimValue);
        }
    }

    public void ResetSignalsToDefault()
    {
        lock (_signalSync)
        {
            _signalStates.Clear();
            foreach (var sig in Project.HandshakeSignals)
            {
                _signalStates[sig.Id] = sig.InitialValue;
            }
        }
    }

    public bool ReadSignal(string id)
    {
        lock (_signalSync)
        {
            return _signalStates.GetValueOrDefault(id, false);
        }
    }

    public bool WriteSignal(string id, bool value)
    {
        lock (_signalSync)
        {
            if (!SignalsBySymbol.ContainsKey(id)) return false;
            _signalStates[id] = value;
            return true;
        }
    }

    public IReadOnlyList<HandshakeSignalSnapshot> GetSignalSnapshots()
    {
        lock (_signalSync)
        {
            return Project.HandshakeSignals
                .Select(s => new HandshakeSignalSnapshot(s.Id, s.Description, _signalStates.GetValueOrDefault(s.Id, s.InitialValue)))
                .ToList();
        }
    }

    public bool ReadIoBit(string symbol)
    {
        if (!IoBySymbol.TryGetValue(symbol, out var spec)) return false;
        return spec.Direction switch
        {
            "DI" => Bus.ReadDi(spec.Channel),
            "DO" => Bus.ReadDo(spec.Channel),
            "AI" => Math.Abs(Bus.ReadAi(spec.Channel)) >= 0.5,
            "AO" => Math.Abs(Bus.ReadAo(spec.Channel)) >= 0.5,
            _ => false
        };
    }

    public double ReadIoAnalog(string symbol)
    {
        if (!IoBySymbol.TryGetValue(symbol, out var spec)) return 0.0;
        return spec.Direction switch
        {
            "AI" => Bus.ReadAi(spec.Channel),
            "AO" => Bus.ReadAo(spec.Channel),
            "DI" => Bus.ReadDi(spec.Channel) ? 1.0 : 0.0,
            "DO" => Bus.ReadDo(spec.Channel) ? 1.0 : 0.0,
            _ => 0.0
        };
    }

    public bool WriteAnalogOutput(string symbol, double value)
    {
        if (!IoBySymbol.TryGetValue(symbol, out var spec) || spec.Direction != "AO") return false;
        return Bus.WriteAo(spec.Channel, value);
    }
}

public sealed class InterlockEngine
{
    private readonly EquipmentRuntimeContext _ctx;

    public InterlockEngine(EquipmentRuntimeContext ctx)
    {
        _ctx = ctx;
    }

    public CommandResult CheckCommandAllowed(string targetId, string operation)
    {
        foreach (var rule in _ctx.Project.Interlocks)
        {
            var targetMatches = rule.TargetDeviceOrAxis == "*" ||
                                rule.TargetDeviceOrAxis.Equals(targetId, StringComparison.OrdinalIgnoreCase);
            var opMatches = rule.BlockedOperation == "SystemExecute" ||
                            rule.BlockedOperation.Equals(operation, StringComparison.OrdinalIgnoreCase);

            if (!targetMatches || !opMatches) continue;

            var safe = EquipmentExpressionEvaluator.EvaluateBoolean(rule.GuardExpression, _ctx);
            if (!safe)
            {
                var alarm = _ctx.Alarms.Raise(rule.AlarmCode, $"Interlock:{rule.Id}", $"Blocked {targetId}.{operation}");
                return CommandResult.Rejected($"[{rule.Id}] {rule.Name} — {alarm.Message}", rule.AlarmCode);
            }
        }
        return CommandResult.Ok();
    }

    /// <summary>비상정지 인터락만 평가한다. 어긋난 규칙이 있으면 E-Stop을 걸고 알람을 낸 뒤 그 규칙을 돌려준다.</summary>
    public InterlockSpec? EvaluateEmergencyInterlocks()
    {
        foreach (var rule in _ctx.Project.Interlocks)
        {
            if (!rule.EmergencyAbort) continue;
            if (!EquipmentExpressionEvaluator.EvaluateBoolean(rule.GuardExpression, _ctx))
            {
                _ctx.Bus.TripEStop();
                _ctx.Alarms.Raise(rule.AlarmCode, $"Watchdog:{rule.Id}");
                return rule;
            }
        }
        return null;
    }

    public InterlockSpec? EvaluateCyclicSafetyWatchdog()
    {
        foreach (var rule in _ctx.Project.Interlocks)
        {
            if (rule.EmergencyAbort)
            {
                if (!EquipmentExpressionEvaluator.EvaluateBoolean(rule.GuardExpression, _ctx))
                {
                    _ctx.Bus.TripEStop();
                    _ctx.Alarms.Raise(rule.AlarmCode, $"Watchdog:{rule.Id}");
                    return rule;
                }
            }
            else if (rule.BlockedOperation == "MoveAny" &&
                     _ctx.Axes.TryGetValue(rule.TargetDeviceOrAxis, out var axis) &&
                     axis.IsBusy)
            {
                if (!EquipmentExpressionEvaluator.EvaluateBoolean(rule.GuardExpression, _ctx))
                {
                    axis.Stop();
                    _ctx.Alarms.Raise(rule.AlarmCode, $"MidMotionWatchdog:{rule.Id}");
                    return rule;
                }
            }
        }
        return null;
    }
}

public static class EquipmentExpressionEvaluator
{
    public static bool EvaluateBoolean(
        string expression,
        EquipmentRuntimeContext ctx,
        bool stepDwellCompleted = false,
        bool customHookCompleted = false)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;

        var orParts = expression.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (orParts.Length > 1)
        {
            return orParts.Any(p => EvaluateBoolean(p, ctx, stepDwellCompleted, customHookCompleted));
        }

        var andParts = expression.Split("&&", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (andParts.Length > 1)
        {
            return andParts.All(p => EvaluateBoolean(p, ctx, stepDwellCompleted, customHookCompleted));
        }

        var atom = expression.Trim();
        if (atom.StartsWith('!'))
        {
            return !EvaluateBoolean(atom[1..].Trim(), ctx, stepDwellCompleted, customHookCompleted);
        }

        if (atom.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (atom.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (atom.Equals("StepDwellCompleted", StringComparison.OrdinalIgnoreCase)) return stepDwellCompleted;
        if (atom.Equals("CustomHookCompleted", StringComparison.OrdinalIgnoreCase)) return customHookCompleted;

        var inPosIdx = atom.IndexOf(".InPos(", StringComparison.OrdinalIgnoreCase);
        if (inPosIdx > 0 && atom.EndsWith(')'))
        {
            var axisId = atom[..inPosIdx].Trim();
            var posId = atom[(inPosIdx + 7)..^1].Trim();
            return ctx.Axes.TryGetValue(axisId, out var axis) && axis.IsInNamedPosition(posId);
        }

        if (atom.EndsWith(".IsFwd", StringComparison.OrdinalIgnoreCase))
        {
            var cylId = atom[..^6].Trim();
            return ctx.Cylinders.TryGetValue(cylId, out var cyl) && cyl.IsFwd;
        }
        if (atom.EndsWith(".IsBwd", StringComparison.OrdinalIgnoreCase))
        {
            var cylId = atom[..^6].Trim();
            return ctx.Cylinders.TryGetValue(cylId, out var cyl) && cyl.IsBwd;
        }

        if (atom.EndsWith(".IsVacuumOk", StringComparison.OrdinalIgnoreCase))
        {
            var vacId = atom[..^11].Trim();
            return ctx.Vacuums.TryGetValue(vacId, out var vac) && vac.IsVacuumOk;
        }

        ReadOnlySpan<string> ops = ["<=", ">=", "==", "!=", "<", ">"];
        foreach (var op in ops)
        {
            var idx = atom.IndexOf(op, StringComparison.Ordinal);
            if (idx > 0)
            {
                var lhs = ResolveNumericValue(atom[..idx].Trim(), ctx);
                var rhs = ResolveNumericValue(atom[(idx + op.Length)..].Trim(), ctx);
                return op switch
                {
                    "<=" => lhs <= rhs,
                    ">=" => lhs >= rhs,
                    "==" => Math.Abs(lhs - rhs) < 1e-6,
                    "!=" => Math.Abs(lhs - rhs) >= 1e-6,
                    "<" => lhs < rhs,
                    ">" => lhs > rhs,
                    _ => false
                };
            }
        }

        if (atom.StartsWith("Signal.", StringComparison.OrdinalIgnoreCase))
        {
            return ctx.ReadSignal(atom[7..].Trim());
        }
        if (ctx.SignalsBySymbol.ContainsKey(atom))
        {
            return ctx.ReadSignal(atom);
        }

        return ctx.ReadIoBit(atom);
    }

    private static double ResolveNumericValue(string token, EquipmentRuntimeContext ctx)
    {
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var literal))
        {
            return literal;
        }

        if (token.EndsWith(".ActualPos", StringComparison.OrdinalIgnoreCase))
        {
            var axisId = token[..^10].Trim();
            return ctx.Axes.TryGetValue(axisId, out var axis) ? axis.ActualPos : double.NaN;
        }

        if (token.StartsWith("Recipe.", StringComparison.OrdinalIgnoreCase))
        {
            return ctx.Recipes.GetParam(token[7..].Trim());
        }

        if (token.StartsWith("Signal.", StringComparison.OrdinalIgnoreCase))
        {
            return ctx.ReadSignal(token[7..].Trim()) ? 1.0 : 0.0;
        }

        if (ctx.SignalsBySymbol.ContainsKey(token))
        {
            return ctx.ReadSignal(token) ? 1.0 : 0.0;
        }

        if (ctx.IoBySymbol.ContainsKey(token))
        {
            return ctx.ReadIoAnalog(token);
        }

        return 0.0;
    }
}
