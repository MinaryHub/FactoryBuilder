using System.Text.Json;
using System.Diagnostics;
using FactoryBuilder.Codegen;
using FactoryBuilder.Core.Analytics;
using FactoryBuilder.Core.Diagnostics;
using FactoryBuilder.Core.Hal;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Core.PackMl;
using FactoryBuilder.Core.Safety;
using FactoryBuilder.Sequencer;

/// <summary>
/// 테스트 76번부터: 데이터 손실·교착·재시작·조건식·새 스텝 명령·이력·S7/XGT 드라이버를 검증한다.
/// 이 묶음만 돌리려면: dotnet run --project FactoryBuilder.Tests -- --new
/// </summary>
public static partial class CompletenessTests
{
    private static int _next = 76;
    private static int _passed;
    private static int _failed;

    public static int RunAll(string repoRoot)
    {
        var sample = Path.Combine(repoRoot, "templates", "semi-pick-and-place", "project.json");

        Run("알람 이벤트가 스캔과 다른 스레드에서 발생해도 교착되지 않는다", () => AlarmRaiseDoesNotDeadlock(sample));
        Run("조건식: 괄호·우선순위·부정·산술, 오류와 모르는 이름은 거짓", Expressions);
        Run("래더: 괄호가 있는 식도 접점으로 풀리고 코일은 실제 인터락과 같다", LadderMatchesInterlock);
        Run("검증기: 중복 이름·빠진 연결·문법 오류를 저장 전에 잡는다", ValidatorBlocksBrokenProjects);
        Run("프로젝트 저장: 임시 파일로 쓴 뒤 바꿔치기하고 직전 내용은 .bak에 남긴다", AtomicSaveKeepsBackup);
        Run("저장 후 다시 읽어도 쓰던 레시피와 활성 알람이 유지되고, 재시작해도 레시피가 유지된다", () => ReloadKeepsRecipeAndAlarms(sample));
        Run("스캔 중 예외: 알람 9001과 비상정지로 세우고 스캔은 계속 돈다", ScanFaultStopsMachineButKeepsScanning);
        Run("새 스텝 명령: 대기·출력·절대/상대 이동·속도·진공 끄기", NewStepCommands);
        Run("알람 스텝은 멈췄다가 재개하면 다음으로 가고, 모르는 명령은 알람 9002로 알린다", AlarmStepAndRejectedStep);
        Run("일시정지 후 재개해도 수량을 두 번 세지 않는다", ResumeDoesNotDoubleCount);
        Run("완료 후 정지: 지금 만드는 제품이 끝나면 일시정지하고 재개로 이어진다", CycleStop);
        Run("스텝 건너뛰기: 허용한 알람에서만 되고 다음 스텝으로 간다", SkipStep);
        Run("양품 판정 스텝: 불량이 생산 실적에 불량으로 남는다", JudgePartCountsNg);
        Run("오류가 있는 프로젝트는 이유를 알려 주며 시작을 거부한다", StartBlockedByProjectErrors);
        Run("이동 중 인터락이 깨지면 자동 운전이 아니어도 축이 선다", InterlockStopsManualMotion);
        Run("수동 조작: 상대 이동·원점·출력·진공, 자동 운전 중에는 정지만 받는다", ManualCommands);
        Run("신호탑: 상태별 색과 부저, 부저 끄기", SignalTowerFollowsState);
        Run("알람 이력: 재시작 후에도 남고, 해제 시각을 모르면 지어내지 않는다", AlarmHistoryPersists);
        Run("생산 실적: 운전별·시간대별로 남고 CSV로 나온다", ProductionHistoryPersists);
        Run("상위 시스템의 레시피 변경도 운전 중에는 거부한다", HostRecipeGuard);
        Run("PLC 주소: S7·XGT 표기를 읽고 잘못된 주소와 겹친 워드를 거부한다", PlcAddresses);
        Run("Siemens S7 실통신: 전체 I/O·아날로그·축, 이웃 비트 보존, 재접속, 통신 끊김 비상정지", () => RealPlantRoundTrip("SiemensS7"));
        Run("LS XGT 실통신: 전체 I/O·아날로그·축, 재접속, 통신 끊김 비상정지", () => RealPlantRoundTrip("LsXgtFenet"));
        Run("실장비 원점 순서: 먼저 후진 → 축 순서대로 → 나머지 후진, 센서가 안 오면 알람 8203", RealResetSequence);
        Run("PLC 생존 신호가 멈추면 비상정지, PC 생존 신호는 비상정지 중에도 뛴다", PlcHeartbeat);
        Run("프로그램 종료 때 실장비 출력을 끄고, Hold 설정이면 유지한다", ShutdownOutputs);
        Run("실장비에서는 재지 않은 값을 지어내지 않는다", RealModeDoesNotFabricate);
        Run("프로젝트 스키마와 Studio 목록이 모델·검증기와 맞는다", SchemaMatchesModel);
        Run("버전 비교: 프로젝트의 어느 항목을 바꿔도 빠뜨리지 않는다", () => DiffSeesEveryField(sample));
        Run("버전 비교: 추가·삭제·이름 바꿈·순서·그림 배치를 구분하고, 이름이 겹쳐도 죽지 않는다", () => DiffTellsKindsApart(sample));
        Run("버전 이력: 번호·메모·이름이 남고, 같은 내용은 새로 만들지 않고, 재시작해도 그대로다", () => VersionsPersist(sample));
        Run("버전 이력: 목록이 깨져도 되살리고, 이름 없는 오래된 버전만 정리한다", () => VersionsRecoverAndPrune(sample));
        Run("버전 이력: 예전 스냅샷을 가져온다", () => VersionsImportSnapshots(sample));
        Run("스텝 스크립트는 운전 전에 컴파일한다 (스캔 중에 컴파일하면 비상정지 검사까지 멈춘다)", () => ScriptsPreparedBeforeScan(sample));
        if (_failed > 0) throw new InvalidOperationException($"새 테스트 {_failed}개 실패");
        return _passed;
    }

    private static void Run(string name, Action body)
    {
        var n = _next++;
        var sw = Stopwatch.StartNew();
        try
        {
            body();
        }
        catch (Exception ex)
        {
            // 하나가 실패해도 나머지를 돌려 한 번에 다 보이게 한다. 실패가 있으면 RunAll이 마지막에 예외로 끝낸다.
            Console.WriteLine($"[FAIL] Test {n}: {name}\n       {(ex is InvalidOperationException && ex.Message.StartsWith("ASSERTION", StringComparison.Ordinal) ? ex.Message : ex.ToString())}");
            _failed++;
            return;
        }
        Console.WriteLine($"[PASS] Test {n}: {name} ({sw.ElapsedMilliseconds}ms)");
        _passed++;
    }

    private static void Check([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"ASSERTION FAILED: {message}");
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(2);
        }
        return condition();
    }

    // ---- 작은 시험용 설비 ----------------------------------------------------------------

    private static FsmStateSpec St(string id, string command, string target, string argument, params (string To, string When)[] next) => new()
    {
        Id = id, Name = id, TimeoutMs = 3000,
        Action = new StateActionSpec { Command = command, Target = target, Argument = argument },
        Transitions = next.Select(t => new FsmTransitionSpec { ToStateId = t.To, Condition = t.When }).ToList()
    };

    private static EquipmentProject Mini(params FsmStateSpec[] states)
    {
        IoPointSpec Io(string id, string dir, int ch) => new() { Id = id, Direction = dir, Channel = ch, Description = id };
        return new EquipmentProject
        {
            Equipment = { Id = "Mini_01", Name = "시험 설비" },
            HandshakeSignals = [new() { Id = "SIG_A" }, new() { Id = "SIG_B" }],
            IoPoints =
            [
                Io("DI_Emo", "DI", 0), Io("DI_CylF", "DI", 1), Io("DI_CylB", "DI", 2), Io("DI_Vac", "DI", 3), Io("DI_Spare", "DI", 4),
                Io("DO_CylF", "DO", 0), Io("DO_CylB", "DO", 1), Io("DO_Suck", "DO", 2), Io("DO_Blow", "DO", 3), Io("DO_Lamp", "DO", 4),
                Io("AI_Force", "AI", 0), Io("AO_Press", "AO", 0)
            ],
            Axes =
            [
                new() { Id = "Axis_X", AxisIndex = 0, Name = "X", SoftLimitNeg = -10, SoftLimitPos = 300, MaxVelocity = 500, MaxAccel = 5000, HomeOrder = 2,
                    Positions = [new() { Id = "Home", Target = 0, Velocity = 500 }, new() { Id = "Work", Target = 100, Velocity = 500 }] },
                new() { Id = "Axis_Z", AxisIndex = 1, Name = "Z", SoftLimitNeg = -10, SoftLimitPos = 100, MaxVelocity = 500, MaxAccel = 5000, HomeOrder = 1,
                    Positions = [new() { Id = "Up", Target = 0, Velocity = 500 }] }
            ],
            Devices =
            [
                new() { Id = "Cyl_1", Kind = "DoubleActingCylinder", Name = "실린더", Bindings = new() { ["fwdDo"] = "DO_CylF", ["bwdDo"] = "DO_CylB", ["fwdDi"] = "DI_CylF", ["bwdDi"] = "DI_CylB" }, Timing = { SimResponseMs = 30, TimeoutMs = 500, TimeoutAlarmCode = 200 } },
                new() { Id = "Vac_1", Kind = "VacuumPad", Name = "패드", Bindings = new() { ["suctionDo"] = "DO_Suck", ["blowDo"] = "DO_Blow", ["vacSensorDi"] = "DI_Vac" }, Timing = { SimResponseMs = 30, TimeoutMs = 500, TimeoutAlarmCode = 200 } }
            ],
            Alarms =
            [
                new() { Code = 100, Name = "ALM_SKIPPABLE", Severity = "Heavy", Message = "건너뛸 수 있는 알람", RecoveryOptions = ["Retry", "Ignore"] },
                new() { Code = 200, Name = "ALM_FIX_FIRST", Severity = "Heavy", Message = "건너뛸 수 없는 알람", RecoveryOptions = ["Retry"] }
            ],
            Recipes =
            [
                new() { Id = "R1", Name = "기본", Parameters = new() { ["Wait"] = 30, ["Pitch"] = 25, ["TargetLotQuantity"] = 1000 } },
                new() { Id = "R2", Name = "다른 조건", Parameters = new() { ["Wait"] = 50, ["Pitch"] = 40, ["TargetLotQuantity"] = 1000 } }
            ],
            Units = [new() { Id = "U1", Name = "본체", InitialStateId = states[0].Id, States = [.. states] }]
        };
    }

    private static FsmStateSpec Done(string next, string when = "StepElapsedMs >= 20") => new()
    {
        Id = "Done", Name = "완료", NodeType = "CycleComplete", TimeoutMs = 0,
        Action = new StateActionSpec { Command = "None" },
        Transitions = [new() { ToStateId = next, Condition = when }]
    };

    private static EquipmentController Start(EquipmentProject project, string? dir = null)
    {
        var ctrl = new EquipmentController(project, new ManagedProcessImageBus(), dir);
        ctrl.StepCycle(10);
        var reset = ctrl.SendPackMlCommand(PackMlCommand.Reset);
        Check(reset.Accepted, $"Reset: {reset.Message}");
        var start = ctrl.SendPackMlCommand(PackMlCommand.Start);
        Check(start.Accepted, $"Start: {start.Message}");
        return ctrl;
    }

    private static bool RunUntil(EquipmentController ctrl, Func<bool> condition, int maxScans = 400)
    {
        for (var i = 0; i < maxScans; i++)
        {
            if (condition()) return true;
            ctrl.StepCycle(10);
        }
        return condition();
    }

    private static string StepOf(EquipmentController ctrl) => ctrl.Units[0].ActiveStateId;

    private static void WithTempDir(Action<string> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fb_new_{Guid.NewGuid():N}");
        try { body(dir); }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    // ---- 런타임 안정성 --------------------------------------------------------------------

    private static void AlarmRaiseDoesNotDeadlock(string sample)
    {
        var bus = NativeRustProcessImageBus.CreatePreferred();
        var ctrl = new EquipmentController(EquipmentProject.LoadFromFile(sample), bus);
        var stop = false;
        long scans = 0, raises = 0;
        var scan = new Thread(() => { while (!Volatile.Read(ref stop)) { ctrl.StepCycle(10.0); Interlocked.Increment(ref scans); } }) { IsBackground = true };
        var raise = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                ctrl.Context.Alarms.Raise(4001, "FDC.Test", "다른 스레드에서 발생");
                ctrl.Context.Alarms.AcknowledgeOne(4001);
                Interlocked.Increment(ref raises);
            }
        }) { IsBackground = true };
        scan.Start();
        raise.Start();
        Thread.Sleep(800);
        var s1 = Interlocked.Read(ref scans);
        var r1 = Interlocked.Read(ref raises);
        Thread.Sleep(400);
        var s2 = Interlocked.Read(ref scans);
        var r2 = Interlocked.Read(ref raises);
        Volatile.Write(ref stop, true);
        Check(s2 > s1 && r2 > r1, $"scan/alarm threads deadlocked: scans {s1}->{s2}, raises {r1}->{r2}");
        Check(scan.Join(2000) && raise.Join(2000), "threads must stop");
        ctrl.Dispose();
    }

    private static void Expressions()
    {
        using var ctrl = new EquipmentController(Mini(St("A", "None", "", "", ("A", "true"))), new ManagedProcessImageBus());
        var ctx = ctrl.Context;
        bool E(string x) => EquipmentExpressionEvaluator.EvaluateBoolean(x, ctx);
        ctx.WriteSignal("SIG_A", true);
        ctx.WriteSignal("SIG_B", false);

        Check(E("(SIG_A || SIG_B) && SIG_A") && !E("(SIG_A || SIG_B) && SIG_B"), "괄호가 우선해야 한다");
        Check(E("SIG_A || SIG_A && SIG_B"), "AND가 OR보다 먼저다");
        Check(E("!SIG_B") && E("!(SIG_A && SIG_B)") && E("NOT SIG_B AND SIG_A"), "부정");
        Check(E("SIG_B == 0") && E("SIG_A == 1") && E("SIG_B == false"), "비트 비교");
        Check(E("Recipe.Pitch * 2 + 1 == 51") && E("(Recipe.Pitch + 5) / 3 >= 10"), "산술");
        Check(E("Axis_X.ActualPos == 0 || 5 / Axis_X.ActualPos > 2") && !E("5 / Axis_X.ActualPos > 2"), "0으로 나누기는 왼쪽 조건이 막아 주면 괜찮고, 아니면 거짓");
        Check(E("Axis_X.ActualPos <= 5 && Axis_X.InPos(Home)"), "축 조건");
        Check(!E("SIG_A &&") && !E("(SIG_A") && !E("SIG_A SIG_A"), "문법 오류는 거짓");
        Check(!E("SIG_Nope") && !E("!SIG_Nope") && !E("SIG_A || SIG_Nope"), "모르는 이름이 있으면 부정해도 거짓이어야 안전하다");
        var err = EquipmentExpression.Parse("(SIG_A || SIG_B");
        Check(!err.Succeeded && !string.IsNullOrWhiteSpace(err.Error), "오류 이유를 알려야 한다");
    }

    private static void LadderMatchesInterlock()
    {
        var p = Mini(St("A", "None", "", "", ("A", "true")));
        p.Interlocks.Add(new() { Id = "IL1", Name = "괄호", TargetDeviceOrAxis = "Axis_X", BlockedOperation = "MoveAny", GuardExpression = "(SIG_A || SIG_B) && !DI_Spare", AlarmCode = 200 });
        p.Interlocks.Add(new() { Id = "IL2", Name = "문법 오류", TargetDeviceOrAxis = "Axis_Z", BlockedOperation = "MoveAny", GuardExpression = "(SIG_A", AlarmCode = 200 });
        using var ctrl = new EquipmentController(p, new ManagedProcessImageBus());
        var rung = ctrl.GetLadderRungs()[0];
        Check(rung.ParallelBranches.Count == 2 && rung.ParallelBranches.All(b => b.SeriesContacts.Count == 2), $"가지 2개 × 접점 2개여야 한다: {rung.AsciiSchematic}");
        Check(!rung.IsSafeCoilEnergized, "SIG_A·SIG_B가 꺼져 있으면 코일도 꺼진다");
        ctrl.Context.WriteSignal("SIG_B", true);
        rung = ctrl.GetLadderRungs()[0];
        Check(rung.IsSafeCoilEnergized && rung.ParallelBranches.Count(b => b.IsBranchEnergized) == 1, "SIG_B 가지로만 전류가 흐른다");
        Check(rung.IsSafeCoilEnergized == ctrl.Context.Interlocks.CheckCommandAllowed("Axis_X", "MoveAny").Accepted, "그림과 실제 판정이 같아야 한다");
        Check(!ctrl.GetLadderRungs()[1].IsSafeCoilEnergized, "틀린 식은 막힌 것으로 보여야 한다");
    }

    private static void ValidatorBlocksBrokenProjects()
    {
        IReadOnlyList<ValidationIssue> V(Action<EquipmentProject> breakIt)
        {
            var p = Mini(St("A", "Dwell", "", "10", ("Done", "StepDwellCompleted")), Done("A"));
            breakIt(p);
            return ProjectValidatorAndCodegen.Validate(p);
        }
        var clean = V(_ => { }).Where(i => i.Severity == "Error").ToList();
        Check(clean.Count == 0, $"멀쩡한 프로젝트에 오류가 없어야 한다: {string.Join(" | ", clean.Select(i => i.Message))}");

        void Blocks(string what, Action<EquipmentProject> breakIt)
        {
            var issues = V(breakIt);
            Check(issues.Any(ProjectValidatorAndCodegen.IsBlocking), $"{what}: 저장을 막아야 한다 (받은 문제: {string.Join(", ", issues.Select(i => i.Code))})");
        }
        Blocks("알람 코드 중복", p => p.Alarms.Add(new() { Code = 100, Name = "또" }));
        Blocks("스텝 이름 중복", p => p.Units[0].States.Add(St("A", "None", "", "", ("A", "true"))));
        Blocks("I/O 이름 중복", p => p.IoPoints.Add(new() { Id = "DI_Emo", Direction = "DI", Channel = 9 }));
        Blocks("필수 연결 누락", p => p.Devices[0].Bindings.Remove("bwdDi"));
        Check(ProjectValidatorAndCodegen.Validate(new EquipmentProject().Normalize()).Any(ProjectValidatorAndCodegen.IsBlocking), "빈 프로젝트가 쓰던 프로젝트를 덮어쓰면 안 된다");

        bool Has(string code, Action<EquipmentProject> breakIt) => V(breakIt).Any(i => i.Code == code && i.Severity == "Error");
        Check(Has("VAL_EXPR_SYNTAX", p => p.Units[0].States[0].Transitions[0].Condition = "SIG_A && ("), "조건식 문법 오류");
        Check(Has("VAL_EXPR_SYMBOL", p => p.Units[0].States[0].Transitions[0].Condition = "SIG_A || SIG_Typo"), "없는 이름은 자동 운전을 막는 오류");
        Check(Has("VAL_POSITION_RANGE", p => p.Axes[0].Positions[1].Target = 9999), "이동 범위를 벗어난 티칭 위치");
        Check(V(p => p.Units[0].States[0].Action.Command = "FlyToMoon").Any(i => i.Severity == "Error"), "모르는 스텝 명령");
    }

    private static void AtomicSaveKeepsBackup() => WithTempDir(dir =>
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "project.json");
        var p = Mini(St("A", "None", "", "", ("A", "true")));
        p.SaveToFile(path);
        p.Equipment.Name = "두 번째 저장";
        p.SaveToFile(path);
        Check(EquipmentProject.LoadFromFile(path).Equipment.Name == "두 번째 저장", "새 내용");
        Check(EquipmentProject.LoadFromFile(path + ".bak").Equipment.Name == "시험 설비", "직전 내용이 .bak에 있어야 한다");
        Check(Directory.GetFiles(dir).Length == 2, $"임시 파일이 남으면 안 된다: {string.Join(", ", Directory.GetFiles(dir))}");
    });

    private static void ReloadKeepsRecipeAndAlarms(string sample) => WithTempDir(dir =>
    {
        var project = EquipmentProject.LoadFromFile(sample);
        var second = project.Recipes[1].Id;
        using (var ctrl = new EquipmentController(project, new ManagedProcessImageBus(), dir))
        {
            ctrl.StepCycle(10);
            Check(ctrl.TrySelectRecipe(second, out var m), m);
            ctrl.Context.Alarms.Raise(4001, "Test", "저장 전 알람");
            ctrl.ReloadProject(project.DeepClone());
            Check(ctrl.Context.Recipes.ActiveRecipe.Id == second, $"저장으로 레시피가 바뀌면 안 된다 (지금 {ctrl.Context.Recipes.ActiveRecipe.Id})");
            Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == 4001), "저장으로 활성 알람이 사라지면 안 된다");

            var broken = project.DeepClone();
            broken.Units[0].States.Add(broken.Units[0].States[0]);
            var contextBefore = ctrl.Context;
            var threw = false;
            try { ctrl.ReloadProject(broken); } catch (Exception) { threw = true; }
            Check(threw && ReferenceEquals(ctrl.Context, contextBefore), "만들 수 없는 프로젝트는 거부하고 지금 구성을 그대로 둬야 한다");
        }
        using var restarted = new EquipmentController(EquipmentProject.LoadFromFile(sample), new ManagedProcessImageBus(), dir);
        Check(restarted.Context.Recipes.ActiveRecipe.Id == second, "재시작해도 쓰던 레시피로 떠야 한다");
    });

    /// <summary>모델에 항목이나 명령을 더하고 스키마·Studio를 빠뜨리면 여기서 걸린다.</summary>
    private static void SchemaMatchesModel()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "schemas", "project-dsl", "equipment-project.schema.json"))) root = Path.GetDirectoryName(root);
        Check(root is not null, "저장소에서 스키마를 찾지 못했다");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root!, "schemas", "project-dsl", "equipment-project.schema.json")));

        void Compare(JsonElement node, Type type, string at)
        {
            if (node.TryGetProperty("items", out var items)) { Compare(items, type.GetGenericArguments()[0], at + "[]"); return; }
            if (!node.TryGetProperty("properties", out var schemaProps)) return;
            var model = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false).Length == 0)
                .ToDictionary(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name), p => p.PropertyType);
            var schema = schemaProps.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            Check(model.Keys.ToHashSet().SetEquals(schema.Keys), $"{at}: 모델에만 [{string.Join(",", model.Keys.Except(schema.Keys))}], 스키마에만 [{string.Join(",", schema.Keys.Except(model.Keys))}]");
            foreach (var (name, child) in schema) Compare(child, model[name], $"{at}.{name}");
        }
        Compare(doc.RootElement, typeof(EquipmentProject), "project");

        HashSet<string> Enum(params string[] path) =>
            path.Aggregate(doc.RootElement, (e, k) => e.GetProperty(k)).GetProperty("enum").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
        var commands = Enum("properties", "units", "items", "properties", "states", "items", "properties", "action", "properties", "command");
        var operations = Enum("properties", "interlocks", "items", "properties", "blockedOperation");
        Check(commands.SetEquals(ProjectValidatorAndCodegen.KnownCommands), "스텝 명령 목록이 검증기와 다르다");
        Check(operations.SetEquals(InterlockEngine.KnownOperations), "인터락 동작 목록이 엔진과 다르다");

        var studio = File.ReadAllText(Path.Combine(root!, "src", "studio-app", "public", "app.js"));
        var absent = commands.Concat(operations).Where(x => !studio.Contains($"'{x}'")).ToList();
        Check(absent.Count == 0, $"Studio에서 고를 수 없는 항목: {string.Join(", ", absent)}");
    }

    private static void ScanFaultStopsMachineButKeepsScanning()
    {
        using var ctrl = Start(Mini(St("A", "MoveAxisAbs", "Axis_X", "20", ("Done", "Axis_X.InTarget")), Done("A")));
        var bombs = 1;
        ctrl.Units[0].StateTransitioned += (_, _, _) => { if (bombs-- > 0) throw new InvalidOperationException("시험용 고장"); };
        Check(RunUntil(ctrl, () => ctrl.ScanFaultCount > 0), "고장이 스캔 안에서 나야 한다");
        Check(ctrl.PackMl.CurrentState == PackMlState.Aborted && ctrl.Context.Bus.IsEStopLatched, $"비상정지로 서야 한다 (상태 {ctrl.PackMl.CurrentState})");
        Check(ctrl.Context.Alarms.ActiveAlarms.Any(a => a.Code == EquipmentController.AlarmScanFault && a.Message.Contains("시험용 고장")), "알람 9001에 이유가 있어야 한다");
        var before = ctrl.Context.Bus.ScanCount;
        for (var i = 0; i < 5; i++) ctrl.StepCycle(10);
        Check(ctrl.Context.Bus.ScanCount > before && ctrl.ScanFaultCount == 1, "스캔은 계속 돌아야 한다");
        Check(ctrl.SendPackMlCommand(PackMlCommand.Clear).Accepted && ctrl.SendPackMlCommand(PackMlCommand.Reset).Accepted, "알람 해제와 초기화로 복구된다");
    }
}
