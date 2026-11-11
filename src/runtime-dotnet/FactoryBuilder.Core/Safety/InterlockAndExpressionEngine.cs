using System.Globalization;
using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Safety;

public sealed class EquipmentRuntimeContext
{
    public EquipmentProject Project { get; }
    public IProcessImageBus Bus { get; }
    public AlarmManager Alarms { get; }
    public RecipeManager Recipes { get; }

    public IReadOnlyDictionary<string, IoPointSpec> IoBySymbol { get; }
    public IReadOnlyDictionary<string, ServoAxisDevice> Axes { get; }
    public IReadOnlyDictionary<string, DoubleActingCylinderDevice> Cylinders { get; }
    public IReadOnlyDictionary<string, VacuumPadDevice> Vacuums { get; }
    public InterlockEngine Interlocks { get; }

    public EquipmentRuntimeContext(EquipmentProject project, IProcessImageBus bus)
    {
        Project = project;
        Bus = bus;
        Alarms = new AlarmManager(project.Alarms);
        Recipes = new RecipeManager(project.Recipes);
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
                vacs[dev.Id] = new VacuumPadDevice(dev, IoBySymbol, bus);
            }
        }
        Cylinders = cyls;
        Vacuums = vacs;

        InitializeDefaultIo();
    }

    public void InitializeDefaultIo()
    {
        foreach (var io in Project.IoPoints)
        {
            var isHigh = io.DefaultSimValue >= 0.5;
            if (io.Direction == "DI") Bus.WriteDi(io.Channel, isHigh);
            else if (io.Direction == "DO") Bus.WriteDo(io.Channel, isHigh);
        }
    }

    public bool ReadIoBit(string symbol)
    {
        if (!IoBySymbol.TryGetValue(symbol, out var spec)) return false;
        return spec.Direction == "DI" ? Bus.ReadDi(spec.Channel) : Bus.ReadDo(spec.Channel);
    }
}

public sealed class InterlockEngine
{
    private readonly EquipmentRuntimeContext _ctx;

    public InterlockEngine(EquipmentRuntimeContext ctx)
    {
        _ctx = ctx;
    }

    /// <summary>
    /// L2 Command Gatekeeper: Prevents unsafe axis/device commands before actuation.
    /// </summary>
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

    /// <summary>
    /// L1 Cyclic Watchdog: Evaluates master safety & active motion interlocks every fast scan cycle.
    /// Returns tripped emergency interlocks if any.
    /// </summary>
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
                // Mid-motion safety violation check!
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

        // Support OR ('||')
        var orParts = expression.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (orParts.Length > 1)
        {
            return orParts.Any(p => EvaluateBoolean(p, ctx, stepDwellCompleted, customHookCompleted));
        }

        // Support AND ('&&')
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

        // Axis_X.InPos(Pos_PickTray)
        var inPosIdx = atom.IndexOf(".InPos(", StringComparison.OrdinalIgnoreCase);
        if (inPosIdx > 0 && atom.EndsWith(')'))
        {
            var axisId = atom[..inPosIdx].Trim();
            var posId = atom[(inPosIdx + 7)..^1].Trim();
            return ctx.Axes.TryGetValue(axisId, out var axis) && axis.IsInNamedPosition(posId);
        }

        // Cyl_StageClamp.IsFwd / IsBwd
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

        // Vac_HeadNozzle.IsVacuumOk
        if (atom.EndsWith(".IsVacuumOk", StringComparison.OrdinalIgnoreCase))
        {
            var vacId = atom[..^11].Trim();
            return ctx.Vacuums.TryGetValue(vacId, out var vac) && vac.IsVacuumOk;
        }

        // Numeric / equality comparisons: <=, >=, ==, !=, <, >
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

        // Direct boolean IO symbol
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

        if (ctx.IoBySymbol.ContainsKey(token))
        {
            return ctx.ReadIoBit(token) ? 1.0 : 0.0;
        }

        return 0.0;
    }
}
