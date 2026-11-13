using System.Text.Json;
using FactoryLayoutBuilder.Core.Models;
using FactoryLayoutBuilder.Core.Presets;
using FactoryLayoutBuilder.Core.Simulation;
using FactoryLayoutBuilder.Core.Sync;

int passed = 0;
int failed = 0;

void Assert(bool condition, string name, string detail = "")
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"  [PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"  [FAIL] {name} — {detail}");
    }
}

Console.WriteLine("=== FactoryLayoutBuilder 3D Kinematic & HIL Verification Suite ===");

// Test 1: All 4 presets rest pose collision-free check
foreach (var p in EquipmentLayoutPresets.ListPresets())
{
    var doc = EquipmentLayoutPresets.CreatePreset(p.PresetId);
    var eng = new KinematicVerificationEngine(doc);
    var frame = eng.Step(null);
    Assert(!frame.Scorecard.CurrentlyColliding && frame.Scorecard.CollisionCount == 0,
        $"Preset '{p.PresetId}' zero rest-pose collision",
        string.Join(", ", frame.Scorecard.ActiveInterferencePairs));
}

// Test 2: Full Nominal Pick-and-Place Transfer Cycle (0 Collisions, 1 Pick, 1 Place)
{
    var doc = EquipmentLayoutPresets.CreateSemiGantryBonder();
    var eng = new KinematicVerificationEngine(doc);

    ExternalControllerTelemetry MakeTel(double x, double z, double theta, bool vacOn, double clampRatio = 0) => new()
    {
        Connected = true,
        PackMlState = "Execute",
        Axes =
        {
            ["Axis_X"] = new("Axis_X", x, x, 0, false, true),
            ["Axis_Z"] = new("Axis_Z", z, z, 0, false, true),
            ["Axis_Theta"] = new("Axis_Theta", theta, theta, 0, false, true)
        },
        Vacuums = { ["Vac_HeadNozzle"] = new("Vac_HeadNozzle", vacOn ? -82.0 : 0.0, vacOn) },
        Cylinders = { ["Cyl_StageClamp"] = new("Cyl_StageClamp", clampRatio, clampRatio > 0.95, clampRatio < 0.05) }
    };

    // Step A: Initial at Loader -> Sensor HS_PartReady triggered
    var f0 = eng.Step(MakeTel(0, 0, 0, false));
    Assert(f0.Sensors.First(s => s.FeedbackSymbol == "HS_PartReady").OutputValue, "Initial Loader virtual photo-sensor ON");

    // Step B: Move X=80, Z=42, Suction ON -> Pick succeeds without colliding with Loader metal
    eng.Step(MakeTel(80, 42, 0, false));
    var fPick = eng.Step(MakeTel(80, 42, 0, true));
    Assert(fPick.Scorecard.SuccessfulPickCount == 1 && fPick.Scorecard.AirPickFaultCount == 0 && fPick.Scorecard.CollisionCount == 0,
        "Nominal 3D Pick at (X=80, Z=42) succeeds cleanly without collision",
        $"Pick={fPick.Scorecard.SuccessfulPickCount}, Air={fPick.Scorecard.AirPickFaultCount}, Col={fPick.Scorecard.CollisionCount}");

    // Step C: Retract Z=0 -> Loader photo-sensor turns OFF because part left loader!
    var fLift = eng.Step(MakeTel(80, 0, 0, true));
    Assert(!fLift.Sensors.First(s => s.FeedbackSymbol == "HS_PartReady").OutputValue, "Loader virtual photo-sensor turns OFF when part lifted");

    // Step D: Move X=360, Z=48, Release Vacuum -> Place succeeds on Bond Stage!
    eng.Step(MakeTel(360, 48, 0, true));
    var fPlace = eng.Step(MakeTel(360, 48, 0, false));
    Assert(fPlace.Scorecard.SuccessfulPlaceCount == 1 && fPlace.Scorecard.MidAirDropFaultCount == 0 && fPlace.Scorecard.CollisionCount == 0,
        "Nominal 3D Place at (X=360, Z=48) lands on BondStage cleanly");
    Assert(fPlace.Sensors.First(s => s.FeedbackSymbol == "HS_StageBonded").OutputValue,
        "BondStage virtual photo-sensor turns ON after part placed");
}

// Test 3: Mistaught Pick Coordinate Detection (Air-Pick Fault) & Mistaught Place Detection (Drop Fault)
{
    var doc = EquipmentLayoutPresets.CreateSemiGantryBonder();
    var eng = new KinematicVerificationEngine(doc);

    ExternalControllerTelemetry MakeTel(double x, double z, bool vacOn) => new()
    {
        Connected = true,
        PackMlState = "Execute",
        Axes =
        {
            ["Axis_X"] = new("Axis_X", x, x, 0, false, true),
            ["Axis_Z"] = new("Axis_Z", z, z, 0, false, true)
        },
        Vacuums = { ["Vac_HeadNozzle"] = new("Vac_HeadNozzle", vacOn ? -82.0 : 0.0, vacOn) }
    };

    // Mistaught Pick at X=145mm (Loader is at 80mm -> 65mm error!)
    eng.Step(MakeTel(145, 42, false));
    var fAir = eng.Step(MakeTel(145, 42, true));
    Assert(fAir.Scorecard.AirPickFaultCount == 1 && fAir.Scorecard.SuccessfulPickCount == 0,
        "Mistaught Pick coordinate (X=145mm vs 80mm) triggers AIR_PICK_FAULT");

    // Reset vacuum, pick properly at X=80, then release in mid-air at X=275mm!
    eng.Step(MakeTel(80, 42, false));
    eng.Step(MakeTel(80, 42, true));
    eng.Step(MakeTel(275, 20, true));
    var fDrop = eng.Step(MakeTel(275, 20, false));
    Assert(fDrop.Scorecard.MidAirDropFaultCount == 1,
        "Releasing vacuum away from BondStage (X=275mm) triggers PART_DROP_FAULT");
}

// Test 4: Bypassed Safe-Z Interlock Crash Detection (Moving X across Vision Camera at Z=48mm)
{
    var doc = EquipmentLayoutPresets.CreateSemiGantryBonder();
    var eng = new KinematicVerificationEngine(doc);
    var crashTel = new ExternalControllerTelemetry
    {
        Connected = true,
        PackMlState = "Execute",
        Axes =
        {
            ["Axis_X"] = new("Axis_X", 210, 80, -500, true, false),
            ["Axis_Z"] = new("Axis_Z", 48, 48, 0, false, true)
        }
    };
    var fCrash = eng.Step(crashTel);
    Assert(fCrash.Scorecard.CurrentlyColliding && fCrash.Scorecard.CollisionCount == 1,
        "Bypassed Safe-Z moving across X=210mm at Z=48mm detects 3D Mechanical Collision with VisionCamera");
    Assert(fCrash.Scorecard.SafeZBreachWhileMovingCount == 1,
        "Safe-Z breach while horizontal axis moving is flagged");
}

// Test 5: Rotary Index Turntable Parent-Child Orbit Forward Kinematics
{
    var doc = EquipmentLayoutPresets.CreateRotaryIndexTurntable();
    var eng = new KinematicVerificationEngine(doc);
    var rotTel = new ExternalControllerTelemetry
    {
        Connected = true,
        Axes = { ["Axis_Theta"] = new("Axis_Theta", 90.0, 90.0, 0, false, true) }
    };
    var fRot = eng.Step(rotTel);
    var nest1 = fRot.Nodes.First(n => n.Id == "Node_BondStation");
    // IndexTable center=(290,4,0), Nest1 local=(-70,6,0). At +90 deg: rotX = 0, rotZ = -70 -> World=(290, 10, -70)!
    Assert(Math.Abs(nest1.WorldCenterMm.X - 290.0) < 0.1 && Math.Abs(nest1.WorldCenterMm.Z - (-70.0)) < 0.1,
        "Rotary Turntable +90 deg orbits child Nest #1 from (220, 0) to (290, -70)",
        $"Actual=({nest1.WorldCenterMm.X}, {nest1.WorldCenterMm.Y}, {nest1.WorldCenterMm.Z})");
}

// Test 6: Bidirectional Sync with FactoryBuilder Project JSON
{
    var batteryLayout = EquipmentLayoutPresets.CreateBatteryXyzConveyor();
    var syncReport = FactoryBuilderSyncEngine.SynchronizeLayoutToProjectJson(batteryLayout, null, rebuildSequenceForLayout: true);
    Assert(syncReport.Succeeded && syncReport.SyncedAxesCount == 4,
        "Battery XYZ-Theta 3D layout generates 4-axis runnable FactoryBuilder project JSON");

    using var parsed = JsonDocument.Parse(syncReport.ProjectJson);
    var axes = parsed.RootElement.GetProperty("axes").EnumerateArray().ToList();
    var axisY = axes.First(a => a.GetProperty("id").GetString() == "Axis_Y");
    var yPick = axisY.GetProperty("positions").EnumerateArray().First(p => p.GetProperty("id").GetString() == "Pos_PickTray").GetProperty("target").GetDouble();
    var yBond = axisY.GetProperty("positions").EnumerateArray().First(p => p.GetProperty("id").GetString() == "Pos_BondStage").GetProperty("target").GetDouble();
    Assert(Math.Abs(yPick - (-65.0)) < 0.01 && Math.Abs(yBond - 65.0) < 0.01,
        "3D station depth coordinates (-65mm / +65mm) map accurately to Axis_Y teaching positions");

    // Round-trip synthesize back from generated project JSON
    var roundTrip = FactoryBuilderSyncEngine.SynthesizeFromProjectJson(syncReport.ProjectJson);
    Assert(roundTrip.Nodes.Any(n => n.Motion.TargetId == "Axis_Y"),
        "Auto-Synthesizer reconstructs Axis_Y carriage from custom multi-axis project JSON");
}

// Test 7: Parent-Attached Virtual Sensor Co-Movement & LocalYawDeg 90-Degree Rotation
{
    var doc = EquipmentLayoutPresets.CreateSemiGantryBonder();
    var loader = doc.Nodes.First(n => n.Id == "Node_LoaderStation");
    loader.LocalPosMm.X = 195.0;
    loader.LocalPosMm.Z = 45.0;
    loader.LocalYawDeg = 90.0;

    var eng = new KinematicVerificationEngine(doc);
    var frame = eng.Step(null);
    var loaderSensor = frame.Sensors.First(s => s.SensorId == "Sens_LoaderPart");
    Assert(Math.Abs(loaderSensor.WorldCenterMm.X - 195.0) < 0.01 &&
           Math.Abs(loaderSensor.WorldCenterMm.Z - 45.0) < 0.01 &&
           loaderSensor.OutputValue,
        "Parent-attached photo-sensor automatically follows relocated & rotated Station (195, 45) and detects workpiece");

    var bondStage = doc.Nodes.First(n => n.Id == "Node_BondStation");
    bondStage.LocalYawDeg = 90.0;
    var f2 = eng.Step(null);
    var clamp = f2.Nodes.First(n => n.Id == "Node_StageClamp");
    Assert(Math.Abs(clamp.YawDeg - 90.0) < 0.01,
        "Child clamp inherits parent station 90-degree LocalYawDeg orientation");
}

Console.WriteLine($"\nResult: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
