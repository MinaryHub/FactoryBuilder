using System.Diagnostics;
using FactoryBuilder.Core.Devices;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Drivers;

/// <summary>실장비 드라이버의 32비트 레지스터 읽기·쓰기 (키 단위).</summary>
public interface IRealRegisterAccess
{
    bool TryGetRegister(string key, out int value);
    void SetRegister(string key, int value);
}

/// <summary>
/// PLC 위치결정 축. PLC(위치결정 모듈)가 서보를 움직이고, PC는 요청 신호·목표 위치를 보내고 완료·현재 위치를 받는다.
///
/// 신호 약속 (흔한 PLC 핸드셰이크):
///  - 원점: [원점 시작] ON → PLC가 원점 복귀 → [원점 완료] ON → PC가 [원점 시작] OFF
///  - 이동: 목표 위치 레지스터 쓰기 → [이동 시작] ON → PLC [이동 중] ON → PC가 [이동 시작] OFF → PLC 이동 끝나면 [이동 중] OFF
/// 신호는 프로젝트 I/O(채널)로 주고받으므로 I/O 화면에서 그대로 보이고, 통신은 실장비 드라이버가 한다.
/// 스캔마다 UpdateFeedback(스캔 시작) → 시퀀스 → UpdateOutputs(스캔 끝) 순서로 불린다.
/// </summary>
public sealed class PlcPositioningAxis : IAxisMotionProvider
{
    // PLC가 [이동 중]을 보이기 전에 짧은 이동이 끝나 버린 경우를 판단하기 위한 최소 대기
    private static readonly TimeSpan MoveAckGrace = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StopPulseMin = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan StopPulseMax = TimeSpan.FromSeconds(2);

    private readonly AxisSpec _axis;
    private readonly AxisMotionSpec _m;
    private readonly IProcessImageBus _bus;
    private readonly IRealRegisterAccess _regs;
    private readonly int _homeStartCh, _homeDoneCh, _moveStartCh, _busyCh;
    private readonly int? _alarmCh, _stopCh;

    private bool _homeRequested;
    private long _homeStartedTs;
    private bool _moveRequested;
    private long _moveRequestedTs;
    private bool _movePending;
    private bool _stopRequested;
    private long _stopRequestedTs;
    private double _target;

    public string TargetKey => $"axis:{_axis.Id}:target";
    public string VelKey => $"axis:{_axis.Id}:vel";
    public string ActualKey => $"axis:{_axis.Id}:actual";
    public string AxisId => _axis.Id;

    public PlcPositioningAxis(AxisSpec axis, IProcessImageBus bus, IRealRegisterAccess regs,
        int homeStartCh, int homeDoneCh, int moveStartCh, int busyCh, int? alarmCh, int? stopCh = null)
    {
        _axis = axis;
        _m = axis.Motion ?? throw new ArgumentException($"{axis.Id}: motion 설정이 없습니다.");
        _bus = bus;
        _regs = regs;
        _homeStartCh = homeStartCh;
        _homeDoneCh = homeDoneCh;
        _moveStartCh = moveStartCh;
        _busyCh = busyCh;
        _alarmCh = alarmCh;
        _stopCh = stopCh;
    }

    public bool SupportsHoming => true;
    public bool HomingInProgress => _homeRequested;
    public TimeSpan HomingElapsed => _homeRequested ? Stopwatch.GetElapsedTime(_homeStartedTs) : TimeSpan.Zero;
    public TimeSpan HomeTimeout => TimeSpan.FromMilliseconds(Math.Max(1000, _m.HomeTimeoutMs));
    public bool AlarmActive { get; private set; }

    public CommandResult StartMove(double target, double velocity)
    {
        var counts = Math.Round(target * _m.CountsPerUnit);
        if (counts is > int.MaxValue or < int.MinValue)
        {
            return CommandResult.Rejected($"{_axis.Id}: 목표 위치 {target}가 PLC 값 범위를 넘습니다 (단위당 값 {_m.CountsPerUnit}).");
        }
        _regs.SetRegister(TargetKey, (int)counts);
        if (!string.IsNullOrWhiteSpace(_m.TargetVelRegister))
        {
            var velCounts = Math.Round(Math.Abs(velocity) * _m.CountsPerUnit);
            var clampedVel = (int)Math.Clamp(velCounts, 1.0, int.MaxValue);
            _regs.SetRegister(VelKey, clampedVel);
        }
        _target = target;
        _stopRequested = false;
        _moveRequested = true;
        _movePending = true;
        _moveRequestedTs = Stopwatch.GetTimestamp();
        return CommandResult.Ok();
    }

    public void Stop()
    {
        _moveRequested = false;
        _movePending = false;
        if (_stopCh.HasValue)
        {
            _stopRequested = true;
            _stopRequestedTs = Stopwatch.GetTimestamp();
        }
    }

    public void StartHoming()
    {
        _stopRequested = false;
        _homeRequested = true;
        _homeStartedTs = Stopwatch.GetTimestamp();
    }

    public void CancelHoming() => _homeRequested = false;

    /// <summary>스캔 시작: PLC 입력(원점 완료·이동 중·알람)과 현재 위치를 축 슬롯에 반영하고 요청 신호를 정리한다.</summary>
    public void UpdateFeedback()
    {
        var homed = _bus.ReadDi(_homeDoneCh);
        var busy = _bus.ReadDi(_busyCh);
        AlarmActive = _alarmCh is { } a && _bus.ReadDi(a);

        var snap = _bus.ReadAxis(_axis.AxisIndex);
        var actual = _regs.TryGetRegister(ActualKey, out var raw) ? raw / _m.CountsPerUnit : snap.ActualPos;

        if (_bus.IsEStopLatched)
        {
            // 비상정지가 걸리면 대기 중이던 모든 PLC 요청(이동·원점·정지)을 즉시 비워, 해제 직후 의도치 않은 재기동을 원천 차단한다
            _homeRequested = false;
            _moveRequested = false;
            _movePending = false;
            _stopRequested = false;
        }

        if (_homeRequested && homed) _homeRequested = false;

        if (_stopRequested)
        {
            var elapsed = Stopwatch.GetElapsedTime(_stopRequestedTs);
            if ((!busy && elapsed >= StopPulseMin) || elapsed >= StopPulseMax)
            {
                _stopRequested = false;
            }
        }

        if (_moveRequested)
        {
            if (busy)
            {
                _moveRequested = false; // PLC가 받아 갔다
            }
            else if (Stopwatch.GetElapsedTime(_moveRequestedTs) >= MoveAckGrace &&
                     Math.Abs(actual - _target) <= _axis.InPositionWindow)
            {
                _moveRequested = false; // [이동 중]을 보기 전에 끝난 짧은 이동
            }
        }
        if (!_moveRequested && !busy) _movePending = false;

        var moving = busy || _movePending;
        var flags = AxisStatusFlags.ServoOn
                    | (homed ? AxisStatusFlags.Homed : AxisStatusFlags.None)
                    | (moving ? AxisStatusFlags.Busy : AxisStatusFlags.InPosition)
                    | (AlarmActive ? AxisStatusFlags.Alarm : AxisStatusFlags.None);
        _bus.WriteAxisFeedback(_axis.AxisIndex, actual, 0.0, flags);
    }

    /// <summary>스캔 끝: 요청 신호를 출력에 쓴다 (실장비 드라이버가 PLC로 보낸다).</summary>
    public void UpdateOutputs()
    {
        _bus.WriteDo(_homeStartCh, _homeRequested);
        _bus.WriteDo(_moveStartCh, _moveRequested);
        if (_stopCh is { } stopCh)
        {
            _bus.WriteDo(stopCh, _stopRequested);
        }
    }
}
