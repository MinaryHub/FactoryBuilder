using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Management;

public sealed record ActiveAlarmEntry(
    int Code,
    string Name,
    string Severity,
    string Message,
    string CauseHint,
    IReadOnlyList<string> RecoveryOptions,
    DateTime OccurredAtUtc,
    string SourceContext,
    long OccurrenceId = 0);

/// <summary>알람 하나가 해제된 사실. 이력에 해제 시각·방법을 남기는 데 쓴다.</summary>
public sealed record AlarmClearedNotice(ActiveAlarmEntry Alarm, DateTime ClearedAtUtc, string ClearedBy);

public sealed class AlarmManager
{
    private readonly Dictionary<int, AlarmSpec> _catalog;
    private readonly Dictionary<int, ActiveAlarmEntry> _active = new();
    private readonly List<ActiveAlarmEntry> _history = [];
    private readonly Lock _sync = new();
    private static long _lastOccurrenceId = DateTime.UtcNow.Ticks;

    /// <summary>
    /// 새 알람 발생. 내부 잠금을 푼 뒤에 부른다 — 받는 쪽(제어기 로그·통신 드라이버)이 자기 잠금을 잡기 때문에
    /// 여기서 잠금을 쥔 채 부르면 스캔 스레드와 서로 기다리다 설비가 멈춘다.
    /// </summary>
    public event Action<ActiveAlarmEntry>? AlarmRaised;

    /// <summary>알람 해제. AlarmRaised와 같은 이유로 잠금 밖에서 부른다.</summary>
    public event Action<AlarmClearedNotice>? AlarmCleared;

    public AlarmManager(IEnumerable<AlarmSpec> specs)
    {
        // 코드가 겹치면 먼저 나온 것을 쓴다. 중복은 검증기가 오류로 알려 주며, 여기서 예외로 기동이 막히면 안 된다.
        _catalog = [];
        foreach (var spec in specs) _catalog.TryAdd(spec.Code, spec);
        // 실장비 운전용 시스템 알람 (프로젝트 알람표에 없어도 이름·조치가 보이도록)
        _catalog.TryAdd(8100, new AlarmSpec
        {
            Code = 8100, Name = "실장비 I/O 통신 끊김", Severity = "CriticalAbort",
            Message = "실장비 I/O 통신 끊김",
            CauseHint = "PLC·리모트 I/O 전원, LAN 케이블, IP 주소, 드라이버 설정을 확인하세요. 복구되면 [알람 해제] → [원점 초기화].",
            RecoveryOptions = ["Abort"]
        });
        _catalog.TryAdd(8200, new AlarmSpec
        {
            Code = 8200, Name = "축 원점 미완료", Severity = "Heavy",
            Message = "축 원점이 잡혀 있지 않습니다",
            CauseHint = "서보 드라이브·모션 컨트롤러에서 원점 복귀를 한 뒤 다시 [원점 초기화]를 누르세요.",
            RecoveryOptions = ["Reset"]
        });
        _catalog.TryAdd(8101, new AlarmSpec
        {
            Code = 8101, Name = "PLC 생존 신호 끊김", Severity = "CriticalAbort",
            Message = "PLC가 살아 있다는 신호(하트비트)가 멈췄습니다",
            CauseHint = "통신은 되지만 PLC 프로그램이 멈췄을 수 있습니다. PLC가 RUN 상태인지, 하트비트 비트를 켜고 끄는 래더가 있는지 확인하세요.",
            RecoveryOptions = ["Abort"]
        });
        _catalog.TryAdd(8201, new AlarmSpec
        {
            Code = 8201, Name = "원점 복귀 시간 초과", Severity = "Heavy",
            Message = "제한 시간 안에 원점 복귀가 끝나지 않았습니다",
            CauseHint = "서보 전원·알람, 원점 센서, PLC의 원점 복귀 프로그램을 확인한 뒤 다시 [원점 초기화]를 누르세요.",
            RecoveryOptions = ["Reset"]
        });
        _catalog.TryAdd(8202, new AlarmSpec
        {
            Code = 8202, Name = "축 드라이브 알람", Severity = "Heavy",
            Message = "서보 축 알람 신호가 들어왔습니다",
            CauseHint = "서보 드라이브 표시창의 알람 번호를 확인하고 원인을 없앤 뒤 드라이브 알람을 해제하세요. 이어서 [정지] → [원점 초기화].",
            RecoveryOptions = ["Reset"]
        });
        _catalog.TryAdd(8203, new AlarmSpec
        {
            Code = 8203, Name = "초기화 중 기구 복귀 실패", Severity = "Heavy",
            Message = "원점 초기화 중 실린더가 후진 위치에 도달하지 않았습니다",
            CauseHint = "에어 압력, 실린더 후진 센서, 솔레노이드 밸브를 확인한 뒤 다시 [원점 초기화]를 누르세요.",
            RecoveryOptions = ["Reset"]
        });
        _catalog.TryAdd(9001, new AlarmSpec
        {
            Code = 9001, Name = "제어 스캔 오류", Severity = "CriticalAbort",
            Message = "제어 프로그램 안에서 오류가 나 설비를 비상정지했습니다",
            CauseHint = "프로젝트 설정이나 스텝 스크립트의 오류일 수 있습니다. 아래 내용과 이벤트 로그를 확인하세요. 같은 오류가 반복되면 개발 담당자에게 로그를 전달하세요.",
            RecoveryOptions = ["Abort"]
        });
        _catalog.TryAdd(9002, new AlarmSpec
        {
            Code = 9002, Name = "스텝 동작 거부", Severity = "Heavy",
            Message = "스텝 동작을 시작하지 못했습니다",
            CauseHint = "괄호 안의 이유를 확인하세요. 조건을 맞춘 뒤 [재개]를 누르면 같은 스텝부터 다시 시작합니다.",
            RecoveryOptions = ["Retry", "Abort"]
        });
        _catalog.TryAdd(9999, new AlarmSpec
        {
            Code = 9999, Name = "스텝 시간 초과", Severity = "Heavy",
            Message = "제한 시간 안에 스텝이 끝나지 않았습니다",
            CauseHint = "이 스텝이 기다리는 센서·위치·신호가 들어왔는지 확인하세요. 스텝 설정에서 전용 알람 코드를 지정하면 더 자세한 조치를 보여 줄 수 있습니다.",
            RecoveryOptions = ["Retry", "Abort"]
        });
        _catalog.TryAdd(5001, new AlarmSpec
        {
            Code = 5001,
            Name = "ALM_E84_TP_TIMEOUT",
            Severity = "Heavy",
            Message = "SEMI E84 OHT/AGV 광통신(PIO) TP1~TP5 핸드셰이크 응답 시간 초과.",
            CauseHint = "OHT/AGV 광센서 정렬 불량, 호이스트 인터락 정지 또는 반송 통신 단절 점검",
            RecoveryOptions = ["Retry", "Abort"]
        });
        _catalog.TryAdd(5002, new AlarmSpec
        {
            Code = 5002,
            Name = "ALM_E84_LIGHT_CURTAIN",
            Severity = "Heavy",
            Message = "로드포트(LP1) 광학 안전 커튼 침입 또는 비상정지로 E84 반송 즉시 차단(ES=0).",
            CauseHint = "로드포트 전면 작업자 접근 여부 및 안전 광학센서 이물 점검",
            RecoveryOptions = ["Retry", "Abort"]
        });
        _catalog.TryAdd(6001, new AlarmSpec
        {
            Code = 6001,
            Name = "ALM_CARRIER_SLOTMAP_REJECT",
            Severity = "Heavy",
            Message = "캐리어 RFID 검증 거부 또는 슬롯맵 교차 적재(Cross-Slot) 감지로 S3F17 착공이 차단되었습니다.",
            CauseHint = "FOUP/트레이 슬롯 #7 웨이퍼 경사 적재(Cross-Slot) 또는 MES 보류(Hold) Lot 여부 확인",
            RecoveryOptions = ["Retry", "Abort"]
        });
        _catalog.TryAdd(6002, new AlarmSpec
        {
            Code = 6002,
            Name = "ALM_R2R_OFFSET_CLAMP_EXCEEDED",
            Severity = "Warning",
            Message = "Run-to-Run(R2R) 폐루프 자동 공정 보정량이 안전 가드밴드(Clamp Limit) 한계를 초과했습니다.",
            CauseHint = "본드헤드 열변위 과다 누적 또는 카메라 마운트 유격 점검 및 3-Point 캘리브레이션 재수행",
            RecoveryOptions = ["Retry", "Ignore"]
        });
        _catalog.TryAdd(7001, new AlarmSpec
        {
            Code = 7001,
            Name = "ALM_RT_WATCHDOG_JITTER",
            Severity = "Warning",
            Message = "L1 실시간 커널 스캔 지터(Jitter)가 허용 가드밴드를 초과했거나 워치독 지연이 감지되었습니다.",
            CauseHint = "Ubuntu Server PREEMPT_RT 커널 활성화 여부, GRUB isolcpus 코어 격리 및 백그라운드 I/O 프로세스 점검",
            RecoveryOptions = ["Retry", "Ignore"]
        });
    }

    public IReadOnlyList<ActiveAlarmEntry> ActiveAlarms
    {
        get { lock (_sync) return _active.Values.OrderByDescending(a => a.OccurredAtUtc).ToList(); }
    }

    public IReadOnlyList<ActiveAlarmEntry> History
    {
        get { lock (_sync) return _history.TakeLast(100).Reverse().ToList(); }
    }

    public bool HasCriticalAbort
    {
        get { lock (_sync) return _active.Values.Any(a => a.Severity == "CriticalAbort"); }
    }

    public bool HasAnyAlarm
    {
        get { lock (_sync) return _active.Count > 0; }
    }

    public ActiveAlarmEntry Raise(int code, string sourceContext, string? detailOverride = null)
    {
        ActiveAlarmEntry entry;
        lock (_sync)
        {
            if (_active.TryGetValue(code, out var existing))
            {
                return existing;
            }

            var spec = _catalog.GetValueOrDefault(code) ?? new AlarmSpec
            {
                Code = code,
                Name = $"ALM_UNKNOWN_{code}",
                Severity = "Heavy",
                Message = detailOverride ?? $"Undefined alarm {code}",
                RecoveryOptions = ["Abort"]
            };

            entry = new ActiveAlarmEntry(
                spec.Code,
                spec.Name,
                spec.Severity,
                detailOverride is null || !_catalog.ContainsKey(code) ? spec.Message : $"{spec.Message} ({detailOverride})",
                spec.CauseHint,
                spec.RecoveryOptions,
                DateTime.UtcNow,
                sourceContext,
                Interlocked.Increment(ref _lastOccurrenceId));

            _active[code] = entry;
            _history.Add(entry);
            if (_history.Count > 500) _history.RemoveRange(0, _history.Count - 500);
        }
        AlarmRaised?.Invoke(entry);
        return entry;
    }

    /// <summary>프로젝트를 다시 읽을 때 남아 있는 알람을 이어받는다. 저장했다고 알람이 사라지면 원인을 놓친다.</summary>
    public void CarryOver(IEnumerable<ActiveAlarmEntry> activeAlarms)
    {
        lock (_sync)
        {
            foreach (var alarm in activeAlarms) _active.TryAdd(alarm.Code, alarm);
        }
    }

    public void ClearAll(string clearedBy = "Reset")
    {
        List<ActiveAlarmEntry> cleared;
        lock (_sync)
        {
            if (_active.Count == 0) return;
            cleared = _active.Values.ToList();
            _active.Clear();
        }
        var now = DateTime.UtcNow;
        foreach (var alarm in cleared) AlarmCleared?.Invoke(new AlarmClearedNotice(alarm, now, clearedBy));
    }

    public bool AcknowledgeOne(int code, string clearedBy = "Acknowledge")
    {
        ActiveAlarmEntry? alarm;
        lock (_sync)
        {
            if (!_active.Remove(code, out alarm)) return false;
        }
        AlarmCleared?.Invoke(new AlarmClearedNotice(alarm, DateTime.UtcNow, clearedBy));
        return true;
    }
}

public sealed class RecipeManager
{
    private readonly Dictionary<string, RecipeSpec> _recipes;
    public RecipeSpec ActiveRecipe { get; private set; }

    public RecipeManager(IEnumerable<RecipeSpec> recipes)
    {
        var list = recipes.ToList();
        if (list.Count == 0)
        {
            list.Add(new RecipeSpec
            {
                Id = "RCP_DEFAULT",
                Name = "Default Recipe",
                Parameters = new Dictionary<string, double> { ["TargetLotQuantity"] = 5 }
            });
        }
        _recipes = new Dictionary<string, RecipeSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in list) _recipes.TryAdd(r.Id, r);
        ActiveRecipe = list[0];
    }

    /// <summary>쓰는 레시피가 바뀌었을 때 (재시작 뒤에도 같은 레시피로 켜지도록 저장하는 데 쓴다).</summary>
    public event Action<RecipeSpec>? ActiveRecipeChanged;

    public IReadOnlyList<RecipeSpec> AllRecipes => _recipes.Values.ToList();

    public bool SelectRecipe(string recipeId)
    {
        if (!_recipes.TryGetValue(recipeId, out var found)) return false;
        var changed = !ReferenceEquals(ActiveRecipe, found);
        ActiveRecipe = found;
        if (changed) ActiveRecipeChanged?.Invoke(found);
        return true;
    }

    /// <summary>레시피를 지운다. 쓰는 중이거나 마지막 하나면 지우지 않는다.</summary>
    public bool RemoveRecipe(string recipeId, out string reason)
    {
        reason = "";
        if (!_recipes.ContainsKey(recipeId)) { reason = $"레시피 '{recipeId}'가 없습니다."; return false; }
        if (ActiveRecipe.Id.Equals(recipeId, StringComparison.OrdinalIgnoreCase)) { reason = $"지금 쓰는 레시피 '{recipeId}'는 지울 수 없습니다. 다른 레시피로 바꾼 뒤 지우세요."; return false; }
        _recipes.Remove(recipeId);
        return true;
    }

    public void UpsertRecipe(RecipeSpec spec, bool activate = false)
    {
        _recipes[spec.Id] = spec;
        if (activate || string.Equals(ActiveRecipe.Id, spec.Id, StringComparison.OrdinalIgnoreCase))
        {
            var switched = !string.Equals(ActiveRecipe.Id, spec.Id, StringComparison.OrdinalIgnoreCase);
            ActiveRecipe = spec;
            if (switched) ActiveRecipeChanged?.Invoke(spec);
        }
    }

    public bool HasParam(string key) => ActiveRecipe.Parameters.ContainsKey(key);

    public double GetParam(string key, double fallback = 0.0) =>
        ActiveRecipe.Parameters.GetValueOrDefault(key, fallback);
}
