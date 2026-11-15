using System.Diagnostics;

namespace FactoryBuilder.Core.Diagnostics;

public sealed record ScanTimingReport(
    long Samples,
    double TargetPeriodMs,
    double WindowSeconds,
    double PeriodMeanMs,
    double JitterP50Ms,
    double JitterP99Ms,
    double JitterP999Ms,
    double JitterMaxMs,
    double StepP99Ms,
    double StepMaxMs,
    long OverrunCount);

/// <summary>
/// 제어 스캔 루프의 실제 주기와 실행 시간을 가공 없이 기록한다.
/// 지터 = |실제 간격 − 목표 주기|. 큰 값을 잘라내거나 합성값으로 바꾸지 않는다
/// (RtMonitor의 화면용 지터와 달리, 성능 비교·수락 판정에 쓰는 측정값이다).
/// 단일 작성자(스캔 루프) / 다중 읽기(HTTP) 전제.
/// </summary>
public sealed class ScanTimingProbe
{
    private readonly object _sync = new();
    private readonly double[] _jitterMs;
    private readonly double[] _stepMs;
    private readonly double[] _periodMs;
    private readonly double _targetMs;
    private long _count;
    private long _overruns;
    private long _lastTickTs;
    private long _windowStartTs;

    public ScanTimingProbe(double targetPeriodMs, int capacity = 120_000)
    {
        _targetMs = targetPeriodMs;
        _jitterMs = new double[capacity];
        _stepMs = new double[capacity];
        _periodMs = new double[capacity];
    }

    /// <summary>스캔 시작 시각과 StepCycle 실행 시간(ms)을 기록한다.</summary>
    public void Record(long tickStartTimestamp, double stepElapsedMs)
    {
        lock (_sync)
        {
            if (_lastTickTs == 0)
            {
                _lastTickTs = tickStartTimestamp;
                _windowStartTs = tickStartTimestamp;
                return;
            }

            var periodMs = (tickStartTimestamp - _lastTickTs) * 1000.0 / Stopwatch.Frequency;
            _lastTickTs = tickStartTimestamp;

            var i = (int)(_count % _jitterMs.Length);
            _periodMs[i] = periodMs;
            _jitterMs[i] = Math.Abs(periodMs - _targetMs);
            _stepMs[i] = stepElapsedMs;
            _count++;
            if (periodMs > _targetMs * 2) _overruns++;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _count = 0;
            _overruns = 0;
            _lastTickTs = 0;
            _windowStartTs = 0;
        }
    }

    public ScanTimingReport GetReport()
    {
        double[] jit, step, period;
        long count, overruns, startTs, lastTs;
        lock (_sync)
        {
            var n = (int)Math.Min(_count, _jitterMs.Length);
            jit = _jitterMs[..n];
            step = _stepMs[..n];
            period = _periodMs[..n];
            count = _count;
            overruns = _overruns;
            startTs = _windowStartTs;
            lastTs = _lastTickTs;
        }

        if (jit.Length == 0)
        {
            return new ScanTimingReport(0, _targetMs, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        Array.Sort(jit);
        Array.Sort(step);
        return new ScanTimingReport(
            count,
            _targetMs,
            Math.Round((lastTs - startTs) / (double)Stopwatch.Frequency, 1),
            Math.Round(period.Average(), 4),
            Math.Round(Percentile(jit, 0.50), 4),
            Math.Round(Percentile(jit, 0.99), 4),
            Math.Round(Percentile(jit, 0.999), 4),
            Math.Round(jit[^1], 4),
            Math.Round(Percentile(step, 0.99), 4),
            Math.Round(step[^1], 4),
            overruns);
    }

    private static double Percentile(double[] sorted, double p)
    {
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}
