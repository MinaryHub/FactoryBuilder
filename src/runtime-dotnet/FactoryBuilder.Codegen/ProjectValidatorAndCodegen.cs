using System.Text;
using System.Text.RegularExpressions;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.Safety;

namespace FactoryBuilder.Codegen;

public sealed record ValidationIssue(string Severity, string Code, string Path, string Message);
public sealed record GeneratedSourceFile(string FileName, string Language, string Content);
public sealed record CodegenReport(
    bool IsValid,
    IReadOnlyList<ValidationIssue> Issues,
    IReadOnlyList<GeneratedSourceFile> GeneratedFiles);

public static class ProjectValidatorAndCodegen
{
    public static CodegenReport ValidateAndGenerate(EquipmentProject project)
    {
        var issues = Validate(project);
        var hasErrors = issues.Any(i => i.Severity == "Error");
        var files = hasErrors ? [] : GenerateCSharpFiles(project);
        return new CodegenReport(!hasErrors, issues, files);
    }

    /// <summary>
    /// 이 오류가 있으면 제어기를 만들 수 없다(이름 중복, 필수 연결 누락 등). 저장하면 다음 기동이 막히므로 저장 자체를 거부한다.
    /// 그 밖의 오류는 작업 중 저장은 허용하되 운전 시작을 막는다.
    /// </summary>
    private static readonly HashSet<string> BlockingCodes = new(StringComparer.Ordinal)
    {
        "VAL_EMPTY_ID", "VAL_DUP_SIGNAL", "VAL_DUP_IO_ID", "VAL_DUP_AXIS", "VAL_DUP_DEVICE", "VAL_DUP_UNIT", "VAL_DUP_STATE",
        "VAL_DUP_ALARM", "VAL_DUP_RECIPE", "VAL_DUP_DRIVER", "VAL_DUP_POSITION",
        "VAL_IO_DIRECTION", "VAL_IO_RANGE", "VAL_AXIS_INDEX", "VAL_DUP_AXIS_INDEX",
        "VAL_MISSING_BINDING", "VAL_BINDING_REQUIRED", "VAL_DEVICE_KIND",
        "VAL_NO_UNIT", "VAL_NO_STATE", "VAL_INIT_STATE", "VAL_BAD_TRANSITION"
    };

    public static bool IsBlocking(ValidationIssue issue) => issue.Severity == "Error" && BlockingCodes.Contains(issue.Code);

    /// <summary>스텝에서 쓸 수 있는 동작. 여기 없는 이름은 실행하지 않고 알람을 낸다.</summary>
    public static readonly IReadOnlyList<string> KnownCommands =
    [
        "None", "MoveAxisNamed", "MoveAxisAbs", "MoveAxisRel", "CylinderActuate", "VacuumActuate", "SetOutput", "SetAnalog", "SetSignal",
        "Dwell", "DwellRecipeParam", "JudgePart", "RaiseAlarm", "InvokeCustomHook", "IncrementCycleCount"
    ];

    /// <summary>엔진에 들어 있는 네이티브 훅 이름.</summary>
    public static readonly IReadOnlyList<string> BuiltInHooks = ["VisionAlignCorrection"];

    private static readonly Regex IdentifierPattern = new(@"^[\p{L}_][\p{L}\p{Nd}_]*$", RegexOptions.Compiled);

    public static List<ValidationIssue> Validate(EquipmentProject project)
    {
        var issues = new List<ValidationIssue>();
        void Error(string code, string path, string message) => issues.Add(new("Error", code, path, message));
        void Warn(string code, string path, string message) => issues.Add(new("Warning", code, path, message));

        // 이름표 하나를 검사한다: 비어 있음, 중복, 조건식에서 못 쓰는 글자
        HashSet<string> CheckIds(IEnumerable<string> ids, string section, string dupCode, string label, bool usedInExpressions)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) { Error("VAL_EMPTY_ID", section, $"이름이 빈 {label}이(가) 있습니다."); continue; }
                if (!seen.Add(id)) Error(dupCode, $"{section}.{id}", $"중복된 {label} ID입니다: '{id}'");
                else if (usedInExpressions && !IdentifierPattern.IsMatch(id))
                    Warn("VAL_ID_FORMAT", $"{section}.{id}", $"{label} 이름 '{id}'에는 조건식에서 쓸 수 없는 글자가 있습니다. 글자·숫자·밑줄(_)만 쓰고 숫자로 시작하지 마세요.");
            }
            return seen;
        }

        var signalIds = CheckIds(project.HandshakeSignals.Select(x => x.Id), "handshakeSignals", "VAL_DUP_SIGNAL", "핸드셰이크 신호", true);
        var ioIds = CheckIds(project.IoPoints.Select(x => x.Id), "ioPoints", "VAL_DUP_IO_ID", "I/O 심볼", true);
        CheckIds(project.Axes.Select(x => x.Id), "axes", "VAL_DUP_AXIS", "서보축", true);
        CheckIds(project.Devices.Select(x => x.Id), "devices", "VAL_DUP_DEVICE", "기구", true);
        CheckIds(project.FieldDrivers.Select(x => x.Id), "fieldDrivers", "VAL_DUP_DRIVER", "통신 드라이버", false);
        CheckIds(project.Recipes.Select(x => x.Id), "recipes", "VAL_DUP_RECIPE", "레시피", false);
        CheckIds(project.Units.Select(x => x.Id), "units", "VAL_DUP_UNIT", "유닛", false);
        foreach (var dup in project.Interlocks.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            Warn("VAL_DUP_INTERLOCK", $"interlocks.{dup.Key}", $"인터락 ID '{dup.Key}'가 {dup.Count()}번 쓰였습니다. 알람에서 어느 규칙인지 구분할 수 없습니다.");
        foreach (var both in signalIds.Where(ioIds.Contains))
            Warn("VAL_NAME_CLASH", $"handshakeSignals.{both}", $"'{both}'가 신호와 I/O 양쪽에 있습니다. 조건식에서는 신호 값을 봅니다.");

        ValidateIoPoints(project, Error);
        ValidateAxes(project, Error, Warn);
        ValidateDevices(project, Error, Warn);

        var alarmCodes = new HashSet<int>();
        foreach (var alarm in project.Alarms)
        {
            if (!alarmCodes.Add(alarm.Code)) Error("VAL_DUP_ALARM", $"alarms.{alarm.Code}", $"알람 코드 {alarm.Code}가 두 번 정의되었습니다.");
            if (alarm.Code <= 0) Error("VAL_ALARM_CODE", $"alarms.{alarm.Code}", "알람 코드는 1 이상의 숫자여야 합니다.");
            if (alarm.Severity is not ("Warning" or "Heavy" or "CriticalAbort"))
                Error("VAL_ALARM_SEVERITY", $"alarms.{alarm.Code}", $"알람 {alarm.Code}의 등급 '{alarm.Severity}'는 Warning, Heavy, CriticalAbort 중 하나여야 합니다.");
        }

        ValidateInterlocks(project, alarmCodes, Error, Warn);
        // 이름이 겹친 상태에서는 아래 검사가 뜻이 없고 예외가 날 수 있다
        if (issues.Any(IsBlocking) && issues.Any(x => x.Code.StartsWith("VAL_DUP_", StringComparison.Ordinal) || x.Code == "VAL_EMPTY_ID")) return issues;

        ValidateRealPlantIo(project, issues);
        ValidateUnits(project, signalIds, alarmCodes, Error, Warn);
        return issues;
    }

    private static void ValidateIoPoints(EquipmentProject project, Action<string, string, string> error)
    {
        var used = new HashSet<(string, int)>();
        foreach (var io in project.IoPoints)
        {
            var path = $"ioPoints.{io.Id}";
            var limit = io.Direction switch
            {
                "DI" or "DO" => IProcessImageBus.MaxDigitalChannels,
                "AI" or "AO" => IProcessImageBus.MaxAnalogChannels,
                _ => 0
            };
            if (limit == 0) error("VAL_IO_DIRECTION", path, $"'{io.Id}'의 방향 '{io.Direction}'은 DI, DO, AI, AO 중 하나여야 합니다.");
            else if (io.Channel < 0 || io.Channel >= limit) error("VAL_IO_RANGE", path, $"{io.Direction} 채널 {io.Channel}은 0~{limit - 1} 범위여야 합니다.");
            else if (!used.Add((io.Direction, io.Channel))) error($"VAL_DUP_{io.Direction}_CH", path, $"{io.Direction} 채널 {io.Channel}번이 중복 할당되었습니다.");
            if (io.Direction is "AI" or "AO" && io.Scale == 0) error("VAL_IO_SCALE", path, $"아날로그 '{io.Id}'의 배율(scale)은 0이 될 수 없습니다.");
        }
    }

    private static void ValidateAxes(EquipmentProject project, Action<string, string, string> error, Action<string, string, string> warn)
    {
        var indexes = new Dictionary<int, string>();
        foreach (var ax in project.Axes)
        {
            var path = $"axes.{ax.Id}";
            if (ax.AxisIndex is < 0 or > 15) error("VAL_AXIS_INDEX", path, $"축 '{ax.Id}'의 번호(axisIndex) {ax.AxisIndex}는 0~15 범위여야 합니다.");
            else if (!indexes.TryAdd(ax.AxisIndex, ax.Id)) error("VAL_DUP_AXIS_INDEX", path, $"축 '{ax.Id}'와 '{indexes[ax.AxisIndex]}'가 같은 번호(axisIndex {ax.AxisIndex})를 씁니다. 한 축을 움직이면 다른 축도 움직인 것으로 보입니다.");
            if (ax.SoftLimitNeg >= ax.SoftLimitPos) error("VAL_AXIS_LIMIT", path, $"SoftLimitNeg({ax.SoftLimitNeg})는 SoftLimitPos({ax.SoftLimitPos})보다 작아야 합니다.");
            if (ax.MaxVelocity <= 0 || ax.MaxAccel <= 0) error("VAL_AXIS_DYNAMICS", path, $"축 '{ax.Id}'의 최대 속도·가속도는 0보다 커야 합니다.");
            if (ax.InPositionWindow <= 0) error("VAL_AXIS_WINDOW", path, $"축 '{ax.Id}'의 위치 허용 오차는 0보다 커야 합니다. 0이면 도착해도 도착으로 보지 않습니다.");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pos in ax.Positions)
            {
                var pp = $"{path}.{pos.Id}";
                if (string.IsNullOrWhiteSpace(pos.Id)) { error("VAL_EMPTY_ID", path, $"축 '{ax.Id}'에 이름이 빈 포지션이 있습니다."); continue; }
                if (!names.Add(pos.Id)) error("VAL_DUP_POSITION", pp, $"축 '{ax.Id}'에 포지션 '{pos.Id}'가 두 번 있습니다.");
                if (pos.Target < ax.SoftLimitNeg || pos.Target > ax.SoftLimitPos)
                    error("VAL_POSITION_RANGE", pp, $"포지션 '{ax.Id}.{pos.Id}'의 위치 {pos.Target}{ax.Unit}가 소프트 리밋({ax.SoftLimitNeg}~{ax.SoftLimitPos})을 벗어나 이동이 거부됩니다.");
                if (pos.Velocity <= 0) error("VAL_POSITION_VELOCITY", pp, $"포지션 '{ax.Id}.{pos.Id}'의 속도는 0보다 커야 합니다.");
                else if (pos.Velocity > ax.MaxVelocity) warn("VAL_POSITION_VELOCITY", pp, $"포지션 '{ax.Id}.{pos.Id}'의 속도 {pos.Velocity}가 축 최대 속도 {ax.MaxVelocity}보다 커서 최대 속도로 움직입니다.");
            }
        }
    }

    /// <summary>기구 종류별로 꼭 연결해야 하는 I/O와 방향.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<(string Role, string Direction, string Label)>> DeviceBindings =
        new Dictionary<string, IReadOnlyList<(string, string, string)>>(StringComparer.OrdinalIgnoreCase)
        {
            ["DoubleActingCylinder"] = [("fwdDo", "DO", "전진 출력"), ("bwdDo", "DO", "후진 출력"), ("fwdDi", "DI", "전진 센서"), ("bwdDi", "DI", "후진 센서")],
            ["VacuumPad"] = [("suctionDo", "DO", "흡착 출력"), ("blowDo", "DO", "파기 출력"), ("vacSensorDi", "DI", "진공 센서")]
        };

    private static void ValidateDevices(EquipmentProject project, Action<string, string, string> error, Action<string, string, string> warn)
    {
        var io = project.IoPoints.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var outputOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in project.Devices)
        {
            var path = $"devices.{dev.Id}";
            if (!DeviceBindings.TryGetValue(dev.Kind, out var required))
            {
                error("VAL_DEVICE_KIND", path, $"기구 '{dev.Id}'의 종류 '{dev.Kind}'를 알 수 없습니다. DoubleActingCylinder 또는 VacuumPad 중 하나여야 합니다.");
                continue;
            }
            foreach (var (role, dir, label) in required)
            {
                if (!dev.Bindings.TryGetValue(role, out var sym) || string.IsNullOrWhiteSpace(sym))
                {
                    error("VAL_BINDING_REQUIRED", $"{path}.{role}", $"기구 '{dev.Id}'에 {label}({role}) I/O를 연결하세요.");
                    continue;
                }
                if (!io.TryGetValue(sym, out var point))
                {
                    error("VAL_MISSING_BINDING", $"{path}.{role}", $"디바이스 '{dev.Id}'에 연결된 I/O '{sym}'가 정의되지 않았습니다.");
                    continue;
                }
                if (point.Direction != dir) error("VAL_BINDING_DIRECTION", $"{path}.{role}", $"기구 '{dev.Id}'의 {label}에는 {dir}를 연결해야 합니다. '{sym}'는 {point.Direction}입니다.");
                else if (dir == "DO" && !outputOwner.TryAdd(sym, dev.Id)) warn("VAL_SHARED_OUTPUT", $"{path}.{role}", $"출력 '{sym}'를 '{outputOwner[sym]}'와 '{dev.Id}'가 함께 씁니다. 하나를 움직이면 다른 것도 움직입니다.");
            }
            if (dev.Bindings.TryGetValue("pressureAi", out var ai) && (!io.TryGetValue(ai, out var aiPoint) || aiPoint.Direction != "AI"))
                error("VAL_BINDING_DIRECTION", $"{path}.pressureAi", $"기구 '{dev.Id}'의 압력 센서에는 AI를 연결해야 합니다. '{ai}'는 없거나 AI가 아닙니다.");
            if (dev.Timing.TimeoutMs <= 0) warn("VAL_DEVICE_TIMEOUT", path, $"기구 '{dev.Id}'의 제한 시간이 0입니다. 센서가 고장 나도 알아채지 못합니다.");
        }
    }

    private static void ValidateInterlocks(EquipmentProject project, HashSet<int> alarmCodes, Action<string, string, string> error, Action<string, string, string> warn)
    {
        var axisIds = project.Axes.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deviceIds = project.Devices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outputIds = project.IoPoints.Where(p => p.Direction is "DO" or "AO").Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var intlk in project.Interlocks)
        {
            var path = $"interlocks.{intlk.Id}";
            if (!alarmCodes.Contains(intlk.AlarmCode))
            {
                warn("VAL_INTLK_ALARM", path, $"인터락 알람 코드 {intlk.AlarmCode}가 알람 테이블에 없습니다.");
            }
            // 대상이나 동작 이름이 틀린 인터락은 있어도 아무것도 막지 못한다 — 안전 규칙이라 경고가 아니라 오류로 본다
            var target = intlk.TargetDeviceOrAxis;
            if (target != "*" && !axisIds.Contains(target) && !deviceIds.Contains(target) && !outputIds.Contains(target))
                error("VAL_INTLK_TARGET", path, $"인터락 '{intlk.Id}'의 대상 '{target}'가 축·기구·출력에 없습니다. 이대로면 아무것도 막지 못합니다.");
            if (!InterlockEngine.KnownOperations.Contains(intlk.BlockedOperation, StringComparer.OrdinalIgnoreCase))
                error("VAL_INTLK_OPERATION", path, $"인터락 '{intlk.Id}'가 막을 동작 '{intlk.BlockedOperation}'를 알 수 없습니다. 이대로면 아무것도 막지 못합니다.");
            if (string.IsNullOrWhiteSpace(intlk.GuardExpression))
                error("VAL_INTLK_EMPTY", path, $"인터락 '{intlk.Id}'에 조건이 없습니다. 조건이 비면 항상 안전으로 봅니다.");
            CheckExpression(intlk.GuardExpression, project, path, $"인터락 '{intlk.Id}' 조건", "이 이름이 없으면 조건을 늘 '위험'으로 보고 막습니다.", error, warn, allowStepSymbols: false);
        }
        if (!project.Interlocks.Any(i => i.EmergencyAbort))
        {
            warn("VAL_NO_ESTOP_INTERLOCK", "interlocks",
                "비상정지 감시 인터락(EmergencyAbort)이 없습니다. EMO·안전문 입력을 감시하는 규칙이 없으면 비상정지 해제 시 원인을 확인할 수 없습니다.");
        }
    }

    private static void CheckExpression(string? expression, EquipmentProject project, string path, string where, string consequence,
        Action<string, string, string> error, Action<string, string, string> warn, bool allowStepSymbols = true)
    {
        var parsed = EquipmentExpression.Parse(expression);
        if (!parsed.Succeeded)
        {
            error("VAL_EXPR_SYNTAX", path, $"{where} '{expression}'의 {parsed.ErrorPosition + 1}번째 글자: {parsed.Error}");
            return;
        }
        foreach (var bad in FindUnknownSymbols(expression, project))
        {
            error("VAL_EXPR_SYMBOL", path, $"{where} '{expression}'의 '{bad}'를 찾을 수 없습니다. {consequence}");
        }
        if (!allowStepSymbols && EquipmentExpression.Leaves(parsed.Root).OfType<SymbolExpr>().Any(x =>
                x.Name.Equals("StepDwellCompleted", StringComparison.OrdinalIgnoreCase) ||
                x.Name.Equals("CustomHookCompleted", StringComparison.OrdinalIgnoreCase) ||
                x.Name.Equals("StepElapsedMs", StringComparison.OrdinalIgnoreCase)))
        {
            error("VAL_EXPR_SCOPE", path, $"{where}에는 스텝 안에서만 쓰는 값(StepDwellCompleted 등)을 쓸 수 없습니다.");
        }
    }

    private static void ValidateUnits(EquipmentProject project, HashSet<string> signalIds, HashSet<int> alarmCodes, Action<string, string, string> error, Action<string, string, string> warn)
    {
        var axesById = project.Axes.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var deviceKinds = project.Devices.ToDictionary(d => d.Id, d => d.Kind, StringComparer.OrdinalIgnoreCase);
        var ioById = project.IoPoints.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        void CheckNumber(string? text, string path, string label, bool required = true)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                if (required) error("VAL_STEP_VALUE", path, $"{label}을(를) 입력하세요.");
                return;
            }
            var parsed = EquipmentExpression.Parse(text);
            if (!parsed.Succeeded) { error("VAL_EXPR_SYNTAX", path, $"{label} '{text}': {parsed.Error}"); return; }
            foreach (var bad in FindUnknownSymbols(text, project)) error("VAL_STEP_VALUE", path, $"{label} '{text}'의 '{bad}'를 찾을 수 없습니다.");
        }

        // 빈 파일이나 다른 종류의 JSON을 저장해 쓰던 프로젝트를 덮어쓰는 일도 여기서 걸린다
        if (project.Units.Count == 0) error("VAL_NO_UNIT", "units", "유닛이 하나도 없습니다. 유닛과 스텝을 하나 이상 만드세요.");

        foreach (var unit in project.Units)
        {
            var upath = $"units.{unit.Id}";
            if (unit.States.Count == 0)
            {
                error("VAL_NO_STATE", upath, $"유닛 '{unit.Id}'에 스텝이 없습니다.");
                continue;
            }
            var stateSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var st in unit.States)
            {
                if (string.IsNullOrWhiteSpace(st.Id)) error("VAL_EMPTY_ID", upath, $"유닛 '{unit.Id}'에 이름이 빈 스텝이 있습니다.");
                else if (!stateSet.Add(st.Id)) error("VAL_DUP_STATE", $"{upath}.{st.Id}", $"유닛 '{unit.Id}'에 스텝 '{st.Id}'가 두 번 있습니다.");
            }
            if (!stateSet.Contains(unit.InitialStateId))
            {
                error("VAL_INIT_STATE", upath, $"초기 상태 '{unit.InitialStateId}'가 유닛 상태 목록에 존재하지 않습니다.");
            }

            foreach (var st in unit.States)
            {
                // 스텝 동작 대상: 이름이 틀리면 실행 시점에야 거부되어 시퀀스가 멈춘다
                var path = $"{upath}.{st.Id}";
                var act = st.Action;
                var target = act.Target ?? "";
                switch (act.Command)
                {
                    case "SetSignal":
                        if (!signalIds.Contains(target)) error("VAL_MISSING_SIGNAL", path, $"존재하지 않는 핸드셰이크 신호 '{target}'를 참조합니다.");
                        break;
                    case "MoveAxisNamed":
                        if (!axesById.TryGetValue(target, out var ax))
                            error("VAL_MISSING_AXIS", path, $"스텝 '{st.Id}': 축 '{target}'가 없습니다.");
                        else if (!ax.Positions.Any(p => p.Id.Equals(act.Argument, StringComparison.OrdinalIgnoreCase)))
                            error("VAL_MISSING_POSITION", path, $"스텝 '{st.Id}': 축 '{ax.Id}'에 포지션 '{act.Argument}'가 없습니다.");
                        break;
                    case "MoveAxisAbs":
                    case "MoveAxisRel":
                        if (!axesById.TryGetValue(target, out var axm))
                        {
                            error("VAL_MISSING_AXIS", path, $"스텝 '{st.Id}': 축 '{target}'가 없습니다.");
                            break;
                        }
                        var (posText, velText) = StepArgument.SplitMove(act.Argument);
                        CheckNumber(posText, path, $"스텝 '{st.Id}'의 {(act.Command == "MoveAxisAbs" ? "이동 위치" : "이동 거리")}");
                        CheckNumber(velText, path, $"스텝 '{st.Id}'의 속도", required: false);
                        if (act.Command == "MoveAxisAbs" && double.TryParse(posText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fixedPos) &&
                            (fixedPos < axm.SoftLimitNeg || fixedPos > axm.SoftLimitPos))
                            error("VAL_POSITION_RANGE", path, $"스텝 '{st.Id}': 위치 {fixedPos}{axm.Unit}가 축 '{axm.Id}'의 소프트 리밋({axm.SoftLimitNeg}~{axm.SoftLimitPos})을 벗어납니다.");
                        break;
                    case "CylinderActuate":
                        if (!deviceKinds.TryGetValue(target, out var ck) || !ck.Contains("Cylinder", StringComparison.OrdinalIgnoreCase))
                            error("VAL_MISSING_DEVICE", path, $"스텝 '{st.Id}': 실린더 '{target}'가 없습니다.");
                        else if (act.Argument is not null && !IsOneOf(act.Argument, "Fwd", "Bwd")) error("VAL_STEP_VALUE", path, $"스텝 '{st.Id}': 실린더 방향 '{act.Argument}'는 Fwd 또는 Bwd여야 합니다.");
                        break;
                    case "VacuumActuate":
                        if (!deviceKinds.TryGetValue(target, out var vk) || !vk.Contains("Vacuum", StringComparison.OrdinalIgnoreCase))
                            error("VAL_MISSING_DEVICE", path, $"스텝 '{st.Id}': 진공 패드 '{target}'가 없습니다.");
                        else if (act.Argument is not null && !IsOneOf(act.Argument, "Suction", "Release", "Off")) error("VAL_STEP_VALUE", path, $"스텝 '{st.Id}': 진공 동작 '{act.Argument}'는 Suction, Release, Off 중 하나여야 합니다.");
                        break;
                    case "SetOutput":
                        if (!ioById.TryGetValue(target, out var doPoint) || doPoint.Direction != "DO") error("VAL_MISSING_OUTPUT", path, $"스텝 '{st.Id}': 디지털 출력 '{target}'가 없습니다.");
                        else if (StepArgument.ParseOnOff(act.Argument) is null) error("VAL_STEP_VALUE", path, $"스텝 '{st.Id}': 출력 값 '{act.Argument}'는 On 또는 Off여야 합니다.");
                        break;
                    case "SetAnalog":
                        if (!ioById.TryGetValue(target, out var aoPoint) || aoPoint.Direction != "AO") error("VAL_MISSING_OUTPUT", path, $"스텝 '{st.Id}': 아날로그 출력 '{target}'가 없습니다.");
                        CheckNumber(act.Argument, path, $"스텝 '{st.Id}'의 출력 값");
                        break;
                    case "Dwell":
                        CheckNumber(act.Argument, path, $"스텝 '{st.Id}'의 대기 시간(ms)");
                        break;
                    case "DwellRecipeParam":
                        if (string.IsNullOrWhiteSpace(act.Argument)) error("VAL_STEP_VALUE", path, $"스텝 '{st.Id}': 대기 시간으로 쓸 레시피 항목을 고르세요.");
                        else foreach (var r in project.Recipes.Where(r => !r.Parameters.ContainsKey(act.Argument)))
                            warn("VAL_RECIPE_PARAM", path, $"스텝 '{st.Id}': 레시피 '{r.Id}'에 '{act.Argument}'가 없어 50ms로 대기합니다.");
                        break;
                    case "JudgePart":
                        if (string.IsNullOrWhiteSpace(act.Argument)) error("VAL_STEP_VALUE", path, $"스텝 '{st.Id}': 양품으로 볼 조건을 입력하세요.");
                        else CheckExpression(act.Argument, project, path, $"스텝 '{st.Id}' 양품 조건", "이 이름이 없으면 모두 불량으로 셉니다.", error, warn);
                        break;
                    case "RaiseAlarm":
                        if (!int.TryParse(target, out var raise) || raise <= 0) error("VAL_STEP_VALUE", path, $"스텝 '{st.Id}': 발생시킬 알람 코드를 숫자로 입력하세요.");
                        else if (!alarmCodes.Contains(raise)) warn("VAL_STEP_ALARM", path, $"스텝 '{st.Id}': 알람 {raise}가 알람 표에 없습니다.");
                        break;
                    case "InvokeCustomHook":
                        if (string.IsNullOrWhiteSpace(act.ScriptPreview) && !BuiltInHooks.Contains(target, StringComparer.OrdinalIgnoreCase))
                            error("VAL_MISSING_HOOK", path, $"스텝 '{st.Id}': 스크립트가 비어 있고 '{target}'라는 내장 기능도 없습니다.");
                        break;
                    default:
                        if (!KnownCommands.Contains(act.Command)) error("VAL_UNKNOWN_COMMAND", path, $"스텝 '{st.Id}': 동작 '{act.Command}'를 알 수 없습니다.");
                        break;
                }

                var waitsOnHardware = act.Command is "MoveAxisNamed" or "MoveAxisAbs" or "MoveAxisRel" or "CylinderActuate" or "VacuumActuate";
                if (waitsOnHardware && st.TimeoutMs <= 0 && !st.NodeType.Equals("Initial", StringComparison.OrdinalIgnoreCase))
                    warn("VAL_STEP_TIMEOUT", path, $"스텝 '{st.Id}'에 제한 시간이 없습니다. 센서나 축이 고장 나면 알람 없이 멈춰 있습니다.");
                if (st.TimeoutAlarmCode > 0 && !alarmCodes.Contains(st.TimeoutAlarmCode))
                    warn("VAL_STEP_ALARM", path, $"스텝 '{st.Id}'의 시간 초과 알람 {st.TimeoutAlarmCode}가 알람 표에 없습니다.");
                if (st.Transitions.Count == 0)
                    warn("VAL_DEAD_END", path, $"스텝 '{st.Id}'에서 나가는 연결이 없어 여기서 멈춥니다.");

                foreach (var tr in st.Transitions)
                {
                    CheckExpression(tr.Condition, project, path, $"스텝 '{st.Id}' → '{tr.ToStateId}' 조건", "이름 오타이면 조건이 항상 거짓이 되어 여기서 멈춥니다.", error, warn);
                    if (!stateSet.Contains(tr.ToStateId)) error("VAL_BAD_TRANSITION", path, $"전이 대상 상태 '{tr.ToStateId}'가 존재하지 않습니다.");
                }
            }

            // 초기 스텝에서 실제로 따라갈 수 있는 스텝만 도달 가능으로 본다 (외딴 고리도 찾아낸다)
            var byId = unit.States.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { unit.InitialStateId };
            var queue = new Queue<string>(reachable);
            while (queue.TryDequeue(out var id))
            {
                if (!byId.TryGetValue(id, out var st)) continue;
                foreach (var tr in st.Transitions) if (reachable.Add(tr.ToStateId)) queue.Enqueue(tr.ToStateId);
            }
            foreach (var st in unit.States.Where(st => !reachable.Contains(st.Id)))
            {
                warn("VAL_UNREACHABLE_STATE", $"{upath}.{st.Id}", $"상태 노드 '{st.Id}'로 진입하는 전이 경로가 없습니다.");
            }
        }

        if (project.Units.Count > 0 && !project.Units.Any(u => u.States.Any(st => st.NodeType.Equals("CycleComplete", StringComparison.OrdinalIgnoreCase))))
        {
            warn("VAL_NO_CYCLE_COMPLETE", "units", "사이클 완료 스텝이 하나도 없습니다. 생산 수량이 올라가지 않고 목표 수량에서 멈추지도 않습니다.");
        }
    }

    private static bool IsOneOf(string value, params string[] options) => options.Contains(value, StringComparer.OrdinalIgnoreCase);

    /// <summary>실장비 통신을 지원하는 프로토콜 하나: 주소 검사와 화면에 보여 줄 예시. 주소는 비교할 수 있는 표준형으로 바꿔 돌려준다.</summary>
    private sealed record RealIoProtocol(
        string Name,
        Func<string, string, string?> NormalizeIo,
        Func<string, bool, bool> IsRegister,
        string DigitalHint,
        string AnalogHint,
        string RegisterHint,
        bool OutputsOwnWholeWord = false);

    private static bool Matches(string text, string pattern) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool NumberUpTo(string text, int max) =>
        int.TryParse(text[(text.IndexOf(':') + 1)..], out var n) && n <= max;

    private static readonly RealIoProtocol ModbusIo = new("Modbus TCP",
        (dir, addr) => dir switch
        {
            "DI" when Matches(addr, @"^(DI|COIL):\d{1,5}$") && NumberUpTo(addr, 65535) => addr.ToUpperInvariant(),
            "DO" when Matches(addr, @"^COIL:\d{1,5}$") && NumberUpTo(addr, 65535) => addr.ToUpperInvariant(),
            "AI" when Matches(addr, @"^(HR|IR):\d{1,5}$") && NumberUpTo(addr, 65535) => addr.ToUpperInvariant(),
            "AO" when Matches(addr, @"^HR:\d{1,5}$") && NumberUpTo(addr, 65535) => addr.ToUpperInvariant(),
            _ => null
        },
        (addr, write) => Matches(addr, write ? @"^HR:\d{1,5}$" : @"^(HR|IR):\d{1,5}$") && NumberUpTo(addr, 65534),
        "입력 DI:0 / COIL:12, 출력 COIL:12", "입력 IR:0 / HR:10, 출력 HR:10(보유 레지스터)", "목표는 HR:번호(보유 레지스터), 현재 위치는 HR:번호 또는 IR:번호");

    private static readonly RealIoProtocol MelsecIo = new("MELSEC MC 3E",
        (dir, addr) => Matches(addr, dir switch
        {
            "DI" => @"^(X|Y|M|L|B):(0X[0-9A-F]+|\d{1,7})$",
            "DO" => @"^(Y|M|L|B):(0X[0-9A-F]+|\d{1,7})$",
            _ => @"^(D|W|ZR):(0X[0-9A-F]+|\d{1,7})$"
        }) ? addr.ToUpperInvariant() : null,
        (addr, _) => Matches(addr, @"^(D|W|ZR):(0X[0-9A-F]+|\d{1,7})$"),
        "입력 X/Y/M/L/B:번호, 출력 Y/M/L/B:번호", "D/W/ZR:번호", "D:번호 / W:번호");

    private static readonly RealIoProtocol SiemensIo = new("Siemens S7",
        (dir, addr) => (dir is "DI" or "DO" ? PlcAddress.TryParseS7Bit(addr, out var a) : PlcAddress.TryParseS7Word(addr, out a))
                       && (dir is "DI" or "AI" || a.IsWritable) ? a.ToString() : null,
        (addr, write) => PlcAddress.TryParseS7DoubleWord(addr, out var a) && (!write || a.IsWritable),
        "DB10.DBX0.0, M10.3, I0.0, Q0.0", "DB10.DBW4, MW20, IW64, QW80", "DB10.DBD8 또는 MD20 (DINT)");

    private static readonly RealIoProtocol XgtIo = new("LS XGT FEnet",
        (dir, addr) => (dir is "DI" or "DO" ? PlcAddress.TryParseXgtBit(addr, out var a) : PlcAddress.TryParseXgtWord(addr, out a))
                       && (dir is "DI" or "AI" || a.IsWritable) ? a.ToString() : null,
        (addr, write) => PlcAddress.TryParseXgtDoubleWord(addr, out var a) && (!write || a.IsWritable),
        "M0010A(워드 10, 비트 A), D100.0, %MX160", "D100, M0010, %DW100", "D100 또는 %DD50 (두 워드)", OutputsOwnWholeWord: true);

    public const string SupportedRealProtocols = "Modbus TCP, MELSEC MC 3E, Siemens S7, LS XGT FEnet";

    private static RealIoProtocol? FindRealIoProtocol(string? protocol) =>
        (protocol ?? "").Trim().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "modbustcp" or "modbus" => ModbusIo,
            "melsecmc3e" or "melsec" or "mc3e" => MelsecIo,
            "siemenss7" or "s7" => SiemensIo,
            "lsxgtfenet" or "xgt" or "lsxgt" => XgtIo,
            _ => null
        };

    /// <summary>
    /// 실장비 모드(equipment.plantMode=Real) 검사: 매핑되지 않은 입력은 늘 OFF/0, 출력은 아무 데도 나가지 않으므로
    /// 모든 DI/DO/AI/AO가 실장비 입출력 드라이버와 올바른 주소에 연결되어 있어야 한다.
    /// </summary>
    private static void ValidateRealPlantIo(EquipmentProject project, List<ValidationIssue> issues)
    {
        if (!string.Equals(project.Equipment.PlantMode, "Real", StringComparison.OrdinalIgnoreCase)) return;

        var drivers = project.FieldDrivers.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        var usedOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // LS XGT: 출력이 들어 있는 워드는 PC가 통째로 쓴다
        var wordOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var wordInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var io in project.IoPoints.Where(p => p.Direction is "DI" or "DO" or "AI" or "AO"))
        {
            var path = $"ioPoints.{io.Id}";
            if (string.IsNullOrWhiteSpace(io.DriverId) || string.IsNullOrWhiteSpace(io.Address))
            {
                issues.Add(new("Error", "VAL_REAL_IO_UNMAPPED", path, $"실장비 모드인데 '{io.Id}'에 통신 드라이버·주소가 없습니다. 이대로면 {(io.Direction is "DI" or "AI" ? "입력이 항상 OFF/0" : "출력이 장비로 나가지 않습니다")}."));
                continue;
            }
            if (!drivers.TryGetValue(io.DriverId, out var drv))
            {
                issues.Add(new("Error", "VAL_REAL_IO_DRIVER", path, $"'{io.Id}'의 드라이버 '{io.DriverId}'가 fieldDrivers에 없습니다."));
                continue;
            }
            if (FindRealIoProtocol(drv.Protocol) is not { } protocol)
            {
                issues.Add(new("Error", "VAL_REAL_IO_PROTOCOL", path, $"'{io.Id}'의 드라이버 '{drv.Id}'({drv.Protocol})는 아직 실장비 입출력을 지원하지 않습니다. 현재 지원: {SupportedRealProtocols}."));
                continue;
            }
            if (!drv.Enabled || drv.UseLoopbackSimulation)
            {
                issues.Add(new("Error", "VAL_REAL_IO_LOOPBACK", path, $"'{io.Id}'의 드라이버 '{drv.Id}'가 꺼져 있거나 루프백(가상) 모드입니다. enabled=true, useLoopbackSimulation=false 로 바꾸세요."));
                continue;
            }
            if (protocol.NormalizeIo(io.Direction, io.Address.Trim()) is not { } addr)
            {
                issues.Add(new("Error", "VAL_REAL_IO_ADDRESS", path, $"'{io.Id}'({io.Direction})의 {protocol.Name} 주소 '{io.Address}'가 올바르지 않습니다 (예: {(io.Direction is "DI" or "DO" ? protocol.DigitalHint : protocol.AnalogHint)})."));
                continue;
            }
            if (protocol.OutputsOwnWholeWord && io.Direction is "DI" or "DO" && PlcAddress.TryParseXgtBit(io.Address, out var xgtBit))
            {
                (io.Direction == "DO" ? wordOutputs : wordInputs).TryAdd($"{drv.Id}/{xgtBit.Area}{xgtBit.Byte / 2}", io.Id);
            }

            if (io.Direction is "DO" or "AO")
            {
                var key = $"{drv.Id}/{addr}";
                if (usedOutputs.TryGetValue(key, out var other))
                {
                    issues.Add(new("Error", "VAL_REAL_IO_DUP_OUTPUT", path, $"출력 '{io.Id}'와 '{other}'가 같은 주소 {drv.Id} {addr}에 연결되어 있습니다."));
                }
                else usedOutputs[key] = io.Id;
            }
        }

        void Heartbeat(string? id, string dir, string label)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            if (!project.IoPoints.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && p.Direction == dir))
                issues.Add(new("Error", "VAL_HEARTBEAT", "equipment", $"{label} 신호 '{id}'가 {dir} I/O에 없습니다."));
        }
        Heartbeat(project.Equipment.HeartbeatDo, "DO", "PC 생존");
        Heartbeat(project.Equipment.PlcHeartbeatDi, "DI", "PLC 생존");

        foreach (var (word, input) in wordInputs)
        {
            if (!wordOutputs.TryGetValue(word, out var output)) continue;
            issues.Add(new("Error", "VAL_REAL_IO_SHARED_WORD", $"ioPoints.{input}",
                $"입력 '{input}'와 출력 '{output}'가 같은 워드({word})에 있습니다. LS XGT는 PC가 출력 워드 16비트를 통째로 쓰므로 PLC가 켠 입력 비트가 지워집니다. 출력은 PC 전용 워드로 옮기세요."));
        }

        var ioById = project.IoPoints.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var ax in project.Axes)
        {
            var path = $"axes.{ax.Id}.motion";
            var m = ax.Motion;
            if (m is null)
            {
                issues.Add(new("Warning", "VAL_REAL_AXIS_NO_MOTION", $"axes.{ax.Id}",
                    $"실장비 모드인데 축 '{ax.Id}'에 위치결정 연결(motion)이 없습니다. 원점 복귀·이동 명령을 PLC로 보낼 수 없어 [원점 초기화]가 거부됩니다."));
                continue;
            }
            if (!drivers.TryGetValue(m.DriverId ?? "", out var md) || FindRealIoProtocol(md.Protocol) is null || !md.Enabled || md.UseLoopbackSimulation)
            {
                issues.Add(new("Error", "VAL_REAL_AXIS_DRIVER", path, $"축 '{ax.Id}'의 위치결정 드라이버 '{m.DriverId}'가 없거나, 켜진 실장비 드라이버({SupportedRealProtocols})가 아닙니다."));
            }
            void Sig(string? id, string dir, string label, bool required)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    if (required) issues.Add(new("Error", "VAL_REAL_AXIS_SIGNAL", path, $"축 '{ax.Id}': '{label}' 신호를 지정하세요."));
                    return;
                }
                if (!ioById.TryGetValue(id, out var io) || io.Direction != dir)
                    issues.Add(new("Error", "VAL_REAL_AXIS_SIGNAL", path, $"축 '{ax.Id}': '{label}' 신호 '{id}'가 {dir} I/O에 없습니다."));
            }
            Sig(m.HomeStartDo, "DO", "원점 시작", true);
            Sig(m.HomeDoneDi, "DI", "원점 완료", true);
            Sig(m.MoveStartDo, "DO", "이동 시작", true);
            Sig(m.BusyDi, "DI", "이동 중", true);
            Sig(m.StopDo, "DO", "축 정지", false);
            Sig(m.AlarmDi, "DI", "축 알람", false);

            var registers = FindRealIoProtocol(md?.Protocol) ?? ModbusIo;
            void Reg(string? text, string label, bool write, bool required)
            {
                if (string.IsNullOrWhiteSpace(text) && !required) return;
                if (!registers.IsRegister((text ?? "").Trim(), write))
                    issues.Add(new("Error", "VAL_REAL_AXIS_REGISTER", path, $"축 '{ax.Id}': {label} 레지스터 '{text}'가 {registers.Name} 형식이 아닙니다 ({registers.RegisterHint})."));
            }
            Reg(m.TargetPosRegister, "목표 위치", write: true, required: true);
            Reg(m.TargetVelRegister, "목표 속도", write: true, required: false);
            Reg(m.ActualPosRegister, "현재 위치", write: false, required: true);
            if (m.CountsPerUnit <= 0)
                issues.Add(new("Error", "VAL_REAL_AXIS_SCALE", path, $"축 '{ax.Id}': 단위당 값(countsPerUnit)은 0보다 커야 합니다."));
        }
        if (project.Axes.Count > 1 && project.Axes.Select(a => a.HomeOrder).Distinct().Count() == 1)
        {
            issues.Add(new("Warning", "VAL_REAL_HOME_ORDER", "axes",
                "모든 축의 원점 순서(homeOrder)가 같아 원점 초기화 때 동시에 움직입니다. 부딪칠 수 있는 축(보통 Z)은 더 작은 번호로 먼저 보내세요."));
        }
        foreach (var unit in project.Units)
        foreach (var st in unit.States.Where(x => x.Action?.Target?.Equals("VisionAlignCorrection", StringComparison.OrdinalIgnoreCase) == true))
        {
            issues.Add(new("Error", "VAL_REAL_SIM_VISION", $"units.{unit.Id}.states.{st.Id}",
                $"스텝 '{st.Id}'의 비전 정렬(VisionAlignCorrection)은 모의 영상으로 계산합니다. 실장비 모드에서는 쓸 수 없으니 스마트 카메라의 판정 신호(DI)를 읽는 스텝으로 바꾸세요."));
        }
        foreach (var drv in project.FieldDrivers.Where(d => d.Enabled && d.UseLoopbackSimulation))
        {
            issues.Add(new("Warning", "VAL_REAL_LOOPBACK_DRIVER", $"fieldDrivers.{drv.Id}",
                $"실장비 모드인데 드라이버 '{drv.Id}'가 루프백(가상) 모드입니다. 화면의 통신 상태가 실제와 다를 수 있습니다."));
        }
    }

    /// <summary>
    /// 조건식에서 프로젝트에 없는 이름을 찾는다. 해석은 실행 때와 같은 EquipmentExpression을 쓴다.
    /// (평가기는 모르는 이름이 있으면 식 전체를 거짓으로 처리하므로 저장 단계에서 알려 준다.)
    /// </summary>
    public static IReadOnlyList<string> FindUnknownSymbols(string? expression, EquipmentProject project)
    {
        var parsed = EquipmentExpression.Parse(expression);
        if (parsed.Root is null) return [];

        static HashSet<string> Set(IEnumerable<string> ids) => ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var io = Set(project.IoPoints.Select(x => x.Id));
        var signals = Set(project.HandshakeSignals.Select(x => x.Id));
        var cylinders = Set(project.Devices.Where(d => d.Kind.Equals("DoubleActingCylinder", StringComparison.OrdinalIgnoreCase)).Select(d => d.Id));
        var vacuums = Set(project.Devices.Where(d => d.Kind.Equals("VacuumPad", StringComparison.OrdinalIgnoreCase)).Select(d => d.Id));
        var recipeKeys = Set(project.Recipes.SelectMany(r => r.Parameters.Keys));
        AxisSpec? Axis(string id) => project.Axes.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

        var unknown = new List<string>();
        foreach (var leaf in EquipmentExpression.Leaves(parsed.Root))
        {
            if (leaf is InPosExpr inPos)
            {
                var ax = Axis(inPos.AxisId);
                if (ax is null) unknown.Add(inPos.AxisId);
                else if (!ax.Positions.Any(p => p.Id.Equals(inPos.PositionId, StringComparison.OrdinalIgnoreCase))) unknown.Add($"{inPos.AxisId}.{inPos.PositionId}");
                continue;
            }
            if (leaf is not SymbolExpr { Name: var name }) continue;
            if (EquipmentExpressionEvaluator.BuiltInSymbols.Contains(name, StringComparer.OrdinalIgnoreCase) || signals.Contains(name) || io.Contains(name)) continue;

            var dot = name.LastIndexOf('.');
            if (dot <= 0) { unknown.Add(name); continue; }
            var owner = name[..dot];
            var prop = name[(dot + 1)..];
            var known =
                owner.Equals("Recipe", StringComparison.OrdinalIgnoreCase) ? recipeKeys.Count == 0 || recipeKeys.Contains(prop) :
                owner.Equals("Signal", StringComparison.OrdinalIgnoreCase) ? signals.Contains(prop) :
                Axis(owner) is not null ? EquipmentExpressionEvaluator.AxisProperties.Contains(prop, StringComparer.OrdinalIgnoreCase) :
                cylinders.Contains(owner) ? IsOneOf(prop, "IsFwd", "IsBwd") :
                vacuums.Contains(owner) && IsOneOf(prop, "IsVacuumOk");
            if (!known)
            {
                var ownerExists = Axis(owner) is not null || cylinders.Contains(owner) || vacuums.Contains(owner) || IsOneOf(owner, "Recipe", "Signal");
                unknown.Add(ownerExists ? name : owner);
            }
        }
        return unknown.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<GeneratedSourceFile> GenerateCSharpFiles(EquipmentProject project)
    {
        var ns = $"FactoryBuilder.Generated.{SanitizeIdentifier(project.Equipment.Id)}";
        var files = new List<GeneratedSourceFile>
        {
            new($"{project.Equipment.Id}.Devices.g.cs", "csharp", GenerateDevicesClass(project, ns)),
            new($"{project.Equipment.Id}.Interlocks.g.cs", "csharp", GenerateInterlocksClass(project, ns))
        };

        foreach (var unit in project.Units)
        {
            files.Add(new($"{unit.Id}.Sequence.g.cs", "csharp", GenerateUnitSequenceClass(unit, ns)));
        }

        return files;
    }

    private static string GenerateDevicesClass(EquipmentProject project, string ns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine($"// Generated by FactoryBuilder Codegen v{project.SchemaVersion} — DO NOT EDIT DIRECTLY.");
        sb.AppendLine("// Extend custom equipment behavior via partial class files.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine();
        sb.AppendLine("using FactoryBuilder.Core.Devices;");
        sb.AppendLine("using FactoryBuilder.Core.Safety;");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
        sb.AppendLine($"public sealed partial class {SanitizeIdentifier(project.Equipment.Id)}Equipment");
        sb.AppendLine("{");
        sb.AppendLine("    private readonly EquipmentRuntimeContext _ctx;");
        sb.AppendLine();
        sb.AppendLine($"    public {SanitizeIdentifier(project.Equipment.Id)}Equipment(EquipmentRuntimeContext ctx)");
        sb.AppendLine("    {");
        sb.AppendLine("        _ctx = ctx;");
        sb.AppendLine("    }");
        sb.AppendLine();
        if (project.HandshakeSignals.Count > 0)
        {
            sb.AppendLine("    // --- Inter-Unit Handshake Signals ---");
            foreach (var sig in project.HandshakeSignals)
            {
                sb.AppendLine($"    /// <summary>{sig.Description}</summary>");
                sb.AppendLine($"    public bool {SanitizeIdentifier(sig.Id)}");
                sb.AppendLine("    {");
                sb.AppendLine($"        get => _ctx.ReadSignal(\"{sig.Id}\");");
                sb.AppendLine($"        set => _ctx.WriteSignal(\"{sig.Id}\", value);");
                sb.AppendLine("    }");
            }
            sb.AppendLine();
        }
        sb.AppendLine("    // --- Strongly-Typed Servo Axes ---");
        foreach (var ax in project.Axes)
        {
            sb.AppendLine($"    /// <summary>{ax.Name} [{ax.SoftLimitNeg} .. {ax.SoftLimitPos} {ax.Unit}]</summary>");
            sb.AppendLine($"    public ServoAxisDevice {SanitizeIdentifier(ax.Id)} => _ctx.Axes[\"{ax.Id}\"];");
        }
        sb.AppendLine();
        sb.AppendLine("    // --- Teaching Position Constants ---");
        foreach (var ax in project.Axes)
        {
            sb.AppendLine($"    public static class {SanitizeIdentifier(ax.Id)}Positions");
            sb.AppendLine("    {");
            foreach (var pos in ax.Positions)
            {
                sb.AppendLine($"        /// <summary>{pos.Description} ({pos.Target} {ax.Unit} @ {pos.Velocity} {ax.Unit}/s)</summary>");
                sb.AppendLine($"        public const string {SanitizeIdentifier(pos.Id)} = \"{pos.Id}\";");
            }
            sb.AppendLine("    }");
        }
        sb.AppendLine();
        sb.AppendLine("    // --- Composite Pneumatic & Vacuum Devices ---");
        foreach (var dev in project.Devices)
        {
            if (dev.Kind == "DoubleActingCylinder")
                sb.AppendLine($"    public DoubleActingCylinderDevice {SanitizeIdentifier(dev.Id)} => _ctx.Cylinders[\"{dev.Id}\"];");
            else if (dev.Kind == "VacuumPad")
                sb.AppendLine($"    public VacuumPadDevice {SanitizeIdentifier(dev.Id)} => _ctx.Vacuums[\"{dev.Id}\"];");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateInterlocksClass(EquipmentProject project, string ns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("// Defense-in-Depth Safety Interlock Matrix");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
        sb.AppendLine("public static class SafetyInterlockMatrix");
        sb.AppendLine("{");
        foreach (var rule in project.Interlocks)
        {
            sb.AppendLine($"    // [{rule.Id}] {rule.Name}");
            sb.AppendLine($"    // Target: {rule.TargetDeviceOrAxis} | Op: {rule.BlockedOperation} | EmergencyAbort: {rule.EmergencyAbort}");
            sb.AppendLine($"    public const string {SanitizeIdentifier(rule.Id)}_Guard = \"{rule.GuardExpression}\";");
            sb.AppendLine($"    public const int {SanitizeIdentifier(rule.Id)}_Alarm = {rule.AlarmCode};");
            sb.AppendLine();
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateUnitSequenceClass(UnitSpec unit, string ns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine($"// Unit FSM Definition: {unit.Name} ({unit.Id})");
        sb.AppendLine("// Implement custom hooks in a separate partial class file.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
        sb.AppendLine($"public partial class {SanitizeIdentifier(unit.Id)}Sequence");
        sb.AppendLine("{");
        sb.AppendLine($"    public enum StateId");
        sb.AppendLine("    {");
        foreach (var st in unit.States)
        {
            sb.AppendLine($"        {SanitizeIdentifier(st.Id)}, // {st.Name} ({st.NodeType})");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        foreach (var st in unit.States.Where(s => s.NodeType == "CustomScript"))
        {
            sb.AppendLine($"    // Custom Script Hook bound to state '{st.Id}': {st.Action.Target}");
            if (!string.IsNullOrWhiteSpace(st.Action.ScriptPreview))
            {
                foreach (var line in st.Action.ScriptPreview.Split('\n'))
                {
                    sb.AppendLine($"    //   {line.TrimEnd('\r')}");
                }
            }
            sb.AppendLine($"    partial void On{SanitizeIdentifier(st.Action.Target)}();");
            sb.AppendLine();
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string SanitizeIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "_Unnamed";
        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var s = new string(chars);
        return char.IsDigit(s[0]) ? "_" + s : s;
    }
}
