using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

public sealed class PathEntry
{
    public int Segment { get; init; }
    public string Raw { get; init; } = "";
    public string Expanded { get; set; } = "";
    public bool IsUser { get; init; }
    public string Status { get; set; } = "有效";
    public string Detail { get; set; } = "";
    public bool Locked { get; set; }
    public bool Exists { get; set; }

    public string Scope => IsUser ? "用户" : "系统";
}

public sealed class EnvVar
{
    public string Name { get; init; } = "";
    public string Value { get; set; } = "";
    public bool IsUser { get; init; }
    public int RefCount { get; set; }
    public string Status { get; set; } = "有效";
    public string Detail { get; set; } = "";
    public string Scope => IsUser ? "用户" : "系统";
}

public sealed class EnvChange
{
    public string Time { get; set; } = "";
    public string Entry { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Action { get; set; } = "";

    /// <summary>「用户」/「系统」。没有这个字段就无法知道该往哪一段 PATH 里放回去。</summary>
    public string Scope { get; set; } = "";

    /// <summary>原本在第几段（0 基）。恢复时按原位插回，越界就追加到末尾。</summary>
    public int Segment { get; set; } = -1;
}

/// <summary>
/// 环境变量后端（需求 9 章）：用户 / 系统 PATH 分开读写，写入前整段备份，
/// 判定只做本地存在性检查，不执行目录里的程序、不联网。
/// </summary>
public static class EnvService
{
    public const string UserEnvKey = "Environment";
    public const string SystemEnvKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    private static readonly string[] RequiredDirs =
    {
        @"C:\Windows",
        @"C:\Windows\System32",
        @"C:\Windows\System32\Wbem",
        @"C:\Windows\System32\WindowsPowerShell\v1.0",
        @"C:\Windows\System32\OpenSSH"
    };

    public static string ReadPath(bool user)
    {
        var v = user ? Reg.Read(Hive.HKCU, UserEnvKey, "Path") : Reg.Read(Hive.HKLM, SystemEnvKey, "Path");
        return v.Existed ? v.Value?.ToString() ?? "" : "";
    }

    public static List<PathEntry> ScanPath(bool user)
    {
        var raw = ReadPath(user);
        var parts = raw.Split(';');
        var result = new List<PathEntry>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < parts.Length; i++)
        {
            var seg = parts[i].Trim();
            if (seg.Length == 0) continue;

            var expanded = Sys.Expand(seg).Trim();
            var entry = new PathEntry { Segment = i, Raw = seg, Expanded = expanded, IsUser = user };

            if (Regex.IsMatch(seg, "%[^%]+%"))
            {
                entry.Status = "变量未定义";
                entry.Detail = "引用的变量当前不存在，展开后为空，实际不生效";
            }
            else if (seg.StartsWith('"') && seg.EndsWith('"') && seg.Length > 1)
            {
                entry.Status = "被引号包裹";
                entry.Detail = "引号不是路径的一部分，部分程序会解析失败";
                entry.Exists = Directory.Exists(expanded.Trim('"'));
            }
            else if (!Directory.Exists(expanded))
            {
                entry.Status = "路径不存在";
                entry.Detail = expanded;
            }
            else
            {
                entry.Exists = true;
                entry.Status = "有效";
                entry.Detail = "";
            }

            var norm = Normalize(expanded);
            if (norm.Length > 0)
            {
                if (seen.TryGetValue(norm, out var first))
                {
                    entry.Status = "重复";
                    entry.Detail = $"与第 {first + 1} 条重复";
                }
                else
                {
                    seen[norm] = i;
                }
            }

            entry.Locked = RequiredDirs.Any(d => string.Equals(Normalize(d), Normalize(expanded), StringComparison.OrdinalIgnoreCase));
            result.Add(entry);
        }

        return result;
    }

    public static string Normalize(string path)
        => (path ?? "").Trim().Trim('"').TrimEnd('\\').ToLowerInvariant();

    public static List<EnvVar> ScanVars()
    {
        var result = new List<EnvVar>();
        var paths = (ReadPath(true) + ";" + ReadPath(false)).ToUpperInvariant();

        void Add(Hive hive, string key, bool user)
        {
            foreach (var name in Reg.ValueNames(hive, key))
            {
                if (name.Length == 0 || name.StartsWith('=')) continue;
                var v = Reg.Read(hive, key, name);
                var value = v.Value?.ToString() ?? "";

                var item = new EnvVar { Name = name, Value = value, IsUser = user };

                var refs = Regex.Matches(paths, "%" + Regex.Escape(name.ToUpperInvariant()) + "%").Count;
                foreach (var other in new[] { true, false })
                {
                    foreach (var n2 in Reg.ValueNames(other ? Hive.HKCU : Hive.HKLM, other ? UserEnvKey : SystemEnvKey))
                    {
                        if (n2.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                        var v2 = Reg.Read(other ? Hive.HKCU : Hive.HKLM, other ? UserEnvKey : SystemEnvKey, n2).Value?.ToString() ?? "";
                        refs += Regex.Matches(v2.ToUpperInvariant(), "%" + Regex.Escape(name.ToUpperInvariant()) + "%").Count;
                    }
                }
                item.RefCount = refs;

                if (Regex.IsMatch(value, "%[^%]+%"))
                {
                    item.Status = "未定义";
                    item.Detail = "值里引用了当前不存在的变量";
                }
                else if (value.Contains(':') && !value.Contains('%') && value.Length > 2 &&
                         (value[1] == ':' || value.StartsWith("\\\\")) && !Directory.Exists(value) && !File.Exists(value))
                {
                    item.Status = "路径不存在";
                    item.Detail = value;
                }
                else
                {
                    item.Status = "有效";
                }

                result.Add(item);
            }
        }

        Add(Hive.HKCU, UserEnvKey, true);
        Add(Hive.HKLM, SystemEnvKey, false);

        return result.OrderBy(v => v.Name).ToList();
    }

    // ---------------- 写入 ----------------

    public static (bool ok, string message) WritePath(bool user, string value, string reason)
    {
        try
        {
            BackupPath(user);

            bool ok;
            if (user)
            {
                ok = Reg.Write(Hive.HKCU, UserEnvKey, "Path", value, RegistryValueKind.ExpandString);
            }
            else if (Elevation.IsAdmin())
            {
                ok = Reg.Write(Hive.HKLM, SystemEnvKey, "Path", value, RegistryValueKind.ExpandString);
            }
            else
            {
                var res = Elevation.Run("env-system", new Dictionary<string, string>
                {
                    ["name"] = "Path",
                    ["value"] = value
                });
                ok = res.Ok;
                if (!ok) return (false, res.Message);
            }

            if (!ok) return (false, "写入失败，见日志");

            Sys.BroadcastSettingChange();
            Log.Info("env.write", user ? "用户 PATH" : "系统 PATH", reason, $"length={value.Length}");
            return (true, "已写入（新开的程序才能读到新值）");
        }
        catch (Exception ex)
        {
            Log.Error("env.write", user ? "用户 PATH" : "系统 PATH", reason, ex);
            return (false, ex.Message);
        }
    }

    public static (bool ok, string message) WriteVar(bool user, string name, string value)
    {
        try
        {
            if (user)
            {
                var ok = Reg.Write(Hive.HKCU, UserEnvKey, name, value, RegistryValueKind.ExpandString);
                if (!ok) return (false, "写入失败，见日志");
            }
            else if (Elevation.IsAdmin())
            {
                var ok = Reg.Write(Hive.HKLM, SystemEnvKey, name, value, RegistryValueKind.ExpandString);
                if (!ok) return (false, "写入失败，见日志");
            }
            else
            {
                var res = Elevation.Run("env-system", new Dictionary<string, string> { ["name"] = name, ["value"] = value });
                if (!res.Ok) return (false, res.Message);
            }

            Sys.BroadcastSettingChange();
            Log.Info("env.var", name, "写入变量", $"user={user} length={value.Length}");
            return (true, "已写入");
        }
        catch (Exception ex)
        {
            Log.Error("env.var", name, "写入变量", ex);
            return (false, ex.Message);
        }
    }

    /// <summary>整段备份为明文，便于手工比对（需求 11.1）。</summary>
    public static string? BackupPath(bool user)
    {
        try
        {
            Paths.EnsureDir(Paths.EnvBackup);
            var file = Path.Combine(Paths.EnvBackup,
                $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{(user ? "user" : "system")}.path");
            File.WriteAllText(file, ReadPath(user), new UTF8Encoding(false));
            Log.Info("env.backup", Paths.Relative(file), "整段备份 PATH", $"user={user}");
            PruneBackups();
            return file;
        }
        catch (Exception ex)
        {
            Log.Error("env.backup", "env-backup", "备份 PATH", ex);
            return null;
        }
    }

    public static List<string> Backups()
    {
        try
        {
            if (!Directory.Exists(Paths.EnvBackup)) return new List<string>();
            return Directory.GetFiles(Paths.EnvBackup, "*.path").OrderByDescending(f => f).ToList();
        }
        catch { return new List<string>(); }
    }

    public static (bool ok, string message) RestoreBackup(string file)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(file);
            bool user = name.EndsWith("-user", StringComparison.OrdinalIgnoreCase);
            var value = File.ReadAllText(file);

            BackupPath(user);
            var res = WritePath(user, value, $"回滚 {name}");
            return res.ok ? (true, $"已把{(user ? "用户" : "系统")} PATH 回滚到 {name}") : (false, res.message);
        }
        catch (Exception ex)
        {
            Log.Error("env.restore", file, "回滚 PATH", ex);
            return (false, ex.Message);
        }
    }

    private static void PruneBackups()
    {
        try
        {
            var keep = Math.Clamp(AppConfig.I.Environment.BackupCount, 5, 100);
            foreach (var old in Backups().Skip(keep))
            {
                File.Delete(old);
                Log.Info("env.backup", Path.GetFileName(old), "超出保留份数淘汰", $"keep={keep}");
            }
        }
        catch { }
    }

    public static void RecordChange(EnvChange change)
    {
        try
        {
            List<EnvChange> list;
            var text = SecureStore.LoadText(Paths.EnvChanges, out _);
            if (text != null)
                list = JsonSerializer.Deserialize<List<EnvChange>>(text) ?? new List<EnvChange>();
            else
                list = new List<EnvChange>();

            list.Add(change);
            if (list.Count > 200) list = list.Skip(list.Count - 200).ToList();
            SecureStore.SaveText(Paths.EnvChanges, JsonSerializer.Serialize(list), out _);
        }
        catch (Exception ex)
        {
            Log.Error("env.changes", Paths.Relative(Paths.EnvChanges), "写清理记录", ex);
        }
    }

    public static List<EnvChange> Changes()
    {
        try
        {
            var text = SecureStore.LoadText(Paths.EnvChanges, out _);
            return text == null ? new List<EnvChange>() : JsonSerializer.Deserialize<List<EnvChange>>(text) ?? new List<EnvChange>();
        }
        catch { return new List<EnvChange>(); }
    }

    /// <summary>
    /// 把一条清理记录里的路径放回原 PATH（按原位置插回；越界则追加末尾）。
    /// 写前照例整段备份；已在 PATH 里则不重复添加，直接如实告知。
    /// </summary>
    public static (bool ok, string message) RestoreChange(EnvChange change)
    {
        if (string.IsNullOrWhiteSpace(change.Entry))
            return (false, "这条记录没有可恢复的路径");

        bool user = change.Scope == "用户";
        var raw = ReadPath(user);
        var parts = raw.Split(';').Where(p => p.Trim().Length > 0).ToList();

        if (parts.Any(p => Normalize(Sys.Expand(p)) == Normalize(Sys.Expand(change.Entry))))
            return (false, "该路径已经在 PATH 里，无需恢复");

        if (change.Segment >= 0 && change.Segment <= parts.Count) parts.Insert(change.Segment, change.Entry);
        else parts.Add(change.Entry);

        var res = WritePath(user, string.Join(";", parts), "恢复清理记录");
        if (res.ok)
            Log.Info("env.restore-change", change.Entry, "恢复清理记录", $"scope={(user ? "用户" : "系统")} segment={change.Segment}");

        return res;
    }
}

public sealed class EnvironmentModule : ModuleBase
{
    private List<PathEntry> _path = new();
    private List<EnvVar> _vars = new();
    private string _tab = "path";
    private string _filter = "all";
    private string _search = "";
    private ScrollViewer? _root;
    private StackPanel? _page;
    private StackPanel? _pathHost;

    public override string Id => "env";
    public override string Title => "环境变量";
    public override string Desc => "找出 PATH 里已失效、重复、引用坏变量的路径";
    public override string Glyph => "\uE7B8";
    public override bool NeedsElevation => true;

    public override string Stat
    {
        get
        {
            if (_path.Count == 0) return "未扫描";
            var bad = _path.Count(p => p.Status is "路径不存在" or "变量未定义");
            var dup = _path.Count(p => p.Status == "重复");
            return $"{_path.Count} 条路径 · {bad} 条失效 · {dup} 条重复";
        }
    }

    public override string StatusText
    {
        get
        {
            if (_tab != "path") return $"变量 {_vars.Count} 个";
            var bad = _path.Count(p => p.Status is "路径不存在" or "变量未定义" or "重复" or "被引号包裹");
            return $"PATH 共 {_path.Count} 条 · 异常 {bad} 条";
        }
    }

    // 页面右上角已有「重新扫描」，不再重复
    public override IEnumerable<NavAction> NavActions => Array.Empty<NavAction>();

    protected override FrameworkElement CreateView()
    {
        _page = Ui.Page();
        _root = Ui.Scroll(_page);
        Render();
        return _root;
    }

    public override void OnEnter()
    {
        Scan();
        Render();
    }

    public override void Refresh() => Render();

    /// <summary>每次进入回到初始展示：回「PATH 体检」Tab，清筛选与搜索，滚回顶部（v0.3 反馈）。</summary>
    public override void ResetOnEnter()
    {
        _tab = "path";
        _filter = "all";
        _search = "";
        _root?.ScrollToTop();
    }

    private void Scan()
    {
        try
        {
            _path = EnvService.ScanPath(true).Concat(EnvService.ScanPath(false)).ToList();
            _vars = EnvService.ScanVars();
        }
        catch (Exception ex)
        {
            Log.Error("env.scan", "environment", "扫描环境变量", ex);
            Dialog.Info("扫描失败", ex.Message);
        }
    }

    private void Render()
    {
        if (_page == null) return;
        _page.Children.Clear();
        _pathHost = null;

        var headRight = Ui.H(8);
        headRight.Children.Add(Ui.Btn("复制 PATH", CopyPath, "Btn"));
        headRight.Children.Add(Ui.Btn("重新扫描", () => { Scan(); Render(); }, "Btn"));
        _page.Children.Add(Ui.PageHead("环境变量",
            "只做本地存在性检查，不执行目录里的任何程序。每次修改前整段备份，回滚以整段为单位。", headRight));

        _page.Children.Add(BuildTabs());
        _page.Children.Add(TabHint());

        if (_tab == "path") BuildPathTab();
        else if (_tab == "vars") BuildVarsTab();
        else BuildBackupTab();
    }

    /// <summary>两个 Tab 名字都像「看环境变量」，这里一句话说清分工，避免用户不知道该点哪个。</summary>
    private FrameworkElement TabHint()
    {
        var text = _tab switch
        {
            "vars" => "全部变量 = 用户与系统里所有环境变量（含 PATH 以外的），用来查阅和改值；它不判断某段路径有没有问题。",
            "backup" => "每次写 PATH 前都会整段备份；清理记录里的每一条都能一键放回原来的位置。",
            _ => "PATH 体检 = 只针对 PATH 这一条变量：拆成一段段，逐条查「目录是否存在 / 是否重复 / 引用的变量有没有定义」，并可增删改。"
        };
        return Ui.Text(text, 11.5, "Text3", null, true).WithMargin(0, 2, 0, 10);
    }

    private FrameworkElement BuildTabs()
    {
        var tabs = Ui.H(6);
        tabs.Margin = new Thickness(0, 0, 0, 6);
        // 切子标签时把搜索词与筛选清掉：搜索框只存在于「PATH 体检」这一屏，
        // 带着旧关键词切到别的屏会让人误以为数据没了（与右键菜单模块同一处理）。
        void Add(string id, string label) => tabs.Children.Add(Ui.Btn(label, () =>
        {
            if (_tab != id) { _search = ""; _filter = "all"; }
            _tab = id;
            Render();
        }, _tab == id ? "BtnPrimary" : "Btn"));
        Add("path", $"PATH 体检 {_path.Count}");
        Add("vars", $"全部变量 {_vars.Count}");
        Add("backup", $"备份与记录 {EnvService.Backups().Count}");
        return tabs;
    }

    private void BuildPathTab()
    {
        if (_page == null) return;

        var tools = Ui.H(10);
        tools.Margin = new Thickness(0, 0, 0, 8);

        var search = Ui.Search("搜索路径", 200, t => { _search = t; RenderPathRows(); }, _search);
        tools.Children.Add(search);

        var filters = Ui.H(4);
        void AddFilter(string id, string label, int count)
            => filters.Children.Add(Ui.Btn($"{label} {count}", () => { _filter = id; Render(); }, _filter == id ? "BtnPrimary" : "Btn"));
        AddFilter("all", "全部", _path.Count);
        AddFilter("bad", "失效", _path.Count(p => p.Status is "路径不存在" or "变量未定义"));
        AddFilter("dup", "重复", _path.Count(p => p.Status == "重复"));
        AddFilter("undef", "变量未定义", _path.Count(p => p.Status == "变量未定义"));
        tools.Children.Add(filters);

        var actions = Ui.H(6);
        actions.Children.Add(Ui.Btn("新增路径", AddPath, "BtnMini"));
        actions.Children.Add(Ui.Btn("清理失效项", CleanInvalid, "BtnMini"));
        tools.Children.Add(actions);

        _page.Children.Add(tools);

        _pathHost = Ui.V(0);
        _page.Children.Add(_pathHost);
        RenderPathRows();
    }

    /// <summary>只重建列表部分：搜索输入时不夺焦。</summary>
    private void RenderPathRows()
    {
        if (_pathHost == null) return;
        _pathHost.Children.Clear();

        foreach (var scope in new[] { true, false })
        {
            var list = _path.Where(p => p.IsUser == scope && Matches(p)).ToList();
            if (list.Count == 0) continue;

            _pathHost.Children.Add(Ui.GroupHeader(scope ? "用户 PATH" : "系统 PATH",
                $"{list.Count} 条 · 失效 {list.Count(p => p.Status is "路径不存在" or "变量未定义")}"));

            var box = Ui.V(0);
            foreach (var entry in list) box.Children.Add(BuildPathRow(entry));
            _pathHost.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
        }

        if (!_path.Any(Matches))
            _pathHost.Children.Add(Ui.Empty("当前筛选下没有条目"));

        var note = Ui.Text("系统必需项（Windows / System32 / Wbem / PowerShell / OpenSSH）锁定，不允许移除。", 11.5, "Text3", null, true);
        note.Margin = new Thickness(2, 14, 0, 0);
        _pathHost.Children.Add(note);
    }

    private bool Matches(PathEntry p)
    {
        if (_filter == "bad" && p.Status is not ("路径不存在" or "变量未定义")) return false;
        if (_filter == "dup" && p.Status != "重复") return false;
        if (_filter == "undef" && p.Status != "变量未定义") return false;
        if (_search.Length == 0) return true;
        return p.Raw.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || p.Expanded.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private FrameworkElement BuildPathRow(PathEntry entry)
    {
        var g = new Grid { Margin = new Thickness(16, 8, 16, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var idx = Ui.Text((entry.Segment + 1).ToString(), 11.5, "Text3");
        g.Children.Add(idx);

        var text = Ui.V(2);
        var line = Ui.H(8);
        line.Children.Add(Ui.Text(entry.Raw, 12.5, entry.Status == "有效" ? "Text" : "Text2"));
        var (color, bg) = entry.Status switch
        {
            "有效" => ("Green", "Surface2"),
            "路径不存在" => ("Red", "RedDim"),
            "重复" => ("Amber", "Surface2"),
            _ => ("Amber", "Surface2")
        };
        line.Children.Add(Ui.Tag(entry.Status, color, bg));
        line.Children.Add(Ui.Tag(entry.Scope, "Text3", "Surface2"));
        if (entry.Locked) line.Children.Add(Ui.Tag("必需项", "Text3", "Surface2"));
        text.Children.Add(line);

        if (entry.Detail.Length > 0)
            text.Children.Add(Ui.Text(entry.Detail, 11, entry.Status == "路径不存在" ? "Red" : "Text3", null, true));

        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        var btns = Ui.H(4);
        btns.Children.Add(Ui.Btn("定位", () =>
        {
            if (entry.Exists) Sys.OpenFolder(entry.Expanded);
            else Dialog.Info("路径不存在", entry.Expanded.Length > 0 ? entry.Expanded : entry.Raw);
        }, "BtnMini"));
        btns.Children.Add(Ui.Btn("编辑", () => EditPath(entry), "BtnMini"));
        if (!entry.Locked)
        {
            btns.Children.Add(Ui.Btn("移除", () => RemovePath(entry), "BtnMini"));
        }
        Grid.SetColumn(btns, 2);
        btns.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(btns);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }

    private void EditPath(PathEntry entry)
    {
        var input = Dialog.Prompt("编辑路径条目",
            "只改这一条，不改变它在列表里的位置；写入范围（用户 / 系统）保持不变。",
            entry.Raw, "按输入原样写入，不展开 %VAR%。");
        if (input == null) return;

        var value = input.Trim();
        if (value.Length == 0) return;

        if (_path.Any(p => p.Segment != entry.Segment || p.IsUser != entry.IsUser)
            && _path.Any(p => EnvService.Normalize(p.Expanded) == EnvService.Normalize(Sys.Expand(value))
                              && !(p.Segment == entry.Segment && p.IsUser == entry.IsUser)))
        {
            Dialog.Info("未保存", "这条路径已在列表里，重复不会提速。");
            return;
        }

        var raw = EnvService.ReadPath(entry.IsUser);
        var parts = raw.Split(';').ToList();
        if (entry.Segment < 0 || entry.Segment >= parts.Count) return;
        parts[entry.Segment] = value;

        var res = EnvService.WritePath(entry.IsUser, string.Join(";", parts), $"编辑第 {entry.Segment + 1} 条");
        if (!res.ok) Dialog.Info("未生效", res.message);
        else Status.Set("已修改该条路径");

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void RemovePath(PathEntry entry)
    {
        if (entry.Locked)
        {
            Dialog.Info("必需项", "这一条属于系统必需路径，不允许移除。");
            return;
        }

        if (!Dialog.Confirm("移除路径条目", $"从{(entry.IsUser ? "用户" : "系统")} PATH 移除：\n{entry.Raw}", "移除", true,
                "写入前会整段备份，可从「备份与记录」回滚。")) return;

        var raw = EnvService.ReadPath(entry.IsUser);
        var parts = raw.Split(';').ToList();
        parts.RemoveAt(entry.Segment);

        var res = EnvService.WritePath(entry.IsUser, string.Join(";", parts), $"移除第 {entry.Segment + 1} 条");
        if (!res.ok) Dialog.Info("未生效", res.message);
        else
        {
            EnvService.RecordChange(new EnvChange
            {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Entry = entry.Raw,
                Reason = entry.Status,
                Action = "已移除（有备份）",
                Scope = entry.IsUser ? "用户" : "系统",
                Segment = entry.Segment
            });
            Status.Set("已移除该条路径");
        }

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void AddPath()
    {
        var input = Dialog.Prompt("新增路径", "填完整路径，按输入原样写入，不展开 %VAR%。", "", "追加在该段末尾，不改其它条目顺序。");
        if (input == null) return;
        var value = input.Trim();
        if (value.Length == 0) return;

        if (_path.Any(p => EnvService.Normalize(p.Expanded) == EnvService.Normalize(Sys.Expand(value))))
        {
            Dialog.Info("未添加", "这条路径已在列表里，重复不会提速。");
            return;
        }

        var choice = Dialog.Choose("写入哪一段", "用户 PATH 只影响当前账户；系统 PATH 对所有用户生效，需要提权。",
            ("用户 PATH", "写 HKCU\\Environment，不需要管理员。"),
            ("系统 PATH", "写 HKLM 系统环境变量，会触发 UAC。"));
        if (choice < 0) return;

        bool user = choice == 0;
        var raw = EnvService.ReadPath(user);
        var newValue = raw.Length == 0 ? value : raw.TrimEnd(';') + ";" + value;

        var res = EnvService.WritePath(user, newValue, "新增路径");
        if (!res.ok) Dialog.Info("未生效", res.message);
        else Status.Set("已新增路径");

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void CleanInvalid()
    {
        var targets = _path.Where(p => !p.Locked && p.Status == "路径不存在").ToList();
        if (targets.Count == 0)
        {
            Dialog.Info("没有可清理项", "当前没有「路径不存在」的条目。");
            return;
        }

        if (!Dialog.Confirm("清理失效项", $"将移除 {targets.Count} 条路径不存在的条目，跳过锁定项。写入前整段备份。", "清理", true)) return;

        int removed = 0;
        foreach (var user in new[] { true, false })
        {
            var mine = targets.Where(t => t.IsUser == user).OrderByDescending(t => t.Segment).ToList();
            if (mine.Count == 0) continue;

            var parts = EnvService.ReadPath(user).Split(';').ToList();
            foreach (var t in mine)
            {
                if (t.Segment < parts.Count)
                {
                    parts.RemoveAt(t.Segment);
                    removed++;
                    EnvService.RecordChange(new EnvChange
                    {
                        Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Entry = t.Raw,
                        Reason = "路径不存在",
                        Action = "已清理（有备份）",
                        Scope = t.IsUser ? "用户" : "系统",
                        Segment = t.Segment
                    });
                }
            }
            EnvService.WritePath(user, string.Join(";", parts), "清理失效项");
        }

        Status.Set($"已清理 {removed} 条失效路径");
        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void CopyPath()
    {
        try
        {
            var text = "用户 PATH：" + Sys.NewLine + EnvService.ReadPath(true) + Sys.NewLine + Sys.NewLine +
                       "系统 PATH：" + Sys.NewLine + EnvService.ReadPath(false);
            Clipboard.SetText(text);
            Status.Set("已复制用户与系统 PATH");
            Log.Info("env.copy", "PATH", "复制两段 PATH", $"length={text.Length}");
        }
        catch (Exception ex)
        {
            Log.Error("env.copy", "PATH", "复制 PATH", ex);
            Dialog.Info("复制失败", ex.Message);
        }
    }

    private void BuildVarsTab()
    {
        if (_page == null) return;

        var tools = Ui.H(10);
        tools.Children.Add(Ui.Btn("新增变量", AddVar, "Btn"));
        tools.Children.Add(Ui.Text("Path / PATH 本身不在这里改，点该行的「去 PATH」跳转体检页。", 11.5, "Text3", null, true));
        tools.Margin = new Thickness(0, 0, 0, 8);
        _page.Children.Add(tools);

        var box = Ui.V(0);
        foreach (var v in _vars) box.Children.Add(BuildVarRow(v));
        _page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
    }

    private FrameworkElement BuildVarRow(EnvVar v)
    {
        var g = new Grid { Margin = new Thickness(16, 8, 16, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameBox = Ui.V(2);
        var nameLine = Ui.H(6);
        nameLine.Children.Add(Ui.Text(v.Name, 12.5, "Text"));
        nameLine.Children.Add(Ui.Tag(v.Scope, "Text3", "Surface2"));
        nameBox.Children.Add(nameLine);
        if (v.RefCount > 0) nameBox.Children.Add(Ui.Text($"被引用 {v.RefCount} 次", 11, "Text3"));
        g.Children.Add(nameBox);

        var value = Ui.V(2);
        value.Children.Add(Ui.Text(v.Value, 11.5, "Text2", null, true));
        if (v.Status != "有效") value.Children.Add(Ui.Text(v.Detail, 11, "Amber", null, true));
        Grid.SetColumn(value, 1);
        g.Children.Add(value);

        var btns = Ui.H(4);
        if (v.Name.Equals("Path", StringComparison.OrdinalIgnoreCase))
        {
            btns.Children.Add(Ui.Btn("去 PATH", () => { _tab = "path"; Render(); }, "BtnMini"));
        }
        else
        {
            btns.Children.Add(Ui.Btn("编辑", () => EditVar(v), "BtnMini"));
        }
        Grid.SetColumn(btns, 2);
        btns.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(btns);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }

    private void EditVar(EnvVar v)
    {
        var input = Dialog.Prompt($"编辑 {v.Name}", $"范围：{v.Scope}。改完立即重算 PATH 里引用它的条目。", v.Value);
        if (input == null) return;

        var res = EnvService.WriteVar(v.IsUser, v.Name, input);
        if (!res.ok) Dialog.Info("未生效", res.message);
        else Status.Set($"{v.Name} 已更新，PATH 状态已重算");

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void AddVar()
    {
        var name = Dialog.Prompt("新增变量", "名称需符合 [A-Za-z_][A-Za-z0-9_]*。");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();

        if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            Dialog.Info("名称不合法", "只能包含字母、数字与下划线，且不能以数字开头。");
            return;
        }

        var exists = _vars.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exists != null)
        {
            Dialog.Info("已存在", $"变量 {name} 已经存在，请直接编辑该行。");
            return;
        }

        var value = Dialog.Prompt($"新增 {name}", "变量值，可包含 %OTHER%。", "");
        if (value == null) return;

        var choice = Dialog.Choose("写入范围", "用户变量只影响当前账户；系统变量需要提权。",
            ("用户变量", "写 HKCU\\Environment"),
            ("系统变量", "写 HKLM，会触发 UAC"));
        if (choice < 0) return;

        var res = EnvService.WriteVar(choice == 0, name, value);
        if (!res.ok) Dialog.Info("未生效", res.message);
        else Status.Set($"已新增变量 {name}");

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void BuildBackupTab()
    {
        if (_page == null) return;

        var files = EnvService.Backups();
        if (files.Count == 0)
        {
            _page.Children.Add(Ui.Empty("还没有备份。每次修改 PATH 前会自动备份整段。"));
        }
        else
        {
            var box = Ui.V(0);
            foreach (var file in files)
            {
                var g = new Grid { Margin = new Thickness(16, 8, 16, 8) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var text = Ui.V(2);
                var name = Path.GetFileName(file);
                text.Children.Add(Ui.Text(name, 12.5, "Text"));
                try
                {
                    var value = File.ReadAllText(file);
                    text.Children.Add(Ui.Text($"{(name.Contains("-system") ? "系统" : "用户")} PATH · {value.Length} 字符 · {value.Split(';').Count(s => s.Trim().Length > 0)} 条",
                        11, "Text3"));
                }
                catch { }
                g.Children.Add(text);

                var btn = Ui.Btn("回滚到此版本", () =>
                {
                    if (!Dialog.Confirm("回滚 PATH", $"用 {name} 覆盖当前{(name.Contains("-system") ? "系统" : "用户")} PATH？回滚前会先备份当前值。", "回滚", true)) return;
                    var (ok, message) = EnvService.RestoreBackup(file);
                    Dialog.Info(ok ? "已回滚" : "回滚失败", message);
                    Scan();
                    Render();
                }, "BtnMini");
                Grid.SetColumn(btn, 1);
                btn.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(btn);

                box.Children.Add(new Border
                {
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    BorderBrush = Theme.Get("RowLine"),
                    Child = g
                }.HoverRow());
            }
            _page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
        }

        var changes = EnvService.Changes();

        var changeHead = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        changeHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        changeHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        changeHead.Children.Add(Ui.GroupHeader("清理记录", $"最近 {changes.Count} 条 · 每条都能放回原位"));

        if (changes.Count > 0)
        {
            var restoreAll = Ui.Btn("一键恢复全部", () => RestoreAllChanges(changes), "BtnMini");
            Grid.SetColumn(restoreAll, 1);
            restoreAll.VerticalAlignment = VerticalAlignment.Center;
            restoreAll.Margin = new Thickness(0, 8, 0, 0);
            changeHead.Children.Add(restoreAll);
        }
        _page.Children.Add(changeHead);

        if (changes.Count == 0)
        {
            _page.Children.Add(Ui.Empty("还没有清理记录"));
        }
        else
        {
            var box = Ui.V(0);
            foreach (var c in changes.AsEnumerable().Reverse().Take(100))
            {
                var g = new Grid { Margin = new Thickness(16, 7, 16, 7) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var text = Ui.V(1);
                var line = Ui.H(8);
                line.Children.Add(Ui.Text($"{c.Time}　{c.Action}", 11.5, "Text2"));
                if (c.Scope.Length > 0) line.Children.Add(Ui.Tag(c.Scope + " PATH", "Text3", "Surface2"));
                line.Children.Add(Ui.Text(c.Reason, 11, "Text3"));
                text.Children.Add(line);
                text.Children.Add(Ui.Text(c.Entry, 11, "Text3", null, true));
                g.Children.Add(text);

                var restore = Ui.Btn("恢复", () => RestoreOneChange(c), "BtnMini");
                Grid.SetColumn(restore, 1);
                restore.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(restore);

                box.Children.Add(new Border
                {
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    BorderBrush = Theme.Get("RowLine"),
                    Child = g
                }.HoverRow());
            }
            _page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
        }
    }

    private void RestoreOneChange(EnvChange change)
    {
        var scope = change.Scope.Length > 0 ? change.Scope : "（早期记录未标注，按系统 PATH 处理）";
        if (!Dialog.Confirm("恢复这条路径", $"把\n{change.Entry}\n放回{scope} PATH 的原位置？写前会整段备份。", "恢复"))
            return;

        var (ok, message) = EnvService.RestoreChange(change);
        if (!ok) Dialog.Info("未恢复", message);
        else Status.Set("已放回原位置（新开的程序才能读到）");

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
    }

    private void RestoreAllChanges(List<EnvChange> changes)
    {
        if (!Dialog.Confirm("一键恢复全部清理记录",
                $"会把 {changes.Count} 条记录里的路径按原位置放回各自的 PATH。已在 PATH 里的会自动跳过，写前整段备份。",
                "全部恢复"))
            return;

        int done = 0, skipped = 0, failed = 0;
        // 按记录顺序（旧的在前）插回，位置更接近原始状态
        foreach (var c in changes)
        {
            var (ok, _) = EnvService.RestoreChange(c);
            if (ok) done++;
            else if (EnvService.ReadPath(c.Scope == "用户")
                     .Contains(c.Entry, StringComparison.OrdinalIgnoreCase)) skipped++;
            else failed++;
        }

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
        Dialog.Info("已恢复", $"放回 {done} 条，跳过 {skipped} 条（本来就在），失败 {failed} 条。");
    }

    protected override FrameworkElement CreateSettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("环境变量 设置", "扫描范围固定为用户 + 系统，不提供只扫其一。"));

        var box = Ui.V(0);
        box.Children.Add(ToggleRow("显示「疑似关联」", "按目录内 exe 名反查已安装程序，措辞统一为「疑似」。v0.1 暂未实现反查。",
            () => AppConfig.I.Environment.ShowAttribution, v => { AppConfig.I.Environment.ShowAttribution = v; AppConfig.I.Save(); }));
        box.Children.Add(ToggleRow("清理时跳过仍被引用的路径", "默认开启。",
            () => AppConfig.I.Environment.SkipReferenced, v => { AppConfig.I.Environment.SkipReferenced = v; AppConfig.I.Save(); }));

        var countRow = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        countRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        countRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var countText = Ui.V(2);
        countText.Children.Add(Ui.Text("备份保留份数", 13, "Text"));
        countText.Children.Add(Ui.Text("范围 5~100，默认 20。", 11.5, "Text3"));
        countRow.Children.Add(countText);

        var input = Ui.Input(AppConfig.I.Environment.BackupCount.ToString());
        input.Width = 80;
        input.LostFocus += (_, _) =>
        {
            if (int.TryParse(input.Text, out var v))
            {
                AppConfig.I.Environment.BackupCount = Math.Clamp(v, 5, 100);
                AppConfig.I.Save();
                Status.Set($"备份保留份数 {AppConfig.I.Environment.BackupCount}");
            }
        };
        Grid.SetColumn(input, 1);
        countRow.Children.Add(input);
        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = countRow
        });

        page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
        page.Children.Add(Ui.Text("系统 PATH 写入需要提权；取消 UAC 时不会写任何值，状态保持不变。",
            11.5, "Text3", null, true).WithMargin(2, 14, 0, 0));

        return Ui.Scroll(page);
    }

    private static FrameworkElement ToggleRow(string title, string desc, Func<bool> get, Action<bool> set)
    {
        var g = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);
        text.Children.Add(Ui.Text(title, 13, "Text"));
        text.Children.Add(Ui.Text(desc, 11.5, "Text3", null, true));
        g.Children.Add(text);

        var sw = Ui.Switch(get(), v => set(v));
        Grid.SetColumn(sw, 1);
        sw.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(sw);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }
}
