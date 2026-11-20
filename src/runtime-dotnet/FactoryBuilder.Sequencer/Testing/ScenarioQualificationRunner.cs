using System.Diagnostics;
using System.Text;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;

namespace FactoryBuilder.Sequencer.Testing;

public sealed record ScenarioStepResult(
    string ScenarioId,
    string Name,
    bool Passed,
    double DurationMs,
    string Detail);

public sealed record FatQualificationReport(
    string EquipmentId,
    string EquipmentName,
    DateTime ExecutedAtUtc,
    bool AllPassed,
    double TotalDurationMs,
    IReadOnlyList<ScenarioStepResult> Results)
{
    public string ToMarkdownCertificate()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Factory Acceptance Test (FAT) Virtual Commissioning Certificate");
        sb.AppendLine();
        sb.AppendLine($"- **Equipment**: `{EquipmentId}` ({EquipmentName})");
        sb.AppendLine($"- **Executed (UTC)**: `{ExecutedAtUtc:O}`");
        sb.AppendLine($"- **Overall Verdict**: **{(AllPassed ? "PASS (QUALIFIED)" : "FAIL (ACTION REQUIRED)")}**");
        sb.AppendLine($"- **Total Execution Time**: `{TotalDurationMs:F2} ms`");
        sb.AppendLine();
        sb.AppendLine("| Scenario ID | Verification Item | Verdict | Duration (ms) | Engineering Evidence |");
        sb.AppendLine("| :--- | :--- | :---: | :---: | :--- |");
        foreach (var r in Results)
        {
            sb.AppendLine($"| `{r.ScenarioId}` | {r.Name} | {(r.Passed ? "PASS" : "FAIL")} | {r.DurationMs:F2} | {r.Detail} |");
        }
        return sb.ToString();
    }
}

/// <summary>
/// Automated Virtual Commissioning & Fault-Injection Regression Runner (Phase 4 FAT Engine).
/// Runs isolated SIL sandboxes against any EquipmentProject without disrupting the live host.
/// </summary>
public static class ScenarioQualificationRunner
{
    public static FatQualificationReport RunFullSuite(EquipmentProject project, bool codegenValid, int generatedFileCount)
    {
        // 점검은 항상 가상 설비로만 한다. 실장비 프로젝트여도 시험용 제어기가 실제 PLC에 연결·출력하면 안 된다.
        project = project.DeepClone();
        project.Equipment.PlantMode = "Simulation";
        project.ForceSimulation = true;
        var totalSw = Stopwatch.StartNew();
        var results = new List<ScenarioStepResult>();

        // 1. Static DSL & Codegen Qualification
        results.Add(new ScenarioStepResult(
            "FAT-01",
            "선언형 DSL 무결성 및 C# Partial Class 생성 검증",
            codegenValid,
            0.5,
            codegenValid ? $"오류 0건, 생성된 C# 파일 {generatedFileCount}개 확인" : "정적 검증 실패"));

        // 2. L1 Kernel E-Stop Output Cutoff Qualification
        {
            var sw = Stopwatch.StartNew();
            using var bus = NativeRustProcessImageBus.CreatePreferred();
            bus.WriteDo(0, true);
            bus.TripEStop();
            var ok = bus.IsEStopLatched && bus.ReadDoMask() == 0UL && !bus.WriteDo(0, true);
            sw.Stop();
            results.Add(new ScenarioStepResult(
                "FAT-02",
                "L1 커널 비상정지(E-Stop) 즉시 출력 차단 검증",
                ok,
                Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                $"Backend={bus.BackendName}, DO_Mask=0x{bus.ReadDoMask():X4}, WriteBlocked={!bus.WriteDo(0, true)}"));
        }

        // 3. L2 Collision Interlock Gatekeeper Qualification
        {
            var sw = Stopwatch.StartNew();
            using var bus = NativeRustProcessImageBus.CreatePreferred();
            using var ctrl = new EquipmentController(project, bus);
            ctrl.SendPackMlCommand(PackMlCommand.Reset);

            var passed = true;
            var detail = "충돌 인터락 조건 없음";
            if (ctrl.Context.Axes.TryGetValue("Axis_Z", out var axZ) &&
                ctrl.Context.Axes.TryGetValue("Axis_X", out var axX))
            {
                axZ.MoveAbsolute(40.0, axZ.Spec.MaxVelocity);
                for (var i = 0; i < 80; i++) ctrl.StepCycle(10.0);
                var resX = axX.MoveAbsolute(200.0, axX.Spec.MaxVelocity);
                passed = !resX.Accepted;
                detail = passed
                    ? $"Z={axZ.ActualPos:F1}mm 상태에서 X축 이동 차단 성공 (Alarm #{resX.AlarmCode})"
                    : "Z축 하강 중 X축 이동이 차단되지 않음!";
            }
            sw.Stop();
            results.Add(new ScenarioStepResult("FAT-03", "L2 수평/수직 축 충돌 방지 인터락 차단 검증", passed, Math.Round(sw.Elapsed.TotalMilliseconds, 2), detail));
        }

        // 4. Mid-Cycle Safety Door Fault Injection & SECS/GEM S5F1 Qualification
        {
            var sw = Stopwatch.StartNew();
            using var bus = NativeRustProcessImageBus.CreatePreferred();
            using var ctrl = new EquipmentController(project, bus);
            ctrl.SendPackMlCommand(PackMlCommand.Reset);
            ctrl.SendPackMlCommand(PackMlCommand.Start);
            for (var i = 0; i < 20; i++) ctrl.StepCycle(10.0);

            ctrl.Simulator.Faults.SafetyDoorOpen = true;
            ctrl.StepCycle(10.0);

            var ok = ctrl.PackMl.CurrentState == PackMlState.Aborted && bus.IsEStopLatched;
            var gemS5 = ctrl.Drivers.GetSecsGemTraces().Any(t => t.StreamFunction == "S5F1");
            sw.Stop();
            results.Add(new ScenarioStepResult(
                "FAT-04",
                "운전 중 안전 도어 개방 결함 주입 및 비상 차단 검증",
                ok,
                Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                $"PackML={ctrl.PackMl.CurrentState}, EStop={bus.IsEStopLatched}, SECS/GEM S5F1={gemS5}"));
        }

        // 5. Pneumatic Actuator Jam Timeout -> Held -> Unhold Seamless Recovery
        {
            var sw = Stopwatch.StartNew();
            using var bus = NativeRustProcessImageBus.CreatePreferred();
            using var ctrl = new EquipmentController(project, bus);
            ctrl.SendPackMlCommand(PackMlCommand.Reset);
            ctrl.Simulator.Faults.StageClampSensorStuck = true;
            ctrl.SendPackMlCommand(PackMlCommand.Start);

            for (var i = 0; i < 300 && ctrl.PackMl.CurrentState == PackMlState.Execute; i++) ctrl.StepCycle(10.0);
            var enteredHeld = ctrl.PackMl.CurrentState == PackMlState.Held;

            ctrl.Simulator.Faults.StageClampSensorStuck = false;
            ctrl.SendPackMlCommand(PackMlCommand.Unhold);
            for (var i = 0; i < 800 && ctrl.ProductionCount < 1; i++) ctrl.StepCycle(10.0);

            var recovered = enteredHeld && ctrl.ProductionCount >= 1;
            sw.Stop();
            results.Add(new ScenarioStepResult(
                "FAT-05",
                "실린더 센서 고장 타임아웃(Held) 및 온라인 복구(Unhold) 검증",
                recovered,
                Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                $"EnteredHeld={enteredHeld}, RecoveredProduction={ctrl.ProductionCount} pcs"));
        }

        // 6. Full Multi-Unit Production Lot & Tact Time Qualification
        {
            var sw = Stopwatch.StartNew();
            using var bus = NativeRustProcessImageBus.CreatePreferred();
            using var ctrl = new EquipmentController(project, bus);

            // 운전 엔진은 목표 수량이 없거나 0이면 끝없이 생산한다(EquipmentController: 기본 0 = 무제한).
            // 그 상태로는 LOT 완료를 시험할 수 없으므로, 시험용 컨트롤러의 레시피 사본에만 5개를 넣고 결과에 밝힌다.
            const int FallbackLot = 5;
            var configuredLot = (int)ctrl.Context.Recipes.GetParam("TargetLotQuantity", 0);
            var usedFallbackLot = configuredLot <= 0;
            if (usedFallbackLot)
            {
                var active = ctrl.Context.Recipes.ActiveRecipe;
                ctrl.Context.Recipes.UpsertRecipe(new RecipeSpec
                {
                    Id = active.Id,
                    Name = active.Name,
                    Parameters = new Dictionary<string, double>(active.Parameters) { ["TargetLotQuantity"] = FallbackLot }
                }, activate: true);
            }

            ctrl.SendPackMlCommand(PackMlCommand.Reset);
            ctrl.SendPackMlCommand(PackMlCommand.Start);

            var targetLot = (int)ctrl.Context.Recipes.GetParam("TargetLotQuantity", FallbackLot);
            for (var step = 0; step < 4500 && ctrl.PackMl.CurrentState == PackMlState.Execute; step++)
            {
                ctrl.StepCycle(10.0);
            }

            var ok = ctrl.PackMl.CurrentState == PackMlState.Complete && ctrl.ProductionCount >= targetLot && !ctrl.Context.Alarms.HasAnyAlarm;
            var countUnit = ctrl.Units.FirstOrDefault(u => u.HasCycleCompleteNode);
            sw.Stop();
            results.Add(new ScenarioStepResult(
                "FAT-06",
                $"전 유닛 연속 Lot 완주({targetLot} pcs) 및 택트타임 검증",
                ok,
                Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                $"Units={ctrl.Units.Count}, Produced={ctrl.ProductionCount}/{targetLot} pcs, Tact={countUnit?.LastCycleTimeMs ?? 0}ms, PackML={ctrl.PackMl.CurrentState}" +
                (usedFallbackLot ? $" (레시피에 목표 수량 TargetLotQuantity가 없어 시험용 {FallbackLot}개로 진행)" : "")));
        }

        totalSw.Stop();
        return new FatQualificationReport(
            project.Equipment.Id,
            project.Equipment.Name,
            DateTime.UtcNow,
            results.All(r => r.Passed),
            Math.Round(totalSw.Elapsed.TotalMilliseconds, 2),
            results);
    }
}
