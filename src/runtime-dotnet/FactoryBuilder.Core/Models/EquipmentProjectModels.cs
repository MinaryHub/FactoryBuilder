using System.Text.Json;
using System.Text.Json.Serialization;

namespace FactoryBuilder.Core.Models;

public sealed class EquipmentProject
{
    public string SchemaVersion { get; set; } = "1.2.0";
    public EquipmentMetadata Equipment { get; set; } = new();
    public List<FieldDriverSpec> FieldDrivers { get; set; } = [];
    public List<HandshakeSignalSpec> HandshakeSignals { get; set; } = [];
    public List<IoPointSpec> IoPoints { get; set; } = [];
    public List<AxisSpec> Axes { get; set; } = [];
    public List<DeviceSpec> Devices { get; set; } = [];
    public List<InterlockSpec> Interlocks { get; set; } = [];
    public List<AlarmSpec> Alarms { get; set; } = [];
    public List<RecipeSpec> Recipes { get; set; } = [];
    public List<UnitSpec> Units { get; set; } = [];

    /// <summary>
    /// 저장되지 않는 실행 옵션: true면 plantMode·FB_PLANT_MODE와 상관없이 가상 설비로만 돈다.
    /// 출하 전 자동 점검(FAT) 같은 시험용 제어기가 실제 PLC에 출력을 쓰지 않도록 쓴다.
    /// </summary>
    [JsonIgnore]
    public bool ForceSimulation { get; set; }

    /// <summary>JSON으로 깊은 복사한다 (ForceSimulation 같은 실행 옵션은 복사되지 않음).</summary>
    public EquipmentProject DeepClone() =>
        JsonSerializer.Deserialize<EquipmentProject>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static EquipmentProject LoadFromFile(string path)
    {
        var json = File.ReadAllText(path);
        var project = JsonSerializer.Deserialize<EquipmentProject>(json, JsonOptions)
               ?? throw new InvalidOperationException($"Failed to parse EquipmentProject from {path}");
        return project.Normalize();
    }

    /// <summary>프로젝트를 저장한다. 쓰는 도중 꺼져도 파일이 반쯤 남지 않고, 직전 내용은 옆에 .bak으로 남는다.</summary>
    public void SaveToFile(string path) =>
        Management.AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), keepBackup: true);

    /// <summary>
    /// JSON에 null이나 빠진 항목이 있어도 뒤에서 예외가 나지 않도록 빈 값으로 채운다.
    /// 뜻이 바뀌는 값은 건드리지 않는다 — 틀린 값은 검증기가 알려 준다.
    /// </summary>
    public EquipmentProject Normalize()
    {
        Equipment ??= new();
        FieldDrivers = Clean(FieldDrivers);
        HandshakeSignals = Clean(HandshakeSignals);
        IoPoints = Clean(IoPoints);
        Axes = Clean(Axes);
        Devices = Clean(Devices);
        Interlocks = Clean(Interlocks);
        Alarms = Clean(Alarms);
        Recipes = Clean(Recipes);
        Units = Clean(Units);
        foreach (var d in FieldDrivers) { d.Id ??= ""; d.Name ??= ""; d.Protocol ??= ""; d.Endpoint ??= ""; }
        foreach (var s in HandshakeSignals) { s.Id ??= ""; s.Description ??= ""; }
        foreach (var io in IoPoints) { io.Id ??= ""; io.Description ??= ""; io.Direction = (io.Direction ?? "").Trim().ToUpperInvariant(); }
        foreach (var ax in Axes)
        {
            ax.Id ??= "";
            ax.Name ??= "";
            ax.Unit ??= "mm";
            ax.Positions = Clean(ax.Positions);
            foreach (var p in ax.Positions) { p.Id ??= ""; p.Description ??= ""; }
        }
        foreach (var dev in Devices)
        {
            dev.Id ??= "";
            dev.Kind ??= "";
            dev.Name ??= "";
            dev.Bindings = (dev.Bindings ?? []).Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
            dev.Timing ??= new();
        }
        foreach (var r in Interlocks) { r.Id ??= ""; r.Name ??= ""; r.TargetDeviceOrAxis ??= ""; r.BlockedOperation ??= ""; r.GuardExpression ??= ""; }
        foreach (var a in Alarms) { a.Name ??= ""; a.Severity ??= "Heavy"; a.Message ??= ""; a.CauseHint ??= ""; a.RecoveryOptions = Clean(a.RecoveryOptions); }
        foreach (var r in Recipes) { r.Id ??= ""; r.Name ??= ""; r.Parameters ??= []; }
        foreach (var u in Units)
        {
            u.Id ??= "";
            u.Name ??= "";
            u.InitialStateId ??= "";
            u.States = Clean(u.States);
            foreach (var st in u.States)
            {
                st.Id ??= "";
                st.Name ??= "";
                st.NodeType ??= "Action";
                st.Position ??= new();
                st.Action ??= new();
                st.Action.Command ??= "None";
                st.Action.Target ??= "";
                st.Action.Argument ??= "";
                st.Action.ScriptPreview ??= "";
                st.Transitions = Clean(st.Transitions);
                foreach (var t in st.Transitions) { t.ToStateId ??= ""; t.Condition ??= ""; t.Label ??= ""; }
            }
        }
        return this;
    }

    private static List<T> Clean<T>(List<T>? list) where T : class => list is null ? [] : list.Contains(null!) ? list.Where(x => x is not null).ToList() : list;
}

public sealed class EquipmentMetadata
{
    public string Id { get; set; } = "Equipment_01";
    public string Name { get; set; } = "Standard Equipment";
    public string Domain { get; set; } = "Semiconductor";
    public int FastScanCycleMs { get; set; } = 2;
    public int SequenceScanCycleMs { get; set; } = 10;

    /// <summary>
    /// Simulation: 가상 설비가 센서·축 응답을 만든다 (기본).
    /// Real: 가상 설비를 끄고, 입력은 통신 드라이버에서만 받는다. 출력은 OFF로 시작하고 가짜 원점을 잡지 않는다.
    /// 환경변수 FB_PLANT_MODE=Real|Simulation 이 있으면 그것이 우선한다.
    /// </summary>
    public string PlantMode { get; set; } = "Simulation";

    /// <summary>
    /// 실장비 모드에서 PC가 살아 있음을 PLC에 알리는 출력(DO) 이름 (선택). 0.5초마다 켜고 끈다.
    /// PLC는 이 비트가 일정 시간 바뀌지 않으면 스스로 설비를 멈추게 짠다. 비상정지 중에도 계속 바뀐다.
    /// </summary>
    public string? HeartbeatDo { get; set; }

    /// <summary>PLC가 살아 있음을 알리는 입력(DI) 이름 (선택). 제한 시간 동안 바뀌지 않으면 비상정지한다.</summary>
    public string? PlcHeartbeatDi { get; set; }

    /// <summary>PLC 생존 신호 제한 시간.</summary>
    public int PlcHeartbeatTimeoutMs { get; set; } = 3000;

    /// <summary>프로그램을 정상 종료할 때 실장비 출력을 어떻게 둘지: Off(모두 끔, 기본) | Hold(마지막 상태 유지).</summary>
    public string OutputsOnShutdown { get; set; } = "Off";
}

public sealed class HandshakeSignalSpec
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    public bool InitialValue { get; set; }
}

public sealed class FieldDriverSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "ModbusTcp"; // ModbusTcp | MelsecMc3E | SiemensS7 | LsXgtFenet | MotionBoardSdk | SecsGemHsms …
    public string Endpoint { get; set; } = "127.0.0.1:502";
    public bool Enabled { get; set; } = true;
    public bool UseLoopbackSimulation { get; set; } = true;
    public int PollIntervalMs { get; set; } = 50;
}

public sealed class IoPointSpec
{
    public string Id { get; set; } = "";
    public string Direction { get; set; } = "DI"; // DI, DO, AI, AO
    public int Channel { get; set; }
    public string Description { get; set; } = "";
    public double DefaultSimValue { get; set; }

    /// <summary>실장비 모드에서 이 점을 읽고 쓰는 통신 드라이버 Id (fieldDrivers[].id).</summary>
    public string? DriverId { get; set; }

    /// <summary>
    /// 드라이버 안의 주소.
    /// - Modbus TCP: DI는 "DI:n" / "COIL:n", DO는 "COIL:n", AI는 "IR:n" / "HR:n", AO는 "HR:n"
    /// - MELSEC MC 3E: DI는 "X:n" / "M:n" / "B:n", DO는 "Y:n" / "M:n" / "B:n", AI/AO는 "D:n" / "W:n"
    /// </summary>
    public string? Address { get; set; }

    /// <summary>아날로그(AI/AO) 단위 환산 배율 (공학값 = PLC 원시값 / Scale + Offset, 기본 1.0).</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>아날로그(AI/AO) 오프셋 (기본 0.0).</summary>
    public double Offset { get; set; } = 0.0;
}

public sealed class AxisSpec
{
    public string Id { get; set; } = "";
    public int AxisIndex { get; set; }
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "mm";
    public double SoftLimitNeg { get; set; } = -10.0;
    public double SoftLimitPos { get; set; } = 500.0;
    public double MaxVelocity { get; set; } = 1000.0;
    public double MaxAccel { get; set; } = 5000.0;
    public double InPositionWindow { get; set; } = 0.05;

    /// <summary>
    /// 실장비 원점 복귀 순서. 작은 번호부터 하고, 같은 번호끼리는 함께 움직인다.
    /// 예: 위아래 축(Z) 1, 수평 축(X·Y) 2 로 두면 Z가 올라간 뒤 X·Y가 움직인다.
    /// </summary>
    public int HomeOrder { get; set; }

    public List<TeachingPositionSpec> Positions { get; set; } = [];

    /// <summary>실장비 모드에서 이 축을 움직이는 PLC 위치결정 연결. 없으면 실장비에서 원점·이동을 할 수 없다.</summary>
    public AxisMotionSpec? Motion { get; set; }
}

/// <summary>
/// PLC 위치결정 축 연결 (Modbus TCP). PC는 요청 신호와 목표 위치를 보내고, PLC가 서보를 움직인 뒤 완료·현재 위치를 돌려준다.
/// 신호(…Do/…Di)는 ioPoints의 이름, 레지스터는 "HR:번호"(보유 레지스터) / "IR:번호"(입력 레지스터) 이다.
/// </summary>
public sealed class AxisMotionSpec
{
    public string DriverId { get; set; } = "";
    /// <summary>원점 복귀 요청 (PC→PLC, 완료될 때까지 ON 유지)</summary>
    public string HomeStartDo { get; set; } = "";
    /// <summary>원점 완료 (PLC→PC)</summary>
    public string HomeDoneDi { get; set; } = "";
    /// <summary>이동 시작 요청 (PC→PLC, PLC가 '이동 중'을 켤 때까지 ON 유지)</summary>
    public string MoveStartDo { get; set; } = "";
    /// <summary>이동 중 (PLC→PC)</summary>
    public string BusyDi { get; set; } = "";
    /// <summary>축 정지 요청 (PC→PLC, 선택 — 지정 시 Stop/비상정지 때 감속 정지 요청을 PLC로 보낸다)</summary>
    public string? StopDo { get; set; }
    /// <summary>축 알람 (PLC→PC, 선택)</summary>
    public string? AlarmDi { get; set; }
    /// <summary>목표 위치 레지스터 (PC→PLC, 32비트)</summary>
    public string TargetPosRegister { get; set; } = "";
    /// <summary>목표 속도 레지스터 (PC→PLC, 32비트, 선택 — 지정 시 단위/초 × countsPerUnit 값을 보낸다)</summary>
    public string? TargetVelRegister { get; set; }
    /// <summary>현재 위치 레지스터 (PLC→PC, 32비트)</summary>
    public string ActualPosRegister { get; set; } = "";
    /// <summary>위치 1단위(mm·deg)당 PLC 값. 예: 0.001mm 단위면 1000</summary>
    public double CountsPerUnit { get; set; } = 1000;
    /// <summary>32비트 값의 워드 순서. LowHigh(하위 워드 먼저, MELSEC·LS 기본) | HighLow</summary>
    public string WordOrder { get; set; } = "LowHigh";
    public int HomeTimeoutMs { get; set; } = 60000;
}

public sealed class TeachingPositionSpec
{
    public string Id { get; set; } = "";
    public double Target { get; set; }
    public double Velocity { get; set; }
    public string Description { get; set; } = "";
}

public sealed class DeviceSpec
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "DoubleActingCylinder"; // DoubleActingCylinder | VacuumPad
    public string Name { get; set; } = "";
    public Dictionary<string, string> Bindings { get; set; } = new();
    public DeviceTimingSpec Timing { get; set; } = new();

    /// <summary>실린더 후진(원위치) 시점: false면 모든 축이 원점을 잡은 뒤(기본), true면 축이 움직이기 전에 먼저 후진시키고 센서로 확인한다.</summary>
    public bool RetractBeforeHoming { get; set; }
}

public sealed class DeviceTimingSpec
{
    public int SimResponseMs { get; set; } = 100;
    public int TimeoutMs { get; set; } = 1500;
    public int TimeoutAlarmCode { get; set; } = 2000;
}

public sealed class InterlockSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TargetDeviceOrAxis { get; set; } = "*";
    public string BlockedOperation { get; set; } = "MoveAny";
    public string GuardExpression { get; set; } = "";
    public int AlarmCode { get; set; }
    public bool EmergencyAbort { get; set; }
}

public sealed class AlarmSpec
{
    public int Code { get; set; }
    public string Name { get; set; } = "";
    public string Severity { get; set; } = "Heavy"; // Warning | Heavy | CriticalAbort
    public string Message { get; set; } = "";
    public string CauseHint { get; set; } = "";
    public List<string> RecoveryOptions { get; set; } = [];
}

public sealed class RecipeSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public Dictionary<string, double> Parameters { get; set; } = new();
}

public sealed class UnitSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string InitialStateId { get; set; } = "";
    public List<FsmStateSpec> States { get; set; } = [];
}

public sealed class FsmStateSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string NodeType { get; set; } = "Action";
    public NodePosition Position { get; set; } = new();
    public StateActionSpec Action { get; set; } = new();
    public int TimeoutMs { get; set; } = 3000;
    public int TimeoutAlarmCode { get; set; }
    public List<FsmTransitionSpec> Transitions { get; set; } = [];
}

public sealed class NodePosition
{
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class StateActionSpec
{
    public string Command { get; set; } = "None";
    public string Target { get; set; } = "";
    public string Argument { get; set; } = "";
    public string ScriptPreview { get; set; } = "";
}

public sealed class FsmTransitionSpec
{
    public string ToStateId { get; set; } = "";
    public string Condition { get; set; } = "";
    public string Label { get; set; } = "";
}
