using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Sequencer;

Console.WriteLine("=== FactoryBuilder Phase 1 End-to-End Verification Suite ===");

var repoRoot = FindRepoRoot(AppContext.BaseDirectory)
               ?? throw new InvalidOperationException("Could not locate FactoryBuilder repository root.");
var samplePath = Path.Combine(repoRoot, "templates", "semi-pick-and-place", "project.json");
var project = EquipmentProject.LoadFromFile(samplePath);

var passed = 0;

// Test 1: L1 Native Rust HAL Process Image & Atomic E-Stop Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    Assert(bus.BackendName.Contains("Rust", StringComparison.OrdinalIgnoreCase),
        $"Expected Rust Native HAL DLL to load, got: {bus.BackendName}");

    bus.WriteDi(2, true);
    Assert(bus.ReadDi(2), "DI channel 2 should read true.");

    Assert(bus.WriteDo(4, true), "DO channel 4 write should succeed when E-Stop is clear.");
    Assert(bus.ReadDo(4), "DO channel 4 should read true.");

    bus.TripEStop();
    Assert(bus.IsEStopLatched, "E-Stop should be latched.");
    Assert(bus.ReadDoMask() == 0UL, "All DO channels must immediately drop to 0 on E-Stop trip.");
    Assert(!bus.WriteDo(4, true), "DO channel write must be blocked by L1 kernel while E-Stop is latched.");

    bus.ClearEStop();
    Assert(!bus.IsEStopLatched, "E-Stop should clear.");
    Console.WriteLine($"[PASS] Test 1: L1 Native HAL ({bus.BackendName}) atomic I/O & E-Stop kernel verified.");
    passed++;
}

// Test 2: Static Project Validator & C# Partial Class Codegen Verification
{
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(project);
    Assert(report.IsValid, $"Sample project should validate cleanly. Issues: {string.Join(", ", report.Issues.Select(i => i.Message))}");
    Assert(report.GeneratedFiles.Count == 3, $"Expected 3 generated C# files, got {report.GeneratedFiles.Count}.");
    Assert(report.GeneratedFiles.Any(f => f.FileName == "DieBonder_Cell01.Devices.g.cs" && f.Content.Contains("Axis_XPositions")),
        "Generated Devices partial class must include strongly-typed axis position constants.");
    Console.WriteLine($"[PASS] Test 2: DSL Static Validator & C# Codegen ({report.GeneratedFiles.Count} partial class files) verified.");
    passed++;
}

// Test 3: Defense-in-Depth Safety Interlock (Block X-Axis Horizontal Move when Z-Axis is Down)
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "PackML Reset should succeed.");
    Assert(ctrl.PackMl.CurrentState == PackMlState.Idle, "State should be Idle after Reset.");

    // Move Z down to Pick height (42.0mm > 5.0mm safe limit)
    var moveZ = ctrl.Context.Axes["Axis_Z"].MoveNamed("Pos_PickDown");
    Assert(moveZ.Accepted, "Axis_Z downward move should be permitted.");
    for (var i = 0; i < 60; i++) ctrl.StepCycle(10.0);
    Assert(ctrl.Context.Axes["Axis_Z"].IsInNamedPosition("Pos_PickDown"), "Axis_Z should reach Pos_PickDown (42mm).");

    // Now attempt to move Axis_X while Axis_Z is at 42mm -> MUST BE BLOCKED by INTLK_X_SAFE_Z_HEIGHT!
    var moveX = ctrl.Context.Axes["Axis_X"].MoveNamed("Pos_BondStage");
    Assert(!moveX.Accepted, "Axis_X horizontal move MUST be rejected while Axis_Z > 5.0mm!");
    Assert(moveX.AlarmCode == 1010, $"Expected interlock alarm 1010, got {moveX.AlarmCode}.");
    Console.WriteLine("[PASS] Test 3: L2 Command Gatekeeper Interlock blocked collision (X-move rejected while Z=42mm).");
    passed++;
}

// Test 4: Full Virtual Commissioning (SIL) Lot Execution (5 Complete Pick-Align-Bond Cycles)
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Reset accepted.");
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "Start accepted.");
    Assert(ctrl.PackMl.CurrentState == PackMlState.Execute, "PackML should enter Execute.");

    // Step simulation up to 25 simulated seconds to finish 5 cycles
    var maxSteps = 2500;
    for (var step = 0; step < maxSteps && ctrl.PackMl.CurrentState == PackMlState.Execute; step++)
    {
        ctrl.StepCycle(10.0);
    }

    var headUnit = ctrl.Units[0];
    Assert(headUnit.CompletedCycles == 5, $"Expected 5 completed cycles for QFN lot, got {headUnit.CompletedCycles}.");
    Assert(ctrl.PackMl.CurrentState == PackMlState.Complete, $"Expected PackML Complete state after lot, got {ctrl.PackMl.CurrentState}.");
    Assert(!ctrl.Context.Alarms.HasAnyAlarm, "Zero alarms should occur during normal SIL lot run.");
    Console.WriteLine($"[PASS] Test 4: Full SIL Pick-Vision-Bond Lot (5/5 cycles, LastCycle={headUnit.LastCycleTimeMs}ms) -> PackML Complete.");
    passed++;
}

// Test 5: Fault Injection — Safety Door Open Mid-Cycle Emergency Abort
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.SendPackMlCommand(PackMlCommand.Start);
    for (var i = 0; i < 30; i++) ctrl.StepCycle(10.0);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Execute, "Running in Execute.");

    // Inject safety door opening mid-run!
    ctrl.Simulator.Faults.SafetyDoorOpen = true;
    ctrl.StepCycle(10.0);

    Assert(ctrl.PackMl.CurrentState == PackMlState.Aborted, $"Expected immediate PackML Aborted on Safety Door open, got {ctrl.PackMl.CurrentState}.");
    Assert(bus.IsEStopLatched, "L1 Kernel E-Stop must be latched on critical safety door violation.");
    Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 1002), "Alarm 1002 (ALM_SAFETY_DOOR_OPEN) must be active.");
    Console.WriteLine("[PASS] Test 5: L1 Cyclic Watchdog tripped immediate E-Stop & PackML Aborted on Safety Door fault.");
    passed++;
}

// Test 6: Fault Injection — Cylinder Jam Timeout -> Hold -> Fault Clear & Unhold Recovery
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Simulator.Faults.StageClampSensorStuck = true;
    ctrl.SendPackMlCommand(PackMlCommand.Start);

    for (var i = 0; i < 250 && ctrl.PackMl.CurrentState == PackMlState.Execute; i++)
    {
        ctrl.StepCycle(10.0);
    }

    Assert(ctrl.PackMl.CurrentState == PackMlState.Held, $"Expected PackML Held on StageClamp timeout, got {ctrl.PackMl.CurrentState}.");
    Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 2001), "Alarm 2001 (ALM_STAGE_CLAMP_TIMEOUT) must be raised.");

    // Fix jammed sensor and Unhold (Resume) without losing lot progress!
    ctrl.Simulator.Faults.StageClampSensorStuck = false;
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Unhold).Accepted, "Unhold should succeed.");
    Assert(ctrl.PackMl.CurrentState == PackMlState.Execute, "PackML resumed Execute.");

    for (var i = 0; i < 600 && ctrl.Units[0].CompletedCycles < 1; i++)
    {
        ctrl.StepCycle(10.0);
    }
    Assert(ctrl.Units[0].CompletedCycles >= 1, "Unit must recover cleanly from Held state and finish cycle.");
    Console.WriteLine("[PASS] Test 6: Cylinder timeout -> PackML Held -> Unhold seamless sequence recovery verified.");
    passed++;
}

Console.WriteLine($"\nALL {passed}/6 VERIFICATION TESTS PASSED SUCCESSFULLY.");

static string? FindRepoRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "templates")) &&
            Directory.Exists(Path.Combine(dir.FullName, "schemas")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    return null;
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        Console.Error.WriteLine($"[ASSERT FAILED] {message}");
        Environment.Exit(1);
    }
}
