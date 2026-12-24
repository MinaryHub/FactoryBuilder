using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Devices;

public sealed record CommandResult(bool Accepted, string Message, int? AlarmCode = null)
{
    public static CommandResult Ok(string msg = "OK") => new(true, msg);
    public static CommandResult Rejected(string msg, int? alarmCode = null) => new(false, msg, alarmCode);
}

/// <summary>실장비에서 축을 실제로 움직이는 쪽 (예: PLC 위치결정 축). 피드백은 프로세스 이미지 축 슬롯으로 돌려준다.</summary>
public interface IAxisMotionProvider
{
    bool SupportsHoming { get; }
    bool HomingInProgress { get; }
    CommandResult StartMove(double target, double velocity);
    void Stop();
    void StartHoming();
    void CancelHoming();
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

    /// <summary>실장비 모드에서 이 축을 움직이는 쪽. null이면 프로세스 이미지(가상 설비)만 움직인다.</summary>
    public IAxisMotionProvider? MotionProvider { get; set; }

    public void HomeImmediate(double homePos = 0.0) => _bus.SetAxisHomed(Spec.AxisIndex, homePos);
    public void Stop()
    {
        _bus.StopAxis(Spec.AxisIndex);
        MotionProvider?.Stop();
    }

    /// <summary>마지막으로 명령한 위치에 도착해 멈춰 있는가 (좌표로 직접 이동한 뒤 확인할 때 쓴다).</summary>
    public bool IsInTargetPosition
    {
        get
        {
            var snap = Snapshot;
            return !snap.IsBusy && Math.Abs(snap.ActualPos - snap.TargetPos) <= Spec.InPositionWindow;
        }
    }

    public bool HasNamedPosition(string posId) => _positions.ContainsKey(posId);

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
            return CommandResult.Rejected($"{Spec.Id} 축에 '{posId}' 포지션이 없습니다. 포지션 이름을 확인하세요.");
        }
        return MoveAbsolute(pos.Target, pos.Velocity);
    }

    /// <summary>실장비 모드: 원점이 잡히지 않은 축은 움직이지 않는다 (위치를 믿을 수 없으므로).</summary>
    public bool RequireHomedForMotion { get; set; }

    public CommandResult MoveAbsolute(double target, double velocity)
    {
        if (RequireHomedForMotion && !IsHomed)
        {
            return CommandResult.Rejected($"{Spec.Id} 이동 거부: 원점이 잡혀 있지 않습니다. 서보 드라이브·모션 컨트롤러에서 원점 복귀를 먼저 하세요.");
        }
        if (target < Spec.SoftLimitNeg || target > Spec.SoftLimitPos)
        {
            return CommandResult.Rejected(
                $"{Spec.Id} 이동 거부: 목표 {target:F2}{Spec.Unit}가 이동 가능 범위(소프트 리밋 {Spec.SoftLimitNeg:F1} ~ {Spec.SoftLimitPos:F1}{Spec.Unit})를 벗어납니다.");
        }

        var guard = _interlockGuard(Spec.Id, "MoveAny");
        if (!guard.Accepted)
        {
            return guard;
        }
        var actual = ActualPos;
        if (Math.Abs(target - actual) > 1e-9)
        {
            guard = _interlockGuard(Spec.Id, target > actual ? "MovePositive" : "MoveNegative");
            if (!guard.Accepted) return guard;
        }

        var clampedVel = Math.Clamp(Math.Abs(velocity), 1.0, Spec.MaxVelocity);
        var ok = _bus.CommandAxisMove(Spec.AxisIndex, target, clampedVel, Spec.MaxAccel);
        if (ok && MotionProvider is not null)
        {
            var sent = MotionProvider.StartMove(target, clampedVel);
            if (!sent.Accepted)
            {
                _bus.StopAxis(Spec.AxisIndex); // PLC로 못 보낸 이동을 '이동 중'으로 남겨 두지 않는다
                return sent;
            }
        }
        return ok
            ? CommandResult.Ok($"{Spec.Id} 이동 중 → {target:F2}{Spec.Unit} (속도 {clampedVel:F0}{Spec.Unit}/s)")
            : CommandResult.Rejected($"{Spec.Id} 이동 거부: 비상정지가 걸려 있습니다. 원인을 없앤 뒤 [알람 해제]를 누르세요.");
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
            ? CommandResult.Ok($"{Spec.Id} 전진")
            : CommandResult.Rejected($"{Spec.Id} 출력 거부: 비상정지가 걸려 있어 출력을 켤 수 없습니다.");
    }

    public CommandResult ActuateBwd()
    {
        // 후진도 인터락 대상이다 (예: 워크가 걸린 상태에서 클램프 후진 금지). 규칙이 없으면 그대로 허용된다.
        var guard = _interlockGuard(Spec.Id, "ActuateBwd");
        if (!guard.Accepted) return guard;

        _bus.WriteDo(_fwdDoCh, false);
        return _bus.WriteDo(_bwdDoCh, true)
            ? CommandResult.Ok($"{Spec.Id} 후진")
            : CommandResult.Rejected($"{Spec.Id} 출력 거부: 비상정지가 걸려 있어 출력을 켤 수 없습니다.");
    }
}

public sealed class VacuumPadDevice
{
    private readonly IProcessImageBus _bus;
    private readonly int _suctionDoCh;
    private readonly int _blowDoCh;
    private readonly int _vacDiCh;
    private readonly Func<string, string, CommandResult> _interlockGuard;

    public DeviceSpec Spec { get; }

    public VacuumPadDevice(
        DeviceSpec spec,
        IReadOnlyDictionary<string, IoPointSpec> ioMap,
        IProcessImageBus bus,
        Func<string, string, CommandResult>? interlockGuard = null)
    {
        Spec = spec;
        _bus = bus;
        _interlockGuard = interlockGuard ?? ((_, _) => CommandResult.Ok());
        _suctionDoCh = ioMap[spec.Bindings["suctionDo"]].Channel;
        _blowDoCh = ioMap[spec.Bindings["blowDo"]].Channel;
        _vacDiCh = ioMap[spec.Bindings["vacSensorDi"]].Channel;
    }

    public bool IsVacuumOk => _bus.ReadDi(_vacDiCh);

    public CommandResult SuctionOn()
    {
        // 흡착 시작도 인터락 대상이다 (예: 헤드가 올라간 상태에서 흡착 금지). 규칙이 없으면 그대로 허용된다.
        var guard = _interlockGuard(Spec.Id, "Suction");
        if (!guard.Accepted) return guard;

        _bus.WriteDo(_blowDoCh, false);
        return _bus.WriteDo(_suctionDoCh, true)
            ? CommandResult.Ok($"{Spec.Id} 흡착 시작")
            : CommandResult.Rejected($"{Spec.Id} 흡착 거부: 비상정지가 걸려 있어 출력을 켤 수 없습니다.");
    }

    public CommandResult ReleaseWithBlow()
    {
        // 흡착 해제(파기)는 자재 낙하로 이어질 수 있어 인터락 대상이다. 규칙이 없으면 그대로 허용된다.
        var guard = _interlockGuard(Spec.Id, "Release");
        if (!guard.Accepted) return guard;

        _bus.WriteDo(_suctionDoCh, false);
        _bus.WriteDo(_blowDoCh, true);
        return CommandResult.Ok($"{Spec.Id} 흡착 해제 (파기)");
    }

    /// <summary>흡착·파기 모두 끈다. 흡착을 끄면 자재가 떨어질 수 있어 해제와 같은 인터락을 본다.</summary>
    public CommandResult TurnOff()
    {
        var guard = _interlockGuard(Spec.Id, "Release");
        if (!guard.Accepted) return guard;
        AllOff();
        return CommandResult.Ok($"{Spec.Id} 정지");
    }

    public void AllOff()
    {
        _bus.WriteDo(_suctionDoCh, false);
        _bus.WriteDo(_blowDoCh, false);
    }
}
