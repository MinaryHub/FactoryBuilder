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

        foreach (var io in project.IoPoints)
        {
            if (!ioIds.Add(io.Id))
            {
                issues.Add(new("Error", "VAL_DUP_IO_ID", $"ioPoints.{io.Id}", $"중복된 I/O 심볼 ID입니다: '{io.Id}'"));
            }
            if (io.Direction == "DI" && !diChannels.Add(io.Channel))
            {
                issues.Add(new("Error", "VAL_DUP_DI_CH", $"ioPoints.{io.Id}", $"DI 채널 {io.Channel}번이 중복 할당되었습니다."));
            }
            if (io.Direction == "DO" && !doChannels.Add(io.Channel))
            {
                issues.Add(new("Error", "VAL_DUP_DO_CH", $"ioPoints.{io.Id}", $"DO 채널 {io.Channel}번이 중복 할당되었습니다."));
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
        }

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
                if (st.Action.Command == "SetSignal" && !signalIds.Contains(st.Action.Target))
                {
                    issues.Add(new("Error", "VAL_MISSING_SIGNAL", $"units.{unit.Id}.{st.Id}", $"존재하지 않는 핸드셰이크 신호 '{st.Action.Target}'를 참조합니다."));
                }

                foreach (var tr in st.Transitions)
                {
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
