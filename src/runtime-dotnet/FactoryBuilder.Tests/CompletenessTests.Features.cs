using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Analytics;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Sequencer;

public static partial class CompletenessTests
{
    // ---- 시퀀스 ---------------------------------------------------------------------------

    private static void NewStepCommands()
    {
        using var ctrl = Start(Mini(
            St("Dwell", "Dwell", "", "Recipe.Wait * 2", ("On", "StepDwellCompleted")),
            St("On", "SetOutput", "DO_Lamp", "On", ("Abs", "DO_Lamp")),
            St("Abs", "MoveAxisAbs", "Axis_X", "Recipe.Pitch + 15 @ 200", ("Rel", "Axis_X.InTarget")),
            St("Rel", "MoveAxisRel", "Axis_X", "Recipe.Pitch", ("Suck", "Axis_X.InTarget")),
            St("Suck", "VacuumActuate", "Vac_1", "Suction", ("Off", "Vac_1.IsVacuumOk")),
            St("Off", "VacuumActuate", "Vac_1", "Off", ("LampOff", "!DI_Vac")),
            St("LampOff", "SetOutput", "DO_Lamp", "Off", ("Done", "!DO_Lamp")),
            Done("Dwell")));
        var ctx = ctrl.Context;

        var scans = 0;
        while (StepOf(ctrl) == "Dwell" && scans < 100) { ctrl.StepCycle(10); scans++; }
        Check(scans is >= 6 and <= 9, $"대기 60ms는 10ms 스캔 6~9번이어야 한다 (실제 {scans})");
        Check(RunUntil(ctrl, () => StepOf(ctrl) == "Abs"), "출력 켜기");
        Check(ctx.ReadIoBit("DO_Lamp"), "출력이 켜져 있어야 한다");
        var top = 0.0;
        Check(RunUntil(ctrl, () => { top = Math.Max(top, Math.Abs(ctx.Axes["Axis_X"].ActualVel)); return StepOf(ctrl) == "Rel"; }), "절대 이동");
        Check(Math.Abs(ctx.Axes["Axis_X"].ActualPos - 40) < 0.1, $"절대 이동 목표 40 (실제 {ctx.Axes["Axis_X"].ActualPos})");
        Check(top is > 50 and <= 201, $"지정 속도 200을 넘지 않아야 한다 (최고 {top:F0})");
        Check(RunUntil(ctrl, () => StepOf(ctrl) == "Suck") && Math.Abs(ctx.Axes["Axis_X"].ActualPos - 65) < 0.1, $"상대 이동 +25 → 65 (실제 {ctx.Axes["Axis_X"].ActualPos})");
        Check(RunUntil(ctrl, () => StepOf(ctrl) == "LampOff"), "흡착 후 끄기");
        Check(!ctx.ReadIoBit("DO_Suck") && !ctx.ReadIoBit("DO_Blow"), "진공 끄기는 파기 없이 둘 다 꺼야 한다");
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 1), "한 사이클 완료");
    }

    private static void AlarmStepAndRejectedStep()
    {
        using (var ctrl = Start(Mini(St("Ask", "RaiseAlarm", "100", "자재를 확인하세요", ("Next", "true")), St("Next", "None", "", "", ("Next", "false")))))
        {
            Check(RunUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Held), "알람 스텝은 일시정지시킨다");
            Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 100 && a.Message.Contains("자재를 확인하세요")), "설명이 알람에 보여야 한다");
            Check(ctrl.SendPackMlCommand(PackMlCommand.Unhold).Accepted && RunUntil(ctrl, () => StepOf(ctrl) == "Next"), $"재개하면 다음 스텝으로 가야 한다 (지금 {StepOf(ctrl)})");
            Check(ctrl.PackMl.CurrentState == PackMlState.Execute, "같은 알람으로 다시 멈추면 안 된다");
        }
        using (var ctrl = Start(Mini(St("Bad", "FlyToMoon", "", "", ("Bad", "false")))))
        {
            Check(RunUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Held), "모르는 명령은 성공으로 넘기지 않고 멈춘다");
            Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmStepRejected && a.Message.Contains("FlyToMoon")), "멈춘 이유가 알람 9002로 보여야 한다");
        }
    }

    private static void ResumeDoesNotDoubleCount()
    {
        using var ctrl = Start(Mini(St("A", "Dwell", "", "20", ("Done", "StepDwellCompleted")), Done("A", "StepElapsedMs >= 200")));
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 1), "첫 제품");
        Check(StepOf(ctrl) == "Done", "완료 스텝에 머무는 동안 일시정지한다");
        for (var i = 0; i < 3; i++)
        {
            Check(ctrl.SendPackMlCommand(PackMlCommand.Hold).Accepted, "Hold");
            for (var k = 0; k < 3; k++) ctrl.StepCycle(10);
            Check(ctrl.SendPackMlCommand(PackMlCommand.Unhold).Accepted, "Unhold");
            for (var k = 0; k < 3; k++) ctrl.StepCycle(10);
        }
        Check(ctrl.ProductionCount == 1, $"일시정지를 세 번 해도 수량은 1이어야 한다 (실제 {ctrl.ProductionCount})");
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 2), "다음 제품은 센다");
    }

    private static void CycleStop()
    {
        using var ctrl = Start(Mini(St("A", "Dwell", "", "50", ("Done", "StepDwellCompleted")), Done("A")));
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 2 && StepOf(ctrl) == "A"), "두 개 생산");
        Check(ctrl.RequestCycleStop(true).Accepted && ctrl.CycleStopRequested, "완료 후 정지 걸기");
        Check(RunUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Held), "일시정지해야 한다");
        Check(ctrl.ProductionCount == 3 && !ctrl.CycleStopRequested, $"만들던 제품까지만 끝낸다 (수량 {ctrl.ProductionCount})");
        Check(ctrl.SendPackMlCommand(PackMlCommand.Unhold).Accepted && RunUntil(ctrl, () => ctrl.ProductionCount == 4), "재개하면 이어서 생산한다");
        Check(ctrl.RequestCycleStop(true).Accepted && ctrl.RequestCycleStop(false).Accepted, "취소할 수 있다");
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 6) && ctrl.PackMl.CurrentState == PackMlState.Execute, "취소하면 계속 돈다");
        ctrl.SendPackMlCommand(PackMlCommand.Stop);
        Check(!ctrl.RequestCycleStop(true).Accepted, "운전 중이 아니면 걸 수 없다");
    }

    private static void SkipStep()
    {
        EquipmentProject P(int alarm)
        {
            var stuck = St("Stuck", "None", "", "", ("Left", "SIG_A"), ("Right", "SIG_B"));
            stuck.TimeoutMs = 50;
            stuck.TimeoutAlarmCode = alarm;
            return Mini(stuck, St("Left", "None", "", "", ("Left", "false")), St("Right", "None", "", "", ("Right", "false")));
        }
        using (var ctrl = Start(P(100)))
        {
            Check(!ctrl.SkipFaultedStep("U1").Accepted, "운전 중에는 건너뛸 수 없다");
            Check(RunUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Held), "시간 초과로 멈춘다");
            var detail = ctrl.Context.Alarms.ActiveAlarms.First(a => a.Code == 100).Message;
            Check(detail.Contains("SIG_A"), $"무엇을 기다렸는지 알람에 보여야 한다: {detail}");
            var skipped = ctrl.SkipFaultedStep("U1", "Right");
            Check(skipped.Accepted && StepOf(ctrl) == "Right", $"고른 다음 스텝으로 간다: {skipped.Message}");
            Check(ctrl.PackMl.CurrentState == PackMlState.Held, "건너뛴 뒤에도 재개를 눌러야 움직인다");
            Check(ctrl.SendPackMlCommand(PackMlCommand.Unhold).Accepted && RunUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Execute), "재개");
        }
        using (var ctrl = Start(P(200)))
        {
            Check(RunUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Held), "시간 초과로 멈춘다");
            var refused = ctrl.SkipFaultedStep("U1");
            Check(!refused.Accepted && StepOf(ctrl) == "Stuck", $"허용하지 않은 알람은 건너뛸 수 없다: {refused.Message}");
        }
    }

    private static void JudgePartCountsNg()
    {
        using var ctrl = Start(Mini(St("Judge", "JudgePart", "", "SIG_A", ("Done", "true")), Done("Judge", "StepElapsedMs >= 50")));
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 1), "불량 하나");
        ctrl.Context.WriteSignal("SIG_A", true);
        Check(RunUntil(ctrl, () => ctrl.ProductionCount == 3), "양품 둘");
        var run = ctrl.Production.CurrentRun;
        Check(run is { NgCount: 1, GoodCount: 2 }, $"불량 1, 양품 2여야 한다 (불량 {run?.NgCount}, 양품 {run?.GoodCount})");
    }

    private static void StartBlockedByProjectErrors()
    {
        using var ctrl = new EquipmentController(Mini(St("A", "Dwell", "", "20", ("A", "StepDwellCompleted"))), new ManagedProcessImageBus());
        ctrl.StepCycle(10);
        ctrl.StartBlockers = ["스텝 'X': 축이 없습니다."];
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        var refused = ctrl.SendPackMlCommand(PackMlCommand.Start);
        Check(!refused.Accepted && refused.Message.Contains("축이 없습니다"), $"이유를 알려야 한다: {refused.Message}");
        ctrl.StartBlockers = [];
        Check(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "고치면 시작된다");
    }

    private static void InterlockStopsManualMotion()
    {
        var p = Mini(St("A", "None", "", "", ("A", "false")));
        p.Interlocks.Add(new() { Id = "IL_X", Name = "X 이동 조건", TargetDeviceOrAxis = "Axis_X", BlockedOperation = "MoveAny", GuardExpression = "SIG_A", AlarmCode = 200 });
        using var ctrl = new EquipmentController(p, new ManagedProcessImageBus());
        ctrl.StepCycle(10);
        Check(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Reset");
        ctrl.Context.WriteSignal("SIG_A", true);
        var axis = ctrl.Context.Axes["Axis_X"];
        Check(axis.MoveAbsolute(280, 200).Accepted, "조건이 맞으면 움직인다");
        for (var i = 0; i < 20; i++) ctrl.StepCycle(10);
        Check(axis.IsBusy && axis.ActualPos > 5, "이동 중이어야 한다");
        ctrl.Context.WriteSignal("SIG_A", false);
        Check(RunUntil(ctrl, () => !axis.IsBusy, 50) && axis.ActualPos < 200, $"조건이 깨지면 중간에 서야 한다 (위치 {axis.ActualPos:F1})");
        Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 200), "이유를 알람으로 알린다");
        Check(!axis.MoveAbsolute(0, 200).Accepted, "조건이 돌아올 때까지 다시 움직이지 않는다");
    }

    private static void ManualCommands()
    {
        var p = Mini(St("A", "None", "", "", ("A", "false")));
        p.Interlocks.Add(new() { Id = "IL_L", Name = "램프 조건", TargetDeviceOrAxis = "DO_Lamp", BlockedOperation = "OutputOn", GuardExpression = "SIG_A", AlarmCode = 200 });
        using var ctrl = new EquipmentController(p, new ManagedProcessImageBus());
        ctrl.StepCycle(10);
        bool Ok(string kind, string target, string arg = "") => ctrl.ExecuteManualCommand(kind, target, arg).Accepted;
        var axis = ctrl.Context.Axes["Axis_X"];
        Check(Ok("AxisHome", "Axis_X") && axis.IsHomed, "원점");
        Check(Ok("AxisMoveRel", "Axis_X", "12.5 @ 200") && RunUntil(ctrl, () => !axis.IsBusy), "상대 이동");
        Check(Ok("AxisMoveRel", "Axis_X", "-2.5") && RunUntil(ctrl, () => !axis.IsBusy) && Math.Abs(axis.ActualPos - 10) < 0.05, $"12.5 - 2.5 = 10 (실제 {axis.ActualPos})");
        Check(!Ok("AxisMoveRel", "Axis_X", "99999") && !Ok("AxisMoveAbs", "Axis_X", "어디") && !Ok("AxisMoveAbs", "없는축", "1"), "범위 밖·숫자 아님·없는 축은 거부");
        Check(!Ok("DigitalOut", "DO_Lamp", "On"), "수동 출력에도 인터락이 걸린다");
        ctrl.Context.WriteSignal("SIG_A", true);
        Check(Ok("DigitalOut", "DO_Lamp", "On") && ctrl.Context.ReadIoBit("DO_Lamp") && Ok("DigitalOut", "DO_Lamp", "Off") && !ctrl.Context.ReadIoBit("DO_Lamp"), "출력 켜고 끄기");
        Check(Ok("Vacuum", "Vac_1", "Suction") && ctrl.Context.ReadIoBit("DO_Suck") && Ok("Vacuum", "Vac_1", "Off") && !ctrl.Context.ReadIoBit("DO_Suck") && !ctrl.Context.ReadIoBit("DO_Blow"), "진공");
        Check(!Ok("Vacuum", "Vac_1", "뭐") && !Ok("Cylinder", "Cyl_1", "") && !Ok("Nope", "Axis_X"), "모르는 값을 다른 동작으로 바꿔 실행하지 않는다");
        Check(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted && ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "운전 시작");
        ctrl.StepCycle(10);
        Check(!Ok("DigitalOut", "DO_Lamp", "On") && !Ok("AxisHome", "Axis_X") && Ok("AxisStop", "Axis_X"), "자동 운전 중에는 정지만 받는다");
    }

    private static void SignalTowerFollowsState()
    {
        var p = Mini(St("A", "None", "", "", ("A", "false")));
        foreach (var (id, ch) in new[] { ("DO_TowerLampRed", 20), ("DO_TowerLampYellow", 21), ("DO_TowerLampGreen", 22), ("DO_TowerLampBuzzer", 23) })
            p.IoPoints.Add(new() { Id = id, Direction = "DO", Channel = ch });
        using var ctrl = Start(p);
        ctrl.StepCycle(10);
        ctrl.StepCycle(10);
        bool Lamp(string x) => ctrl.Context.ReadIoBit($"DO_TowerLamp{x}");
        Check(ctrl.SignalTower is { Green: true, Red: false, Yellow: false, Buzzer: false } && Lamp("Green") && !Lamp("Red"), $"자동 운전 = 녹색 ({ctrl.SignalTower})");
        ctrl.Context.Alarms.Raise(200, "Test", "시험");
        ctrl.StepCycle(10);
        Check(ctrl.SignalTower is { Red: true, Buzzer: true } && Lamp("Red") && Lamp("Buzzer"), "알람 = 적색 + 부저");
        ctrl.SilenceBuzzer();
        ctrl.StepCycle(10);
        Check(ctrl.SignalTower is { Red: true, Buzzer: false } && !Lamp("Buzzer"), "부저를 꺼도 적색은 남는다");
        ctrl.Context.Alarms.Raise(100, "Test", "다른 알람");
        ctrl.StepCycle(10);
        Check(ctrl.SignalTower.Buzzer, "새 알람이 나면 다시 울린다");
    }

    // ---- 이력 ---------------------------------------------------------------------------

    private static void AlarmHistoryPersists() => WithTempDir(dir =>
    {
        var p = Mini(St("A", "None", "", "", ("A", "false")));
        using (var ctrl = new EquipmentController(p, new ManagedProcessImageBus(), dir))
        {
            ctrl.StepCycle(10);
            ctrl.Context.Alarms.Raise(100, "Test", "첫 번째");
            ctrl.Context.Alarms.AcknowledgeOne(100, "홍길동");
            ctrl.Context.Alarms.Raise(200, "Test", "해제하지 않고 종료");
        }
        using var again = new EquipmentController(p, new ManagedProcessImageBus(), dir);
        var all = again.AlarmHistory.Query();
        Check(all.Count == 2, $"재시작 후에도 두 건이 있어야 한다 ({all.Count})");
        var cleared = all.First(a => a.Code == 100);
        Check(cleared.ClearedAtUtc is not null && cleared.ClearedBy == "홍길동" && cleared.DurationMs >= 0, "해제한 사람과 시각");
        var open = all.First(a => a.Code == 200);
        Check(open.ClearedAtUtc is null && open.ClearedBy == AlarmHistoryStore.ClearedByRestart, "꺼지며 끝난 알람은 해제 시각을 지어내지 않는다");
        Check(again.AlarmHistory.Query(code: 200).Count == 1 && again.AlarmHistory.Query(text: "첫 번째").Count == 1, "코드·내용으로 찾기");
        Check(again.AlarmHistory.ExportCsv().Contains("홍길동"), "CSV");
        Check(again.AlarmHistory.GetStatistics().ByCode.Sum(r => r.Count) == 2, "통계 합계");
    });

    private static void ProductionHistoryPersists() => WithTempDir(dir =>
    {
        var p = Mini(St("A", "Dwell", "", "20", ("Done", "StepDwellCompleted")), Done("A"));
        p.Recipes[0].Parameters["TargetLotQuantity"] = 3;
        using (var ctrl = Start(p, dir))
        {
            Check(RunUntil(ctrl, () => ctrl.PackMl.CurrentState is PackMlState.Complete), $"목표 3개에서 끝나야 한다 (상태 {ctrl.PackMl.CurrentState}, 수량 {ctrl.ProductionCount})");
            Check(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted && ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted, "두 번째 운전");
            Check(RunUntil(ctrl, () => ctrl.ProductionCount == 1), "하나 만들고");
            ctrl.SendPackMlCommand(PackMlCommand.Stop);
        }
        using var again = new EquipmentController(p, new ManagedProcessImageBus(), dir);
        var runs = again.Production.QueryRuns();
        Check(runs.Count == 2, $"운전 두 건 ({runs.Count})");
        Check(runs.Any(r => r is { TotalCount: 3, EndReason: "Complete" }) && runs.Any(r => r is { TotalCount: 1, EndReason: "Stopped" }),
            $"완료 3개, 정지 1개: {string.Join(", ", runs.Select(r => $"{r.EndReason}={r.TotalCount}"))}");
        Check(again.Production.QueryHours().Sum(h => h.GoodCount) == 4, "시간대별 합계도 4개");
        Check(again.Production.ExportRunsCsv().Split('\n').Count(l => l.Contains("Mini_01")) == 2, "CSV 두 줄");
    });

    private static void HostRecipeGuard()
    {
        using var ctrl = Start(Mini(St("A", "None", "", "", ("A", "false"))));
        ctrl.StepCycle(10);
        Check(!ctrl.TrySelectRecipe("R2", out _) && ctrl.Context.Recipes.ActiveRecipe.Id == "R1", "운전 중 거부");
        ctrl.SendPackMlCommand(PackMlCommand.Hold);
        for (var i = 0; i < 3; i++) ctrl.StepCycle(10);
        Check(!ctrl.TrySelectRecipe("R2", out _), "일시정지 중에도 거부 (만들던 제품의 조건이 바뀐다)");
        ctrl.SendPackMlCommand(PackMlCommand.Stop);
        Check(!ctrl.TrySelectRecipe("없음", out var missing) && missing.Contains("없음"), "없는 레시피");
        Check(ctrl.TrySelectRecipe("R2", out _) && ctrl.Context.Recipes.ActiveRecipe.Id == "R2", "정지하면 바꿀 수 있다");
    }

    // ---- 실장비 ---------------------------------------------------------------------------

    private static void PlcAddresses()
    {
        static string S7Bit(string t) => PlcAddress.TryParseS7Bit(t, out var a) ? a.ToString() : "-";
        static string S7Word(string t) => PlcAddress.TryParseS7Word(t, out var a) ? a.ToString() : "-";
        static string XBit(string t) => PlcAddress.TryParseXgtBit(t, out var a) ? a.ToString() : "-";
        static string XWord(string t) => PlcAddress.TryParseXgtWord(t, out var a) ? a.ToString() : "-";
        Check(S7Bit("DB10.DBX4.3") == "DB10.4.3" && S7Bit("m10.7") == "M.10.7" && S7Bit("E0.1") == "I.0.1" && S7Bit("A2.0") == "Q.2.0", "S7 비트");
        Check(S7Bit("DB10.DBX4.8") == "-" && S7Bit("DB10.DBW4") == "-" && S7Bit("X:0") == "-" && S7Bit("") == "-", "S7 잘못된 비트");
        Check(S7Word("DB10.DBW4") == "DB10.4" && S7Word("IW64") == "I.64" && S7Word("MD4") == "-", "S7 워드");
        // 워드 10, 비트 A(10) = 바이트 21, 비트 2
        Check(XBit("M0010A") == "M.21.2" && XBit("M10.A") == "M.21.2" && XBit("%MX170") == "M.21.2" && XBit("D100.F") == "D.201.7", $"XGT 비트 {XBit("M0010A")} {XBit("%MX170")}");
        Check(XBit("D100") == "-" && XBit("M10.G") == "-", "XGT 잘못된 비트");
        Check(XWord("D100") == "D.200" && XWord("%DW100") == "D.200" && XWord("M0010") == "M.20", "XGT 워드");
        Check(PlcAddress.TryParseXgtDoubleWord("%DD50", out var dd) && dd.ToString() == "D.200", "XGT 더블워드");

        var p = Mini(St("A", "None", "", "", ("A", "true")));
        p.Equipment.PlantMode = "Real";
        MapToPlc(p, "LsXgtFenet", "127.0.0.1:2004", new FakeAxisSink());
        Check(!ProjectValidatorAndCodegen.Validate(p).Any(i => i.Severity == "Error"), $"올바른 XGT 배치: {string.Join(" | ", ProjectValidatorAndCodegen.Validate(p).Where(i => i.Severity == "Error").Select(i => i.Message))}");
        p.IoPoints.First(x => x.Id == "DI_Spare").Address = "M0200F"; // 출력 워드 M200과 겹침
        Check(ProjectValidatorAndCodegen.Validate(p).Any(i => i.Code == "VAL_REAL_IO_SHARED_WORD"), "입력을 출력 워드에 두면 막아야 한다");
        p.IoPoints.First(x => x.Id == "DI_Spare").Address = "M00000";
        p.IoPoints.First(x => x.Id == "DO_Lamp").Address = "DB1.DBX0.0";
        Check(ProjectValidatorAndCodegen.Validate(p).Any(i => i.Code == "VAL_REAL_IO_ADDRESS"), "다른 기종 주소");
    }

    /// <summary>축 신호를 추가하고 모든 점을 한 PLC에 배치한다. 가짜 PLC가 있으면 축 흉내도 등록한다.</summary>
    private static void MapToPlc(EquipmentProject p, string protocol, string endpoint, FakeAxisSink sink)
    {
        var s7 = protocol == "SiemensS7";
        p.Equipment.PlantMode = "Real";
        p.FieldDrivers = [new() { Id = "PLC", Name = "PLC", Protocol = protocol, Endpoint = endpoint, Enabled = true, UseLoopbackSimulation = false, PollIntervalMs = 5 }];
        // 입력과 출력 메모리: S7은 DB10/DB20, XGT는 M100워드/M200워드
        (string Area, int Byte, int Bit) At(string dir, int ch) => s7 ? (dir == "DI" ? "DB10" : "DB20", ch / 8, ch % 8) : ("M", (dir == "DI" ? 200 : 400) + ch / 8, ch % 8);
        var n = 0;
        foreach (var ax in p.Axes)
        {
            int ch = 40 + n * 2, reg = 100 + n * 12;
            foreach (var (id, dir, c) in new[] { ("Home", "DO", ch), ("Move", "DO", ch + 1), ("HomeDone", "DI", ch), ("Busy", "DI", ch + 1) })
                p.IoPoints.Add(new() { Id = $"{dir}_{ax.Id}_{id}", Direction = dir, Channel = c });
            string Reg(int offset) => s7 ? $"DB40.DBD{reg + offset}" : $"D{(reg + offset) / 2}";
            ax.Motion = new()
            {
                DriverId = "PLC", HomeStartDo = $"DO_{ax.Id}_Home", HomeDoneDi = $"DI_{ax.Id}_HomeDone", MoveStartDo = $"DO_{ax.Id}_Move", BusyDi = $"DI_{ax.Id}_Busy",
                TargetPosRegister = Reg(0), TargetVelRegister = Reg(4), ActualPosRegister = Reg(8), CountsPerUnit = 1000, HomeTimeoutMs = 3000
            };
            var area = s7 ? "DB40" : "D";
            sink.Axes[ax.Id] = new() { HomeStart = At("DO", ch), MoveStart = At("DO", ch + 1), HomeDone = At("DI", ch), Busy = At("DI", ch + 1), Target = (area, reg), Actual = (area, reg + 8) };
            sink.Plc?.EmulateAxis(sink.Axes[ax.Id]);
            n++;
        }
        foreach (var io in p.IoPoints)
        {
            io.DriverId = "PLC";
            if (io.Direction is "DI" or "DO")
            {
                var (area, b, bit) = At(io.Direction, io.Channel);
                io.Address = s7 ? $"{area}.DBX{b}.{bit}" : $"M{b / 2:D4}{b % 2 * 8 + bit:X}";
                sink.Bits[io.Id] = (area, b, bit);
            }
            else
            {
                var b = (io.Direction == "AI" ? 0 : 40) + io.Channel * 2;
                io.Address = s7 ? $"DB30.DBW{b}" : $"D{(1000 + b) / 2}";
                io.Scale = 10;
                sink.Words[io.Id] = s7 ? ("DB30", b) : ("D", 1000 + b);
            }
        }
    }

    private sealed class FakeAxisSink(FakeByteMemoryPlc? plc = null)
    {
        public FakeByteMemoryPlc? Plc { get; } = plc;
        public Dictionary<string, FakeByteMemoryPlc.AxisEmu> Axes { get; } = [];
        public Dictionary<string, (string Area, int Byte, int Bit)> Bits { get; } = [];
        public Dictionary<string, (string Area, int Byte)> Words { get; } = [];
        public void Set(string io, bool on) => Plc!.SetBit(Bits[io].Area, Bits[io].Byte, Bits[io].Bit, on);
        public bool Get(string io) => Plc!.Bit(Bits[io].Area, Bits[io].Byte, Bits[io].Bit);
    }

    private static EquipmentController StartReal(EquipmentProject p)
    {
        var ctrl = new EquipmentController(p, new ManagedProcessImageBus()) { RealIoStartupGrace = TimeSpan.Zero };
        Check(ctrl.RealIoProblems.Count == 0, $"실장비 설정 문제: {string.Join(" | ", ctrl.RealIoProblems)}");
        return ctrl;
    }

    private static bool ScanUntil(EquipmentController ctrl, Func<bool> condition, int timeoutMs = 3000) =>
        WaitUntil(() => { ctrl.StepCycle(10); return condition(); }, timeoutMs);

    private static EquipmentProject RealMini(params FsmStateSpec[] states)
    {
        var p = Mini(states.Length > 0 ? states : [St("A", "None", "", "", ("A", "false"))]);
        p.Interlocks.Add(new() { Id = "EMO", Name = "비상정지", TargetDeviceOrAxis = "*", BlockedOperation = "MoveAny", GuardExpression = "DI_Emo", AlarmCode = 200, EmergencyAbort = true });
        return p;
    }

    private static void RealPlantRoundTrip(string protocol)
    {
        using FakeByteMemoryPlc plc = protocol == "SiemensS7" ? new FakeS7Server() : new FakeXgtServer();
        var sink = new FakeAxisSink(plc);
        var p = RealMini();
        for (var ch = 100; ch < 164; ch++)
        {
            p.IoPoints.Add(new() { Id = $"DI_Ext{ch}", Direction = "DI", Channel = ch });
            p.IoPoints.Add(new() { Id = $"DO_Ext{ch}", Direction = "DO", Channel = ch });
        }
        MapToPlc(p, protocol, protocol == "SiemensS7" ? $"127.0.0.1:{plc.Port}/0/2" : $"127.0.0.1:{plc.Port}", sink);
        var errors = ProjectValidatorAndCodegen.Validate(p).Where(i => i.Severity == "Error").ToList();
        Check(errors.Count == 0, $"검증: {string.Join(" | ", errors.Select(e => e.Message))}");

        sink.Set("DI_Emo", true);
        sink.Set("DI_CylB", true);
        for (var ch = 100; ch < 164; ch += 3) sink.Set($"DI_Ext{ch}", true);
        plc.SetInt16(sink.Words["AI_Force"].Area, sink.Words["AI_Force"].Byte, -812);
        // 출력 바이트 안의, 우리가 쓰지 않는 비트 (S7은 비트 단위로 쓰므로 그대로 남아야 한다)
        if (protocol == "SiemensS7") plc.SetBit("DB20", 0, 7, true);

        using var ctrl = StartReal(p);
        var ctx = ctrl.Context;
        Check(ScanUntil(ctrl, () => ctx.ReadIoBit("DI_Emo") && Math.Abs(ctx.ReadIoAnalog("AI_Force") + 81.2) < 0.01), $"입력과 음수 아날로그 읽기 (AI={ctx.ReadIoAnalog("AI_Force")}, {string.Join(" ", ctrl.Drivers.GetDriverSnapshots().Select(d => d.LastActivity))})");
        if (plc is FakeS7Server s7) Check(s7.LastTsapSlot == 2, $"접속 주소의 슬롯을 써야 한다 ({s7.LastTsapSlot})");
        for (var ch = 100; ch < 164; ch++) Check(ctx.ReadIoBit($"DI_Ext{ch}") == ((ch - 100) % 3 == 0), $"DI_Ext{ch}가 다르다");

        if (ctrl.PackMl.CurrentState == PackMlState.Aborted) Check(ctrl.SendPackMlCommand(PackMlCommand.Clear).Accepted, "Clear");
        Check(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Reset");
        Check(ScanUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Idle), $"PLC 원점 후 Idle ({ctrl.PackMl.CurrentState}: {string.Join(", ", ctx.Alarms.ActiveAlarms.Select(a => a.Message))})");

        for (var ch = 100; ch < 164; ch += 2) ctx.WriteDigitalOutput($"DO_Ext{ch}", true);
        ctx.WriteAnalogOutput("AO_Press", -12.5);
        Check(ScanUntil(ctrl, () => sink.Get("DO_Ext162") && plc.Int16(sink.Words["AO_Press"].Area, sink.Words["AO_Press"].Byte) == -125), "출력과 AO 쓰기");
        for (var ch = 100; ch < 164; ch++) Check(sink.Get($"DO_Ext{ch}") == (ch % 2 == 0), $"DO_Ext{ch}가 다르다");
        if (protocol == "SiemensS7") Check(plc.Bit("DB20", 0, 7), "S7: 매핑하지 않은 이웃 비트를 지우면 안 된다");

        var axis = ctx.Axes["Axis_X"];
        Check(axis.MoveAbsolute(123.456, 250).Accepted, "이동");
        Check(ScanUntil(ctrl, () => !axis.IsBusy && Math.Abs(axis.ActualPos - 123.456) < 0.01), $"PLC가 목표까지 움직여야 한다 ({axis.ActualPos})");
        var emu = sink.Axes["Axis_X"];
        Check(plc.Int32(emu.Target.Area, emu.Target.Byte) == 123456 && plc.Int32(emu.Target.Area, emu.Target.Byte + 4) == 250000, "PLC의 DINT 태그로 그대로 읽혀야 한다");

        // 접속이 끊겼다 바로 붙으면 출력을 새로 쓴다
        var before = plc.Connections;
        sink.Plc!.SetBit(sink.Bits["DO_Ext100"].Area, sink.Bits["DO_Ext100"].Byte, sink.Bits["DO_Ext100"].Bit, false);
        plc.DropConnections();
        Check(ScanUntil(ctrl, () => plc.Connections > before && sink.Get("DO_Ext100")), "재접속하면 출력을 다시 써야 한다");

        plc.Dispose();
        Check(ScanUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Aborted, 5000), "통신이 끊기면 비상정지");
        Check(!ctx.ReadIoBit("DI_Emo"), "끊긴 입력은 OFF로 본다");
    }

    private static void RealResetSequence()
    {
        using var plc = new FakeS7Server();
        var sink = new FakeAxisSink(plc);
        var p = RealMini();
        p.Devices[0].RetractBeforeHoming = true;
        p.IoPoints.AddRange([
            new() { Id = "DI_Cyl2F", Direction = "DI", Channel = 11 }, new() { Id = "DI_Cyl2B", Direction = "DI", Channel = 12 },
            new() { Id = "DO_Cyl2F", Direction = "DO", Channel = 11 }, new() { Id = "DO_Cyl2B", Direction = "DO", Channel = 12 }]);
        p.Devices.Add(new() { Id = "Cyl_2", Name = "둘째", Bindings = new() { ["fwdDo"] = "DO_Cyl2F", ["bwdDo"] = "DO_Cyl2B", ["fwdDi"] = "DI_Cyl2F", ["bwdDi"] = "DI_Cyl2B" }, Timing = { TimeoutMs = 600 } });
        MapToPlc(p, "SiemensS7", $"127.0.0.1:{plc.Port}", sink);
        foreach (var a in sink.Axes.Values) a.DelayMs = 120;
        sink.Set("DI_Emo", true);
        sink.Set("DI_CylF", true); // 두 실린더 모두 나가 있다
        sink.Set("DI_Cyl2F", true);
        p.Devices[0].Timing.TimeoutMs = 600;

        using var ctrl = StartReal(p);
        Check(ScanUntil(ctrl, () => ctrl.Context.ReadIoBit("DI_Emo")), "입력");
        if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
        Check(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "Reset");
        Check(ScanUntil(ctrl, () => sink.Get("DO_CylB")), "먼저 후진할 실린더에 후진 출력");
        for (var i = 0; i < 15; i++) { ctrl.StepCycle(10); Thread.Sleep(5); }
        Check(!sink.Get("DO_Axis_Z_Home") && !sink.Get("DO_Axis_X_Home"), "후진 센서가 켜지기 전에는 축이 움직이면 안 된다");
        sink.Set("DI_CylF", false);
        sink.Set("DI_CylB", true);
        var together = false;
        Check(ScanUntil(ctrl, () => { together |= sink.Get("DO_Axis_X_Home") && !sink.Get("DI_Axis_Z_HomeDone"); return sink.Get("DI_Axis_X_HomeDone"); }), "축 원점");
        Check(!together, "Z(순서 1)가 끝나기 전에 X(순서 2)가 움직이면 안 된다");
        Check(ScanUntil(ctrl, () => sink.Get("DO_Cyl2B")), "축 원점 뒤 나머지 실린더 후진");
        Check(ctrl.PackMl.CurrentState == PackMlState.Resetting, "센서 확인 전에는 끝나지 않는다");
        Check(ScanUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Stopped), "센서가 안 오면 정지로 돌아간다");
        Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmRetractFailed && a.Message.Contains("Cyl_2")), "어느 실린더인지 알람 8203에 보여야 한다");
        sink.Set("DI_Cyl2F", false);
        sink.Set("DI_Cyl2B", true);
        ScanUntil(ctrl, () => ctrl.Context.ReadIoBit("DI_Cyl2B"));
        Check(ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted && ScanUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Idle), "고치고 다시 하면 끝난다");
    }

    private static void PlcHeartbeat()
    {
        using var plc = new FakeXgtServer();
        var sink = new FakeAxisSink(plc);
        var p = RealMini();
        p.Equipment.HeartbeatDo = "DO_Lamp";
        p.Equipment.PlcHeartbeatDi = "DI_Spare";
        p.Equipment.PlcHeartbeatTimeoutMs = 500;
        MapToPlc(p, "LsXgtFenet", $"127.0.0.1:{plc.Port}", sink);
        sink.Set("DI_Emo", true);
        sink.Set("DI_CylB", true);
        using var ctrl = StartReal(p);
        var beating = true;
        long last = 0;
        void Beat()
        {
            if (!beating || Environment.TickCount64 - last < 100) return;
            last = Environment.TickCount64;
            sink.Set("DI_Spare", !sink.Get("DI_Spare"));
        }
        bool Scan(Func<bool> done, int ms = 3000) => WaitUntil(() => { Beat(); ctrl.StepCycle(10); return done(); }, ms);

        Scan(() => ctrl.Context.ReadIoBit("DI_Emo"));
        if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        Check(Scan(() => ctrl.PackMl.CurrentState == PackMlState.Idle), $"생존 신호가 뛰는 동안은 정상 ({ctrl.PackMl.CurrentState})");
        Check(!Scan(() => ctrl.PackMl.CurrentState == PackMlState.Aborted, 700), "뛰는 동안에는 멈추면 안 된다");
        beating = false;
        Check(Scan(() => ctrl.PackMl.CurrentState == PackMlState.Aborted, 2000), "PLC가 멈추면 비상정지");
        Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmPlcHeartbeatLost), "알람 8101");
        Check(ctrl.Context.Bus.IsEStopLatched, "출력 차단");
        var seen = new HashSet<bool>();
        Check(Scan(() => { seen.Add(sink.Get("DO_Lamp")); return seen.Count == 2; }, 1500), "PC 생존 신호는 비상정지 중에도 계속 바뀌어야 한다");
    }

    private static void ShutdownOutputs()
    {
        foreach (var hold in new[] { false, true })
        {
            using var plc = new FakeS7Server();
            var sink = new FakeAxisSink(plc);
            var p = RealMini();
            p.Equipment.OutputsOnShutdown = hold ? "Hold" : "Off";
            MapToPlc(p, "SiemensS7", $"127.0.0.1:{plc.Port}", sink);
            sink.Set("DI_Emo", true);
            sink.Set("DI_CylB", true);
            var ctrl = StartReal(p);
            ScanUntil(ctrl, () => ctrl.Context.ReadIoBit("DI_Emo"));
            if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
            ctrl.Context.WriteDigitalOutput("DO_Lamp", true);
            Check(ScanUntil(ctrl, () => sink.Get("DO_Lamp")), "출력 켜기");
            ctrl.PrepareForShutdown();
            Check(sink.Get("DO_Lamp") == hold, hold ? "Hold면 출력이 남아야 한다" : "종료 전에 출력이 꺼져 PLC에 전달돼야 한다");
            ctrl.Dispose();
        }
    }

    private static void RealModeDoesNotFabricate() => WithTempDir(dir =>
    {
        using var plc = new FakeS7Server();
        var sink = new FakeAxisSink(plc);
        var p = RealMini(St("A", "Dwell", "", "20", ("Done", "StepDwellCompleted")), Done("A"));
        MapToPlc(p, "SiemensS7", $"127.0.0.1:{plc.Port}", sink);
        sink.Set("DI_Emo", true);
        sink.Set("DI_CylB", true);
        using var ctrl = new EquipmentController(p, new ManagedProcessImageBus(), dir) { RealIoStartupGrace = TimeSpan.Zero };
        ScanUntil(ctrl, () => ctrl.Context.ReadIoBit("DI_Emo"));
        if (ctrl.PackMl.CurrentState == PackMlState.Aborted) ctrl.SendPackMlCommand(PackMlCommand.Clear);
        ctrl.SendPackMlCommand(PackMlCommand.Reset);
        Check(ScanUntil(ctrl, () => ctrl.PackMl.CurrentState == PackMlState.Idle), "Idle");
        Check(ctrl.SendPackMlCommand(PackMlCommand.Start).Accepted && ScanUntil(ctrl, () => ctrl.ProductionCount >= 3), "세 개 생산");
        ctrl.FlushPersistence();

        var samples = ctrl.Analytics.Historian.QueryRecentSpcSamples("Mini_01", 10);
        Check(samples.Count >= 3 && samples.All(s => s.CycleTactMs > 0), "실제로 잰 택트는 남는다");
        Check(samples.All(s => !MeasuredValue.IsMeasured(s.PeakVacuumKpa) && !MeasuredValue.IsMeasured(s.ServoTorquePct) && !MeasuredValue.IsMeasured(s.VibrationRmsG) && !MeasuredValue.IsMeasured(s.VisionDxMm)),
            "재지 않은 진공·토크·진동·비전 값을 지어내면 안 된다");
        Check(!ctrl.Analytics.Historian.ExportSpcSamplesCsv("Mini_01").Contains("999999"), "CSV에서는 빈칸이어야 한다");
        Check(!ctrl.Analytics.GetHealthSnapshot().HasData, "센서가 없으면 건강도를 100%로 보여 주지 않는다");
        Check(ctrl.GetVacuumTelemetry().All(v => !v.PressureMeasured), "압력 센서가 없으면 압력 값이 없다");
    });
}
