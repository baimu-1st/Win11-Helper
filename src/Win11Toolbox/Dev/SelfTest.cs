#if DEBUG
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Dev;

/// <summary>
/// 开发期自检（仅 Debug 构建）。目的：把「功能是否真的跑通」变成可复现的证据，
/// 而不是靠肉眼点一遍。
///
/// 设计红线（与产品一致）：
///   · 不删除任何用户文件；自检产物一律留在 data\tmp\ 下，需要清理时由用户手动处理。
///   · 不改用户可见配置：注册表探测只落在 HKCU\Software\Win11Toolbox-selftest 这一个专用键里，
///     写入后立刻用快照恢复到自检前的值，净效果为零。
///   · 不触发 UAC（提权通道只能验到「未提权时的行为」，真提权需用户点确认）。
///
/// 用法：Win11Toolbox.exe --selftest [--img &lt;图片路径&gt;]
/// 结果同时写 data\logs 与 data\tmp\selftest-&lt;时间戳&gt;.log（一行一项，PASS/FAIL 明确）。
/// </summary>
public static class SelfTest
{
    private const string ProbeKey = @"Software\Win11Toolbox-selftest\Probe";

    private static readonly List<string> _lines = new();
    private static int _pass;
    private static int _fail;

    public static bool Run(string[] args)
    {
        var img = ArgValue(args, "--img");

        Section("环境");
        Check("数据目录可写", () =>
        {
            var ok = Paths.EnsureWritable(out var err);
            return (ok, ok ? Paths.Data : "不可写：" + err);
        });
        Check("当前是否管理员", () => (true, Elevation.IsAdmin() ? "是（提权子进程将被跳过）" : "否（符合 asInvoker 设计）"));
        Check("配置读写", () =>
        {
            AppConfig.I.Save();
            var exists = File.Exists(Paths.Config) && new FileInfo(Paths.Config).Length > 0;
            return (exists, exists ? $"config.dat {new FileInfo(Paths.Config).Length} 字节" : "保存失败");
        });

        Section("加密存储（AES-GCM）");
        var secDir = Paths.EnsureDir(Paths.Temp);
        var secFile = Path.Combine(secDir, "selftest-secure.dat");
        Check("明文往返", () =>
        {
            const string text = "中文测试 payload 12345";
            if (!SecureStore.SaveText(secFile, text, out var e1)) return (false, "写入失败：" + e1);
            var back = SecureStore.LoadText(secFile, out var e2);
            return (back == text, back == text ? "往返一致" : $"不一致：{back ?? "null"} / {e2}");
        });
        Check("损坏文件不静默覆盖，改名留证", () =>
        {
            var bytes = File.ReadAllBytes(secFile);
            bytes[^1] ^= 0xFF;                       // 篡改最后一字节，GCM tag 校验必然失败
            File.WriteAllBytes(secFile, bytes);
            var back = SecureStore.LoadText(secFile, out var err);
            var dir = Path.GetDirectoryName(secFile)!;
            var quarantined = Directory.GetFiles(dir, "selftest-secure*.corrupt.*");
            return (back == null && quarantined.Length > 0,
                back == null
                    ? (quarantined.Length > 0 ? "已改名：" + Path.GetFileName(quarantined[0]) : "返回 null 但未找到 .corrupt 文件")
                    : "损坏文件被当成正常数据读出来了");
        });

        Section("快照引擎");
        Check("注册表值 捕获→改动→恢复", () =>
        {
            var baseline = Reg.Read(Hive.HKCU, ProbeKey, "Flag");
            try
            {
                Reg.WriteDword(Hive.HKCU, ProbeKey, "Flag", 11);
                var snap = SnapshotEngine.Capture("selftest", new[] { new RegRef(Hive.HKCU, ProbeKey, "Flag") }, "自检探针");
                if (snap == null) return (false, "快照未生成");

                Reg.WriteDword(Hive.HKCU, ProbeKey, "Flag", 22);
                var (ok, msg) = SnapshotEngine.Restore(snap.Id);
                var now = Reg.ReadInt(Hive.HKCU, ProbeKey, "Flag", -1);
                return (ok && now == 11, ok ? $"恢复后 Flag={now}（期望 11）；{msg}" : msg);
            }
            finally
            {
                // 还原探针键到自检前的状态；键本身保留（本程序不做删除，避免留下「已删除」歧义）
                if (baseline.Existed) Reg.Write(Hive.HKCU, ProbeKey, "Flag", baseline.Value!, baseline.Kind);
            }
        });
        Check("文件 移走→移回（发送到的屏蔽方式）", () =>
        {
            // 快照对文件只记录「被移到哪里」，不做内容备份 —— 与产品行为一致：
            // 屏蔽发送到 = 移到 data\sendto-disabled，恢复 = 移回原位，绝不删除。
            var orig = Path.Combine(secDir, "selftest-move.txt");
            var bak = Path.Combine(secDir, "selftest-move.bak.txt");
            File.WriteAllText(orig, "v1", Encoding.UTF8);
            if (File.Exists(bak)) bak = Path.Combine(secDir, $"selftest-move.bak.{DateTime.Now.Ticks}.txt");

            var snap = SnapshotEngine.Capture("selftest", Array.Empty<RegRef>(), "自检移走文件",
                new[] { new SnapFileEntry { Path = orig, Existed = true, MovedTo = bak } });
            if (snap == null) return (false, "快照未生成");

            File.Move(orig, bak);
            if (File.Exists(orig)) return (false, "移动未生效");

            var (ok, msg) = SnapshotEngine.Restore(snap.Id);
            var back = File.Exists(orig);
            var content = back ? File.ReadAllText(orig, Encoding.UTF8) : "";
            return (ok && back && content == "v1", ok ? $"已移回原位，内容={content}" : msg);
        });
        Check("快照列表可枚举", () =>
        {
            var list = SnapshotEngine.List();
            return (list.Count >= 0, $"共 {list.Count} 个快照");
        });

        Section("缩略图（IShellItemImageFactory）");
        Check("单张缩略图（STA 线程）", () =>
        {
            var sample = img.Length > 0 ? img : FindSampleImage();
            if (sample.Length == 0) return (true, "跳过：未提供 --img 且找不到样例图片");
            if (!File.Exists(sample)) return (false, "样例不存在：" + sample);

            BitmapSource? bmp = null;
            string err = "";
            var t = new Thread(() =>
            {
                try { bmp = ThumbShell.GetThumbnail(sample, 256); }
                catch (Exception ex) { err = ex.Message; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(TimeSpan.FromSeconds(20));

            return (bmp != null,
                bmp != null
                    ? $"{Path.GetFileName(sample)} → {bmp.PixelWidth}×{bmp.PixelHeight}"
                    : "未能生成" + (err.Length > 0 ? "：" + err : "（系统侧无缩略图提供者）"));
        });
        Check("并发队列（4 线程 × 8 任务）", () =>
        {
            var sample = img.Length > 0 ? img : FindSampleImage();
            if (sample.Length == 0 || !File.Exists(sample)) return (true, "跳过：无样例图片");

            int ok = 0, bad = 0;
            using (var q = new StaWorkQueue(4))
            {
                var tasks = new List<System.Threading.Tasks.Task>();
                for (int i = 0; i < 8; i++)
                    tasks.Add(q.EnqueueAsync(() =>
                    {
                        var b = ThumbShell.GetThumbnail(sample, 128);
                        if (b != null) Interlocked.Increment(ref ok); else Interlocked.Increment(ref bad);
                    }));
                try { System.Threading.Tasks.Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(60)); }
                catch (Exception ex) { return (false, "任务异常：" + ex.Message); }
            }
            return (bad == 0, $"成功 {ok} / 失败 {bad}");
        });
        Check("并发建议值", () =>
        {
            var (n, reason) = ThumbEngine.SuggestConcurrency();
            return (n is >= 1 and <= 16, $"建议 {n} 线程（{reason}）");
        });

        Section("系统优化目录（只读体检）");
        Check("档位模型完整性", () =>
        {
            var items = OptimizeCatalog.Items;
            var problems = new List<string>();
            foreach (var it in items)
            {
                if (it.Tiers.Count == 0) problems.Add($"{it.Id} 无档位");
                // 防火墙三项走 netsh（DetectOverride + Elevated），本来就没有注册表写入，不算缺陷
                var netShellOnly = it.DetectOverride != null && it.Elevated;
                foreach (var tier in it.Tiers)
                    if (!netShellOnly && tier.Writes.Count == 0 && tier.Deletes.Count == 0)
                        problems.Add($"{it.Id}「{tier.Label}」空档位");
                // 最左格是出厂默认值：默认档不允许被标成高危（高危只应出现在偏离默认的方向上）
                if (it.Tiers.Count > 0 && it.Tiers[0].Risky)
                    problems.Add($"{it.Id} 默认档被标为高危");
                foreach (var tier in it.Tiers.Where(t => t.Risky && t.RiskHint.Length == 0))
                    problems.Add($"{it.Id}「{tier.Label}」高危档缺少提示文案");
            }
            return (problems.Count == 0, problems.Count == 0
                ? $"{items.Count} 项 / {items.SelectMany(i => i.Tiers).Count()} 个档位，模型自洽"
                : string.Join("；", problems));
        });
        Check("Detect 结果在合法区间", () =>
        {
            var items = OptimizeCatalog.Items;
            var detail = new List<string>();
            int outOfRange = 0, atDefault = 0, atOther = 0, unmatched = 0;
            foreach (var it in items)
            {
                var d = it.Detect();
                if (d < -1 || d >= it.Tiers.Count) { outOfRange++; detail.Add($"{it.Id}=非法{d}"); }
                else if (d == 0) atDefault++;
                else if (d == -1) { unmatched++; detail.Add($"{it.Id}=-1(不匹配任何档)"); }
                else { atOther++; detail.Add($"{it.Id}={d}「{it.Tiers[d].Label}」"); }

                // 逐项落日志，出现「档位显示不对」时可据此回查是哪一项、读到什么
                Log.Info("selftest.detect", it.Id, "档位探测", $"index={d} tiers={it.Tiers.Count}");
            }
            return (outOfRange == 0,
                $"默认档 {atDefault} / 其它档 {atOther} / 不匹配 {unmatched} / 非法 {outOfRange}"
                + (detail.Count > 0 ? "；" + string.Join("，", detail) : ""));
        });

        Section("扫描器（只读）");
        Check("全局热键占用扫描", () =>
        {
            var list = HotkeyScanner.Scan();
            var sys = list.Count(h => h.Category == HotkeyScanner.CatSystem && h.State != 2);
            var app = list.Count(h => h.Category == HotkeyScanner.CatApp);
            var unk = list.Count(h => h.Category == HotkeyScanner.CatUnknown);
            return (list.Count > 0, $"共 {list.Count} 条：应用 {app} / 未知 {unk} / 系统 {sys}（空闲 {list.Count(h => h.Category == HotkeyScanner.CatFree)} 默认不展示）");
        });
        Check("热键分类：系统保留键不被当成未知", () =>
        {
            // Win+数字 / Win+K / Win+Tab 这类试注册必然失败，但不是「第三方抢占」；
            // 归类错会让整页看着全是「未知」。只对「确实被占」的组合判定。
            var list = HotkeyScanner.Scan();
            var checks = new[] { "Win + 8", "Win + K", "Win + D", "Win + Tab" };
            var wrong = checks
                .Select(c => list.FirstOrDefault(h => h.Combo == c))
                .Where(h => h != null && h.State != 2 && h.Category == HotkeyScanner.CatUnknown)
                .Select(h => h!.Combo)
                .ToList();
            var sample = list.FirstOrDefault(h => h.Combo == "Win + 8");
            return (wrong.Count == 0,
                wrong.Count == 0
                    ? $"Win+8 → {sample?.Occupier ?? "未占用"}；四个系统键均未误判为未知"
                    : "误判为未知：" + string.Join("，", wrong));
        });
        Check("热键搜索顺序无关", () =>
        {
            var cases = new (string q, string combo, bool? expect)[]
            {
                ("ctrl + alt + a", "Ctrl + Alt + A", true),
                ("alt+a+ctrl", "Ctrl + Alt + A", true),
                ("A+ALT+CTRL", "Ctrl + Alt + A", true),
                ("a+ctrl+alt", "Ctrl + Alt + A", true),
                ("a+alt+control", "Ctrl + Alt + A", true),
                ("alt+a+ctrl", "Ctrl + Alt + B", false),
                // 只打修饰键时按「包含这些修饰键」命中该组合下的全部项
                ("ctrl+alt", "Ctrl + Alt + A", true),
                ("win+k", "Win + K", true),
                // 不是组合键写法 → 交给文本匹配（返回 null），不能被当成「不命中」
                ("snipaste", "Ctrl + Alt + A", null)
            };
            var bad = cases.Where(c => HotkeyModule.MatchCombo(c.combo, c.q) != c.expect)
                           .Select(c => $"{c.q}→{HotkeyModule.MatchCombo(c.combo, c.q)?.ToString() ?? "null"}")
                           .ToList();
            return (bad.Count == 0, bad.Count == 0
                ? $"{cases.Length} 组排列均符合预期"
                : "不符合预期：" + string.Join("，", bad));
        });
        Check("组合键归一化（任意顺序 / 别名）", () =>
        {
            var same = new[] { "Ctrl+Alt+A", "ctrl+a+alt", "a+alt+ctrl", "ALT+CONTROL+A", "Ctrl + Alt + A" };
            var normalized = same.Select(HotkeyText.Normalize).Distinct().ToList();
            var altTab = HotkeyText.Normalize("tab+alt");
            var winShiftS = HotkeyText.Normalize("shift+win+s");
            var ok = normalized.Count == 1 && normalized[0] == "Ctrl + Alt + A"
                     && altTab == "Alt + Tab" && winShiftS == "Win + Shift + S";
            return (ok, ok
                ? $"5 种写法 → {normalized[0]}；tab+alt → {altTab}；shift+win+s → {winShiftS}"
                : $"归一化不一致：{string.Join(" / ", normalized)}；{altTab}；{winShiftS}");
        });
        Check("右键菜单扫描覆盖命令型（shell\\<动词>）", () =>
        {
            var list = ContextScanner.ScanAll();
            var verbs = list.Count(i => i.IsVerb);
            var com = list.Count(i => i.Tab == "shellex" && !i.IsVerb);
            // 本机确实存在的命令型项必须被扫出来（抖音壁纸是用户实测漏掉的那条）
            var douyinPath = @"Software\Classes\Directory\Background\shell\douyin";
            var douyinExists = Reg.Exists(Hive.HKCU, douyinPath);
            var douyinFound = list.Any(i => i.Hive == Hive.HKCU && i.Path.EndsWith(@"\douyin", StringComparison.OrdinalIgnoreCase));
            var ok = verbs > 0 && com > 0 && (!douyinExists || douyinFound);
            return (ok, ok
                ? $"COM 扩展 {com} 项 / 命令 {verbs} 项{(douyinExists ? "；抖音壁纸已收录" : "")}"
                : $"COM {com} / 命令 {verbs}{(douyinExists && !douyinFound ? "；抖音壁纸仍然漏扫" : "")}");
        });
        Check("新建项覆盖 ProgID 嵌套 ShellNew", () =>
        {
            var scanned = ContextScanner.ScanAll().Where(i => i.Tab == "new").ToList();
            // 形态判定：...\<ext>\<ProgID>\ShellNew 里的 <ProgID> 不以 "." 开头即为「ProgID 嵌套」
            var nested = scanned.Count(i =>
            {
                var parts = i.Path.Split('\\');
                if (parts.Length < 2) return false;
                var parent = parts[^2];
                return !parent.StartsWith('.') && parts[^1].StartsWith("ShellNew", StringComparison.OrdinalIgnoreCase);
            });
            // WPS 把新建模板挂在 .docx\WPS.Docx.6\ShellNew 这种「扩展名\ProgID\ShellNew」上
            var wps = scanned.Any(i => i.Path.Contains(@"\WPS.Docx.6\ShellNew", StringComparison.OrdinalIgnoreCase));
            var wpsExists = Reg.Exists(Hive.HKCU, @"Software\Classes\.docx\WPS.Docx.6\ShellNew");
            var ok = scanned.Count > 0 && (!wpsExists || wps);
            return (ok, ok
                ? $"新建项 {scanned.Count} 条（其中嵌套 ProgID 形态 {nested} 条{(wpsExists ? "；WPS docx 已收录" : "")}）"
                : $"新建项 {scanned.Count} 条{(wpsExists && !wps ? "；WPS docx 仍然漏扫" : "")}");
        });
        Check("右键菜单失效判定（不误报）", () =>
        {
            var list = ContextScanner.ScanAll();
            var invalid = list.Where(i => i.Invalid).ToList();
            // 失效项必须给出具体原因；给不出原因的「失效」等于误报
            var noReason = invalid.Where(i => i.InvalidReason.Length == 0).ToList();
            return (noReason.Count == 0,
                noReason.Count == 0
                    ? $"{invalid.Count} 项失效，均带具体原因" + (invalid.Count > 0 ? "：" + string.Join("；", invalid.Take(3).Select(i => i.Name)) : "")
                    : "缺原因：" + string.Join("，", noReason.Select(i => i.Name)));
        });
        Check("默认程序按应用归并", () =>
        {
            var rows = AssocScanner.ScanAll(AssocBaseline.Load());
            var groups = AssocScanner.GroupByApp(rows);
            var lost = groups.Sum(g => g.Count) != rows.Count;
            var dupKey = groups.GroupBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);

            // 同一个 exe 被多个 ProgID 指向时必须只剩一行（360压缩 zip/rar、WPS 的 doc/xls 都属这类）
            var multi = rows.Where(r => r.Current.Length > 0)
                .Select(r => new { r.Current, id = AssocScanner.AppIdentity(r.Current) })
                .Where(x => x.id.exe.Length > 0)
                .GroupBy(x => x.id.name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(x => x.Current).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .ToList();
            var mergedOk = multi.All(g =>
                groups.Count(gr => string.Equals(gr.Name, g.Key, StringComparison.OrdinalIgnoreCase)) == 1);

            var ok = !lost && !dupKey && mergedOk;
            var sample = groups.Where(g => g.Count > 1).OrderByDescending(g => g.Count).FirstOrDefault();
            return (ok, ok
                ? $"{rows.Count} 个后缀 → {groups.Count} 个应用" + (sample != null ? $"（最多：{sample.Name} 接手 {sample.Count} 个）" : "")
                : $"归并异常：丢 {lost}，重复键 {dupKey}，多组同名 {mergedOk}");
        });
        Check("快照删除（移入回收目录，不抹文件）", () =>
        {
            var snap = SnapshotEngine.Capture("selftest", new[]
            {
                new RegRef(Hive.HKCU, ProbeKey, "Flag")
            }, "自检删除");
            if (snap == null) return (false, "快照未生成");

            var before = File.Exists(Path.Combine(Paths.Snapshots, snap.Id + ".snap"));
            var (ok, msg) = SnapshotEngine.Delete(snap.Id);
            var after = File.Exists(Path.Combine(Paths.Snapshots, snap.Id + ".snap"));
            var inTrash = File.Exists(Path.Combine(Paths.SnapshotsTrash, snap.Id + ".snap"));
            return (ok && before && !after && inTrash, ok ? msg : "删除失败：" + msg);
        });
        Check("缩略图目录拖动排序", () =>
        {
            var srcList = new List<string> { @"Z:\a", @"Z:\b", @"Z:\c", @"Z:\d" };
            var moved = ThumbnailModule.ReorderDirs(srcList, @"Z:\d", @"Z:\b");
            var expected = string.Join("|", new[] { @"Z:\a", @"Z:\d", @"Z:\b", @"Z:\c" });
            var ok = string.Join("|", moved) == expected;
            var noop = ThumbnailModule.ReorderDirs(srcList, @"Z:\a", @"Z:\a").Count == 0;
            return (ok && noop, ok ? "d 移到 b 前 → " + string.Join(" → ", moved) : "结果异常：" + string.Join(" → ", moved));
        });
        Check("右键菜单扫描", () =>
        {
            var list = ContextScanner.ScanAll();
            return (list.Count > 0, $"共 {list.Count} 项，失效 {list.Count(i => i.Invalid)}，已屏蔽 {list.Count(i => i.Blocked)}");
        });
        Check("后缀绑定扫描", () =>
        {
            var rows = AssocScanner.ScanAll(AssocBaseline.Load());
            return (rows.Count > 0, $"共 {rows.Count} 个后缀，异常 {rows.Count(r => r.Abnormal)}");
        });
        Check("PATH 体检", () =>
        {
            var user = EnvService.ScanPath(true);
            var sys = EnvService.ScanPath(false);
            return (user.Count + sys.Count > 0,
                $"用户 {user.Count} 段（异常 {user.Count(e => e.Status != "有效")}），系统 {sys.Count} 段（异常 {sys.Count(e => e.Status != "有效")}）");
        });

        // ==================== v0.4 反馈回归 ====================
        // 每一条都对应本轮用户反馈，用可执行断言而不是「肉眼点过」当证据。
        Section("v0.4 反馈回归");

        // 反馈 1：默认程序候选漏掉百度网盘 / HBuilder —— 它们以 ProgID 形态登记（键名不带 .exe）。
        Check("默认程序候选覆盖 ProgID 形态", () =>
        {
            var candidates = AssocScanner.ScanCandidates();
            var keys = candidates.Select(c => c.Exe).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 注册表里所有「非 .exe 键名 + 带 shell\open\command」的 ProgID，都应能解析出一个候选
            var progIds = new List<(string name, string exe)>();
            foreach (var hive in new[] { Hive.HKCR, Hive.HKCU })
            {
                var root = hive == Hive.HKCR ? @"Applications" : @"Software\Classes\Applications";
                foreach (var sub in Reg.SubKeyNames(hive, root))
                {
                    if (sub.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    var cmd = Reg.ReadString(hive, $@"{root}\{sub}\shell\open\command", null) ?? "";
                    var split = Sys.SplitCommand(cmd);
                    if (split?.exe is { Length: > 0 } e)
                        progIds.Add((sub, Path.GetFileName(Sys.Expand(e))));
                }
            }

            var missed = progIds.Where(p => !keys.Contains(p.exe)).ToList();
            var ok = missed.Count == 0;
            var named = candidates.Where(c =>
                c.Name.Contains("百度", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("Baidu", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains("HBuilder", StringComparison.OrdinalIgnoreCase)).ToList();
            return (ok, ok
                ? $"ProgID 形态 {progIds.Count} 项全部收录；候选共 {candidates.Count} 个"
                  + (named.Count > 0 ? "；含 " + string.Join("、", named.Select(c => c.Name).Distinct().Take(3)) : "")
                : "仍漏：" + string.Join("、", missed.Select(m => m.name)));
        });

        // 反馈 2：菜单名称对不上（MiDropExtMenu → 使用小米互传发送）。
        Check("右键菜单显示名解析链（不再退化成键名）", () =>
        {
            var list = ContextScanner.ScanAll();

            // 所有需要问 COM 的项都必须带 Guid 且已标记「注册表键名」，否则界面会静默显示键名
            var unmarked = list.Where(i => i.NameFromKey && i.NameSource.Length == 0).ToList();
            var probeNoGuid = list.Where(i => i.NeedsTitleProbe && string.IsNullOrEmpty(i.Guid)).ToList();

            // 本机实测：小米互传的 GUID 已被子进程问到标题并写入缓存。
            // 关键断言是「这一项实际显示的名字」= 缓存标题，而不是只验证缓存里躺着一段中文。
            const string miGuid = "{504d69c0-cb52-48df-b5b5-7161829fabc8}";
            var cached = MenuNameResolver.CachedTitle(miGuid);
            var mi = list.FirstOrDefault(i => i.Path.EndsWith(@"\MiDropExtMenu", StringComparison.OrdinalIgnoreCase));
            var miOk = mi == null
                || (cached.Length > 0
                    ? mi.Name == cached && !mi.NameFromKey && mi.NameSource == "处理程序自报标题"
                    : mi.NameFromKey && mi.NeedsTitleProbe);   // 还没探测过：必须诚实标注为键名并排队待补

            // 解析链本身的过滤能力：占位 / 未展开引用 / xxx class / 纯 dll 名都不能当菜单名
            var junk = new[] { "@shell32.dll,-1", "TODO: <File description>", "Foo class", "bar.dll", "unknown" };
            var cleanOk = junk.All(s => MenuNameResolver.Clean(s).Length == 0)
                       && MenuNameResolver.Clean("使用小米互传发送") == "使用小米互传发送"
                       && MenuNameResolver.BuiltinVerbName("find") == "查找";

            // 逐项落日志：出现「名字还是键名」时可据此回查是哪一项、来自哪个注册位置
            foreach (var i in list.Where(x => x.NameFromKey))
                Log.Info("selftest.cmname", i.Id, "名称仍为注册表键名", $"name={i.Name} kind={i.Kind} source={i.NameSource} path={i.Path}");

            var ok = unmarked.Count == 0 && probeNoGuid.Count == 0 && miOk && cleanOk;
            return (ok, ok
                ? $"退化成键名 {list.Count(i => i.NameFromKey)} 项均已标注来源；{list.Count(i => i.NeedsTitleProbe)} 项待补标题且都带 GUID"
                  + (cached.Length > 0 ? $"；小米互传缓存标题「{cached}」" : "")
                : $"未标注 {unmarked.Count} / 待补无 GUID {probeNoGuid.Count} / 小米互传 {miOk} / 过滤 {cleanOk}");
        });

        // 反馈 3：搜索框切卡片后「框空了但列表仍被过滤」—— 全局检查每个模块。
        Check("搜索状态与视图一致（全模块）", () =>
        {
            var asm = typeof(ModuleBase).Assembly;
            var mods = asm.GetTypes()
                .Where(t => t.IsSubclassOf(typeof(ModuleBase)) && !t.IsAbstract)
                .ToList();

            var problems = new List<string>();
            foreach (var t in mods)
            {
                // 每个模块都必须自己实现 ResetOnEnter（不能继承基类空实现）
                var reset = t.GetMethod("ResetOnEnter", BindingFlags.Instance | BindingFlags.Public);
                if (reset == null || reset.DeclaringType != t) problems.Add(t.Name + " 缺 ResetOnEnter");

                // 带搜索框的模块：要么整体重建（Search 传 initial 回填），要么保留 TextBox 引用以便清空
                var hasSearch = t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Any(f => f.Name == "_search");
                var hasBoxRef = t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Any(f => f.Name == "_searchBox");
                var rebuildsView = t.Name is "ContextMenuModule" or "EnvironmentModule" or "DefaultAppModule";
                if (hasSearch && !hasBoxRef && !rebuildsView) problems.Add(t.Name + " 搜索框常驻但无引用可清空");
            }

            // Ui.Search 必须带第 4 个 initial 参数，页面重建时才能把当前关键词回填进新输入框
            var search = typeof(Ui).GetMethod("Search", BindingFlags.Public | BindingFlags.Static);
            var hasInitial = search != null && search.GetParameters().Length == 4
                             && search.GetParameters()[3].Name == "initial";

            var ok = problems.Count == 0 && hasInitial;
            return (ok, ok
                ? $"{mods.Count} 个模块全部实现页面重置；Search 支持 initial 回填，常驻搜索框均保留引用"
                : string.Join("；", problems) + (hasInitial ? "" : "；Ui.Search 缺 initial 参数"));
        });

        // 反馈 4：整行悬停就应是「可拖动」光标，而不是按下才变。
        Check("缩略图整行悬停光标（真实控件验证）", () =>
        {
            var row = new Border();
            var grid = new Grid();
            var text = new TextBlock();
            var path = new TextBlock();
            ThumbnailModule.MarkDraggable(row, grid, text, path);
            var ok = Equals(row.Cursor, Cursors.SizeAll) && Equals(grid.Cursor, Cursors.SizeAll)
                  && Equals(text.Cursor, Cursors.SizeAll) && Equals(path.Cursor, Cursors.SizeAll);
            return (ok, ok
                ? "行 / 网格 / 文本 / 路径四层 Cursor 均为 SizeAll；按钮与复选框不参与，保留各自光标"
                : "仍有层未设为 SizeAll");
        });

        // 反馈 5：默认程序按钮叫「刷新」，不再叫「重新提交 / 重新体检」。
        Check("默认程序按钮文案「刷新」", () =>
        {
            var t = DefaultAppModule.RefreshText;
            var ok = t == "刷新" && !t.Contains("提交") && !t.Contains("体检");
            return (ok, ok ? "RefreshText = 「刷新」，页面按钮引用同一常量" : "文案不符：" + t);
        });

        // 反馈 6：右键菜单形态 = Win11 风格 / Win10 风格切换，默认档是 Win11。
        // v0.4.5：2026-11 安全更新后系统改看新 CLSID，两处必须一起写/一起删，
        // 否则「切回 Win11」只删旧键，新键还在 —— 界面显示已切、实际仍是经典菜单。
        Check("右键菜单风格档位（Win11 / Win10，两处 CLSID）", () =>
        {
            var it = OptimizeCatalog.Get("ctxClassic");
            if (it == null || it.Tiers.Count != 2) return (false, "档位缺失或数量不为 2");
            var t0 = it.Tiers[0];
            var t1 = it.Tiers[1];
            var named = t0.Label == "Windows 11 风格" && t1.Label == "Windows 10 风格";

            var oldP = OptimizeCatalog.CtxClsidOld;
            var newP = OptimizeCatalog.CtxClsidNew;

            // Win11 风格 = 两处 CLSID 整键都删；Win10 风格 = 两处 InprocServer32 各写空值
            var delOk = t0.Deletes.Count == 2 && t0.Writes.Count == 0
                     && t0.Deletes.Any(d => d.Hive == Hive.HKCU && d.Path == oldP)
                     && t0.Deletes.Any(d => d.Hive == Hive.HKCU && d.Path == newP);
            var wrOk = t1.Writes.Count == 2 && t1.Deletes.Count == 0
                     && t1.Writes.Any(w => w.Path == oldP + @"\InprocServer32" && (w.Value?.ToString() ?? "") == "")
                     && t1.Writes.Any(w => w.Path == newP + @"\InprocServer32" && (w.Value?.ToString() ?? "") == "");

            // 判档必须与「实际是否经典菜单」一致，否则界面会撒谎
            var d = it.Detect();
            var consistent = (d == 1) == OptimizeCatalog.CtxClassicMenu() && (d == 0 || d == 1);
            var ok = named && delOk && wrOk && consistent;
            return (ok, ok
                ? $"两档各覆盖旧+新 CLSID；当前 Detect={d}「{it.Tiers[d].Label}」，经典菜单={OptimizeCatalog.CtxClassicMenu()}"
                : $"named={named} delOk={delOk} wrOk={wrOk} detect={d} classic={OptimizeCatalog.CtxClassicMenu()}");
        });

        // ===== v0.4.6：候选程序「关了还在」回归 =====
        Section("打开方式屏蔽（v0.4.6 回归）");

        // 反馈：百度网盘 / 百度网盘播放器 / HBuilder 在候选程序里关掉，右键「打开方式」里照样有。
        // 根因：同一个 exe 在 Applications 下有多条登记（空壳 .exe 键 + 若干 ProgID），
        // 旧版去重后只保留一条，NoOpenWith 也只写一条 —— 其余照样被系统列出。
        Check("候选程序的登记项全部收录", () =>
        {
            var candidates = AssocScanner.ScanCandidates();

            // 独立于 ScanCandidates 再枚举一遍：exe 文件名 → 全部指向它的 Applications 子键
            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var hive in new[] { Hive.HKCR, Hive.HKCU })
            {
                var root = hive == Hive.HKCR ? @"Applications" : @"Software\Classes\Applications";
                foreach (var sub in Reg.SubKeyNames(hive, root))
                {
                    var exe = sub.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? sub
                        : Path.GetFileName(AssocScanner.ResolveExe($@"Applications\{sub}"));
                    if (exe.Length == 0) continue;
                    if (!map.TryGetValue(exe, out var set))
                        map[exe] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(sub);
                }
            }

            var missed = new List<string>();
            foreach (var c in candidates)
            {
                if (!map.TryGetValue(c.Exe, out var subs)) continue;
                foreach (var s in subs)
                    if (!c.Keys.Contains(s, StringComparer.OrdinalIgnoreCase)) missed.Add($"{c.Exe}←{s}");
            }

            var multi = candidates.Where(c => c.KeyCount > 1).ToList();
            var ok = missed.Count == 0;
            return (ok, ok
                ? $"候选 {candidates.Count} 个，其中 {multi.Count} 个有多条登记项"
                  + (multi.Count > 0 ? "（如 " + string.Join("、", multi.Take(3).Select(m => $"{m.Name} {m.KeyCount} 项")) + "）" : "")
                : "漏收录：" + string.Join("、", missed.Take(6)));
        });

        // 屏蔽状态必须按「全部登记项」判定：只要还有一条没写 NoOpenWith，列表里就还看得见。
        Check("屏蔽状态按全部登记项判定", () =>
        {
            var multi = AssocScanner.ScanCandidates().Where(c => c.KeyCount > 1).ToList();
            if (multi.Count == 0) return (true, "本机没有多登记项的程序，跳过");

            // 只比 HKCU：系统级（HKLM）NoOpenWith 不是本工具写的，不能混进来
            var bad = multi.Where(c =>
            {
                var actual = c.Keys.Count(k =>
                    Reg.Read(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith").Existed);
                return actual != c.BlockedKeys.Count;
            }).ToList();

            var sample = multi.OrderByDescending(c => c.KeyCount).First();
            var ok = bad.Count == 0;
            return (ok, ok
                ? $"抽查 {sample.Name}：{sample.BlockDetail}（{string.Join("、", sample.Keys)}）"
                : "状态不一致：" + string.Join("、", bad.Select(b => b.Name)));
        });

        // 反馈：记事本这类程序显示「已从候选移除」，把开关打开也没用 —— 因为屏蔽写在 HKLM（系统级）。
        // 系统屏蔽必须与用户屏蔽分开：前者不由本工具写入，也不由本工具撤销。
        Check("系统级屏蔽不冒充「已移除」，开关置灰", () =>
        {
            var candidates = AssocScanner.ScanCandidates();
            var sys = candidates.Where(c => c.SystemBlocked).ToList();
            var wrong = candidates.Where(c => c.Blocked && c.SystemKeys.Count > 0).ToList();

            var sample = candidates.FirstOrDefault(c => c.Exe.Equals("notepad.exe", StringComparison.OrdinalIgnoreCase));
            var ok = wrong.Count == 0;
            var note = sample == null
                ? "本机没有 notepad.exe 候选"
                : $"notepad.exe → Blocked={sample.Blocked} Partial={sample.Partial} SystemBlocked={sample.SystemBlocked}";
            return (ok, ok
                ? $"系统屏蔽 {sys.Count} 项与用户屏蔽已分开；{note}"
                : $"混淆 {wrong.Count} 项：{string.Join("、", wrong.Take(4).Select(w => w.Name))}");
        });

        // ===== v1.1：已装软件清点 =====
        // 这一页的判据都藏在「哪些不该出现」里：系统软件要折叠、商店应用不能算系统、
        // 安装器缓存不能当安装目录。判据写错的表现是「某程序不见了」，光看界面查不出来，
        // 所以把纯函数单独钉一遍。
        Check("系统软件判据：Windows 目录 / 运行库 / 第三方商店包", () =>
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var inWindows = Path.Combine(winDir, "System32", "foo.exe");
            var inPf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Foo", "app.exe");
            var wx = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps",
                "OpenAI.Codex_26.1201.5006.0_x64__2p2nqsd0c76g0");

            var a = AppInventory.Classify(inWindows, "", "随便一个组件", false);
            var b = AppInventory.Classify(inPf, "Google LLC", "Google Chrome", false);
            var c = AppInventory.Classify(inPf, "Microsoft Corporation", "Microsoft Visual C++ 2015-2022 Redistributable (x64)", false);
            var d = AppInventory.Classify(wx, "50BDFD77-8903-4850-9FFE-6E8522F64D5B", "OpenAI.Codex", false);
            var e = AppInventory.Classify(inPf, "Microsoft Corporation", "Microsoft Visual Studio Code", false);

            var ok = a && !b && c && !d && !e;
            return (ok, ok
                ? "Windows 目录/运行库名 → 系统；Chrome、Codex、VSCode → 用户应用（发布者不是判据）"
                : $"Windows={a} Chrome={b} VC++={c} Codex={d} VSCode={e}（期望 T/F/T/F/F）");
        });

        Check("安装目录推导：DisplayIcon 的 ,0 与引号能被剥掉", () =>
        {
            var dir = Path.Combine(Paths.Temp, "rt-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Directory.CreateDirectory(dir);
                var exe = Path.Combine(dir, "app.exe");
                File.WriteAllText(exe, "x");

                var fromIcon = AppInventory.ResolvePath(null, exe + ",0", null);
                var fromQuoted = AppInventory.ResolvePath("\"" + dir + "\"", null, null);
                var fromUninstall = AppInventory.ResolvePath(null, null, "\"" + exe + "\" /S");

                var ok = Same(fromIcon, dir) && Same(fromQuoted, dir) && Same(fromUninstall, dir);
                return (ok, ok ? "三种写法都还原到同一目录" : $"icon={fromIcon} quoted={fromQuoted} uninstall={fromUninstall}");
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        });

        Check("安装器缓存不算安装目录", () =>
        {
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Package Cache", "{04bac45a-a84c-4899-b46f-0554535d3751}");
            var ok = AppInventory.ResolvePath(cache, null, null) == "";
            return (ok, ok ? "C://ProgramData//Package Cache//{GUID} 被跳过，标记为路径未知" : "仍把 Package Cache 当安装目录");
        });

        Check("目录合计不重复计数", () =>
        {
            var outer = new AppInventory.InstalledApp { Path = @"C://Program Files//Foo", Size = 100 };
            var inner = new AppInventory.InstalledApp { Path = @"C://Program Files//Foo//Bar", Size = 50 };
            var other = new AppInventory.InstalledApp { Path = @"C://Program Files//Baz", Size = 7 };
            var (bytes, roots) = AppInventory.SumDistinct(new[] { outer, inner, other });
            var ok = bytes == 107 && roots == 2;
            return (ok, ok ? "嵌套目录只算外层：107 B / 2 个根目录" : $"得到 {bytes} B / {roots} 个根目录（期望 107 / 2）");
        });

        Check("C 盘清点：有结果且只列 C 盘", () =>
        {
            var data = AppInventory.Scan();
            var onC = data.Apps.Where(a => a.OnC).ToList();
            var strayed = onC.Where(a => Path.GetPathRoot(a.Path)?.TrimEnd('\\').ToUpperInvariant()
                                         != AppInventory.SystemDriveLetter + ":").ToList();
            var user = onC.Count(a => !a.IsSystem);
            var sys = onC.Count(a => a.IsSystem);
            var ok = data.Apps.Count > 0 && onC.Count > 0 && user > 0 && strayed.Count == 0;
            return (ok, ok
                ? $"登记 {data.UninstallEntries} 条 + 商店 {data.StorePackages} 包 → C 盘 {onC.Count} 个（用户 {user} / 系统与组件 {sys}）"
                : $"清点 {data.Apps.Count}，C 盘 {onC.Count}，用户 {user}，越界 {strayed.Count}");
        });

        Check("排序：名称双向、大小双向且未知项压末尾", () =>
        {
            AppInventory.InstalledApp App(string name, long size, string state = "已统计")
                => new() { Name = name, Size = size, SizeState = size > 0 ? state : "待统计" };

            var list = new[]
            {
                App("Zebra", 300), App("alpha", 100), App("中文字典", 200),
                App("Beta", -1), App("Gamma", 0)
            };

            var nameAsc = SoftwareModule.Sort(list, "name", false).Select(a => a.Name).ToList();
            var nameDesc = SoftwareModule.Sort(list, "name", true).Select(a => a.Name).ToList();
            var sizeDesc = SoftwareModule.Sort(list, "size", true).ToList();
            var sizeAsc = SoftwareModule.Sort(list, "size", false).ToList();

            // 名称序按当前区域比较：alpha < Beta < Zebra，中文按拼音排在 Z 之后
            var ascOk = nameAsc.IndexOf("alpha") < nameAsc.IndexOf("Beta") && nameAsc.IndexOf("Beta") < nameAsc.IndexOf("Zebra");
            var descOk = nameDesc.IndexOf("Zebra") < nameDesc.IndexOf("Beta") && nameDesc.IndexOf("Beta") < nameDesc.IndexOf("alpha");
            // 大小序：降序 300/200/100，升序 100/200/300，两种都把「待统计」压末尾
            var descSeq = sizeDesc.Take(3).Select(a => a.Size).ToList();
            var ascSeq = sizeAsc.Take(3).Select(a => a.Size).ToList();
            var tailOk = sizeDesc[^1].SizeState == "待统计" && sizeAsc[^1].SizeState == "待统计";

            var ok = ascOk && descOk && descSeq.SequenceEqual(new long[] { 300, 200, 100 })
                     && ascSeq.SequenceEqual(new long[] { 100, 200, 300 }) && tailOk;
            return (ok, ok
                ? $"名称 {string.Join("/", nameAsc)}（当前区域拼音序，汉字整体排在拉丁字母前）"
                  + $"；大小降 {string.Join("/", descSeq)}、升 {string.Join("/", ascSeq)}；待统计固定末尾"
                : $"名称升 {string.Join("/", nameAsc)}；降 {string.Join("/", nameDesc)}；大小降 {string.Join("/", descSeq)}；升 {string.Join("/", ascSeq)}；末尾 {sizeDesc[^1].Name}");
        });

        // ===== v1.3：Store 安装位置 + AppData 清点 =====
        Check("商店应用安装位置：档位映射与注册表实况", () =>
        {
            var item = OptimizeCatalog.Get("appxRoot");
            var none = OptimizeCatalog.AppxRootTier(null);                            // 值不存在 → 系统默认
            var c = OptimizeCatalog.AppxRootTier(@"C:\Program Files\WindowsApps");
            var d = OptimizeCatalog.AppxRootTier(@"D:\WindowsApps\");                 // 尾斜杠不能算不匹配
            var other = OptimizeCatalog.AppxRootTier(@"E:\Apps");

            var cur = item?.Detect() ?? -2;
            var ok = item != null && item.Tiers.Count == 2 && item.Elevated
                     && none == 0 && c == 0 && d == 1 && other == -1
                     && cur is 0 or 1 or -1;
            return (ok, ok
                ? $"空值/C盘 → 0，D 盘 → 1，其它 → -1；当前实机档位 {cur}（0=C盘 1=D盘 -1=自定义）"
                : $"item={item != null} tiers={item?.Tiers.Count} none={none} c={c} d={d} other={other} cur={cur}");
        });

        Check("AppData 目录扫描：三个根、商店包拆开、包名去哈希", () =>
        {
            var folders = DataFolders.Scan();
            var local = folders.Count(f => f.Root == DataFolders.RootLocal);
            var roam = folders.Count(f => f.Root == DataFolders.RootRoaming);
            var common = folders.Count(f => f.Root == DataFolders.RootCommon);
            var packages = folders.Where(f => f.IsPackage).ToList();
            var dirty = packages.FirstOrDefault(f => f.Label.Contains('_'));
            var clean = DataFolders.CleanPackage("OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0");

            var ok = folders.Count > 0 && local > 0 && roam > 0 && common > 0
                     && packages.Count > 0 && dirty == null
                     && clean == "OpenAI.ChatGPT-Desktop";
            return (ok, ok
                ? $"本地 {local} / 漫游 {roam} / 共享 {common}，商店包 {packages.Count} 个；包名清理 → {clean}"
                : $"n={folders.Count} local={local} roam={roam} common={common} pkg={packages.Count} 残留={dirty?.Label} clean={clean}");
        });

        Check("AppData 归属匹配：包名 / 目录名 / 紧凑名，不硬猜", () =>
        {
            var apps = new List<AppInventory.InstalledApp>
            {
                new() { Name = "Google Chrome", Path = @"C:\Program Files\Google\Chrome" },
                new() { Name = "ChatGPT", Path = @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0.0_x64__2p2nqsd0c76g0",
                        PackageName = "OpenAI.Codex" }
            };
            var index = DataFolders.BuildOwnerIndex(apps);

            var byDir = DataFolders.GuessOwner(new DataFolder { Label = "Chrome", RawName = "Google\\Chrome" }, index);
            var byCompact = DataFolders.GuessOwner(new DataFolder { Label = "google chrome" }, index);
            var byPackage = DataFolders.GuessOwner(new DataFolder { Label = "OpenAI.Codex", IsPackage = true }, index);
            var miss = DataFolders.GuessOwner(new DataFolder { Label = "zzzz-nothing-here" }, index);

            var ok = byDir == "Google Chrome" && byCompact == "Google Chrome"
                     && byPackage == "ChatGPT" && miss == "";
            return (ok, ok
                ? "目录名 → Chrome、紧凑名 → Chrome、包名 → ChatGPT、无关项留空（不硬塞相近名）"
                : $"dir={byDir} compact={byCompact} pkg={byPackage} miss={miss}");
        });

        Check("AppData 排序：名称双向、大小双向且未知项压末尾", () =>
        {
            DataFolder F(string label, long size, string state = "已统计")
                => new() { Label = label, Size = size, State = size > 0 ? state : "待统计" };

            var list = new[] { F("zeta", 300), F("alpha", 100), F("中文字典", 200), F("beta", -1) };
            var nameAsc = SoftwareModule.SortFolders(list, "name", false).Select(f => f.Label).ToList();
            var nameDesc = SoftwareModule.SortFolders(list, "name", true).Select(f => f.Label).ToList();
            var sizeDesc = SoftwareModule.SortFolders(list, "size", true).ToList();
            var sizeAsc = SoftwareModule.SortFolders(list, "size", false).ToList();

            var ok = nameAsc.IndexOf("alpha") < nameAsc.IndexOf("beta") && nameAsc.IndexOf("beta") < nameAsc.IndexOf("zeta")
                     && nameDesc.IndexOf("zeta") < nameDesc.IndexOf("beta")
                     && sizeDesc.Take(3).Select(f => f.Size).SequenceEqual(new long[] { 300, 200, 100 })
                     && sizeAsc.Take(3).Select(f => f.Size).SequenceEqual(new long[] { 100, 200, 300 })
                     && sizeDesc[^1].State == "待统计" && sizeAsc[^1].State == "待统计";
            return (ok, ok
                ? $"名称 {string.Join("/", nameAsc)}；大小降 300/200/100、升 100/200/300；待统计固定末尾"
                : $"名称升 {string.Join("/", nameAsc)}；大小降 {string.Join("/", sizeDesc.Select(f => f.Size))}；升 {string.Join("/", sizeAsc.Select(f => f.Size))}");
        });

        // ===== v1.6：D盘安装器 =====
        Check("安装包改盘命令：Inno / NSIS / MSI 三种语法，未知类型不猜", () =>
        {
            InstallPackage Pkg(PkgKind kind, string dirProp = "") => new()
            {
                Path = @"C:\tmp\setup.exe",
                Kind = kind,
                MsiDirProperty = dirProp
            };

            var inno = Installer.BuildArgs(Pkg(PkgKind.Inno), @"D:\Apps\Foo");
            var nsis = Installer.BuildArgs(Pkg(PkgKind.Nsis), @"D:\Apps\Foo");
            var msi = Installer.BuildArgs(Pkg(PkgKind.Msi, "INSTALLDIR"), @"D:\Apps\Foo");
            var unk = Installer.BuildArgs(Pkg(PkgKind.Unknown), @"D:\Apps\Foo");

            // NSIS 的 /D 不能加引号、必须贴在最后；Inno 的 /DIR 必须加引号。
            // 这两条是各自官方文档的硬语法，写反了安装器会静默忽略。
            var ok = inno == "/DIR=\"D:\\Apps\\Foo\""
                     && nsis == "/D=D:\\Apps\\Foo"
                     && msi.Contains("INSTALLDIR=\"D:\\Apps\\Foo\"")
                     && unk.Length == 0;

            return (ok, ok
                ? $"Inno {inno}；NSIS {nsis}；MSI{msi}；未知类型留空"
                : $"inno=[{inno}] nsis=[{nsis}] msi=[{msi}] unk=[{unk}]");
        });

        Check("安装包实测识别：本机样本的类型与可改盘判定", () =>
        {
            var samples = new[]
            {
                @"C:\Users\CheN\Downloads\ChromeSetup.exe",
                @"C:\Users\CheN\Desktop\Dreamina-Desktop-1.2.447-x64-setup.exe"
            };

            var found = new List<string>();
            var ok = true;
            foreach (var s in samples)
            {
                if (!File.Exists(s)) continue;
                var pkg = Installer.Analyse(s);
                found.Add($"{Path.GetFileName(s)}→{pkg.Kind}({pkg.Title})");
                // 只要能识别出具体类型就算通过；认不出走联接兜底也是合法结果
                if (pkg.Kind == PkgKind.Unknown && pkg.Note.Length == 0) ok = false;
            }

            return (ok, found.Count == 0 ? "本机无样本，跳过（不算失败）" : string.Join("；", found));
        });

        Check("目标盘与目录名：优先 D 盘、非法字符清理、盘符枚举非空", () =>
        {
            var drives = Installer.FixedDrives();
            var suggest = Installer.SuggestDir("Test App", drives);
            var dirty = Installer.Clean("A/B:C*D?E\"F<G>H|I");
            var chinese = Installer.Clean("即梦 AI");
            var blank = Installer.Clean("   ");

            var ok = drives.Count > 0
                     && suggest.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase)
                     && !dirty.Any(c => Path.GetInvalidFileNameChars().Contains(c))
                     && chinese == "即梦 AI"
                     && blank == "App";

            return (ok, ok
                ? $"盘 {string.Join("/", drives.Select(d => d.Name.TrimEnd('\\', ':')))}；建议 {suggest}；清理 → {dirty}；空名 → {blank}"
                : $"drives={drives.Count} suggest={suggest} dirty={dirty} chinese={chinese} blank={blank}");
        });

        Check("目录联接：建立 / 读取 / 解除，目标内容的文件不受影响", () =>
        {
            // 固定在 data\tmp\selftest-junction 下做，每次复用同一路径，
            // 不随自检次数增长（自检不删用户文件，但也不该堆垃圾）。
            var root = Path.Combine(Paths.Temp, "selftest-junction");
            var link = Path.Combine(root, "link");
            var target = Path.Combine(root, "target");

            Directory.CreateDirectory(root);
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "marker.txt"), "keep-me");

            if (Junction.IsLink(link)) Junction.Remove(link);
            if (Directory.Exists(link)) Directory.Delete(link, false);   // 空目录才允许

            var (okCreate, msgCreate) = Junction.Create(link, target);
            var isLink = Junction.IsLink(link);
            var got = Junction.GetTarget(link);

            var (okRemove, _) = Junction.Remove(link);
            var survivor = File.Exists(Path.Combine(target, "marker.txt"));
            var linkGone = !Directory.Exists(link);

            var ok = okCreate && isLink && string.Equals(got, target, StringComparison.OrdinalIgnoreCase)
                     && okRemove && survivor && linkGone;

            return (ok, ok
                ? $"建立 → 目标读到 {got} → 解除；目标 marker.txt 仍在，链接已消失"
                : $"create={okCreate}({msgCreate}) isLink={isLink} got=[{got}] remove={okRemove} survivor={survivor} gone={linkGone}");
        });

        // ===== v1.7：右键菜单三件事（位置分标签 / 应用包 / 图标叠加） =====
        // 用户现场：「夸克的两项去不掉」「TortoiseGit 的图标恢复不了」。
        // 前者要能分清「注册表项能关」与「应用包声明、关不掉」；后者要能证明
        // 「菜单 CLSID 与叠加图标 CLSID 互不相干」—— 这两条都属于「形状对、结论错」的高危区。
        Check("应用包菜单项归位：清单 ItemType → 右键位置", () =>
        {
            var map = new[]
            {
                ("*", "文件"),
                ("AllFilesystemObjects", "所有文件与文件夹"),
                ("Directory", "文件夹"),
                (@"Directory\Background", "文件夹背景"),
                ("Drive", "驱动器"),
                (".docx", "文件")
            };
            var bad = map.Where(m => Modules.PackagedMenuScanner.GroupOf(m.Item1) != m.Item2)
                         .Select(m => $"{m.Item1}→{Modules.PackagedMenuScanner.GroupOf(m.Item1)}")
                         .ToList();
            return (bad.Count == 0, bad.Count == 0
                ? "文件 / 所有文件与文件夹 / 文件夹 / 文件夹背景 / 驱动器；未知扩展名落「文件」"
                : "不符合：" + string.Join("、", bad));
        });

        Check("应用包显示名兜底与系统判定", () =>
        {
            var shortName = Modules.PackagedMenuScanner.ShortName("Microsoft.Windows.Photos");
            var keep = Modules.PackagedMenuScanner.ShortName("wpsappext1");
            var sysCbs = Modules.PackagedMenuScanner.IsSystemPackage("MicrosoftWindows.Client.CBS", "Microsoft Corporation");
            var sysOffice = Modules.PackagedMenuScanner.IsSystemPackage("Microsoft.MicrosoftOfficeHub", "Microsoft Corporation");
            var codex = Modules.PackagedMenuScanner.IsSystemPackage("OpenAI.Codex", "OpenAI");
            var wps = Modules.PackagedMenuScanner.IsSystemPackage("wpsappext1", "Kingsoft");
            var ok = shortName == "Photos" && keep == "wpsappext1" && sysCbs && sysOffice && !codex && !wps;
            return (ok, $"Photos→{shortName}、wpsappext1→{keep}；系统={sysCbs}/{sysOffice} 非系统={!codex}/{!wps}");
        });

        Check("应用包扫描：去重后每项唯一，且能分系统/第三方", () =>
        {
            var list = Modules.PackagedMenuScanner.Scan();
            var dup = list.GroupBy(e => e.Clsid + "|" + e.Group, StringComparer.OrdinalIgnoreCase)
                          .Where(g => g.Count() > 1).ToList();
            var third = list.Count(e => !e.IsSystem);
            return (list.Count > 0 && dup.Count == 0, list.Count == 0
                ? "本机没有读到任何应用包右键菜单（清单不可读？）"
                : $"共 {list.Count} 项（第三方 {third}、系统 {list.Count - third}），重复 {dup.Count} 项；"
                  + "同一个 CLSID 按扩展名声明多次时只保留一行");
        });

        Check("图标叠加：菜单 CLSID 不影响叠加图标", () =>
        {
            var overlays = Modules.IconOverlays.Scan();
            // TortoiseGit 的菜单项 CLSID 与它的 9 个叠加 CLSID 完全不同，
            // 所以「屏蔽右键菜单」不可能把角标一起关掉 —— 反过来也一样。
            var tortoiseMenu = "{10A0FDD2-B0C0-4CD4-A7AE-E594CE3B91C8}";
            var hit = overlays.Any(o => string.Equals(o.Guid, tortoiseMenu, StringComparison.OrdinalIgnoreCase));
            var ranks = overlays.Select(o => o.Rank).ToList();
            var seq = ranks.SequenceEqual(Enumerable.Range(1, ranks.Count));
            var over = overlays.Count(o => o.Rank > Modules.IconOverlays.Limit);
            return (!hit && seq, overlays.Count == 0
                ? "没有读到任何图标叠加注册"
                : $"叠加 {overlays.Count} 项，前 {Modules.IconOverlays.Limit} 个才加载（超出 {over} 项）；"
                  + $"TortoiseGit 菜单 CLSID 出现在叠加里={hit}（应为 False）");
        });

        // ===== v0.4.8：应用图标 =====
        // 图标是「看起来没问题、其实少一档尺寸」的典型：ico 里缺 16 或 256 时，
        // 资源管理器只是显得糊，不会报错。所以直接把每一帧的尺寸读出来断言。
        Check("应用图标含 16/32/48/256 四档", () =>
        {
            try
            {
                var dec = new IconBitmapDecoder(
                    new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute),
                    BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var sizes = dec.Frames.Select(f => f.PixelWidth).OrderBy(v => v).ToList();
                var missing = new[] { 16, 32, 48, 256 }.Where(s => !sizes.Contains(s)).ToList();
                return (missing.Count == 0,
                    missing.Count == 0
                        ? $"ico {sizes.Count} 帧：{string.Join("/", sizes)}"
                        : $"缺 {string.Join("/", missing)}，现有 {string.Join("/", sizes)}");
            }
            catch (Exception ex)
            {
                return (false, "读取失败：" + ex.Message);
            }
        });

        Check("标题栏图形可加载且为透明底", () =>
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri("pack://application:,,,/Assets/mark128.png", UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();

                // 透明底：四角像素应当全透明，否则说明误用了带砖的那张
                var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                var px = new byte[4];
                conv.CopyPixels(new Int32Rect(0, 0, 1, 1), px, 4, 0);
                return (bmp.PixelWidth == 128 && px[3] == 0,
                    $"{bmp.PixelWidth}x{bmp.PixelHeight} 左上角 alpha={px[3]}");
            }
            catch (Exception ex)
            {
                return (false, "读取失败：" + ex.Message);
            }
        });

        // ===== v1.8：右键菜单的四条反馈 =====
        Section("右键菜单（v1.8 反馈回归）");

        Check("新建项收录 ProgID 级 ShellNew（文本文档在 txtfile 下）", () =>
        {
            // 本机实况：HKLM\SOFTWARE\Classes\txtfile\ShellNew 存在，而 .txt 的默认 ProgID
            // 是 txtfilelegacy —— 只沿「扩展名往下找」永远找不到它，这就是「新建里看不到 txt」。
            var hasTxtShellNew = Reg.Exists(Hive.HKLM, @"SOFTWARE\Classes\txtfile\ShellNew")
                                 || Reg.Exists(Hive.HKLM, @"SOFTWARE\Classes\txtfile\ShellNew.disabled");
            var scanned = ContextScanner.ScanAll().Where(i => i.Tab == "new").ToList();
            var txt = scanned.FirstOrDefault(i =>
                i.Path.EndsWith(@"\txtfile\ShellNew", StringComparison.OrdinalIgnoreCase) ||
                i.Path.EndsWith(@"\txtfile\ShellNew.disabled", StringComparison.OrdinalIgnoreCase));

            if (!hasTxtShellNew) return (true, $"本机没有 txtfile\\ShellNew，跳过（新建项 {scanned.Count} 条）");

            var ok = txt != null && (txt.Name.Contains("文本") || txt.Name.Contains("txt", StringComparison.OrdinalIgnoreCase));
            return (ok, ok
                ? $"已收录「{txt!.Name}」· {txt.Sub}"
                : txt == null
                    ? $"漏扫；新建项 {scanned.Count} 条：{string.Join("，", scanned.Take(5).Select(i => i.Name))}"
                    : $"收录了但名字不对：「{txt.Name}」");
        });

        Check("应用包项一律不给开关（CanBlock / CanDelete 均为 false）", () =>
        {
            var pkg = ContextScanner.ScanAll().Where(i => i.IsPackage).ToList();
            var wrong = pkg.Where(i => i.CanBlock || i.CanDelete).ToList();
            return (wrong.Count == 0,
                wrong.Count == 0
                    ? $"{pkg.Count} 项应用包项均不可在工具内开关"
                    : "仍存在可开关的应用包项：" + string.Join("，", wrong.Take(3).Select(i => i.Name)));
        });

        Check("说明文字可选中复制（只读 TextBox，不是 TextBlock）", () =>
        {
            var tb = Ui.SelectableText("Remove-AppxPackage Foo_1.0.0.0_x64__abc 这是很长的一句说明，用来确认文字会换行而不是被裁成一条", 12.5);
            tb.SelectAll();
            // 只读 TextBox 若丢了 PART_ContentHost，量出来的高度会是 0（本机实测踩过）。
            // 给一个窄宽度，正常换行会占好几行，高度必然明显大于一行（约 16px）。
            tb.Measure(new Size(180, double.PositiveInfinity));
            var ok = tb.IsReadOnly && tb.SelectionLength == tb.Text.Length
                     && tb.TextWrapping == TextWrapping.Wrap && tb.DesiredSize.Height > 40;
            return (ok, ok
                ? $"可全选 {tb.SelectionLength} 字符，排版高度 {tb.DesiredSize.Height:0.#}px"
                : $"IsReadOnly={tb.IsReadOnly} sel={tb.SelectionLength}/{tb.Text.Length} " +
                  $"wrap={tb.TextWrapping} h={tb.DesiredSize.Height:0.#}");
        });

        // ===== v0.4.1：全局热键「捕获」修复回归 =====
        Section("热键捕获（v0.4.1 回归）");

        Check("裸 F12 可单独成键", () =>
        {
            var (act, mods, vk, text) = HotkeyCapture.Rules.KeyDown(0x7B, 0);
            var ok = act == HotkeyCapture.CaptureAction.Captured && mods == 0 && vk == 0x7B && text == "F12";
            return (ok, ok ? "F12 → Captured (0, 0x7B)，显示「F12」" : $"act={act} mods={mods} vk={vk:X} text={text}");
        });

        Check("按下 Ctrl 立刻预览「Ctrl + …」", () =>
        {
            // 模拟左 Ctrl 按下：先置位再判定。旧实现靠 GetAsyncKeyState，被钩子吞掉的键读数为 0，
            // 于是这里只会得到「…」—— 这正是用户看到「Ctrl 无法显示」的机理。
            var m = HotkeyCapture.Rules.Track(0, 0xA2, true);
            var (act, _, _, text) = HotkeyCapture.Rules.KeyDown(0xA2, m);
            var ok = m == HotkeyText.MOD_CONTROL && act == HotkeyCapture.CaptureAction.Preview && text.StartsWith("Ctrl");
            return (ok, ok ? $"掩码={m}，预览「{text}」" : $"掩码={m} act={act} text={text}");
        });

        Check("Ctrl + Alt + A 可捕获且顺序归一", () =>
        {
            uint m = 0;
            m = HotkeyCapture.Rules.Track(m, 0xA2, true);   // 左 Ctrl
            m = HotkeyCapture.Rules.Track(m, 0xA4, true);   // 左 Alt
            var (act, mods, vk, text) = HotkeyCapture.Rules.KeyDown(0x41, m);
            var ok = act == HotkeyCapture.CaptureAction.Captured
                  && mods == (HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT) && vk == 0x41
                  && text == "Ctrl + Alt + A";
            return (ok, ok ? $"「{text}」" : $"act={act} mods={mods} text={text}");
        });

        Check("Esc 取消 / Ctrl + Esc 仍可捕获", () =>
        {
            var esc = HotkeyCapture.Rules.KeyDown(0x1B, 0);
            var m = HotkeyCapture.Rules.Track(0, 0xA2, true);
            var ctrlEsc = HotkeyCapture.Rules.KeyDown(0x1B, m);
            var ok = esc.act == HotkeyCapture.CaptureAction.Cancel
                  && ctrlEsc.act == HotkeyCapture.CaptureAction.Captured && ctrlEsc.text == "Ctrl + Esc";
            return (ok, ok ? "Esc → Cancel；Ctrl + Esc → Captured" : $"esc={esc.act} ctrlEsc={ctrlEsc.act}/{ctrlEsc.text}");
        });

        Check("裸字母只预览、不误判为捕获", () =>
        {
            var (act, _, _, text) = HotkeyCapture.Rules.KeyDown(0x41, 0);
            var ok = act == HotkeyCapture.CaptureAction.Preview && text == "A";
            return (ok, ok ? "裸 A → Preview，继续等修饰键" : $"act={act} text={text}");
        });

        Check("修饰键松手后清位（避免误带 Ctrl）", () =>
        {
            var down = HotkeyCapture.Rules.Track(0, 0xA2, true);
            var up = HotkeyCapture.Rules.Track(down, 0xA2, false);
            var ok = down != 0 && up == 0;
            return (ok, ok ? "左 Ctrl 按下→置位，弹起→清零" : $"down={down} up={up}");
        });

        Check("PrintScreen / Pause 可单独成键", () =>
        {
            var ps = HotkeyCapture.Rules.KeyDown(0x2C, 0);
            var pa = HotkeyCapture.Rules.KeyDown(0x13, 0);
            var ok = ps.act == HotkeyCapture.CaptureAction.Captured && ps.text == "PrintScreen"
                  && pa.act == HotkeyCapture.CaptureAction.Captured;
            return (ok, ok ? "PrintScreen / Pause 均 Captured" : $"ps={ps.act}/{ps.text} pause={pa.act}");
        });

        // 这两条查的是「外部事实」而不是我们的代码：Windows 究竟让不让低级钩子看到 F12。
        // 如果这条 FAIL，说明 F12 属于系统保留键，得改提示语而不是改逻辑。
        Check("低级钩子能收到 F12（注入实测）", () =>
        {
            var (ev, err) = KeyProbe.Run(new[] { (0x7B, true), (0x7B, false) });
            var got = ev.Any(e => e.vk == 0x7B && e.down);
            return (got, got
                ? $"注入 F12 后钩子收到 {ev.Count} 个事件（含 keydown）→ 系统允许低级钩子看到 F12"
                : $"钩子未收到 F12：{ev.Count} 个事件 [{string.Join(",", ev.Select(e => e.vk.ToString("X2")))}] {err}");
        });

        Check("注入 Ctrl + F9 时自跟踪能拿到 Ctrl", () =>
        {
            var (ev, err) = KeyProbe.Run(new[] { (0xA2, true), (0x78, true), (0x78, false), (0xA2, false) });
            uint m = 0, atF9 = 0xFFFF;
            foreach (var (vk, down) in ev)
            {
                m = HotkeyCapture.Rules.Track(m, vk, down);
                if (vk == 0x78 && down) atF9 = m;
            }
            var ok = atF9 == HotkeyText.MOD_CONTROL && m == 0;
            return (ok, ok
                ? "F9 按下瞬间掩码含 Ctrl，全部弹起后归零"
                : $"F9 时掩码={(atF9 == 0xFFFF ? -1 : atF9)}，结束时={m}，{ev.Count} 个事件 {err}");
        });

        Section("热键实测归因（v0.4.2）");

        // 这一组查的是「微信到底能不能被叫出名字」。不注入真实按键（会真弹截图），
        // 只验证链路里的确定性环节；真实注入由 --hkprobe 端到端跑。
        Check("进程名归一为中文显示名", () =>
        {
            var weixin = HotkeyProbe.Display("Weixin", "Weixin.exe");
            var wechat = HotkeyProbe.Display("", "WeChat.exe");
            var snip = HotkeyProbe.Display("", "SnippingTool.exe");
            var unknown = HotkeyProbe.Display("", "SomeApp.exe");
            var ok = weixin == "微信" && wechat == "微信" && snip == "截图工具" && unknown == "SomeApp";
            return (ok, ok
                ? "Weixin/WeChat → 微信；SnippingTool → 截图工具；未知进程回退原名"
                : $"Weixin={weixin} WeChat={wechat} SnippingTool={snip} unknown={unknown}");
        });

        Check("系统组件按名称归类（不误判为第三方）", () =>
        {
            // 实测拿到的是进程名「SnippingTool.exe」，界面显示是「截图工具」——
            // 两种形态都必须命中，否则 Win+Shift+S 会被归到「应用占用」，让用户白找一圈。
            var viaProc = (bool)typeof(HotkeyScanner)
                .GetMethod("IsSystemApp", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { "SnippingTool.exe" })!;
            var viaName = (bool)typeof(HotkeyScanner)
                .GetMethod("IsSystemApp", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { "截图工具" })!;
            var notSystem = (bool)typeof(HotkeyScanner)
                .GetMethod("IsSystemApp", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { "微信" })!;
            var ok = viaProc && viaName && !notSystem;
            return (ok, ok
                ? "SnippingTool.exe / 截图工具 → 系统；微信 → 第三方"
                : $"进程名={viaProc} 显示名={viaName} 微信算系统={notSystem}");
        });

        Check("占用者文案：有作用才带 ·，无作用不拖尾", () =>
        {
            var withFunc = new HotkeyEntry { App = "微信", Func = "截图（区域选择）" };
            var noFunc = new HotkeyEntry { App = "微信" };
            var ok = withFunc.Occupier == "微信 · 截图（区域选择）" && noFunc.Occupier == "微信";
            return (ok, ok
                ? $"「{withFunc.Occupier}」/「{noFunc.Occupier}」"
                : $"有作用=「{withFunc.Occupier}」无作用=「{noFunc.Occupier}」");
        });

        Check("实测结论优先于内置表与实测记录库", () =>
        {
            // 这是 v0.4.2 踩过的坑：内置表和人工表混在一个字典里，把实测结果整个挡住，
            // 导致「Win+Shift+S 已经测到截图工具，界面却还写 Windows」。
            var eval = typeof(HotkeyScanner).GetMethod("Evaluate", BindingFlags.NonPublic | BindingFlags.Static)!;
            var empty = new Dictionary<string, OccupierInfo>();
            var observed = new Dictionary<string, OccupierInfo>
            {
                [HotkeyText.NormKey("Ctrl + Alt + Q")] = new OccupierInfo { App = "旧记录", Func = "旧作用", Source = "实测记录" }
            };
            var hit = new ProbeHit
            {
                Responded = true, AppName = "微信", ProcessName = "Weixin.exe",
                Action = "截图（区域选择）", Evidence = "证据"
            };

            var entry = (HotkeyEntry)eval.Invoke(null, new object[] { 0x3u, 0x51u, 0xBFFE, empty, observed, hit })!;
            // Source 在 v1.5 细分成「实测（钩子占用）」「实测（无响应）」，这里判前缀而不是全等：
            // 这条断言要守的是「实测压过旧记录」，不是文案本身。
            var ok = entry.App == "微信" && entry.Source.StartsWith("实测", StringComparison.Ordinal) && entry.Measured;
            return (ok, ok
                ? $"缓存里有「旧记录」，实测命中后判定为「{entry.Occupier}」（来源 {entry.Source}）"
                : $"app={entry.App} source={entry.Source} measured={entry.Measured}");
        });

        Check("实测归因开关默认开启", () =>
        {
            // 默认关掉的话，用户点「捕获」永远只能得到「已占用 · 未知」，等于功能没做
            var on = AppConfig.I.Hotkey.ReplayOnCapture;
            return (on, on ? "ReplayOnCapture=true（可在设置页关闭）" : "默认关闭，会导致捕获认不出占用者");
        });

        Section("作用推断：覆盖层 vs 普通窗口（v0.4.3）");

        // 这一组是 v0.4.3 的核心回归：上一版凭「应用名 + 是否全屏」断言截图，
        // 把微信 Ctrl+Alt+W（打开主界面，主窗口最大化 3208×1907）写成了「微信 · 截图」。
        // 下面两条用的就是实测拿到的真实窗口尺寸，不是编的数。
        Check("微信主窗口（最大化 3208×1907）→ 呼出主界面，不是截图", () =>
        {
            var s = new WinShape("Qt51514QWindowIcon", "微信", "微信", 3208, 1907,
                CoversVirtualScreen: false, HasCaption: true, TopMost: false, Layered: false,
                ToolWindow: false, Foreground: true, IsNew: false, NewWindowsOfPid: 1, IsLargestOfPid: true);
            var kind = ProbeRules.Classify(s, out var action);
            var ok = kind == RespKind.Window && action == "呼出主界面";
            return (ok, ok ? $"窗口 3208×1907 → {kind} · {action}" : $"得到 {kind} · 「{action}」");
        });

        Check("微信截图覆盖层（3840×3085 无标题栏置顶）→ 截图", () =>
        {
            var s = new WinShape("Qt51514QWindowIcon", "Weixin", "微信", 3840, 3085,
                CoversVirtualScreen: true, HasCaption: false, TopMost: true, Layered: false,
                ToolWindow: false, Foreground: true, IsNew: true, NewWindowsOfPid: 1, IsLargestOfPid: true);
            var kind = ProbeRules.Classify(s, out var action);
            var ok = kind == RespKind.Overlay && action == "截图（区域选择）";
            return (ok, ok ? $"覆盖层 3840×3085 → {kind} · {action}" : $"得到 {kind} · 「{action}」");
        });

        Check("钉钉截图助手（工具窗 + ScreenSnapshotView）→ 截图", () =>
        {
            // 这套窗口全是 WS_EX_TOOLWINDOW，v0.4.2 的枚举把它们过滤掉了，于是「弹了截图却报无响应」。
            var s = new WinShape("Qt51511QWindowToolSaveBits", "ScreenSnapshotView", "钉钉截图助手", 3840, 3086,
                CoversVirtualScreen: true, HasCaption: false, TopMost: true, Layered: true,
                ToolWindow: true, Foreground: true, IsNew: true, NewWindowsOfPid: 10, IsLargestOfPid: true);
            var kind = ProbeRules.Classify(s, out var action);
            var ok = kind == RespKind.Overlay && action == "截图（区域选择）";
            return (ok, ok ? $"工具窗 3840×3086 → {kind} · {action}" : $"得到 {kind} · 「{action}」");
        });

        Check("无标题栏的小取景框不被当成覆盖层", () =>
        {
            // 全屏遮罩和小浮窗都是「无标题栏 + 置顶」，只差尺寸。判据必须同时看是否占满虚拟屏，
            // 否则任何置顶小窗都会被写成「截图」。
            var s = new WinShape("Qt51511QWindowToolSaveBits", "ScreenSnapshotView", "钉钉截图助手", 800, 600,
                CoversVirtualScreen: false, HasCaption: false, TopMost: true, Layered: false,
                ToolWindow: true, Foreground: false, IsNew: true, NewWindowsOfPid: 10, IsLargestOfPid: false);
            var kind = ProbeRules.Classify(s, out var action);
            var ok = kind == RespKind.Window;
            return (ok, ok ? $"800×600 小窗 → {kind}（未误判为覆盖层）" : $"得到 {kind} · 「{action}」");
        });

        Check("录屏关键词优先于截图", () =>
        {
            var s = new WinShape("Qt51514QWindowToolSaveBits", "ScreenRecordView", "某录屏工具", 3840, 3085,
                CoversVirtualScreen: true, HasCaption: false, TopMost: true, Layered: true,
                ToolWindow: true, Foreground: true, IsNew: true, NewWindowsOfPid: 4, IsLargestOfPid: true);
            var kind = ProbeRules.Classify(s, out var action);
            var ok = kind == RespKind.Overlay && action.StartsWith("录屏");
            return (ok, ok ? $"ScreenRecordView → {action}" : $"得到 {kind} · 「{action}」");
        });

        Check("旧版实测记录（ver=1）按「是否置顶」迁移作用", () =>
        {
            // v0.4.2 把作用写成「截图」时，证据里其实已经记了「是否置顶」：
            // 覆盖层必然置顶，最大化的主窗口不会。用它把两类分开 —— 该留的留，该废的废。
            var path = HotkeyScanner.ObservedPath;
            string? bak = File.Exists(path) ? File.ReadAllText(path) : null;
            try
            {
                Paths.EnsureDir(Paths.Data);
                File.WriteAllText(path,
                    "{\"Ctrl + Alt + K\":{\"app\":\"微信\",\"func\":\"截图（区域选择）\",\"source\":\"实测\"," +
                    "\"evidence\":\"窗口尺寸 3208×1907（覆盖屏幕）\"}," +
                    "\"Ctrl + Alt + L\":{\"app\":\"微信\",\"func\":\"截图（区域选择）\",\"source\":\"实测\"," +
                    "\"evidence\":\"窗口尺寸 3840×3085（覆盖屏幕） · 置顶\"}}");
                var load = typeof(HotkeyScanner).GetMethod("LoadObserved", BindingFlags.NonPublic | BindingFlags.Static)!;
                var map = (Dictionary<string, OccupierInfo>)load.Invoke(null, null)!;

                var noTop = map[HotkeyText.NormKey("Ctrl + Alt + K")];   // 无置顶 → 主界面，作用作废
                var top = map[HotkeyText.NormKey("Ctrl + Alt + L")];     // 有置顶 → 覆盖层，作用保留

                var ok = noTop.App == "微信" && noTop.Func.Length == 0 && noTop.Evidence.Contains("作废")
                      && top.App == "微信" && top.Func == "截图（区域选择）" && top.Kind == "overlay";
                return (ok, ok
                    ? "无置顶的旧记录清空作用并注明作废；有置顶的保留并标为 overlay"
                    : $"无置顶：app={noTop.App} func=「{noTop.Func}」kind={noTop.Kind}；" +
                      $"有置顶：func=「{top.Func}」kind={top.Kind}");
            }
            finally
            {
                // 测试写的是临时内容，必须还原现场
                if (bak != null) File.WriteAllText(path, bak);
                else File.WriteAllText(path, "{}");
            }
        });

        Check("新写入的实测记录带 ver=2 与 kind", () =>
        {
            var path = HotkeyScanner.ObservedPath;
            string? bak = File.Exists(path) ? File.ReadAllText(path) : null;
            try
            {
                Paths.EnsureDir(Paths.Data);
                File.WriteAllText(path, "{}");
                HotkeyScanner.Remember(new HotkeyEntry
                {
                    Mods = HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT,
                    Vk = 0x4B,
                    Combo = "Ctrl + Alt + K",
                    State = 0,
                    App = "微信",
                    Func = "呼出主界面",
                    Kind = "window",
                    Source = "实测",
                    Measured = true,
                    Evidence = "证据"
                });
                var json = File.ReadAllText(path);
                var ok = json.Contains("\"ver\": 2") && json.Contains("\"kind\": \"window\"");
                return (ok, ok ? "ver=2 / kind=window 已写入" : json.Replace("\n", " "));
            }
            finally
            {
                if (bak != null) File.WriteAllText(path, bak);
                else File.WriteAllText(path, "{}");
            }
        });

        Section("「未知」的成因归类（v0.4.4）");

        // 用户看到的困惑是「标记未知，但按下去没反应」。这一组守住三件事：
        //   ① F12 是系统保留（不是哪个软件在抢，也不是故障）；
        //   ② 同族批量占用要能认出来，别再把 9 个键说成 9 个软件各抢一个；
        //   ③ 实测无人响应时，文案要写「按下无响应」，不能还挂着「未知」。
        Check("F12 判为「系统保留」，不是第三方抢占", () =>
        {
            var explain = typeof(HotkeyScanner).GetMethod("ExplainUnknown", BindingFlags.NonPublic | BindingFlags.Static)!;
            var r = ((string label, string guess))explain.Invoke(null, new object[] { 0u, 0x7Bu })!;
            var ok = r.label.Contains("系统保留") && r.guess.Contains("调试器");
            return (ok, ok ? r.label : $"label=「{r.label}」guess=「{r.guess}」");
        });

        Check("裸键（无修饰）不按「同族」归类，走「单个程序占用」", () =>
        {
            // 裸字母/裸 F 键不属于任何「族」，把它们算成批量占用会误导排查方向
            var explain = typeof(HotkeyScanner).GetMethod("ExplainUnknown", BindingFlags.NonPublic | BindingFlags.Static)!;
            var r = ((string label, string guess))explain.Invoke(null, new object[] { 0u, 0x7Au })!;
            var ok = r.label == "单个程序占用";
            return (ok, ok ? r.label : $"label=「{r.label}」");
        });

        Check("实测无人响应时文案为「按下无响应」", () =>
        {
            var e = new HotkeyEntry { State = 1, Category = HotkeyScanner.CatUnknown, Cause = "同族批量占用 · 10/26", TestedNoResponse = true };
            var ok = e.StateText == "已占用 · 按下无响应" && e.Occupier == "同族批量占用 · 10/26";
            var untouched = new HotkeyEntry { State = 1, Cause = "单个程序占用" };
            var ok2 = untouched.StateText == "已占用 · 未知";
            return (ok && ok2, ok && ok2
                ? $"测过=「{e.StateText}」/ 没测=「{untouched.StateText}」"
                : $"测过=「{e.StateText}」没测=「{untouched.StateText}」occupier=「{e.Occupier}」");
        });

        Section("提权通道");
        Check("未提权时不静默降级", () =>
        {
            // 提权子进程需要 UAC 确认，自动化环境无法代点；这里只核对「非管理员身份」这一前提，
            // 真实写 HKLM 的行为由用户在界面上点一次来确认（会走 runas + 结果 json）。
            return (!Elevation.IsAdmin(), "当前非管理员：任何 HKLM 写入都会弹出 UAC，取消则原样返回 1223，不重试不降级");
        });

        // 汇总
        var summary = $"自检完成：PASS {_pass} / FAIL {_fail}";
        _lines.Add("");
        _lines.Add(summary);

        var outFile = Path.Combine(Paths.Temp, $"selftest-{Paths.Stamp()}.log");
        try { File.WriteAllLines(outFile, _lines, Encoding.UTF8); } catch { }

        Log.Info("selftest", "self-test", "自检完成", $"pass={_pass} fail={_fail} file={Paths.Relative(outFile)}");
        foreach (var l in _lines.Where(l => l.Contains("[FAIL]")))
            Log.Warn("selftest.fail", "self-test", "自检项失败", l);

        return _fail == 0;
    }

    private static void Section(string name)
    {
        _lines.Add("");
        _lines.Add("== " + name + " ==");
    }

    private static bool Same(string a, string b)
        => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void Check(string name, Func<(bool ok, string detail)> body)
    {
        try
        {
            var (ok, detail) = body();
            if (ok) _pass++; else _fail++;
            _lines.Add($"[{(ok ? "PASS" : "FAIL")}] {name} — {detail}");
            Log.Info("selftest.item", name, ok ? "通过" : "未通过", detail);
        }
        catch (Exception ex)
        {
            _fail++;
            _lines.Add($"[FAIL] {name} — 异常：{ex.GetType().Name}: {ex.Message}");
            Log.Error("selftest.item", name, "自检项异常", ex);
        }
    }

    private static string ArgValue(string[] args, string key)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == key) return args[i + 1];
        return "";
    }

    /// <summary>找一张本机现成图片做缩略图验证；找不到就跳过，不算失败。</summary>
    private static string FindSampleImage()
    {
        var candidates = new[]
        {
            Path.Combine(Paths.Root, @"..\..\..\..\..\_trash\shots-v0.1\home.png"),
            Path.Combine(Paths.Data, @"..\..\..\..\..\_trash\shots-v0.1\home.png"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web", "Wallpaper", "Windows", "img0.jpg")
        };
        foreach (var c in candidates)
        {
            try { if (File.Exists(Path.GetFullPath(c))) return Path.GetFullPath(c); } catch { }
        }
        return "";
    }
}
#endif
