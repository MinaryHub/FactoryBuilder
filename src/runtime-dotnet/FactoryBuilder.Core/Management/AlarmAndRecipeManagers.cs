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
    string SourceContext);

public sealed class AlarmManager
{
    private readonly Dictionary<int, AlarmSpec> _catalog;
    private readonly Dictionary<int, ActiveAlarmEntry> _active = new();
    private readonly List<ActiveAlarmEntry> _history = [];
    private readonly Lock _sync = new();

    public event Action<ActiveAlarmEntry>? AlarmRaised;

    public AlarmManager(IEnumerable<AlarmSpec> specs)
    {
        _catalog = specs.ToDictionary(s => s.Code);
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

            var entry = new ActiveAlarmEntry(
                spec.Code,
                spec.Name,
                spec.Severity,
                detailOverride is null || !_catalog.ContainsKey(code) ? spec.Message : $"{spec.Message} ({detailOverride})",
                spec.CauseHint,
                spec.RecoveryOptions,
                DateTime.UtcNow,
                sourceContext);

            _active[code] = entry;
            _history.Add(entry);
            AlarmRaised?.Invoke(entry);
            return entry;
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _active.Clear();
        }
    }

    public bool AcknowledgeOne(int code)
    {
        lock (_sync)
        {
            return _active.Remove(code);
        }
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
        _recipes = list.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        ActiveRecipe = list[0];
    }

    public IReadOnlyList<RecipeSpec> AllRecipes => _recipes.Values.ToList();

    public bool SelectRecipe(string recipeId)
    {
        if (!_recipes.TryGetValue(recipeId, out var found)) return false;
        ActiveRecipe = found;
        return true;
    }

    public void UpsertRecipe(RecipeSpec spec, bool activate = false)
    {
        _recipes[spec.Id] = spec;
        if (activate || string.Equals(ActiveRecipe.Id, spec.Id, StringComparison.OrdinalIgnoreCase))
        {
            ActiveRecipe = spec;
        }
    }

    public double GetParam(string key, double fallback = 0.0) =>
        ActiveRecipe.Parameters.GetValueOrDefault(key, fallback);
}
