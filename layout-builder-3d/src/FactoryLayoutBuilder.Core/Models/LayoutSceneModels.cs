using System.Text.Json;
using System.Text.Json.Serialization;

namespace FactoryLayoutBuilder.Core.Models;

public sealed class EquipmentLayoutDocument
{
    public string SchemaVersion { get; set; } = "1.1.0";
    public string LayoutId { get; set; } = "semi-gantry-bonder";
    public string Name { get; set; } = "반도체 오버헤드 갠트리 다이 본더 3D 설비";
    public string ArchitectureType { get; set; } = "OverheadGantry"; // OverheadGantry | InlineConveyorXyz | RotaryTurntable | DualXyStage | Custom
    public string TargetEquipmentId { get; set; } = "DieBonder_Cell01";
    public string Domain { get; set; } = "Semiconductor";
    public double GridExtentXMm { get; set; } = 560.0;
    public double GridExtentZMm { get; set; } = 360.0;
    public double GridStepMm { get; set; } = 50.0;

    public List<KinematicNodeSpec> Nodes { get; set; } = [];
    public List<VirtualSensorZoneSpec> Sensors { get; set; } = [];
    public List<SafetyEnvelopeSpec> SafetyZones { get; set; } = [];
    public WorkpieceFlowSpec WorkpieceFlow { get; set; } = new();

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static EquipmentLayoutDocument LoadFromFile(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<EquipmentLayoutDocument>(json, JsonOptions)
               ?? throw new InvalidOperationException($"Failed to parse EquipmentLayoutDocument from {path}");
    }

    public void SaveToFile(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }

    public EquipmentLayoutDocument DeepClone()
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        return JsonSerializer.Deserialize<EquipmentLayoutDocument>(json, JsonOptions)!;
    }
}

public sealed class Vec3Mm
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }

    public Vec3Mm() { }
    public Vec3Mm(double x, double y, double z) { X = x; Y = y; Z = z; }
}

public sealed class KinematicNodeSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ParentId { get; set; }

    /// <summary>
    /// BaseFrame | GantryFrame | LinearAxis | RotaryAxis | PneumaticCylinder | VacuumTool | Station | Conveyor | VisionCamera
    /// </summary>
    public string Kind { get; set; } = "Station";

    /// <summary>
    /// Local center position [X, Y, Z] in mm relative to Parent (or World datum if ParentId is null).
    /// Y is vertical height above base plate (Y=0).
    /// </summary>
    public Vec3Mm LocalPosMm { get; set; } = new(0, 0, 0);

    /// <summary>
    /// Static mounting yaw orientation around Y-axis in degrees (e.g., 0, 90, 180, 270).
    /// </summary>
    public double LocalYawDeg { get; set; }

    /// <summary>
    /// Physical bounding box dimensions [Width(X), Height(Y), Depth(Z)] in mm.
    /// </summary>
    public Vec3Mm SizeMm { get; set; } = new(60, 20, 60);

    public string ColorHex { get; set; } = "#334155";

    /// <summary>
    /// None | StaticFixture | MovingAssembly | ClampJaw | EndEffector
    /// </summary>
    public string CollisionRole { get; set; } = "None";

    /// <summary>
    /// Optional station role for teaching coordinate mapping: None | PickLoader | VisionAlign | ProcessStage | UnloadBuffer
    /// </summary>
    public string StationRole { get; set; } = "None";

    /// <summary>
    /// Optional teaching position ID in FactoryBuilder associated with this station (e.g. Pos_PickTray, Pos_BondStage).
    /// </summary>
    public string LinkedTeachingPosId { get; set; } = "";

    public MotionBindingSpec Motion { get; set; } = new();
}

public sealed class MotionBindingSpec
{
    /// <summary>
    /// None | ServoAxis | CylinderStroke | VacuumState | DigitalOutput | HandshakeSignal
    /// </summary>
    public string BindingType { get; set; } = "None";

    /// <summary>
    /// FactoryBuilder symbol ID (e.g. Axis_X, Axis_Y, Axis_Z, Axis_Theta, Cyl_StageClamp, Vac_HeadNozzle, DO_VisionTrigger).
    /// </summary>
    public string TargetId { get; set; } = "";

    /// <summary>
    /// Unit vector of translation or rotation axis in parent space (e.g. [1,0,0] for +X, [0,-1,0] for downward Z drop, [0,1,0] for Y-turntable/theta).
    /// </summary>
    public Vec3Mm AxisVector { get; set; } = new(1, 0, 0);

    /// <summary>
    /// Multiplier from controller value (mm, deg, or 0..1 stroke ratio) to 3D displacement (mm or deg).
    /// </summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>
    /// Controller value corresponding to LocalPosMm zero point.
    /// </summary>
    public double ZeroOffset { get; set; } = 0.0;

    /// <summary>
    /// Mechanical hard travel limits in controller units (for physical overtravel verification).
    /// </summary>
    public double HardLimitNeg { get; set; } = -20.0;
    public double HardLimitPos { get; set; } = 500.0;

    /// <summary>
    /// For dual opposing pneumatic clamp jaws: half-opening distance (mm) at strokeRatio=0; closes inward by Scale*strokeRatio.
    /// </summary>
    public double SymmetricJawHalfSpanMm { get; set; } = 0.0;
}

public sealed class VirtualSensorZoneSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>
    /// Optional parent kinematic node ID (e.g. Node_LoaderStation). When set, CenterMm is a local offset so moving/rotating the station carries its sensor!
    /// </summary>
    public string? ParentId { get; set; }

    public Vec3Mm CenterMm { get; set; } = new(80, 22, 0);
    public Vec3Mm SizeMm { get; set; } = new(44, 24, 44);

    /// <summary>
    /// AnyWorkpiece | AnyMovingTool | SpecificNode
    /// </summary>
    public string DetectTarget { get; set; } = "AnyWorkpiece";
    public string TargetNodeId { get; set; } = "";

    /// <summary>
    /// HandshakeSignal | IoForceDi
    /// </summary>
    public string FeedbackKind { get; set; } = "HandshakeSignal";
    public string FeedbackSymbol { get; set; } = "HS_PartReady";
    public bool InvertLogic { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class SafetyEnvelopeSpec
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>
    /// SafeHeightPlane | KeepOutBox
    /// </summary>
    public string ZoneKind { get; set; } = "SafeHeightPlane";
    public Vec3Mm CenterMm { get; set; } = new(220, 66, 0);
    public Vec3Mm SizeMm { get; set; } = new(440, 2, 180);

    /// <summary>
    /// Associated FactoryBuilder interlock rule hint (e.g. INTLK_01: Axis_Z <= 5.0mm when moving X/Y).
    /// </summary>
    public string LinkedInterlockId { get; set; } = "INTLK_01";
    public double SafeClearanceYmm { get; set; } = 66.0;
    public bool Enabled { get; set; } = true;
}

public sealed class WorkpieceFlowSpec
{
    public bool Enabled { get; set; } = true;
    public string SpawnStationNodeId { get; set; } = "Node_LoaderStation";
    public string TargetStationNodeId { get; set; } = "Node_BondStation";
    public string VacuumToolNodeId { get; set; } = "Node_VacNozzle";
    public Vec3Mm PartSizeMm { get; set; } = new(26, 6, 26);
    public double PickToleranceHorizontalMm { get; set; } = 28.0;
    public double PickToleranceVerticalMm { get; set; } = 16.0;
    public double PlaceToleranceHorizontalMm { get; set; } = 34.0;
    public double PlaceToleranceVerticalMm { get; set; } = 20.0;
    public bool AutoRespawnAfterCycle { get; set; } = true;
}

// --- Runtime Telemetry & Verification Snapshots ---

public sealed class ExternalControllerTelemetry
{
    public bool Connected { get; set; }
    public string PackMlState { get; set; } = "Disconnected";
    public bool EstopLatched { get; set; }
    public long ScanCount { get; set; }
    public int ProductionCount { get; set; }
    public double LastCycleTimeMs { get; set; }
    public double EstimatedUph { get; set; }
    public string ActiveProjectKey { get; set; } = "";
    public string ActiveRecipeId { get; set; } = "";

    public Dictionary<string, AxisLiveValue> Axes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CylinderLiveValue> Cylinders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VacuumLiveValue> Vacuums { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> HandshakeSignals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> IoValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<UnitLiveValue> Units { get; set; } = [];
    public List<AlarmLiveValue> ActiveAlarms { get; set; } = [];
}

public sealed record AxisLiveValue(
    string Id,
    double ActualPos,
    double TargetPos,
    double ActualVel,
    bool IsBusy,
    bool IsInPos);

public sealed record CylinderLiveValue(
    string Id,
    double StrokeRatio,
    bool IsFwdSensor,
    bool IsBwdSensor);

public sealed record VacuumLiveValue(
    string Id,
    double PressureKpa,
    bool IsVacSensor);

public sealed record UnitLiveValue(
    string UnitId,
    string UnitName,
    string ActiveStateId,
    string ActiveStateName,
    long CompletedCycles);

public sealed record AlarmLiveValue(
    int Code,
    string Severity,
    string Source,
    string Message);

public sealed record SolvedNodePose(
    string Id,
    string Name,
    string? ParentId,
    string Kind,
    string CollisionRole,
    string StationRole,
    string LinkedTeachingPosId,
    Vec3Mm WorldCenterMm,
    Vec3Mm SizeMm,
    double YawDeg,
    string ColorHex,
    bool IsColliding,
    bool IsActiveSignal,
    double ControllerValue,
    double SymmetricJawCurrentSpanMm);

public sealed record SolvedWorkpieceState(
    string State, // AtSource | PickedByTool | PlacedAtTarget | DroppedFault
    Vec3Mm WorldCenterMm,
    Vec3Mm SizeMm,
    double YawDeg,
    string CarrierNodeId,
    int CompletedTransfers);

public sealed record SensorEvaluationState(
    string SensorId,
    string Name,
    string? ParentId,
    Vec3Mm WorldCenterMm,
    Vec3Mm SizeMm,
    double YawDeg,
    bool Triggered,
    bool OutputValue,
    string FeedbackKind,
    string FeedbackSymbol,
    string TriggeredBy);

public sealed record VerificationEventEntry(
    DateTime TimestampUtc,
    string Severity, // Info | Pass | Warning | Critical
    string Category, // Collision | PickPlace | Overtravel | Interlock | Sensor | Sync
    string Code,
    string Message);

public sealed class VerificationScorecard
{
    public int CollisionCount { get; set; }
    public int AirPickFaultCount { get; set; }
    public int MidAirDropFaultCount { get; set; }
    public int OvertravelFaultCount { get; set; }
    public int SafeZBreachWhileMovingCount { get; set; }
    public int SuccessfulPickCount { get; set; }
    public int SuccessfulPlaceCount { get; set; }
    public bool CurrentlyColliding { get; set; }
    public List<string> ActiveInterferencePairs { get; set; } = [];
    public Dictionary<string, double> AxisMaxObservedPos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> AxisMinObservedPos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
