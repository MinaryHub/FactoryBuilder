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
                detailOverride is null ? spec.Message : $"{spec.Message} ({detailOverride})",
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
