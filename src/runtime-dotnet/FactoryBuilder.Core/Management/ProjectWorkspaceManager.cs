using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Management;

public sealed record ProjectEntrySummary(
    string ProjectKey,
    string Slug,
    string Source, // "project" | "template"
    string EquipmentId,
    string Name,
    string Domain,
    int UnitCount,
    int AxisCount,
    int IoCount,
    int DriverCount,
    DateTime LastModifiedUtc,
    long FileSizeBytes,
    bool IsActive);

public sealed class ProjectWorkspaceManager
{
    private readonly string _projectsRoot;
    private readonly string _templatesRoot;

    public string ProjectsRoot => _projectsRoot;
    public string TemplatesRoot => _templatesRoot;

    public ProjectWorkspaceManager(string projectsRoot, string templatesRoot)
    {
        _projectsRoot = projectsRoot;
        _templatesRoot = templatesRoot;
        Directory.CreateDirectory(_projectsRoot);
    }

    public static string SanitizeSlug(string? raw, string fallback = "custom-equipment-01")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var trimmed = raw.Trim().ToLowerInvariant();
        var sb = new StringBuilder(trimmed.Length);
        var prevDash = false;
        foreach (var ch in trimmed)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')
            {
                sb.Append(ch);
                prevDash = false;
            }
            else
            {
                if (!prevDash && sb.Length > 0)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
        }

        var result = sb.ToString().Trim('-', '_');
        if (result.Length == 0) return fallback;
        return result.Length > 64 ? result[..64].TrimEnd('-', '_') : result;
    }

    public static string SanitizeEquipmentId(string? raw, string fallback = "CustomEquip_01")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var cleaned = Regex.Replace(raw.Trim(), @"[^a-zA-Z0-9_]", "_");
        cleaned = Regex.Replace(cleaned, @"_+", "_").Trim('_');
        if (cleaned.Length == 0) return fallback;
        if (char.IsDigit(cleaned[0])) cleaned = "EQ_" + cleaned;
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    public IReadOnlyList<ProjectEntrySummary> ListAll(string activeKey)
    {
        var items = new List<ProjectEntrySummary>();
        ScanDirectory(_projectsRoot, "project", activeKey, items);
        ScanDirectory(_templatesRoot, "template", activeKey, items);
        return items
            .OrderBy(i => i.Source == "project" ? 0 : 1)
            .ThenByDescending(i => i.Source == "project" ? i.LastModifiedUtc : DateTime.MinValue)
            .ThenBy(i => i.Slug, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanDirectory(string rootDir, string source, string activeKey, List<ProjectEntrySummary> target)
    {
        if (!Directory.Exists(rootDir)) return;
        foreach (var dir in Directory.GetDirectories(rootDir))
        {
            var slug = Path.GetFileName(dir);
            var filePath = Path.Combine(dir, "project.json");
            if (!File.Exists(filePath)) continue;
            try
            {
                var proj = EquipmentProject.LoadFromFile(filePath);
                var fi = new FileInfo(filePath);
                var key = $"{source}:{slug}";
                target.Add(new ProjectEntrySummary(
                    key,
                    slug,
                    source,
                    proj.Equipment.Id,
                    proj.Equipment.Name,
                    proj.Equipment.Domain,
                    proj.Units.Count,
                    proj.Axes.Count,
                    proj.IoPoints.Count,
                    proj.FieldDrivers.Count,
                    fi.LastWriteTimeUtc,
                    fi.Length,
                    string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase)));
            }
            catch
            {
                // Skip unreadable project folders
            }
        }
    }

    public bool TryResolvePath(string projectKeyOrSlug, out string source, out string slug, out string filePath)
    {
        source = "project";
        slug = "";
        filePath = "";
        if (string.IsNullOrWhiteSpace(projectKeyOrSlug)) return false;

        var raw = projectKeyOrSlug.Trim();
        if (raw.StartsWith("template:", StringComparison.OrdinalIgnoreCase))
        {
            source = "template";
            slug = SanitizeSlug(raw["template:".Length..], "");
            if (string.IsNullOrEmpty(slug)) return false;
            filePath = Path.Combine(_templatesRoot, slug, "project.json");
            return File.Exists(filePath);
        }

        if (raw.StartsWith("project:", StringComparison.OrdinalIgnoreCase))
        {
            source = "project";
            slug = SanitizeSlug(raw["project:".Length..], "");
            if (string.IsNullOrEmpty(slug)) return false;
            filePath = Path.Combine(_projectsRoot, slug, "project.json");
            return File.Exists(filePath);
        }

        var candidateSlug = SanitizeSlug(raw, "");
        if (string.IsNullOrEmpty(candidateSlug)) return false;

        var userPath = Path.Combine(_projectsRoot, candidateSlug, "project.json");
        if (File.Exists(userPath))
        {
            source = "project";
            slug = candidateSlug;
            filePath = userPath;
            return true;
        }

        var tplPath = Path.Combine(_templatesRoot, candidateSlug, "project.json");
        if (File.Exists(tplPath))
        {
            source = "template";
            slug = candidateSlug;
            filePath = tplPath;
            return true;
        }

        return false;
    }

    public string GetUserProjectFilePath(string slug)
    {
        var safeSlug = SanitizeSlug(slug);
        var dir = Path.Combine(_projectsRoot, safeSlug);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "project.json");
    }

    public bool UserProjectExists(string slug)
    {
        var safeSlug = SanitizeSlug(slug, "");
        if (string.IsNullOrEmpty(safeSlug)) return false;
        return File.Exists(Path.Combine(_projectsRoot, safeSlug, "project.json"));
    }

    public static EquipmentProject CloneProject(EquipmentProject sourceProject, string? newEquipmentId = null, string? newName = null, string? newDomain = null)
    {
        var json = JsonSerializer.Serialize(sourceProject, EquipmentProject.JsonOptions);
        var copy = JsonSerializer.Deserialize<EquipmentProject>(json, EquipmentProject.JsonOptions)
                   ?? throw new InvalidOperationException("Failed to clone EquipmentProject.");
        if (!string.IsNullOrWhiteSpace(newEquipmentId))
        {
            copy.Equipment.Id = SanitizeEquipmentId(newEquipmentId, copy.Equipment.Id);
        }
        if (!string.IsNullOrWhiteSpace(newName))
        {
            copy.Equipment.Name = newName.Trim();
        }
        if (!string.IsNullOrWhiteSpace(newDomain))
        {
            copy.Equipment.Domain = newDomain.Trim();
        }
        return copy;
    }

    public bool DeleteUserProject(string slug, out string message)
    {
        var safeSlug = SanitizeSlug(slug, "");
        if (string.IsNullOrEmpty(safeSlug))
        {
            message = "유효하지 않은 프로젝트 식별자입니다.";
            return false;
        }

        var dir = Path.Combine(_projectsRoot, safeSlug);
        if (!Directory.Exists(dir))
        {
            message = $"프로젝트 '{safeSlug}'를 찾을 수 없습니다.";
            return false;
        }

        Directory.Delete(dir, recursive: true);
        message = $"사용자 프로젝트 '{safeSlug}'가 삭제되었습니다.";
        return true;
    }

    public static EquipmentProject BuildCleanStarterProject(
        string equipmentId,
        string equipmentName,
        string domain = "Semiconductor",
        int fastScanCycleMs = 2,
        int sequenceScanCycleMs = 10)
    {
        var safeId = SanitizeEquipmentId(equipmentId, "NewEquip_Cell01");
        var safeName = string.IsNullOrWhiteSpace(equipmentName) ? "신규 자동화 설비 프로젝트 #01" : equipmentName.Trim();
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "Semiconductor" : domain.Trim();

        return new EquipmentProject
        {
            SchemaVersion = "1.9.0",
            Equipment = new EquipmentMetadata
            {
                Id = safeId,
                Name = safeName,
                Domain = safeDomain,
                FastScanCycleMs = Math.Clamp(fastScanCycleMs, 1, 50),
                SequenceScanCycleMs = Math.Clamp(sequenceScanCycleMs, 2, 200)
            },
            FieldDrivers =
            [
                new FieldDriverSpec
                {
                    Id = "DRV_SECSGEM_HOST",
                    Name = "상위 MES / EAP SECS/GEM (SEMI E37 HSMS)",
                    Protocol = "SecsGemHsms",
                    Endpoint = "127.0.0.1:5000",
                    Enabled = true,
                    UseLoopbackSimulation = true,
                    PollIntervalMs = 100
                },
                new FieldDriverSpec
                {
                    Id = "DRV_ETHERCAT_MASTER",
                    Name = "실시간 서보·I/O 마스터 (EtherCAT Master)",
                    Protocol = "EtherCatMaster",
                    Endpoint = "192.168.10.50.1.1:851",
                    Enabled = true,
                    UseLoopbackSimulation = true,
                    PollIntervalMs = 10
                }
            ],
            HandshakeSignals = [],
            IoPoints =
            [
                new IoPointSpec { Id = "DI_EmoOk", Direction = "DI", Channel = 0, Description = "비상정지(EMO) B접점 정상 신호", DefaultSimValue = 1 },
                new IoPointSpec { Id = "DI_SafetyDoorClosed", Direction = "DI", Channel = 1, Description = "전면 안전 도어 닫힘 인터락 센서", DefaultSimValue = 1 },
                new IoPointSpec { Id = "DI_PartPresent", Direction = "DI", Channel = 2, Description = "워크피스(자재) 안착 감지 센서", DefaultSimValue = 1 },
                new IoPointSpec { Id = "DI_StageClampFwd", Direction = "DI", Channel = 3, Description = "스테이지 클램프 전진 완료 리드스위치", DefaultSimValue = 0 },
                new IoPointSpec { Id = "DI_StageClampBwd", Direction = "DI", Channel = 4, Description = "스테이지 클램프 후진 완료 리드스위치", DefaultSimValue = 1 },
                new IoPointSpec { Id = "DO_StageClampFwd", Direction = "DO", Channel = 0, Description = "스테이지 클램프 전진 솔레노이드 밸브", DefaultSimValue = 0 },
                new IoPointSpec { Id = "DO_StageClampBwd", Direction = "DO", Channel = 1, Description = "스테이지 클램프 후진 솔레노이드 밸브", DefaultSimValue = 0 },
                new IoPointSpec { Id = "DO_VisionTrigger", Direction = "DO", Channel = 2, Description = "비전 카메라 촬상 트리거 출력", DefaultSimValue = 0 }
            ],
            Axes =
            [
                new AxisSpec
                {
                    Id = "Axis_X",
                    AxisIndex = 0,
                    Name = "메인 갠트리 이송 X축",
                    Unit = "mm",
                    SoftLimitNeg = -15.0,
                    SoftLimitPos = 420.0,
                    MaxVelocity = 800.0,
                    MaxAccel = 4500.0,
                    InPositionWindow = 0.05,
                    Positions =
                    [
                        new TeachingPositionSpec { Id = "Pos_Home", Target = 0.0, Velocity = 400.0, Description = "대기 원점 위치" },
                        new TeachingPositionSpec { Id = "Pos_Pick", Target = 85.0, Velocity = 600.0, Description = "로더 픽업 위치" },
                        new TeachingPositionSpec { Id = "Pos_Work", Target = 240.0, Velocity = 650.0, Description = "메인 공정 작업 위치" }
                    ]
                },
                new AxisSpec
                {
                    Id = "Axis_Z",
                    AxisIndex = 1,
                    Name = "헤드 승강 Z축",
                    Unit = "mm",
                    SoftLimitNeg = -5.0,
                    SoftLimitPos = 60.0,
                    MaxVelocity = 300.0,
                    MaxAccel = 2500.0,
                    InPositionWindow = 0.03,
                    Positions =
                    [
                        new TeachingPositionSpec { Id = "Pos_SafeUp", Target = 0.0, Velocity = 250.0, Description = "충돌 방지 상승 안전 위치" },
                        new TeachingPositionSpec { Id = "Pos_WorkDown", Target = 28.0, Velocity = 120.0, Description = "안착/공정 하강 위치" }
                    ]
                }
            ],
            Devices =
            [
                new DeviceSpec
                {
                    Id = "Cyl_StageClamp",
                    Kind = "DoubleActingCylinder",
                    Name = "스테이지 워크 클램프 실린더",
                    Bindings = new Dictionary<string, string>
                    {
                        ["fwdDo"] = "DO_StageClampFwd",
                        ["bwdDo"] = "DO_StageClampBwd",
                        ["fwdDi"] = "DI_StageClampFwd",
                        ["bwdDi"] = "DI_StageClampBwd"
                    },
                    Timing = new DeviceTimingSpec { SimResponseMs = 90, TimeoutMs = 1500, TimeoutAlarmCode = 2001 }
                }
            ],
            Alarms =
            [
                new AlarmSpec
                {
                    Code = 1001,
                    Name = "ALM_EMO_TRIGGERED",
                    Severity = "CriticalAbort",
                    Message = "비상정지(EMO) 스위치가 작동하여 전 축 및 솔레노이드 출력이 즉시 차단되었습니다.",
                    CauseHint = "현장 EMO 버섯형 버튼 눌림 또는 안전 릴레이 배선 단선",
                    RecoveryOptions = ["Abort"]
                },
                new AlarmSpec
                {
                    Code = 1002,
                    Name = "ALM_SAFETY_DOOR_OPEN",
                    Severity = "CriticalAbort",
                    Message = "운전 중 안전 도어 열림이 감지되어 설비가 비상 정지되었습니다.",
                    CauseHint = "전면 도어 개방 또는 도어 인터락 센서 불량",
                    RecoveryOptions = ["Abort"]
                },
                new AlarmSpec
                {
                    Code = 1010,
                    Name = "ALM_AXIS_INTERLOCK_OR_TIMEOUT",
                    Severity = "Heavy",
                    Message = "서보축 이동 타임아웃 또는 Z축 안전 높이 인터락이 감지되었습니다.",
                    CauseHint = "Z축 상승 안전 위치 미확보 상태에서 X축 이동 시도",
                    RecoveryOptions = ["Retry", "Abort"]
                },
                new AlarmSpec
                {
                    Code = 2001,
                    Name = "ALM_STAGE_CLAMP_TIMEOUT",
                    Severity = "Heavy",
                    Message = "스테이지 클램프 실린더 응답 시간이 초과되었습니다.",
                    CauseHint = "공압 저하 또는 DI_StageClampFwd/Bwd 리드스위치 점검",
                    RecoveryOptions = ["Retry", "Abort"]
                },
                new AlarmSpec
                {
                    Code = 7001,
                    Name = "ALM_RT_KERNEL_JITTER",
                    Severity = "Heavy",
                    Message = "L1 고속 정주기 스캔 지터 한계치를 초과했습니다.",
                    CauseHint = "비실시간 백그라운드 부하 또는 PREEMPT_RT 코어 격리 미적용",
                    RecoveryOptions = ["Retry"]
                }
            ],
            Interlocks =
            [
                new InterlockSpec
                {
                    Id = "INTLK_EMO_MASTER",
                    Name = "비상정지(EMO) 마스터 출력 차단",
                    TargetDeviceOrAxis = "*",
                    BlockedOperation = "SystemExecute",
                    GuardExpression = "DI_EmoOk == 1",
                    AlarmCode = 1001,
                    EmergencyAbort = true
                },
                new InterlockSpec
                {
                    Id = "INTLK_SAFETY_DOOR",
                    Name = "전면 안전 도어 개방 시 구동 차단",
                    TargetDeviceOrAxis = "*",
                    BlockedOperation = "SystemExecute",
                    GuardExpression = "DI_SafetyDoorClosed == 1",
                    AlarmCode = 1002,
                    EmergencyAbort = true
                },
                new InterlockSpec
                {
                    Id = "INTLK_X_SAFE_Z_HEIGHT",
                    Name = "Z축 상승 완료(<= 5.0mm) 전 X축 수평 이동 금지",
                    TargetDeviceOrAxis = "Axis_X",
                    BlockedOperation = "MoveAny",
                    GuardExpression = "Axis_Z.ActualPos <= 5.0",
                    AlarmCode = 1010,
                    EmergencyAbort = false
                }
            ],
            Recipes =
            [
                new RecipeSpec
                {
                    Id = "RCP_STANDARD_01",
                    Name = "표준 자동운전 레시피 #01",
                    Parameters = new Dictionary<string, double>
                    {
                        ["ProcessDwellMs"] = 120.0,
                        ["AlignToleranceMm"] = 0.05,
                        // 목표 수량이 없으면 운전은 끝없이 계속되고 FAT LOT 완주 시험을 할 수 없다
                        ["TargetLotQuantity"] = 5
                    }
                }
            ],
            Units =
            [
                new UnitSpec
                {
                    Id = "MainUnit",
                    Name = "메인 공정 유닛",
                    InitialStateId = "S_IdleSafeZ",
                    States =
                    [
                        new FsmStateSpec
                        {
                            Id = "S_IdleSafeZ",
                            Name = "Z축 안전 상승 대기",
                            NodeType = "Initial",
                            Position = new NodePosition { X = 70, Y = 90 },
                            Action = new StateActionSpec { Command = "MoveAxisNamed", Target = "Axis_Z", Argument = "Pos_SafeUp" },
                            TimeoutMs = 3000,
                            TimeoutAlarmCode = 1010,
                            Transitions =
                            [
                                new FsmTransitionSpec { ToStateId = "S_MoveWork", Condition = "Axis_Z.InPos(Pos_SafeUp)", Label = "Z 안전높이 확인" }
                            ]
                        },
                        new FsmStateSpec
                        {
                            Id = "S_MoveWork",
                            Name = "X축 작업 위치 이송",
                            NodeType = "Action",
                            Position = new NodePosition { X = 70, Y = 225 },
                            Action = new StateActionSpec { Command = "MoveAxisNamed", Target = "Axis_X", Argument = "Pos_Work" },
                            TimeoutMs = 4000,
                            TimeoutAlarmCode = 1010,
                            Transitions =
                            [
                                new FsmTransitionSpec { ToStateId = "S_ClampWork", Condition = "Axis_X.InPos(Pos_Work)", Label = "작업위치 도착" }
                            ]
                        },
                        new FsmStateSpec
                        {
                            Id = "S_ClampWork",
                            Name = "워크 클램프 고정",
                            NodeType = "Action",
                            Position = new NodePosition { X = 70, Y = 360 },
                            Action = new StateActionSpec { Command = "CylinderActuate", Target = "Cyl_StageClamp", Argument = "Fwd" },
                            TimeoutMs = 2500,
                            TimeoutAlarmCode = 2001,
                            Transitions =
                            [
                                new FsmTransitionSpec { ToStateId = "S_UnclampWork", Condition = "Cyl_StageClamp.IsFwd", Label = "클램프 전진 완료" }
                            ]
                        },
                        new FsmStateSpec
                        {
                            Id = "S_UnclampWork",
                            Name = "클램프 해제",
                            NodeType = "Action",
                            Position = new NodePosition { X = 350, Y = 360 },
                            Action = new StateActionSpec { Command = "CylinderActuate", Target = "Cyl_StageClamp", Argument = "Bwd" },
                            TimeoutMs = 2500,
                            TimeoutAlarmCode = 2001,
                            Transitions =
                            [
                                new FsmTransitionSpec { ToStateId = "S_ReturnHome", Condition = "Cyl_StageClamp.IsBwd", Label = "언클램프 완료" }
                            ]
                        },
                        new FsmStateSpec
                        {
                            Id = "S_ReturnHome",
                            Name = "X축 원점 복귀",
                            NodeType = "Action",
                            Position = new NodePosition { X = 350, Y = 225 },
                            Action = new StateActionSpec { Command = "MoveAxisNamed", Target = "Axis_X", Argument = "Pos_Home" },
                            TimeoutMs = 4000,
                            TimeoutAlarmCode = 1010,
                            Transitions =
                            [
                                new FsmTransitionSpec { ToStateId = "S_CycleDone", Condition = "Axis_X.InPos(Pos_Home)", Label = "원점 도착" }
                            ]
                        },
                        new FsmStateSpec
                        {
                            Id = "S_CycleDone",
                            Name = "사이클 생산량 집계",
                            NodeType = "CycleComplete",
                            Position = new NodePosition { X = 350, Y = 90 },
                            Action = new StateActionSpec { Command = "None", Target = "", Argument = "" },
                            TimeoutMs = 2000,
                            TimeoutAlarmCode = 0,
                            Transitions =
                            [
                                new FsmTransitionSpec { ToStateId = "S_IdleSafeZ", Condition = "true", Label = "다음 사이클" }
                            ]
                        }
                    ]
                }
            ]
        };
    }
}
