using System.Text;
using FactoryBuilder.Core.Models;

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

    public static List<ValidationIssue> Validate(EquipmentProject project)
    {
        var issues = new List<ValidationIssue>();

        var signalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sig in project.HandshakeSignals)
        {
            if (!signalIds.Add(sig.Id))
            {
                issues.Add(new("Error", "VAL_DUP_SIGNAL", $"handshakeSignals.{sig.Id}", $"중복된 핸드셰이크 신호 ID입니다: '{sig.Id}'"));
            }
        }

        var ioIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var diChannels = new HashSet<int>();
        var doChannels = new HashSet<int>();
        var aiChannels = new HashSet<int>();
        var aoChannels = new HashSet<int>();

        foreach (var io in project.IoPoints)
        {
            if (!ioIds.Add(io.Id))
            {
                issues.Add(new("Error", "VAL_DUP_IO_ID", $"ioPoints.{io.Id}", $"중복된 I/O 심볼 ID입니다: '{io.Id}'"));
            }
            if (io.Direction == "DI")
            {
                if (io.Channel is < 0 or >= 256) issues.Add(new("Error", "VAL_IO_RANGE", $"ioPoints.{io.Id}", $"DI 채널 {io.Channel}은 0~255 범위여야 합니다."));
                else if (!diChannels.Add(io.Channel)) issues.Add(new("Error", "VAL_DUP_DI_CH", $"ioPoints.{io.Id}", $"DI 채널 {io.Channel}번이 중복 할당되었습니다."));
            }
            else if (io.Direction == "DO")
            {
                if (io.Channel is < 0 or >= 256) issues.Add(new("Error", "VAL_IO_RANGE", $"ioPoints.{io.Id}", $"DO 채널 {io.Channel}은 0~255 범위여야 합니다."));
                else if (!doChannels.Add(io.Channel)) issues.Add(new("Error", "VAL_DUP_DO_CH", $"ioPoints.{io.Id}", $"DO 채널 {io.Channel}번이 중복 할당되었습니다."));
            }
            else if (io.Direction == "AI")
            {
                if (io.Channel is < 0 or >= 32) issues.Add(new("Error", "VAL_IO_RANGE", $"ioPoints.{io.Id}", $"AI 채널 {io.Channel}은 0~31 범위여야 합니다."));
                else if (!aiChannels.Add(io.Channel)) issues.Add(new("Error", "VAL_DUP_AI_CH", $"ioPoints.{io.Id}", $"AI 채널 {io.Channel}번이 중복 할당되었습니다."));
            }
            else if (io.Direction == "AO")
            {
                if (io.Channel is < 0 or >= 32) issues.Add(new("Error", "VAL_IO_RANGE", $"ioPoints.{io.Id}", $"AO 채널 {io.Channel}은 0~31 범위여야 합니다."));
                else if (!aoChannels.Add(io.Channel)) issues.Add(new("Error", "VAL_DUP_AO_CH", $"ioPoints.{io.Id}", $"AO 채널 {io.Channel}번이 중복 할당되었습니다."));
            }
        }

        var axisIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ax in project.Axes)
        {
            if (!axisIds.Add(ax.Id))
            {
                issues.Add(new("Error", "VAL_DUP_AXIS", $"axes.{ax.Id}", $"중복된 서보축 ID입니다: '{ax.Id}'"));
            }
            if (ax.SoftLimitNeg >= ax.SoftLimitPos)
            {
                issues.Add(new("Error", "VAL_AXIS_LIMIT", $"axes.{ax.Id}", $"SoftLimitNeg({ax.SoftLimitNeg})는 SoftLimitPos({ax.SoftLimitPos})보다 작아야 합니다."));
            }
        }

        foreach (var dev in project.Devices)
        {
            foreach (var (role, ioSym) in dev.Bindings)
            {
                if (!ioIds.Contains(ioSym))
                {
                    issues.Add(new("Error", "VAL_MISSING_BINDING", $"devices.{dev.Id}.{role}", $"디바이스 '{dev.Id}'에 연결된 I/O '{ioSym}'가 정의되지 않았습니다."));
                }
            }
        }

        var alarmCodes = project.Alarms.Select(a => a.Code).ToHashSet();
        foreach (var intlk in project.Interlocks)
        {
            if (!alarmCodes.Contains(intlk.AlarmCode))
            {
                issues.Add(new("Warning", "VAL_INTLK_ALARM", $"interlocks.{intlk.Id}", $"인터락 알람 코드 {intlk.AlarmCode}가 알람 테이블에 없습니다."));
            }
            foreach (var bad in FindUnknownSymbols(intlk.GuardExpression, project))
            {
                issues.Add(new("Warning", "VAL_EXPR_SYMBOL", $"interlocks.{intlk.Id}", $"인터락 조건 '{intlk.GuardExpression}'의 '{bad}'를 찾을 수 없습니다. 이름 오타이면 조건이 항상 거짓이 됩니다."));
            }
        }
        if (!project.Interlocks.Any(i => i.EmergencyAbort))
        {
            issues.Add(new("Warning", "VAL_NO_ESTOP_INTERLOCK", "interlocks",
                "비상정지 감시 인터락(EmergencyAbort)이 없습니다. EMO·안전문 입력을 감시하는 규칙이 없으면 비상정지 해제 시 원인을 확인할 수 없습니다."));
        }

        ValidateRealPlantIo(project, issues);

        var axesById = project.Axes.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var deviceKinds = project.Devices.ToDictionary(d => d.Id, d => d.Kind, StringComparer.OrdinalIgnoreCase);

        var unitIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in project.Units)
        {
            if (!unitIds.Add(unit.Id))
            {
                issues.Add(new("Error", "VAL_DUP_UNIT", $"units.{unit.Id}", $"중복된 유닛 ID입니다: '{unit.Id}'"));
            }

            var stateSet = unit.States.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!stateSet.Contains(unit.InitialStateId))
            {
                issues.Add(new("Error", "VAL_INIT_STATE", $"units.{unit.Id}", $"초기 상태 '{unit.InitialStateId}'가 유닛 상태 목록에 존재하지 않습니다."));
            }

            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { unit.InitialStateId };
            foreach (var st in unit.States)
            {
                if (st.Action.Command == "SetSignal" && !signalIds.Contains(st.Action.Target ?? ""))
                {
                    issues.Add(new("Error", "VAL_MISSING_SIGNAL", $"units.{unit.Id}.{st.Id}", $"존재하지 않는 핸드셰이크 신호 '{st.Action.Target}'를 참조합니다."));
                }

                // 스텝 동작 대상: 이름이 틀리면 실행 시점에야 거부되어 시퀀스가 멈춘다
                var path = $"units.{unit.Id}.{st.Id}";
                switch (st.Action.Command)
                {
                    case "MoveAxisNamed":
                        if (!axesById.TryGetValue(st.Action.Target ?? "", out var ax))
                            issues.Add(new("Error", "VAL_MISSING_AXIS", path, $"스텝 '{st.Id}': 축 '{st.Action.Target}'가 없습니다."));
                        else if (!ax.Positions.Any(p => p.Id.Equals(st.Action.Argument, StringComparison.OrdinalIgnoreCase)))
                            issues.Add(new("Error", "VAL_MISSING_POSITION", path, $"스텝 '{st.Id}': 축 '{ax.Id}'에 포지션 '{st.Action.Argument}'가 없습니다."));
                        break;
                    case "CylinderActuate":
                        if (!deviceKinds.TryGetValue(st.Action.Target ?? "", out var ck) || !ck.Contains("Cylinder", StringComparison.OrdinalIgnoreCase))
                            issues.Add(new("Error", "VAL_MISSING_DEVICE", path, $"스텝 '{st.Id}': 실린더 '{st.Action.Target}'가 없습니다."));
                        break;
                    case "VacuumActuate":
                        if (!deviceKinds.TryGetValue(st.Action.Target ?? "", out var vk) || !vk.Contains("Vacuum", StringComparison.OrdinalIgnoreCase))
                            issues.Add(new("Error", "VAL_MISSING_DEVICE", path, $"스텝 '{st.Id}': 진공 패드 '{st.Action.Target}'가 없습니다."));
                        break;
                }

                foreach (var tr in st.Transitions)
                {
                    foreach (var bad in FindUnknownSymbols(tr.Condition, project))
                    {
                        issues.Add(new("Warning", "VAL_EXPR_SYMBOL", path, $"스텝 '{st.Id}' → '{tr.ToStateId}' 조건의 '{bad}'를 찾을 수 없습니다. 이름 오타이면 조건이 항상 거짓이 되어 여기서 멈춥니다."));
                    }
                    if (!stateSet.Contains(tr.ToStateId))
                    {
                        issues.Add(new("Error", "VAL_BAD_TRANSITION", $"units.{unit.Id}.{st.Id}", $"전이 대상 상태 '{tr.ToStateId}'가 존재하지 않습니다."));
                    }
                    else
                    {
                        reachable.Add(tr.ToStateId);
                    }
                }
            }

            foreach (var st in unit.States)
            {
                if (!reachable.Contains(st.Id))
                {
                    issues.Add(new("Warning", "VAL_UNREACHABLE_STATE", $"units.{unit.Id}.{st.Id}", $"상태 노드 '{st.Id}'로 진입하는 전이 경로가 없습니다."));
                }
            }
        }

        return issues;
    }

    // 실장비 입출력을 지원하는 드라이버 (FactoryBuilder.Drivers IRealIoDriver 구현)
    private static readonly HashSet<string> ModbusProtocols = new(StringComparer.OrdinalIgnoreCase) { "ModbusTcp", "Modbus", "modbus-tcp" };
    private static readonly HashSet<string> MelsecProtocols = new(StringComparer.OrdinalIgnoreCase) { "MelsecMc3E", "Melsec", "MC3E", "melsec-mc3e" };
    private static bool IsRealIoProtocol(string? p) => !string.IsNullOrWhiteSpace(p) && (ModbusProtocols.Contains(p) || MelsecProtocols.Contains(p));
    private static bool IsMelsecProtocol(string? p) => !string.IsNullOrWhiteSpace(p) && MelsecProtocols.Contains(p);

    /// <summary>
    /// 실장비 모드(equipment.plantMode=Real) 검사: 매핑되지 않은 입력은 늘 OFF/0, 출력은 아무 데도 나가지 않으므로
    /// 모든 DI/DO/AI/AO가 실장비 입출력 드라이버(Modbus TCP / MELSEC MC 3E)와 올바른 주소에 연결되어 있어야 한다.
    /// </summary>
    private static void ValidateRealPlantIo(EquipmentProject project, List<ValidationIssue> issues)
    {
        if (!string.Equals(project.Equipment.PlantMode, "Real", StringComparison.OrdinalIgnoreCase)) return;

        var drivers = project.FieldDrivers.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        var usedOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
            if (!IsRealIoProtocol(drv.Protocol))
            {
                issues.Add(new("Error", "VAL_REAL_IO_PROTOCOL", path, $"'{io.Id}'의 드라이버 '{drv.Id}'({drv.Protocol})는 아직 실장비 입출력을 지원하지 않습니다. 현재 지원: Modbus TCP, MELSEC MC 3E."));
                continue;
            }
            if (!drv.Enabled || drv.UseLoopbackSimulation)
            {
                issues.Add(new("Error", "VAL_REAL_IO_LOOPBACK", path, $"'{io.Id}'의 드라이버 '{drv.Id}'가 꺼져 있거나 루프백(가상) 모드입니다. enabled=true, useLoopbackSimulation=false 로 바꾸세요."));
                continue;
            }
            var addr = io.Address.Trim().ToUpperInvariant();
            if (IsMelsecProtocol(drv.Protocol))
            {
                var okAddr = io.Direction switch
                {
                    "DI" => System.Text.RegularExpressions.Regex.IsMatch(addr, @"^(X|Y|M|L|B):(0X[0-9A-F]+|\d{1,7})$"),
                    "DO" => System.Text.RegularExpressions.Regex.IsMatch(addr, @"^(Y|M|L|B):(0X[0-9A-F]+|\d{1,7})$"),
                    "AI" or "AO" => System.Text.RegularExpressions.Regex.IsMatch(addr, @"^(D|W|ZR):(0X[0-9A-F]+|\d{1,7})$"),
                    _ => false
                };
                if (!okAddr)
                {
                    issues.Add(new("Error", "VAL_REAL_IO_ADDRESS", path, $"'{io.Id}'({io.Direction})의 MELSEC 3E 주소 '{io.Address}'가 올바르지 않습니다 (디지털: X/Y/M/L/B:n, 아날로그: D/W/ZR:n)."));
                    continue;
                }
            }
            else
            {
                if (io.Direction is "DI" or "DO")
                {
                    var m = System.Text.RegularExpressions.Regex.Match(addr, @"^(DI|COIL):(\d{1,5})$");
                    if (!m.Success || int.Parse(m.Groups[2].Value) > 65535)
                    {
                        issues.Add(new("Error", "VAL_REAL_IO_ADDRESS", path, $"'{io.Id}'의 Modbus 주소 '{io.Address}'가 올바르지 않습니다 (예: DI:0, COIL:12)."));
                        continue;
                    }
                    if (io.Direction == "DO" && m.Groups[1].Value != "COIL")
                    {
                        issues.Add(new("Error", "VAL_REAL_IO_ADDRESS", path, $"출력 '{io.Id}'는 COIL 주소여야 합니다."));
                        continue;
                    }
                }
                else
                {
                    var m = System.Text.RegularExpressions.Regex.Match(addr, @"^(HR|IR):(\d{1,5})$");
                    if (!m.Success || int.Parse(m.Groups[2].Value) > 65535)
                    {
                        issues.Add(new("Error", "VAL_REAL_IO_ADDRESS", path, $"아날로그 '{io.Id}'의 Modbus 주소 '{io.Address}'가 올바르지 않습니다 (예: IR:0, HR:10)."));
                        continue;
                    }
                    if (io.Direction == "AO" && m.Groups[1].Value != "HR")
                    {
                        issues.Add(new("Error", "VAL_REAL_IO_ADDRESS", path, $"아날로그 출력 '{io.Id}'는 보유 레지스터(HR) 주소여야 합니다."));
                        continue;
                    }
                }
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
            if (!drivers.TryGetValue(m.DriverId ?? "", out var md) || !IsRealIoProtocol(md.Protocol) || !md.Enabled || md.UseLoopbackSimulation)
            {
                issues.Add(new("Error", "VAL_REAL_AXIS_DRIVER", path, $"축 '{ax.Id}'의 위치결정 드라이버 '{m.DriverId}'가 없거나, 켜진 실장비 드라이버(Modbus TCP / MELSEC MC 3E)가 아닙니다."));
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

            var isMelsec = md is not null && IsMelsecProtocol(md.Protocol);
            var writeRegPattern = isMelsec ? @"^(D|W|ZR):(0X[0-9A-F]+|\d{1,7})$" : @"^HR:\d{1,5}$";
            var readRegPattern = isMelsec ? @"^(D|W|ZR):(0X[0-9A-F]+|\d{1,7})$" : @"^(HR|IR):\d{1,5}$";
            var writeHint = isMelsec ? "D:번호 / W:번호" : "HR:번호(보유 레지스터)";
            var readHint = isMelsec ? "D:번호 / W:번호" : "HR:번호 또는 IR:번호";

            if (!System.Text.RegularExpressions.Regex.IsMatch((m.TargetPosRegister ?? "").Trim(), writeRegPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                issues.Add(new("Error", "VAL_REAL_AXIS_REGISTER", path, $"축 '{ax.Id}': 목표 위치 레지스터 '{m.TargetPosRegister}'는 {writeHint}여야 합니다."));
            if (!string.IsNullOrWhiteSpace(m.TargetVelRegister) &&
                !System.Text.RegularExpressions.Regex.IsMatch(m.TargetVelRegister.Trim(), writeRegPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                issues.Add(new("Error", "VAL_REAL_AXIS_REGISTER", path, $"축 '{ax.Id}': 목표 속도 레지스터 '{m.TargetVelRegister}'는 {writeHint}여야 합니다."));
            if (!System.Text.RegularExpressions.Regex.IsMatch((m.ActualPosRegister ?? "").Trim(), readRegPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                issues.Add(new("Error", "VAL_REAL_AXIS_REGISTER", path, $"축 '{ax.Id}': 현재 위치 레지스터 '{m.ActualPosRegister}'는 {readHint}여야 합니다."));
            if (m.CountsPerUnit <= 0)
                issues.Add(new("Error", "VAL_REAL_AXIS_SCALE", path, $"축 '{ax.Id}': 단위당 값(countsPerUnit)은 0보다 커야 합니다."));
        }
        foreach (var drv in project.FieldDrivers.Where(d => d.Enabled && d.UseLoopbackSimulation))
        {
            issues.Add(new("Warning", "VAL_REAL_LOOPBACK_DRIVER", $"fieldDrivers.{drv.Id}",
                $"실장비 모드인데 드라이버 '{drv.Id}'가 루프백(가상) 모드입니다. 화면의 통신 상태가 실제와 다를 수 있습니다."));
        }
    }

    /// <summary>
    /// 조건식에서 프로젝트에 없는 이름을 찾는다. 문법은
    /// FactoryBuilder.Core/Safety/InterlockAndExpressionEngine.cs EquipmentExpressionEvaluator 와 같다.
    /// (평가기는 모르는 이름을 조용히 false/0 으로 처리하므로 저장 단계에서 알려 준다.)
    /// </summary>
    public static IReadOnlyList<string> FindUnknownSymbols(string? expression, EquipmentProject project)
    {
        var unknown = new List<string>();
        if (string.IsNullOrWhiteSpace(expression)) return unknown;

        var io = project.IoPoints.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var signals = project.HandshakeSignals.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var axes = project.Axes.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var devices = project.Devices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recipeKeys = project.Recipes.SelectMany(r => r.Parameters.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] keywords = ["true", "false", "StepDwellCompleted", "CustomHookCompleted"];
        string[] ops = ["<=", ">=", "==", "!=", "<", ">"];

        void CheckValueToken(string token)
        {
            token = token.Trim();
            if (token.Length == 0 || double.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) return;
            if (token.EndsWith(".ActualPos", StringComparison.OrdinalIgnoreCase))
            {
                var axId = token[..^10].Trim();
                if (!axes.ContainsKey(axId)) unknown.Add(axId);
                return;
            }
            if (token.StartsWith("Recipe.", StringComparison.OrdinalIgnoreCase))
            {
                // 목표 수량처럼 레시피에 없어도 기본값이 쓰이는 키가 있어 레시피 키는 경고하지 않는다
                if (recipeKeys.Count > 0 && !recipeKeys.Contains(token[7..].Trim())) unknown.Add(token);
                return;
            }
            var sym = token.StartsWith("Signal.", StringComparison.OrdinalIgnoreCase) ? token[7..].Trim() : token;
            if (!signals.Contains(sym) && !io.Contains(sym)) unknown.Add(token);
        }

        void CheckAtom(string atom)
        {
            atom = atom.Trim();
            while (atom.StartsWith('!')) atom = atom[1..].Trim();
            if (atom.Length == 0 || keywords.Any(k => k.Equals(atom, StringComparison.OrdinalIgnoreCase))) return;

            var inPos = atom.IndexOf(".InPos(", StringComparison.OrdinalIgnoreCase);
            if (inPos > 0 && atom.EndsWith(')'))
            {
                var axId = atom[..inPos].Trim();
                var posId = atom[(inPos + 7)..^1].Trim();
                if (!axes.TryGetValue(axId, out var ax)) unknown.Add(axId);
                else if (!ax.Positions.Any(p => p.Id.Equals(posId, StringComparison.OrdinalIgnoreCase))) unknown.Add($"{axId}.{posId}");
                return;
            }
            foreach (var suffix in new[] { ".IsFwd", ".IsBwd", ".IsVacuumOk" })
            {
                if (atom.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    var devId = atom[..^suffix.Length].Trim();
                    if (!devices.Contains(devId)) unknown.Add(devId);
                    return;
                }
            }
            foreach (var op in ops)
            {
                var idx = atom.IndexOf(op, StringComparison.Ordinal);
                if (idx > 0)
                {
                    CheckValueToken(atom[..idx]);
                    CheckValueToken(atom[(idx + op.Length)..]);
                    return;
                }
            }
            CheckValueToken(atom);
        }

        foreach (var orPart in expression.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        foreach (var andPart in orPart.Split("&&", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            CheckAtom(andPart);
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
