using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Analytics;
using FactoryBuilder.Core.Diagnostics;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Logistics;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.MotionAndRt;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Core.Production;
using FactoryBuilder.Core.Traceability;
using FactoryBuilder.Core.Vision;
using FactoryBuilder.Drivers;
using FactoryBuilder.Drivers.HardwareSdk;
using FactoryBuilder.Drivers.Protocols;
using FactoryBuilder.Sequencer;
using FactoryBuilder.Sequencer.Scripting;
using FactoryBuilder.Sequencer.Testing;

Console.WriteLine("=== FactoryBuilder v2.0 End-to-End Verification Suite ===");

var repoRoot = FindRepoRoot(AppContext.BaseDirectory)
               ?? throw new InvalidOperationException("Could not locate FactoryBuilder repository root.");
var samplePath = Path.Combine(repoRoot, "templates", "semi-pick-and-place", "project.json");
var project = EquipmentProject.LoadFromFile(samplePath);

var passed = 0;

// 두 묶음을 나눠 동시에 돌릴 수 있다: `-- --new` 는 76번부터, `-- --core` 는 75번까지
if (args.Contains("--new"))
{
    var only = CompletenessTests.RunAll(repoRoot);
    Console.WriteLine($"=== ALL {only}/{only} NEW TESTS PASSED ===");
    return 0;
}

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
    Assert(snapshots.Count >= 5 && snapshots.Any(s => s.Protocol == "ModbusTcp" && s.TxFrames > 0),
        "Expected all configured field drivers (SECS/GEM, Motion SDK, MELSEC 3E, Modbus TCP, OPC-UA) to run cyclic sync.");
    Console.WriteLine($"[PASS] Test 13: SECS/GEM HSMS (S1F13, S5F1, S6F11) & {snapshots.Count}-Driver Cyclic Fieldbus Manager verified.");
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

// Test 17: Phase 5 — Siemens S7 ISO-on-TCP (TPKT + COTP + S7Comm 0x32) Binary Frame Codec Verification
{
    ReadOnlySpan<ushort> dbWords = [0x00FF, 0x000A, 0x0DAC, 0x0190];
    var txS7 = SiemensS7Codec.BuildWriteDbWordsFrame(pduRef: 42, dbNumber: 100, startByteOffset: 0, dbWords);
    Assert(txS7[0] == 0x03 && txS7[5] == 0xF0 && txS7[7] == 0x32 && txS7[17] == 0x05, "Expected valid TPKT/COTP/S7Comm WriteVar header.");
    var rxS7 = SiemensS7Codec.SimulateS7WriteAckResponse(pduRef: 42, itemReturnCode: 0xFF);
    Assert(SiemensS7Codec.TryParseS7WriteAck(rxS7, out var parsedPdu, out var s7Ok) && parsedPdu == 42 && s7Ok, "Expected valid S7 Ack_Data 0xFF.");
    Console.WriteLine("[PASS] Test 17: Siemens S7 ISO-on-TCP (TPKT/COTP/S7Comm DB100 Write & Ack 0xFF) verified.");
    passed++;
}

// Test 18: Phase 5 — LS Electric XGT FENet ("LSIS-XGT" 20B Header + %DB0200 Write) Binary Codec Verification
{
    ReadOnlySpan<byte> payload = [0x01, 0x02, 0x03, 0x04, 0x10, 0x00, 0x20, 0x00];
    var txXgt = LsXgtFenetCodec.BuildContinuousWriteBytesFrame(invokeId: 77, "%DB0200", payload);
    Assert(txXgt[0] == (byte)'L' && txXgt[5] == (byte)'X' && txXgt[13] == 0x33, "Expected LSIS-XGT client header 0x33.");
    var rxXgt = LsXgtFenetCodec.SimulateXgtWriteAckResponse(invokeId: 77, errorStatus: 0x0000);
    Assert(LsXgtFenetCodec.TryParseXgtWriteAck(rxXgt, out var invId, out var errState) && invId == 77 && errState == 0, "Expected valid XGT 0x0059 Write Ack.");
    Console.WriteLine("[PASS] Test 18: LS Electric XGT FENet ('LSIS-XGT' %DB0200 Continuous Write & Checksum) verified.");
    passed++;
}

// Test 19: Phase 5 — OPC-UA Binary TCP ("MSGF") & Live Equipment Information Model Node Bridge Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(batteryProject, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    for (var i = 0; i < 12; i++) ctrl.StepCycle(10.0);

    var opcNodes = ctrl.Drivers.GetOpcUaNodes();
    Assert(opcNodes.Count >= 8 && opcNodes.Any(n => n.NodeId.Contains("Axis_X.ActualPos")),
        $"Expected live OPC-UA AddressSpace nodes, got {opcNodes.Count}.");
    var drvs = ctrl.Drivers.GetDriverSnapshots();
    Assert(drvs.Any(d => d.Protocol == "SiemensS7" && d.RxFrames > 0) && drvs.Any(d => d.Protocol == "LsXgtFenet" && d.RxFrames > 0),
        "Expected SiemensS7 and LsXgtFenet drivers active in inline-conveyor-cell template.");
    Console.WriteLine($"[PASS] Test 19: OPC-UA Live AddressSpace ({opcNodes.Count} nodes) + S7/XGT Multi-PLC Cyclic Sync verified.");
    passed++;
}

// Test 20: Phase 5 — Role-Based Access Control (RBAC: Operator / Engineer / Admin PIN Verification)
{
    var auth = new UserRoleAuthManager();
    Assert(!auth.TryAuthenticate("Engineer", "0000", out _, out _), "Wrong PIN must be rejected for Engineer.");
    Assert(auth.TryAuthenticate("Engineer", "1234", out var engSession, out _) && engSession is not null, "Default Engineer PIN 1234 must succeed.");
    Assert(auth.ResolveRole(engSession!.Token, "Operator") == UserRole.Engineer, "Valid Engineer token must resolve to Engineer.");
    Assert(!UserRoleAuthManager.IsPermitted(UserRole.Operator, UserRole.Engineer), "Operator must be blocked from Engineer operations.");
    Assert(auth.TryAuthenticate("Admin", "9999", out var admSession, out _) && admSession!.Role == UserRole.Admin, "Admin PIN 9999 must succeed.");
    Console.WriteLine("[PASS] Test 20: Role-Based Access Control (Operator lock, Engineer/Admin PIN auth) verified.");
    passed++;
}

// Test 21: Phase 5 — Project Snapshot Store & Git-Friendly Semantic Diff Engine Verification
{
    var tempSnapDir = Path.Combine(Path.GetTempPath(), $"fb_snap_test_{Guid.NewGuid():N}");
    try
    {
        var store = new ProjectSnapshotStore(tempSnapDir);
        var snapMeta = store.CreateSnapshot(project, "Baseline_Test", "Engineer");
        var loaded = store.LoadSnapshot(project.Equipment.Id, snapMeta.SnapshotId);
        Assert(loaded is not null, "Saved project snapshot must reload cleanly.");

        var modified = EquipmentProject.LoadFromFile(samplePath);
        modified.Axes.First(a => a.Id == "Axis_X").Positions.First(p => p.Id == "Pos_BondStage").Target += 2.5;
        modified.Recipes[0].Parameters["PickDwellMs"] = 99.0;

        var diff = ProjectVersionDiffEngine.Compare(loaded!.Value.Project, modified, "Baseline", "Modified");
        Assert(diff.TotalChanges == 2 &&
               diff.SemanticChanges.Any(c => c.Category == "Teaching") &&
               diff.SemanticChanges.Any(c => c.Category == "Recipe") &&
               diff.UnifiedDiffText.Contains("@@"),
            $"Expected 2 semantic changes (Teaching + Recipe) & unified diff hunks, got {diff.TotalChanges}.");
        Console.WriteLine("[PASS] Test 21: Project Snapshot Store & Semantic/Unified Diff Engine (Teaching + Recipe delta) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempSnapDir)) Directory.Delete(tempSnapDir, recursive: true);
    }
}

// Test 22: Phase 5 — 100Hz Digital Storage Oscilloscope Ring Buffer & Step Bottleneck Profiler Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.SendPackMlCommand(PackMlCommand.Start);
    for (var i = 0; i < 650 && ctrl.ProductionCount < 1; i++) ctrl.StepCycle(10.0);

    var samples = ctrl.TraceBuffer.GetSamples(200);
    var csv = ctrl.TraceBuffer.ExportCsv();
    var stepTimings = ctrl.GetAllStepTimings();
    Assert(samples.Count >= 100 && csv.Contains("AxisX_PosMm", StringComparison.Ordinal), $"Expected >=100 DSO waveform samples & CSV header, got {samples.Count}.");
    Assert(stepTimings.Count >= 8 && stepTimings.Any(s => s.UnitId == "BondHeadUnit" && s.AvgDurationMs > 0),
        $"Expected per-step bottleneck timings to be recorded, got {stepTimings.Count}.");
    Console.WriteLine($"[PASS] Test 22: 100Hz DSO Waveform Ring Buffer ({samples.Count} pts) & Step Bottleneck Profiler ({stepTimings.Count} steps) verified.");
    passed++;
}

// Test 23: Phase 6 — Ajinextek AXL (AXL.dll) Dynamic P/Invoke Binding & SIL Register Frame Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Context.Axes["Axis_X"].MoveNamed("Pos_BottomVision");
    ctrl.Drivers.StepDrivers(ctrl.Context, 20.0);

    var sdks = ctrl.Drivers.GetHardwareSdkDiagnostics();
    var axlDiag = sdks.FirstOrDefault(s => s.Protocol == "AjinAxl");
    var axlSnap = ctrl.Drivers.GetDriverSnapshots().First(d => d.Id == "DRV_MOTION_AXL");
    Assert(axlDiag is not null && axlDiag.NativeDllName == "AXL.dll", "Expected Ajinextek AXL SDK diagnostic snapshot.");
    Assert(axlSnap.LastFrameHex.StartsWith("41584C31", StringComparison.Ordinal) && axlDiag!.LastApiTrace.Contains("AxmMoveStartPos", StringComparison.Ordinal),
        $"Expected 'AXL1' (0x41584C31) frame & AxmMoveStartPos trace, got {axlSnap.LastFrameHex} / {axlDiag.LastApiTrace}");
    Console.WriteLine($"[PASS] Test 23: Ajinextek AXL SDK Binding ({axlDiag.ExecutionMode}, '{axlDiag.LastApiTrace}') verified.");
    passed++;
}

// Test 24: Phase 6 — ACS Motion SPiiPlus (ACSCL_x64.dll) Native Adapter & PEG Pulse Telemetry Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Context.Bus.WriteDo(ctrl.Context.IoBySymbol["DO_VisionTrigger"].Channel, true);
    ctrl.Context.Axes["Axis_X"].MoveNamed("Pos_BondStage");
    ctrl.Drivers.StepDrivers(ctrl.Context, 20.0);

    var acsDiag = ctrl.Drivers.GetHardwareSdkDiagnostics().FirstOrDefault(s => s.Protocol == "AcsMotion");
    var acsSnap = ctrl.Drivers.GetDriverSnapshots().First(d => d.Id == "DRV_ACS_GANTRY");
    Assert(acsDiag is not null && acsDiag.NativeDllName == "ACSCL_x64.dll", "Expected ACS Motion SPiiPlus SDK diagnostic snapshot.");
    Assert(acsSnap.LastFrameHex.StartsWith("41435343", StringComparison.Ordinal) && acsDiag!.LastApiTrace.Contains("acsc_ToPoint", StringComparison.Ordinal),
        $"Expected 'ACSC' (0x41435343) UMP packet & acsc_ToPoint trace, got {acsSnap.LastFrameHex}");
    Console.WriteLine($"[PASS] Test 24: ACS Motion SPiiPlus SDK Binding ({acsDiag.ExecutionMode}, PEG=1) verified.");
    passed++;
}

// Test 25: Phase 6 — EtherCAT Master (CoE CiA-402 PDO LRW 0x0C + Beckhoff TwinCAT ADS Frame) Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Drivers.StepDrivers(ctrl.Context, 20.0);

    var slaves = ctrl.Drivers.GetEtherCatSlaves();
    var ecDiag = ctrl.Drivers.GetHardwareSdkDiagnostics().First(s => s.Protocol == "EtherCatMaster");
    var adsFrame = EtherCatPdoCodec.BuildTwinCatAdsReadWriteFrame(77, 0xF020, 0x0000, 16, [0x01, 0x02, 0x03, 0x04]);

    Assert(slaves.Count >= 6 && slaves.All(s => s.AlState == "OP (0x08)"), $"Expected >=6 EtherCAT slaves in OP (0x08), got {slaves.Count}.");
    Assert(ecDiag.ActualWkc == ecDiag.ExpectedWkc && ecDiag.ExpectedWkc >= 12, $"Expected WKC match >=12, got {ecDiag.ActualWkc}/{ecDiag.ExpectedWkc}.");
    Assert(adsFrame.Length == 58 && adsFrame[22] == 0x09, $"Expected 58-byte TwinCAT ADS ReadWrite (0x0009) frame, got {adsFrame.Length}B.");
    Console.WriteLine($"[PASS] Test 25: EtherCAT Master CoE CiA-402 ({slaves.Count} Slaves OP, WKC={ecDiag.ActualWkc}/{ecDiag.ExpectedWkc}) & TwinCAT ADS Codec verified.");
    passed++;
}

// Test 26: Phase 6 — Sub-Pixel ZNCC Fiducial Template Matcher & Parabolic Peak Refinement Verification
{
    const double injectedDu = 5.35;
    const double injectedDv = -3.65;
    var gray = FiducialVisionProcessor.RenderSyntheticDieFrame(injectedDu, injectedDv, angleDeg: 0.0, injectSurfaceDefect: false, occludeFiducial: false, seed: 777);
    var left = FiducialVisionProcessor.MatchFiducialSubPixel(gray, (int)FiducialVisionProcessor.RefLeftFiducialU, (int)FiducialVisionProcessor.RefLeftFiducialV);
    var right = FiducialVisionProcessor.MatchFiducialSubPixel(gray, (int)FiducialVisionProcessor.RefRightFiducialU, (int)FiducialVisionProcessor.RefRightFiducialV);

    var measuredDu = ((left.SubPixelU + right.SubPixelU) * 0.5) - FiducialVisionProcessor.RefCenterU;
    var measuredDv = ((left.SubPixelV + right.SubPixelV) * 0.5) - FiducialVisionProcessor.RefCenterV;
    var errPx = Math.Sqrt(Math.Pow(measuredDu - injectedDu, 2) + Math.Pow(measuredDv - injectedDv, 2));

    Assert(left.Found && right.Found && left.ZnccScore > 0.85 && right.ZnccScore > 0.85,
        $"Expected high ZNCC fiducial correlation >0.85, got L={left.ZnccScore}, R={right.ZnccScore}.");
    Assert(errPx < 0.35, $"Expected sub-pixel registration error < 0.35 px, got {errPx:F4} px (du={measuredDu:F3}, dv={measuredDv:F3}).");
    Console.WriteLine($"[PASS] Test 26: Sub-Pixel ZNCC Fiducial Matcher (ZNCC={left.ZnccScore:F3}, SubPixelErr={errPx:F3}px) verified.");
    passed++;
}

// Test 27: Phase 6 — N-Point / 3-Point (X, Y, Theta) Least-Squares Hand-Eye Calibration Matrix Solver Verification
{
    const double targetScaleMmPerPx = 0.0125; // 12.5 um/px
    const double targetRotDeg = 2.35;
    var rad = targetRotDeg * Math.PI / 180.0;
    var c = Math.Cos(rad) * targetScaleMmPerPx;
    var s = Math.Sin(rad) * targetScaleMmPerPx;

    var calPts = new List<CalibrationPointPair>
    {
        new(1, 80.0, 60.0, c * -40.0 - s * -30.0 + 1.50, s * -40.0 + c * -30.0 - 0.80),
        new(2, 160.0, 60.0, c * +40.0 - s * -30.0 + 1.50, s * +40.0 + c * -30.0 - 0.80),
        new(3, 160.0, 120.0, c * +40.0 - s * +30.0 + 1.50, s * +40.0 + c * +30.0 - 0.80),
        new(4, 95.0, 115.0, c * -25.0 - s * +25.0 + 1.50, s * -25.0 + c * +25.0 - 0.80)
    };

    var solved = VisionCalibrationMatrix.SolveFromPoints("CalTest_Eq01", calPts, 120.0, 90.0);
    Assert(Math.Abs(solved.ScaleUmPerPxX - 12.5) < 0.02 && Math.Abs(solved.ScaleUmPerPxY - 12.5) < 0.02,
        $"Expected 12.5 um/px scale, got ({solved.ScaleUmPerPxX}, {solved.ScaleUmPerPxY}).");
    Assert(Math.Abs(solved.CameraRotationDeg - targetRotDeg) < 0.02,
        $"Expected {targetRotDeg} deg camera rotation, got {solved.CameraRotationDeg}.");
    Assert(solved.RmsErrorMm < 0.0001, $"Expected near-zero RMS reprojection residual, got {solved.RmsErrorMm} mm.");
    Console.WriteLine($"[PASS] Test 27: 4-Point (X,Y,Theta) Hand-Eye Calibration Solver (12.50um/px, Rot={solved.CameraRotationDeg:F2}deg, RMS={solved.RmsErrorMm:F6}mm) verified.");
    passed++;
}

// Test 28: Phase 6 — Live Sequence Vision Pipeline & 24-bit Annotated NG BMP Image Archiver Verification
{
    var tempVisDir = Path.Combine(Path.GetTempPath(), $"fb_vis_test_{Guid.NewGuid():N}");
    try
    {
        using var bus = NativeRustProcessImageBus.CreatePreferred();
        using var ctrl = new EquipmentController(project, bus, tempVisDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.Simulator.Faults.ForceVisionAlignNg = true;
        ctrl.SendPackMlCommand(PackMlCommand.Start);

        for (var i = 0; i < 400 && ctrl.PackMl.CurrentState == PackMlState.Execute; i++)
        {
            ctrl.StepCycle(10.0);
        }

        Assert(ctrl.PackMl.CurrentState == PackMlState.Held && ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 3001),
            $"Expected Vision NG to hold equipment with Alarm #3001, got {ctrl.PackMl.CurrentState}.");

        var ngArchives = ctrl.Vision.ListArchivedNgRecords(project.Equipment.Id);
        Assert(ngArchives.Count >= 1 && ngArchives[0].ArchivedBmpFileName is not null,
            "Expected NG inspection BMP + JSON sidecar to be archived on disk.");

        var bmpBytes = ctrl.Vision.ReadArchivedBmp(project.Equipment.Id, ngArchives[0].ArchivedBmpFileName!);
        Assert(bmpBytes is not null && bmpBytes.Length > 100_000 && bmpBytes[0] == (byte)'B' && bmpBytes[1] == (byte)'M',
            "Expected valid 24-bit uncompressed 'BM' annotated BMP image bytes in archive.");

        Console.WriteLine($"[PASS] Test 28: Sequence Vision NG Hold (#3001) & 24-bit Annotated BMP Archiver ({bmpBytes!.Length / 1024}KB '{ngArchives[0].ArchivedBmpFileName}') verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempVisDir)) Directory.Delete(tempVisDir, recursive: true);
    }
}

// Test 29: Phase 7/9 — Embedded BangDB (knoxxr/bangdb B+Tree WAL) Time-Series Relational Historian Verification
{
    var tempBangDir = Path.Combine(Path.GetTempPath(), $"fb_bangdb_test_{Guid.NewGuid():N}");
    try
    {
        using (var db = new BangDbHistorianDb(tempBangDir))
        {
            Assert(db.IsBangDbActive && db.BackendEngine.Contains("BangDB", StringComparison.OrdinalIgnoreCase),
                $"Expected BangDB B+Tree WAL engine to bind, got '{db.BackendEngine}'.");

            var rowId = db.InsertCycleSample(new CycleSpcSample(
                0, DateTime.UtcNow, "BANG_TestEq", "RCP_01", 1, 1750.5, 0.012, -0.005, 0.04, 38.0, -82.4, 27.8, 0.115, "OK"));
            Assert(rowId == 1, $"Expected rowId 1, got {rowId}.");
        }

        // Reopen BangDB from disk to prove true durable B+Tree + WAL persistence & integrity
        using (var dbReopened = new BangDbHistorianDb(tempBangDir))
        {
            var rows = dbReopened.QueryRecentSpcSamples("BANG_TestEq", 10);
            var (spcCnt, _, _, dbSize) = dbReopened.GetStorageDiagnostics();
            var diag = dbReopened.GetBangDbRuntimeDiagnostics();
            Assert(rows.Count == 1 && Math.Abs(rows[0].VisionDxMm - 0.012) < 1e-6 && spcCnt == 1 && dbSize >= 4096 && diag.IntegrityStatus == "ok",
                $"Expected durable BangDB row, >=4KB .bangdb file & ok integrity, got count={rows.Count}, size={dbSize}B, integrity={diag.IntegrityStatus}.");
            Console.WriteLine($"[PASS] Test 29: {dbReopened.BackendEngine} durable WAL persistence ({dbSize / 1024}KB, Seq={diag.CommitSeq}, Integrity={diag.IntegrityStatus}) verified.");
        }
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempBangDir)) Directory.Delete(tempBangDir, recursive: true);
    }
}

// Test 30: Phase 7 — SPC Process Capability Engine (Cp / Cpk / Ppk) Mathematical Accuracy Verification
{
    var tightSamples = Enumerable.Range(1, 30)
        .Select(i => new CycleSpcSample(i, DateTime.UtcNow, "Eq", "R", i, 1800, (i % 2 == 0 ? 1 : -1) * 0.015, 0, 0, 38, -82, 28, 0.12, "OK"))
        .ToList();
    var capableReport = SpcCapabilityCalculator.AnalyzeParameter(tightSamples, "vision_dx");
    Assert(capableReport.Cp >= 1.67 && capableReport.Cpk >= 1.67 && capableReport.CapabilityGrade.Contains("World-Class", StringComparison.Ordinal),
        $"Expected World-Class Cpk >= 1.67, got Cp={capableReport.Cp}, Cpk={capableReport.Cpk}.");

    var wideSamples = Enumerable.Range(1, 30)
        .Select(i => new CycleSpcSample(i, DateTime.UtcNow, "Eq", "R", i, 1800, (i % 2 == 0 ? 1 : -1) * 0.110, 0, 0, 38, -82, 28, 0.12, "OK"))
        .ToList();
    var poorReport = SpcCapabilityCalculator.AnalyzeParameter(wideSamples, "vision_dx");
    Assert(poorReport.Cpk < 1.0, $"Expected Incapable Cpk < 1.0 on noisy process, got Cpk={poorReport.Cpk}.");

    Console.WriteLine($"[PASS] Test 30: SPC Capability Engine (Capable Cpk={capableReport.Cpk:F2} vs Incapable Cpk={poorReport.Cpk:F2}) verified.");
    passed++;
}

// Test 31: Phase 7 — Western Electric / Nelson Control Chart Rules (6-Point Monotonic Drift & OOS) Verification
{
    var driftSamples = new List<CycleSpcSample>();
    for (var i = 1; i <= 10; i++)
    {
        // Monotonically increasing drift from 0.010 -> 0.165 (violates Nelson Rule 3 & USL=0.150)
        var dx = 0.010 + i * 0.016;
        driftSamples.Add(new CycleSpcSample(i, DateTime.UtcNow, "Eq", "R", i, 1800, dx, 0, 0, 38, -82, 28, 0.12, "OK"));
    }

    var spcDrift = SpcCapabilityCalculator.AnalyzeParameter(driftSamples, "vision_dx");
    Assert(spcDrift.Violations.Any(v => v.RuleCode == "NELSON_R3_6DRIFT") &&
           spcDrift.Violations.Any(v => v.RuleCode == "SPEC_OOS"),
        "Expected both NELSON_R3_6DRIFT (6-point monotonic trend) and SPEC_OOS violations.");
    Console.WriteLine($"[PASS] Test 31: Nelson Out-of-Control Rules ({spcDrift.Violations.Count} rule violations detected) verified.");
    passed++;
}

// Test 32: Phase 7 — FDC EWMA & Z-Score Servo Torque Overload Detection Verification
{
    var fdc = new FdcAnalyticsService("FdcTest_Eq", storageRoot: null);
    var healthyScore = fdc.GetHealthSnapshot().OverallHealthScore;
    fdc.InjectServoTorqueOverload = true;

    IReadOnlyList<FdcAnomalyRecord> lastAnoms = [];
    for (var i = 0; i < 4; i++)
    {
        (_, lastAnoms) = fdc.RecordCompletedCycle("FdcTest_Eq", "RCP", i + 1, 1850, 0.01, 0.0, 0.0, 38.0, -82.0);
    }

    var degraded = fdc.GetHealthSnapshot();
    Assert(healthyScore >= 90.0 && degraded.OverallHealthScore < 75.0 && lastAnoms.Any(a => a.ParameterName == "ServoTorquePct" && a.Severity == "Critical"),
        $"Expected Critical ServoTorquePct FDC anomaly & health drop ({healthyScore}% -> {degraded.OverallHealthScore}%).");
    Console.WriteLine($"[PASS] Test 32: FDC EWMA/Z-Score Torque Overload (Health {healthyScore:F1}% -> {degraded.OverallHealthScore:F1}%) verified.");
    fdc.Historian.Dispose();
    passed++;
}

// Test 33: Phase 7 — FDC Bearing Vibration Drift -> Predictive Alarm #4001 & SECS/GEM S5F1 Report Verification
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.Analytics.InjectBearingVibrationDrift = true;
    ctrl.SendPackMlCommand(PackMlCommand.Start);

    for (var i = 0; i < 650 && ctrl.ProductionCount < 1; i++)
    {
        ctrl.StepCycle(10.0);
    }

    Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 4001),
        "Expected Predictive Maintenance Warning Alarm #4001 (ALM_FDC_PREDICTIVE_DRIFT) to be raised.");
    Assert(ctrl.Drivers.GetSecsGemTraces().Any(t => t.StreamFunction == "S5F1" && t.SmlText.Contains("4001", StringComparison.Ordinal)),
        "Expected SECS/GEM S5F1 Alarm Report for #4001 to be transmitted to MES host.");
    Console.WriteLine("[PASS] Test 33: FDC Bearing Vibration Drift -> Predictive Alarm #4001 & SECS/GEM S5F1 verified.");
    passed++;
}

// Test 34: Phase 7/9 — Full Lot Completion -> BangDB Historian (cycle_spc_samples + lot_summaries) & Native CSV Export Verification
{
    var tempLotDir = Path.Combine(Path.GetTempPath(), $"fb_lot_bangdb_{Guid.NewGuid():N}");
    try
    {
        using var bus = NativeRustProcessImageBus.CreatePreferred();
        using var ctrl = new EquipmentController(project, bus, tempLotDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.SendPackMlCommand(PackMlCommand.Start);

        for (var i = 0; i < 3200 && ctrl.PackMl.CurrentState == PackMlState.Execute; i++)
        {
            ctrl.StepCycle(10.0);
        }

        Assert(ctrl.PackMl.CurrentState == PackMlState.Complete && ctrl.ProductionCount == 5,
            $"Expected 5-pc Lot Complete, got {ctrl.PackMl.CurrentState} ({ctrl.ProductionCount}).");

        var (spcRows, lotRows, _, _) = ctrl.Analytics.Historian.GetStorageDiagnostics();
        var lots = ctrl.Analytics.Historian.QueryRecentLots(project.Equipment.Id, 5);
        var csv = ctrl.Analytics.Historian.ExportSpcSamplesCsv(project.Equipment.Id, 100);

        // 데모용 기준 샘플(24개)은 FB_SEED_DEMO_DATA=1 일 때만 들어가므로, 실제 생산 5개분만 기대한다
        var seeded = Environment.GetEnvironmentVariable("FB_SEED_DEMO_DATA") == "1" ? 24 : 0;
        Assert(ctrl.Analytics.Historian.IsBangDbActive && spcRows >= 5 + seeded && lotRows == 1 && lots[0].CompletedQty == 5 && csv.Contains("ServoTorquePct", StringComparison.Ordinal),
            $"Expected >={5 + seeded} SPC rows & 1 Lot summary row in BangDB, got spc={spcRows}, lot={lotRows}.");
        Console.WriteLine($"[PASS] Test 34: End-to-End Lot BangDB Historian ({spcRows} SPC rows, {lotRows} Lot summary, Cpk={lots[0].VisionCpk:F2}) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempLotDir)) Directory.Delete(tempLotDir, recursive: true);
    }
}

// Test 35: Bidirectional SECS/GEM ControlState & Host S2F41/S2F42 RCMD (OnlineLocal Reject vs OnlineRemote Execute)
{
    var tempGemDir = Path.Combine(Path.GetTempPath(), $"fb_gem_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempGemDir);

        Assert(ctrl.SetGemControlState(GemControlState.OnlineLocal), "Should switch GEM to OnlineLocal.");
        var blockedRes = ctrl.ExecuteHostRemoteCommand("START");
        Assert(!blockedRes.Accepted && blockedRes.HcackCode == 0x02,
            $"OnlineLocal must reject Host RCMD START with HCACK=0x02, got 0x{blockedRes.HcackCode:X2}.");

        Assert(ctrl.SetGemControlState(GemControlState.OnlineRemote), "Should switch GEM to OnlineRemote.");
        var secondRcp = cloneProj.Recipes.Last().Id;
        var ppRes = ctrl.ExecuteHostRemoteCommand("PP-SELECT", new Dictionary<string, string> { ["PPID"] = secondRcp });
        Assert(ppRes.Accepted && ppRes.HcackCode == 0x00, $"OnlineRemote PP-SELECT should return HCACK=0x00, got: {ppRes.Message}");
        Assert(ctrl.Context.Recipes.ActiveRecipe.Id == secondRcp, "Active recipe should match Host PP-SELECT.");

        var startRes = ctrl.ExecuteHostRemoteCommand("START");
        Assert(startRes.Accepted && startRes.HcackCode == 0x00 && ctrl.PackMl.CurrentState == PackMlState.Execute,
            $"Host RCMD START should transition PackML to Execute, state={ctrl.PackMl.CurrentState}");

        var pauseRes = ctrl.ExecuteHostRemoteCommand("PAUSE");
        Assert(pauseRes.Accepted && ctrl.PackMl.CurrentState == PackMlState.Held, "Host RCMD PAUSE should hold equipment.");

        var resumeRes = ctrl.ExecuteHostRemoteCommand("RESUME");
        Assert(resumeRes.Accepted && ctrl.PackMl.CurrentState == PackMlState.Execute, "Host RCMD RESUME should unhold equipment.");

        var traces = ctrl.Drivers.GetSecsGemTraces();
        Assert(traces.Any(t => t.StreamFunction == "S2F41") && traces.Any(t => t.StreamFunction == "S2F42"),
            "SML trace log should record both S2F41 and S2F42 frames.");

        Console.WriteLine($"[PASS] Test 35: Bidirectional SECS/GEM S2F41/S2F42 RCMD (OnlineLocal HCACK=0x02 block & OnlineRemote PP-SELECT/START) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempGemDir)) Directory.Delete(tempGemDir, recursive: true);
    }
}

// Test 36: SECS/GEM S7F3/S7F4 Host Process Program Download & S7F19/S7F20 EPPD Directory
{
    var tempS7Dir = Path.Combine(Path.GetTempPath(), $"fb_s7_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempS7Dir);

        var dlRes = ctrl.DownloadHostRecipeS7F3(
            "RCP_HOST_ULTRA_BOND",
            "MES Ultra Fine Pitch Recipe",
            new Dictionary<string, double>
            {
                ["TargetLotQuantity"] = 12,
                ["PickDwellMs"] = 30,
                ["BondDwellMs"] = 95,
                ["VisionToleranceMm"] = 0.08
            },
            selectImmediately: true);

        Assert(dlRes.Accepted && dlRes.Ackc7Code == 0x00, $"S7F3 download should return ACKC7=0x00, got: {dlRes.Message}");
        Assert(ctrl.Context.Recipes.ActiveRecipe.Id == "RCP_HOST_ULTRA_BOND", "Downloaded S7F3 recipe should become active.");
        Assert(Math.Abs(ctrl.Context.Recipes.GetParam("BondDwellMs") - 95.0) < 1e-6, "Recipe parameter BondDwellMs should equal 95.");

        var eppd = ctrl.Drivers.RequestRecipeDirectoryS7F19(ctrl.Context.Recipes.AllRecipes);
        Assert(eppd.Contains("RCP_HOST_ULTRA_BOND"), "S7F20 EPPD directory must contain newly downloaded PPID.");

        Console.WriteLine($"[PASS] Test 36: SECS/GEM S7F3/S7F4 Host Recipe Download & S7F19/S7F20 EPPD ({eppd.Count} PPIDs) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempS7Dir)) Directory.Delete(tempS7Dir, recursive: true);
    }
}

// Test 37: SEMI E142 2D Wafer (Circular Mask) & Prismatic Cell Tray Bin Map Progression + XML Export
{
    var mapMgr = new SubstrateMapManager("SemiDieBonder_01", "Semiconductor");
    var initSnap = mapMgr.GetSnapshot();
    Assert(initSnap.SubstrateKind == "Wafer300mm" && initSnap.Rows == 11 && initSnap.Cols == 11, "Semiconductor domain must create 11x11 circular wafer map.");
    Assert(initSnap.TotalActiveDies is > 70 and < 110, $"Circular wafer edge exclusion should yield ~89 dies, got {initSnap.TotalActiveDies}.");

    // Skip current active cursor die and verify cursor advances
    var prevCursor = (initSnap.ActiveCursorRow, initSnap.ActiveCursorCol);
    Assert(mapMgr.ToggleDieSkip(prevCursor.ActiveCursorRow, prevCursor.ActiveCursorCol), "ToggleDieSkip on active die should succeed.");
    var afterSkip = mapMgr.GetSnapshot();
    Assert(afterSkip.SkippedCount == 1 && (afterSkip.ActiveCursorRow != prevCursor.ActiveCursorRow || afterSkip.ActiveCursorCol != prevCursor.ActiveCursorCol),
        "Skipping active die should increment SkippedCount and advance active cursor.");

    mapMgr.RecordDieCompleted(true, 0.012, -0.005, 1780.0);
    mapMgr.RecordDieCompleted(false, 0.240, -0.180, 1820.0, "Vision Align OutOfTol");
    var progSnap = mapMgr.GetSnapshot();
    Assert(progSnap.GoodCount == 1 && progSnap.NgCount == 1 && Math.Abs(progSnap.YieldPct - 50.0) < 0.01,
        $"Expected 1 BIN1 + 1 BIN9 (50% yield), got Good={progSnap.GoodCount}, NG={progSnap.NgCount}");

    var xml = mapMgr.ExportSemiE142Xml("SemiDieBonder_01", "RCP_01");
    Assert(xml.Contains("urn:semi-org:xsd.E142-1.V1005.SubstrateMap") && xml.Contains("<BinCode>"),
        "SEMI E142 XML export must contain E142 namespace and BinCode rows.");

    mapMgr.ResetMap("BatteryStacker_01", "SecondaryBattery");
    var traySnap = mapMgr.GetSnapshot();
    Assert(traySnap.SubstrateKind == "PrismaticCellTray" && traySnap.TotalActiveDies == 48, "Battery domain must create 6x8 (48-cell) tray map.");

    Console.WriteLine($"[PASS] Test 37: SEMI E142 2D Wafer ({initSnap.TotalActiveDies} dies) & Battery Tray (48 cells) Bin Map + XML export verified.");
    passed++;
}

// Test 38: Safe I/O Force Commissioning Override & E-Stop Hardware Safety Block
{
    var tempForceDir = Path.Combine(Path.GetTempPath(), $"fb_force_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempForceDir);

        // Force DI_SafetyDoorClosed = false (0) and verify it stays false even after virtual physics scan!
        var forceDiRes = ctrl.Commissioning.SetForce(ctrl.Context, "DI_SafetyDoorClosed", false);
        Assert(forceDiRes.Accepted, "Forcing DI_SafetyDoorClosed LOW should succeed.");
        ctrl.StepCycle(10.0);
        Assert(!ctrl.Context.ReadIoBit("DI_SafetyDoorClosed"),
            "Forced DI_SafetyDoorClosed=false must persist after Simulator.StepPhysics scan!");

        // Trip E-Stop and verify DO Force ON is strictly rejected
        ctrl.Context.Bus.TripEStop();
        var unsafeDoRes = ctrl.Commissioning.SetForce(ctrl.Context, "DO_TowerLampGreen", true);
        Assert(!unsafeDoRes.Accepted, "Forcing DO HIGH while E-Stop is latched must be blocked.");

        ctrl.Context.Bus.ClearEStop();
        var cleared = ctrl.Commissioning.ClearAllForces(ctrl.Context);
        Assert(cleared == 1 && ctrl.Commissioning.ActiveForceCount == 0, "ClearAllForces should remove all active overrides.");
        ctrl.StepCycle(10.0);
        Assert(ctrl.Context.ReadIoBit("DI_SafetyDoorClosed"), "After clearing force, simulator should restore DI_SafetyDoorClosed=true.");

        Console.WriteLine("[PASS] Test 38: I/O Force Override persistence across physics scans & E-Stop DO safety block verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempForceDir)) Directory.Delete(tempForceDir, recursive: true);
    }
}

// Test 39: IEC 61131-3 Visual Ladder (LD) Rung Compiler Live Contact & Coil Evaluation
{
    var tempLdDir = Path.Combine(Path.GetTempPath(), $"fb_ld_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempLdDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);

        var rungsSafe = ctrl.GetLadderRungs();
        Assert(rungsSafe.Count == cloneProj.Interlocks.Count && rungsSafe.All(r => r.IsSafeCoilEnergized),
            "All interlock ladder rungs should be energized (SAFE) after Reset at Home.");

        // Open safety door via simulator fault -> safety door ladder rung must de-energize!
        ctrl.Simulator.Faults.SafetyDoorOpen = true;
        ctrl.StepCycle(10.0);
        var rungsTripped = ctrl.GetLadderRungs();
        var doorRung = rungsTripped.First(r => r.GuardExpression.Contains("DI_SafetyDoorClosed", StringComparison.OrdinalIgnoreCase));
        Assert(!doorRung.IsSafeCoilEnergized && doorRung.AsciiSchematic.Contains("TRIP!"),
            $"SafetyDoor ladder rung should trip when door opens, schematic={doorRung.AsciiSchematic}");

        Console.WriteLine($"[PASS] Test 39: IEC 61131-3 Visual Ladder (LD) Compiler ({rungsSafe.Count} rungs live contact/coil evaluation) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempLdDir)) Directory.Delete(tempLdDir, recursive: true);
    }
}

// Test 40: SEMI E10 State Time Accumulator, OEE (Availability x Performance x Quality), MTBF/MTTR & SOP Guide
{
    var oeeTracker = new SemiE10OeeTracker(seedWarmShiftBaseline: false) { IdealCycleTimeMs = 1000.0 };

    // 4,000ms Productive (Execute) -> 4 units produced (3 Good, 1 NG)
    oeeTracker.AccumulateScan(4000.0, PackMlState.Execute, hasActiveAlarm: false, estopLatched: false, isEngineeringMode: false);
    oeeTracker.RecordUnitProcessed(true);
    oeeTracker.RecordUnitProcessed(true);
    oeeTracker.RecordUnitProcessed(true);
    oeeTracker.RecordUnitProcessed(false);

    // 1,000ms Unscheduled Downtime (Alarm active -> 1 failure event)
    oeeTracker.AccumulateScan(1000.0, PackMlState.Held, hasActiveAlarm: true, estopLatched: false, isEngineeringMode: false);

    var almMgr = new AlarmManager(project.Alarms);
    almMgr.Raise(2001, "UnitTest.Clamp");
    var snap = oeeTracker.GetSnapshot(almMgr.ActiveAlarms);

    // Availability = 4000 / 5000 = 80%, Performance = (1000 * 4) / 4000 = 100%, Quality = 3 / 4 = 75% => OEE = 0.8 * 1.0 * 0.75 = 60.0%
    Assert(Math.Abs(snap.AvailabilityPct - 80.0) < 0.05, $"Expected Availability=80%, got {snap.AvailabilityPct}%");
    Assert(Math.Abs(snap.PerformancePct - 100.0) < 0.05, $"Expected Performance=100%, got {snap.PerformancePct}%");
    Assert(Math.Abs(snap.QualityPct - 75.0) < 0.05, $"Expected Quality=75%, got {snap.QualityPct}%");
    Assert(Math.Abs(snap.OeePct - 60.0) < 0.05, $"Expected OEE=60.0%, got {snap.OeePct}%");
    Assert(snap.FailureCount == 1 && Math.Abs(snap.MtbfSec - 4.0) < 0.05 && Math.Abs(snap.MttrSec - 1.0) < 0.05,
        $"Expected FailureCount=1, MTBF=4.0s, MTTR=1.0s; got F={snap.FailureCount}, MTBF={snap.MtbfSec}, MTTR={snap.MttrSec}");
    Assert(snap.ActiveSopGuides.Count == 1 && snap.ActiveSopGuides[0].SopId == "SOP-PNEU-2001",
        "Active alarm #2001 must generate SOP-PNEU-2001 recovery guide.");

    Console.WriteLine($"[PASS] Test 40: SEMI E10 OEE ({snap.OeePct:F1}% = A:{snap.AvailabilityPct}% x P:{snap.PerformancePct}% x Q:{snap.QualityPct}%), MTBF/MTTR & SOP verified.");
    passed++;
}

// Test 41: SEMI E84 OHT/AGV Carrier Unload -> Load Handshake, Waveform Capture, SECS/GEM CEID 8701 & Auto-Lot Start
{
    var tempE84Dir = Path.Combine(Path.GetTempPath(), $"fb_e84_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempE84Dir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        for (var i = 0; i < 5; i++) ctrl.StepCycle(10.0);
        Assert(ctrl.PackMl.CurrentState == PackMlState.Idle, "Controller should be in Idle before E84 handoff.");

        // 1) Automated Unload of initial FOUP-300A
        var unloadRes = ctrl.E84Port.StartAutomatedHandoff(E84TransferDirection.Unload);
        Assert(unloadRes.Accepted, $"Expected E84 Unload start accepted, got: {unloadRes.Message}");
        for (var i = 0; i < 150; i++) ctrl.StepCycle(10.0);

        var afterUnload = ctrl.E84Port.GetSnapshot();
        Assert(!afterUnload.CarrierPresent && afterUnload.CurrentCarrierId == "EMPTY" && afterUnload.Step == "Idle",
            $"Expected LP1 EMPTY & Idle after Unload, got CarrierPresent={afterUnload.CarrierPresent}, Step={afterUnload.Step}");
        Assert(afterUnload.TotalUnloadsCompleted == 1, "Expected TotalUnloadsCompleted == 1.");

        // 2) Automated Load of FOUP-777X with AutoStartLotOnLoad = true -> should transition PackML to Execute & emit CEID 8701
        ctrl.E84Port.AutoStartLotOnLoad = true;
        var loadRes = ctrl.E84Port.StartAutomatedHandoff(E84TransferDirection.Load, "FOUP-777X");
        Assert(loadRes.Accepted, $"Expected E84 Load start accepted, got: {loadRes.Message}");
        for (var i = 0; i < 150; i++) ctrl.StepCycle(10.0);

        var afterLoad = ctrl.E84Port.GetSnapshot();
        Assert(afterLoad.CarrierPresent && afterLoad.CurrentCarrierId == "FOUP-777X" && afterLoad.Step == "Idle",
            $"Expected FOUP-777X loaded & Idle, got Id={afterLoad.CurrentCarrierId}, Step={afterLoad.Step}");
        Assert(afterLoad.Waveform.Count >= 8, $"Expected E84 digital timing waveform samples >= 8, got {afterLoad.Waveform.Count}");
        Assert(ctrl.PackMl.CurrentState == PackMlState.Execute,
            $"AutoStartLotOnLoad should transition PackML from Idle to Execute on E84 Load completion, got {ctrl.PackMl.CurrentState}");

        var gemTraces = ctrl.Drivers.GetSecsGemTraces();
        Assert(gemTraces.Any(f => f.StreamFunction == "S6F11" && (f.Title.Contains("8701", StringComparison.Ordinal) || f.SmlText.Contains("8701", StringComparison.Ordinal))),
            "SECS/GEM S6F11 CEID 8701 (E84_CarrierLoaded) must be emitted upon FOUP load completion.");

        Console.WriteLine($"[PASS] Test 41: SEMI E84 OHT Unload->Load ('{afterLoad.CurrentCarrierId}'), 10-ch waveform ({afterLoad.Waveform.Count} pts), CEID 8701 & Auto-Lot Start verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempE84Dir)) Directory.Delete(tempE84Dir, recursive: true);
    }
}

// Test 42: SEMI E84 TP1 Watchdog Timeout (#5001 ALM_E84_TP_TIMEOUT) & Recovery Verification
{
    var tempTpDir = Path.Combine(Path.GetTempPath(), $"fb_e84_tp_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempTpDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.E84Port.TpTimeoutLimitMs = 300.0; // Fast 300ms TP1 limit for deterministic test
        ctrl.E84Port.InjectTpTimeout = true;

        var startRes = ctrl.E84Port.StartAutomatedHandoff(E84TransferDirection.Load, "FOUP-TIMEOUT");
        Assert(startRes.Accepted, "E84 Load should start before TP1 expires.");

        // 120ms CS_0+VALID -> L_REQ=1 (TP1 starts) -> 300ms+ without TR_REQ -> #5001 TimeoutError!
        for (var i = 0; i < 60; i++) ctrl.StepCycle(10.0);

        var snap = ctrl.E84Port.GetSnapshot();
        Assert(snap.Step == nameof(E84HandoffStep.TimeoutError) && !snap.Signals.HoAvbl,
            $"Expected TimeoutError and HO_AVBL=0 on TP1 expiration, got Step={snap.Step}, HO_AVBL={snap.Signals.HoAvbl}");
        Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 5001),
            "Alarm #5001 (ALM_E84_TP_TIMEOUT) must be raised on E84 TP1 watchdog timeout.");

        var sopSnap = ctrl.OeeTracker.GetSnapshot(ctrl.Context.Alarms.ActiveAlarms);
        Assert(sopSnap.ActiveSopGuides.Any(g => g.SopId == "SOP-E84-5001"),
            "SOP-E84-5001 recovery guide must be surfaced when Alarm #5001 is active.");

        var resetRes = ctrl.E84Port.ResetError(ctrl.Context.Bus.IsEStopLatched);
        Assert(resetRes.Accepted && ctrl.E84Port.GetSnapshot().Step == "Idle",
            "ResetError() should restore E84 port back to Idle with HO_AVBL=1.");

        Console.WriteLine("[PASS] Test 42: SEMI E84 TP1 Watchdog Timeout (#5001 ALM_E84_TP_TIMEOUT), HO_AVBL drop & SOP-E84-5001 verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempTpDir)) Directory.Delete(tempTpDir, recursive: true);
    }
}

// Test 43: SEMI E84 Light Curtain Safety Interlock Intrusion (#5002 ALM_E84_LIGHT_CURTAIN) Verification
{
    var tempLcDir = Path.Combine(Path.GetTempPath(), $"fb_e84_lc_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempLcDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);

        var startRes = ctrl.E84Port.StartAutomatedHandoff(E84TransferDirection.Load, "FOUP-CURTAIN");
        Assert(startRes.Accepted, "E84 Load should begin normally.");
        for (var i = 0; i < 20; i++) ctrl.StepCycle(10.0);

        // Operator hand breaks LoadPort Optical Light Curtain mid-handoff!
        ctrl.E84Port.SetLightCurtain(true);
        ctrl.StepCycle(10.0);

        var snap = ctrl.E84Port.GetSnapshot();
        Assert(snap.Step == nameof(E84HandoffStep.SafetyInterlockAborted) && !snap.Signals.Es && !snap.Signals.HoAvbl,
            $"Light Curtain intrusion must immediately drop ES=0, HO_AVBL=0 and abort handoff; got Step={snap.Step}, ES={snap.Signals.Es}");
        Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 5002),
            "Alarm #5002 (ALM_E84_LIGHT_CURTAIN) must be raised on Light Curtain intrusion.");

        // Reset must be blocked while Light Curtain is still tripped
        Assert(!ctrl.E84Port.ResetError().Accepted, "ResetError must be rejected while Light Curtain remains tripped.");
        ctrl.E84Port.SetLightCurtain(false);
        Assert(ctrl.E84Port.ResetError().Accepted, "ResetError must succeed once Light Curtain is cleared.");

        Console.WriteLine("[PASS] Test 43: SEMI E84 Optical Light Curtain Intrusion (#5002), ES=0/HO_AVBL=0 cutoff & safe reset lock verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempLcDir)) Directory.Delete(tempLcDir, recursive: true);
    }
}

// Test 44: Multi-Cell Inline/Bay Fleet Supervisor, TOC Bottleneck Detection, Recipe Broadcast & Peer Fault Propagation
{
    var tempFleetDir = Path.Combine(Path.GetTempPath(), $"fb_fleet_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempFleetDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.SendPackMlCommand(PackMlCommand.Start);
        for (var i = 0; i < 20; i++) ctrl.StepCycle(10.0);

        var fleet0 = ctrl.GetFleetDashboardSnapshot();
        Assert(fleet0.Cells.Count == 4 && fleet0.Cells.Any(c => c.IsLivePrimary && c.CellId == "CELL-02"),
            "Fleet topology must include 4 inline cells with CELL-02 bound to Live Primary Kernel.");
        Assert(fleet0.TotalLineUph > 1500.0 && fleet0.LineBalanceEfficiencyPct > 70.0,
            $"Expected healthy Line UPH > 1500 and LOB > 70%, got UPH={fleet0.TotalLineUph}, LOB={fleet0.LineBalanceEfficiencyPct}%");

        // Broadcast alternate recipe across all 4 cells
        var altRecipe = cloneProj.Recipes.Last().Id;
        // 운전 중에는 거부되고 어느 셀의 레시피도 바뀌지 않아야 한다 (화면·상위 시스템과 같은 규칙)
        var runningRecipe = ctrl.Context.Recipes.ActiveRecipe.Id;
        Assert(!ctrl.DispatchFleetCommand("BROADCAST_RECIPE", "ALL", altRecipe).Accepted && ctrl.Context.Recipes.ActiveRecipe.Id == runningRecipe,
            "Recipe broadcast must be refused while the live cell is in Execute.");
        ctrl.SendPackMlCommand(PackMlCommand.Stop);
        var syncRes = ctrl.DispatchFleetCommand("BROADCAST_RECIPE", "ALL", altRecipe);
        Assert(syncRes.Accepted, $"Expected recipe broadcast accepted: {syncRes.Message}");
        var fleetSynced = ctrl.GetFleetDashboardSnapshot();
        Assert(fleetSynced.Cells.All(c => c.ActiveRecipeId == altRecipe),
            $"All 4 fleet cells must synchronize to recipe '{altRecipe}'.");
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.SendPackMlCommand(PackMlCommand.Start);
        for (var i = 0; i < 20; i++) ctrl.StepCycle(10.0);

        // Inject sudden servo fault on downstream CELL-03 -> Bottleneck must shift to CELL-03 and Line UPH drops to 0!
        var downRes = ctrl.DispatchFleetCommand("INJECT_PEER_DOWN", "CELL-03");
        Assert(downRes.Accepted, "INJECT_PEER_DOWN on CELL-03 should succeed.");
        var fleetDown = ctrl.GetFleetDashboardSnapshot();
        Assert(fleetDown.LineStatus == "DOWN_ALARM" && fleetDown.BottleneckCellId == "CELL-03" && fleetDown.TotalLineUph == 0.0,
            $"Downstream CELL-03 failure must shift TOC bottleneck to CELL-03 with LineStatus=DOWN_ALARM & UPH=0; got Status={fleetDown.LineStatus}, Bottleneck={fleetDown.BottleneckCellId}, UPH={fleetDown.TotalLineUph}");

        // Clear peer down -> Line recovers back to RUNNING
        var clearRes = ctrl.DispatchFleetCommand("CLEAR_PEER_DOWN", "ALL");
        Assert(clearRes.Accepted, "CLEAR_PEER_DOWN should succeed.");
        var fleetRecovered = ctrl.GetFleetDashboardSnapshot();
        Assert(fleetRecovered.LineStatus == "RUNNING" && fleetRecovered.TotalLineUph > 1500.0,
            $"Expected line recovery to RUNNING with UPH > 1500, got Status={fleetRecovered.LineStatus}, UPH={fleetRecovered.TotalLineUph}");

        Console.WriteLine($"[PASS] Test 44: Multi-Cell Fleet Supervisor (4 cells, LOB={fleet0.LineBalanceEfficiencyPct:F1}%, Recipe Sync & TOC Bottleneck shift) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempFleetDir)) Directory.Delete(tempFleetDir, recursive: true);
    }
}

// Test 45: SEMI E87/E99 LoadPort RFID, 25-Slot Optical Cross-Slot Interlock (#6001) & S3F17/S3F18 Verification
{
    var tempRfidDir = Path.Combine(Path.GetTempPath(), $"fb_rfid_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempRfidDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);

        // 1) Scan carrier with Cross-Slotted Wafer (#7) -> S3F17 ProceedWithCarrier must be rejected (CAACK=0x03) & raise #6001!
        var (badTag, badHost) = ctrl.ScanCarrierRfidAndVerify("FOUP-CROSS07", injectCrossSlot: true, autoHostProceed: true);
        Assert(badTag.HasCrossSlotFault && badHost is { Accepted: false, CaackCode: 0x03 },
            $"Cross-slotted FOUP must reject S3F17 with CAACK=0x03; got Accepted={badHost?.Accepted}, CAACK={badHost?.CaackCode}");
        Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 6001),
            "Alarm #6001 (ALM_CARRIER_SLOTMAP_REJECT) must be raised on Cross-Slot detection.");

        // Attempt to start production with unverified/cross-slotted carrier -> must be blocked!
        var blockedStart = ctrl.SendPackMlCommand(PackMlCommand.Start);
        Assert(!blockedStart.Accepted && ctrl.PackMl.CurrentState != PackMlState.Execute,
            "PackML Start must be blocked when Carrier SlotMap verification failed (#6001).");

        // 2) Clear alarm & scan clean carrier FOUP-888Z -> S3F17 ProceedWithCarrier CAACK=0x00 & CEID 8712
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        var (goodTag, goodHost) = ctrl.ScanCarrierRfidAndVerify("FOUP-888Z", injectCrossSlot: false, autoHostProceed: true);
        Assert(!goodTag.HasCrossSlotFault && goodHost is { Accepted: true, CaackCode: 0x00 },
            $"Valid carrier FOUP-888Z should pass S3F17 with CAACK=0x00, got {goodHost?.Message}");
        var traces = ctrl.Drivers.GetSecsGemTraces();
        Assert(traces.Any(t => t.StreamFunction == "S3F17") && traces.Any(t => t.StreamFunction == "S3F18") &&
               traces.Any(t => t.StreamFunction == "S6F11" && t.Title.Contains("8712", StringComparison.Ordinal)),
            "SECS/GEM trace log must contain S3F17, S3F18, and S6F11 CEID 8712 (SlotMapVerified).");

        var okStart = ctrl.SendPackMlCommand(PackMlCommand.Start);
        Assert(okStart.Accepted && ctrl.PackMl.CurrentState == PackMlState.Execute,
            "PackML Start should succeed once S3F17 ProceedWithCarrier is verified.");

        Console.WriteLine($"[PASS] Test 45: SEMI E87 RFID & 25-Slot Mapper Cross-Slot Block (#6001) + S3F17/S3F18 ('{goodTag.CarrierId}', {goodTag.LotId}) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempRfidDir)) Directory.Delete(tempRfidDir, recursive: true);
    }
}

// Test 46: BangDB Persistent Unit Genealogy (e-DHR) 1:1 Forward/Backward Serial Traceability & CSV Export
{
    var tempGenDir = Path.Combine(Path.GetTempPath(), $"fb_genealogy_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempGenDir);
        ctrl.ScanCarrierRfidAndVerify("FOUP-901K", injectCrossSlot: false, autoHostProceed: true);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.SendPackMlCommand(PackMlCommand.Start);

        for (var i = 0; i < 2000 && ctrl.PackMl.CurrentState != PackMlState.Complete; i++)
        {
            ctrl.StepCycle(15.0);
        }
        Assert(ctrl.PackMl.CurrentState == PackMlState.Complete && ctrl.ProductionCount == 5,
            $"Expected 5-die lot completion for Genealogy test, got State={ctrl.PackMl.CurrentState}, Count={ctrl.ProductionCount}");

        var eqId = cloneProj.Equipment.Id;
        var allGen = ctrl.Analytics.Historian.QueryUnitGenealogy(eqId, null, 20);
        Assert(allGen.Count == 5 && allGen.All(g => g.CarrierId == "FOUP-901K" && g.Verdict == "BIN1_GOOD"),
            $"Expected 5 persisted BIN1_GOOD genealogy records in BangDB for FOUP-901K, got {allGen.Count}");

        // Search specific single die serial ID in BangDB index
        var targetSerial = allGen[2].UnitSerialId;
        var singleHit = ctrl.Analytics.Historian.QueryUnitGenealogy(eqId, targetSerial, 5);
        Assert(singleHit.Count == 1 && singleHit[0].UnitSerialId == targetSerial,
            $"Exact serial lookup for '{targetSerial}' must return 1 matching record.");

        var csv = ctrl.Analytics.Historian.ExportUnitGenealogyCsv(eqId, 20);
        Assert(csv.Contains("UnitSerialId,CarrierId,LotId", StringComparison.Ordinal) && csv.Contains(targetSerial, StringComparison.Ordinal),
            "Exported e-DHR CSV must contain header and persisted UnitSerialId.");

        Console.WriteLine($"[PASS] Test 46: BangDB Unit Genealogy e-DHR ({allGen.Count} dies persisted, Serial='{targetSerial}' indexed lookup & CSV) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempGenDir)) Directory.Delete(tempGenDir, recursive: true);
    }
}

// Test 47: Run-to-Run (R2R) EWMA Closed-Loop APC Thermal Drift Suppression & Guardband Clamp (#6002)
{
    // 1) Open-loop (APC Disabled) under +15um/cycle thermal drift -> error diverges > 140um
    var openR2R = new RunToRunApcController { Enabled = false, InjectThermalDrift = true, DriftRateXUmPerCycle = 15.0, DriftRateYUmPerCycle = -10.0 };
    openR2R.ResetOffsets(clearHistory: true);
    openR2R.InjectThermalDrift = true;
    for (var i = 0; i < 10; i++) openR2R.EvaluateAndStepCycle(0.002, -0.001, 0.01);
    var openSnap = openR2R.GetSnapshot();

    // 2) Closed-loop (APC Enabled, lambda=0.60) under identical thermal drift -> error tightly suppressed!
    var closedR2R = new RunToRunApcController { Enabled = true, LambdaGain = 0.60, GuardbandLimitUm = 220.0, DriftRateXUmPerCycle = 15.0, DriftRateYUmPerCycle = -10.0 };
    closedR2R.ResetOffsets(clearHistory: true);
    closedR2R.InjectThermalDrift = true;
    for (var i = 0; i < 10; i++) closedR2R.EvaluateAndStepCycle(0.002, -0.001, 0.01);
    var closedSnap = closedR2R.GetSnapshot();

    Assert(openSnap.AvgResidualUm > 90.0 && closedSnap.AvgResidualUm < 35.0 && closedSnap.ErrorReductionPct > 60.0,
        $"Expected R2R APC to suppress thermal drift (Open={openSnap.AvgResidualUm}um vs Closed={closedSnap.AvgResidualUm}um, Reduction={closedSnap.ErrorReductionPct}%)");

    // 3) Push drift past +/-220um guardband -> must clamp offset & trigger ExceededGuardband (#6002)
    var clampedHit = false;
    for (var i = 0; i < 12; i++)
    {
        var step = closedR2R.EvaluateAndStepCycle(0.005, 0.0, 0.0);
        if (step.ExceededGuardband) clampedHit = true;
    }
    var clampedSnap = closedR2R.GetSnapshot();
    Assert(clampedHit && clampedSnap.IsClampAlarmLatched && Math.Abs(clampedSnap.CurrentOffsetXUm) <= 220.01,
        $"R2R offset must clamp at +/-220um guardband; got Hit={clampedHit}, OffsetX={clampedSnap.CurrentOffsetXUm}um");

    Console.WriteLine($"[PASS] Test 47: Run-to-Run (R2R) Closed-Loop APC (Open {openSnap.AvgResidualUm:F1}um -> Closed {closedSnap.AvgResidualUm:F1}um, -{closedSnap.ErrorReductionPct:F1}% & ±220um Clamp) verified.");
    passed++;
}

// Test 48: 50Hz Blackbox Flight Recorder Pre/Post-Crash Kinematic & I/O Capsule Capture (#1002 SafetyDoor Crash)
{
    var tempBbDir = Path.Combine(Path.GetTempPath(), $"fb_blackbox_test_{Guid.NewGuid():N}");
    try
    {
        var cloneProj = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl = new EquipmentController(cloneProj, new ManagedProcessImageBus(), tempBbDir);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.SendPackMlCommand(PackMlCommand.Start);

        // Run normal multi-axis production for 50 scans (500ms pre-crash motion history)
        for (var i = 0; i < 50; i++) ctrl.StepCycle(10.0);

        // Open Safety Door mid-flight -> triggers #1002 ALM_SAFETY_DOOR_OPEN + E-Stop + Blackbox Incident Trigger!
        ctrl.Simulator.Faults.SafetyDoorOpen = true;
        ctrl.StepCycle(10.0);

        // Step 35 additional scans so post-trigger settle window (15 frames @ 20ms) finalizes the capsule!
        for (var i = 0; i < 35; i++) ctrl.StepCycle(10.0);

        var cap = ctrl.Blackbox.GetIncidentCapsule();
        Assert(cap is not null, "Expected frozen Blackbox capsule.");
        Assert(cap.Summary.TriggerAlarmCode == 1002,
            $"Expected frozen Blackbox capsule for Alarm #1002, got {cap.Summary.TriggerAlarmCode}");
        Assert(cap.Frames.Count >= 25 && cap.Summary.PreWindowMs >= 300.0 && cap.Summary.PostWindowMs >= 200.0,
            $"Expected both pre-trigger (>=300ms) and post-trigger (>=200ms) windows; got Frames={cap.Frames.Count}, Pre={cap.Summary.PreWindowMs}ms, Post={cap.Summary.PostWindowMs}ms");

        var trigFrame = cap.Frames[cap.Summary.TriggerFrameIndex];
        var firstPreFrame = cap.Frames[0];
        var lastPostFrame = cap.Frames[^1];
        Assert(Math.Abs(trigFrame.RelativeOffsetMs) < 0.01 && firstPreFrame.RelativeOffsetMs < 0 && lastPostFrame.RelativeOffsetMs > 0,
            "Blackbox timeline must center trigger frame at t=0.0ms with negative pre-frames and positive post-frames.");
        Assert(!firstPreFrame.EStopLatched && lastPostFrame.EStopLatched && lastPostFrame.DoMask == 0UL,
            "Pre-crash frame must show normal operation (EStop=false) while post-crash frame shows EStop=true & DO=0x0000.");

        Console.WriteLine($"[PASS] Test 48: 50Hz Blackbox Flight Recorder ('{cap.Summary.IncidentId}', {cap.Frames.Count} frames: -{cap.Summary.PreWindowMs:F0}ms..+{cap.Summary.PostWindowMs:F0}ms) verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempBbDir)) Directory.Delete(tempBbDir, recursive: true);
    }
}

// Test 49: Phase 12 — CC-Link IE Field Basic (SLMP 0x5400/0xD400, Cmd 0x0E00, RY/RX + RWw/RWr + CRC16)
{
    Assert(FieldDriverManager.NormalizeProtocolKey("cclink") == "CCLinkIe", "Expected 'cclink' alias to normalize to 'CCLinkIe'.");
    ReadOnlySpan<ushort> rww = [0xA55A, 0x1234, 0x00FF, 0x0007];
    var txCc = CCLinkIeCodec.BuildMasterCyclicFrame(serialNo: 91, groupNo: 1, ryBitMask: 0x0102030405060708UL, rww);
    Assert(txCc[0] == 0x54 && txCc[1] == 0x00 && txCc[15] == 0x00 && txCc[16] == 0x0E,
        "Expected SLMP 0x5400 subheader and 0x0E00 CC-Link IE Cyclic command.");

    ReadOnlySpan<ushort> rwr = [0x00FE, 0x2233];
    var rxCc = CCLinkIeCodec.SimulateSlaveCyclicResponse(serialNo: 91, stationNo: 2, rxBitMask: 0x00000000CAFEBABEUL, rwr);
    Assert(CCLinkIeCodec.TryParseSlaveCyclicResponse(rxCc, out var ccSeq, out var stNo, out var ccEnd, out var rxBits)
           && ccSeq == 91 && stNo == 2 && ccEnd == 0 && rxBits == 0x00000000CAFEBABEUL,
        "Expected valid CC-Link IE slave cyclic response & RX 64-bit mask.");

    // Verify CRC-16 CCITT rejects bit-corrupted frames
    rxCc[18] ^= 0xFF;
    Assert(!CCLinkIeCodec.TryParseSlaveCyclicResponse(rxCc, out _, out _, out _, out _),
        "Corrupted CC-Link IE frame must be rejected by CRC-16 CCITT.");
    Console.WriteLine("[PASS] Test 49: CC-Link IE Field Basic (SLMP 0x0E00 UDP 61450, RY/RX 64b & CRC-16) verified.");
    passed++;
}

// Test 50: Phase 12 — ODVA DeviceNet (11-bit CAN ID Group 2 Poll + CIP Explicit 0x0E/0x8E Assembly 0x04)
{
    Assert(FieldDriverManager.NormalizeProtocolKey("declvicenet") == "DeviceNet" &&
           FieldDriverManager.NormalizeProtocolKey("devicenet") == "DeviceNet",
        "Expected 'declvicenet'/'devicenet' aliases to normalize to 'DeviceNet'.");

    ReadOnlySpan<byte> outAssy150 = [0x3C, 0x00, 0x05, 0x01];
    var pollCmd = DeviceNetCodec.BuildPollIoCommandFrame(slaveMacId: 5, outAssy150);
    Assert(DeviceNetCodec.GetGroup2PollCommandCanId(5) == 0x42D && DeviceNetCodec.GetGroup2PollResponseCanId(5) == 0x385,
        "Expected standard ODVA Group 2 11-bit CAN IDs (PollCmd=0x42D, PollResp=0x385 for MAC#5).");

    ReadOnlySpan<byte> inAssy100 = [0xA7, 0x01, 0x00, 0x05];
    var pollResp = DeviceNetCodec.SimulatePollIoResponseFrame(slaveMacId: 5, inAssy100);
    Assert(DeviceNetCodec.TryParsePollIoResponse(pollResp, out var dnMac, out var dnCanId, out var dnIn)
           && dnMac == 5 && dnCanId == 0x385 && dnIn[0] == 0xA7,
        "Expected valid DeviceNet Group 2 Poll I/O response.");

    var cipReq = DeviceNetCodec.BuildExplicitCipRequestFrame(
        masterMacId: 0,
        destMacId: 22,
        DeviceNetCodec.CipServiceGetAttrSingle,
        DeviceNetCodec.CipClassAssembly,
        instanceId: 100,
        attributeId: 3);
    Assert(cipReq.Length == 14, "Expected 14-byte encapsulated CAN frame.");
    var cipResp = DeviceNetCodec.SimulateExplicitCipResponseFrame(0, 22, DeviceNetCodec.CipServiceGetAttrSingle, [0xF4, 0x01]);
    Assert(DeviceNetCodec.TryParseExplicitCipResponse(cipResp, out var expMac, out var svcReply, out var expData)
           && expMac == 22 && svcReply == 0x8E && expData.Length == 2,
        "Expected CIP Get_Attribute_Single reply 0x8E from MAC#22.");
    Console.WriteLine("[PASS] Test 50: ODVA DeviceNet (CAN ID 0x42D/0x385 Group 2 Poll & CIP Explicit 0x8E) verified.");
    passed++;
}

// Test 51: Phase 12 — PROFINET IO Real-Time (EtherType 0x8892, RT_CLASS_1 FrameID 0x8000, IOPS 0x80 & DCP 0xFEFE)
{
    Assert(FieldDriverManager.NormalizeProtocolKey("propfinet") == "ProfinetIo" &&
           FieldDriverManager.NormalizeProtocolKey("profinet") == "ProfinetIo",
        "Expected 'propfinet'/'profinet' aliases to normalize to 'ProfinetIo'.");

    var pnioRt = ProfinetIoRtCodec.BuildRtCyclicFrame(
        frameId: 0x8000,
        cycleCounter: 1024,
        processWord0: 0xCAFE,
        processWord1: 0x0055,
        servoSetpointX: 3600,
        servoSetpointZ: 480);
    Assert(pnioRt.Length == 60 && pnioRt[12] == 0x88 && pnioRt[13] == 0x92 && pnioRt[14] == 0x80 && pnioRt[15] == 0x00,
        "Expected 60-byte Ethernet frame with EtherType 0x8892 & RT_CLASS_1 FrameID 0x8000.");
    Assert(ProfinetIoRtCodec.TryParseRtCyclicFrame(pnioRt, out var fid, out var cycCnt, out var apduDs, out var w0, out var iopsGood)
           && fid == 0x8000 && cycCnt == 1024 && apduDs == 0x35 && w0 == 0xCAFE && iopsGood,
        "Expected PROFINET APDU DataStatus=0x35 (Primary+Valid+Run+OK) and IOPS=0x80 GOOD.");

    var dcpFrame = ProfinetIoRtCodec.BuildDcpIdentifyRequestFrame("et200sp-cell01");
    Assert(dcpFrame[12] == 0x88 && dcpFrame[13] == 0x92 && dcpFrame[14] == 0xFE && dcpFrame[15] == 0xFE && dcpFrame[16] == 0x05,
        "Expected PROFINET DCP Identify Multicast frame (FrameID 0xFEFE, ServiceId 0x05).");
    Console.WriteLine("[PASS] Test 51: PROFINET IO RT_CLASS_1 (EtherType 0x8892, FrameID 0x8000, IOPS=0x80 & DCP) verified.");
    passed++;
}

// Test 52: Phase 12 — FANUC FOCAS2 Ethernet CNC (0xA0A0A0A0 FlibHndl3, StatInfo/AbsPos/Spindle & 11-Driver Sync)
{
    Assert(FieldDriverManager.NormalizeProtocolKey("focas") == "FanucFocas",
        "Expected 'focas' alias to normalize to 'FanucFocas'.");

    var openReq = FanucFocasCodec.BuildFlibHndl3ConnectFrame();
    var openAck = FanucFocasCodec.SimulateFlibHndl3ConnectAckFrame(0x0001);
    Assert(openReq[0] == 0xA0 && openAck[0] == 0xA0 && openAck[6] == 0x01 && openAck[7] == 0x02,
        "Expected FOCAS2 0xA0A0A0A0 FlibHndl3 Connect Ack.");

    var cncRx = FanucFocasCodec.SimulateCncStatusAndPosResponseFrame(
        invokeId: 12,
        ewResult: FanucFocasCodec.EwOk,
        progNumber: 1024,
        autMode: 2,
        runMode: 3,
        emergencyFlag: 0,
        alarmFlag: 0,
        absXUm: 360125,
        absYUm: -12500,
        absZUm: 48000,
        spindleRpm: 28500,
        spindleLoadDeciPct: 325,
        feedMmMin: 1800,
        pmcG0008Word: 0x0010,
        pmcR0100Echo: 0x0005);
    Assert(FanucFocasCodec.TryParseCncStatusAndPosResponse(cncRx, out var fcInv, out var fcSnap)
           && fcInv == 12
           && fcSnap.ActiveProgram == "O1024"
           && fcSnap.CncMode == "MEM"
           && fcSnap.RunState == "STaRT"
           && Math.Abs(fcSnap.AbsXMm - 360.125) < 0.0001
           && fcSnap.ActualSpindleRpm == 28500,
        "Expected accurate FANUC FOCAS2 CNC state, 0.001mm coordinates & spindle RPM decode.");

    // End-to-End 11-Driver Cyclic Sync in EquipmentController (including CCLinkIe, DeviceNet, ProfinetIo, FanucFocas)
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    for (var i = 0; i < 12; i++) ctrl.StepCycle(10.0);

    var drvSnaps = ctrl.Drivers.GetDriverSnapshots();
    foreach (var proto in new[] { "CCLinkIe", "DeviceNet", "ProfinetIo", "FanucFocas" })
    {
        Assert(drvSnaps.Any(d => d.Protocol == proto && d.TxFrames > 0 && d.RxFrames > 0 && d.ErrorCount == 0),
            $"Expected active cyclic TX/RX with 0 errors for protocol '{proto}'.");
    }
    Assert(ctrl.Drivers.GetCCLinkStations().Count >= 3 &&
           ctrl.Drivers.GetDeviceNetNodes().Count >= 4 &&
           ctrl.Drivers.GetProfinetSlots().Count >= 4 &&
           ctrl.Drivers.GetFanucFocasTelemetry() is not null,
        "Expected live station/node/slot/CNC diagnostics from all 4 industrial drivers.");

    Console.WriteLine($"[PASS] Test 52: FANUC FOCAS2 CNC ('O1024', 28500 RPM) & {drvSnaps.Count}-Driver Full Industrial Matrix verified.");
    passed++;
}

// Test 53: Phase 13 — Headless Ubuntu Server LAN Network Binding Resolver (127.0.0.1 Default vs 0.0.0.0 LAN)
{
    var localCfg = ServerNetworkBindResolver.Resolve("127.0.0.1", "5180", "127.0.0.1");
    Assert(localCfg.KestrelListenUrl == "http://127.0.0.1:5180" && !localCfg.IsRemoteLanAccessible,
        "Default localhost binding should remain restricted to 127.0.0.1.");

    var ubuntuLanCfg = ServerNetworkBindResolver.Resolve("0.0.0.0", "5185", "0.0.0.0");
    Assert(ubuntuLanCfg.KestrelListenUrl == "http://0.0.0.0:5185"
           && ubuntuLanCfg.BangDbBindHost == "0.0.0.0"
           && ubuntuLanCfg.IsRemoteLanAccessible,
        "Ubuntu Server 0.0.0.0 binding should enable remote LAN access on custom port.");
    Console.WriteLine("[PASS] Test 53: Headless Ubuntu Server LAN Bind Resolver (127.0.0.1 vs 0.0.0.0:5185) verified.");
    passed++;
}

// Test 54: Phase 13 — 3rd-Order Jerk-Limited 7-Segment S-Curve Precision Trajectory Planner
{
    var fullMove = SevenSegmentSCurvePlanner.GenerateProfile(0.0, 360.0, 1000.0, 6000.0, 60000.0, 120);
    Assert(fullMove.ProfileRegime.StartsWith("7-Segment", StringComparison.Ordinal)
           && fullMove.TjSec > 0 && fullMove.TaSec > 0 && fullMove.TvSec > 0,
        $"Expected 7-segment full cruise regime, got {fullMove.ProfileRegime}");
    var endFull = fullMove.Samples[^1];
    Assert(Math.Abs(endFull.Position - 360.0) < 1e-3
           && Math.Abs(endFull.Velocity) < 1e-3
           && Math.Abs(endFull.Acceleration) < 1e-3
           && fullMove.TotalDurationMs > fullMove.TrapezoidDurationMs
           && fullMove.VibrationReductionPct > 50.0,
        "Expected exact C² target arrival (x=360mm, v=0, a=0) and >50% vibration suppression.");

    var microMove = SevenSegmentSCurvePlanner.GenerateProfile(0.0, 5.0, 800.0, 5000.0, 50000.0, 80);
    Assert(microMove.ProfileRegime.StartsWith("4-Segment", StringComparison.Ordinal)
           && microMove.TvSec == 0.0 && microMove.TaSec == 0.0,
        $"Expected 4-segment micro-stroke pure S-pulse regime, got {microMove.ProfileRegime}");
    var endMicro = microMove.Samples[^1];
    Assert(Math.Abs(endMicro.Position - 5.0) < 1e-3 && Math.Abs(endMicro.Velocity) < 1e-3,
        "Expected exact 5.0mm micro-stroke arrival with zero terminal velocity.");
    Console.WriteLine($"[PASS] Test 54: 7-Segment C² S-Curve Planner (360mm={fullMove.TotalDurationMs:F1}ms, Vib -{fullMove.VibrationReductionPct:F1}% & 5mm Micro-Stroke) verified.");
    passed++;
}

// Test 55: Phase 13 — L1 Real-Time Scan Jitter Histogram (µs), Watchdog & Alarm #7001 + SOP-RT-7001
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    for (var i = 0; i < 10; i++) ctrl.StepCycle(2.0);

    var rtHealthy = ctrl.RtMonitor.GetSnapshot(2.0);
    Assert(rtHealthy.Histogram.Count == 6 && rtHealthy.WatchdogHeartbeatCount >= 10 && rtHealthy.AvgJitterUs < 200.0,
        "Expected 6-bucket microsecond jitter histogram and active watchdog heartbeats.");

    ctrl.RtMonitor.GuardbandLimitUs = 1200.0;
    ctrl.RtMonitor.InjectJitterSpike = true;
    ctrl.StepCycle(2.0);

    var alm7001 = ctrl.Context.Alarms.ActiveAlarms.FirstOrDefault(a => a.Code == 7001);
    Assert(alm7001 is not null,
        "Expected Alarm #7001 (ALM_RT_WATCHDOG_JITTER) to be raised on scan jitter guardband violation.");
    var sop7001 = SemiE10OeeTracker.BuildSopForAlarm(alm7001);
    Assert(sop7001.SopId == "SOP-RT-7001",
        "Expected SOP-RT-7001 recovery procedure for Alarm #7001.");
    Console.WriteLine("[PASS] Test 55: L1 Microsecond Jitter Histogram, Hardware Watchdog & Alarm #7001 (SOP-RT-7001) verified.");
    passed++;
}

// Test 56: Phase 13 — Turnkey Ubuntu Server Deployment Stack (systemd RTPRIO/CAP_NET_RAW, LF Shell & Docker)
{
    var servicePath = Path.Combine(repoRoot, "deploy", "ubuntu", "factorybuilder.service");
    var installerPath = Path.Combine(repoRoot, "deploy", "ubuntu", "install-ubuntu-server.sh");
    var kioskPath = Path.Combine(repoRoot, "deploy", "ubuntu", "kiosk-hmi.sh");
    var dockerfilePath = Path.Combine(repoRoot, "Dockerfile");
    var composePath = Path.Combine(repoRoot, "docker-compose.yml");

    Assert(File.Exists(servicePath) && File.Exists(installerPath) && File.Exists(kioskPath)
           && File.Exists(dockerfilePath) && File.Exists(composePath),
        "Expected all Ubuntu Server systemd, installer, kiosk & Docker deployment files to exist.");

    var svcText = File.ReadAllText(servicePath);
    Assert(svcText.Contains("FB_HOST=0.0.0.0", StringComparison.Ordinal)
           && svcText.Contains("CAP_NET_RAW", StringComparison.Ordinal)
           && svcText.Contains("LimitRTPRIO=95", StringComparison.Ordinal),
        "Expected factorybuilder.service to configure FB_HOST=0.0.0.0, CAP_NET_RAW, and LimitRTPRIO=95.");

    var shRaw = File.ReadAllText(installerPath);
    Assert(!shRaw.Contains("\r\n", StringComparison.Ordinal) && shRaw.StartsWith("#!/usr/bin/env bash\n", StringComparison.Ordinal),
        "install-ubuntu-server.sh must strictly preserve POSIX LF line endings without CRLF.");

    var dockerText = File.ReadAllText(dockerfilePath);
    Assert(dockerText.Contains("rust:", StringComparison.Ordinal)
           && dockerText.Contains("golang:", StringComparison.Ordinal)
           && dockerText.Contains("dotnet/aspnet:9.0", StringComparison.Ordinal),
        "Expected 3-stage Rust + Go BangDB + .NET 9 Linux Dockerfile.");
    Console.WriteLine("[PASS] Test 56: Ubuntu Server 22.04/24.04 systemd Daemon, LF Installer & Multi-Stage Docker verified.");
    passed++;
}

// Test 57: ProjectWorkspaceManager Clean Starter Project — Static Validation, C# Codegen & Closed-Loop Cycle Execution
{
    var starter = ProjectWorkspaceManager.BuildCleanStarterProject("WaferSorter_01", "고속 웨이퍼 소터 #01", "Semiconductor", 2, 10);
    var report = ProjectValidatorAndCodegen.ValidateAndGenerate(starter);
    Assert(report.IsValid && report.Issues.Count == 0 && report.GeneratedFiles.Count >= 3,
        $"Clean starter project must pass static validation with 0 issues; got {report.Issues.Count} issues.");

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(starter, bus);
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Clean starter RESET must succeed.");
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "Clean starter START must succeed.");
    for (var step = 0; step < 320 && ctrl.ProductionCount < 1; step++)
    {
        ctrl.StepCycle(10.0);
    }
    Assert(ctrl.ProductionCount >= 1 && ctrl.Context.Alarms.ActiveAlarms.Count == 0,
        $"Clean starter project must complete >= 1 production cycle cleanly; count={ctrl.ProductionCount}");
    Console.WriteLine("[PASS] Test 57: Clean Starter Project Static Validation (0 issues) & Closed-Loop Production Cycle verified.");
    passed++;
}

// Test 58: ProjectWorkspaceManager Create, Save, ListAll, Open & Path-Traversal Slug Sanitization
{
    var tempWsRoot = Path.Combine(Path.GetTempPath(), $"fb_proj_ws_{Guid.NewGuid():N}");
    try
    {
        var templatesDir = Path.Combine(repoRoot, "templates");
        var ws = new ProjectWorkspaceManager(tempWsRoot, templatesDir);

        Assert(ProjectWorkspaceManager.SanitizeSlug("../../etc/passwd") == "etc-passwd",
            "SanitizeSlug must strip path traversal tokens.");
        Assert(ProjectWorkspaceManager.SanitizeEquipmentId("99-Bad Name!") == "EQ_99_Bad_Name",
            "SanitizeEquipmentId must produce valid C# identifier.");

        var created = ProjectWorkspaceManager.BuildCleanStarterProject("Cell_Alpha", "알파 공정 설비", "Display");
        var savePath = ws.GetUserProjectFilePath("cell-alpha");
        created.SaveToFile(savePath);

        var all = ws.ListAll("project:cell-alpha");
        Assert(all.Any(e => e.ProjectKey == "project:cell-alpha" && e.IsActive && e.Domain == "Display")
               && all.Any(e => e.ProjectKey == "template:semi-pick-and-place"),
            "ListAll must enumerate both user projects and built-in reference templates.");

        Assert(ws.TryResolvePath("project:cell-alpha", out var src, out var slug, out var resolvedPath)
               && src == "project" && slug == "cell-alpha" && File.Exists(resolvedPath),
            "TryResolvePath must resolve saved user project.");
        var reopened = EquipmentProject.LoadFromFile(resolvedPath);
        Assert(reopened.Equipment.Id == "Cell_Alpha" && reopened.Units.Count == 1,
            "Reopened project must match saved metadata and units.");

        Console.WriteLine("[PASS] Test 58: ProjectWorkspaceManager Create, Save, ListAll, Open & Slug Security verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempWsRoot)) Directory.Delete(tempWsRoot, recursive: true);
    }
}

// Test 59: ProjectWorkspaceManager Save-As (CloneProject), Hot-Reload & DeleteUserProject Lifecycle
{
    var tempWsRoot = Path.Combine(Path.GetTempPath(), $"fb_proj_clone_{Guid.NewGuid():N}");
    try
    {
        var ws = new ProjectWorkspaceManager(tempWsRoot, Path.Combine(repoRoot, "templates"));
        var cloned = ProjectWorkspaceManager.CloneProject(project, "DieBonder_Cell02", "다이본더 2호기 파생 프로젝트", "Semiconductor");
        var clonePath = ws.GetUserProjectFilePath("diebonder-cell02");
        cloned.SaveToFile(clonePath);

        using var bus = NativeRustProcessImageBus.CreatePreferred();
        using var ctrl = new EquipmentController(project, bus);
        var loadedClone = EquipmentProject.LoadFromFile(clonePath);
        ctrl.ReloadProject(loadedClone);
        Assert(ctrl.Context.Project.Equipment.Id == "DieBonder_Cell02" && ctrl.Units.Count == project.Units.Count,
            "EquipmentController.ReloadProject must hot-reload cloned Save-As project.");

        Assert(ws.DeleteUserProject("diebonder-cell02", out _) && !ws.UserProjectExists("diebonder-cell02"),
            "DeleteUserProject must remove user project directory cleanly.");
        Console.WriteLine("[PASS] Test 59: Project Save-As Clone, Runtime Hot-Reload & Safe Deletion verified.");
        passed++;
    }
    finally
    {
        if (Directory.Exists(tempWsRoot)) Directory.Delete(tempWsRoot, recursive: true);
    }
}

// Test 60: 운전 중 핫리로드 거부 · 정지 상태 핫리로드는 비상정지 래치와 출력을 유지
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.SendPackMlCommand(PackMlCommand.Start);
    for (var i = 0; i < 20; i++) ctrl.StepCycle(10.0);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Execute, "Precondition: Execute.");
    Assert(!ctrl.CanReloadProject(out var why) && why.Length > 0, "Reload must be refused while executing.");
    var threw = false;
    try { ctrl.ReloadProject(project); } catch (InvalidOperationException) { threw = true; }
    Assert(threw && ctrl.PackMl.CurrentState == PackMlState.Execute, "ReloadProject must throw and leave Execute untouched.");

    // 비상정지 → 저장해도 래치가 유지되어야 한다
    ctrl.Simulator.Faults.EmoPressed = true;
    ctrl.StepCycle(10.0);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Aborted && bus.IsEStopLatched, "Precondition: Aborted with E-Stop latched.");
    var doBefore = bus.ReadDoMask();
    ctrl.ReloadProject(project);
    Assert(bus.IsEStopLatched, "Hot reload must NOT clear the E-Stop latch.");
    Assert(bus.ReadDoMask() == doBefore, "Hot reload must NOT rewrite outputs.");
    Console.WriteLine("[PASS] Test 60: Hot reload refused while running; reload keeps E-Stop latch and outputs.");
    passed++;
}

// Test 61: 비상정지 원인이 남아 있으면 Clear/Reset 거부 → 원인 제거 후 정상 복구
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    ctrl.SendPackMlCommand(PackMlCommand.Start);
    for (var i = 0; i < 10; i++) ctrl.StepCycle(10.0);
    ctrl.Simulator.Faults.EmoPressed = true;
    ctrl.StepCycle(10.0);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Aborted, "Precondition: Aborted.");

    var refused = ctrl.SendPackMlCommand(PackMlCommand.Clear);
    Assert(!refused.Accepted && refused.Message.Contains("비상정지 원인"), "Refused Clear must report the reason.");
    Assert(ctrl.PackMl.CurrentState == PackMlState.Aborted && bus.IsEStopLatched,
        "Clear must be refused (stay Aborted, latch kept) while EMO input is still not OK.");

    ctrl.Simulator.Faults.EmoPressed = false;
    ctrl.StepCycle(10.0);
    ctrl.SendPackMlCommand(PackMlCommand.Clear);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Stopped && !bus.IsEStopLatched, "Clear must succeed once EMO input is OK.");
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Idle, "Reset must reach Idle when safety inputs are healthy.");
    ctrl.Simulator.Faults.EmoPressed = true;
    ctrl.StepCycle(10.0);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Aborted && bus.IsEStopLatched, "EMO while Idle must latch the E-stop too.");
    Console.WriteLine("[PASS] Test 61: E-Stop recovery gated on real emergency interlock inputs.");
    passed++;
}

// Test 62: 검증기 — 조건식 이름 오타·없는 축/포지션 감지, 기본 템플릿은 깨끗해야 한다
{
    foreach (var tpl in new[] { "semi-pick-and-place", "inline-conveyor-cell" })
    {
        var tp = EquipmentProject.LoadFromFile(Path.Combine(repoRoot, "templates", tpl, "project.json"));
        var tIssues = ProjectValidatorAndCodegen.Validate(tp);
        var bad = tIssues.Where(i => i.Code is "VAL_EXPR_SYMBOL" or "VAL_MISSING_AXIS" or "VAL_MISSING_POSITION" or "VAL_MISSING_DEVICE" or "VAL_NO_ESTOP_INTERLOCK").ToList();
        Assert(bad.Count == 0, $"Template '{tpl}' must have no symbol issues: {string.Join(" | ", bad.Select(b => b.Message))}");
    }

    var broken = EquipmentProject.LoadFromFile(samplePath);
    var st0 = broken.Units[0].States.First(s => s.Transitions.Count > 0);
    st0.Transitions[0].Condition = "DI_StageClampFwdd == 1 && Axis_Z.InPos(Pos_Nowhere)";
    var moveState = broken.Units.SelectMany(u => u.States).First(s => s.Action.Command == "MoveAxisNamed");
    moveState.Action.Argument = "Pos_Typo";
    var issues = ProjectValidatorAndCodegen.Validate(broken);
    Assert(issues.Any(i => i.Code == "VAL_EXPR_SYMBOL" && i.Message.Contains("DI_StageClampFwdd")), "Unknown IO symbol must be reported.");
    Assert(issues.Any(i => i.Code == "VAL_EXPR_SYMBOL" && i.Message.Contains("Pos_Nowhere")), "Unknown position in InPos must be reported.");
    Assert(issues.Any(i => i.Code == "VAL_MISSING_POSITION" && i.Severity == "Error"), "Missing move position must be an error.");
    Console.WriteLine("[PASS] Test 62: Validator catches expression symbol typos and missing move targets; templates clean.");
    passed++;
}

// Test 63: 스텝 스크립트 위험 API 차단 · 템플릿 스크립트는 그대로 컴파일
{
    using var compiler = new RoslynScriptCompiler();
    var evil = compiler.VerifyOnly("System.IO.File.WriteAllText(\"/tmp/x\", \"y\"); return ScriptResult.Ok();");
    Assert(!evil.Succeeded && evil.Diagnostics.Any(d => d.Code == "FB_SCRIPT_FORBIDDEN"), "File IO in a step script must be rejected.");
    var evil2 = compiler.VerifyOnly("var t = typeof(string).Assembly; return ScriptResult.Ok();");
    Assert(!evil2.Succeeded, "Reflection in a step script must be rejected.");
    var tplScript = project.Units.SelectMany(u => u.States).Select(s => s.Action.ScriptPreview).First(x => !string.IsNullOrWhiteSpace(x));
    var okRep = compiler.VerifyOnly(tplScript!);
    Assert(okRep.Succeeded, $"Template step script must still compile: {string.Join(" | ", okRep.Diagnostics.Select(d => d.Message))}");
    Console.WriteLine("[PASS] Test 63: Step scripts reject file/reflection APIs; template script compiles.");
    passed++;
}

// Test 64: Modbus TCP 실장비 입출력 클라이언트 — 주소 해석, 연속 구간, 입력 읽기(FC02/FC01), 코일 쓰기(FC0F)
{
    Assert(ModbusAddress.TryParse("di:7", out var a1) && a1.Area == ModbusArea.DiscreteInput && a1.Offset == 7, "DI address parse");
    Assert(ModbusAddress.TryParse("COIL:12", out var a2) && a2.Area == ModbusArea.Coil && !ModbusAddress.TryParse("X10", out _), "COIL parse / reject unknown");
    var ranges = ModbusTcpIoClient.ContiguousRanges(new[] { 5, 3, 4, 10, 11, 20 }).ToList();
    Assert(ranges.SequenceEqual(new[] { (3, 3), (10, 2), (20, 1) }), $"Contiguous ranges: {string.Join(",", ranges)}");

    using var server = new FakeModbusServer();
    server.DiscreteInputs[4] = true;
    server.Coils[9] = true;
    using var client = new ModbusTcpIoClient($"127.0.0.1:{server.Port}/1", new[]
    {
        new ModbusIoBinding(0, true, new ModbusAddress(ModbusArea.DiscreteInput, 4)),
        new ModbusIoBinding(1, true, new ModbusAddress(ModbusArea.DiscreteInput, 5)),
        new ModbusIoBinding(2, true, new ModbusAddress(ModbusArea.Coil, 9)),
        new ModbusIoBinding(3, false, new ModbusAddress(ModbusArea.Coil, 20)),
        new ModbusIoBinding(5, false, new ModbusAddress(ModbusArea.Coil, 21)),
    }, pollMs: 10);
    client.SetDesiredOutputs((1UL << 3) | (0UL << 5));
    var ok = WaitUntil(() => client.TryGetInputs(out var m, out _) && m == 0b101 && server.Coils[20] && !server.Coils[21], 3000);
    client.TryGetInputs(out var gotMask, out var gotAge);
    Assert(ok, $"Modbus client must read DI ch0/ch2 and write coil 20 (mask=0b{Convert.ToString((long)gotMask, 2)}, coil20={server.Coils[20]}, status={client.Status}, err={client.LastError})");
    Assert(gotAge < TimeSpan.FromSeconds(1), "Input snapshot must be fresh.");
    Console.WriteLine("[PASS] Test 64: Modbus TCP real I/O client reads inputs and writes coils on its own thread.");
    passed++;
}

// Test 65: 실장비 모드 — 가상 설비 꺼짐, 입력은 통신에서만, 출력은 장비로, 원점 없으면 리셋·이동 거부, 통신 끊김 → 비상정지
{
    var server = new FakeModbusServer();
    var real = EquipmentProject.LoadFromFile(samplePath);
    real.Equipment.PlantMode = "Real";
    real.FieldDrivers.RemoveAll(d => d.Protocol.Contains("Modbus", StringComparison.OrdinalIgnoreCase));
    real.FieldDrivers.Add(new FieldDriverSpec { Id = "PLC1", Name = "현장 PLC", Protocol = "ModbusTcp", Endpoint = $"127.0.0.1:{server.Port}", Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 10 });
    foreach (var io in real.IoPoints.Where(p => p.Direction is "DI" or "DO"))
    {
        io.DriverId = "PLC1";
        io.Address = io.Direction == "DI" ? $"DI:{io.Channel}" : $"COIL:{io.Channel}";
    }
    var realIssues = ProjectValidatorAndCodegen.Validate(real).Where(i => i.Code.StartsWith("VAL_REAL_IO", StringComparison.Ordinal)).ToList();
    Assert(realIssues.Count == 0, $"Fully mapped real project must pass I/O validation: {string.Join(" | ", realIssues.Select(i => i.Message))}");

    var emo = real.IoPoints.First(p => p.Id == "DI_EmoOk");
    var door = real.IoPoints.First(p => p.Id == "DI_SafetyDoorClosed");
    server.DiscreteInputs[emo.Channel] = true;
    server.DiscreteInputs[door.Channel] = true;

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(real, bus);
    ctrl.RealIoStartupGrace = TimeSpan.Zero;
    Assert(ctrl.RealPlantMode && !ctrl.SimulationEnabled && ctrl.RealIoProblems.Count == 0, "Controller must be in real mode with no I/O problems.");

    var gotInputs = WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(emo.Channel) && bus.ReadDi(door.Channel); }, 3000);
    Assert(gotInputs, "Real inputs must flow from the Modbus server into the process image.");
    var anyOtherDi = real.IoPoints.First(p => p.Direction == "DI" && p.Id != emo.Id && p.Id != door.Id);
    Assert(!bus.ReadDi(anyOtherDi.Channel), "Inputs not set on the server must stay OFF (no simulated defaults in real mode).");

    var cyl = ctrl.Context.Cylinders.Values.First();
    var fwdDo = real.IoPoints.First(p => p.Id == cyl.Spec.Bindings["fwdDo"]);
    // 바쁜 PC에서는 첫 응답이 첫 스캔보다 늦어 (유예 0이므로) #8100 비상정지로 시작할 수 있다 → 입력 정상 후 [알람 해제]
    if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
    var act = cyl.ActuateFwd();
    var outputReached = WaitUntil(() => { ctrl.StepCycle(10.0); return server.Coils[fwdDo.Channel]; }, 3000);
    Assert(act.Accepted && outputReached, $"Output must reach the Modbus server coil {fwdDo.Channel}. (accepted={act.Accepted} {act.Message}, state={ctrl.PackMl.CurrentState}, latched={bus.IsEStopLatched}, alarms={string.Join(" / ", ctrl.Context.Alarms.ActiveAlarms.Select(x => $"{x.Code} {x.Message}"))})");

    if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
    var reset = ctrl.SendPackMlCommand(PackMlCommand.Reset);
    Assert(!reset.Accepted && reset.Message.Contains("원점") && ctrl.PackMl.CurrentState == PackMlState.Stopped,
        $"Reset must be refused while axes are not homed in real mode: {reset.Message} / {ctrl.PackMl.CurrentState}");
    var mv = ctrl.Context.Axes.Values.First().MoveNamed(real.Axes[0].Positions[0].Id);
    Assert(!mv.Accepted && mv.Message.Contains("원점"), "Unhomed axis must refuse motion in real mode.");

    server.Dispose(); // 통신 끊김
    var tripped = WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.PackMl.CurrentState == PackMlState.Aborted; }, 4000);
    Assert(tripped && ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmRealIoLost),
        $"I/O comm loss must raise #{EquipmentController.AlarmRealIoLost} and abort (state={ctrl.PackMl.CurrentState}).");
    Assert(!bus.ReadDi(emo.Channel) && bus.IsEStopLatched, "On comm loss all mapped inputs must drop to OFF and the E-stop must latch.");

    // 가상 → 실장비 전환(핫리로드) 시 가상 운전에서 켜진 출력이 실제 장비로 나가면 안 된다
    {
        using var server2 = new FakeModbusServer();
        foreach (var d in real.FieldDrivers.Where(d => d.Id == "PLC1")) d.Endpoint = $"127.0.0.1:{server2.Port}";
        using var bus2 = NativeRustProcessImageBus.CreatePreferred();
        var simFirst = EquipmentProject.LoadFromFile(samplePath);
        using var ctrl2 = new EquipmentController(simFirst, bus2);
        ctrl2.Context.Cylinders.Values.First().ActuateBwd();
        ctrl2.StepCycle(10.0);
        Assert(bus2.ReadDoMask() != 0, "Precondition: simulation left an output ON.");
        ctrl2.SendPackMlCommand(PackMlCommand.Reset); // 가상 모드 원점 → Homed 표시가 남는다
        ctrl2.SendPackMlCommand(PackMlCommand.Stop);
        Assert(ctrl2.Context.Axes.Values.All(a => a.IsHomed), "Precondition: simulation homed the axes.");
        ctrl2.Context.Cylinders.Values.First().ActuateBwd();
        ctrl2.ReloadProject(real);
        Assert(ctrl2.RealPlantMode && bus2.ReadDoMask() == 0, "Switching simulation → real must start with all outputs OFF.");
        Assert(ctrl2.Context.Axes.Values.All(a => !a.IsHomed), "Switching simulation → real must forget simulated homing.");
    }

    // FAT는 실장비 프로젝트여도 가상 설비로만 돈다 (실제 PLC 코일을 건드리지 않는다)
    {
        using var server3 = new FakeModbusServer();
        foreach (var d in real.FieldDrivers.Where(d => d.Id == "PLC1")) d.Endpoint = $"127.0.0.1:{server3.Port}";
        var fat = ScenarioQualificationRunner.RunFullSuite(real, codegenValid: true, generatedFileCount: 1);
        Thread.Sleep(200);
        Assert(server3.Coils.All(c => !c) && fat.Results.Count == 6, "FAT on a real-mode project must not drive the real PLC.");
        Assert(real.Equipment.PlantMode == "Real", "FAT must not modify the caller's project.");
    }

    var unmapped = EquipmentProject.LoadFromFile(samplePath);
    unmapped.Equipment.PlantMode = "Real";
    Assert(ProjectValidatorAndCodegen.Validate(unmapped).Any(i => i.Code == "VAL_REAL_IO_UNMAPPED" && i.Severity == "Error"),
        "Real mode with unmapped I/O must be a validation error.");
    Console.WriteLine("[PASS] Test 65: Real plant mode — field inputs only, outputs to PLC, homing gate, comm-loss E-stop.");
    passed++;
}

// Test 66: PLC 위치결정 축 — 원점 초기화가 PLC 원점 복귀를 기다렸다 끝나고, 이동은 목표 레지스터·시작 신호로 PLC에 전달된다
{
    (EquipmentProject proj, FakeModbusServer srv, List<FakeModbusServer.AxisEmu> emus) BuildPlcAxisProject(bool homingWorks, int homeTimeoutMs)
    {
        var srv = new FakeModbusServer();
        var proj = EquipmentProject.LoadFromFile(samplePath);
        proj.Equipment.PlantMode = "Real";
        proj.FieldDrivers.RemoveAll(d => d.Protocol.Contains("Modbus", StringComparison.OrdinalIgnoreCase));
        proj.FieldDrivers.Add(new FieldDriverSpec { Id = "PLC1", Name = "PLC", Protocol = "ModbusTcp", Endpoint = $"127.0.0.1:{srv.Port}", Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 10 });
        var emus = new List<FakeModbusServer.AxisEmu>();
        var n = 0;
        foreach (var ax in proj.Axes)
        {
            int di0 = 40 + n * 2, do0 = 40 + n * 2, hr = 100 + n * 2, ir = 200 + n * 2;
            proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Home", Direction = "DO", Channel = do0, Description = "원점 시작" });
            proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Move", Direction = "DO", Channel = do0 + 1, Description = "이동 시작" });
            proj.IoPoints.Add(new IoPointSpec { Id = $"DI_{ax.Id}_HomeDone", Direction = "DI", Channel = di0, Description = "원점 완료" });
            proj.IoPoints.Add(new IoPointSpec { Id = $"DI_{ax.Id}_Busy", Direction = "DI", Channel = di0 + 1, Description = "이동 중" });
            ax.Motion = new AxisMotionSpec
            {
                DriverId = "PLC1", HomeStartDo = $"DO_{ax.Id}_Home", HomeDoneDi = $"DI_{ax.Id}_HomeDone",
                MoveStartDo = $"DO_{ax.Id}_Move", BusyDi = $"DI_{ax.Id}_Busy",
                TargetPosRegister = $"HR:{hr}", ActualPosRegister = $"IR:{ir}", CountsPerUnit = 1000, HomeTimeoutMs = homeTimeoutMs
            };
            var emu = new FakeModbusServer.AxisEmu { HomeStartCoil = do0, HomeDoneDi = di0, MoveStartCoil = do0 + 1, BusyDi = di0 + 1, TargetHr = hr, ActualIr = ir, HomingWorks = homingWorks };
            emus.Add(emu);
            srv.EmulateAxis(emu);
            n++;
        }
        foreach (var io in proj.IoPoints.Where(p => p.Direction is "DI" or "DO"))
        {
            io.DriverId = "PLC1";
            io.Address = io.Direction == "DI" ? $"DI:{io.Channel}" : $"COIL:{io.Channel}";
        }
        srv.DiscreteInputs[proj.IoPoints.First(p => p.Id == "DI_EmoOk").Channel] = true;
        srv.DiscreteInputs[proj.IoPoints.First(p => p.Id == "DI_SafetyDoorClosed").Channel] = true;
        foreach (var ch in RetractedCylinderSensors(proj)) srv.DiscreteInputs[ch] = true; // 원점 초기화는 후진 센서까지 확인해야 끝난다
        return (proj, srv, emus);
    }

    var (proj, srv, emus) = BuildPlcAxisProject(homingWorks: true, homeTimeoutMs: 5000);
    var axisIssues = ProjectValidatorAndCodegen.Validate(proj).Where(i => i.Code.StartsWith("VAL_REAL", StringComparison.Ordinal) && i.Severity == "Error").ToList();
    Assert(axisIssues.Count == 0, $"PLC axis project must validate: {string.Join(" | ", axisIssues.Select(i => i.Message))}");
    using (srv)
    {
        using var bus = NativeRustProcessImageBus.CreatePreferred();
        using var ctrl = new EquipmentController(proj, bus);
        ctrl.RealIoStartupGrace = TimeSpan.Zero;
        Assert(ctrl.RealIoProblems.Count == 0 && ctrl.Context.Axes.Values.All(a => a.MotionProvider is not null),
            $"All axes must get a PLC motion provider: {string.Join(" | ", ctrl.RealIoProblems)}");
        WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(proj.IoPoints.First(p => p.Id == "DI_EmoOk").Channel); }, 3000);
        // 통신이 붙기 전 입력이 OFF라 비상정지로 시작한다 → 입력 정상 후 [알람 해제]
        if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
        Assert(ctrl.PackMl.CurrentState == PackMlState.Stopped, $"Precondition: Stopped after Clear (state={ctrl.PackMl.CurrentState}).");

        var r = ctrl.SendPackMlCommand(PackMlCommand.Reset);
        Assert(r.Accepted && ctrl.PackMl.CurrentState == PackMlState.Resetting, $"Reset must wait for PLC homing (state={ctrl.PackMl.CurrentState}, msg={r.Message}).");
        var homeCoil = emus[0].HomeStartCoil;
        Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return srv.Coils[homeCoil]; }, 2000), "Home start request must reach the PLC.");
        Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.PackMl.CurrentState == PackMlState.Idle; }, 5000),
            $"Reset must finish once the PLC reports all axes homed (state={ctrl.PackMl.CurrentState}).");
        Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return !srv.Coils[homeCoil]; }, 2000), "Home start request must drop after home done.");

        var axX = ctrl.Context.Axes["Axis_X"];
        var pos = proj.Axes.First(a => a.Id == "Axis_X").Positions.Last();
        var mv = axX.MoveNamed(pos.Id);
        Assert(mv.Accepted, $"Homed PLC axis must accept motion: {mv.Message}");
        ctrl.StepCycle(10.0);
        Assert(!axX.IsInNamedPosition(pos.Id), "Axis must not report in-position before the PLC has moved.");
        Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return axX.IsInNamedPosition(pos.Id); }, 3000),
            $"Axis must reach {pos.Id} via PLC (actual={axX.ActualPos}, target={pos.Target}).");
        var hrValue = FactoryBuilder.Drivers.Protocols.ModbusTcpIoClient.Combine(srv.HoldingRegisters[emus[0].TargetHr], srv.HoldingRegisters[emus[0].TargetHr + 1], true);
        Assert(hrValue == (int)Math.Round(pos.Target * 1000), $"Target register must hold {pos.Target * 1000} counts (got {hrValue}).");
        Assert(!srv.Coils[emus[0].MoveStartCoil], "Move start request must drop after the PLC acknowledged.");
    }

    var (proj2, srv2, _) = BuildPlcAxisProject(homingWorks: false, homeTimeoutMs: 1000);
    using (srv2)
    {
        using var bus2 = NativeRustProcessImageBus.CreatePreferred();
        using var ctrl2 = new EquipmentController(proj2, bus2);
        ctrl2.RealIoStartupGrace = TimeSpan.Zero;
        WaitUntil(() => { ctrl2.StepCycle(10.0); return bus2.ReadDi(proj2.IoPoints.First(p => p.Id == "DI_EmoOk").Channel); }, 3000);
        if (ctrl2.PackMl.CurrentState == PackMlState.Aborted) ctrl2.SendPackMlCommand(PackMlCommand.Clear);
        ctrl2.SendPackMlCommand(PackMlCommand.Reset);
        Assert(WaitUntil(() => { ctrl2.StepCycle(10.0); return ctrl2.PackMl.CurrentState == PackMlState.Stopped; }, 4000)
               && ctrl2.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmHomingTimeout),
            $"Homing that never completes must time out to Stopped with #{EquipmentController.AlarmHomingTimeout} (state={ctrl2.PackMl.CurrentState}).");
        Assert(WaitUntil(() => { ctrl2.StepCycle(10.0); return !srv2.Coils[40]; }, 2000), "Home request must be withdrawn after timeout.");
    }
    Console.WriteLine("[PASS] Test 66: PLC positioning axes — Reset waits for PLC homing, moves go through target register/start handshake, homing timeout.");
    passed++;
}

// Test 67: P0 안전 — 비상정지 해제 직후 잔류 MoveStart 재기동 금지, StopDo 펄스 & TargetVelRegister 전송 검증
{
    using var srv = new FakeModbusServer();
    var proj = EquipmentProject.LoadFromFile(samplePath);
    proj.Equipment.PlantMode = "Real";
    proj.FieldDrivers.RemoveAll(d => d.Protocol.Contains("Modbus", StringComparison.OrdinalIgnoreCase));
    proj.FieldDrivers.Add(new FieldDriverSpec { Id = "PLC1", Name = "PLC", Protocol = "ModbusTcp", Endpoint = $"127.0.0.1:{srv.Port}", Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 10 });
    var emus = new List<FakeModbusServer.AxisEmu>();
    var n = 0;
    foreach (var ax in proj.Axes)
    {
        int di0 = 40 + n * 2, do0 = 40 + n * 3, hr = 100 + n * 2, velHr = 150 + n * 2, ir = 200 + n * 2;
        proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Home", Direction = "DO", Channel = do0, Description = "원점 시작" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Move", Direction = "DO", Channel = do0 + 1, Description = "이동 시작" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Stop", Direction = "DO", Channel = do0 + 2, Description = "축 정지" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DI_{ax.Id}_HomeDone", Direction = "DI", Channel = di0, Description = "원점 완료" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DI_{ax.Id}_Busy", Direction = "DI", Channel = di0 + 1, Description = "이동 중" });
        ax.Motion = new AxisMotionSpec
        {
            DriverId = "PLC1", HomeStartDo = $"DO_{ax.Id}_Home", HomeDoneDi = $"DI_{ax.Id}_HomeDone",
            MoveStartDo = $"DO_{ax.Id}_Move", BusyDi = $"DI_{ax.Id}_Busy", StopDo = $"DO_{ax.Id}_Stop",
            TargetPosRegister = $"HR:{hr}", TargetVelRegister = $"HR:{velHr}", ActualPosRegister = $"IR:{ir}",
            CountsPerUnit = 1000, HomeTimeoutMs = 5000
        };
        var emu = new FakeModbusServer.AxisEmu
        {
            HomeStartCoil = do0, HomeDoneDi = di0, MoveStartCoil = do0 + 1, StopCoil = do0 + 2,
            BusyDi = di0 + 1, TargetHr = hr, ActualIr = ir, DelayMs = 150
        };
        emus.Add(emu);
        srv.EmulateAxis(emu);
        n++;
    }
    foreach (var io in proj.IoPoints.Where(p => p.Direction is "DI" or "DO"))
    {
        io.DriverId = "PLC1";
        io.Address = io.Direction == "DI" ? $"DI:{io.Channel}" : $"COIL:{io.Channel}";
    }
    srv.DiscreteInputs[proj.IoPoints.First(p => p.Id == "DI_EmoOk").Channel] = true;
    srv.DiscreteInputs[proj.IoPoints.First(p => p.Id == "DI_SafetyDoorClosed").Channel] = true;
    foreach (var ch in RetractedCylinderSensors(proj)) srv.DiscreteInputs[ch] = true;

    var issues = ProjectValidatorAndCodegen.Validate(proj).Where(i => i.Severity == "Error").ToList();
    Assert(issues.Count == 0, $"Project with StopDo/TargetVelRegister must validate cleanly: {string.Join(" | ", issues.Select(i => i.Message))}");

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(proj, bus);
    ctrl.RealIoStartupGrace = TimeSpan.Zero;
    WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(proj.IoPoints.First(p => p.Id == "DI_EmoOk").Channel); }, 3000);
    if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.PackMl.CurrentState == PackMlState.Idle; }, 5000), "Homing must finish.");

    // 1) 이동 명령 직후(PLC Busy 전) 비상정지 → Clear 후 MoveStart가 절대 다시 올라오면 안 된다
    var axX = ctrl.Context.Axes["Axis_X"];
    var pos = proj.Axes.First(a => a.Id == "Axis_X").Positions.Last();
    Assert(axX.MoveNamed(pos.Id).Accepted, "Move should be accepted before abort.");
    ctrl.SendPackMlCommand(PackMlCommand.Abort);
    ctrl.StepCycle(10.0);
    Assert(!bus.ReadDo(emus[0].MoveStartCoil), "MoveStart DO must be OFF on Abort.");
    var cleared = ctrl.SendPackMlCommand(PackMlCommand.Clear);
    Assert(cleared.Accepted && ctrl.PackMl.CurrentState == PackMlState.Stopped, "Clear should succeed when E-stop inputs are healthy.");
    ctrl.StepCycle(10.0);
    Assert(!bus.ReadDo(emus[0].MoveStartCoil), "MoveStart DO must NOT spuriously re-assert after E-Stop Clear.");

    // 2) 이동 중 Stop 명령 시 TargetVelRegister가 쓰이고 StopDo 펄스가 PLC에 전달된다
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted && ctrl.PackMl.CurrentState == PackMlState.Idle, "Reset should finish immediately when already homed.");
    Assert(axX.MoveNamed(pos.Id).Accepted, "Move should start.");
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return srv.DiscreteInputs[emus[0].BusyDi]; }, 2000), "PLC axis should become busy.");
    var velWritten = ModbusTcpIoClient.Combine(srv.HoldingRegisters[150], srv.HoldingRegisters[151], true);
    var expectedVel = (int)Math.Round(Math.Clamp(Math.Abs(pos.Velocity), 1.0, axX.Spec.MaxVelocity) * 1000);
    Assert(velWritten == expectedVel, $"TargetVelRegister must receive {expectedVel}, got {velWritten}.");

    ctrl.SendPackMlCommand(PackMlCommand.Stop);
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return emus[0].StopSeen && !srv.DiscreteInputs[emus[0].BusyDi]; }, 2000),
        "Stop command must send StopDo pulse and halt moving PLC axis.");
    Console.WriteLine("[PASS] Test 67: E-Stop clears pending PLC MoveStart, TargetVelRegister writes speed, and Stop sends StopDo pulse.");
    passed++;
}

// Test 68: P0 안전 — 실장비 모드 안전 DI Force 차단, I/O Force 활성 중 자동 시작 차단, 실장비 실린더/진공 텔레메트리 및 NoData 검증
{
    using var srv = new FakeModbusServer();
    var real = EquipmentProject.LoadFromFile(samplePath);
    real.Equipment.PlantMode = "Real";
    real.FieldDrivers.RemoveAll(d => d.Protocol.Contains("Modbus", StringComparison.OrdinalIgnoreCase));
    real.FieldDrivers.Add(new FieldDriverSpec { Id = "PLC1", Name = "PLC", Protocol = "ModbusTcp", Endpoint = $"127.0.0.1:{srv.Port}", Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 10 });
    foreach (var io in real.IoPoints.Where(p => p.Direction is "DI" or "DO"))
    {
        io.DriverId = "PLC1";
        io.Address = io.Direction == "DI" ? $"DI:{io.Channel}" : $"COIL:{io.Channel}";
    }
    var emo = real.IoPoints.First(p => p.Id == "DI_EmoOk");
    var door = real.IoPoints.First(p => p.Id == "DI_SafetyDoorClosed");
    srv.DiscreteInputs[emo.Channel] = false; // 물리 EMO 눌림 상태
    srv.DiscreteInputs[door.Channel] = true;

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(real, bus);
    ctrl.RealIoStartupGrace = TimeSpan.Zero;
    WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(door.Channel); }, 3000);

    // 실장비 모드에서는 비상정지 감시 DI 강제 불가
    var emoForce = ctrl.Commissioning.SetForce(ctrl.Context, "DI_EmoOk", true, realPlantMode: ctrl.RealPlantMode);
    Assert(!emoForce.Accepted, "Real mode must refuse forcing EmergencyAbort DI_EmoOk.");
    var doorForce = ctrl.Commissioning.SetForce(ctrl.Context, "DI_SafetyDoorClosed", true, realPlantMode: ctrl.RealPlantMode);
    Assert(!doorForce.Accepted, "Real mode must refuse forcing EmergencyAbort DI_SafetyDoorClosed.");

    // 액추에이터 응답시간은 실측 전 SampleCount=0 / NoData 여야 함
    var timings = ctrl.Commissioning.GetActuatorResponseStats();
    Assert(timings.All(t => t.SampleCount == 0 && t.HealthGrade == "NoData"), "Real mode actuator timings must start at 0 samples (NoData).");

    // 실장비 실린더 텔레메트리는 실제 DI를 반영해야 함 (시뮬레이터가 아님)
    var cylSpec = real.Devices.First(d => d.Kind == "DoubleActingCylinder");
    var fwdDi = real.IoPoints.First(p => p.Id == cylSpec.Bindings["fwdDi"]);
    srv.DiscreteInputs[fwdDi.Channel] = true;
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.GetCylinderTelemetry().First(c => c.Id == cylSpec.Id).StrokeRatio == 1.0; }, 2000),
        "Real mode cylinder telemetry must reflect live field DI rather than stopped simulator.");

    // I/O Force가 하나라도 켜져 있으면 실장비 자동 시작(Start) 차단
    srv.DiscreteInputs[emo.Channel] = true;
    WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(emo.Channel); }, 2000);
    if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
    foreach (var ax in ctrl.Context.Axes.Values) ax.HomeImmediate(0.0);
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted && ctrl.PackMl.CurrentState == PackMlState.Resetting,
        "Reset must wait while a cylinder is still extended (forward sensor ON).");
    srv.DiscreteInputs[fwdDi.Channel] = false;
    foreach (var ch in RetractedCylinderSensors(real)) srv.DiscreteInputs[ch] = true;
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.PackMl.CurrentState == PackMlState.Idle; }, 3000), "Should reach Idle.");

    var nonSafetyDi = real.IoPoints.First(p => p.Direction == "DI" && p.Id != "DI_EmoOk" && p.Id != "DI_SafetyDoorClosed");
    Assert(ctrl.Commissioning.SetForce(ctrl.Context, nonSafetyDi.Id, true, realPlantMode: true).Accepted, "Non-safety DI force allowed while Idle.");
    var blockedStart = ctrl.SendPackMlCommand(PackMlCommand.Start);
    Assert(!blockedStart.Accepted && blockedStart.Message.Contains("강제"), $"Start must be blocked while I/O force active in real mode: {blockedStart.Message}");
    ctrl.Commissioning.ClearAllForces(ctrl.Context);
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "Start should succeed once all forces are cleared.");
    Console.WriteLine("[PASS] Test 68: Real mode blocks safety-DI forcing, blocks Start with active forces, and reads live field telemetry.");
    passed++;
}

// Test 69: P0 보안 — 세션 TTL 만료·로그아웃 폐기 및 AuditHistoryStore 작업자(Actor) 기록 검증
{
    var auth = new UserRoleAuthManager { SessionTtl = TimeSpan.FromMilliseconds(80) };
    Assert(auth.TryAuthenticate("Engineer", "1234", out var s1, out _) && s1 is not null, "Auth should issue token.");
    Assert(auth.ResolveRole(s1.Token, null, UserRole.Operator) == UserRole.Engineer, "Valid token must resolve to Engineer.");
    Assert(auth.RevokeToken(s1.Token), "RevokeToken must remove active session.");
    Assert(auth.ResolveRole(s1.Token, null, UserRole.Operator) == UserRole.Operator, "Revoked token must fall back to default role.");

    Assert(auth.TryAuthenticate("Admin", "9999", out var s2, out _) && s2 is not null, "Auth should issue short-TTL Admin token.");
    Thread.Sleep(120);
    Assert(auth.ResolveRole(s2.Token, null, UserRole.Operator) == UserRole.Operator, "Expired token must be evicted and rejected.");

    var auditDir = Path.Combine(Path.GetTempPath(), $"fb_audit_actor_{Guid.NewGuid():N}");
    try
    {
        var store = new AuditHistoryStore(auditDir);
        store.Append("ManualCommand", "Axis_X", "AxisMoveNamed -> OK", "Engineer@192.168.10.22");
        var csv = store.ExportCsv();
        Assert(csv.Contains("TimestampUtc,Actor,EventType,Subject,Detail", StringComparison.Ordinal)
               && csv.Contains("Engineer@192.168.10.22", StringComparison.Ordinal),
            "Audit CSV must include Actor column and caller identity.");
    }
    finally
    {
        if (Directory.Exists(auditDir)) Directory.Delete(auditDir, true);
    }
    Console.WriteLine("[PASS] Test 69: Session TTL expiration, logout revocation, and Actor audit trail verified.");
    passed++;
}

// Test 70: P0/P1 운영 무결성 — 운전 중 레시피 변경 차단, RT 지터/OEE 가짜 초기 시드 제거 확인
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(project, bus);
    Assert(ctrl.OeeTracker.GetSnapshot(ctrl.Context.Alarms.ActiveAlarms).TotalShiftUnits == 0,
        "OEE must start at 0 units by default (no fake warm shift baseline unless FB_SEED_DEMO_DATA=1).");
    var rt0 = ctrl.RtMonitor.GetSnapshot(10.0);
    Assert(rt0.LastJitterUs == 0.0 && rt0.MaxJitterUs == 0.0 && rt0.Histogram.All(h => h.Count == 0),
        "RT monitor must start with 0 synthetic jitter samples.");

    Assert(ctrl.CanSwitchRecipe(out _), "Recipe switch must be allowed while Stopped.");
    ctrl.SendPackMlCommand(PackMlCommand.Reset);
    Assert(ctrl.CanSwitchRecipe(out _), "Recipe switch must be allowed while Idle.");
    ctrl.SendPackMlCommand(PackMlCommand.Start);
    Assert(!ctrl.CanSwitchRecipe(out var why) && why.Contains("레시피"), "Recipe switch must be blocked during Execute.");
    ctrl.SendPackMlCommand(PackMlCommand.Stop);
    Assert(ctrl.PackMl.CurrentState == PackMlState.Stopped && ctrl.CanSwitchRecipe(out _), "Recipe switch allowed again after Stop.");
    Console.WriteLine("[PASS] Test 70: Recipe switch blocked while running; OEE and RT jitter start clean without synthetic seeds.");
    passed++;
}

// Test 71: P0 운영/통신 — Modbus 레지스터 청크 분할(>120워드) 및 Docker projects 볼륨 영속성 검증
{
    var offsets = Enumerable.Range(0, 260);
    var chunks = ModbusTcpIoClient.ContiguousRanges(offsets, maxSpan: 120).ToList();
    Assert(chunks.Count == 3 && chunks[0] == (0, 120) && chunks[1] == (120, 120) && chunks[2] == (240, 20),
        $"Expected 3 chunks (120,120,20), got: {string.Join(", ", chunks)}");

    var composeText = File.ReadAllText(Path.Combine(repoRoot, "docker-compose.yml"));
    var dockerText = File.ReadAllText(Path.Combine(repoRoot, "Dockerfile"));
    Assert(composeText.Contains("./projects:/opt/factorybuilder/projects", StringComparison.Ordinal)
           && dockerText.Contains("/opt/factorybuilder/projects", StringComparison.Ordinal),
        "Docker deployment must persist /opt/factorybuilder/projects across container recreation.");
    Console.WriteLine("[PASS] Test 71: Modbus register range chunking and Docker projects volume persistence verified.");
    passed++;
}

// Test 72: P2 L1 HAL — 256채널 DI/DO (4x64 뱅크) + 32채널 아날로그 AI/AO + 비상정지 전체 차단 검증
{
    using var bus = NativeRustProcessImageBus.CreatePreferred();
    Assert(bus.BackendName.Contains("Rust", StringComparison.OrdinalIgnoreCase), $"Expected Rust Native HAL, got {bus.BackendName}");
    bus.WriteDi(0, true);
    bus.WriteDi(64, true);
    bus.WriteDi(130, true);
    bus.WriteDi(255, true);
    Assert(bus.ReadDi(0) && bus.ReadDi(64) && bus.ReadDi(130) && bus.ReadDi(255) && !bus.ReadDi(129),
        "256-channel DI banks (0, 64, 130, 255) must read/write independently.");

    Assert(bus.WriteDo(70, true) && bus.WriteDo(200, true) && bus.ReadDo(70) && bus.ReadDo(200),
        "256-channel DO banks (70, 200) must read/write cleanly.");
    bus.WriteAi(0, -78.5);
    bus.WriteAi(31, 142.25);
    Assert(Math.Abs(bus.ReadAi(0) - (-78.5)) < 1e-6 && Math.Abs(bus.ReadAi(31) - 142.25) < 1e-6,
        "32-channel AI must preserve double precision values.");
    Assert(bus.WriteAo(5, 65.5) && Math.Abs(bus.ReadAo(5) - 65.5) < 1e-6, "AO write/read must work.");

    bus.TripEStop();
    Assert(!bus.ReadDo(70) && !bus.ReadDo(200) && Math.Abs(bus.ReadAo(5)) < 1e-9,
        "E-Stop must immediately zero ALL 256 DO banks and ALL 32 AO channels at L1 kernel level.");
    Assert(!bus.WriteDo(200, true) && !bus.WriteAo(5, 10.0),
        "E-Stop latch must block high-channel DO and non-zero AO writes.");
    bus.ClearEStop();
    Console.WriteLine("[PASS] Test 72: L1 Rust HAL 256 DI/DO banks, 32 AI/AO channels, and full E-Stop cutoff verified.");
    passed++;
}

// Test 73: P2 Modbus TCP 256채널 확장 + 아날로그 AI/AO 스케일링 + 아날로그 조건식 인터락 검증
{
    using var srv = new FakeModbusServer();
    var real = EquipmentProject.LoadFromFile(samplePath);
    real.Equipment.PlantMode = "Real";
    real.FieldDrivers.RemoveAll(d => d.Protocol.Contains("Modbus", StringComparison.OrdinalIgnoreCase));
    real.FieldDrivers.Add(new FieldDriverSpec { Id = "PLC1", Name = "PLC", Protocol = "ModbusTcp", Endpoint = $"127.0.0.1:{srv.Port}", Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 10 });
    real.IoPoints.Add(new IoPointSpec { Id = "DI_ExtSensor", Direction = "DI", Channel = 130, Description = "확장 입력 130", DriverId = "PLC1", Address = "DI:130" });
    real.IoPoints.Add(new IoPointSpec { Id = "DO_ExtValve", Direction = "DO", Channel = 140, Description = "확장 출력 140", DriverId = "PLC1", Address = "COIL:140" });
    real.IoPoints.Add(new IoPointSpec { Id = "AI_ChamberTemp", Direction = "AI", Channel = 0, Description = "챔버 온도(°C)", DriverId = "PLC1", Address = "IR:10", Scale = 10.0, Offset = 0.0 });
    real.IoPoints.Add(new IoPointSpec { Id = "AO_HeaterPower", Direction = "AO", Channel = 0, Description = "히터 출력(%)", DriverId = "PLC1", Address = "HR:20", Scale = 10.0, Offset = 0.0 });
    foreach (var io in real.IoPoints.Where(p => string.IsNullOrWhiteSpace(p.DriverId)))
    {
        io.DriverId = "PLC1";
        io.Address = io.Direction == "DI" ? $"DI:{io.Channel}" : $"COIL:{io.Channel}";
    }

    var errs = ProjectValidatorAndCodegen.Validate(real).Where(i => i.Severity == "Error").ToList();
    Assert(errs.Count == 0, $"256-ch + AI/AO Modbus project must validate: {string.Join(" | ", errs.Select(e => e.Message))}");

    srv.DiscreteInputs[real.IoPoints.First(p => p.Id == "DI_EmoOk").Channel] = true;
    srv.DiscreteInputs[real.IoPoints.First(p => p.Id == "DI_SafetyDoorClosed").Channel] = true;
    srv.DiscreteInputs[130] = true;
    srv.InputRegisters[10] = 625; // 62.5°C (scale 10.0)

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(real, bus);
    ctrl.RealIoStartupGrace = TimeSpan.Zero;
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(130) && Math.Abs(bus.ReadAi(0) - 62.5) < 0.01; }, 3000),
        $"High-channel DI 130 and scaled AI_ChamberTemp (62.5°C) must flow from Modbus TCP (got di130={bus.ReadDi(130)}, ai0={bus.ReadAi(0)}).");

    Assert(FactoryBuilder.Core.Safety.EquipmentExpressionEvaluator.EvaluateBoolean("AI_ChamberTemp < 85.0", ctrl.Context), "Analog interlock expression AI_ChamberTemp < 85.0 must evaluate true at 62.5.");
    Assert(!FactoryBuilder.Core.Safety.EquipmentExpressionEvaluator.EvaluateBoolean("AI_ChamberTemp > 85.0", ctrl.Context), "Analog interlock expression AI_ChamberTemp > 85.0 must evaluate false at 62.5.");

    if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
    Assert(bus.WriteDo(140, true) && ctrl.Context.WriteAnalogOutput("AO_HeaterPower", 45.5), "DO 140 and AO 0 writes must succeed.");
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return srv.Coils[140] && srv.HoldingRegisters[20] == 455; }, 3000),
        $"DO 140 coil and scaled AO_HeaterPower (455 raw) must reach Modbus TCP (coil140={srv.Coils[140]}, hr20={srv.HoldingRegisters[20]}).");
    Console.WriteLine("[PASS] Test 73: Modbus TCP 256-ch DI/DO, scaled AI/AO registers, and analog expression evaluation verified.");
    passed++;
}

// Test 74: P2 실장비 MELSEC MC 3E Binary TCP 드라이버 — 256채널 I/O, 아날로그 D레지스터, PLC 위치결정 축, 통신 끊김 E-Stop
{
    Assert(MelsecAddress.TryParse("X:0x10", out var mx) && mx.Kind == MelsecDeviceKind.X && mx.Offset == 16, "MELSEC hex address X:0x10 parse");
    Assert(MelsecAddress.TryParse("D:200", out var md) && md.IsWordDevice && md.Offset == 200, "MELSEC word address D:200 parse");

    var srv = new FakeMelsec3EServer();
    var proj = EquipmentProject.LoadFromFile(samplePath);
    proj.Equipment.PlantMode = "Real";
    proj.FieldDrivers.Clear();
    proj.FieldDrivers.Add(new FieldDriverSpec { Id = "MELSEC1", Name = "Mitsubishi Q06UDV", Protocol = "MelsecMc3E", Endpoint = $"127.0.0.1:{srv.Port}", Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 10 });

    proj.IoPoints.Add(new IoPointSpec { Id = "DI_MelsecExt", Direction = "DI", Channel = 135, Description = "MELSEC 확장 입력", DriverId = "MELSEC1", Address = "X:0x20" });
    proj.IoPoints.Add(new IoPointSpec { Id = "AI_MelsecVac", Direction = "AI", Channel = 1, Description = "MELSEC 진공압", DriverId = "MELSEC1", Address = "D:300", Scale = 10.0 });
    proj.IoPoints.Add(new IoPointSpec { Id = "AO_MelsecPress", Direction = "AO", Channel = 1, Description = "MELSEC 압력지령", DriverId = "MELSEC1", Address = "D:302", Scale = 10.0 });

    var emus = new List<FakeMelsec3EServer.AxisEmu>();
    var n = 0;
    foreach (var ax in proj.Axes)
    {
        int di0 = 70 + n * 2, do0 = 70 + n * 3, mBase = 200 + n * 10, dPos = 400 + n * 4, dVel = 500 + n * 4, dAct = 600 + n * 4;
        proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Home", Direction = "DO", Channel = do0, DriverId = "MELSEC1", Address = $"M:{mBase}" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Move", Direction = "DO", Channel = do0 + 1, DriverId = "MELSEC1", Address = $"M:{mBase + 1}" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DO_{ax.Id}_Stop", Direction = "DO", Channel = do0 + 2, DriverId = "MELSEC1", Address = $"M:{mBase + 2}" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DI_{ax.Id}_HomeDone", Direction = "DI", Channel = di0, DriverId = "MELSEC1", Address = $"M:{mBase + 3}" });
        proj.IoPoints.Add(new IoPointSpec { Id = $"DI_{ax.Id}_Busy", Direction = "DI", Channel = di0 + 1, DriverId = "MELSEC1", Address = $"M:{mBase + 4}" });
        ax.Motion = new AxisMotionSpec
        {
            DriverId = "MELSEC1", HomeStartDo = $"DO_{ax.Id}_Home", HomeDoneDi = $"DI_{ax.Id}_HomeDone",
            MoveStartDo = $"DO_{ax.Id}_Move", BusyDi = $"DI_{ax.Id}_Busy", StopDo = $"DO_{ax.Id}_Stop",
            TargetPosRegister = $"D:{dPos}", TargetVelRegister = $"D:{dVel}", ActualPosRegister = $"D:{dAct}",
            CountsPerUnit = 1000, HomeTimeoutMs = 5000
        };
        var emu = new FakeMelsec3EServer.AxisEmu { HomeStartM = mBase, MoveStartM = mBase + 1, StopM = mBase + 2, HomeDoneM = mBase + 3, BusyM = mBase + 4, TargetD = dPos, ActualD = dAct, DelayMs = 60 };
        emus.Add(emu);
        srv.EmulateAxis(emu);
        n++;
    }
    foreach (var io in proj.IoPoints.Where(p => string.IsNullOrWhiteSpace(p.DriverId)))
    {
        io.DriverId = "MELSEC1";
        io.Address = io.Direction == "DI" ? $"X:{io.Channel}" : $"Y:{io.Channel}";
    }

    // 샘플의 모의 비전 스텝은 실장비에서 오류로 알려야 하고, 그것 말고는 오류가 없어야 한다
    var melsecErrs = ProjectValidatorAndCodegen.Validate(proj).Where(i => i.Severity == "Error").ToList();
    Assert(melsecErrs.RemoveAll(i => i.Code == "VAL_REAL_SIM_VISION") == proj.Units.Sum(u => u.States.Count(st => st.Action.Target == "VisionAlignCorrection")),
        "Real mode must flag every simulated-vision step.");
    Assert(melsecErrs.Count == 0, $"MELSEC 3E real project must validate: {string.Join(" | ", melsecErrs.Select(e => e.Message))}");

    var emoCh = proj.IoPoints.First(p => p.Id == "DI_EmoOk").Channel;
    var doorCh = proj.IoPoints.First(p => p.Id == "DI_SafetyDoorClosed").Channel;
    foreach (var ch in RetractedCylinderSensors(proj)) srv.X[ch] = true;
    srv.X[emoCh] = true;
    srv.X[doorCh] = true;
    srv.X[0x20] = true;
    srv.D[300] = unchecked((ushort)(short)-812); // -81.2 kPa

    using var bus = NativeRustProcessImageBus.CreatePreferred();
    using var ctrl = new EquipmentController(proj, bus);
    ctrl.RealIoStartupGrace = TimeSpan.Zero;
    Assert(ctrl.RealIoProblems.Count == 0, $"MELSEC 3E real I/O must configure cleanly: {string.Join(" | ", ctrl.RealIoProblems)}");

    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return bus.ReadDi(emoCh) && bus.ReadDi(135) && Math.Abs(bus.ReadAi(1) - (-81.2)) < 0.01; }, 3000),
        "MELSEC 3E must read X:0..n, hex X:0x20 -> DI135, and signed D:300 -> AI1 (-81.2).");
    if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);

    // AO 쓰기 + 원점 복귀 + 위치결정 이동
    Assert(ctrl.Context.WriteAnalogOutput("AO_MelsecPress", 32.5), "MELSEC AO write must succeed.");
    Assert(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted && ctrl.PackMl.CurrentState == PackMlState.Resetting, "MELSEC Reset must start PLC homing.");
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.PackMl.CurrentState == PackMlState.Idle && srv.D[302] == 325; }, 5000),
        $"MELSEC homing must finish and AO D:302 must hold 325 (state={ctrl.PackMl.CurrentState}, D302={srv.D[302]}).");

    var axX = ctrl.Context.Axes["Axis_X"];
    var targetPos = proj.Axes.First(a => a.Id == "Axis_X").Positions.Last();
    Assert(axX.MoveNamed(targetPos.Id).Accepted, "MELSEC positioning move must be accepted.");
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return axX.IsInNamedPosition(targetPos.Id); }, 3000),
        $"MELSEC axis must reach {targetPos.Id} (actual={axX.ActualPos}, target={targetPos.Target}).");

    // 통신 끊김 시 #8100 비상정지 및 입력 OFF / AI 0.0
    srv.Dispose();
    Assert(WaitUntil(() => { ctrl.StepCycle(10.0); return ctrl.PackMl.CurrentState == PackMlState.Aborted; }, 4000),
        "MELSEC 3E comm loss must abort with E-Stop.");
    Assert(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmRealIoLost) && !bus.ReadDi(135) && Math.Abs(bus.ReadAi(1)) < 1e-6,
        "MELSEC 3E comm loss must raise #8100 and zero all DI/AI inputs.");
    Console.WriteLine("[PASS] Test 74: Real MELSEC MC 3E Binary TCP (256 DI/DO, D-reg AI/AO, PLC positioning axis, comm-loss E-Stop) verified.");
    passed++;
}

// Test 75: P1 비동기 영속화 (AsyncPersistence + AuditHistoryStore Channel) — 스캔 무블로킹 큐잉 및 Flush 정합성 검증
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"fb_async_persist_{Guid.NewGuid():N}");
    try
    {
        using var bus = NativeRustProcessImageBus.CreatePreferred();
        using var ctrl = new EquipmentController(project, bus, auditStorageDirectory: tempDir);
        ctrl.AsyncPersistence = true;
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        ctrl.SendPackMlCommand(PackMlCommand.Start);
        for (var i = 0; i < 4000 && ctrl.PackMl.CurrentState != PackMlState.Complete; i++)
        {
            ctrl.StepCycle(10.0);
        }
        Assert(ctrl.PackMl.CurrentState == PackMlState.Complete, "5-pc lot should complete under AsyncPersistence.");
        ctrl.FlushPersistence(5000);

        var spc = ctrl.Analytics.Historian.QueryRecentSpcSamples(project.Equipment.Id, 20);
        var lots = ctrl.Analytics.Historian.QueryRecentLots(project.Equipment.Id, 10);
        var auditFile = Path.Combine(tempDir, "equipment_audit.jsonl");
        Assert(spc.Count >= 5 && lots.Count >= 1 && File.Exists(auditFile) && File.ReadAllLines(auditFile).Length >= 1,
            $"AsyncPersistence must flush all BangDB SPC ({spc.Count}), Lot ({lots.Count}), and JSONL audit records.");
    }
    finally
    {
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
    }
    Console.WriteLine("[PASS] Test 75: Non-blocking AsyncPersistence (BangDB Channel + async JSONL AuditHistoryStore) verified.");
    passed++;
}

if (args.Contains("--core"))
{
    Console.WriteLine($"\n=== ALL {passed}/75 CORE TESTS PASSED ===");
    return 0;
}
var added = CompletenessTests.RunAll(repoRoot);
passed += added;
Console.WriteLine($"\nALL {passed}/{75 + added} FACTORYBUILDER v2.0 VERIFICATION TESTS PASSED SUCCESSFULLY.");
return 0;

/// <summary>실제 설비라면 서 있는 동안 켜져 있을 실린더 후진 센서의 DI 채널들.</summary>
static IEnumerable<int> RetractedCylinderSensors(EquipmentProject project) =>
    project.Devices.Where(d => d.Kind == "DoubleActingCylinder")
        .Select(d => project.IoPoints.First(p => p.Id == d.Bindings["bwdDi"]).Channel);

static bool WaitUntil(Func<bool> condition, int timeoutMs)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs)
    {
        if (condition()) return true;
        Thread.Sleep(10);
    }
    return condition();
}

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

static void Assert([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
{
    if (!condition)
    {
        Console.Error.WriteLine($"[ASSERT FAILED] {message}");
        Environment.Exit(1);
    }
}
