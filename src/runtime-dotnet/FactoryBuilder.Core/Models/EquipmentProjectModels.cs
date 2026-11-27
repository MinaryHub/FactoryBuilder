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
        return JsonSerializer.Deserialize<EquipmentProject>(json, JsonOptions)
               ?? throw new InvalidOperationException($"Failed to parse EquipmentProject from {path}");
    }

    public void SaveToFile(string path)
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }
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
    public string Protocol { get; set; } = "ModbusTcp"; // ModbusTcp | MelsecMc3E | MotionBoardSdk | SecsGemHsms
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
