using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Management;

public sealed record ProjectSnapshotMeta(
    string SnapshotId,
    string EquipmentId,
    string Label,
    string AuthorRole,
    DateTime CreatedAtUtc);

public sealed record SemanticDiffChange(
    string Category,      // Equipment | Driver | Signal | IO | Axis | Teaching | Device | Interlock | Alarm | Recipe | Unit | FSM | Layout
    string ChangeType,    // Added | Modified | Removed
    string Path,
    string BeforeValue,
    string AfterValue)
{
    /// <summary>화면에 보여 줄 영역 이름 (예: 포지션(티칭)).</summary>
    public string Area { get; init; } = "";
    /// <summary>바뀐 대상 (예: 갠트리 X축 (Axis_X) › 원점 대기 위치 (Pos_Standby)).</summary>
    public string Item { get; init; } = "";
    /// <summary>바뀐 항목 (예: 목표 위치).</summary>
    public string Field { get; init; } = "";
}

public sealed record ProjectDiffReport(
    string BaselineLabel,
    string TargetLabel,
    int TotalChanges,
    IReadOnlyList<SemanticDiffChange> SemanticChanges,
    string UnifiedDiffText);

/// <summary>예전 방식의 스냅샷 보관함. 새 이력은 <see cref="ProjectVersionStore"/>가 맡고, 여기 있던 것은 처음 한 번 가져간다.</summary>
public sealed class ProjectSnapshotStore
{
    private readonly string _rootDir;
    private readonly Lock _sync = new();

    public ProjectSnapshotStore(string? dataDirectory)
    {
        var baseDir = string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(Path.GetTempPath(), "FactoryBuilderSnapshots")
            : dataDirectory;
        _rootDir = Path.Combine(baseDir, "snapshots");
        Directory.CreateDirectory(_rootDir);
    }

    public ProjectSnapshotMeta CreateSnapshot(EquipmentProject project, string label, string authorRole)
    {
        lock (_sync)
        {
            var equipDir = Path.Combine(_rootDir, SanitizeFilePart(project.Equipment.Id));
            Directory.CreateDirectory(equipDir);

            var now = DateTime.UtcNow;
            var safeLabel = SanitizeFilePart(string.IsNullOrWhiteSpace(label) ? "checkpoint" : label);
            var snapshotId = $"{now:yyyyMMdd_HHmmss_fff}_{safeLabel}";

            var meta = new ProjectSnapshotMeta(snapshotId, project.Equipment.Id, label, authorRole, now);
            var wrapper = new SnapshotEnvelope(meta, project);
            var json = JsonSerializer.Serialize(wrapper, EquipmentProject.JsonOptions);
            File.WriteAllText(Path.Combine(equipDir, $"{snapshotId}.json"), json, Encoding.UTF8);
            return meta;
        }
    }

    public IReadOnlyList<ProjectSnapshotMeta> ListSnapshots(string equipmentId)
    {
        lock (_sync)
        {
            var equipDir = Path.Combine(_rootDir, SanitizeFilePart(equipmentId));
            if (!Directory.Exists(equipDir)) return [];

            var list = new List<ProjectSnapshotMeta>();
            foreach (var file in Directory.GetFiles(equipDir, "*.json").OrderByDescending(f => f))
            {
                try
                {
                    var env = JsonSerializer.Deserialize<SnapshotEnvelope>(File.ReadAllText(file, Encoding.UTF8), EquipmentProject.JsonOptions);
                    if (env?.Meta is not null) list.Add(env.Meta);
                }
                catch
                {
                    // Skip corrupted snapshot files
                }
            }
            return list;
        }
    }

    public (ProjectSnapshotMeta Meta, EquipmentProject Project)? LoadSnapshot(string equipmentId, string snapshotId)
    {
        lock (_sync)
        {
            var safeEquip = SanitizeFilePart(equipmentId);
            var safeId = Path.GetFileNameWithoutExtension(snapshotId);
            var path = Path.Combine(_rootDir, safeEquip, $"{safeId}.json");
            if (!File.Exists(path)) return null;

            var env = JsonSerializer.Deserialize<SnapshotEnvelope>(File.ReadAllText(path, Encoding.UTF8), EquipmentProject.JsonOptions);
            if (env?.Meta is null || env.Project is null) return null;
            return (env.Meta, env.Project);
        }
    }

    private static string SanitizeFilePart(string input)
    {
        var chars = input.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return new string(chars);
    }

    private sealed record SnapshotEnvelope(ProjectSnapshotMeta Meta, EquipmentProject Project);
}

/// <summary>
/// 두 프로젝트에서 바뀐 항목을 사람이 읽는 이름으로 뽑는다.
/// 모델의 모든 항목을 JSON으로 훑으므로 항목이 새로 생겨도 빠지지 않는다. 이름표가 없는 항목은 원래 이름으로 보여 준다.
/// </summary>
public static class ProjectVersionDiffEngine
{
    public static ProjectDiffReport Compare(
        EquipmentProject baseline,
        EquipmentProject target,
        string baselineLabel = "Baseline",
        string targetLabel = "Current Working Copy")
    {
        var changes = CompareItems(baseline, target);
        var unified = BuildCompactUnifiedDiff(
            JsonSerializer.Serialize(baseline, EquipmentProject.JsonOptions),
            JsonSerializer.Serialize(target, EquipmentProject.JsonOptions),
            baselineLabel,
            targetLabel);
        return new ProjectDiffReport(baselineLabel, targetLabel, changes.Count, changes, unified);
    }

    /// <summary>바뀐 항목만 (글자 단위 비교는 하지 않는다).</summary>
    public static IReadOnlyList<SemanticDiffChange> CompareItems(EquipmentProject baseline, EquipmentProject target)
    {
        var before = ToJson(baseline);
        var after = ToJson(target);
        var changes = new List<SemanticDiffChange>();
        foreach (var (name, _) in after)
        {
            if (Areas.TryGetValue(name, out var area) && after[name] is JsonArray)
            {
                CompareList(changes, area, name, before[name] as JsonArray, after[name] as JsonArray, "", "");
            }
            else if (after[name] is JsonObject)
            {
                CompareFields(changes, new("Equipment", "설비 기본", "id"), name, "설비 기본", before[name] as JsonObject, after[name] as JsonObject);
            }
            else
            {
                CompareFields(changes, new("Equipment", "설비 기본", "id"), "", "프로젝트 파일", Pick(before, name), Pick(after, name));
            }
        }
        return changes;
    }

    private static JsonObject ToJson(EquipmentProject p) => JsonSerializer.SerializeToNode(p, EquipmentProject.JsonOptions)!.AsObject();
    private static JsonObject Pick(JsonObject source, string name) => new() { [name] = source[name]?.DeepClone() };

    private sealed record Area(string Category, string Label, string Key);

    private static readonly Dictionary<string, Area> Areas = new()
    {
        ["fieldDrivers"] = new("Driver", "통신", "id"),
        ["handshakeSignals"] = new("Signal", "유닛 신호", "id"),
        ["ioPoints"] = new("IO", "I/O", "id"),
        ["axes"] = new("Axis", "축", "id"),
        ["positions"] = new("Teaching", "포지션(티칭)", "id"),
        ["devices"] = new("Device", "실린더·진공", "id"),
        ["interlocks"] = new("Interlock", "인터락", "id"),
        ["alarms"] = new("Alarm", "알람", "code"),
        ["recipes"] = new("Recipe", "레시피", "id"),
        ["units"] = new("Unit", "유닛", "id"),
        ["states"] = new("FSM", "동작 순서", "id"),
    };

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["id"] = "이름(ID)", ["name"] = "표시 이름", ["description"] = "설명", ["schemaVersion"] = "파일 형식 버전", ["domain"] = "업종",
        ["fastScanCycleMs"] = "빠른 스캔 주기(ms)", ["sequenceScanCycleMs"] = "시퀀스 스캔 주기(ms)", ["plantMode"] = "설비 모드",
        ["heartbeatDo"] = "PC 생존 신호(DO)", ["plcHeartbeatDi"] = "PLC 생존 신호(DI)", ["plcHeartbeatTimeoutMs"] = "PLC 생존 신호 제한시간(ms)", ["outputsOnShutdown"] = "종료할 때 출력",
        ["initialValue"] = "처음 값", ["protocol"] = "통신 방식", ["endpoint"] = "접속 주소", ["enabled"] = "사용", ["useLoopbackSimulation"] = "가상 연결", ["pollIntervalMs"] = "읽는 주기(ms)",
        ["direction"] = "방향", ["channel"] = "채널", ["defaultSimValue"] = "가상 설비 처음 값", ["driverId"] = "통신 드라이버", ["address"] = "주소", ["scale"] = "배율", ["offset"] = "오프셋",
        ["axisIndex"] = "축 번호", ["unit"] = "단위", ["softLimitNeg"] = "최소 위치", ["softLimitPos"] = "최대 위치", ["maxVelocity"] = "최대 속도", ["maxAccel"] = "최대 가속도",
        ["inPositionWindow"] = "도착 허용 오차", ["homeOrder"] = "원점 순서", ["target"] = "목표 위치", ["velocity"] = "속도", ["motion"] = "PLC 축 연결",
        ["homeStartDo"] = "원점 시작(DO)", ["homeDoneDi"] = "원점 완료(DI)", ["moveStartDo"] = "이동 시작(DO)", ["busyDi"] = "이동 중(DI)", ["stopDo"] = "정지(DO)", ["alarmDi"] = "축 알람(DI)",
        ["targetPosRegister"] = "목표 위치 주소", ["targetVelRegister"] = "목표 속도 주소", ["actualPosRegister"] = "현재 위치 주소", ["countsPerUnit"] = "단위당 PLC 값", ["wordOrder"] = "워드 순서", ["homeTimeoutMs"] = "원점 제한시간(ms)",
        ["kind"] = "종류", ["bindings"] = "배선", ["simResponseMs"] = "가상 응답 시간(ms)", ["timeoutMs"] = "제한시간(ms)", ["timeoutAlarmCode"] = "제한시간 알람 번호", ["retractBeforeHoming"] = "원점 전에 후진",
        ["targetDeviceOrAxis"] = "보호 대상", ["blockedOperation"] = "막는 동작", ["guardExpression"] = "허용 조건", ["alarmCode"] = "알람 번호", ["emergencyAbort"] = "비상정지",
        ["code"] = "번호", ["severity"] = "등급", ["message"] = "내용", ["causeHint"] = "원인·조치", ["recoveryOptions"] = "복구 방법",
        ["initialStateId"] = "시작 스텝", ["nodeType"] = "스텝 종류", ["transitions"] = "다음으로 가는 조건",
        ["action.command"] = "동작", ["action.target"] = "동작 대상", ["action.argument"] = "동작 값", ["action.scriptPreview"] = "스크립트",
        ["bindings.fwdDo"] = "전진 출력", ["bindings.bwdDo"] = "후진 출력", ["bindings.fwdDi"] = "전진 센서", ["bindings.bwdDi"] = "후진 센서",
        ["bindings.suctionDo"] = "흡착 출력", ["bindings.blowDo"] = "파기 출력", ["bindings.vacSensorDi"] = "흡착 센서", ["bindings.pressureAi"] = "압력 센서",
    };

    private static void CompareList(List<SemanticDiffChange> changes, Area area, string listName, JsonArray? before, JsonArray? after, string parentPath, string parentItem)
    {
        var old = Keyed(before, area.Key);
        var now = Keyed(after, area.Key);
        string PathOf(string key) => parentPath.Length == 0 ? key : $"{parentPath}.{key}";
        string ItemOf(JsonObject o, string key) => (parentItem.Length == 0 ? "" : $"{parentItem} › ") + Title(o, key);

        var removed = old.Where(o => !now.ContainsKey(o.Key)).ToList();
        var movedNodes = 0;
        foreach (var (key, item) in now)
        {
            if (!old.TryGetValue(key, out var was))
            {
                // 이름만 바꾼 항목은 지우고 새로 만든 것으로 보이지 않게 한다
                var twin = removed.FindIndex(r => SameExceptKey(r.Value, item, area.Key));
                if (twin >= 0)
                {
                    changes.Add(Change("Modified", area.Key, area.Key == "code" ? "번호 바꿈" : "이름 바꿈", removed[twin].Key, key));
                    removed.RemoveAt(twin);
                    continue;
                }
                changes.Add(Change("Added", "", "추가", "-", Summary(area, item)));
                continue;
            }
            movedNodes += CompareFields(changes, area, PathOf(key), ItemOf(item, key), was, item);

            SemanticDiffChange Change(string type, string field, string label, string b, string a) =>
                new(area.Category, type, PathOf(key), b, a) { Area = area.Label, Item = ItemOf(item, key), Field = label };
        }
        foreach (var (key, item) in removed)
        {
            changes.Add(new(area.Category, "Removed", PathOf(key), Summary(area, item), "-") { Area = area.Label, Item = ItemOf(item, key), Field = "삭제" });
        }
        if (movedNodes > 0)
        {
            changes.Add(new("Layout", "Modified", $"{PathOf(listName)}.position", "", $"스텝 {movedNodes}개") { Area = "그림 배치", Item = parentItem, Field = "스텝 상자 위치 (동작에는 영향 없음)" });
        }

        // 순서가 뜻을 갖는 목록은 순서만 바뀌어도 알린다 (먼저 나오는 전이 조건·레시피가 우선한다)
        var common = now.Keys.Where(old.ContainsKey).ToList();
        if (common.Count > 1 && !common.SequenceEqual(old.Keys.Where(now.ContainsKey), StringComparer.OrdinalIgnoreCase))
        {
            changes.Add(new(area.Category, "Modified", PathOf(listName), string.Join(", ", old.Keys), string.Join(", ", now.Keys)) { Area = area.Label, Item = parentItem.Length == 0 ? area.Label : parentItem, Field = "순서" });
        }
    }

    /// <returns>그림에서 자리만 옮긴 스텝이면 1. 스텝마다 한 줄씩 내지 않고 유닛별로 모아서 알린다.</returns>
    private static int CompareFields(List<SemanticDiffChange> changes, Area area, string path, string item, JsonObject? before, JsonObject? after, string prefix = "")
    {
        var moved = 0;
        var names = (after ?? []).Select(p => p.Key).Union((before ?? []).Select(p => p.Key)).ToList();
        foreach (var name in names)
        {
            var b = before?[name];
            var a = after?[name];
            if (JsonNode.DeepEquals(b, a)) continue;
            var key = prefix + name;
            if (area.Category == "FSM" && key == "position") { moved = 1; continue; }

            if (Areas.TryGetValue(name, out var child) && (a ?? b) is JsonArray && name != "bindings")
            {
                CompareList(changes, child, name, b as JsonArray, a as JsonArray, path, item);
            }
            else if (b is JsonObject && a is JsonObject)
            {
                CompareFields(changes, area, path, item, b as JsonObject, a as JsonObject, key + ".");
            }
            else
            {
                changes.Add(new(area.Category, b is null ? "Added" : a is null ? "Removed" : "Modified", $"{path}.{key}".TrimStart('.'), Show(b), Show(a))
                {
                    Area = area.Label,
                    Item = item,
                    Field = Labels.GetValueOrDefault(key) ?? Labels.GetValueOrDefault(name) ?? name
                });
            }
        }
        return moved;
    }

    /// <summary>이름이 겹친 항목도 잃지 않는다: 두 번째부터 #2, #3 을 붙인다.</summary>
    private static OrderedDictionary<string, JsonObject> Keyed(JsonArray? list, string keyName)
    {
        var result = new OrderedDictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in (list ?? []).OfType<JsonObject>())
        {
            var key = o[keyName]?.ToString() ?? "";
            var unique = key;
            for (var n = 2; result.ContainsKey(unique); n++) unique = $"{key}#{n}";
            result.Add(unique, o);
        }
        return result;
    }

    private static bool SameExceptKey(JsonObject a, JsonObject b, string keyName) =>
        a.All(p => p.Key == keyName || JsonNode.DeepEquals(p.Value, b[p.Key]));

    private static string Title(JsonObject o, string key)
    {
        var name = o["name"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = o["description"]?.ToString();
        return string.IsNullOrWhiteSpace(name) || name == key ? key : $"{name} ({key})";
    }

    private static string Summary(Area area, JsonObject o) => area.Category switch
    {
        "FSM" => $"{o["action"]?["command"]} {o["action"]?["target"]} {o["action"]?["argument"]}".Trim(),
        "Teaching" => $"위치 {Show(o["target"])}, 속도 {Show(o["velocity"])}",
        "Interlock" => $"{o["targetDeviceOrAxis"]}: {o["guardExpression"]}",
        "Driver" => $"{o["protocol"]} {o["endpoint"]}",
        "IO" => $"{o["direction"]}{Show(o["channel"])}",
        "Unit" => $"스텝 {(o["states"] as JsonArray)?.Count ?? 0}개",
        "Recipe" => $"항목 {(o["parameters"] as JsonObject)?.Count ?? 0}개",
        "Alarm" => $"{o["message"]}",
        _ => $"{o["name"] ?? o["description"]}"
    };

    private static string Show(JsonNode? node) => node switch
    {
        null => "-",
        JsonArray list when list.All(x => x is JsonObject) => list.Count == 0 ? "(없음)" : string.Join(" / ", list.OfType<JsonObject>().Select(t => $"{t["condition"]} → {t["toStateId"]}{(string.IsNullOrEmpty(t["label"]?.ToString()) ? "" : $" ({t["label"]})")}")),
        JsonArray list => list.Count == 0 ? "(없음)" : string.Join(", ", list.Select(Show)),
        JsonObject o => string.Join(", ", o.Where(p => !string.IsNullOrEmpty(p.Value?.ToString())).Select(p => $"{Labels.GetValueOrDefault(p.Key) ?? p.Key} {Show(p.Value)}")),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => "켬",
        JsonValue v when v.GetValueKind() == JsonValueKind.False => "끔",
        _ => node.ToString() is { Length: > 0 } text ? text : "(비어 있음)"
    };

    private static string BuildCompactUnifiedDiff(string oldText, string newText, string oldLabel, string newLabel)
    {
        var oldLines = oldText.Replace("\r\n", "\n").Split('\n');
        var newLines = newText.Replace("\r\n", "\n").Split('\n');

        var sb = new StringBuilder();
        sb.AppendLine($"--- a/{oldLabel}");
        sb.AppendLine($"+++ b/{newLabel}");

        var i = 0;
        var j = 0;
        var diffLines = 0;
        while (i < oldLines.Length || j < newLines.Length)
        {
            if (i < oldLines.Length && j < newLines.Length && oldLines[i] == newLines[j])
            {
                i++;
                j++;
                continue;
            }

            sb.AppendLine($"@@ -{i + 1} +{j + 1} @@");
            // Look ahead up to 12 lines to resync
            var resyncOld = -1;
            var resyncNew = -1;
            for (var look = 1; look <= 12 && resyncOld < 0; look++)
            {
                for (var o = i; o <= Math.Min(oldLines.Length - 1, i + look); o++)
                {
                    for (var n = j; n <= Math.Min(newLines.Length - 1, j + look); n++)
                    {
                        if (oldLines[o] == newLines[n])
                        {
                            resyncOld = o;
                            resyncNew = n;
                            break;
                        }
                    }
                    if (resyncOld >= 0) break;
                }
            }

            if (resyncOld >= 0)
            {
                while (i < resyncOld) { sb.AppendLine($"-{oldLines[i++]}"); diffLines++; }
                while (j < resyncNew) { sb.AppendLine($"+{newLines[j++]}"); diffLines++; }
            }
            else
            {
                if (i < oldLines.Length) { sb.AppendLine($"-{oldLines[i++]}"); diffLines++; }
                if (j < newLines.Length) { sb.AppendLine($"+{newLines[j++]}"); diffLines++; }
            }

            if (diffLines > 240)
            {
                sb.AppendLine("... (diff truncated at 240 changed lines)");
                break;
            }
        }

        if (diffLines == 0)
        {
            sb.AppendLine("(No textual differences detected)");
        }
        return sb.ToString();
    }
}
