#if DEBUG
using System.IO;
using System.Text;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 右键菜单状态摊平（v1.7）。只读。
///
/// 用户现场两句话：
///   「夸克的上传到夸克网盘、自动备份该文件夹去不掉」
///   「TortoiseGit 的图标恢复不了」
/// 光看界面判断不了是「没写进去」「写了但没重启」还是「这类项本来就不归注册表管」，
/// 所以把三条链路一次摊开：
///   ① 扫描结果（每项的组、类型、CLSID、当前 Blocked 判定）
///   ② Blocked 列表里每个 GUID 同时被哪些用途占用（右键菜单 / 图标叠加 …）
///   ③ 应用包（PackagedCom）声明的菜单项 —— 这些在注册表里没有键
/// 用法：Win11Toolbox.exe --ctxdump [关键词]
/// </summary>
public static class MenuDump
{
    public static void Run(string filter)
    {
        var lines = new List<string>();
        void W(string s) { lines.Add(s); Console.WriteLine(s); }

        W($"== 右键菜单状态  {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==");
        W("");

        // ① 资源管理器是不是在我们改完之后启动的 —— 决定「改了但没生效」还是「根本没改」
        W("── 资源管理器 ──");
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("explorer"))
            {
                try { W($"  pid={p.Id}  启动于 {p.StartTime:yyyy-MM-dd HH:mm:ss}"); }
                catch { W($"  pid={p.Id}  （启动时间不可读）"); }
            }
        }
        catch (Exception ex) { W("  读取失败：" + ex.Message); }

        var blockedPath = ContextScanner.BlockedPath;
        var hkcu = Reg.ValueNames(Hive.HKCU, blockedPath);
        var hklm = Reg.ValueNames(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked");
        W($"  Blocked(HKCU) {hkcu.Length} 项　Blocked(HKLM) {hklm.Length} 项");
        W("");

        // ② 扫描结果
        var all = ContextScanner.ScanAll();
        var hit = all.Where(i => filter.Length == 0
            || i.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || i.Sub.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || i.Group.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        W($"── 扫描结果：共 {all.Count} 项，命中 {hit.Count} 项 ──");
        W($"   （COM 扩展 {all.Count(i => i.Tab == "shellex" && !i.IsVerb && !i.IsPackage)} · "
          + $"命令 {all.Count(i => i.IsVerb)} · 应用包 {all.Count(i => i.IsPackage)} · "
          + $"发送到 {all.Count(i => i.Tab == "sendto")} · 新建 {all.Count(i => i.Tab == "new")}）");
        W("");

        foreach (var i in hit)
        {
            var state = i.Blocked ? "已屏蔽" : "显示";
            W($"[{state}] {i.Name}   （{i.Group} · {i.Kind}）");
            W($"   注册位置  {i.Hive}\\{i.Path}");
            if (i.Guid is { Length: > 0 })
                W($"   CLSID     {i.Guid}　Blocked 命中={(ContextScanner.IsBlocked(i.Guid) ? "是" : "否")}");
            if (i.Sub.Length > 0) W($"   说明      {i.Sub}");
            if (i.Invalid) W($"   失效      {i.InvalidReason}");
            if (i.IsPackage)
                W($"   包        {i.PackageFullName}（{i.PackageCount} 个包声明）—— 注册表里没有可摘的键");
            W("");
        }

        // ③ 每个被屏蔽的 GUID 还被谁用着
        W("── 被屏蔽的 GUID 的其它用途 ──");
        var roles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Note(string guid, string role)
        {
            if (guid.Length == 0) return;
            if (!roles.TryGetValue(guid, out var l)) roles[guid] = l = new List<string>();
            if (!l.Contains(role)) l.Add(role);
        }

        foreach (var guid in hkcu)
        {
            foreach (var loc in new[]
            {
                (Hive.HKLM, @"SOFTWARE\Classes\*\shellex\ContextMenuHandlers"),
                (Hive.HKLM, @"SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers"),
                (Hive.HKLM, @"SOFTWARE\Classes\Directory\Background\shellex\ContextMenuHandlers"),
                (Hive.HKLM, @"SOFTWARE\Classes\Drive\shellex\ContextMenuHandlers"),
                (Hive.HKCU, @"Software\Classes\*\shellex\ContextMenuHandlers"),
                (Hive.HKCU, @"Software\Classes\Directory\shellex\ContextMenuHandlers")
            })
                foreach (var name in Reg.SubKeyNames(loc.Item1, loc.Item2))
                    if (string.Equals(Reg.ReadString(loc.Item1, $@"{loc.Item2}\{name}", null)?.Trim(), guid,
                            StringComparison.OrdinalIgnoreCase))
                        Note(guid, "右键菜单 " + loc.Item2.Split('\\')[^2]);

            foreach (var hive in new[] { Hive.HKLM, Hive.HKCU })
            {
                var ov = hive == Hive.HKLM
                    ? @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers"
                    : @"Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers";
                foreach (var name in Reg.SubKeyNames(hive, ov))
                    if (string.Equals(Reg.ReadString(hive, $@"{ov}\{name}", null)?.Trim(), guid,
                            StringComparison.OrdinalIgnoreCase))
                        Note(guid, "图标叠加 " + name.Trim());
            }
        }

        foreach (var (guid, list) in roles.OrderBy(k => k.Key))
            W($"  {guid} → {string.Join("、", list)}");
        W("");

        // ④ 应用包声明的菜单项
        W("── 应用包（PackagedCom）声明的菜单项 ──");
        var pkgs = PackagedMenuScanner.Scan();
        if (pkgs.Count == 0) W("  （没有）");
        foreach (var e in pkgs)
        {
            W($"  {e.DisplayName}　{e.Group}　{e.Clsid}　Id={e.VerbId}");
            W($"     包 {e.PackageFullName}{(e.Packages.Count > 1 ? $"（{e.Packages.Count} 个包）" : "")}");
            if (e.ServerFullPath.Length > 0)
                W($"     服务器 {e.ServerFullPath} 存在={e.ServerExists}");
            if (e.IsSystem) W("     判定为系统自带");
        }

        // ⑤ 图标叠加：与菜单是两套注册，「图标没了」要单独查
        W("── 图标叠加 ──");
        W(IconOverlays.Report());

        Save(lines);
    }

    private static void Save(List<string> lines)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Paths.Data, "tmp"));
            var p = Path.Combine(Paths.Data, "tmp", $"menu-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(p, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            Console.WriteLine("log: " + p);
        }
        catch (Exception ex)
        {
            Log.Error("dev.menu", "write", "写菜单快照", ex);
        }
    }
}
#endif
