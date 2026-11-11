using System.Text;
using System.Text.Json;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Management;

public sealed record ProjectSnapshotMeta(
    string SnapshotId,
    string EquipmentId,
    string Label,
    string AuthorRole,
    DateTime CreatedAtUtc);

public sealed record SemanticDiffChange(
    string Category,      // Teaching | Recipe | Interlock | FSM | Driver | IO
    string ChangeType,    // Added | Modified | Removed
    string Path,
    string BeforeValue,
    string AfterValue);

public sealed record ProjectDiffReport(
    string BaselineLabel,
    string TargetLabel,
    int TotalChanges,
    IReadOnlyList<SemanticDiffChange> SemanticChanges,
    string UnifiedDiffText);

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

public static class ProjectVersionDiffEngine
{
    public static ProjectDiffReport Compare(
        EquipmentProject baseline,
        EquipmentProject target,
        string baselineLabel = "Baseline",
        string targetLabel = "Current Working Copy")
    {
        var changes = new List<SemanticDiffChange>();

        // 1. Compare Axis Teaching Positions
        var baseAxes = baseline.Axes.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var targAxes = target.Axes.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (axId, tAx) in targAxes)
        {
            if (!baseAxes.TryGetValue(axId, out var bAx))
            {
                changes.Add(new("Teaching", "Added", axId, "-", $"{tAx.Positions.Count} positions"));
                continue;
            }

            var bPosMap = bAx.Positions.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var tPosMap = tAx.Positions.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var (pId, tp) in tPosMap)
            {
                if (!bPosMap.TryGetValue(pId, out var bp))
                {
                    changes.Add(new("Teaching", "Added", $"{axId}.{pId}", "-", $"Target={tp.Target}{tAx.Unit}, Vel={tp.Velocity}"));
                }
                else if (Math.Abs(bp.Target - tp.Target) > 1e-6 || Math.Abs(bp.Velocity - tp.Velocity) > 1e-6)
                {
                    changes.Add(new(
                        "Teaching",
                        "Modified",
                        $"{axId}.{pId}",
                        $"Target={bp.Target}{bAx.Unit}, Vel={bp.Velocity}",
                        $"Target={tp.Target}{tAx.Unit}, Vel={tp.Velocity}"));
                }
            }
            foreach (var (pId, bp) in bPosMap)
            {
                if (!tPosMap.ContainsKey(pId))
                {
                    changes.Add(new("Teaching", "Removed", $"{axId}.{pId}", $"Target={bp.Target}{bAx.Unit}", "-"));
                }
            }
        }

        // 2. Compare Recipes
        var bRcps = baseline.Recipes.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var tRcps = target.Recipes.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (rId, tr) in tRcps)
        {
            if (!bRcps.TryGetValue(rId, out var br))
            {
                changes.Add(new("Recipe", "Added", rId, "-", tr.Name));
                continue;
            }
            foreach (var (k, tv) in tr.Parameters)
            {
                if (!br.Parameters.TryGetValue(k, out var bv))
                {
                    changes.Add(new("Recipe", "Added", $"{rId}.{k}", "-", $"{tv}"));
                }
                else if (Math.Abs(bv - tv) > 1e-6)
                {
                    changes.Add(new("Recipe", "Modified", $"{rId}.{k}", $"{bv}", $"{tv}"));
                }
            }
        }

        // 3. Compare Safety Interlocks
        var bIlks = baseline.Interlocks.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        var tIlks = target.Interlocks.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, ti) in tIlks)
        {
            if (!bIlks.TryGetValue(id, out var bi))
            {
                changes.Add(new("Interlock", "Added", id, "-", $"{ti.TargetDeviceOrAxis} [{ti.GuardExpression}]"));
            }
            else if (bi.GuardExpression != ti.GuardExpression || bi.TargetDeviceOrAxis != ti.TargetDeviceOrAxis || bi.EmergencyAbort != ti.EmergencyAbort)
            {
                changes.Add(new(
                    "Interlock",
                    "Modified",
                    id,
                    $"{bi.TargetDeviceOrAxis}: {bi.GuardExpression} (EStop={bi.EmergencyAbort})",
                    $"{ti.TargetDeviceOrAxis}: {ti.GuardExpression} (EStop={ti.EmergencyAbort})"));
            }
        }
        foreach (var (id, bi) in bIlks)
        {
            if (!tIlks.ContainsKey(id))
            {
                changes.Add(new("Interlock", "Removed", id, bi.GuardExpression, "-"));
            }
        }

        // 4. Compare Field Drivers
        var bDrvs = baseline.FieldDrivers.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        var tDrvs = target.FieldDrivers.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, td) in tDrvs)
        {
            if (!bDrvs.TryGetValue(id, out var bd))
            {
                changes.Add(new("Driver", "Added", id, "-", $"{td.Protocol} @ {td.Endpoint}"));
            }
            else if (bd.Protocol != td.Protocol || bd.Endpoint != td.Endpoint || bd.Enabled != td.Enabled || bd.UseLoopbackSimulation != td.UseLoopbackSimulation)
            {
                changes.Add(new(
                    "Driver",
                    "Modified",
                    id,
                    $"{bd.Protocol} @ {bd.Endpoint} (En={bd.Enabled}, Loop={bd.UseLoopbackSimulation})",
                    $"{td.Protocol} @ {td.Endpoint} (En={td.Enabled}, Loop={td.UseLoopbackSimulation})"));
            }
        }
        foreach (var (id, bd) in bDrvs)
        {
            if (!tDrvs.ContainsKey(id))
            {
                changes.Add(new("Driver", "Removed", id, $"{bd.Protocol} @ {bd.Endpoint}", "-"));
            }
        }

        // 5. Compare FSM Units & States
        var bUnits = baseline.Units.ToDictionary(u => u.Id, StringComparer.OrdinalIgnoreCase);
        var tUnits = target.Units.ToDictionary(u => u.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (uId, tu) in tUnits)
        {
            if (!bUnits.TryGetValue(uId, out var bu))
            {
                changes.Add(new("FSM", "Added", uId, "-", $"{tu.States.Count} states"));
                continue;
            }
            var bStates = bu.States.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            var tStates = tu.States.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var (sId, ts) in tStates)
            {
                if (!bStates.TryGetValue(sId, out var bs))
                {
                    changes.Add(new("FSM", "Added", $"{uId}.{sId}", "-", $"{ts.Action.Command}({ts.Action.Target})"));
                    continue;
                }
                if (bs.Action.Command != ts.Action.Command || bs.Action.Target != ts.Action.Target || bs.Action.Argument != ts.Action.Argument)
                {
                    changes.Add(new(
                        "FSM",
                        "Modified",
                        $"{uId}.{sId}.Action",
                        $"{bs.Action.Command}({bs.Action.Target}, {bs.Action.Argument})",
                        $"{ts.Action.Command}({ts.Action.Target}, {ts.Action.Argument})"));
                }
                if (bs.Action.ScriptPreview != ts.Action.ScriptPreview)
                {
                    changes.Add(new("FSM", "Modified", $"{uId}.{sId}.Script", $"Len={bs.Action.ScriptPreview.Length}", $"Len={ts.Action.ScriptPreview.Length}"));
                }
                var bTrSig = string.Join(";", bs.Transitions.Select(t => $"{t.ToStateId}:{t.Condition}"));
                var tTrSig = string.Join(";", ts.Transitions.Select(t => $"{t.ToStateId}:{t.Condition}"));
                if (bTrSig != tTrSig)
                {
                    changes.Add(new("FSM", "Modified", $"{uId}.{sId}.Transitions", bTrSig, tTrSig));
                }
            }
            foreach (var (sId, bs) in bStates)
            {
                if (!tStates.ContainsKey(sId))
                {
                    changes.Add(new("FSM", "Removed", $"{uId}.{sId}", bs.Name, "-"));
                }
            }
        }

        // 6. Compare IO Points
        if (baseline.IoPoints.Count != target.IoPoints.Count)
        {
            changes.Add(new("IO", "Modified", "IoPoints.Count", $"{baseline.IoPoints.Count}", $"{target.IoPoints.Count}"));
        }

        var unified = BuildCompactUnifiedDiff(
            JsonSerializer.Serialize(baseline, EquipmentProject.JsonOptions),
            JsonSerializer.Serialize(target, EquipmentProject.JsonOptions),
            baselineLabel,
            targetLabel);

        return new ProjectDiffReport(baselineLabel, targetLabel, changes.Count, changes, unified);
    }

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
