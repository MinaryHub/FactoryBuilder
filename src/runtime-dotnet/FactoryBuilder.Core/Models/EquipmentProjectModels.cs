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
