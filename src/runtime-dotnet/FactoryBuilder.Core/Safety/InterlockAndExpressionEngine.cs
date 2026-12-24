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

    /// <summary>실장비 모드인가. 스크립트·훅이 모의 비전 같은 가짜 결과를 쓰지 않도록 확인한다.</summary>
    public bool RealPlantMode { get; set; }

    private readonly Queue<bool> _partJudgements = new();

    /// <summary>제품 하나의 양품/불량 판정을 순서대로 쌓는다. 완료 수량을 셀 때 먼저 쌓인 것부터 꺼내 쓴다.</summary>
    public void EnqueuePartJudgement(bool good)
    {
        lock (_signalSync)
        {
            _partJudgements.Enqueue(good);
            while (_partJudgements.Count > 1000) _partJudgements.Dequeue();
        }
    }

    public bool? DequeuePartJudgement()
    {
        lock (_signalSync) return _partJudgements.TryDequeue(out var good) ? good : null;
    }

    public void ClearPartJudgements()
    {
        lock (_signalSync) _partJudgements.Clear();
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

    /// <summary>디지털 출력 하나를 켜고 끈다. 인터락(OutputOn/OutputOff)을 확인한다.</summary>
    public CommandResult WriteDigitalOutput(string symbol, bool on)
    {
        if (!IoBySymbol.TryGetValue(symbol, out var spec) || spec.Direction != "DO") return CommandResult.Rejected($"디지털 출력 '{symbol}'이(가) 없습니다.");
        var guard = Interlocks.CheckCommandAllowed(symbol, on ? "OutputOn" : "OutputOff");
        if (!guard.Accepted) return guard;
        return Bus.WriteDo(spec.Channel, on)
            ? CommandResult.Ok($"{symbol} {(on ? "ON" : "OFF")}")
            : CommandResult.Rejected($"{symbol} 출력 거부: 비상정지가 걸려 있어 출력을 바꿀 수 없습니다.");
    }

    public bool WriteAnalogOutput(string symbol, double value)
    {
        if (!IoBySymbol.TryGetValue(symbol, out var spec) || spec.Direction != "AO") return false;
        return Bus.WriteAo(spec.Channel, value);
    }
}

public sealed class InterlockEngine
{
    /// <summary>인터락 규칙의 '막을 동작'에 쓸 수 있는 값. 여기 없는 값은 아무 동작도 막지 못하므로 검증기가 오류로 알린다.</summary>
    public static readonly IReadOnlyList<string> KnownOperations =
    [
        "MoveAny", "MovePositive", "MoveNegative", "Home",
        "ActuateFwd", "ActuateBwd", "Suction", "Release",
        "OutputOn", "OutputOff", "SystemExecute"
    ];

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

    public InterlockSpec? EvaluateCyclicSafetyWatchdog() => EvaluateEmergencyInterlocks() ?? StopAxesMovingAgainstInterlock();

    /// <summary>
    /// 움직이는 도중에 조건이 깨진 축을 세운다. 자동 운전뿐 아니라 수동 이동 중에도 부른다.
    /// 규칙 대상이 '*'이면 움직이는 모든 축이 해당된다.
    /// </summary>
    public InterlockSpec? StopAxesMovingAgainstInterlock()
    {
        InterlockSpec? tripped = null;
        foreach (var rule in _ctx.Project.Interlocks)
        {
            if (rule.EmergencyAbort || rule.BlockedOperation is not ("MoveAny" or "MovePositive" or "MoveNegative")) continue;
            foreach (var axis in _ctx.Axes.Values)
            {
                if (rule.TargetDeviceOrAxis != "*" && !rule.TargetDeviceOrAxis.Equals(axis.Spec.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (!axis.IsBusy || !Applies(rule, axis)) continue;
                if (EquipmentExpressionEvaluator.EvaluateBoolean(rule.GuardExpression, _ctx)) continue;
                axis.Stop();
                _ctx.Alarms.Raise(rule.AlarmCode, $"MidMotionWatchdog:{rule.Id}", axis.Spec.Id);
                tripped ??= rule;
            }
        }
        return tripped;

        static bool Applies(InterlockSpec rule, ServoAxisDevice axis) => rule.BlockedOperation switch
        {
            "MovePositive" => axis.TargetPos > axis.ActualPos,
            "MoveNegative" => axis.TargetPos < axis.ActualPos,
            _ => true
        };
    }
}

/// <summary>스텝 안에서만 의미가 있는 값 (전이 조건 평가에 쓴다).</summary>
public readonly record struct ExpressionScope(
    bool StepDwellCompleted = false,
    bool CustomHookCompleted = false,
    double StepElapsedMs = 0.0);

public static class EquipmentExpressionEvaluator
{
    [Flags]
    private enum EvalFault
    {
        None = 0,
        UnknownName = 1,
        Arithmetic = 2
    }

    /// <summary>조건식에서 쓸 수 있는 고정 이름 (프로젝트 I/O·축 이름이 아닌 것).</summary>
    public static readonly IReadOnlyList<string> BuiltInSymbols =
        ["true", "false", "StepDwellCompleted", "CustomHookCompleted", "StepElapsedMs"];

    public static readonly IReadOnlyList<string> AxisProperties =
        ["ActualPos", "TargetPos", "ActualVel", "IsBusy", "IsHomed", "InTarget"];

    public static bool EvaluateBoolean(
        string expression,
        EquipmentRuntimeContext ctx,
        bool stepDwellCompleted = false,
        bool customHookCompleted = false) =>
        EvaluateBoolean(expression, ctx, new ExpressionScope(stepDwellCompleted, customHookCompleted));

    /// <summary>
    /// 조건식을 참/거짓으로 평가한다. 빈 식은 참이다.
    /// 문법이 틀렸거나 프로젝트에 없는 이름을 만나면 거짓이다 — 인터락이면 막는 쪽, 전이면 넘어가지 않는 쪽으로 안전하다.
    /// ('!없는이름'이 참이 되어 인터락이 풀리는 일이 없다.)
    /// </summary>
    public static bool EvaluateBoolean(string? expression, EquipmentRuntimeContext ctx, in ExpressionScope scope)
    {
        var parsed = EquipmentExpression.Parse(expression);
        if (!parsed.Succeeded) return false;
        if (parsed.Root is null) return true;
        var fault = EvalFault.None;
        var value = EvalBool(parsed.Root, ctx, scope, ref fault);
        return fault == EvalFault.None && value;
    }

    /// <summary>숫자 식을 계산한다 (예: "120", "Recipe.PickX + 0.5"). 이름이 없거나 문법이 틀리면 false.</summary>
    public static bool TryEvaluateNumber(string? expression, EquipmentRuntimeContext ctx, out double value, out string? error)
    {
        value = 0.0;
        error = null;
        var parsed = EquipmentExpression.Parse(expression);
        if (!parsed.Succeeded || parsed.Root is null)
        {
            error = parsed.Error ?? "값이 비어 있습니다.";
            return false;
        }
        // 움직일 위치·출력 값에 없는 레시피 항목을 쓰면 0으로 간주하지 않고 거부한다
        foreach (var leaf in EquipmentExpression.Leaves(parsed.Root).OfType<SymbolExpr>())
        {
            if (leaf.Name.StartsWith("Recipe.", StringComparison.OrdinalIgnoreCase) && !ctx.Recipes.HasParam(leaf.Name[7..]))
            {
                error = $"현재 레시피 '{ctx.Recipes.ActiveRecipe.Id}'에 '{leaf.Name[7..]}' 항목이 없습니다.";
                return false;
            }
        }
        var fault = EvalFault.None;
        value = EvalNumber(parsed.Root, ctx, default, ref fault);
        if (fault != EvalFault.None || double.IsNaN(value) || double.IsInfinity(value))
        {
            error = $"'{expression}'을(를) 계산할 수 없습니다. 이름을 확인하세요.";
            value = 0.0;
            return false;
        }
        return true;
    }

    private static bool EvalBool(ExprNode node, EquipmentRuntimeContext ctx, in ExpressionScope scope, ref EvalFault fault)
    {
        switch (node)
        {
            case NotExpr n:
                return !EvalBool(n.Operand, ctx, scope, ref fault);
            case BinaryExpr { Op: "&&" or "||" } b:
            {
                var isOr = b.Op == "||";
                var left = EvalBool(b.Left, ctx, scope, ref fault);
                var rightFault = EvalFault.None;
                var right = EvalBool(b.Right, ctx, scope, ref rightFault);
                // 왼쪽만으로 결과가 정해져도 오른쪽의 '없는 이름'은 놓치지 않는다. 그러지 않으면 'A || 오타'가 A가 켜진 동안만 멀쩡해 보인다.
                // 0으로 나누기 같은 계산 오류는 'N == 0 || X / N > 2'처럼 왼쪽이 막아 주면 문제 삼지 않는다.
                var decidedByLeft = left == isOr;
                fault |= decidedByLeft ? rightFault & EvalFault.UnknownName : rightFault;
                return isOr ? left || right : left && right;
            }
            case BinaryExpr { IsComparison: true } b:
            {
                var l = EvalNumber(b.Left, ctx, scope, ref fault);
                var r = EvalNumber(b.Right, ctx, scope, ref fault);
                if (double.IsNaN(l) || double.IsNaN(r)) { fault |= EvalFault.Arithmetic; return false; }
                return b.Op switch
                {
                    "<=" => l <= r,
                    ">=" => l >= r,
                    "==" => Math.Abs(l - r) < 1e-6,
                    "!=" => Math.Abs(l - r) >= 1e-6,
                    "<" => l < r,
                    ">" => l > r,
                    _ => false
                };
            }
            case InPosExpr p:
                if (!ctx.Axes.TryGetValue(p.AxisId, out var axis) || !axis.HasNamedPosition(p.PositionId))
                {
                    fault |= EvalFault.UnknownName;
                    return false;
                }
                return axis.IsInNamedPosition(p.PositionId);
            default:
                return Math.Abs(EvalNumber(node, ctx, scope, ref fault)) >= 0.5;
        }
    }

    private static double EvalNumber(ExprNode node, EquipmentRuntimeContext ctx, in ExpressionScope scope, ref EvalFault fault)
    {
        switch (node)
        {
            case NumberExpr n:
                return n.Value;
            case NegateExpr n:
                return -EvalNumber(n.Operand, ctx, scope, ref fault);
            case SymbolExpr s:
                return ResolveSymbol(s.Name, ctx, scope, ref fault);
            case BinaryExpr { Op: "+" or "-" or "*" or "/" } b:
            {
                var l = EvalNumber(b.Left, ctx, scope, ref fault);
                var r = EvalNumber(b.Right, ctx, scope, ref fault);
                if (b.Op == "/" && Math.Abs(r) < 1e-12) { fault |= EvalFault.Arithmetic; return 0.0; }
                return b.Op switch { "+" => l + r, "-" => l - r, "*" => l * r, _ => l / r };
            }
            default:
                return EvalBool(node, ctx, scope, ref fault) ? 1.0 : 0.0;
        }
    }

    private static double ResolveSymbol(string name, EquipmentRuntimeContext ctx, in ExpressionScope scope, ref EvalFault fault)
    {
        static double B(bool v) => v ? 1.0 : 0.0;

        if (name.Equals("true", StringComparison.OrdinalIgnoreCase)) return 1.0;
        if (name.Equals("false", StringComparison.OrdinalIgnoreCase)) return 0.0;
        if (name.Equals("StepDwellCompleted", StringComparison.OrdinalIgnoreCase)) return B(scope.StepDwellCompleted);
        if (name.Equals("CustomHookCompleted", StringComparison.OrdinalIgnoreCase)) return B(scope.CustomHookCompleted);
        if (name.Equals("StepElapsedMs", StringComparison.OrdinalIgnoreCase)) return scope.StepElapsedMs;

        // 같은 이름이면 신호가 I/O보다 먼저다 (기존 해석 순서)
        if (ctx.SignalsBySymbol.ContainsKey(name)) return B(ctx.ReadSignal(name));
        if (ctx.IoBySymbol.ContainsKey(name)) return ctx.ReadIoAnalog(name);

        var dot = name.LastIndexOf('.');
        if (dot <= 0) { fault |= EvalFault.UnknownName; return 0.0; }
        if (name.StartsWith("Recipe.", StringComparison.OrdinalIgnoreCase)) return ctx.Recipes.GetParam(name[7..]);
        if (name.StartsWith("Signal.", StringComparison.OrdinalIgnoreCase))
        {
            var sig = name[7..];
            if (ctx.SignalsBySymbol.ContainsKey(sig)) return B(ctx.ReadSignal(sig));
            fault |= EvalFault.UnknownName;
            return 0.0;
        }

        var owner = name[..dot];
        var prop = name[(dot + 1)..].ToUpperInvariant();
        if (ctx.Axes.TryGetValue(owner, out var axis))
        {
            switch (prop)
            {
                case "ACTUALPOS": return axis.ActualPos;
                case "TARGETPOS": return axis.TargetPos;
                case "ACTUALVEL": return axis.ActualVel;
                case "ISBUSY": return B(axis.IsBusy);
                case "ISHOMED": return B(axis.IsHomed);
                case "INTARGET": return B(axis.IsInTargetPosition);
            }
        }
        if (ctx.Cylinders.TryGetValue(owner, out var cyl))
        {
            if (prop == "ISFWD") return B(cyl.IsFwd);
            if (prop == "ISBWD") return B(cyl.IsBwd);
        }
        if (ctx.Vacuums.TryGetValue(owner, out var vac) && prop == "ISVACUUMOK") return B(vac.IsVacuumOk);

        fault |= EvalFault.UnknownName;
        return 0.0;
    }
}
