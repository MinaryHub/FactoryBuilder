using System.Security.Cryptography;
using System.Text.Json;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Management;

public sealed record ProjectVersionMeta
{
    /// <summary>프로젝트마다 1부터 하나씩 커지는 버전 번호.</summary>
    public int Number { get; init; }
    /// <summary>Baseline(처음) | Save(저장) | Restore(되돌림) | External(프로그램 밖에서 바뀜) | Imported(예전 스냅샷)</summary>
    public string Kind { get; init; } = "Save";
    /// <summary>사용자가 붙인 이름 (예: 출하 버전). 이름이 있으면 오래되어도 지우지 않는다.</summary>
    public string Name { get; init; } = "";
    public string Note { get; init; } = "";
    /// <summary>저장한 사람이 적은 이름. 확인된 신원이 아니므로 Actor(권한@주소)와 함께 보여 준다.</summary>
    public string Author { get; init; } = "";
    public string Actor { get; init; } = "";
    public DateTime CreatedAtUtc { get; init; }
    /// <summary>프로젝트 내용의 지문. 지금 도는 프로젝트가 어느 버전인지 찾는 데 쓴다.</summary>
    public string Revision { get; init; } = "";
    public int? RestoredFrom { get; init; }
    /// <summary>바로 앞 버전에서 바뀐 항목 수와 영역별 개수.</summary>
    public int ChangeCount { get; init; }
    public IReadOnlyDictionary<string, int> ChangedAreas { get; init; } = new Dictionary<string, int>();
}

/// <summary>
/// 프로젝트별 버전 이력. 저장할 때마다 번호가 붙은 버전이 하나씩 남고, 남은 버전은 고치지 않는다(이름·메모만 바꿀 수 있다).
/// 파일: versions/{프로젝트}/v000001.json 에 내용과 정보, index.json 에 목록. 목록이 깨지면 버전 파일에서 다시 만든다.
/// </summary>
public sealed class ProjectVersionStore
{
    /// <summary>이름이 없는 버전은 이 개수까지만 남긴다. 이름 붙인 버전, 첫 버전, 가장 최근 버전은 지우지 않는다.</summary>
    public int KeepUnnamed { get; init; } = 300;

    private readonly string _rootDir;
    private readonly ProjectSnapshotStore? _legacy;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, List<ProjectVersionMeta>> _cache = [];

    public ProjectVersionStore(string? dataDirectory, ProjectSnapshotStore? legacy = null)
    {
        _rootDir = Path.Combine(string.IsNullOrWhiteSpace(dataDirectory) ? Path.Combine(Path.GetTempPath(), "FactoryBuilderVersions") : dataDirectory, "versions");
        _legacy = legacy;
    }

    public static string RevisionOf(EquipmentProject project) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(project, EquipmentProject.JsonOptions)))[..16];

    /// <summary>최근 버전이 앞에 오는 목록.</summary>
    public IReadOnlyList<ProjectVersionMeta> List(string projectKey)
    {
        lock (_sync) return Enumerable.Reverse(Index(projectKey)).ToList();
    }

    public ProjectVersionMeta? Latest(string projectKey)
    {
        lock (_sync) return Index(projectKey).LastOrDefault();
    }

    public (ProjectVersionMeta Meta, EquipmentProject Project)? Load(string projectKey, int number)
    {
        lock (_sync)
        {
            var meta = Index(projectKey).Find(v => v.Number == number);
            return meta is not null && ReadFile(PathOf(projectKey, number)) is { Project: { } project } ? (meta, project.Normalize()) : null;
        }
    }

    /// <summary>
    /// 지금 내용을 새 버전으로 남긴다. 가장 최근 버전과 내용이 같으면 새로 만들지 않고 그 버전을 돌려준다.
    /// </summary>
    public ProjectVersionMeta Record(string projectKey, EquipmentProject project, string kind = "Save", string note = "", string author = "", string actor = "", int? restoredFrom = null)
    {
        lock (_sync)
        {
            var index = Index(projectKey);
            if (index.Count == 0) ImportLegacy(projectKey, project.Equipment.Id, index);
            var revision = RevisionOf(project);
            var last = index.LastOrDefault();
            if (last?.Revision == revision)
            {
                return note.Length > 0 && last.Note.Length == 0 ? Replace(projectKey, index, last with { Note = Clip(note, 500) }) : last;
            }

            IReadOnlyList<SemanticDiffChange> changes = [];
            if (last is not null && ReadFile(PathOf(projectKey, last.Number))?.Project is { } previous)
            {
                changes = ProjectVersionDiffEngine.CompareItems(previous.Normalize(), project);
            }
            return Append(projectKey, index, project, new ProjectVersionMeta
            {
                Kind = last is null ? "Baseline" : kind,
                Note = Clip(note, 500),
                Author = Clip(author, 40),
                Actor = actor,
                CreatedAtUtc = DateTime.UtcNow,
                Revision = revision,
                RestoredFrom = restoredFrom,
                ChangeCount = changes.Count,
                ChangedAreas = changes.GroupBy(c => c.Area).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count())
            });
        }
    }

    /// <summary>버전의 이름과 메모를 바꾼다. null이면 그대로 둔다.</summary>
    public ProjectVersionMeta? Describe(string projectKey, int number, string? name, string? note)
    {
        lock (_sync)
        {
            var index = Index(projectKey);
            var meta = index.Find(v => v.Number == number);
            return meta is null ? null : Replace(projectKey, index, meta with { Name = name is null ? meta.Name : Clip(name, 60), Note = note is null ? meta.Note : Clip(note, 500) });
        }
    }

    private ProjectVersionMeta Append(string projectKey, List<ProjectVersionMeta> index, EquipmentProject project, ProjectVersionMeta meta)
    {
        meta = meta with { Number = (index.LastOrDefault()?.Number ?? 0) + 1 };
        // 내용을 먼저 쓴다. 목록을 쓰기 전에 꺼지면 다음에 목록을 읽을 때 버전 파일에서 찾아 넣는다.
        AtomicFile.WriteAllText(PathOf(projectKey, meta.Number), JsonSerializer.Serialize(new VersionFile(meta, project), EquipmentProject.JsonOptions));
        index.Add(meta);

        var unnamed = index.Where(v => v.Name.Length == 0 && v.Number != index[0].Number && v.Number != meta.Number).ToList();
        foreach (var old in unnamed.Take(unnamed.Count + 1 - KeepUnnamed))
        {
            File.Delete(PathOf(projectKey, old.Number));
            index.Remove(old);
        }
        WriteIndex(projectKey, index);
        return meta;
    }

    private ProjectVersionMeta Replace(string projectKey, List<ProjectVersionMeta> index, ProjectVersionMeta meta)
    {
        var path = PathOf(projectKey, meta.Number);
        if (ReadFile(path) is { Project: { } project }) AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new VersionFile(meta, project), EquipmentProject.JsonOptions));
        index[index.FindIndex(v => v.Number == meta.Number)] = meta;
        WriteIndex(projectKey, index);
        return meta;
    }

    private void ImportLegacy(string projectKey, string equipmentId, List<ProjectVersionMeta> index)
    {
        if (_legacy is null) return;
        foreach (var old in _legacy.ListSnapshots(equipmentId).OrderBy(s => s.CreatedAtUtc))
        {
            if (_legacy.LoadSnapshot(equipmentId, old.SnapshotId) is not { } snapshot) continue;
            var project = snapshot.Project.Normalize();
            Append(projectKey, index, project, new ProjectVersionMeta
            {
                Kind = "Imported",
                Name = old.AuthorRole == "System" ? "" : Clip(old.Label, 60),
                Note = "예전 스냅샷에서 가져옴",
                Actor = old.AuthorRole,
                CreatedAtUtc = old.CreatedAtUtc,
                Revision = RevisionOf(project)
            });
        }
    }

    private List<ProjectVersionMeta> Index(string projectKey)
    {
        var dir = DirOf(projectKey);
        if (_cache.TryGetValue(dir, out var cached)) return cached;
        List<ProjectVersionMeta> index = [];
        if (Directory.Exists(dir))
        {
            try
            {
                index = JsonSerializer.Deserialize<List<ProjectVersionMeta>>(File.ReadAllText(Path.Combine(dir, "index.json")), EquipmentProject.JsonOptions) ?? [];
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // 목록이 없거나 깨졌다. 아래에서 버전 파일로 다시 채운다.
            }
            var known = index.Select(v => PathOf(projectKey, v.Number)).ToHashSet();
            var files = Directory.GetFiles(dir, "v*.json").ToHashSet();
            index.RemoveAll(v => !files.Contains(PathOf(projectKey, v.Number)));
            index.AddRange(files.Except(known).Select(ReadFile).OfType<VersionFile>().Where(f => f.Meta is not null).Select(f => f.Meta));
            index = index.OrderBy(v => v.Number).ToList();
        }
        return _cache[dir] = index;
    }

    private void WriteIndex(string projectKey, List<ProjectVersionMeta> index) =>
        AtomicFile.WriteAllText(Path.Combine(DirOf(projectKey), "index.json"), JsonSerializer.Serialize(index, EquipmentProject.JsonOptions));

    private static VersionFile? ReadFile(string path)
    {
        try { return JsonSerializer.Deserialize<VersionFile>(File.ReadAllText(path), EquipmentProject.JsonOptions); }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    private string DirOf(string projectKey) => Path.Combine(_rootDir, new string(projectKey.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray()));
    private string PathOf(string projectKey, int number) => Path.Combine(DirOf(projectKey), $"v{number:D6}.json");
    private static string Clip(string text, int max) => text.Trim() is var t && t.Length > max ? t[..max] : t;

    private sealed record VersionFile(ProjectVersionMeta Meta, EquipmentProject Project);
}
