using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

public sealed class AssocRecord
{
    public string? Set { get; set; }
    public string? Observed { get; set; }
    public string ObservedAt { get; set; } = "";
    public bool Cleared { get; set; }
}

public sealed class AssocBaseline
{
    public Dictionary<string, AssocRecord> Items { get; set; } = new();

    public static AssocBaseline Load()
    {
        try
        {
            var text = SecureStore.LoadText(Paths.AssocBaseline, out var error);
            if (text == null)
            {
                if (error != null) Log.Warn("assoc.baseline", Paths.Relative(Paths.AssocBaseline), "基线损坏", "reset", error);
                return new AssocBaseline();
            }
            return JsonSerializer.Deserialize<AssocBaseline>(text) ?? new AssocBaseline();
        }
        catch (Exception ex)
        {
            Log.Error("assoc.baseline", Paths.Relative(Paths.AssocBaseline), "加载基线", ex);
            return new AssocBaseline();
        }
    }

    public void Save()
    {
        try
        {
            var text = JsonSerializer.Serialize(this);
            if (!SecureStore.SaveText(Paths.AssocBaseline, text, out var error))
                Log.Error("assoc.baseline", Paths.Relative(Paths.AssocBaseline), "保存基线", error ?? "未知");
        }
        catch (Exception ex)
        {
            Log.Error("assoc.baseline", Paths.Relative(Paths.AssocBaseline), "保存基线", ex);
        }
    }
}

public sealed class AssocChange
{
    public string Time { get; set; } = "";
    public string Ext { get; set; } = "";
    public string Old { get; set; } = "";
    public string New { get; set; } = "";
    public string Source { get; set; } = "外部";
    public string Suspect { get; set; } = "";
}

public sealed class AssocChangeLog
{
    public List<AssocChange> Items { get; set; } = new();

    public static AssocChangeLog Load()
    {
        try
        {
            var text = SecureStore.LoadText(Paths.AssocChanges, out _);
            return text == null ? new AssocChangeLog() : JsonSerializer.Deserialize<AssocChangeLog>(text) ?? new AssocChangeLog();
        }
        catch { return new AssocChangeLog(); }
    }

    public void Save()
    {
        try
        {
            var max = Math.Clamp(AppConfig.I.DefaultApp.MaxChanges, 20, 2000);
            if (Items.Count > max) Items = Items.Skip(Items.Count - max).ToList();
            var text = JsonSerializer.Serialize(this);
            SecureStore.SaveText(Paths.AssocChanges, text, out _);
        }
        catch (Exception ex)
        {
            Log.Error("assoc.changes", Paths.Relative(Paths.AssocChanges), "保存变更记录", ex);
        }
    }

    public void Add(AssocChange c)
    {
        Items.Add(c);
        Save();
    }
}

public sealed class AssocRow
{
    public string Ext { get; init; } = "";
    public string Family { get; init; } = "";
    public string Current { get; set; } = "";
    public string CurrentName { get; set; } = "";
    public string Set { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
    public bool Drift => Status == "与设定不同";
    public bool Abnormal => Status is "每次弹框" or "默认程序失效" or "与设定不同";
}

/// <summary>
/// 一个「应用」接手的所有后缀（v0.3 的展示单位）。
/// 归并键用程序的 ProductName：360 压缩的 zip/rar/7z 都来自 360zip.exe，归成一行「360压缩」；
/// WPS 的 wps.exe / et.exe / wpp.exe 的 ProductName 都是 WPS Office，也归成一行；
/// Office 的 Word/Excel/PowerPoint 同理归成「Microsoft Office」。
/// 用 ProgID 的显示名归并会出现「360压缩zip」「360压缩rar」这种碎行 —— 那正是用户反馈的问题。
/// </summary>
public sealed class AppGroup
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string ExePath { get; init; } = "";
    public List<AssocRow> Rows { get; init; } = new();
    public bool Unassociated { get; init; }

    /// <summary>商店应用（AppX…）：没有可执行文件路径，名字也只是一串包标识，单独标出来。</summary>
    public bool StoreApp { get; init; }

    /// <summary>tooltip 里补充的原始 ProgID，需要核对时用。</summary>
    public string Note { get; init; } = "";

    public int Count => Rows.Count;
    public int Abnormal => Rows.Count(r => r.Abnormal);
    public string ExtsText => string.Join("  ", Rows.Select(r => r.Ext).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

    public string Status => Rows.Any(r => r.Status == "默认程序失效") ? "默认程序失效"
        : Rows.Any(r => r.Status == "每次弹框") ? "有项会弹框"
        : Rows.Any(r => r.Drift) ? "与设定不同"
        : Rows.Any(r => r.Status == "正常") ? "正常"
        : Rows.All(r => r.Status == "已清除") ? "已清除"
        : "未关联";

    public string StatusDetail => Status switch
    {
        "正常" => Count == 1 ? "1 个后缀能正常打开" : $"{Count} 个后缀都能正常打开",
        "有项会弹框" => $"{Rows.Count(r => r.Status == "每次弹框")} 个后缀会弹「打开方式」",
        "默认程序失效" => "程序已被卸载或移动，双击打不开",
        "与设定不同" => "当前归属与本程序记录的上次设定不一致",
        "已清除" => "已清除关联，双击会由系统弹「打开方式」",
        _ => "没有 UserChoice，双击会弹「打开方式」"
    };

    public string ExtDetail => string.Join("\n", Rows
        .OrderBy(r => r.Ext, StringComparer.OrdinalIgnoreCase)
        .Select(r => $"{r.Ext}　{r.Status}　{r.Reason}"));
}

/// <summary>
/// 默认程序模块的后端：白名单体检 + 基线比对 + 打开方式对话框。
/// **绝不写 UserChoice**（UCPD 会回滚），唯一落定路径是系统对话框。
/// </summary>
public static class AssocScanner
{
    private const string FileExts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

    public static readonly (string id, string name)[] FamilyNames =
    {
        ("doc", "文档表格"),
        ("media", "图片视频与剪辑"),
        ("web", "网页与前端"),
        ("arch", "压缩与镜像"),
        ("dev", "源码与工程"),
        ("cfg", "配置与数据")
    };

    public static List<AssocRow> ScanAll(AssocBaseline baseline)
    {
        var rows = new List<AssocRow>();
        var families = AppConfig.I.DefaultApp.Families;

        foreach (var (fid, fname) in FamilyNames)
        {
            if (!families.TryGetValue(fid, out var exts)) continue;
            foreach (var raw in exts)
            {
                var ext = raw.Trim();
                if (ext.Length == 0) continue;
                if (!ext.StartsWith('.')) ext = "." + ext;
                rows.Add(ScanOne(ext, fname, baseline));
            }
        }

        Log.Info("assoc.scan", "whitelist", "后缀体检",
            $"total={rows.Count} abnormal={rows.Count(r => r.Abnormal)} drift={rows.Count(r => r.Drift)}");
        return rows;
    }

    private static AssocRow ScanOne(string ext, string family, AssocBaseline baseline)
    {
        var row = new AssocRow { Ext = ext, Family = family };
        var choicePath = $@"{FileExts}\{ext}\UserChoice";

        var progId = Reg.ReadString(Hive.HKCU, choicePath, "ProgId");
        var hash = Reg.ReadString(Hive.HKCU, choicePath, "Hash");
        var keyExists = Reg.Exists(Hive.HKCU, choicePath);
        baseline.Items.TryGetValue(ext, out var rec);

        if (!keyExists || string.IsNullOrWhiteSpace(progId))
        {
            row.Status = rec?.Cleared == true ? "已清除" : "从未设定";
            row.Reason = keyExists ? "UserChoice 存在但没有 ProgId" : "没有 UserChoice 键，双击会弹「打开方式」";
            row.Current = "—";
            row.CurrentName = "";
            row.Set = rec?.Set ?? "";
            return row;
        }

        row.Current = progId!;
        row.CurrentName = FriendlyName(progId!);

        // 关于 CanWrite：Windows 在每个 UserChoice 键上给当前用户下了「SetValue = Deny」ACE，
        // 目的是防止程序抢默认（Win11 22H2 起还有 UCPD 驱动二次拦截）。因此
        // 「当前用户无法写 UserChoice」是【正常状态】，绝不能据此判异常 —— 早期版本用它判定
        // 「权限损坏 → 每次弹框」，导致所有已关联后缀被误报为异常（本机实测 18/56 全误报）。
        // 现在只把它当作反向信号：若某个 UserChoice 竟然可写，说明 Deny ACE 被工具清过，记日志留证。
        bool canWrite = Reg.CanWrite(Hive.HKCU, choicePath);
        if (canWrite)
            Log.Warn("assoc.acl", choicePath, "UserChoice 的 SetValue Deny ACE 缺失",
                "该键可被当前用户直接写入，通常意味着被第三方工具改过权限；本程序仍只用系统对话框设置默认");

        var exe = ResolveExe(progId!);
        bool exeMissing = exe.Length > 0 && !File.Exists(exe);
        bool noOpenWith = IsNoOpenWith(progId!);

        if (exeMissing)
        {
            row.Status = "默认程序失效";
            row.Reason = "ProgId 的 command 指向的程序不存在：" + exe;
        }
        else if (string.IsNullOrWhiteSpace(hash))
        {
            row.Status = "每次弹框";
            row.Reason = "UserChoice 缺少 Hash，系统会忽略它";
        }
        else if (noOpenWith)
        {
            row.Status = "每次弹框";
            row.Reason = "该程序被 NoOpenWith 屏蔽了（可能是本程序或其它工具做的）";
        }
        else
        {
            row.Status = "正常";
            row.Reason = exe.Length > 0 ? exe : "已关联";
        }

        if (rec?.Set is { Length: > 0 } set)
        {
            row.Set = set;
            var observed = rec.Observed ?? "";
            if (!string.Equals(set, progId, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(observed, progId, StringComparison.OrdinalIgnoreCase))
                    row.Status = "与设定不同";
                // 实际 == 上次观测 且 != 设定：设定没生效，保留上面的弹框 / 失效分类
            }
        }
        else
        {
            row.Set = "";
        }

        // 记录本次观测（用于下次判断「外部改动」还是「设定未生效」）
        baseline.Items[ext] = new AssocRecord
        {
            Set = rec?.Set,
            Observed = progId,
            ObservedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Cleared = false
        };

        return row;
    }

    private static bool IsNoOpenWith(string progId)
    {
        if (Reg.Read(Hive.HKCR, progId, "NoOpenWith").Existed) return true;
        if (progId.StartsWith(@"Applications\", StringComparison.OrdinalIgnoreCase))
        {
            var exe = progId.Substring("Applications\\".Length);
            return Reg.Read(Hive.HKCU, $@"Software\Classes\Applications\{exe}", "NoOpenWith").Existed;
        }
        return false;
    }

    public static string ResolveExe(string progId)
    {
        var cmd = Reg.ReadString(Hive.HKCR, $@"{progId}\shell\open\command", null);
        if (string.IsNullOrWhiteSpace(cmd)) return "";
        var split = Sys.SplitCommand(cmd);
        return split?.exe is { Length: > 0 } exe ? Sys.Expand(exe) : "";
    }

    public static string FriendlyName(string progId)
    {
        if (string.IsNullOrWhiteSpace(progId)) return "(无)";
        var name = Reg.ReadString(Hive.HKCR, progId, null);
        if (!string.IsNullOrWhiteSpace(name)) return name!;

        var exe = ResolveExe(progId);
        if (exe.Length > 0)
        {
            var ver = Sys.FileVersionName(exe);
            if (!string.IsNullOrWhiteSpace(ver)) return ver!;
            return Path.GetFileName(exe);
        }
        return progId;
    }

    /// <summary>
    /// 应用身份：返回 (展示名, exe 路径)。
    /// 展示名优先取文件版本信息里的 ProductName —— 同一套件的不同 exe（wps/et/wpp）会共享同一个
    /// ProductName，天然就能归成一行；取不到再退回 FileDescription、文件名。
    /// </summary>
    public static (string name, string exe) AppIdentity(string progId)
    {
        var exe = ResolveExe(progId);
        if (exe.Length == 0) return ("", "");

        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
            var product = (info.ProductName ?? "").Trim();
            if (product.Length > 0) return (product, exe);
            var desc = (info.FileDescription ?? "").Trim();
            if (desc.Length > 0) return (desc, exe);
        }
        catch (Exception ex)
        {
            Log.Warn("assoc.identity", exe, "读取版本信息失败", "fallback", ex.Message);
        }

        var fallback = Sys.FileVersionName(exe) ?? Path.GetFileNameWithoutExtension(exe);
        return (fallback, exe);
    }

    /// <summary>把后缀行按「应用」归并；未关联的按状态各归一组，并统一排在最后。</summary>
    public static List<AppGroup> GroupByApp(IEnumerable<AssocRow> rows)
    {
        var map = new Dictionary<string, AppGroup>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var row in rows)
        {
            string key, name, exe = "";
            // ScanOne 在「没有 UserChoice」时把 Current 记为 "—"，不能当成真实的 ProgID
            var hasProgId = row.Current.Length > 0 && row.Current != "—";
            bool unassoc = !hasProgId;
            bool store = false;
            string note = "";

            if (unassoc)
            {
                key = "~none|" + row.Status;
                name = row.Status == "已清除" ? "未关联（已清除）" : "未关联（双击弹「打开方式」）";
            }
            else
            {
                var (product, path) = AppIdentity(row.Current);
                exe = path;
                name = product.Length > 0 ? product : FriendlyName(row.Current);
                key = product.Length > 0 ? product : "prog|" + row.Current;

                // 商店应用（AppX…）没有 exe，ProgID 就是一串包标识；显示它等于让用户读哈希
                if (product.Length == 0 && row.Current.StartsWith("AppX", StringComparison.OrdinalIgnoreCase))
                {
                    name = "应用商店应用";
                    key = "prog|" + row.Current;
                    store = true;
                    note = row.Current;
                }
            }

            if (!map.TryGetValue(key, out var group))
            {
                group = new AppGroup
                {
                    Key = key, Name = name, ExePath = exe,
                    Unassociated = unassoc, StoreApp = store, Note = note
                };
                map[key] = group;
                order.Add(key);
            }

            group.Rows.Add(row);
        }

        return order.Select(k => map[k]).ToList();
    }

    /// <summary>清除系统关联：删 UserChoice 与 OpenWithList 的 a/b/c（UCPD 只拦写值，删键一般允许）。</summary>
    public static (bool ok, string message) ClearAssociation(string ext, AssocBaseline baseline, AssocChangeLog changes)
    {
        var choice = $@"{FileExts}\{ext}\UserChoice";
        var list = $@"{FileExts}\{ext}\OpenWithList";

        var before = Reg.ReadString(Hive.HKCU, choice, "ProgId") ?? "";
        SnapshotEngine.Capture("默认程序-清除", new[]
        {
            new RegRef(Hive.HKCU, choice, "ProgId"),
            new RegRef(Hive.HKCU, choice, "Hash"),
            new RegRef(Hive.HKCU, list, "a"),
            new RegRef(Hive.HKCU, list, "b"),
            new RegRef(Hive.HKCU, list, "c")
        }, ext);

        bool ok = true;
        try
        {
            ok &= Reg.DeleteKey(Hive.HKCU, choice);
            foreach (var v in new[] { "a", "b", "c" })
                Reg.DeleteValue(Hive.HKCU, list, v);
        }
        catch (Exception ex)
        {
            Log.Error("assoc.clear", ext, "清除系统关联", ex);
            ok = false;
        }

        if (ok)
        {
            baseline.Items[ext] = new AssocRecord { Set = null, Observed = null, Cleared = true, ObservedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
            baseline.Save();
            changes.Add(new AssocChange
            {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Ext = ext,
                Old = before,
                New = "(无)",
                Source = "本程序",
                Suspect = "手动清除"
            });
            Log.Info("assoc.clear", ext, "清除系统关联", "ok");
            return (true, "已清除该后缀的默认关联，双击会由系统弹「打开方式」");
        }

        Log.Warn("assoc.clear", ext, "清除系统关联", "fail", "可能被系统保护拦截");
        return (false, "无法删除 UserChoice 键（系统版本差异或保护），可改用「只忘记我的设定」");
    }

    public static void ForgetBaseline(string ext, AssocBaseline baseline)
    {
        if (baseline.Items.TryGetValue(ext, out var rec))
        {
            rec.Set = null;
            rec.Cleared = false;
            baseline.Save();
        }
        Log.Info("assoc.forget", ext, "忘记本地设定", "ok");
    }

    /// <summary>打开方式对话框落定后回扫；只有实际值变化才更新设定值并记为本程序来源。</summary>
    public static void AfterDialog(string ext, string before, AssocBaseline baseline, AssocChangeLog changes)
    {
        var after = ReadCurrentProgId(ext);
        if (after.Length == 0 || string.Equals(before, after, StringComparison.OrdinalIgnoreCase)) return;

        var rec = baseline.Items.TryGetValue(ext, out var r) ? r : new AssocRecord();
        rec.Set = after;
        rec.Observed = after;
        rec.ObservedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        rec.Cleared = false;
        baseline.Items[ext] = rec;
        baseline.Save();

        if (AppConfig.I.DefaultApp.RecordOwnChanges)
        {
            changes.Add(new AssocChange
            {
                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Ext = ext,
                Old = before,
                New = after,
                Source = "本程序",
                Suspect = ""
            });
        }

        Log.Info("assoc.set", ext, "系统对话框落定", $"{before} → {after}");
    }

    public static string ReadCurrentProgId(string ext)
        => Reg.ReadString(Hive.HKCU, $@"{FileExts}\{ext}\UserChoice", "ProgId") ?? "";

    // ---------------- 候选程序 ----------------

    public sealed class AppCandidate
    {
        public string Exe { get; init; } = "";
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public int SupportedTypes { get; set; }
        public string Source { get; init; } = "系统";

        /// <summary>
        /// 这个程序在 Applications 下的全部登记项（可能多个）。
        /// 百度网盘同时存在 BaiduNetdisk.exe（空壳）与 BaiduNetdisk.open（真 ProgID），
        /// HBuilderX 有 hbuilder.edit.nvue/uts/uvue 三条 —— NoOpenWith 少写任何一条，
        /// 「打开方式」里就照样出现（v0.4.5 反馈：关了还是看得到）。
        /// </summary>
        public List<string> Keys { get; } = new();

        /// <summary>本用户在 HKCU 下写了 NoOpenWith 的登记项。全中才算真屏蔽。</summary>
        public List<string> BlockedKeys { get; } = new();

        /// <summary>
        /// 系统级屏蔽：HKLM 的 Applications\&lt;键&gt; 带 NoOpenWith。
        /// 这类条目的「不出现」不是本工具做的，也不是本工具能撤的 ——
        /// 记事本（notepad.exe）就是典型：Windows 自己把它从「打开方式」里屏蔽了。
        /// 旧版把它算成「已从候选移除」，用户点开关想恢复、结果毫无变化（v0.4.6 反馈）。
        /// </summary>
        public List<string> SystemKeys { get; } = new();

        public int KeyCount => Keys.Count;
        public bool Blocked => Keys.Count > 0 && BlockedKeys.Count == Keys.Count;
        public bool Partial => BlockedKeys.Count > 0 && BlockedKeys.Count < Keys.Count;
        public bool SystemBlocked => BlockedKeys.Count == 0 && SystemKeys.Count > 0;
        public string BlockDetail => $"{BlockedKeys.Count}/{Keys.Count}";
    }

    public static List<AppCandidate> ScanCandidates()
    {
        var result = new Dictionary<string, AppCandidate>(StringComparer.OrdinalIgnoreCase);

        static string PickName(Hive hive, string root, string sub, string path, bool isExe)
        {
            // FriendlyAppName 可能是 `@%SystemRoot%\…dll,-101` 这类间接字符串，必须还原，
            // 否则候选列表会出现「@%CommonProgramFiles%\System\wab32res.dll,-4408」这种行。
            var raw = Reg.ReadString(hive, $@"{root}\{sub}", "FriendlyAppName");
            var name = Sys.ResolveIndirect(raw);
            if (string.IsNullOrWhiteSpace(name) && path.Length > 0)
                name = Sys.FileVersionName(path);
            if (string.IsNullOrWhiteSpace(name))
                name = Sys.ResolveIndirect(Reg.ReadString(Hive.HKCR, sub, null));   // ProgID 的显示名
            if (string.IsNullOrWhiteSpace(name))
            {
                var baseName = isExe ? sub : Path.GetFileNameWithoutExtension(path);
                name = baseName;
            }
            return string.IsNullOrWhiteSpace(name) ? sub : name!;
        }

        // NoOpenWith 必须分 hive 读，不能走 HKCR 合并视图：
        // HKCR 会把 HKLM 的系统级屏蔽和 HKCU 的用户级屏蔽混成一条，
        // 结果「系统本来就不让出现」被显示成「你已经移除了」，开关打开也没用。
        static bool HasNoOpenWith(Hive hive, string sub)
            => Reg.Read(hive, $@"Software\Classes\Applications\{sub}", "NoOpenWith").Existed;

        void AddFrom(Hive hive, string root, string source)
        {
            foreach (var sub in Reg.SubKeyNames(hive, root))
            {
                var keyPath = $@"{root}\{sub}";
                var isExe = sub.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

                // Applications 下并存两种登记形态，缺一不可：
                //   foo.exe            —— 程序自身登记，可以没有 command（系统自带 / 卸载残留常见）
                //   BaiduNetdisk.open  —— ProgID 形态，真实 exe 在 shell\open\command 里
                // v0.3 只认第一种，于是百度网盘、HBuilderX 这类「只按 ProgID 登记」的程序
                // 在候选列表里根本不存在（v0.4 反馈第 1 条）。
                var path = ResolveExe(keyPath);
                if (!isExe && path.Length == 0) continue;   // ProgID 形态解析不出 exe 就是空壳，跳过

                // 去重键优先用 exe 文件名：同一程序的多个 ProgID（hbuilder.edit.nvue/uts/uvue）
                // 指向同一个 HBuilderX.exe，必须合成一条。
                var exeFile = isExe ? sub : Path.GetFileName(path);
                var dedupe = exeFile.Length > 0 ? exeFile : sub;
                var blocked = HasNoOpenWith(Hive.HKCU, sub);
                var sysBlocked = HasNoOpenWith(Hive.HKLM, sub);

                if (result.TryGetValue(dedupe, out var exist))
                {
                    // v0.4.5 反馈：同名的空壳键（BaiduNetdisk.exe，没有 command）会先占位，
                    // 让后面真正的 ProgID 条目被丢弃，于是开关只作用在空壳键上 —— 关不掉。
                    // 现在把所有登记项并进同一个候选，并把有路径的条目用来展示。
                    if (!exist.Keys.Contains(sub, StringComparer.OrdinalIgnoreCase)) exist.Keys.Add(sub);
                    if (blocked && !exist.BlockedKeys.Contains(sub, StringComparer.OrdinalIgnoreCase)) exist.BlockedKeys.Add(sub);
                    if (!blocked && sysBlocked && !exist.SystemKeys.Contains(sub, StringComparer.OrdinalIgnoreCase)) exist.SystemKeys.Add(sub);
                    if (exist.Path.Length == 0 && path.Length > 0)
                    {
                        exist.Path = path;
                        exist.Name = PickName(hive, root, sub, path, isExe);
                    }
                    continue;
                }

                var cand = new AppCandidate
                {
                    Exe = exeFile,
                    Name = PickName(hive, root, sub, path, isExe),
                    Path = path,
                    SupportedTypes = Reg.SubKeyNames(Hive.HKCR, $@"Applications\{sub}\SupportedTypes").Length,
                    Source = source
                };
                cand.Keys.Add(sub);
                if (blocked) cand.BlockedKeys.Add(sub);
                else if (sysBlocked) cand.SystemKeys.Add(sub);
                result[dedupe] = cand;
            }
        }

        AddFrom(Hive.HKCR, @"Applications", "系统");
        AddFrom(Hive.HKCU, @"Software\Classes\Applications", "用户");

        var list = result.Values.OrderByDescending(c => c.Source == "用户").ThenBy(c => c.Name).ToList();
        Log.Info("assoc.candidates", "Applications", "枚举候选程序",
            $"count={list.Count} blocked={list.Count(c => c.Blocked)} partial={list.Count(c => c.Partial)} multi={list.Count(c => c.KeyCount > 1)}");
        return list;
    }

    /// <summary>
    /// 「打开方式」里还看得见这个程序的痕迹：
    /// ① 每个后缀\OpenWithList 里的 a/b/c 值（最近用过，列表会把它们排在最前）；
    /// ② 每个后缀\OpenWithProgids 里以本程序 ProgID 命名的值（等于给系统一次推荐）。
    /// 只扫用户级，量级小；HKLM 侧需提权，且 NoOpenWith 已能压住。
    /// </summary>
    public static List<(string path, string name)> FindOpenWithTraces(AppCandidate app)
    {
        var hits = new List<(string, string)>();
        var progIds = app.Keys.Where(k => !k.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        if (progIds.Count == 0) progIds.Add(Path.GetFileNameWithoutExtension(app.Exe));

        foreach (var ext in Reg.SubKeyNames(Hive.HKCU, FileExts))
        {
            var listPath = $@"{FileExts}\{ext}\OpenWithList";
            foreach (var name in Reg.ValueNames(Hive.HKCU, listPath))
            {
                if (name.Equals("MRUList", StringComparison.OrdinalIgnoreCase)) continue;
                var v = Reg.ReadString(Hive.HKCU, listPath, name) ?? "";
                if (v.Equals(app.Exe, StringComparison.OrdinalIgnoreCase)) hits.Add((listPath, name));
            }

            var progPath = $@"{FileExts}\{ext}\OpenWithProgids";
            foreach (var name in Reg.ValueNames(Hive.HKCU, progPath))
                if (progIds.Contains(name, StringComparer.OrdinalIgnoreCase)) hits.Add((progPath, name));
        }
        return hits;
    }

    public static (bool ok, string message) SetBlocked(AppCandidate app, bool blocked)
    {
        if (app.Keys.Count == 0) return (false, "这个程序没有可改的登记项");

        var traces = blocked ? FindOpenWithTraces(app) : new List<(string path, string name)>();

        var refs = app.Keys
            .Select(k => new RegRef(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith"))
            .ToList();
        refs.AddRange(traces.Select(t => new RegRef(Hive.HKCU, t.path, t.name)));
        SnapshotEngine.Capture("默认程序-候选", refs, app.Name);

        int keysDone = 0, tracesDone = 0;
        var failed = new List<string>();

        foreach (var k in app.Keys)
        {
            var path = $@"Software\Classes\Applications\{k}";
            var ok = blocked
                ? Reg.WriteString(Hive.HKCU, path, "NoOpenWith", "")
                : Reg.DeleteValue(Hive.HKCU, path, "NoOpenWith");
            if (ok) keysDone++; else failed.Add(k);
            Log.Op("assoc.block", k, blocked ? "写 NoOpenWith" : "删除 NoOpenWith", ok);
        }

        foreach (var (path, name) in traces)
        {
            if (Reg.DeleteValue(Hive.HKCU, path, name))
            {
                tracesDone++;
                Log.Op("assoc.block", $@"{path}\{name}", "清理打开方式痕迹", true);
            }
            // 删掉 a/b/c 里的一个字母后，MRUList 仍指向它，会导致列表里出现空位，需同步收紧
            if (path.EndsWith(@"\OpenWithList", StringComparison.OrdinalIgnoreCase))
                TrimMruList(path, name);
        }

        var okAll = failed.Count == 0;
        if (blocked)
        {
            var extra = tracesDone > 0 ? $"，并清掉 {tracesDone} 处历史痕迹" : "";
            return (okAll,
                okAll
                    ? $"已从「打开方式」移除（{keysDone} 个登记项{extra}）"
                    : $"有 {failed.Count} 个登记项写入失败：{string.Join("、", failed)}");
        }

        var back = tracesDone > 0 ? $"，{tracesDone} 处历史痕迹已删除、不会自动恢复" : "";
        return (okAll, okAll ? $"已恢复为「打开方式」候选{back}" : $"有 {failed.Count} 个登记项删除失败");
    }

    /// <summary>从 MRUList 字符串里摘掉被删掉的字母。</summary>
    private static void TrimMruList(string listPath, string removedName)
    {
        var mru = Reg.ReadString(Hive.HKCU, listPath, "MRUList");
        if (string.IsNullOrEmpty(mru)) return;

        var remaining = Reg.ValueNames(Hive.HKCU, listPath)
            .Where(n => !n.Equals("MRUList", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var kept = new string(mru!.Where(c => remaining.Contains(c.ToString())).ToArray());
        if (kept == mru) return;

        if (kept.Length == 0) Reg.DeleteValue(Hive.HKCU, listPath, "MRUList");
        else Reg.WriteString(Hive.HKCU, listPath, "MRUList", kept);
    }
}

public sealed class DefaultAppModule : ModuleBase
{
    /// <summary>
    /// 页头主按钮文案。v0.4 反馈第 5 条：不叫「重新提交 / 重新体检」，就叫「刷新」。
    /// 收敛成常量是给自检一个可断言的锚点，也避免以后又冒出第三种叫法。
    /// </summary>
    public const string RefreshText = "刷新";
    private readonly AssocBaseline _baseline = AssocBaseline.Load();
    private readonly AssocChangeLog _changes = AssocChangeLog.Load();
    private List<AssocRow> _rows = new();
    private List<AssocScanner.AppCandidate> _candidates = new();
    private string _tab = "ext";
    private string _family = "all";
    private string _status = "all";
    private string _appSort = "name";
    private string _extSort = "count";
    private bool _extAsc = false;
    private bool _ignoreDrift;
    private bool _ignorePartial;
    private ScrollViewer? _root;
    private StackPanel? _page;

    public override string Id => "default";
    public override string Title => "默认程序";
    public override string Desc => "整理打开方式，查明关联为何反复被改";
    public override string Glyph => "\uE7C3";

    public override string Stat
    {
        get
        {
            if (_rows.Count == 0) return "未体检";
            var drift = _rows.Count(r => r.Drift);
            var abnormal = _rows.Count(r => r.Abnormal);
            return drift > 0 ? $"{drift} 项与上次设定不同" : $"{_rows.Count} 个后缀 · {abnormal} 项异常";
        }
    }

    public override string StatusText => $"后缀 {_rows.Count} · 异常 {_rows.Count(r => r.Abnormal)} · 与设定不同 {_rows.Count(r => r.Drift)}";

    // 页面右上角已有蓝色「刷新」，这里不再放同功能入口 —— 同一屏出现两个同名按钮，
    // 用户无法判断该点哪个（首版测试反馈过）。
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
        if (AppConfig.I.DefaultApp.AutoCheck && _rows.Count == 0) Scan();
        else if (_rows.Count == 0) Scan();
        Render();
    }

    public override void Refresh() => Render();

    /// <summary>每次进入回到初始展示：清筛选、回「应用汇总」Tab、排序复位（v0.3 反馈）。</summary>
    public override void ResetOnEnter()
    {
        _tab = "ext";
        _family = "all";
        _status = "all";
        _extSort = "count";
        _extAsc = false;
        _ignoreDrift = false;
        _ignorePartial = false;
        _root?.ScrollToTop();
    }

    private void Scan()
    {
        try { _rows = AssocScanner.ScanAll(_baseline); _baseline.Save(); }
        catch (Exception ex)
        {
            Log.Error("assoc.scan", "whitelist", "体检失败", ex);
            Dialog.Info("体检失败", ex.Message);
        }
    }

    private void Render()
    {
        if (_page == null) return;
        _page.Children.Clear();

        var headRight = Ui.H(8);
        headRight.Children.Add(Ui.Btn(RefreshText, () => { Scan(); Render(); }, "BtnPrimary"));
        _page.Children.Add(Ui.PageHead("默认程序",
            "同一个程序接手的所有后缀汇总成一行：先看「谁占了多少」，再看每项有没有坏。改默认值按下方引导在 Windows 设置里操作。", headRight));

        var drift = _rows.Where(r => r.Drift).ToList();
        if (drift.Count > 0 && AppConfig.I.DefaultApp.DriftPrompt && !_ignoreDrift)
            _page.Children.Add(BuildDriftBanner(drift));

        _page.Children.Add(BuildTabs());

        if (_tab == "ext") BuildExtTab();
        else if (_tab == "apps") BuildAppsTab();
        else BuildChangesTab();

        Win11Toolbox.Shell.Status.Set(StatusText);
    }

    private FrameworkElement BuildDriftBanner(List<AssocRow> drift)
    {
        var box = Ui.V(6);
        box.Children.Add(Ui.Text($"{drift.Count} 个后缀与上次设定不同", 13, "Amber", FontWeights.SemiBold));
        box.Children.Add(Ui.Text("可能是被别的软件改了，也可能是上次设定没写成功。", 11.5, "Text3", null, true));

        var lines = Ui.V(2);
        foreach (var r in drift.Take(4))
            lines.Children.Add(Ui.Text($"{r.Ext}　{r.CurrentName} → 设定为 {r.Set}", 11.5, "Text2", null, true));
        if (drift.Count > 4) lines.Children.Add(Ui.Text($"另有 {drift.Count - 4} 项…", 11, "Text3"));
        box.Children.Add(lines);

        var btns = Ui.H(6);
        btns.Children.Add(Ui.Btn("逐项恢复", () => RestoreDrift(drift), "Btn"));
        btns.Children.Add(Ui.Btn("全部采纳当前", () => AcceptDrift(drift), "Btn"));
        btns.Children.Add(Ui.Btn("本次忽略", () => { _ignoreDrift = true; Render(); }, "BtnMini"));
        box.Children.Add(btns);

        var border = Ui.Card(box, new Thickness(14, 12, 14, 12), "Surface", 8, "Line");
        border.SetResourceReference(Border.BorderBrushProperty, "Amber");
        border.Margin = new Thickness(0, 0, 0, 12);
        return border;
    }

    private void RestoreDrift(List<AssocRow> drift)
    {
        var hwnd = new WindowInteropHelper(Nav.Window!).Handle;
        int done = 0;
        foreach (var row in drift)
        {
            var before = AssocScanner.ReadCurrentProgId(row.Ext);
            Sys.OpenWith(row.Ext, hwnd);
            AssocScanner.AfterDialog(row.Ext, before, _baseline, _changes);
            if (!string.Equals(before, AssocScanner.ReadCurrentProgId(row.Ext), StringComparison.OrdinalIgnoreCase)) done++;
        }

        Scan();
        Render();
        Nav.Window?.RefreshChrome();
        Dialog.Info("逐项恢复结束", $"有 {done} 项落定成功。");
    }

    private void AcceptDrift(List<AssocRow> drift)
    {
        foreach (var row in drift)
        {
            if (!_baseline.Items.TryGetValue(row.Ext, out var rec)) continue;
            rec.Set = row.Current;
            _baseline.Save();
            Log.Info("assoc.accept", row.Ext, "采纳当前归属为新设定", row.Current);
        }
        Scan();
        Render();
        Nav.Window?.RefreshChrome();
        Status.Set("已采纳当前归属");
    }

    private FrameworkElement BuildTabs()
    {
        var tabs = Ui.H(6);
        tabs.Margin = new Thickness(0, 0, 0, 6);
        // v0.4 反馈第 3 条「全盘检查」：切子标签一律复位页面级展示状态（筛选 / 排序），
        // 与右键菜单、环境变量两个模块保持同一套语义 —— 切走再回来看到的是初始展示，
        // 而不是上一次留下的筛选痕迹。持久化数据（_rows / _candidates / _changes）不动。
        void Add(string id, string label)
            => tabs.Children.Add(Ui.Btn(label, () =>
            {
                if (_tab != id)
                {
                    _family = "all";
                    _status = "all";
                    _extSort = "count";
                    _extAsc = false;
                    _appSort = "name";
                }
                _tab = id;
                Render();
            }, _tab == id ? "BtnPrimary" : "Btn"));

        Add("ext", $"应用汇总 {AssocScanner.GroupByApp(_rows).Count} / {_rows.Count} 后缀");
        Add("apps", $"候选程序 {(_candidates.Count == 0 ? "" : _candidates.Count.ToString())}");
        Add("changes", $"变更记录 {_changes.Items.Count}");
        return tabs;
    }

    private void BuildExtTab()
    {
        if (_page == null) return;

        _page.Children.Add(BuildGuidanceCard());

        var tools = Ui.H(10);
        tools.Margin = new Thickness(0, 0, 0, 8);

        var fams = Ui.H(4);
        void AddFam(string id, string label)
            => fams.Children.Add(Ui.Btn(label, () => { _family = id; Render(); }, _family == id ? "BtnPrimary" : "Btn"));
        AddFam("all", "全部");
        foreach (var (id, name) in AssocScanner.FamilyNames)
            AddFam(id, name);
        tools.Children.Add(fams);

        var stats = Ui.H(4);
        void AddStat(string id, string label)
            => stats.Children.Add(Ui.Btn(label, () => { _status = id; Render(); }, _status == id ? "BtnPrimary" : "Btn"));
        // 两个筛选轴：左 = 后缀家族，右 = 状态。右侧不能也叫「全部」，否则与左侧同名芯片难区分
        AddStat("all", "全部状态");
        AddStat("abnormal", $"仅异常 {_rows.Count(r => r.Abnormal)}");
        AddStat("drift", $"与设定不同 {_rows.Count(r => r.Drift)}");
        tools.Children.Add(stats);

        _page.Children.Add(tools);

        var rows = _rows.Where(r =>
            (_family == "all" || AppConfig.I.DefaultApp.Families.TryGetValue(_family, out var exts) && exts.Contains(r.Ext, StringComparer.OrdinalIgnoreCase))
            && (_status == "all" || (_status == "abnormal" ? r.Abnormal : r.Drift))).ToList();

        if (rows.Count == 0)
        {
            _page.Children.Add(Ui.Empty("当前筛选下没有后缀"));
            return;
        }

        var groups = AssocScanner.GroupByApp(rows);
        groups = SortGroups(groups);

        _page.Children.Add(BuildExtHeader(groups.Count, rows.Count));

        if (groups.Count == 0)
        {
            _page.Children.Add(Ui.Empty("当前筛选下没有应用"));
            return;
        }

        var box = Ui.V(0);
        foreach (var g in groups) box.Children.Add(BuildAppRow(g, rows.Count));
        _page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));

        var note = Ui.Text("以「应用」为单位汇总：同一套件接手的所有后缀合并成一行（360 压缩的 zip/rar/7z 是一行，WPS 的 doc/docx/xls/ppt 也是一行）。" +
            "只维护白名单里的后缀，不枚举系统全部扩展名；未关联的排在最后。", 11.5, "Text3", null, true);
        note.Margin = new Thickness(2, 14, 0, 0);
        _page.Children.Add(note);
    }

    private List<AppGroup> SortGroups(List<AppGroup> groups)
    {
        // 「未关联」永远在最后：它们不是「某个应用接手了哪些后缀」，混在中间会把表格读乱。
        // 注意不能整体 Reverse() —— 那会把未关联组翻到最前面（v0.3 截图自查发现）。
        var assigned = groups.Where(g => !g.Unassociated).ToList();
        var unassigned = groups.Where(g => g.Unassociated).ToList();

        IOrderedEnumerable<AppGroup> Sort(IEnumerable<AppGroup> src) => _extSort switch
        {
            "name" => _extAsc
                ? src.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                : src.OrderByDescending(g => g.Name, StringComparer.CurrentCultureIgnoreCase),
            "status" => _extAsc
                ? src.OrderBy(g => StatusRank(g.Status)).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                : src.OrderByDescending(g => StatusRank(g.Status)).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase),
            "path" => _extAsc
                ? src.OrderBy(g => g.ExePath, StringComparer.CurrentCultureIgnoreCase)
                : src.OrderByDescending(g => g.ExePath, StringComparer.CurrentCultureIgnoreCase),
            _ => _extAsc
                ? src.OrderBy(g => g.Count).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                : src.OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
        };

        return Sort(assigned).Concat(Sort(unassigned)).ToList();
    }

    private static int StatusRank(string status) => status switch
    {
        "默认程序失效" => 0,
        "有项会弹框" => 1,
        "与设定不同" => 2,
        "正常" => 3,
        "已清除" => 4,
        _ => 5
    };

    private FrameworkElement BuildExtHeader(int apps, int exts)
    {
        var g = new Grid { Margin = new Thickness(16, 4, 16, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

        g.Children.Add(SortCell($"应用（{apps}）", "name", 0));
        g.Children.Add(SortCell($"后缀（{exts}）", "count", 1));
        g.Children.Add(SortCell("状态", "status", 2));
        g.Children.Add(SortCell("程序路径", "path", 3));

        var tip = Ui.Text("定位", 11.5, "Text3");
        tip.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(tip, 4);
        g.Children.Add(tip);
        return g;
    }

    private FrameworkElement SortCell(string text, string key, int col)
    {
        var arrow = _extSort == key ? (_extAsc ? " ▲" : " ▼") : " ⇅";
        var btn = new Button
        {
            Content = Ui.Text(text + arrow, 11.5, "Text3"),
            Style = (Style)Application.Current.Resources["IconBtn"],
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0),
            Height = 24,
            Width = double.NaN
        };
        btn.Click += (_, _) =>
        {
            if (_extSort == key) _extAsc = !_extAsc;
            else { _extSort = key; _extAsc = true; }
            Render();
        };
        Grid.SetColumn(btn, col);
        return btn;
    }

    private FrameworkElement BuildAppRow(AppGroup group, int totalExts)
    {
        var g = new Grid { Margin = new Thickness(16, 9, 16, 9) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

        // 应用
        var nameBox = Ui.V(2);
        var nameRow = Ui.H(6);
        nameRow.Children.Add(Ui.Text(group.Name, 12.5, group.Unassociated ? "Text3" : "Text", FontWeights.SemiBold));
        nameRow.Children.Add(Ui.Tag($"{group.Count}", "Text3", "Surface2"));
        if (group.StoreApp) nameRow.Children.Add(Ui.Tag("商店应用", "Text3", "Surface2"));
        nameBox.Children.Add(nameRow);
        nameBox.Children.Add(Ui.Text(group.StatusDetail, 11, group.Abnormal > 0 ? "Amber" : "Text3", null, false));
        g.Children.Add(nameBox);

        // 后缀
        var exts = Ui.Text(group.ExtsText, 12, group.Unassociated ? "Text3" : "Text2", null, true);
        exts.VerticalAlignment = VerticalAlignment.Center;
        exts.MaxHeight = 34;
        exts.LineHeight = 16;
        exts.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        exts.ToolTip = group.ExtDetail;
        Grid.SetColumn(exts, 1);
        g.Children.Add(exts);

        // 状态
        var (color, bg) = group.Status switch
        {
            "正常" => ("Green", "Surface2"),
            "有项会弹框" => ("Amber", "Surface2"),
            "与设定不同" => ("Amber", "Surface2"),
            "默认程序失效" => ("Red", "RedDim"),
            _ => ("Text3", "Surface2")
        };
        var tag = Ui.Tag(group.Status, color, bg);
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        tag.ToolTip = group.ExtDetail;
        Grid.SetColumn(tag, 2);
        g.Children.Add(tag);

        // 路径
        var pathText = group.ExePath.Length > 0 ? group.ExePath
            : group.StoreApp ? "应用商店应用（无 exe 路径）"
            : "—";
        var path = Ui.Text(pathText, 11, "Text3");
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        path.ToolTip = group.ExePath.Length > 0 ? group.ExePath : (group.Note.Length > 0 ? group.Note : null);
        Grid.SetColumn(path, 3);
        path.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(path);

        // 定位（在资源管理器里选中 exe，不是启动它）
        var locate = Ui.Btn("定位", () =>
        {
            if (group.ExePath.Length > 0) Sys.RevealFile(group.ExePath);
            else Dialog.Info("没有程序路径", "这些后缀还没有默认程序。");
        }, "BtnMini");
        locate.IsEnabled = group.ExePath.Length > 0;
        locate.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(locate, 4);
        locate.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(locate);

        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
        row.ToolTip = $"{group.Count} / {totalExts} 个后缀由它接手\n{group.StatusDetail}\n{group.ExtDetail}" +
                      (group.Note.Length > 0 ? "\nProgID：" + group.Note : "");
        return row;
    }

    private FrameworkElement BuildGuidanceCard()
    {
        var box = Ui.V(6);
        box.Children.Add(Ui.Text("在 Windows 11 里改默认程序", 13, "Text", FontWeights.SemiBold));
        box.Children.Add(Ui.Text("①　设置 → 应用 → 默认应用 → 「按文件类型选择默认值」，找到后缀点进去选程序。", 11.5, "Text2", null, true));
        box.Children.Add(Ui.Text("②　或右键文件 → 打开方式 → 选择其他应用 → 勾选「始终使用此应用打开 .xxx 文件」。", 11.5, "Text2", null, true));
        box.Children.Add(Ui.Text("本工具不代写 UserChoice：Win11 有 UCPD 拦截和 Hash 校验，强写会被回滚，反而可能让关联彻底失效。"
            + "所以这里只负责「告诉你现在是谁、有没有坏」，改的动作交给系统。", 11.5, "Text3", null, true));

        var open = Ui.Btn("打开默认应用设置", () =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:defaultapps")
                { UseShellExecute = true });
                Log.Info("assoc.settings", "defaultapps", "打开系统默认应用设置", "ok");
            }
            catch (Exception ex)
            {
                Log.Error("assoc.settings", "defaultapps", "打开系统设置", ex);
                Dialog.Info("打开失败", ex.Message);
            }
        }, "Btn");
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 4, 0, 0);
        box.Children.Add(open);

        var card = Ui.Card(box, new Thickness(16, 12, 16, 14), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 12);
        return card;
    }

    /// <summary>
    /// v0.4.5 遗留：旧版只对第一条登记项写 NoOpenWith，于是「关掉了却还在」。
    /// 这里把欠的登记项一次补齐，而不是让用户自己一个个再点一遍（他们并不知道要点几次）。
    /// </summary>
    private FrameworkElement BuildPartialBanner(List<AssocScanner.AppCandidate> partial)
    {
        var box = Ui.V(6);
        box.Children.Add(Ui.Text($"{partial.Count} 个程序只关掉了一部分登记项", 13, "Amber", FontWeights.SemiBold));
        box.Children.Add(Ui.Text("同一个程序可能用多条键登记（空壳 .exe + 多个 ProgID，例如 HBuilderX 有 4 条）。"
            + "旧版本只关了其中一条，所以「打开方式」里还看得见。", 11.5, "Text3", null, true));

        var lines = Ui.V(2);
        foreach (var c in partial.Take(4))
            lines.Children.Add(Ui.Text($"{c.Name}　{c.BlockDetail}　{c.Exe}", 11.5, "Text2", null, true));
        if (partial.Count > 4) lines.Children.Add(Ui.Text($"另有 {partial.Count - 4} 个…", 11, "Text3"));
        box.Children.Add(lines);

        var btns = Ui.H(6);
        btns.Children.Add(Ui.Btn("全部补齐", () =>
        {
            int ok = 0;
            foreach (var c in partial)
            {
                var (done, _) = AssocScanner.SetBlocked(c, true);
                if (done) ok++;
            }
            _candidates = AssocScanner.ScanCandidates();
            Render();
            Status.Set($"已补齐 {ok}/{partial.Count} 个程序的全部登记项");
            var left = _candidates.Count(c => c.Partial);
            if (left > 0) Dialog.Info("仍有未补齐", $"{left} 个程序还有登记项没写上，详见日志 assoc.block。");
        }, "Btn"));
        btns.Children.Add(Ui.Btn("本次忽略", () => { _ignorePartial = true; Render(); }, "BtnMini"));
        box.Children.Add(btns);

        var border = Ui.Card(box, new Thickness(14, 12, 14, 12), "Surface", 8, "Line");
        border.SetResourceReference(Border.BorderBrushProperty, "Amber");
        border.Margin = new Thickness(0, 0, 0, 12);
        return border;
    }

    private void BuildAppsTab()
    {
        if (_page == null) return;

        if (_candidates.Count == 0)
        {
            _candidates = AssocScanner.ScanCandidates();
        }

        var partial = _candidates.Where(c => c.Partial).ToList();
        if (partial.Count > 0 && !_ignorePartial)
            _page.Children.Add(BuildPartialBanner(partial));

        var tools = Ui.H(10);
        tools.Children.Add(Ui.Btn("刷新列表", () => { _candidates = AssocScanner.ScanCandidates(); Render(); }, "Btn"));

        var sorts = Ui.H(4);
        void AddSort(string id, string label)
            => sorts.Children.Add(Ui.Btn(label, () => { _appSort = id; Render(); }, _appSort == id ? "BtnPrimary" : "Btn"));
        AddSort("name", "名称 A→Z");
        AddSort("nameDesc", "名称 Z→A");
        AddSort("state", "显示中的在前");
        tools.Children.Add(sorts);

        tools.Children.Add(Ui.Text("开关 = 是否出现在「打开方式」候选里；关闭会给该程序的全部登记项写 NoOpenWith，并清掉历史痕迹，只影响本用户。", 11.5, "Text3", null, true));
        tools.Margin = new Thickness(0, 0, 0, 8);
        _page.Children.Add(tools);

        var list = _appSort switch
        {
            "nameDesc" => _candidates.OrderByDescending(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            "state" => _candidates.OrderBy(c => c.Blocked)
                                  .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => _candidates.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
        };

        if (list.Count == 0)
        {
            _page.Children.Add(Ui.Empty("没有枚举到候选程序"));
            return;
        }

        var box = Ui.V(0);
        foreach (var app in list) box.Children.Add(BuildAppRow(app));
        _page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
    }

    private FrameworkElement BuildAppRow(AssocScanner.AppCandidate app)
    {
        var g = new Grid { Margin = new Thickness(16, 8, 16, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });

        var text = Ui.V(2);
        var nameRow = Ui.H(8);
        nameRow.Children.Add(Ui.Text(app.Name, 12.5, app.Blocked ? "Text3" : "Text"));
        nameRow.Children.Add(Ui.Tag(app.Source, "Text3", "Surface2"));
        if (app.Blocked) nameRow.Children.Add(Ui.Tag("已从候选移除", "Text3", "Surface2"));
        else if (app.Partial) nameRow.Children.Add(Ui.Tag($"部分移除 {app.BlockDetail}", "Amber", "Surface2"));
        else if (app.SystemBlocked) nameRow.Children.Add(Ui.Tag("系统屏蔽", "Amber", "Surface2"));
        if (app.KeyCount > 1) nameRow.Children.Add(Ui.Tag($"{app.KeyCount} 个登记项", "Text3", "Surface2"));
        if (app.SupportedTypes > 0) nameRow.Children.Add(Ui.Tag($"限定 {app.SupportedTypes} 类", "Text3", "Surface2"));
        text.Children.Add(nameRow);
        text.Children.Add(Ui.Text(app.Path.Length > 0 ? app.Path : app.Exe, 11, "Text3", null, true));
        g.Children.Add(text);

        // 「定位」= 在资源管理器里选中这个 exe，不是把它启动起来
        var open = Ui.Btn("定位", () =>
        {
            if (app.Path.Length > 0) Sys.RevealFile(app.Path);
            else Dialog.Info("找不到路径", "该程序没有登记 shell\\open\\command。");
        }, "BtnMini");
        open.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(open, 1);
        open.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(open);

        // 系统级屏蔽（HKLM 写了 NoOpenWith）本工具改不了：只写 HKCU 无济于事。
        // 这时候开关要置灰并说明来源，而不是让人来回点、以为程序坏了。
        var sw = Ui.Switch(!app.Blocked && !app.SystemBlocked, v =>
        {
            var (ok, message) = AssocScanner.SetBlocked(app, !v);
            if (!ok) Dialog.Info("未生效", message);
            else Status.Set(message);

            _candidates = AssocScanner.ScanCandidates();
            Render();

            // 回读校验：用户反馈的正是「关了还在」，所以不能只信写入返回值。
            var now = _candidates.FirstOrDefault(c => c.Exe.Equals(app.Exe, StringComparison.OrdinalIgnoreCase));
            if (!v && now != null && !now.Blocked)
                Dialog.Info("仍有登记项没被屏蔽",
                    $"该程序还有 {now.KeyCount - now.BlockedKeys.Count} 个登记项没写上 NoOpenWith。\n" +
                    "可能被系统策略或杀软拦截，详见日志 assoc.block 记录。");
        }, !app.SystemBlocked);

        if (app.SystemBlocked)
        {
            sw.ToolTip = "这个程序被 Windows 或安装程序在系统级屏蔽了（HKLM\\Software\\Classes\\Applications 下带 NoOpenWith）。"
                + "本工具只改当前用户，撤不掉系统级屏蔽。";
            text.Children.Add(Ui.Text("Windows 自己把它从「打开方式」里屏蔽了（系统级），不受本开关控制。", 11, "Amber", null, true));
        }
        sw.ToolTip = "开启 = 出现在「打开方式」候选；关闭 = 从候选中移除（不卸载程序）";
        sw.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(sw, 2);
        sw.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(sw);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }

    private void BuildChangesTab()
    {
        if (_page == null) return;

        if (_changes.Items.Count == 0)
        {
            _page.Children.Add(Ui.Empty("还没有变更记录。本程序只记录自己确认写入成功的改动。"));
            return;
        }

        var box = Ui.V(0);
        foreach (var c in _changes.Items.AsEnumerable().Reverse().Take(200))
        {
            var g = new Grid { Margin = new Thickness(16, 8, 16, 8) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            g.Children.Add(Ui.Text(c.Time, 11.5, "Text3"));
            var ext = Ui.Text(c.Ext, 12, "Text");
            Grid.SetColumn(ext, 1);
            g.Children.Add(ext);

            var detail = Ui.V(2);
            detail.Children.Add(Ui.Text($"{AssocScanner.FriendlyName(c.Old)} → {AssocScanner.FriendlyName(c.New)}", 11.5, "Text2", null, true));
            if (c.Suspect.Length > 0) detail.Children.Add(Ui.Text("疑似原因：" + c.Suspect, 11, "Text3"));
            Grid.SetColumn(detail, 2);
            g.Children.Add(detail);

            var tag = Ui.Tag(c.Source, c.Source == "本程序" ? "Green" : "Text3", "Surface2");
            Grid.SetColumn(tag, 3);
            g.Children.Add(tag);

            box.Children.Add(new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = Theme.Get("RowLine"),
                Child = g
            }.HoverRow());
        }

        _page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
        _page.Children.Add(Ui.Text("弱归因未在 v0.1 实现：两次启动之间的改动只能看到最后一次，且不输出确切进程名。",
            11.5, "Text3", null, true).WithMargin(2, 12, 0, 0));
    }

    protected override FrameworkElement CreateSettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("默认程序 设置", "体检行为与记录策略。"));

        var box = Ui.V(0);
        box.Children.Add(ToggleRow("进入页面自动体检", "打开后每次进入都会重扫白名单。",
            () => AppConfig.I.DefaultApp.AutoCheck, v => { AppConfig.I.DefaultApp.AutoCheck = v; AppConfig.I.Save(); }));
        box.Children.Add(ToggleRow("与上次设定不一致时提示", "关掉只是不显示提示条，基线照常记录。",
            () => AppConfig.I.DefaultApp.DriftPrompt, v => { AppConfig.I.DefaultApp.DriftPrompt = v; AppConfig.I.Save(); }));
        box.Children.Add(ToggleRow("记录本程序写入的改动", "关掉后本程序落定的变更不进变更记录，设定值仍更新。",
            () => AppConfig.I.DefaultApp.RecordOwnChanges, v => { AppConfig.I.DefaultApp.RecordOwnChanges = v; AppConfig.I.Save(); }));

        var maxRow = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        maxRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        maxRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var maxText = Ui.V(2);
        maxText.Children.Add(Ui.Text("变更记录保留条数", 13, "Text"));
        maxText.Children.Add(Ui.Text("超出后淘汰最旧，范围 20~2000，默认 200。", 11.5, "Text3"));
        maxRow.Children.Add(maxText);

        var input = Ui.Input(AppConfig.I.DefaultApp.MaxChanges.ToString());
        input.Width = 80;
        input.LostFocus += (_, _) =>
        {
            if (int.TryParse(input.Text, out var v))
            {
                AppConfig.I.DefaultApp.MaxChanges = Math.Clamp(v, 20, 2000);
                AppConfig.I.Save();
                Status.Set($"变更记录上限 {AppConfig.I.DefaultApp.MaxChanges}");
            }
        };
        Grid.SetColumn(input, 1);
        maxRow.Children.Add(input);
        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = maxRow
        });

        page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));

        var listCount = AppConfig.I.DefaultApp.Families.Sum(f => f.Value.Count);
        page.Children.Add(Ui.Text($"白名单：{listCount} 个后缀，分 {AppConfig.I.DefaultApp.Families.Count} 族。本版不提供 UI 增删，改 data\\config.dat 需谨慎。",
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
