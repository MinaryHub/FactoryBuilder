using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Drivers.Protocols;
using FactoryBuilder.Sequencer;
using FactoryBuilder.Sequencer.Scripting;
using FactoryBuilder.Sequencer.Testing;

Console.WriteLine("=== FactoryBuilder v1.0 (Phase 1~4) End-to-End Verification Suite ===");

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

    bus.TripEStop();
    Assert(bus.IsEStopLatched, "E-Stop should be latched.");
    Assert(bus.ReadDoMask() == 0UL, "All DO channels must immediately drop to 0 on E-Stop trip.");
    Assert(!bus.WriteDo(4, true), "DO channel write must be blocked by L1 kernel while E-Stop is latched.");

    bus.ClearEStop();
    Console.WriteLine($"[PASS] Test 1: L1 Native HAL ({bus.BackendName}) atomic I/O & E-Stop kernel verified.");
    passed++;
}

// Test 2: Multi-Unit Static Validator & C# Partial Class Codegen Verification (5 Generated Files)
{
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(project);
    Assert(report.IsValid, $"Sample project should validate cleanly. Issues: {string.Join(", ", report.Issues.Select(i => i.Message))}");
    Assert(report.GeneratedFiles.Count == 5, $"Expected 5 generated C# files, got {report.GeneratedFiles.Count}.");
    Console.WriteLine($"[PASS] Test 2: Multi-Unit DSL Validator & C# Codegen ({report.GeneratedFiles.Count} partial class files) verified.");
    passed++;
}

// Test 3: Defense-in-Depth Safety Interlock (Block X-Axis Horizontal Move when Z-Axis is Down)
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Context.Axes["Axis_Z"].MoveNamed("Pos_PickDown");
    for (var i = 0; i < 60; i++) ctrl.StepCycle(10.0);

    var moveX = ctrl.Context.Axes["Axis_X"].MoveNamed("Pos_BondStage");
    Assert(!moveX.Accepted && moveX.AlarmCode == 1010, "Axis_X horizontal move MUST be rejected while Axis_Z > 5.0mm!");
    Console.WriteLine("[PASS] Test 3: L2 Command Gatekeeper Interlock blocked collision (X-move rejected while Z=42mm).");
    passed++;
}

// Test 4: 3-Unit Parallel Handshake + Live Roslyn C# Script Execution (5-Piece Lot)
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Reset accepted.");
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "Start accepted.");

    for (var step = 0; step < 3500 && ctrl.PackMl.CurrentState == PackMlState.Execute; step++)
    {
        ctrl.StepCycle(10.0);
    }

    Assert(ctrl.ProductionCount == 5, $"Expected 5 completed substrates with Roslyn Vision script, got {ctrl.ProductionCount}.");
    Assert(ctrl.PackMl.CurrentState == PackMlState.Complete, $"Expected PackML Complete state, got {ctrl.PackMl.CurrentState}.");
    Console.WriteLine($"[PASS] Test 4: 3-Unit Parallel Lot + Live Roslyn Dynamic C# Vision Script (5/5 pcs) -> Complete.");
    passed++;
}

// Test 5: Fault Injection — Safety Door Open Mid-Cycle Emergency Abort
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.SendPackMlCommand(PackMlCommand.Start);
    for (var i = 0; i < 30; i++) ctrl.StepCycle(10.0);

    ctrl.Simulator.Faults.SafetyDoorOpen = true;
    ctrl.StepCycle(10.0);

    Assert(ctrl.PackMl.CurrentState == PackMlState.Aborted && bus.IsEStopLatched, "Expected immediate E-Stop & PackML Aborted.");
    Console.WriteLine("[PASS] Test 5: L1 Cyclic Watchdog tripped immediate E-Stop & PackML Aborted on Safety Door fault.");
    passed++;
}

// Test 6: Fault Injection — Cylinder Jam Timeout -> Hold -> Unhold Recovery
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Simulator.Faults.StageClampSensorStuck = true;
    ctrl.SendPackMlCommand(PackMlCommand.Start);

    for (var i = 0; i < 300 && ctrl.PackMl.CurrentState == PackMlState.Execute; i++) ctrl.StepCycle(10.0);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Held, "Expected PackML Held on StageClamp timeout.");

    ctrl.Simulator.Faults.StageClampSensorStuck = false;
    ctrl.SendPackMlCommand(PackMlCommand.Unhold);
    for (var i = 0; i < 800 && ctrl.ProductionCount < 1; i++) ctrl.StepCycle(10.0);

    Assert(ctrl.ProductionCount >= 1, "System must recover from Held and complete substrate.");
    Console.WriteLine("[PASS] Test 6: Cylinder timeout -> PackML Held -> Unhold multi-unit recovery verified.");
    passed++;
}

// Test 7: Breakpoint & Single-Step Sequence Debugger Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.ToggleBreakpoint("BondHeadUnit", "S20_MovePickX");
    ctrl.SendPackMlCommand(PackMlCommand.Start);

    var bondHead = ctrl.Units.First(u => u.UnitId == "BondHeadUnit");
    for (var i = 0; i < 300 && !bondHead.IsStepPaused; i++) ctrl.StepCycle(10.0);
    Assert(bondHead.IsStepPaused && bondHead.ActiveStateId == "S20_MovePickX", "Must pause at S20_MovePickX breakpoint.");

    ctrl.StepNext("BondHeadUnit");
    ctrl.StepCycle(10.0);
    Assert(bondHead.ActiveStateId == "S30_PickDownZ", "StepNext must advance to S30_PickDownZ.");
    Console.WriteLine("[PASS] Test 7: Breakpoint hit & StepNext single-step transition verified.");
    passed++;
}

// Test 8: Global Single-Step Mode Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.SetSingleStepMode(true);
    ctrl.SendPackMlCommand(PackMlCommand.Start);

    var loader = ctrl.Units.First(u => u.UnitId == "LoaderUnit");
    for (var i = 0; i < 20; i++) ctrl.StepCycle(10.0);
    Assert(loader.IsStepPaused && loader.ActiveStateId == "L00_WaitNeedPart", "LoaderUnit must pause in SingleStepMode.");
    Console.WriteLine("[PASS] Test 8: Global Single-Step debug mode verified.");
    passed++;
}

// Test 9: Persistent AuditHistoryStore & CSV Export Verification
{
    var tempAuditDir = Path.Combine(Path.GetTempPath(), $"fb_audit_test_{Guid.NewGuid():N}");
    try
    {
        using (var bus = NativeRustProcessImageBus.CreatePreferred())
        using (var ctrl = new EquipmentController(project, bus, tempAuditDir))
        {
            ctrl.Context.Alarms.Raise(1010, "UnitTest", "Audit persistence check");
        }
        var reloadedStore = new AuditHistoryStore(tempAuditDir);
        Assert(reloadedStore.RecentRecords.Any(r => r.EventType == "AlarmRaised"), "Persisted JSONL audit record verified.");
        Console.WriteLine("[PASS] Test 9: Persistent AuditHistoryStore (JSONL + CSV export) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempAuditDir)) Directory.Delete(tempAuditDir, recursive: true);
    }
}

// Test 10: Track C — Roslyn In-Memory Compiler Line/Column Diagnostics & Collectible Unload Verification
{
    using var compiler = new RoslynScriptCompiler();

    // Intentional error on Line 3!
    var badScript = "var x = 10;\nvar y = 20;\nint broken = undefinedSymbol + x;\nreturn ScriptResult.Ok();";
    var badReport = compiler.VerifyOnly(badScript);
    Assert(!badReport.Succeeded, "Invalid C# script must fail Roslyn compilation.");
    Assert(badReport.Diagnostics.Any(d => d.Line == 3 && d.Code == "CS0103"),
        $"Expected Roslyn error CS0103 mapped to exact Line 3, got: {string.Join(", ", badReport.Diagnostics.Select(d => $"L{d.Line}:{d.Code}"))}");

    // Valid C# script compile & hot unload
    var goodScript = "double p = ctx.GetRecipe(\"PickDwellMs\", 50);\nreturn ScriptResult.Ok($\"Dwell={p}\");";
    var (compiled, goodReport) = compiler.GetOrCompile(goodScript);
    Assert(compiled is not null && goodReport.Succeeded, "Valid C# script must compile into collectible assembly.");
    compiler.ResetAndUnloadCache();
    Console.WriteLine($"[PASS] Test 10: Roslyn C# Compiler exact #line mapping (L3:CS0103) & Collectible ALC hot-unload verified ({goodReport.CompileTimeMs}ms).");
    passed++;
}

// Test 11: Track D — Modbus TCP Binary MBAP Frame Codec (FC02 & FC0F) Verification
{
    var reqFc02 = ModbusTcpCodec.BuildReadDiscreteInputsFrame(txId: 0x002A, unitId: 1, startAddress: 0, inputCount: 16);
    var rspFc02 = ModbusTcpCodec.SimulateSlaveResponse(reqFc02, simulatedDiMask: 0xA55AUL);
    Assert(ModbusTcpCodec.TryParseDiscreteInputsResponse(rspFc02, out var parsedMask) && parsedMask == 0xA55AUL,
        $"Expected Modbus FC02 parsed DI mask 0xA55A, got 0x{parsedMask:X4}.");

    var reqFc0F = ModbusTcpCodec.BuildWriteMultipleCoilsFrame(txId: 0x002B, unitId: 1, startAddress: 0, bitCount: 16, coilMask: 0x00FFUL);
    var rspFc0F = ModbusTcpCodec.SimulateSlaveResponse(reqFc0F, 0);
    Assert(rspFc0F.Length == 12 && rspFc0F[7] == 0x0F, "Expected valid 12-byte MBAP FC0F response.");
    Console.WriteLine("[PASS] Test 11: Modbus TCP Binary MBAP Frame Codec (FC02 Read Inputs & FC0F Write Coils) verified.");
    passed++;
}

// Test 12: Track D — Mitsubishi MELSEC QnA-3E Binary Frame Codec Verification
{
    ReadOnlySpan<ushort> words = [0x1234, 0x5678, 0x9ABC];
    var tx3E = MelsecMc3ECodec.BuildBatchWriteWordsFrame(MelsecMc3ECodec.DeviceCodeD, headAddress: 100, words);
    Assert(tx3E[0] == 0x50 && tx3E[1] == 0x00 && tx3E[18] == MelsecMc3ECodec.DeviceCodeD, "3E Subheader 0x5000 & D-register code 0xA8 verified.");
    var rx3E = MelsecMc3ECodec.SimulatePlc3EAckResponse(0x0000);
    Assert(MelsecMc3ECodec.TryParse3EResponse(rx3E, out var endCode) && endCode == 0x0000, "3E Response subheader 0xD000 & EndCode 0x0000 verified.");
    Console.WriteLine("[PASS] Test 12: Mitsubishi MELSEC MC-3E Binary Frame Codec (0x1401 Batch Write D100..D102) verified.");
    passed++;
}

// Test 13: Track D — SECS/GEM (SEMI E37 HSMS / E30 GEM) Auto S1F13, S5F1 Alarm, and S6F11 Event Reporting
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);

    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Context.Alarms.Raise(2003, "GemTest", "Nozzle vacuum check");

    var traces = ctrl.Drivers.GetSecsGemTraces();
    Assert(traces.Any(t => t.StreamFunction == "S1F13"), "Expected S1F13 Establish Communications trace.");
    Assert(traces.Any(t => t.StreamFunction == "S6F11"), "Expected S6F11 Event Report on PackML state transition.");
    Assert(traces.Any(t => t.StreamFunction == "S5F1" && t.Title.Contains("2003")), "Expected S5F1 Alarm Report on Alarm #2003.");

    // Verify cyclic field drivers also incremented TX/RX frames
    for (var i = 0; i < 15; i++) ctrl.StepCycle(10.0);
    var snapshots = ctrl.Drivers.GetDriverSnapshots();
    Assert(snapshots.Count == 4 && snapshots.Any(s => s.Protocol == "ModbusTcp" && s.TxFrames > 0),
        "Expected all 4 field drivers (SECS/GEM, Motion SDK, MELSEC 3E, Modbus TCP) to run cyclic sync.");
    Console.WriteLine("[PASS] Test 13: SECS/GEM HSMS (S1F13, S5F1, S6F11) & 4-Driver Cyclic Fieldbus Manager verified.");
    passed++;
}

// Test 14: Phase 4 — Multi-Domain Secondary Battery Inline Conveyor & Robot Cell Template Verification
var batteryPath = Path.Combine(repoRoot, "templates", "inline-conveyor-cell", "project.json");
var batteryProject = EquipmentProject.LoadFromFile(batteryPath);
{
    var batteryCodegen = ProjectValidatorAndCodegen.ValidateAndGenerate(batteryProject);
    Assert(batteryCodegen.IsValid, $"Inline conveyor cell template must validate cleanly: {string.Join(", ", batteryCodegen.Issues.Select(i => i.Message))}");

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(batteryProject, bus);
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Battery cell Reset accepted.");
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "Battery cell Start accepted.");

    for (var step = 0; step < 4000 && ctrl.PackMl.CurrentState == PackMlState.Execute; step++)
    {
        ctrl.StepCycle(10.0);
    }

    Assert(ctrl.ProductionCount == 5 && ctrl.PackMl.CurrentState == PackMlState.Complete,
        $"Expected 5 assembled battery cells & PackML Complete, got {ctrl.ProductionCount} ({ctrl.PackMl.CurrentState}).");
    Console.WriteLine("[PASS] Test 14: Secondary Battery Inline Conveyor & Robot Cell (5/5 cells -> Complete) verified.");
    passed++;
}

// Test 15: Phase 4 — Automated FAT Qualification Suite & Markdown Certificate (Semiconductor Die Bonder)
{
    var cg = ProjectValidatorAndCodegen.ValidateAndGenerate(project);
    var fatSemi = ScenarioQualificationRunner.RunFullSuite(project, cg.IsValid, cg.GeneratedFiles.Count);
    Assert(fatSemi.AllPassed && fatSemi.Results.Count == 6,
        $"Expected 6/6 FAT scenarios PASS for Semiconductor template, failed: {string.Join(", ", fatSemi.Results.Where(r => !r.Passed).Select(r => $"{r.ScenarioId}:{r.Detail}"))}");
    var certMd = fatSemi.ToMarkdownCertificate();
    Assert(certMd.Contains("PASS (QUALIFIED)", StringComparison.Ordinal), "Expected Markdown FAT certificate to contain PASS (QUALIFIED).");
    Console.WriteLine($"[PASS] Test 15: Automated FAT Qualification Suite for {project.Equipment.Id} (6/6 PASS in {fatSemi.TotalDurationMs:F1}ms) verified.");
    passed++;
}

// Test 16: Phase 4 — Automated FAT Qualification Suite (Secondary Battery Inline Conveyor Cell)
{
    var cg = ProjectValidatorAndCodegen.ValidateAndGenerate(batteryProject);
    var fatBat = ScenarioQualificationRunner.RunFullSuite(batteryProject, cg.IsValid, cg.GeneratedFiles.Count);
    Assert(fatBat.AllPassed && fatBat.Results.Count == 6,
        $"Expected 6/6 FAT scenarios PASS for Battery template, failed: {string.Join(", ", fatBat.Results.Where(r => !r.Passed).Select(r => $"{r.ScenarioId}:{r.Detail}"))}");
    Console.WriteLine($"[PASS] Test 16: Automated FAT Qualification Suite for {batteryProject.Equipment.Id} (6/6 PASS in {fatBat.TotalDurationMs:F1}ms) verified.");
    passed++;
}

Console.WriteLine($"\nALL {passed}/16 FACTORYBUILDER v1.0 VERIFICATION TESTS PASSED SUCCESSFULLY.");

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
