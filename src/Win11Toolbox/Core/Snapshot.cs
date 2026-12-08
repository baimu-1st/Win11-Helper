using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Win11Toolbox.Core;

public sealed class SnapValueEntry
{
    public string Hive { get; set; } = "HKCU";
    public string Path { get; set; } = "";
    public string? Name { get; set; }
    public bool KeyExisted { get; set; }
    public bool Existed { get; set; }
    public string Kind { get; set; } = "String";
    public string? Value { get; set; }
}

public sealed class SnapFileEntry
{
    public string Path { get; set; } = "";
    public bool Existed { get; set; }
    public string? MovedTo { get; set; }
}

public sealed class Snap
{
    public string Id { get; set; } = "";
    public string Time { get; set; } = "";
    public string Kind { get; set; } = "修改前";
    public string Note { get; set; } = "";
    public List<SnapValueEntry> Entries { get; set; } = new();
    public List<SnapFileEntry> Files { get; set; } = new();

    [JsonIgnore] public int Size => Entries.Count + Files.Count;
}

/// <summary>
/// 快照引擎：右键菜单与系统优化共用（需求 CM-15~21 / OP-S1）。
/// 只记录受影响的值与键存在性，恢复时逐条比对差异、只写有差异的项，不做全量覆盖。
/// 快照自身加密存 data\snapshots，最多 N 版（默认 100），超出淘汰最旧。
/// </summary>
public static class SnapshotEngine
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static Snap? Capture(string kind, IEnumerable<RegRef> refs, string note = "", IEnumerable<SnapFileEntry>? files = null)
    {
        try
        {
            var snap = new Snap
            {
                Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"),
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Kind = kind,
                Note = note
            };

            foreach (var r in refs)
            {
                var keyExists = Reg.Exists(r.Hive, r.Path);
                var v = Reg.Read(r.Hive, r.Path, r.Name);
                snap.Entries.Add(new SnapValueEntry
                {
                    Hive = r.Hive.ToString(),
                    Path = r.Path,
                    Name = r.Name,
                    KeyExisted = keyExists,
                    Existed = v.Existed,
                    Kind = v.Kind.ToString(),
                    Value = Pack(v.Kind, v.Value)
                });
            }

            if (files != null) snap.Files.AddRange(files);
            Save(snap);
            return snap;
        }
        catch (Exception ex)
        {
            Log.Error("snapshot.capture", kind, "生成快照", ex);
            return null;
        }
    }

    /// <summary>捕获整键：键是否存在 + 其下全部值（用于删键 / 改名前）。</summary>
    public static Snap? CaptureKey(string kind, Hive hive, string path, string note = "")
    {
        var refs = new List<RegRef>();
        var keyExists = Reg.Exists(hive, path);
        if (keyExists)
        {
            foreach (var name in Reg.ValueNames(hive, path))
                refs.Add(new RegRef(hive, path, name.Length == 0 ? null : name));
        }
        if (refs.Count == 0) refs.Add(new RegRef(hive, path, null));

        var snap = Capture(kind, refs, note);
        if (snap != null)
        {
            // 空键也必须记住「键本身存在」，恢复时才能重建
            foreach (var e in snap.Entries.Where(x => x.Path == path))
                e.KeyExisted = keyExists;
            Save(snap);
        }
        return snap;
    }

    /// <summary>
    /// 捕获整棵子树（键 + 所有子键 + 所有值）。删除「命令型右键菜单项」前必须用这个：
    /// 那类键下面还有 command 子键，只记值不记子键的话，恢复出来是个空壳。
    /// </summary>
    public static Snap? CaptureTree(string kind, Hive hive, string path, string note = "")
    {
        var refs = new List<RegRef>();
        Walk(hive, path, refs);
        return Capture(kind, refs, note);
    }

    private static void Walk(Hive hive, string path, List<RegRef> refs)
    {
        if (!Reg.Exists(hive, path))
        {
            refs.Add(new RegRef(hive, path, null));
            return;
        }

        var names = Reg.ValueNames(hive, path);
        // 空键也要记一条：恢复时靠它把「键存在但没有值」这个事实还原回去
        if (names.Length == 0) refs.Add(new RegRef(hive, path, null));
        foreach (var n in names)
            refs.Add(new RegRef(hive, path, n.Length == 0 ? null : n));

        foreach (var sub in Reg.SubKeyNames(hive, path))
            Walk(hive, $@"{path}\{sub}", refs);
    }

    /// <summary>把一棵子树展开成 RegRef 列表（手动快照聚合用）。</summary>
    public static List<RegRef> RefsOf(Hive hive, string path)
    {
        var refs = new List<RegRef>();
        Walk(hive, path, refs);
        return refs;
    }

    /// <summary>
    /// 删除一个版本：不抹文件，挪到 data\snapshots-trash\。与「发送到的屏蔽」同一策略 ——
    /// 本程序不删用户数据，只把它移出可见范围。
    /// </summary>
    public static (bool ok, string message) Delete(string id)
    {
        try
        {
            var path = Path.Combine(Paths.Snapshots, id + ".snap");
            if (!File.Exists(path)) return (false, "快照文件不存在：" + id);

            Paths.EnsureDir(Paths.SnapshotsTrash);
            var dest = Path.Combine(Paths.SnapshotsTrash, $"{id}.snap");
            if (File.Exists(dest)) dest = Path.Combine(Paths.SnapshotsTrash, $"{id}-{Paths.Stamp()}.snap");
            File.Move(path, dest);

            Log.Info("snapshot.delete", id, "版本移入回收目录", Paths.Relative(dest));
            return (true, $"已移入 {Paths.Relative(Paths.SnapshotsTrash)}，需要时可直接拷回 snapshots 目录");
        }
        catch (Exception ex)
        {
            Log.Error("snapshot.delete", id, "删除快照", ex);
            return (false, ex.Message);
        }
    }

    public static List<Snap> List()    {
        var result = new List<Snap>();
        try
        {
            if (!Directory.Exists(Paths.Snapshots)) return result;
            foreach (var file in Directory.GetFiles(Paths.Snapshots, "*.snap"))
            {
                var text = SecureStore.LoadText(file, out _);
                if (text == null) continue;
                try
                {
                    var s = JsonSerializer.Deserialize<Snap>(text, JsonOpts);
                    if (s != null)
                    {
                        s.Id = Path.GetFileNameWithoutExtension(file);
                        result.Add(s);
                    }
                }
                catch { /* 单个快照坏了不影响其它版本 */ }
            }
        }
        catch (Exception ex)
        {
            Log.Error("snapshot.list", Paths.Snapshots, "读取快照列表", ex);
        }
        return result.OrderByDescending(s => s.Id, StringComparer.Ordinal).ToList();
    }

    public static Snap? Get(string id)
    {
        try
        {
            var path = Path.Combine(Paths.Snapshots, id + ".snap");
            var text = SecureStore.LoadText(path, out _);
            if (text == null) return null;
            var s = JsonSerializer.Deserialize<Snap>(text, JsonOpts);
            if (s != null) s.Id = id;
            return s;
        }
        catch (Exception ex)
        {
            Log.Error("snapshot.get", id, "读取快照", ex);
            return null;
        }
    }

    /// <summary>恢复前先把现状存一份，避免恢复本身不可逆（CM-19）。</summary>
    public static (bool ok, string message) Restore(string id)
    {
        var snap = Get(id);
        if (snap == null) return (false, "快照不存在或已损坏");

        var current = new List<RegRef>();
        foreach (var e in snap.Entries)
            current.Add(new RegRef(Reg.ParseHive(e.Hive), e.Path, e.Name));
        Capture("恢复前", current, $"恢复 {id} 前的现状");

        int written = 0, failed = 0;

        foreach (var group in snap.Entries.GroupBy(e => (e.Hive, e.Path)))
        {
            var hive = Reg.ParseHive(group.Key.Hive);
            if (!Reg.Exists(hive, group.Key.Path) && group.Any(g => g.KeyExisted))
            {
                // 键已被删除：先建回空键，再逐个写值
                Reg.WriteDword(hive, group.Key.Path, "__w11_probe", 0);
                Reg.DeleteValue(hive, group.Key.Path, "__w11_probe");
            }

            foreach (var e in group)
            {
                var now = Reg.Read(hive, e.Path, e.Name);
                var targetKind = Enum.TryParse<RegistryValueKind>(e.Kind, out var k) ? k : RegistryValueKind.String;

                if (e.Existed)
                {
                    var unpacked = Unpack(targetKind, e.Value);
                    if (now.Existed && Equals(now.Value?.ToString(), unpacked?.ToString()) && now.Kind == targetKind)
                        continue; // 无差异，跳过
                    if (Reg.Write(hive, e.Path, e.Name, unpacked!, targetKind)) written++;
                    else failed++;
                }
                else if (now.Existed)
                {
                    if (Reg.DeleteValue(hive, e.Path, e.Name)) written++;
                    else failed++;
                }
            }
        }

        // 文件：被移动到备份目录的项，原路径不存在且备份还在时移回（不删除任何文件）
        foreach (var f in snap.Files.Where(f => f.MovedTo != null && f.Existed))
        {
            try
            {
                if (!File.Exists(f.Path) && File.Exists(f.MovedTo))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(f.Path)!);
                    File.Move(f.MovedTo!, f.Path);
                    written++;
                }
            }
            catch (Exception ex)
            {
                failed++;
                Log.Error("snapshot.restore-file", f.Path, "移回文件", ex);
            }
        }

        Log.Info("snapshot.restore", id, "恢复快照", $"written={written} failed={failed}");
        return (failed == 0, failed == 0 ? $"已恢复 {written} 项差异" : $"恢复完成，{written} 项成功 / {failed} 项失败（见日志）");
    }

    public static void Save(Snap snap)
    {
        try
        {
            Paths.EnsureDir(Paths.Snapshots);
            var text = JsonSerializer.Serialize(snap, JsonOpts);
            var path = Path.Combine(Paths.Snapshots, snap.Id + ".snap");
            if (!SecureStore.SaveText(path, text, out var error))
                Log.Error("snapshot.save", path, "写入快照", error ?? "未知错误");
            else
                Log.Info("snapshot.save", snap.Id, $"保存快照（{snap.Kind}）", $"entries={snap.Entries.Count} files={snap.Files.Count}");

            Prune();
        }
        catch (Exception ex)
        {
            Log.Error("snapshot.save", snap.Id, "保存快照", ex);
        }
    }

    private static void Prune()
    {
        try
        {
            var max = Math.Clamp(AppConfig.I.ContextMenu.MaxVersions, 10, 500);
            var files = Directory.GetFiles(Paths.Snapshots, "*.snap")
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .ToList();

            foreach (var old in files.Skip(max))
            {
                // 快照淘汰时，其记录的 sendto-trash 目录一并清理（CM-7）——这里只动本程序自己的快照文件
                File.Delete(old);
                Log.Info("snapshot.prune", Path.GetFileName(old), "超出上限淘汰最旧快照", $"max={max}");
            }
        }
        catch (Exception ex)
        {
            Log.Error("snapshot.prune", Paths.Snapshots, "淘汰旧快照", ex);
        }
    }

    private static string? Pack(RegistryValueKind kind, object? value)
    {
        if (value == null) return null;
        return kind switch
        {
            RegistryValueKind.MultiString => JsonSerializer.Serialize((string[]?)value ?? Array.Empty<string>()),
            RegistryValueKind.Binary => Convert.ToBase64String((byte[]?)value ?? Array.Empty<byte>()),
            _ => value.ToString()
        };
    }

    private static object? Unpack(RegistryValueKind kind, string? value)
    {
        if (value == null) return kind == RegistryValueKind.String ? "" : null;
        try
        {
            return kind switch
            {
                RegistryValueKind.DWord => int.Parse(value),
                RegistryValueKind.QWord => long.Parse(value),
                RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(value) ?? Array.Empty<string>(),
                RegistryValueKind.Binary => Convert.FromBase64String(value),
                _ => value
            };
        }
        catch
        {
            return value;
        }
    }
}
