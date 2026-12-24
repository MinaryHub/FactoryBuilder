namespace FactoryBuilder.Core.Analytics;

/// <summary>
/// 측정하지 못한 값의 표시. 실장비에 센서가 없으면 그럴듯한 값을 지어내지 않고 이 값을 저장한다.
/// (DB 열이 NOT NULL이고 JSON이 NaN을 실을 수 없어 약속된 숫자를 쓴다. 통계·CSV·화면에서는 빈칸으로 다룬다.)
/// </summary>
public static class MeasuredValue
{
    public const double NotMeasured = -999999;
    public static bool IsMeasured(double value) => value > -999998;

    /// <summary>DB가 만들어 준 CSV에서 '측정 안 됨' 표시를 빈칸으로 바꾼다.</summary>
    public static string BlankOutInCsv(string csv) =>
        System.Text.RegularExpressions.Regex.Replace(csv, @"(?<=^|,)-999999(\.0+)?(?=,|\r|\n|$)", "", System.Text.RegularExpressions.RegexOptions.Multiline);
}

public sealed record SpcRuleViolation(
    string RuleCode,
    int SampleIndex,
    double Value,
    string Description);

public sealed record SpcCapabilityReport(
    string ParameterKey,
    string DisplayName,
    string Unit,
    int SampleCount,
    double Target,
    double Lsl,
    double Usl,
    double Mean,
    double StdDevWithin,
    double StdDevOverall,
    double Ucl,
    double Lcl,
    double Cp,
    double Cpk,
    double Ppk,
    string CapabilityGrade,
    IReadOnlyList<double> SeriesValues,
    IReadOnlyList<SpcRuleViolation> Violations);

public sealed record FdcChannelStatus(
    string ParameterName,
    string Unit,
    double BaselineMean,
    double BaselineSigma,
    double LatestValue,
    double EwmaValue,
    double ZScore,
    string Status);

public sealed record FdcHealthSnapshot(
    double OverallHealthScore,
    string HealthGrade,
    bool TorqueOverloadInjected,
    bool VibrationDriftInjected,
    IReadOnlyList<FdcChannelStatus> Channels,
    bool HasData = true);

/// <summary>
/// Statistical Process Control (SPC Cp / Cpk / Ppk + Western Electric / Nelson Out-of-Control Rules)
/// and Fault Detection &amp; Classification (FDC EWMA + Z-Score + Equipment Health Score) Engine.
/// </summary>
public static class SpcCapabilityCalculator
{
    private const double D2ConstantForIndividualMovingRange = 1.128;

    public static SpcCapabilityReport AnalyzeParameter(
        IReadOnlyList<CycleSpcSample> samples,
        string parameterKey)
    {
        var (title, unit, target, lsl, usl, selector) = GetParameterSpec(parameterKey);
        var values = samples.Select(selector).Where(MeasuredValue.IsMeasured).ToList();
        var n = values.Count;

        if (n < 2)
        {
            var single = n == 1 ? values[0] : target;
            return new SpcCapabilityReport(
                parameterKey, title, unit, n, target, lsl, usl,
                single, 0.001, 0.001, target + (usl - lsl) * 0.25, target - (usl - lsl) * 0.25,
                0.0, 0.0, 0.0, "Insufficient Data (<2)", values, []);
        }

        var mean = values.Average();
        var sumSq = values.Sum(v => (v - mean) * (v - mean));
        var sigmaOverall = Math.Max(1e-6, Math.Sqrt(sumSq / (n - 1)));

        double sumMovingRange = 0;
        for (var i = 1; i < n; i++)
        {
            sumMovingRange += Math.Abs(values[i] - values[i - 1]);
        }
        var avgMr = sumMovingRange / (n - 1);
        var sigmaWithin = Math.Max(1e-6, avgMr / D2ConstantForIndividualMovingRange);

        var cp = (usl - lsl) / (6.0 * sigmaWithin);
        var cpu = (usl - mean) / (3.0 * sigmaWithin);
        var cpl = (mean - lsl) / (3.0 * sigmaWithin);
        var cpk = Math.Min(cpu, cpl);

        var ppu = (usl - mean) / (3.0 * sigmaOverall);
        var ppl = (mean - lsl) / (3.0 * sigmaOverall);
        var ppk = Math.Min(ppu, ppl);

        var ucl = mean + 3.0 * sigmaWithin;
        var lcl = mean - 3.0 * sigmaWithin;

        var grade = cpk switch
        {
            >= 1.67 => "World-Class (6σ / Cpk ≥ 1.67)",
            >= 1.33 => "Capable (양산 적합 / Cpk ≥ 1.33)",
            >= 1.00 => "Marginal (주의 관리 / 1.00 ≤ Cpk < 1.33)",
            _ => "Incapable (공정 부적합 / Cpk < 1.00)"
        };

        var violations = EvaluateNelsonRules(values, mean, sigmaWithin, lsl, usl);

        return new SpcCapabilityReport(
            parameterKey,
            title,
            unit,
            n,
            Math.Round(target, 4),
            Math.Round(lsl, 4),
            Math.Round(usl, 4),
            Math.Round(mean, 5),
            Math.Round(sigmaWithin, 5),
            Math.Round(sigmaOverall, 5),
            Math.Round(ucl, 5),
            Math.Round(lcl, 5),
            Math.Round(cp, 3),
            Math.Round(cpk, 3),
            Math.Round(ppk, 3),
            grade,
            values.Select(v => Math.Round(v, 5)).ToList(),
            violations);
    }

    private static List<SpcRuleViolation> EvaluateNelsonRules(
        IReadOnlyList<double> x,
        double mean,
        double sigma,
        double lsl,
        double usl)
    {
        var list = new List<SpcRuleViolation>();
        var n = x.Count;

        for (var i = 0; i < n; i++)
        {
            if (x[i] > usl || x[i] < lsl)
            {
                list.Add(new("SPEC_OOS", i, Math.Round(x[i], 4), $"규격 한계(USL={usl}/LSL={lsl}) 직접 이탈"));
            }
            else if (Math.Abs(x[i] - mean) > 3.0 * sigma)
            {
                list.Add(new("NELSON_R1_3SIGMA", i, Math.Round(x[i], 4), "Nelson Rule 1: 관리한계(±3σ) 이탈 이상점"));
            }

            // Rule 2: 2 out of 3 consecutive points beyond +/- 2 sigma on same side
            if (i >= 2)
            {
                var hi2 = 0;
                var lo2 = 0;
                for (var k = i - 2; k <= i; k++)
                {
                    if (x[k] > mean + 2.0 * sigma) hi2++;
                    if (x[k] < mean - 2.0 * sigma) lo2++;
                }
                if (hi2 >= 2 || lo2 >= 2)
                {
                    list.Add(new("NELSON_R2_2OF3_2SIGMA", i, Math.Round(x[i], 4), "Nelson Rule 2: 연속 3점 중 2점이 ±2σ 경고역 초과"));
                }
            }

            // Rule 3: 6 consecutive points steadily increasing or decreasing (tool wear / thermal drift)
            if (i >= 5)
            {
                var inc = true;
                var dec = true;
                for (var k = i - 4; k <= i; k++)
                {
                    if (x[k] <= x[k - 1]) inc = false;
                    if (x[k] >= x[k - 1]) dec = false;
                }
                if (inc || dec)
                {
                    list.Add(new("NELSON_R3_6DRIFT", i, Math.Round(x[i], 4), $"Nelson Rule 3: 6연속 단조 {(inc ? "상승" : "하강")} 드리프트 감지"));
                }
            }

            // Rule 4: 9 consecutive points on same side of centerline
            if (i >= 8)
            {
                var above = true;
                var below = true;
                for (var k = i - 8; k <= i; k++)
                {
                    if (x[k] <= mean) above = false;
                    if (x[k] >= mean) below = false;
                }
                if (above || below)
                {
                    list.Add(new("NELSON_R4_9SHIFT", i, Math.Round(x[i], 4), "Nelson Rule 4: 9연속 중심선 편향(평균 이동) 감지"));
                }
            }
        }

        // Deduplicate to recent 12 violations
        return list.TakeLast(12).ToList();
    }

    private static (string Title, string Unit, double Target, double Lsl, double Usl, Func<CycleSpcSample, double> Selector)
        GetParameterSpec(string key) => key switch
        {
            "vision_dx" => ("비전 정렬 오차 ΔX", "mm", 0.000, -0.150, 0.150, s => s.VisionDxMm),
            "vacuum_kpa" => ("헤드 노즐 피크 진공압", "kPa", -82.0, -92.0, -72.0, s => s.PeakVacuumKpa),
            "servo_torque" => ("서보 모터 피크 부하 토크", "%", 28.0, 10.0, 55.0, s => s.ServoTorquePct),
            "vibration_g" => ("본드헤드 진동 가속도 RMS", "g", 0.120, 0.000, 0.350, s => s.VibrationRmsG),
            "cycle_tact" => ("유닛 사이클 택트타임", "ms", 1800.0, 500.0, 3200.0, s => s.CycleTactMs),
            _ => ("비전 정렬 오차 ΔX", "mm", 0.000, -0.150, 0.150, s => s.VisionDxMm)
        };
}

/// <summary>
/// Real-time Fault Detection &amp; Classification (FDC) engine with EWMA (lambda=0.25) smoothing,
/// Z-Score anomaly triggers, synthetic degradation fault injection, and historian persistence.
/// </summary>
public sealed class FdcAnalyticsService
{
    private const double EwmaLambda = 0.25;
    private readonly Lock _sync = new();
    private readonly BangDbHistorianDb _db;
    private int _sampleSeq;

    // EWMA state per monitored physical channel
    private double _ewmaTorque = 28.0;
    private double _ewmaVibration = 0.120;
    private double _ewmaVacuum = -82.0;
    private double _ewmaVisionDx = 0.000;

    private double _lastTorque = 28.0;
    private double _lastVibration = 0.120;
    private double _lastVacuum = -82.0;
    private double _lastVisionDx = 0.000;

    /// <summary>실장비 모드: 모의 토크·진동·진공 값을 만들지 않는다.</summary>
    public bool RealPlantMode { get; set; }

    public bool InjectServoTorqueOverload { get; set; }
    public bool InjectBearingVibrationDrift { get; set; }
    public BangDbHistorianDb Historian => _db;

    public FdcAnalyticsService(string equipmentId, string? storageRoot, bool enableNetworkEndpoints = false)
    {
        _db = new BangDbHistorianDb(storageRoot, enableNetworkEndpoints);
        EnsureBaselineSeedIfEmpty(equipmentId);
    }

    public void EnsureBaselineSeedIfEmpty(string equipmentId)
    {
        // 임의로 만든 기준 샘플을 실제 품질 DB에 넣으면 Cpk·관리한계가 가짜 값으로 계산된다.
        // 데모 화면용으로만 FB_SEED_DEMO_DATA=1 일 때 넣는다 (현장 설비에서는 켜지 말 것).
        if (Environment.GetEnvironmentVariable("FB_SEED_DEMO_DATA") != "1") return;
        var existing = _db.QueryRecentSpcSamples(equipmentId, 5);
        if (existing.Count > 0) return;

        // Seed 24 realistic in-control baseline production cycles so SPC charts & Cpk are immediately informative on boot
        var rng = new Random(202611);
        var baseTime = DateTime.UtcNow.AddMinutes(-12);
        for (var i = 1; i <= 24; i++)
        {
            var dx = NextGaussian(rng, 0.004, 0.018);
            var dy = NextGaussian(rng, -0.002, 0.015);
            var dth = NextGaussian(rng, 0.01, 0.08);
            var vac = NextGaussian(rng, -82.2, 1.35);
            var trq = NextGaussian(rng, 28.2, 1.9);
            var vib = Math.Max(0.03, NextGaussian(rng, 0.118, 0.016));
            var tact = NextGaussian(rng, 1820.0, 38.0);

            RecordCompletedCycle(
                equipmentId,
                "RCP_QFN_STD",
                lotSeq: i,
                cycleTactMs: Math.Round(tact, 1),
                visionDxMm: Math.Round(dx, 4),
                visionDyMm: Math.Round(dy, 4),
                visionDThetaDeg: Math.Round(dth, 3),
                bondZPosMm: 38.0,
                peakVacuumKpa: Math.Round(vac, 2),
                overrideTorquePct: Math.Round(trq, 2),
                overrideVibrationG: Math.Round(vib, 4),
                verdict: "OK",
                timestampOverride: baseTime.AddSeconds(i * 25));
        }
    }

    public (CycleSpcSample Sample, IReadOnlyList<FdcAnomalyRecord> TriggeredAnomalies) RecordCompletedCycle(
        string equipmentId,
        string recipeId,
        int lotSeq,
        double cycleTactMs,
        double visionDxMm,
        double visionDyMm,
        double visionDThetaDeg,
        double bondZPosMm,
        double peakVacuumKpa,
        double? overrideTorquePct = null,
        double? overrideVibrationG = null,
        string verdict = "OK",
        DateTime? timestampOverride = null)
    {
        lock (_sync)
        {
            var seq = ++_sampleSeq;
            var ts = timestampOverride ?? DateTime.UtcNow;

            // Synthesize physical servo torque & head vibration unless overridden
            var jitterA = Math.Sin(seq * 1.71) * 1.4 + Math.Cos(seq * 0.83) * 0.9;
            var jitterB = Math.Sin(seq * 2.13) * 0.012;

            var torquePct = overrideTorquePct ?? (InjectServoTorqueOverload
                ? 64.5 + Math.Min(18.0, (seq % 10) * 1.8) + jitterA
                : 28.0 + jitterA);

            var vibrationG = overrideVibrationG ?? (InjectBearingVibrationDrift
                ? 0.48 + Math.Min(0.32, (seq % 10) * 0.035) + Math.Abs(jitterB)
                : Math.Max(0.04, 0.120 + jitterB));

            _lastTorque = Math.Round(torquePct, 2);
            _lastVibration = Math.Round(vibrationG, 4);
            _lastVacuum = Math.Round(peakVacuumKpa, 2);
            _lastVisionDx = Math.Round(visionDxMm, 4);

            _ewmaTorque = EwmaLambda * _lastTorque + (1.0 - EwmaLambda) * _ewmaTorque;
            _ewmaVibration = EwmaLambda * _lastVibration + (1.0 - EwmaLambda) * _ewmaVibration;
            _ewmaVacuum = EwmaLambda * _lastVacuum + (1.0 - EwmaLambda) * _ewmaVacuum;
            _ewmaVisionDx = EwmaLambda * _lastVisionDx + (1.0 - EwmaLambda) * _ewmaVisionDx;

            var sample = new CycleSpcSample(
                0,
                ts,
                equipmentId,
                recipeId,
                lotSeq,
                Math.Round(Math.Max(50.0, cycleTactMs), 1),
                _lastVisionDx,
                Math.Round(visionDyMm, 4),
                Math.Round(visionDThetaDeg, 3),
                Math.Round(bondZPosMm, 2),
                _lastVacuum,
                _lastTorque,
                _lastVibration,
                verdict);

            var id = _db.InsertCycleSample(sample);
            sample = sample with { Id = id };

            var anomalies = new List<FdcAnomalyRecord>();
            CheckChannelFdc(ts, equipmentId, "ServoTorquePct", _lastTorque, _ewmaTorque, mean: 28.0, sigma: 3.5,
                "볼스크류 마찰 증가 또는 서보 과부하 의심 (윤활/리니어 가이드 점검 권고)", anomalies);
            CheckChannelFdc(ts, equipmentId, "VibrationRmsG", _lastVibration, _ewmaVibration, mean: 0.120, sigma: 0.030,
                "본드헤드 베어링 마모 또는 기구 체결 이완 공진 감지 (예지보전 대상)", anomalies);
            CheckChannelFdc(ts, equipmentId, "PeakVacuumKpa", _lastVacuum, _ewmaVacuum, mean: -82.0, sigma: 2.2,
                "진공 이젝터 압력 저하 또는 노즐 팁 미세 막힘/누설 징후", anomalies);

            return (sample, anomalies);
        }
    }

    /// <summary>실장비 사이클 기록: 실제로 잰 값(택트, 연결된 경우 진공압)만 남기고 나머지는 '측정 안 됨'으로 둔다.</summary>
    public CycleSpcSample RecordMeasuredCycle(string equipmentId, string recipeId, int lotSeq, double cycleTactMs, double? peakVacuumKpa, string verdict)
    {
        const double none = MeasuredValue.NotMeasured;
        var sample = new CycleSpcSample(0, DateTime.UtcNow, equipmentId, recipeId, lotSeq, Math.Round(cycleTactMs, 1),
            none, none, none, none, peakVacuumKpa is { } v ? Math.Round(v, 2) : none, none, none, verdict);
        return sample with { Id = _db.InsertCycleSample(sample) };
    }

    public LotHistorySummary RecordLotCompleted(
        string equipmentId,
        string recipeId,
        int targetQty,
        int completedQty,
        double avgTactMs)
    {
        var recent = _db.QueryRecentSpcSamples(equipmentId, 50);
        var visSpc = SpcCapabilityCalculator.AnalyzeParameter(recent, "vision_dx");
        var health = RealPlantMode ? null : GetHealthSnapshot();
        var uph = avgTactMs > 0 ? Math.Round(3_600_000.0 / avgTactMs, 1) : 0.0;

        var summary = new LotHistorySummary(
            0,
            DateTime.UtcNow,
            equipmentId,
            recipeId,
            targetQty,
            completedQty,
            Math.Round(avgTactMs, 1),
            uph,
            visSpc.SampleCount >= 2 ? visSpc.Cpk : MeasuredValue.NotMeasured,
            health?.OverallHealthScore ?? MeasuredValue.NotMeasured);

        var id = _db.InsertLotSummary(summary);
        return summary with { Id = id };
    }

    public FdcHealthSnapshot GetHealthSnapshot()
    {
        if (RealPlantMode)
        {
            // 토크·진동 센서가 연결되지 않은 실장비에서 '정상 100%'라고 보여 주면 고장을 숨기게 된다
            FdcChannelStatus NoData(string name, string unit) => new(name, unit, 0, 0, MeasuredValue.NotMeasured, MeasuredValue.NotMeasured, 0, "NO_DATA");
            return new FdcHealthSnapshot(0, "NO DATA (측정 센서 없음)", false, false,
                [NoData("ServoTorquePct", "%"), NoData("VibrationRmsG", "g"), NoData("PeakVacuumKpa", "kPa"), NoData("VisionOffsetDx", "mm")], HasData: false);
        }
        lock (_sync)
        {
            var zTrq = (_lastTorque - 28.0) / 3.5;
            var zVib = (_lastVibration - 0.120) / 0.030;
            var zVac = (_lastVacuum - (-82.0)) / 2.2;
            var zVis = (_lastVisionDx - 0.0) / 0.025;

            var channels = new List<FdcChannelStatus>
            {
                BuildChannel("ServoTorquePct", "%", 28.0, 3.5, _lastTorque, _ewmaTorque, zTrq),
                BuildChannel("VibrationRmsG", "g", 0.120, 0.030, _lastVibration, _ewmaVibration, zVib),
                BuildChannel("PeakVacuumKpa", "kPa", -82.0, 2.2, _lastVacuum, _ewmaVacuum, zVac),
                BuildChannel("VisionOffsetDx", "mm", 0.000, 0.025, _lastVisionDx, _ewmaVisionDx, zVis)
            };

            // Mahalanobis-inspired RMS Z-penalty -> 0..100% Equipment Health Score
            var rmsZ = Math.Sqrt((zTrq * zTrq + zVib * zVib + zVac * zVac + zVis * zVis) / 4.0);
            var rawScore = 100.0 - Math.Max(0.0, rmsZ - 0.6) * 14.5;
            var healthScore = Math.Round(Math.Clamp(rawScore, 5.0, 100.0), 1);

            var grade = healthScore switch
            {
                >= 90.0 => "OPTIMAL (정상 양호)",
                >= 70.0 => "WARNING (드리프트 주의)",
                _ => "CRITICAL (예지보전 정비 요망)"
            };

            return new FdcHealthSnapshot(
                healthScore,
                grade,
                InjectServoTorqueOverload,
                InjectBearingVibrationDrift,
                channels);
        }
    }

    private static FdcChannelStatus BuildChannel(
        string name, string unit, double mean, double sigma, double latest, double ewma, double z)
    {
        var az = Math.Abs(z);
        var st = az >= 4.0 ? "CRITICAL" : (az >= 2.5 ? "WARNING" : "NORMAL");
        return new FdcChannelStatus(
            name, unit, mean, sigma,
            Math.Round(latest, 4),
            Math.Round(ewma, 4),
            Math.Round(z, 2),
            st);
    }

    private void CheckChannelFdc(
        DateTime ts,
        string equipmentId,
        string paramName,
        double val,
        double ewma,
        double mean,
        double sigma,
        string diagnosis,
        List<FdcAnomalyRecord> sink)
    {
        var z = (val - mean) / sigma;
        var ewmaZ = (ewma - mean) / sigma;
        if (Math.Abs(z) < 3.0 && Math.Abs(ewmaZ) < 2.2) return;

        var severity = Math.Abs(z) >= 4.5 ? "Critical" : "Warning";
        var rule = Math.Abs(z) >= 3.0 ? $"FDC_ZSCORE(|Z|={Math.Abs(z):F1}>3.0)" : $"FDC_EWMA_DRIFT(|Z_ewma|={Math.Abs(ewmaZ):F1})";

        var rec = new FdcAnomalyRecord(
            0, ts, equipmentId, paramName,
            Math.Round(val, 4), mean, Math.Round(z, 2), Math.Round(ewma, 4),
            severity, rule, diagnosis);
        var id = _db.InsertFdcAnomaly(rec);
        sink.Add(rec with { Id = id });
    }

    private static double NextGaussian(Random rng, double mean, double stdDev)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = 1.0 - rng.NextDouble();
        var randStdNormal = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
        return mean + stdDev * randStdNormal;
    }
}
