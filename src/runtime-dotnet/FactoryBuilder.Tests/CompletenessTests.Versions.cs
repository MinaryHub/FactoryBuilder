using System.Text.Json;
using System.Text.Json.Nodes;
using FactoryBuilder.Core.Management;
using FactoryBuilder.Core.Models;
using FactoryBuilder.Sequencer;

public static partial class CompletenessTests
{
    private static IReadOnlyList<SemanticDiffChange> Diff(EquipmentProject a, EquipmentProject b) => ProjectVersionDiffEngine.CompareItems(a, b);

    private static void DiffSeesEveryField(string sample)
    {
        var project = EquipmentProject.LoadFromFile(sample);
        // 템플릿에 없는 선택 항목도 채워 모델의 모든 항목이 나오게 한다
        project.Equipment.HeartbeatDo = "DO_A";
        project.Equipment.PlcHeartbeatDi = "DI_A";
        project.IoPoints[0].DriverId = "PLC1";
        project.IoPoints[0].Address = "M:0";
        project.Axes[0].Motion = new AxisMotionSpec { DriverId = "PLC1", StopDo = "DO_S", AlarmDi = "DI_S", TargetVelRegister = "HR:9" };
        Check(Diff(project, project.DeepClone()).Count == 0, "같은 내용이면 바뀐 것이 없어야 한다");

        var root = JsonSerializer.SerializeToNode(project, EquipmentProject.JsonOptions)!;
        var seen = new HashSet<string>();
        void Visit(JsonNode node, string shape, List<object> path)
        {
            if (node is JsonObject o)
            {
                foreach (var (name, child) in o.ToList()) if (child is not null) Visit(child, $"{shape}.{name}", [.. path, name]);
                return;
            }
            if (node is JsonArray list)
            {
                for (var i = 0; i < list.Count; i++) Visit(list[i]!, shape + "[]", [.. path, i]);
                return;
            }
            if (!seen.Add(shape)) return; // 같은 종류의 항목은 하나만 바꿔 본다
            var copy = root.DeepClone();
            var parent = path.SkipLast(1).Aggregate(copy, (n, k) => k is int i ? n[i]! : n[(string)k]!);
            JsonNode changed = node.GetValueKind() switch
            {
                JsonValueKind.Number => JsonValue.Create(node.GetValue<double>() + 1),
                JsonValueKind.True => JsonValue.Create(false),
                JsonValueKind.False => JsonValue.Create(true),
                _ => JsonValue.Create(node + "_바뀜")
            };
            if (path[^1] is int index) parent[index] = changed; else parent[(string)path[^1]] = changed;
            var diff = Diff(project, copy.Deserialize<EquipmentProject>(EquipmentProject.JsonOptions)!);
            Check(diff.Count >= 1, $"{shape} 변경을 놓쳤다");
            Check(diff.All(c => c.Area.Length > 0 && c.Field.Length > 0), $"{shape}: 화면에 보일 이름이 비었다");
        }
        Visit(root, "project", []);
        Check(seen.Count > 90, $"모델 항목을 충분히 훑지 못했다 ({seen.Count})");
    }

    private static void DiffTellsKindsApart(string sample)
    {
        var before = EquipmentProject.LoadFromFile(sample);

        var after = before.DeepClone();
        after.Axes[0].Positions[0].Target += 5;
        var one = Diff(before, after).Single();
        Check(one is { Category: "Teaching", ChangeType: "Modified", Field: "목표 위치" } && one.Item.Contains("Axis_X") && one.BeforeValue != one.AfterValue, $"티칭 변경: {one}");

        after = before.DeepClone();
        after.IoPoints[2].Id = "DI_Renamed";
        one = Diff(before, after).Single();
        Check(one is { ChangeType: "Modified", Field: "이름 바꿈" } && one.BeforeValue == before.IoPoints[2].Id && one.AfterValue == "DI_Renamed", $"이름만 바꾸면 이름 바꿈 하나: {one}");

        after = before.DeepClone();
        after.Recipes.RemoveAt(1);
        after.HandshakeSignals.Add(new() { Id = "HS_New", Description = "새 신호" });
        var two = Diff(before, after);
        Check(two.Count == 2 && two.Any(c => c is { Category: "Recipe", ChangeType: "Removed" }) && two.Any(c => c is { Category: "Signal", ChangeType: "Added" }), $"추가·삭제: {string.Join(" | ", two)}");

        after = before.DeepClone();
        foreach (var st in after.Units[0].States.Take(3)) st.Position.X += 40;
        one = Diff(before, after).Single();
        Check(one.Category == "Layout" && one.AfterValue.Contains('3'), $"그림 위치는 한 줄로 모은다: {one}");

        after = before.DeepClone();
        after.Interlocks.Reverse();
        one = Diff(before, after).Single();
        Check(one is { Category: "Interlock", Field: "순서" }, $"순서: {one}");

        after = before.DeepClone();
        after.Axes.Add(after.DeepClone().Axes[0]);
        Check(Diff(before, after).Count == 1 && Diff(after, before).Count == 1, "이름이 겹친 항목도 추가·삭제로 보인다");
    }

    private static void VersionsPersist(string sample) => WithTempDir(dir =>
    {
        const string key = "project:my-cell";
        var p = EquipmentProject.LoadFromFile(sample);
        var store = new ProjectVersionStore(dir);
        Check(store.List(key).Count == 0 && store.Latest(key) is null, "처음에는 비어 있다");
        var v1 = store.Record(key, p);
        Check(v1 is { Number: 1, Kind: "Baseline" }, $"첫 버전: {v1}");
        Check(store.Record(key, p.DeepClone()).Number == 1, "내용이 같으면 새 버전을 만들지 않는다");

        p.Axes[0].Positions[0].Target = 12.5;
        p.Recipes[0].Name = "이름 바꾼 레시피";
        var v2 = store.Record(key, p, note: "  픽업 위치 보정  ", author: "작업자A", actor: "Engineer@local");
        Check(v2 is { Number: 2, Kind: "Save", Note: "픽업 위치 보정", Author: "작업자A", ChangeCount: 2 } && v2.ChangedAreas.Count == 2, $"둘째 버전: {v2}");
        p.Axes[0].Positions[0].Target = 99;
        store.Record(key, p);
        Check(store.Describe(key, 2, "출하 버전", null) is { Name: "출하 버전", Note: "픽업 위치 보정" }, "이름만 바꾸면 메모는 그대로다");
        Check(store.Describe(key, 9, "x", null) is null && store.Load(key, 9) is null, "없는 버전");

        var again = new ProjectVersionStore(dir);
        Check(again.List(key).Select(v => v.Number).SequenceEqual([3, 2, 1]), "재시작 후에도 최근 순으로 남는다");
        var loaded = again.Load(key, 2)!.Value;
        Check(loaded.Project.Axes[0].Positions[0].Target == 12.5 && loaded.Meta.Name == "출하 버전", "그때 내용을 그대로 돌려준다");
        Check(ProjectVersionStore.RevisionOf(loaded.Project) == loaded.Meta.Revision, "내용과 지문이 맞는다");
        var back = again.Record(key, loaded.Project, "Restore", restoredFrom: 2);
        Check(back is { Number: 4, Kind: "Restore", RestoredFrom: 2 } && again.Load(key, 3) is not null, "되돌려도 이전 버전이 사라지지 않는다");
        Check(again.List("project:other").Count == 0, "프로젝트끼리 섞이지 않는다");
    });

    private static void VersionsRecoverAndPrune(string sample) => WithTempDir(dir =>
    {
        const string key = "template:cell";
        var p = EquipmentProject.LoadFromFile(sample);
        var store = new ProjectVersionStore(dir) { KeepUnnamed = 4 };
        for (var i = 1; i <= 10; i++)
        {
            p.Equipment.Name = $"설비 {i}";
            store.Record(key, p);
            if (i == 3) store.Describe(key, 3, "남길 버전", null);
        }
        var kept = store.List(key).Select(v => v.Number).ToList();
        Check(kept.SequenceEqual([10, 9, 8, 7, 3, 1]), $"첫 버전·이름 붙인 버전·최근 것만 남는다: {string.Join(",", kept)}");

        var versionDir = Directory.GetDirectories(Path.Combine(dir, "versions")).Single();
        Check(Directory.GetFiles(versionDir, "v*.json").Length == 6, "정리한 버전은 파일도 지운다");
        File.WriteAllText(Path.Combine(versionDir, "index.json"), "[{ 깨진 목록");
        File.WriteAllText(Path.Combine(versionDir, "v000008.json"), "깨진 버전");
        var recovered = new ProjectVersionStore(dir);
        Check(recovered.List(key).Select(v => v.Number).SequenceEqual([10, 9, 7, 3, 1]), "목록이 깨지면 읽을 수 있는 버전 파일로 되살린다");
        Check(recovered.List(key).Single(v => v.Number == 3).Name == "남길 버전", "이름도 되살린다");
        p.Equipment.Name = "이어서";
        Check(recovered.Record(key, p).Number == 11, "번호를 이어서 쓴다");
    });

    private static void VersionsImportSnapshots(string sample) => WithTempDir(dir =>
    {
        var p = EquipmentProject.LoadFromFile(sample);
        var legacy = new ProjectSnapshotStore(dir);
        legacy.CreateSnapshot(p, "FactoryBaseline_v1.0", "System");
        Thread.Sleep(5);
        p.Recipes[0].Name = "예전에 바꾼 레시피";
        legacy.CreateSnapshot(p, "튜닝 전", "Engineer");
        p.Recipes[0].Name = "지금 레시피";

        var store = new ProjectVersionStore(dir, legacy);
        store.Record("template:cell", p, "External");
        var list = store.List("template:cell");
        Check(list.Count == 3 && list[0] is { Number: 3, Kind: "External", ChangeCount: 1 } && list[1] is { Kind: "Imported", Name: "튜닝 전" } && list[2] is { Number: 1, Kind: "Imported", Name: "" },
            string.Join(" | ", list.Select(v => $"{v.Number} {v.Kind} {v.Name}")));
        Check(store.Load("template:cell", 2)!.Value.Project.Recipes[0].Name == "예전에 바꾼 레시피", "내용도 가져온다");
    });

    private static void ScriptsPreparedBeforeScan(string sample) => WithTempDir(dir =>
    {
        var p = EquipmentProject.LoadFromFile(sample);
        var step = p.Units.SelectMany(u => u.States).First(st => st.Action.Command == "InvokeCustomHook" && st.Action.ScriptPreview.Length > 0);
        var first = step.Action.ScriptPreview;
        using var bus = new FactoryBuilder.Core.Hal.ManagedProcessImageBus();
        using var controller = new EquipmentController(p, bus, dir);
        Check(controller.ScriptCompiler.IsPrepared(first), "켜자마자 바로 실행할 수 있어야 한다");

        var changed = EquipmentProject.LoadFromFile(sample);
        var next = "return ScriptResult.Ok(\"다시 불러온 스크립트\");";
        changed.Units.SelectMany(u => u.States).First(st => st.Id == step.Id).Action.ScriptPreview = next;
        controller.ReloadProject(changed);
        Check(controller.ScriptCompiler.IsPrepared(next) && !controller.ScriptCompiler.IsPrepared(first), "저장한 뒤에도 새 스크립트가 준비되어 있어야 한다");

        const string broken = "return nope;";
        controller.ScriptCompiler.Prepare([broken]);
        var (script, report) = controller.ScriptCompiler.GetOrCompile(broken);
        Check(script is null && !report.Succeeded && report.Diagnostics.Any(d => d.Code == "CS0103") && controller.ScriptCompiler.IsPrepared(broken), "컴파일 오류도 기억해 스캔마다 다시 컴파일하지 않는다");
    });
}
