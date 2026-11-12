using System.Text;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.PackMl;

namespace FactoryBuilder.Core.Production;

public sealed record SubstrateDieCell(
    int Row,
    int Col,
    int SeqOrder,
    bool IsEdgeExcluded,
    int BinState,
    string BinCode,
    double OffsetDxMm,
    double OffsetDyMm,
    double TactMs,
    string Note);

public sealed record SubstrateMapSnapshot(
    string SubstrateId,
    string SubstrateKind,
    int Rows,
    int Cols,
    int TotalActiveDies,
    int ProcessedCount,
    int GoodCount,
    int NgCount,
    int SkippedCount,
    double YieldPct,
    int ActiveCursorRow,
    int ActiveCursorCol,
    IReadOnlyList<SubstrateDieCell> Cells);

/// <summary>
/// SEMI E142 2D Wafer / Cell Carrier Tray Substrate Map Engine.
/// Supports circular 300mm wafer die grids (Semiconductor) and prismatic cell carrier trays (SecondaryBattery)
/// with serpentine boustrophedon progression, operator die-skip masking, and SEMI E142 XML export.
/// </summary>
public sealed class SubstrateMapManager
{
    private readonly Lock _sync = new();
    private SubstrateDieCell[,] _grid = new SubstrateDieCell[1, 1];
    private readonly List<(int Row, int Col, int Seq)> _scanOrder = [];
    private int _rows;
    private int _cols;
    private int _substrateIndex = 1;
    private string _substrateId = "WAFER-01";
    private string _substrateKind = "Wafer300mm";
    private string _domain = "Semiconductor";

    public SubstrateMapManager(string equipmentId, string domain)
    {
        ResetMap(equipmentId, domain);
    }

    public void ResetMap(string equipmentId, string domain, string? customSubstrateId = null)
    {
        lock (_sync)
        {
            _domain = string.IsNullOrWhiteSpace(domain) ? "Semiconductor" : domain;
            var isBattery = _domain.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
                            equipmentId.Contains("BAT", StringComparison.OrdinalIgnoreCase);

            if (isBattery)
            {
                _rows = 6;
                _cols = 8;
                _substrateKind = "PrismaticCellTray";
                _substrateId = customSubstrateId ?? $"TRAY-{_substrateIndex:D2}";
            }
            else
            {
                _rows = 11;
                _cols = 11;
                _substrateKind = "Wafer300mm";
                _substrateId = customSubstrateId ?? $"WAFER-{_substrateIndex:D2}";
            }

            _grid = new SubstrateDieCell[_rows, _cols];
            _scanOrder.Clear();

            var centerR = (_rows - 1) / 2.0;
            var centerC = (_cols - 1) / 2.0;
            var radiusSq = 5.28 * 5.28;
            var seq = 0;

            for (var r = 0; r < _rows; r++)
            {
                // Serpentine (boustrophedon) wafer stage scan order minimizes X-gantry index time
                var leftToRight = (r % 2) == 0;
                for (var step = 0; step < _cols; step++)
                {
                    var c = leftToRight ? step : (_cols - 1 - step);
                    var edgeExcluded = false;
                    if (!isBattery)
                    {
                        var dr = r - centerR;
                        var dc = c - centerC;
                        edgeExcluded = (dr * dr + dc * dc) > radiusSq;
                    }

                    if (edgeExcluded)
                    {
                        _grid[r, c] = new SubstrateDieCell(r, c, 0, true, 0, "EDGE", 0, 0, 0, "Wafer Edge Exclusion");
                    }
                    else
                    {
                        seq++;
                        _scanOrder.Add((r, c, seq));
                        _grid[r, c] = new SubstrateDieCell(r, c, seq, false, 1, "READY", 0, 0, 0, "Unprocessed");
                    }
                }
            }

            PromoteFirstReadyToActive();
        }
    }

    public SubstrateDieCell RecordDieCompleted(bool passed, double dxMm, double dyMm, double tactMs, string? reason = null)
    {
        lock (_sync)
        {
            // If entire substrate is already processed, advance automatically to next wafer/tray
            if (!HasAnyReadyOrActive())
            {
                _substrateIndex++;
                ResetMap(_substrateId, _domain);
            }

            var target = FindCurrentActiveOrFirstReady();
            if (target is null)
            {
                return new SubstrateDieCell(0, 0, 0, false, 0, "SKIP", 0, 0, 0, "No active dies");
            }

            var (r, c) = target.Value;
            var prev = _grid[r, c];
            var updated = prev with
            {
                BinState = passed ? 3 : 4,
                BinCode = passed ? "BIN1" : "BIN9",
                OffsetDxMm = Math.Round(dxMm, 4),
                OffsetDyMm = Math.Round(dyMm, 4),
                TactMs = Math.Round(tactMs, 1),
                Note = reason ?? (passed ? "Good Bonded (Vision OK)" : "Reject NG (Bin 9)")
            };
            _grid[r, c] = updated;

            PromoteFirstReadyToActive();
            return updated;
        }
    }

    public bool ToggleDieSkip(int row, int col)
    {
        lock (_sync)
        {
            if (row < 0 || row >= _rows || col < 0 || col >= _cols) return false;
            var cell = _grid[row, col];
            if (cell.IsEdgeExcluded) return false;

            if (cell.BinState == 0)
            {
                _grid[row, col] = cell with { BinState = 1, BinCode = "READY", Note = "Unprocessed" };
                ReorderActiveDie();
                return true;
            }

            if (cell.BinState is 1 or 2)
            {
                _grid[row, col] = cell with { BinState = 0, BinCode = "SKIP", Note = "Operator Skip Mask" };
                ReorderActiveDie();
                return true;
            }

            return false;
        }
    }

    public SubstrateMapSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var list = new List<SubstrateDieCell>(_rows * _cols);
            var activeDies = 0;
            var processed = 0;
            var good = 0;
            var ng = 0;
            var skipped = 0;
            var curR = -1;
            var curC = -1;

            for (var r = 0; r < _rows; r++)
            {
                for (var c = 0; c < _cols; c++)
                {
                    var cell = _grid[r, c];
                    list.Add(cell);
                    if (cell.IsEdgeExcluded) continue;

                    activeDies++;
                    switch (cell.BinState)
                    {
                        case 0:
                            skipped++;
                            break;
                        case 2:
                            curR = r;
                            curC = c;
                            break;
                        case 3:
                            processed++;
                            good++;
                            break;
                        case 4:
                            processed++;
                            ng++;
                            break;
                    }
                }
            }

            var yieldPct = processed > 0 ? Math.Round(good * 100.0 / processed, 2) : 100.0;
            return new SubstrateMapSnapshot(
                _substrateId,
                _substrateKind,
                _rows,
                _cols,
                activeDies,
                processed,
                good,
                ng,
                skipped,
                yieldPct,
                curR,
                curC,
                list);
        }
    }

    public string ExportSemiE142Xml(string equipmentId, string recipeId)
    {
        var snap = GetSnapshot();
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<MapData xmlns=\"urn:semi-org:xsd.E142-1.V1005.SubstrateMap\">");
        sb.AppendLine("  <Layouts>");
        sb.AppendLine($"    <Layout LayoutId=\"{snap.SubstrateKind}\" TopLevel=\"true\">");
        sb.AppendLine($"      <Dimension X=\"{snap.Cols}\" Y=\"{snap.Rows}\" />");
        sb.AppendLine("    </Layout>");
        sb.AppendLine("  </Layouts>");
        sb.AppendLine("  <Substrates>");
        sb.AppendLine($"    <Substrate SubstrateType=\"{snap.SubstrateKind}\" SubstrateId=\"{snap.SubstrateId}\"/>");
        sb.AppendLine("  </Substrates>");
        sb.AppendLine("  <SubstrateMaps>");
        sb.AppendLine($"    <SubstrateMap SubstrateType=\"{snap.SubstrateKind}\" SubstrateId=\"{snap.SubstrateId}\" LayoutSpecifier=\"{snap.SubstrateKind}\" EquipmentId=\"{equipmentId}\" RecipeId=\"{recipeId}\">");
        sb.AppendLine("      <Overlay MapName=\"ProcessBinMap\" MapVersion=\"1.4\">");
        sb.AppendLine("        <BinCodeMap BinType=\"Ascii\" NullBin=\".\">");
        sb.AppendLine("          <BinDefinitions>");
        sb.AppendLine("            <BinDefinition BinCode=\"1\" BinCount=\"" + snap.GoodCount + "\" BinQuality=\"Pass\" BinDescription=\"Good Bonded Die (Bin 1)\" />");
        sb.AppendLine("            <BinDefinition BinCode=\"9\" BinCount=\"" + snap.NgCount + "\" BinQuality=\"Fail\" BinDescription=\"Vision/Process Reject (Bin 9)\" />");
        sb.AppendLine("            <BinDefinition BinCode=\"S\" BinCount=\"" + snap.SkippedCount + "\" BinQuality=\"Null\" BinDescription=\"Operator Skip Die\" />");
        sb.AppendLine("            <BinDefinition BinCode=\"R\" BinQuality=\"Unested\" BinDescription=\"Ready / InProgress\" />");
        sb.AppendLine("          </BinDefinitions>");

        for (var r = 0; r < snap.Rows; r++)
        {
            var rowChars = new char[snap.Cols];
            for (var c = 0; c < snap.Cols; c++)
            {
                var cell = snap.Cells[r * snap.Cols + c];
                rowChars[c] = cell.IsEdgeExcluded ? '.' : cell.BinState switch
                {
                    0 => 'S',
                    3 => '1',
                    4 => '9',
                    _ => 'R'
                };
            }
            sb.AppendLine($"          <BinCode>{new string(rowChars)}</BinCode>");
        }

        sb.AppendLine("        </BinCodeMap>");
        sb.AppendLine("      </Overlay>");
        sb.AppendLine("    </SubstrateMap>");
        sb.AppendLine("  </SubstrateMaps>");
        sb.AppendLine("</MapData>");
        return sb.ToString();
    }

    private bool HasAnyReadyOrActive()
    {
        foreach (var (r, c, _) in _scanOrder)
        {
            if (_grid[r, c].BinState is 1 or 2) return true;
        }
        return false;
    }

    private (int Row, int Col)? FindCurrentActiveOrFirstReady()
    {
        foreach (var (r, c, _) in _scanOrder)
        {
            if (_grid[r, c].BinState == 2) return (r, c);
        }
        foreach (var (r, c, _) in _scanOrder)
        {
            if (_grid[r, c].BinState == 1) return (r, c);
        }
        return null;
    }

    private void PromoteFirstReadyToActive()
    {
        foreach (var (r, c, _) in _scanOrder)
        {
            if (_grid[r, c].BinState == 2) return;
        }
        foreach (var (r, c, _) in _scanOrder)
        {
            if (_grid[r, c].BinState == 1)
            {
                _grid[r, c] = _grid[r, c] with { BinState = 2, BinCode = "ACTIVE", Note = "Next Target Die" };
                return;
            }
        }
    }

    private void ReorderActiveDie()
    {
        for (var i = 0; i < _scanOrder.Count; i++)
        {
            var (r, c, _) = _scanOrder[i];
            if (_grid[r, c].BinState == 2)
            {
                _grid[r, c] = _grid[r, c] with { BinState = 1, BinCode = "READY", Note = "Unprocessed" };
            }
        }
        PromoteFirstReadyToActive();
    }
}

public sealed record SopGuideEntry(
    string SopId,
    int AlarmCode,
    string AlarmName,
    string Severity,
    string SafetyLockoutNote,
    double EstimatedRecoveryMin,
    IReadOnlyList<string> CheckSteps);

public sealed record SemiE10OeeSnapshot(
    string CurrentE10State,
    double ProductiveSec,
    double StandbySec,
    double EngineeringSec,
    double ScheduledDowntimeSec,
    double UnscheduledDowntimeSec,
    double AvailabilityPct,
    double PerformancePct,
    double QualityPct,
    double OeePct,
    double IdealCycleTimeMs,
    int TotalShiftUnits,
    int GoodShiftUnits,
    int NgShiftUnits,
    int FailureCount,
    double MtbfSec,
    double MttrSec,
    IReadOnlyList<SopGuideEntry> ActiveSopGuides);

/// <summary>
/// SEMI E10 Equipment Reliability, Availability, and Maintainability (RAM) State Accumulator
/// + OEE (Availability x Performance x Quality) + MTBF/MTTR + SOP Recovery Checklist Engine.
/// </summary>
public sealed class SemiE10OeeTracker
{
    private readonly Lock _sync = new();
    private double _productiveMs;
    private double _standbyMs;
    private double _engineeringMs;
    private double _scheduledDowntimeMs;
    private double _unscheduledDowntimeMs;
    private int _totalUnits;
    private int _goodUnits;
    private int _failureCount;
    private bool _wasInUnscheduledDowntime;
    private string _currentE10State = "SBY";

    public double IdealCycleTimeMs { get; set; } = 1750.0;

    public SemiE10OeeTracker(bool seedWarmShiftBaseline = true)
    {
        ResetShiftCounters(zeroBaseline: !seedWarmShiftBaseline);
    }

    public void ResetShiftCounters(bool zeroBaseline = false)
    {
        lock (_sync)
        {
            if (zeroBaseline)
            {
                _productiveMs = 0;
                _standbyMs = 0;
                _engineeringMs = 0;
                _scheduledDowntimeMs = 0;
                _unscheduledDowntimeMs = 0;
                _totalUnits = 0;
                _goodUnits = 0;
                _failureCount = 0;
            }
            else
            {
                // Realistic Fab warm shift baseline so OEE/MTBF/MTTR render meaningful values immediately
                _productiveMs = 45_000.0;
                _standbyMs = 4_500.0;
                _engineeringMs = 1_200.0;
                _scheduledDowntimeMs = 1_300.0;
                _unscheduledDowntimeMs = 2_000.0;
                _totalUnits = 25;
                _goodUnits = 24;
                _failureCount = 1;
            }
            _wasInUnscheduledDowntime = false;
            _currentE10State = "SBY";
        }
    }

    public void AccumulateScan(
        double dtMs,
        PackMlState packMlState,
        bool hasActiveAlarm,
        bool estopLatched,
        bool isEngineeringMode)
    {
        lock (_sync)
        {
            var isUdt = hasActiveAlarm || estopLatched ||
                        packMlState is PackMlState.Aborted or PackMlState.Aborting or PackMlState.Clearing;

            if (isUdt)
            {
                if (!_wasInUnscheduledDowntime)
                {
                    _failureCount++;
                }
                _wasInUnscheduledDowntime = true;
                _unscheduledDowntimeMs += dtMs;
                _currentE10State = "UDT";
                return;
            }

            _wasInUnscheduledDowntime = false;

            if (isEngineeringMode)
            {
                _engineeringMs += dtMs;
                _currentE10State = "ENG";
            }
            else if (packMlState == PackMlState.Execute)
            {
                _productiveMs += dtMs;
                _currentE10State = "PRD";
            }
            else if (packMlState is PackMlState.Held or PackMlState.Holding or PackMlState.Unholding)
            {
                _scheduledDowntimeMs += dtMs;
                _currentE10State = "SDT";
            }
            else
            {
                _standbyMs += dtMs;
                _currentE10State = "SBY";
            }
        }
    }

    public void RecordUnitProcessed(bool passed)
    {
        lock (_sync)
        {
            _totalUnits++;
            if (passed) _goodUnits++;
        }
    }

    public SemiE10OeeSnapshot GetSnapshot(IReadOnlyList<ActiveAlarmEntry> activeAlarms)
    {
        lock (_sync)
        {
            var totalMs = _productiveMs + _standbyMs + _engineeringMs + _scheduledDowntimeMs + _unscheduledDowntimeMs;
            var availability = totalMs > 0
                ? (_productiveMs / totalMs) * 100.0
                : 0.0;

            var performance = _productiveMs > 0 && _totalUnits > 0
                ? Math.Min(100.0, (IdealCycleTimeMs * _totalUnits / _productiveMs) * 100.0)
                : (_productiveMs > 0 ? 100.0 : 0.0);

            var quality = _totalUnits > 0
                ? (_goodUnits * 100.0 / _totalUnits)
                : 100.0;

            var oee = (availability * performance * quality) / 10_000.0;

            var mtbfSec = _failureCount > 0
                ? (_productiveMs / 1000.0) / _failureCount
                : (_productiveMs / 1000.0);

            var mttrSec = _failureCount > 0
                ? (_unscheduledDowntimeMs / 1000.0) / _failureCount
                : 0.0;

            var sops = activeAlarms.Select(BuildSopForAlarm).ToList();

            return new SemiE10OeeSnapshot(
                _currentE10State,
                Math.Round(_productiveMs / 1000.0, 2),
                Math.Round(_standbyMs / 1000.0, 2),
                Math.Round(_engineeringMs / 1000.0, 2),
                Math.Round(_scheduledDowntimeMs / 1000.0, 2),
                Math.Round(_unscheduledDowntimeMs / 1000.0, 2),
                Math.Round(availability, 2),
                Math.Round(performance, 2),
                Math.Round(quality, 2),
                Math.Round(oee, 2),
                IdealCycleTimeMs,
                _totalUnits,
                _goodUnits,
                Math.Max(0, _totalUnits - _goodUnits),
                _failureCount,
                Math.Round(mtbfSec, 2),
                Math.Round(mttrSec, 2),
                sops);
        }
    }

    public static SopGuideEntry BuildSopForAlarm(ActiveAlarmEntry alm)
    {
        return alm.Code switch
        {
            1001 => new SopGuideEntry(
                "SOP-SAFE-1001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "LOTO(Lockout/Tagout): 서보 STO(Safe Torque Off) 상태 확인 후 점검",
                2.5,
                [
                    "1. 전면 안전 도어(DI_SafetyDoorClosed) 인터락 스위치 밀착 여부 및 EMO 버섯형 버튼 잠김 해제 확인",
                    "2. 챔버 내부 작업자 간섭물 및 낙하 자재 유무 육안 확인",
                    "3. HMI/Studio에서 [Clear] -> [Reset] 순차 실행하여 축 원점(Home) 복귀 수행"
                ]),
            1002 => new SopGuideEntry(
                "SOP-MOT-1002",
                alm.Code,
                alm.Name,
                alm.Severity,
                "충돌 방지 주의: Z축 상승 전까지 X/Y 갠트리 수동 조그 금지",
                3.0,
                [
                    "1. Z축 현재 위치(Axis_Z.ActualPos <= 5.0mm) 안전 높이 복귀 여부 확인",
                    "2. 본드 헤드 노즐 끝단과 스테이지 지그 간 기계적 간섭 확인",
                    "3. 수동 제어 패널에서 Axis_Z -> Pos_SafeUp 이동 후 [Reset] 실행"
                ]),
            2001 => new SopGuideEntry(
                "SOP-PNEU-2001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "공압 메인 레귤레이터 압력(0.55 MPa 이상) 확인",
                4.0,
                [
                    "1. 클램프 실린더 전진 리드센서(DI_StageClampFwd) LED 점등 위치 및 배선 단선 점검",
                    "2. 스피드 컨트롤러 유량 교축 과다 여부 확인 (래더/시운전 탭에서 응답시간 ms 측정)",
                    "3. 결함 시뮬레이션 해제 또는 센서 위치 재조정 후 [Unhold] 재개"
                ]),
            2002 => new SopGuideEntry(
                "SOP-VAC-2002",
                alm.Code,
                alm.Name,
                alm.Severity,
                "진공 이젝터 필터 막힘 및 노즐 팁 파손 주의",
                3.5,
                [
                    "1. 피커 진공 압력 센서(-65 kPa 이하 도달 여부) 및 진공 파기 솔레노이드 누설 점검",
                    "2. 노즐 팁 이물질 세정 및 다이/셀 안착 평탄도 확인",
                    "3. 진공 누설 원인 제거 후 [Unhold] 클릭하여 현재 스텝 재시도"
                ]),
            3001 => new SopGuideEntry(
                "SOP-VIS-3001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "동축 조명 밝기 및 카메라 캘리브레이션 매트릭스 임의 변경 주의",
                4.5,
                [
                    "1. [비전 & 캘리브레이션] 탭에서 직전 NG 아카이브 BMP 영상의 피듀셜 마크 오염/가림 확인",
                    "2. ZNCC 매칭 점수(>= 0.70) 및 픽셀 오프셋이 허용 공차(VisionToleranceMm) 이내인지 확인",
                    "3. 불량 다이인 경우 [웨이퍼 맵] 탭에서 해당 다이 Skip 처리 후 [Unhold] 재개"
                ]),
            4001 => new SopGuideEntry(
                "SOP-FDC-4001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "예지보전 경고: Lot 종료 즉시 볼스크류 그리스 급유 및 베어링 유격 점검 권고",
                8.0,
                [
                    "1. [BangDB · SPC/FDC 분석] 탭에서 서보 부하 토크(%) 및 진동 RMS(g) Z-Score 추이 확인",
                    "2. 볼스크류/LM 가이드 이물 끼임 및 커플링 풀림 여부 점검",
                    "3. 점검 완료 후 FDC 열화 플래그 초기화 및 기준선 정상화 확인"
                ]),
            5001 => new SopGuideEntry(
                "SOP-E84-5001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "주의: 로드포트 상부 OHT 호이스트 간섭 구역 내 신체 진입 금지 (MCS 반송 대기 상태 확인 필수)",
                4.5,
                [
                    "1. [탭 11: E84 물류 & 라인 관제] 타임차트에서 만료된 타이머(TP1~TP5) 및 멈춘 PIO 핀 확인",
                    "2. 로드포트 광통신(PIO) 수발광 센서 오염 여부 및 FOUP 안착 핀 상태 육안 점검",
                    "3. [E84 에러 초기화] 클릭 후 상단 [알람 해제] 및 [복구 재개(UNHOLD)] 수행"
                ]),
            5002 => new SopGuideEntry(
                "SOP-E84-5002",
                alm.Code,
                alm.Name,
                alm.Severity,
                "안전 최우선: 로드포트 광학 안전 커튼(Light Curtain) 구역에서 손과 공구를 완전히 치운 후 복구",
                2.5,
                [
                    "1. 로드포트 전면 광학 안전 커튼 차광 물체 제거 및 비상정지(EMO) 해제 확인",
                    "2. [광학 커튼 정상화] 스위치 복귀로 HO_AVBL=1, ES=1 신호 점등 확인",
                    "3. [E84 에러 초기화] 및 [알람 해제] 후 OHT/AGV 반송 재요청"
                ]),
            6001 => new SopGuideEntry(
                "SOP-TRACE-6001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "자재 파손 주의: 교차 적재(Cross-Slot)된 웨이퍼/셀이 매핑 암이나 그리퍼에 충돌하지 않도록 수동 반출 필수",
                5.0,
                [
                    "1. [탭 12: 자재추적 · R2R · 블랙박스]의 25슬롯 매핑 바에서 적색(Cross-Slot) 슬롯 위치 확인",
                    "2. 로드포트 도어 클로즈 및 캐리어 반출 후 클린룸 메뉴얼 트위저로 적재 불량 자재 재정렬",
                    "3. 정상 캐리어 재스캔 및 호스트 [S3F17 ProceedWithCarrier] 승인 후 운전 재개"
                ]),
            6002 => new SopGuideEntry(
                "SOP-APC-6002",
                alm.Code,
                alm.Name,
                alm.Severity,
                "기구 간섭 주의: 과도한 R2R 보정 누적은 스테이지 스트로크 한계 간섭을 유발할 수 있으므로 가드밴드 클램프 유지",
                6.0,
                [
                    "1. [탭 12: 자재추적 · R2R · 블랙박스] R2R 보정 차트에서 열변위 드리프트 추세 및 클램프 포화 여부 확인",
                    "2. 스핀들 냉각수/팬 상태 및 비전 카메라 브래킷 볼트 풀림 점검",
                    "3. [탭 8: 비전 & 캘리브레이션]에서 Hand-Eye 재교정 수행 후 [R2R 오프셋 초기화] 실행"
                ]),
            7001 => new SopGuideEntry(
                "SOP-RT-7001",
                alm.Code,
                alm.Name,
                alm.Severity,
                "고속 모션 중 스케줄링 지연 주의: 서보 보간 및 EtherCAT/PROFINET 정주기 동기화를 위해 CPU 코어 격리 점검 필수",
                4.0,
                [
                    "1. [탭 13: S-Curve · Ubuntu RT] 지터 히스토그램에서 P99/Max 지터 수치 및 스파이크 원인 확인",
                    "2. Ubuntu Server 환경인 경우 'uname -v'로 PREEMPT_RT 커널 적용 여부 및 '/sys/devices/system/cpu/isolated' 격리 확인",
                    "3. 비정상 지터 주입 해제 및 [지터 통계 초기화] 후 [알람 해제] 실행"
                ]),
            _ => new SopGuideEntry(
                $"SOP-GEN-{alm.Code}",
                alm.Code,
                alm.Name,
                alm.Severity,
                "인터락 조건 및 액추에이터 원점 상태 확인 후 복구",
                3.0,
                [
                    $"1. 알람 원인 확인: {alm.CauseHint}",
                    "2. [하드웨어 · 래더(LD)] 탭에서 차단된 인터락 접점(비통전 구간) 확인",
                    $"3. 권장 복구 명령({string.Join(" / ", alm.RecoveryOptions)}) 실행"
                ])
        };
    }
}
