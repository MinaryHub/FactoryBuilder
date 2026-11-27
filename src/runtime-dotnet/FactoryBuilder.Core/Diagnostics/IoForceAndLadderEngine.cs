using System.Globalization;
using System.Text;
using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Core.Diagnostics;

public sealed record IoForceEntry(
    string IoId,
    string Direction,
    int Channel,
    bool ForcedValue,
    DateTime AppliedAtUtc);

public sealed record ActuatorResponseStat(
    string Key,
    string DeviceId,
    string DeviceName,
    string ActionName,
    double LastResponseMs,
    double MaxResponseMs,
    int NominalMs,
    int TimeoutMs,
    int SampleCount,
    string HealthGrade);

/// <summary>
/// Safe I/O Force Override Table & Pneumatic/Vacuum Actuator Response Time Meter.
/// Applies forced DI/DO overrides deterministically after virtual physics scan and blocks unsafe DO forces under E-Stop.
/// </summary>
public sealed class IoForceCommissioningManager
{
    private sealed class TimingTracker
    {
        public required string Key { get; init; }
        public required string DeviceId { get; init; }
        public required string DeviceName { get; init; }
        public required string ActionName { get; init; }
        public required int DoChannel { get; init; }
        public required int DiChannel { get; init; }
        public required int NominalMs { get; init; }
        public required int TimeoutMs { get; init; }
        public bool PrevDoState;
        public bool Measuring;
        public double ElapsedMs;
        public double LastResponseMs;
        public double MaxResponseMs;
        public int SampleCount;
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<string, IoForceEntry> _forces = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TimingTracker> _trackers = [];

    public IoForceCommissioningManager(EquipmentProject project, bool realPlantMode = false)
    {
        RebuildTrackers(project, realPlantMode);
    }

    public int ActiveForceCount
    {
        get { lock (_sync) return _forces.Count; }
    }

    public void RebuildTrackers(EquipmentProject project, bool realPlantMode = false)
    {
        lock (_sync)
        {
            _forces.Clear();
            _trackers.Clear();
            var ioMap = project.IoPoints.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var dev in project.Devices)
            {
                if (dev.Kind.Equals("DoubleActingCylinder", StringComparison.OrdinalIgnoreCase))
                {
                    if (dev.Bindings.TryGetValue("fwdDo", out var fwdDo) &&
                        dev.Bindings.TryGetValue("fwdDi", out var fwdDi) &&
                        ioMap.TryGetValue(fwdDo, out var doSpec) &&
                        ioMap.TryGetValue(fwdDi, out var diSpec))
                    {
                        _trackers.Add(new TimingTracker
                        {
                            Key = $"{dev.Id}.Fwd",
                            DeviceId = dev.Id,
                            DeviceName = dev.Name,
                            ActionName = "Forward",
                            DoChannel = doSpec.Channel,
                            DiChannel = diSpec.Channel,
                            NominalMs = dev.Timing.SimResponseMs,
                            TimeoutMs = dev.Timing.TimeoutMs,
                            LastResponseMs = realPlantMode ? 0 : dev.Timing.SimResponseMs,
                            MaxResponseMs = realPlantMode ? 0 : dev.Timing.SimResponseMs,
                            SampleCount = realPlantMode ? 0 : 1
                        });
                    }

                    if (dev.Bindings.TryGetValue("bwdDo", out var bwdDo) &&
                        dev.Bindings.TryGetValue("bwdDi", out var bwdDi) &&
                        ioMap.TryGetValue(bwdDo, out var bDoSpec) &&
                        ioMap.TryGetValue(bwdDi, out var bDiSpec))
                    {
                        _trackers.Add(new TimingTracker
                        {
                            Key = $"{dev.Id}.Bwd",
                            DeviceId = dev.Id,
                            DeviceName = dev.Name,
                            ActionName = "Backward",
                            DoChannel = bDoSpec.Channel,
                            DiChannel = bDiSpec.Channel,
                            NominalMs = dev.Timing.SimResponseMs,
                            TimeoutMs = dev.Timing.TimeoutMs,
                            LastResponseMs = realPlantMode ? 0 : dev.Timing.SimResponseMs,
                            MaxResponseMs = realPlantMode ? 0 : dev.Timing.SimResponseMs,
                            SampleCount = realPlantMode ? 0 : 1
                        });
                    }
                }
                else if (dev.Kind.Equals("VacuumPad", StringComparison.OrdinalIgnoreCase))
                {
                    if (dev.Bindings.TryGetValue("suctionDo", out var sucDo) &&
                        dev.Bindings.TryGetValue("vacSensorDi", out var vacDi) &&
                        ioMap.TryGetValue(sucDo, out var sDoSpec) &&
                        ioMap.TryGetValue(vacDi, out var sDiSpec))
                    {
                        _trackers.Add(new TimingTracker
                        {
                            Key = $"{dev.Id}.Suction",
                            DeviceId = dev.Id,
                            DeviceName = dev.Name,
                            ActionName = "Suction",
                            DoChannel = sDoSpec.Channel,
                            DiChannel = sDiSpec.Channel,
                            NominalMs = dev.Timing.SimResponseMs,
                            TimeoutMs = dev.Timing.TimeoutMs,
                            LastResponseMs = realPlantMode ? 0 : dev.Timing.SimResponseMs,
                            MaxResponseMs = realPlantMode ? 0 : dev.Timing.SimResponseMs,
                            SampleCount = realPlantMode ? 0 : 1
                        });
                    }
                }
            }
        }
    }

    public static bool IsSafetyEmergencyInput(EquipmentProject project, string ioId)
    {
        if (string.IsNullOrWhiteSpace(ioId)) return false;
        var pattern = $@"(?<![A-Za-z0-9_]){System.Text.RegularExpressions.Regex.Escape(ioId)}(?![A-Za-z0-9_])";
        return project.Interlocks.Any(r =>
            r.EmergencyAbort &&
            !string.IsNullOrWhiteSpace(r.GuardExpression) &&
            System.Text.RegularExpressions.Regex.IsMatch(r.GuardExpression, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    public CommandResult SetForce(EquipmentRuntimeContext ctx, string ioId, bool? forcedValue, bool realPlantMode = false)
    {
        if (!ctx.IoBySymbol.TryGetValue(ioId, out var spec))
        {
            return CommandResult.Rejected($"I/O symbol '{ioId}' does not exist in project.");
        }

        lock (_sync)
        {
            if (forcedValue is null)
            {
                _forces.Remove(spec.Id);
                return CommandResult.Ok($"Released force override on {spec.Id}.");
            }

            if (realPlantMode && spec.Direction == "DI" && IsSafetyEmergencyInput(ctx.Project, spec.Id))
            {
                return CommandResult.Rejected(
                    $"안전 인터락 차단: 실장비 모드에서는 비상정지 감시 입력(DI) '{spec.Id}'을(를) 강제(Force)할 수 없습니다. 실제 EMO·안전문 회로를 점검하세요.",
                    1001);
            }

            if (spec.Direction == "DO" && forcedValue.Value && ctx.Bus.IsEStopLatched)
            {
                return CommandResult.Rejected(
                    $"Safety Interlock: Cannot force DO '{spec.Id}' HIGH while E-Stop is latched.",
                    1001);
            }

            var entry = new IoForceEntry(spec.Id, spec.Direction, spec.Channel, forcedValue.Value, DateTime.UtcNow);
            _forces[spec.Id] = entry;

            if (spec.Direction == "DI")
            {
                ctx.Bus.WriteDi(spec.Channel, forcedValue.Value);
            }
            else if (spec.Direction == "DO")
            {
                ctx.Bus.WriteDo(spec.Channel, forcedValue.Value);
            }

            return CommandResult.Ok($"Forced {spec.Direction} '{spec.Id}' (Ch.{spec.Channel}) = {(forcedValue.Value ? "ON (1)" : "OFF (0)")}");
        }
    }

    public int ClearAllForces(EquipmentRuntimeContext ctx)
    {
        lock (_sync)
        {
            var count = _forces.Count;
            foreach (var entry in _forces.Values)
            {
                if (entry.Direction == "DO")
                {
                    ctx.Bus.WriteDo(entry.Channel, false);
                }
            }
            _forces.Clear();
            return count;
        }
    }

    public void ApplyCyclicOverridesAndMeasureTiming(EquipmentRuntimeContext ctx, double dtMs)
    {
        lock (_sync)
        {
            if (_forces.Count > 0)
            {
                var estop = ctx.Bus.IsEStopLatched;
                foreach (var key in _forces.Keys.ToList())
                {
                    var f = _forces[key];
                    if (f.Direction == "DI")
                    {
                        ctx.Bus.WriteDi(f.Channel, f.ForcedValue);
                    }
                    else if (f.Direction == "DO")
                    {
                        if (estop && f.ForcedValue)
                        {
                            // Hardware STO safety drops forced DO ON immediately
                            _forces.Remove(key);
                            ctx.Bus.WriteDo(f.Channel, false);
                        }
                        else
                        {
                            ctx.Bus.WriteDo(f.Channel, f.ForcedValue);
                        }
                    }
                }
            }

            foreach (var tr in _trackers)
            {
                var doHigh = ctx.Bus.ReadDo(tr.DoChannel);
                var diHigh = ctx.Bus.ReadDi(tr.DiChannel);

                if (doHigh && !tr.PrevDoState && !diHigh)
                {
                    tr.Measuring = true;
                    tr.ElapsedMs = 0;
                }
                else if (!doHigh)
                {
                    tr.Measuring = false;
                    tr.ElapsedMs = 0;
                }

                if (tr.Measuring)
                {
                    tr.ElapsedMs += dtMs;
                    if (diHigh)
                    {
                        tr.LastResponseMs = Math.Round(tr.ElapsedMs, 1);
                        tr.MaxResponseMs = Math.Round(Math.Max(tr.MaxResponseMs, tr.LastResponseMs), 1);
                        tr.SampleCount++;
                        tr.Measuring = false;
                    }
                }

                tr.PrevDoState = doHigh;
            }
        }
    }

    public IReadOnlyList<IoForceEntry> GetActiveForces()
    {
        lock (_sync)
        {
            return _forces.Values.OrderBy(f => f.Direction).ThenBy(f => f.Channel).ToList();
        }
    }

    public IReadOnlyList<ActuatorResponseStat> GetActuatorResponseStats()
    {
        lock (_sync)
        {
            return _trackers.Select(t =>
            {
                var grade = t.SampleCount == 0
                    ? "NoData"
                    : t.LastResponseMs <= t.NominalMs * 1.45
                        ? "Optimal"
                        : t.LastResponseMs <= t.TimeoutMs * 0.75
                            ? "Sluggish"
                            : "TimeoutRisk";

                return new ActuatorResponseStat(
                    t.Key,
                    t.DeviceId,
                    t.DeviceName,
                    t.ActionName,
                    t.LastResponseMs,
                    t.MaxResponseMs,
                    t.NominalMs,
                    t.TimeoutMs,
                    t.SampleCount,
                    grade);
            }).ToList();
        }
    }
}

public sealed record LadderContactNode(
    string RawToken,
    string Symbol,
    string ConditionTag,
    bool IsNormallyClosed,
    bool IsEnergized,
    string LiveValueText);

public sealed record LadderBranchGroup(
    IReadOnlyList<LadderContactNode> SeriesContacts,
    bool IsBranchEnergized);

public sealed record LadderRungSnapshot(
    int RungNumber,
    string InterlockId,
    string Name,
    string TargetDeviceOrAxis,
    string BlockedOperation,
    int AlarmCode,
    bool EmergencyAbort,
    string GuardExpression,
    IReadOnlyList<LadderBranchGroup> ParallelBranches,
    bool IsSafeCoilEnergized,
    string AsciiSchematic);

/// <summary>
/// IEC 61131-3 Boolean Ladder Diagram (LD) Rung Compiler & Live Contact Evaluator.
/// Compiles InterlockSpec.GuardExpression into series/parallel contact networks and evaluates power rail continuity.
/// </summary>
public static class LadderLogicCompiler
{
    public static IReadOnlyList<LadderRungSnapshot> EvaluateInterlockRungs(EquipmentRuntimeContext ctx)
    {
        var rungs = new List<LadderRungSnapshot>(ctx.Project.Interlocks.Count);
        var idx = 1;

        foreach (var rule in ctx.Project.Interlocks)
        {
            var expr = string.IsNullOrWhiteSpace(rule.GuardExpression) ? "true" : rule.GuardExpression;
            var orParts = expr.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var branches = new List<LadderBranchGroup>(Math.Max(1, orParts.Length));

            foreach (var branchExpr in orParts)
            {
                var andParts = branchExpr.Split("&&", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var contacts = andParts.Select(atom => EvaluateContact(atom, ctx)).ToList();
                var branchEnergized = contacts.All(c => c.IsEnergized);
                branches.Add(new LadderBranchGroup(contacts, branchEnergized));
            }

            var coilSafe = branches.Any(b => b.IsBranchEnergized);
            var ascii = BuildAsciiRung(idx, rule, branches, coilSafe);

            rungs.Add(new LadderRungSnapshot(
                idx++,
                rule.Id,
                rule.Name,
                rule.TargetDeviceOrAxis,
                rule.BlockedOperation,
                rule.AlarmCode,
                rule.EmergencyAbort,
                rule.GuardExpression,
                branches,
                coilSafe,
                ascii));
        }

        return rungs;
    }

    private static LadderContactNode EvaluateContact(string rawAtom, EquipmentRuntimeContext ctx)
    {
        var atom = rawAtom.Trim();
        var energized = EquipmentExpressionEvaluator.EvaluateBoolean(atom, ctx);

        var isNc = false;
        var clean = atom;
        if (clean.StartsWith('!'))
        {
            isNc = true;
            clean = clean[1..].Trim();
        }
        else if (clean.EndsWith("== 0", StringComparison.Ordinal) ||
                 clean.EndsWith("== false", StringComparison.OrdinalIgnoreCase))
        {
            isNc = true;
        }

        var symbol = clean;
        var condTag = isNc ? "NC" : "NO";
        var liveVal = ResolveLiveDisplayValue(clean, ctx);

        ReadOnlySpan<string> ops = ["<=", ">=", "==", "!=", "<", ">"];
        foreach (var op in ops)
        {
            var opIdx = clean.IndexOf(op, StringComparison.Ordinal);
            if (opIdx > 0)
            {
                var lhs = clean[..opIdx].Trim();
                var rhs = clean[(opIdx + op.Length)..].Trim();
                symbol = lhs;
                condTag = $"{op} {rhs}";
                liveVal = ResolveLiveDisplayValue(lhs, ctx);
                break;
            }
        }

        return new LadderContactNode(rawAtom.Trim(), symbol, condTag, isNc, energized, liveVal);
    }

    private static string ResolveLiveDisplayValue(string token, EquipmentRuntimeContext ctx)
    {
        if (token.EndsWith(".ActualPos", StringComparison.OrdinalIgnoreCase))
        {
            var axId = token[..^10].Trim();
            if (ctx.Axes.TryGetValue(axId, out var ax))
            {
                return $"{ax.ActualPos:F2} {ax.Spec.Unit}";
            }
        }

        var inPosIdx = token.IndexOf(".InPos(", StringComparison.OrdinalIgnoreCase);
        if (inPosIdx > 0 && token.EndsWith(')'))
        {
            var axId = token[..inPosIdx].Trim();
            var posId = token[(inPosIdx + 7)..^1].Trim();
            if (ctx.Axes.TryGetValue(axId, out var ax))
            {
                return ax.IsInNamedPosition(posId) ? $"InPos({posId})=TRUE" : $"Pos={ax.ActualPos:F1}";
            }
        }

        if (token.EndsWith(".IsFwd", StringComparison.OrdinalIgnoreCase))
        {
            var cylId = token[..^6].Trim();
            return ctx.Cylinders.TryGetValue(cylId, out var cyl) && cyl.IsFwd ? "FWD=ON" : "FWD=OFF";
        }

        if (token.EndsWith(".IsBwd", StringComparison.OrdinalIgnoreCase))
        {
            var cylId = token[..^6].Trim();
            return ctx.Cylinders.TryGetValue(cylId, out var cyl) && cyl.IsBwd ? "BWD=ON" : "BWD=OFF";
        }

        if (token.EndsWith(".IsVacuumOk", StringComparison.OrdinalIgnoreCase))
        {
            var vacId = token[..^11].Trim();
            return ctx.Vacuums.TryGetValue(vacId, out var vac) && vac.IsVacuumOk ? "VAC=OK" : "VAC=LOW";
        }

        var sigName = token.StartsWith("Signal.", StringComparison.OrdinalIgnoreCase) ? token[7..].Trim() : token;
        if (ctx.SignalsBySymbol.ContainsKey(sigName))
        {
            return ctx.ReadSignal(sigName) ? "SIG=1" : "SIG=0";
        }

        if (ctx.IoBySymbol.TryGetValue(token, out var io))
        {
            var bit = io.Direction == "DI" ? ctx.Bus.ReadDi(io.Channel) : ctx.Bus.ReadDo(io.Channel);
            return bit ? "ON (1)" : "OFF (0)";
        }

        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            return num.ToString("G", CultureInfo.InvariantCulture);
        }

        return EquipmentExpressionEvaluator.EvaluateBoolean(token, ctx) ? "TRUE" : "FALSE";
    }

    private static string BuildAsciiRung(
        int rungNum,
        InterlockSpec rule,
        IReadOnlyList<LadderBranchGroup> branches,
        bool coilEnergized)
    {
        var sb = new StringBuilder();
        for (var b = 0; b < branches.Count; b++)
        {
            sb.Append(b == 0 ? $"R{rungNum:D2} |---" : "    +---");
            foreach (var c in branches[b].SeriesContacts)
            {
                var sym = c.IsNormallyClosed ? "|/|" : "| |";
                var stateMark = c.IsEnergized ? "*" : " ";
                sb.Append($"[{sym}{stateMark} {c.Symbol} {c.ConditionTag}]---");
            }

            if (b == 0)
            {
                var coil = coilEnergized ? "( SAFE* )" : "( TRIP! )";
                sb.Append($"{coil}---| #{rule.AlarmCode}");
            }
            else
            {
                sb.Append("|");
            }

            if (b < branches.Count - 1) sb.AppendLine();
        }
        return sb.ToString();
    }
}
