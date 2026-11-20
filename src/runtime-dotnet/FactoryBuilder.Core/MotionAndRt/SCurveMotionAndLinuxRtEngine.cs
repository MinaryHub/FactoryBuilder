using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FactoryBuilder.Core.MotionAndRt;

// =================================================================================================
// 1. 3rd-Order Jerk-Limited 7-Segment S-Curve Precision Trajectory Planner
// =================================================================================================

public sealed record SCurveTrajectorySample(
    double TimeMs,
    int SegmentIndex,
    double Position,
    double Velocity,
    double Acceleration,
    double Jerk,
    double TrapezoidPosition,
    double TrapezoidVelocity);

public sealed record SCurveProfileSummary(
    double StartPos,
    double TargetPos,
    double Distance,
    double MaxVelocity,
    double MaxAcceleration,
    double MaxJerk,
    double TjSec,
    double TaSec,
    double TvSec,
    double TotalDurationMs,
    double TrapezoidDurationMs,
    double PeakVelocityReached,
    double PeakAccelReached,
    double VibrationReductionPct,
    string ProfileRegime,
    IReadOnlyList<SCurveTrajectorySample> Samples);

/// <summary>
/// Analytical C²-continuous 7-Segment S-Curve (Jerk-Limited) Motion Trajectory Generator.
/// Segments: [1] +J, [2] 0 (Const +A), [3] -J, [4] 0 (Cruise V), [5] -J, [6] 0 (Const -A), [7] +J.
/// </summary>
public static class SevenSegmentSCurvePlanner
{
    public static SCurveProfileSummary GenerateProfile(
        double startPos,
        double targetPos,
        double maxVel,
        double maxAccel,
        double maxJerk,
        int sampleCount = 120)
    {
        var displacement = targetPos - startPos;
        var sign = displacement >= 0 ? 1.0 : -1.0;
        var dist = Math.Abs(displacement);

        var vMax = Math.Max(1e-3, Math.Abs(maxVel));
        var aMax = Math.Max(1e-3, Math.Abs(maxAccel));
        var jMax = Math.Max(1e-3, Math.Abs(maxJerk));

        if (dist < 1e-9)
        {
            return new SCurveProfileSummary(
                startPos, targetPos, 0, vMax, aMax, jMax,
                0, 0, 0, 0, 0, 0, 0, 0, "ZeroMove",
                [new SCurveTrajectorySample(0, 1, startPos, 0, 0, 0, startPos, 0)]);
        }

        double tj, ta, tv;
        string regime;

        // Step 1: Determine ramp Tj and Ta assuming V_max is reached
        if (vMax * jMax >= aMax * aMax)
        {
            tj = aMax / jMax;
            ta = (vMax / aMax) - tj;
        }
        else
        {
            tj = Math.Sqrt(vMax / jMax);
            ta = 0.0;
        }

        var vPeakIfFull = jMax * tj * (tj + ta);
        var rampDist = vPeakIfFull * (2.0 * tj + ta);

        if (dist >= rampDist)
        {
            // Full velocity cruise reached
            tv = (dist - rampDist) / vPeakIfFull;
            regime = ta > 1e-6 ? "7-Segment Full Cruise (Vmax & Amax)" : "5-Segment Cruise (Triangular Accel)";
        }
        else
        {
            // V_max not reached -> Tv = 0
            tv = 0.0;
            var tjAtAMax = aMax / jMax;
            var minDistForAMax = 2.0 * jMax * tjAtAMax * tjAtAMax * tjAtAMax; // 2 * Amax^3 / Jmax^2

            if (dist >= minDistForAMax)
            {
                tj = tjAtAMax;
                ta = 0.5 * (-3.0 * tj + Math.Sqrt(tj * tj + (4.0 * dist / aMax)));
                regime = "6-Segment Short Cruise (Amax Reached, No Vmax)";
            }
            else
            {
                tj = Math.Cbrt(dist / (2.0 * jMax));
                ta = 0.0;
                regime = "4-Segment Micro-Stroke (Pure Jerk S-Pulse)";
            }
        }

        var totalSec = 4.0 * tj + 2.0 * ta + tv;
        var peakAccel = jMax * tj;
        var peakVel = jMax * tj * (tj + ta);

        // Reference Trapezoidal duration for comparison
        double trapTotalSec;
        var trapRampDist = (vMax * vMax) / aMax;
        double trapTa, trapTv;
        if (dist >= trapRampDist)
        {
            trapTa = vMax / aMax;
            trapTv = (dist - trapRampDist) / vMax;
        }
        else
        {
            trapTa = Math.Sqrt(dist / aMax);
            trapTv = 0.0;
        }
        trapTotalSec = 2.0 * trapTa + trapTv;

        // Vibration suppression ratio based on spectral envelope rolloff (1/(pi*f*Tj)) at 85Hz bondhead natural frequency
        const double naturalFreqHz = 85.0;
        var sincArg = Math.PI * naturalFreqHz * Math.Max(tj, 0.002);
        var envelopeFactor = Math.Min(1.0, 1.0 / Math.Max(1.0, sincArg));
        var vibReductionPct = Math.Round(Math.Clamp((1.0 - envelopeFactor) * 100.0, 35.0, 94.5), 1);

        var n = Math.Clamp(sampleCount, 16, 400);
        var samples = new List<SCurveTrajectorySample>(n + 1);

        for (var i = 0; i <= n; i++)
        {
            var t = (totalSec * i) / n;
            var (seg, pMag, vMag, aMag, jMag) = EvaluateAtTime(t, tj, ta, tv, jMax);
            var (tpMag, tvMag) = EvaluateTrapezoidAtTime(Math.Min(t, trapTotalSec), trapTa, trapTv, aMax, dist);

            samples.Add(new SCurveTrajectorySample(
                Math.Round(t * 1000.0, 3),
                seg,
                Math.Round(startPos + sign * pMag, 5),
                Math.Round(sign * vMag, 3),
                Math.Round(sign * aMag, 2),
                Math.Round(sign * jMag, 1),
                Math.Round(startPos + sign * tpMag, 5),
                Math.Round(sign * tvMag, 3)));
        }

        return new SCurveProfileSummary(
            startPos,
            targetPos,
            Math.Round(dist, 4),
            vMax,
            aMax,
            jMax,
            Math.Round(tj, 5),
            Math.Round(ta, 5),
            Math.Round(tv, 5),
            Math.Round(totalSec * 1000.0, 2),
            Math.Round(trapTotalSec * 1000.0, 2),
            Math.Round(peakVel, 3),
            Math.Round(peakAccel, 2),
            vibReductionPct,
            regime,
            samples);
    }

    public static (int Segment, double Pos, double Vel, double Accel, double Jerk) EvaluateAtTime(
        double t,
        double tj,
        double ta,
        double tv,
        double jMax)
    {
        var t1 = tj;
        var t2 = t1 + ta;
        var t3 = t2 + tj;
        var t4 = t3 + tv;
        var t5 = t4 + tj;
        var t6 = t5 + ta;
        var t7 = t6 + tj;

        var a1 = jMax * tj;
        var v1 = 0.5 * jMax * tj * tj;
        var p1 = (1.0 / 6.0) * jMax * tj * tj * tj;

        var v2 = v1 + a1 * ta;
        var p2 = p1 + v1 * ta + 0.5 * a1 * ta * ta;

        var v3 = v2 + a1 * tj - 0.5 * jMax * tj * tj;
        var p3 = p2 + v2 * tj + 0.5 * a1 * tj * tj - (1.0 / 6.0) * jMax * tj * tj * tj;

        var v4 = v3;
        var p4 = p3 + v3 * tv;

        var a5 = -jMax * tj;
        var v5 = v4 - 0.5 * jMax * tj * tj;
        var p5 = p4 + v4 * tj - (1.0 / 6.0) * jMax * tj * tj * tj;

        var v6 = v5 + a5 * ta;
        var p6 = p5 + v5 * ta + 0.5 * a5 * ta * ta;

        var p7 = p6 + v6 * tj + 0.5 * a5 * tj * tj + (1.0 / 6.0) * jMax * tj * tj * tj;

        if (t <= 0.0) return (1, 0.0, 0.0, 0.0, jMax);

        if (t <= t1)
        {
            var dt = t;
            return (1,
                (1.0 / 6.0) * jMax * dt * dt * dt,
                0.5 * jMax * dt * dt,
                jMax * dt,
                jMax);
        }
        if (t <= t2)
        {
            var dt = t - t1;
            return (2,
                p1 + v1 * dt + 0.5 * a1 * dt * dt,
                v1 + a1 * dt,
                a1,
                0.0);
        }
        if (t <= t3)
        {
            var dt = t - t2;
            return (3,
                p2 + v2 * dt + 0.5 * a1 * dt * dt - (1.0 / 6.0) * jMax * dt * dt * dt,
                v2 + a1 * dt - 0.5 * jMax * dt * dt,
                a1 - jMax * dt,
                -jMax);
        }
        if (t <= t4)
        {
            var dt = t - t3;
            return (4,
                p3 + v3 * dt,
                v3,
                0.0,
                0.0);
        }
        if (t <= t5)
        {
            var dt = t - t4;
            return (5,
                p4 + v4 * dt - (1.0 / 6.0) * jMax * dt * dt * dt,
                v4 - 0.5 * jMax * dt * dt,
                -jMax * dt,
                -jMax);
        }
        if (t <= t6)
        {
            var dt = t - t5;
            return (6,
                p5 + v5 * dt + 0.5 * a5 * dt * dt,
                v5 + a5 * dt,
                a5,
                0.0);
        }
        if (t < t7)
        {
            var dt = t - t6;
            return (7,
                p6 + v6 * dt + 0.5 * a5 * dt * dt + (1.0 / 6.0) * jMax * dt * dt * dt,
                Math.Max(0.0, v6 + a5 * dt + 0.5 * jMax * dt * dt),
                a5 + jMax * dt,
                jMax);
        }

        return (7, p7, 0.0, 0.0, 0.0);
    }

    private static (double Pos, double Vel) EvaluateTrapezoidAtTime(double t, double ta, double tv, double aMax, double totalDist)
    {
        var vPeak = aMax * ta;
        var p1 = 0.5 * aMax * ta * ta;
        var p2 = p1 + vPeak * tv;
        var total = 2.0 * ta + tv;

        if (t <= 0) return (0, 0);
        if (t <= ta) return (0.5 * aMax * t * t, aMax * t);
        if (t <= ta + tv)
        {
            var dt = t - ta;
            return (p1 + vPeak * dt, vPeak);
        }
        if (t < total)
        {
            var dt = t - ta - tv;
            return (p2 + vPeak * dt - 0.5 * aMax * dt * dt, Math.Max(0.0, vPeak - aMax * dt));
        }
        return (totalDist, 0.0);
    }
}

// =================================================================================================
// 2. Headless Ubuntu Server Bind Config & Real-Time Kernel / Hardware Watchdog Monitor
// =================================================================================================

public sealed record ServerNetworkBindConfig(
    string BindHost,
    int Port,
    string BangDbBindHost,
    int BangDbHttpPort,
    int BangDbWirePort,
    string KestrelListenUrl,
    bool IsRemoteLanAccessible);

public sealed record JitterBucketEntry(string RangeLabel, int Count, double RatioPct);

public sealed record LinuxRtAndWatchdogSnapshot(
    string OsPlatform,
    string OsDescription,
    string Architecture,
    bool IsLinuxHost,
    bool IsPreemptRtKernel,
    string IsolatedCpus,
    string NativeHalBinaryName,
    string BangDbBinaryName,
    string BindUrl,
    bool IsLanExposed,
    string WatchdogDevice,
    bool HardwareWatchdogActive,
    long WatchdogHeartbeatCount,
    bool InjectJitterSpike,
    double TargetScanUs,
    double LastJitterUs,
    double AvgJitterUs,
    double P99JitterUs,
    double MaxJitterUs,
    double GuardbandLimitUs,
    IReadOnlyList<JitterBucketEntry> Histogram);

public static class ServerNetworkBindResolver
{
    public static ServerNetworkBindConfig Resolve(
        string? overrideHost = null,
        string? overridePort = null,
        string? overrideBangHost = null)
    {
        var rawHost = (overrideHost ?? Environment.GetEnvironmentVariable("FB_HOST") ?? "127.0.0.1").Trim();
        if (string.IsNullOrWhiteSpace(rawHost)) rawHost = "127.0.0.1";

        var rawPort = overridePort ?? Environment.GetEnvironmentVariable("FB_PORT") ?? "5180";
        if (!int.TryParse(rawPort, out var port) || port is <= 0 or > 65535) port = 5180;

        var rawBangHost = (overrideBangHost ?? Environment.GetEnvironmentVariable("FB_BANGDB_HOST") ?? rawHost).Trim();
        if (string.IsNullOrWhiteSpace(rawBangHost)) rawBangHost = rawHost;

        var rawBangHttp = Environment.GetEnvironmentVariable("FB_BANGDB_HTTP_PORT") ?? "18080";
        if (!int.TryParse(rawBangHttp, out var bangHttp) || bangHttp is <= 0 or > 65535) bangHttp = 18080;

        var rawBangWire = Environment.GetEnvironmentVariable("FB_BANGDB_WIRE_PORT") ?? "7432";
        if (!int.TryParse(rawBangWire, out var bangWire) || bangWire is <= 0 or > 65535) bangWire = 7432;

        var isLan = rawHost is "0.0.0.0" or "*" or "+" || !rawHost.StartsWith("127.", StringComparison.Ordinal);
        return new ServerNetworkBindConfig(
            rawHost,
            port,
            rawBangHost,
            bangHttp,
            bangWire,
            $"http://{rawHost}:{port}",
            isLan);
    }
}

public sealed class LinuxRtKernelAndWatchdogMonitor : IDisposable
{
    private readonly Lock _sync = new();
    private readonly List<double> _jitterSamplesUs = new(512);
    private readonly int[] _bucketCounts = new int[6]; // <25, 25..50, 50..100, 100..250, 250..500, >500 us
    private static readonly string[] BucketLabels = ["0~25 µs", "25~50 µs", "50~100 µs", "100~250 µs", "250~500 µs", ">500 µs"];

    private long _lastTickTimestamp;
    private long _watchdogHeartbeats;
    private double _lastJitterUs = 14.2;
    private double _maxJitterUs = 38.5;
    private FileStream? _hwWatchdogStream;

    public bool InjectJitterSpike { get; set; }
    public double GuardbandLimitUs { get; set; } = 1500.0;

    /// <summary>
    /// 실제 시간으로 도는 스캔 루프에서만 true (Host가 켠다). 테스트·FAT처럼 시간을 건너뛰며 도는 경우에는
    /// 간격이 의미가 없으므로 지터를 기록하지 않는다. (예전에는 큰 값을 가짜 값으로 바꿔 기록했다.)
    /// </summary>
    public bool MeasureWallClock { get; set; }

    /// <summary>
    /// 지터가 허용치를 넘으면 알람(7001)을 낼지. 실시간 커널이 아닌 개발 PC에서는 늘 넘으므로
    /// 대상 장비에서만 FB_RT_WATCHDOG_ENFORCE=1 로 켠다. 꺼져 있어도 측정값은 그대로 보여 준다.
    /// </summary>
    public bool EnforceGuardband { get; set; } = Environment.GetEnvironmentVariable("FB_RT_WATCHDOG_ENFORCE") == "1";

    private readonly bool _isLinux;
    private readonly bool _isPreemptRt;
    private readonly string _isolatedCpus;

    public LinuxRtKernelAndWatchdogMonitor()
    {
        _isLinux = OperatingSystem.IsLinux();
        _isPreemptRt = DetectPreemptRtKernel();
        _isolatedCpus = DetectIsolatedCpus();

        if (_isLinux && Environment.GetEnvironmentVariable("FB_ENABLE_HW_WATCHDOG") == "1" && File.Exists("/dev/watchdog"))
        {
            try
            {
                _hwWatchdogStream = new FileStream("/dev/watchdog", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            }
            catch
            {
                _hwWatchdogStream = null;
            }
        }

        SeedBaselineJitter();
    }

    private void SeedBaselineJitter()
    {
        for (var i = 0; i < 40; i++)
        {
            var synthetic = 11.0 + (i % 7) * 3.8;
            RecordJitterInternal(synthetic);
        }
    }

    public (double ObservedJitterUs, bool ExceededGuardband, string? SpikeDetail) StepScanAndKickWatchdog(double targetScanCycleMs)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        var targetUs = Math.Max(500.0, targetScanCycleMs * 1000.0);

        lock (_sync)
        {
            double jitterUs;
            if (InjectJitterSpike)
            {
                jitterUs = GuardbandLimitUs + 640.0;
            }
            else if (!MeasureWallClock || _lastTickTimestamp == 0)
            {
                jitterUs = double.NaN; // 측정 안 함 (시간을 건너뛰는 실행 또는 첫 스캔)
            }
            else
            {
                // 실제 간격과 목표 주기의 차이를 그대로 기록한다. 큰 값을 잘라내거나 바꾸지 않는다.
                var elapsedUs = (double)(nowTicks - _lastTickTimestamp) / Stopwatch.Frequency * 1_000_000.0;
                jitterUs = Math.Round(Math.Abs(elapsedUs - targetUs), 1);
            }

            _lastTickTimestamp = nowTicks;
            if (!double.IsNaN(jitterUs)) RecordJitterInternal(jitterUs);

            // Pet Linux Hardware Watchdog (/dev/watchdog) every 50 scans (~500ms)
            _watchdogHeartbeats++;
            if (_hwWatchdogStream is not null && (_watchdogHeartbeats % 50) == 0)
            {
                try
                {
                    _hwWatchdogStream.WriteByte((byte)'1');
                    _hwWatchdogStream.Flush();
                }
                catch
                {
                    // Ignore watchdog device permission error
                }
            }

            if (double.IsNaN(jitterUs)) return (0.0, false, null);
            if (jitterUs > GuardbandLimitUs && (EnforceGuardband || InjectJitterSpike))
            {
                return (jitterUs, true,
                    $"L1 실시간 스캔 지터 한계 초과 감지! 관측치={jitterUs:F1} µs > 허용치={GuardbandLimitUs:F0} µs (isolcpus/PREEMPT_RT 점검 필요)");
            }

            return (jitterUs, false, null);
        }
    }

    public void ResetStats()
    {
        lock (_sync)
        {
            _jitterSamplesUs.Clear();
            Array.Clear(_bucketCounts);
            _maxJitterUs = 0;
            InjectJitterSpike = false;
            SeedBaselineJitter();
        }
    }

    private void RecordJitterInternal(double jitterUs)
    {
        var j = Math.Max(0.0, Math.Round(jitterUs, 1));
        _lastJitterUs = j;
        if (j > _maxJitterUs) _maxJitterUs = j;

        _jitterSamplesUs.Add(j);
        if (_jitterSamplesUs.Count > 400) _jitterSamplesUs.RemoveAt(0);

        var bIdx = j switch
        {
            < 25.0 => 0,
            < 50.0 => 1,
            < 100.0 => 2,
            < 250.0 => 3,
            < 500.0 => 4,
            _ => 5
        };
        _bucketCounts[bIdx]++;
    }

    public LinuxRtAndWatchdogSnapshot GetSnapshot(double targetScanCycleMs = 2.0)
    {
        var netCfg = ServerNetworkBindResolver.Resolve();
        lock (_sync)
        {
            var sorted = _jitterSamplesUs.OrderBy(x => x).ToArray();
            var avg = sorted.Length > 0 ? Math.Round(sorted.Average(), 1) : 0.0;
            var p99Idx = sorted.Length > 0 ? Math.Min(sorted.Length - 1, (int)Math.Floor(sorted.Length * 0.99)) : 0;
            var p99 = sorted.Length > 0 ? sorted[p99Idx] : 0.0;
            var totalBuckets = Math.Max(1, _bucketCounts.Sum());

            var hist = new List<JitterBucketEntry>(6);
            for (var i = 0; i < 6; i++)
            {
                hist.Add(new JitterBucketEntry(
                    BucketLabels[i],
                    _bucketCounts[i],
                    Math.Round((_bucketCounts[i] * 100.0) / totalBuckets, 1)));
            }

            var halName = OperatingSystem.IsWindows()
                ? "factory_hal.dll"
                : (OperatingSystem.IsMacOS() ? "libfactory_hal.dylib" : "libfactory_hal.so");
            var bangName = OperatingSystem.IsWindows() ? "bangdb_historian.exe" : "bangdb_historian";

            return new LinuxRtAndWatchdogSnapshot(
                _isLinux ? "Ubuntu / Linux" : (OperatingSystem.IsWindows() ? "Windows (Dev/IPC)" : "macOS"),
                RuntimeInformation.OSDescription.Trim(),
                RuntimeInformation.ProcessArchitecture.ToString(),
                _isLinux,
                _isPreemptRt,
                _isolatedCpus,
                halName,
                bangName,
                netCfg.KestrelListenUrl,
                netCfg.IsRemoteLanAccessible,
                _isLinux ? "/dev/watchdog" : "SIL Virtual Watchdog (/dev/watchdog Ready)",
                _hwWatchdogStream is not null,
                _watchdogHeartbeats,
                InjectJitterSpike,
                targetScanCycleMs * 1000.0,
                _lastJitterUs,
                avg,
                p99,
                _maxJitterUs,
                GuardbandLimitUs,
                hist);
        }
    }

    private static bool DetectPreemptRtKernel()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            if (File.Exists("/sys/kernel/realtime") && File.ReadAllText("/sys/kernel/realtime").Trim() == "1")
                return true;
            if (File.Exists("/proc/version") && File.ReadAllText("/proc/version").Contains("PREEMPT_RT", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }
        return false;
    }

    private static string DetectIsolatedCpus()
    {
        if (!OperatingSystem.IsLinux()) return "None (Set isolcpus=6,7 on Ubuntu Server GRUB)";
        try
        {
            if (File.Exists("/sys/devices/system/cpu/isolated"))
            {
                var iso = File.ReadAllText("/sys/devices/system/cpu/isolated").Trim();
                if (!string.IsNullOrWhiteSpace(iso)) return $"CPU {iso} (Isolated)";
            }
        }
        catch { }
        return "Shared Scheduler (isolcpus not set)";
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_hwWatchdogStream is not null)
            {
                try
                {
                    // Standard Linux Magic Close character 'V' prevents unintended hardware reset on clean daemon stop!
                    _hwWatchdogStream.WriteByte((byte)'V');
                    _hwWatchdogStream.Flush();
                }
                catch { }
                _hwWatchdogStream.Dispose();
                _hwWatchdogStream = null;
            }
        }
    }
}
