using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Devices;

public sealed record CommandResult(bool Accepted, string Message, int? AlarmCode = null)
{
    public static CommandResult Ok(string msg = "OK") => new(true, msg);
    public static CommandResult Rejected(string msg, int? alarmCode = null) => new(false, msg, alarmCode);
}

public sealed class ServoAxisDevice
{
    private readonly IProcessImageBus _bus;
    private readonly Dictionary<string, TeachingPositionSpec> _positions;
    private readonly Func<string, string, CommandResult> _interlockGuard;

    public AxisSpec Spec { get; }

    public ServoAxisDevice(
        AxisSpec spec,
        IProcessImageBus bus,
        Func<string, string, CommandResult> interlockGuard)
    {
        Spec = spec;
        _bus = bus;
        _interlockGuard = interlockGuard;
        _positions = spec.Positions.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
    }

    public AxisSnapshot Snapshot => _bus.ReadAxis(Spec.AxisIndex);
    public double ActualPos => Snapshot.ActualPos;
    public double ActualVel => Snapshot.ActualVel;
    public double TargetPos => Snapshot.TargetPos;
    public bool IsBusy => Snapshot.IsBusy;
    public bool IsHomed => Snapshot.IsHomed;

    public void HomeImmediate(double homePos = 0.0) => _bus.SetAxisHomed(Spec.AxisIndex, homePos);
    public void Stop() => _bus.StopAxis(Spec.AxisIndex);

    public bool IsInNamedPosition(string posId)
    {
        if (!_positions.TryGetValue(posId, out var pos)) return false;
        var snap = Snapshot;
        return !snap.IsBusy && Math.Abs(snap.ActualPos - pos.Target) <= Spec.InPositionWindow;
    }

    public CommandResult MoveNamed(string posId)
    {
        if (!_positions.TryGetValue(posId, out var pos))
        {
            return CommandResult.Rejected($"Unknown teaching position '{posId}' on axis '{Spec.Id}'.");
        }
        return MoveAbsolute(pos.Target, pos.Velocity);
    }

    public CommandResult MoveAbsolute(double target, double velocity)
    {
        if (target < Spec.SoftLimitNeg || target > Spec.SoftLimitPos)
        {
            return CommandResult.Rejected(
                $"Soft limit violation on {Spec.Id}: target {target:F2}{Spec.Unit} outside [{Spec.SoftLimitNeg:F1}, {Spec.SoftLimitPos:F1}].");
        }

        var guard = _interlockGuard(Spec.Id, "MoveAny");
        if (!guard.Accepted)
        {
            return guard;
        }

        var clampedVel = Math.Clamp(Math.Abs(velocity), 1.0, Spec.MaxVelocity);
        var ok = _bus.CommandAxisMove(Spec.AxisIndex, target, clampedVel, Spec.MaxAccel);
        return ok
            ? CommandResult.Ok($"{Spec.Id} moving to {target:F2}{Spec.Unit} @ {clampedVel:F0}{Spec.Unit}/s")
            : CommandResult.Rejected($"HAL rejected move on {Spec.Id} (E-Stop latched).");
    }
}

public sealed class DoubleActingCylinderDevice
{
    private readonly IProcessImageBus _bus;
    private readonly int _fwdDoCh;
    private readonly int _bwdDoCh;
    private readonly int _fwdDiCh;
    private readonly int _bwdDiCh;
    private readonly Func<string, string, CommandResult> _interlockGuard;

    public DeviceSpec Spec { get; }

    public DoubleActingCylinderDevice(
        DeviceSpec spec,
        IReadOnlyDictionary<string, IoPointSpec> ioMap,
        IProcessImageBus bus,
        Func<string, string, CommandResult> interlockGuard)
    {
        Spec = spec;
        _bus = bus;
        _interlockGuard = interlockGuard;
        _fwdDoCh = ioMap[spec.Bindings["fwdDo"]].Channel;
        _bwdDoCh = ioMap[spec.Bindings["bwdDo"]].Channel;
        _fwdDiCh = ioMap[spec.Bindings["fwdDi"]].Channel;
        _bwdDiCh = ioMap[spec.Bindings["bwdDi"]].Channel;
    }

    public bool IsFwd => _bus.ReadDi(_fwdDiCh) && !_bus.ReadDi(_bwdDiCh);
    public bool IsBwd => _bus.ReadDi(_bwdDiCh) && !_bus.ReadDi(_fwdDiCh);

    public CommandResult ActuateFwd()
    {
        var guard = _interlockGuard(Spec.Id, "ActuateFwd");
        if (!guard.Accepted) return guard;

        _bus.WriteDo(_bwdDoCh, false);
        return _bus.WriteDo(_fwdDoCh, true)
            ? CommandResult.Ok($"{Spec.Id} -> Forward")
            : CommandResult.Rejected($"HAL blocked DO write for {Spec.Id}.");
    }

    public CommandResult ActuateBwd()
    {
        _bus.WriteDo(_fwdDoCh, false);
        return _bus.WriteDo(_bwdDoCh, true)
            ? CommandResult.Ok($"{Spec.Id} -> Backward")
            : CommandResult.Rejected($"HAL blocked DO write for {Spec.Id}.");
    }
}

public sealed class VacuumPadDevice
{
    private readonly IProcessImageBus _bus;
    private readonly int _suctionDoCh;
    private readonly int _blowDoCh;
    private readonly int _vacDiCh;

    public DeviceSpec Spec { get; }

    public VacuumPadDevice(
        DeviceSpec spec,
        IReadOnlyDictionary<string, IoPointSpec> ioMap,
        IProcessImageBus bus)
    {
        Spec = spec;
        _bus = bus;
        _suctionDoCh = ioMap[spec.Bindings["suctionDo"]].Channel;
        _blowDoCh = ioMap[spec.Bindings["blowDo"]].Channel;
        _vacDiCh = ioMap[spec.Bindings["vacSensorDi"]].Channel;
    }

    public bool IsVacuumOk => _bus.ReadDi(_vacDiCh);

    public CommandResult SuctionOn()
    {
        _bus.WriteDo(_blowDoCh, false);
        return _bus.WriteDo(_suctionDoCh, true)
            ? CommandResult.Ok($"{Spec.Id} -> Suction ON")
            : CommandResult.Rejected($"HAL blocked suction DO for {Spec.Id}.");
    }

    public CommandResult ReleaseWithBlow()
    {
        _bus.WriteDo(_suctionDoCh, false);
        _bus.WriteDo(_blowDoCh, true);
        return CommandResult.Ok($"{Spec.Id} -> Vacuum Release / Blow");
    }

    public void AllOff()
    {
        _bus.WriteDo(_suctionDoCh, false);
        _bus.WriteDo(_blowDoCh, false);
    }
}
