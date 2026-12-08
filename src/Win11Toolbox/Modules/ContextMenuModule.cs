using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

public sealed class MenuItem
{
    public string Id { get; init; } = "";
    public string Tab { get; init; } = "";      // shellex / sendto / new
    public string Group { get; init; } = "";

    /// <summary>右键菜单里实际显示的文字（有 MUIVerb 就取 MUIVerb）。</summary>
    public string Name { get; set; } = "";

    /// <summary>名字最终退化成了注册表键名 —— 说明注册表里根本没存菜单文字（v0.4 反馈第 2 条）。</summary>
    public bool NameFromKey { get; set; }

    /// <summary>名字是怎么来的（MUIVerb / CLSID 描述 / 处理程序自报标题 / 程序文件描述 / 键名）。</summary>
    public string NameSource { get; set; } = "";

    /// <summary>这项的文字可能要问 COM 处理程序才拿得到，扫描完异步补一次。</summary>
    public bool NeedsTitleProbe { get; set; }

    /// <summary>描述列：类型 / 注册位置 / DLL 或 GUID / 命令行，供需要细节时核对。</summary>
    public string Sub { get; set; } = "";

    /// <summary>类型标签：COM 扩展 / 命令 / 发送到 / 新建项。</summary>
    public string Kind { get; init; } = "";

    public bool Blocked { get; set; }
    public bool Invalid { get; set; }
    public string InvalidReason { get; set; } = "";
    public string? Guid { get; init; }
    public Hive Hive { get; init; } = Hive.HKCU;
    public string Path { get; init; } = "";      // handler 键 / 命令键 / ShellNew 键

    /// <summary>命令型菜单项的动词键（屏蔽靠 LegacyDisable），与 COM 扩展的 Blocked 机制不同。</summary>
    public bool IsVerb { get; init; }

    /// <summary>命令指向 Windows 自带程序 —— 删除前提示要更重。</summary>
    public bool IsSystem { get; init; }

    public string? FilePath { get; init; }       // 发送到项的真实文件
    public bool CanBlock { get; init; } = true;
    public bool CanDelete { get; init; } = true;

    // ---- 应用包（MSIX / 稀疏包）注册的项 ----
    // 这类项不在注册表里，没有可以改/删的键，也没有单项开关；能做的只有「卸载那个扩展包」。
    public bool IsPackage { get; init; }
    public string PackageFullName { get; init; } = "";
    public string InstallLocation { get; init; } = "";
    public string ServerPath { get; init; } = "";
    public int PackageCount { get; init; } = 1;

    public bool CanFilterAsVerb => IsVerb;
}

/// <summary>
/// 右键菜单管理（需求 5 章）：三类菜单项 + 快照版本。
///
/// v0.3 补齐了扫描范围（这是「右键里有抖音、工具里找不到」的根因）：
///   ① shellex\ContextMenuHandlers —— COM 扩展（360、TortoiseGit、显卡驱动…）
///   ② shell\&lt;动词&gt;                —— 传统命令菜单项（抖音、ToDesk、微信输入法、Git、cmd…）
///   ③ ShellNew                     —— 新建子菜单，含「ProgID 嵌套」形态（WPS 的新建全在这里）
/// 只扫 ① 会漏掉大半条目，因为绝大多数国产软件用的是 ②（写个 command 就完事，不需要注册 COM）。
///
/// 屏蔽策略（都不删内容）：
///   COM 扩展      → 写 HKCU\...\Shell Extensions\Blocked 的 GUID（当前用户生效，不弹 UAC）
///   命令型菜单项  → 给动词键写 LegacyDisable（HKLM 项走提权子进程）
///   发送到        → 文件移入 data\sendto-disabled\
///   新建          → ShellNew 键改名为 ShellNew.disabled
/// 永久删除一律先做整键快照（含子键），HKLM 项走提权；失败时回显真实原因，不谎报成功。
/// </summary>
public static class ContextScanner
{
    public static readonly string BlockedPath = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

    /// <summary>CLSID 与命令两种菜单项的注册位置。groupOrder 决定列表里的分组顺序。</summary>
    private static readonly (Hive hive, string path, string label)[] ComLocations =
    {
        (Hive.HKCU, @"Software\Classes\*\shellex\ContextMenuHandlers", "文件"),
        (Hive.HKLM, @"SOFTWARE\Classes\*\shellex\ContextMenuHandlers", "文件"),
        (Hive.HKCU, @"Software\Classes\AllFilesystemObjects\shellex\ContextMenuHandlers", "所有文件与文件夹"),
        (Hive.HKLM, @"SOFTWARE\Classes\AllFilesystemObjects\shellex\ContextMenuHandlers", "所有文件与文件夹"),
        (Hive.HKCU, @"Software\Classes\Directory\shellex\ContextMenuHandlers", "文件夹"),
        (Hive.HKLM, @"SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers", "文件夹"),
        (Hive.HKCU, @"Software\Classes\Directory\Background\shellex\ContextMenuHandlers", "文件夹背景"),
        (Hive.HKLM, @"SOFTWARE\Classes\Directory\Background\shellex\ContextMenuHandlers", "文件夹背景"),
        (Hive.HKCU, @"Software\Classes\Drive\shellex\ContextMenuHandlers", "驱动器"),
        (Hive.HKLM, @"SOFTWARE\Classes\Drive\shellex\ContextMenuHandlers", "驱动器")
    };

    private static readonly (Hive hive, string path, string label)[] VerbLocations =
    {
        (Hive.HKCU, @"Software\Classes\*\shell", "文件"),
        (Hive.HKLM, @"SOFTWARE\Classes\*\shell", "文件"),
        (Hive.HKCU, @"Software\Classes\AllFilesystemObjects\shell", "所有文件与文件夹"),
        (Hive.HKLM, @"SOFTWARE\Classes\AllFilesystemObjects\shell", "所有文件与文件夹"),
        (Hive.HKCU, @"Software\Classes\Directory\shell", "文件夹"),
        (Hive.HKLM, @"SOFTWARE\Classes\Directory\shell", "文件夹"),
        (Hive.HKCU, @"Software\Classes\Directory\Background\shell", "文件夹背景"),
        (Hive.HKLM, @"SOFTWARE\Classes\Directory\Background\shell", "文件夹背景"),
        (Hive.HKCU, @"Software\Classes\Drive\shell", "驱动器"),
        (Hive.HKLM, @"SOFTWARE\Classes\Drive\shell", "驱动器")
    };

    private static readonly string[] GroupOrder =
        { "文件", "所有文件与文件夹", "文件夹", "文件夹背景", "驱动器", "发送到", "已屏蔽（data\\sendto-disabled）", "新建（当前用户）", "新建（系统）" };

    public static List<MenuItem> ScanAll()
    {
        var list = new List<MenuItem>();
        list.AddRange(ScanShellExt());
        list.AddRange(ScanVerbs());
        list.AddRange(ScanPackaged());
        list.AddRange(ScanSendTo());
        list.AddRange(ScanShellNew());
        Log.Info("cm.scan", "context-menu", "扫描右键菜单项",
            $"total={list.Count} com={list.Count(i => i.Tab == "shellex" && !i.IsVerb && !i.IsPackage)} " +
            $"verb={list.Count(i => i.IsVerb)} pkg={list.Count(i => i.IsPackage)} " +
            $"new={list.Count(i => i.Tab == "new")} " +
            $"sendto={list.Count(i => i.Tab == "sendto")} " +
            $"blocked={list.Count(i => i.Blocked)} invalid={list.Count(i => i.Invalid)}");

        // 失效项逐条落日志：出问题时能定位是「哪个 GUID / 哪条路径」判成了失效
        foreach (var it in list.Where(i => i.Invalid))
            Log.Warn("cm.scan.invalid", it.Path, "判定为失效项", it.InvalidReason);

        // 整体再排一次：COM 扩展与命令型在同一组里按「显示中 → 已屏蔽 → 名称」混排，
        // 否则列表会先堆完所有 COM 项再出现命令项，用户找「抖音」还是得翻半天。
        return Order(list);
    }

    /// <summary>分组 → 组内排序（显示中的在前，再按菜单文字）。</summary>
    private static List<MenuItem> Order(List<MenuItem> items)
        => items
            .OrderBy(i => Array.IndexOf(GroupOrder, i.Group) is var n && n >= 0 ? n : 99)
            .ThenBy(i => i.Blocked)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// 异步补到真实标题后需要重排：名字从小写键名变成中文标题，位置会变（中文排在拉丁字母后）。
    /// 不重排的话，用户看到的是一条「名字变了但还停在原来位置」的列表。
    /// </summary>
    public static List<MenuItem> SortForDisplay(List<MenuItem> items) => Order(items);

    private static List<MenuItem> ScanShellExt()
    {
        var result = new List<MenuItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var loc in ComLocations)
        {
            foreach (var name in Reg.SubKeyNames(loc.hive, loc.path))
            {
                // 同一个 handler 会在「文件 / 文件夹」多处注册，按 位置+名字 去重；
                // 不同 hive 的同名项要分别保留（屏蔽只对当前用户生效，用户需要看到系统级那一份）
                var dedupe = $"{loc.hive}|{loc.label}|{name}";
                if (!seen.Add(dedupe)) continue;

                // handler 键有三种常见形态，必须都覆盖（否则会误判成「CLSID 不存在」）：
                //   a) 键名就是 {GUID}，默认值 = 显示名      → Shell 自带扩展（如 Start Menu Pin）
                //   b) 键名是普通名，默认值 = {GUID}          → 第三方扩展（如 TortoiseGit / 360）
                //   c) 键名是普通名且默认值为空                → 无效残留
                // 另注：个别软件会写带前导空格的键名（如 " filesyncex"），显示前需 Trim。
                var keyName = name.Trim();
                var keyPath = $@"{loc.path}\{name}";
                var def = Reg.ReadString(loc.hive, keyPath, null)?.Trim() ?? "";

                var guid = "";
                var nameHint = "";
                if (LooksLikeGuid(keyName)) { guid = keyName; nameHint = def; }
                else if (LooksLikeGuid(def)) { guid = def; }
                else if (def.Length > 0) { nameHint = def; }

                string dll = "";
                string clsidName = "";
                bool invalid = false;
                string reason = "";

                if (guid.Length == 0)
                {
                    invalid = true;
                    reason = "handler 未指向 CLSID（键名与默认值里都找不到 GUID）";
                }
                else if (!TryResolveClsid(guid, out clsidName, out dll))
                {
                    invalid = true;
                    reason = "CLSID 不存在（应用可能已卸载，残留键）";
                }

                if (!invalid && dll.Length > 0 && !File.Exists(dll))
                {
                    invalid = true;
                    reason = "DLL 不存在：" + dll;
                }

                // 菜单文字优先级：MUIVerb > 键默认值（显示名）> CLSID 默认值 > 键名。
                // 只按 CLSID 默认值取名会出现「工具里写 TortoiseGit，右键里写 Git Commit…」的错位，
                // 所以 MUIVerb 必须排第一 —— 它才是 shell 真正渲染到菜单上的那句文字。
                var mui = MenuNameResolver.Indirect(Reg.ReadString(loc.hive, keyPath, "MUIVerb") ?? "");
                // 只有三个正规来源全空，才算「退化成键名」。
                // CLSID 描述恰好等于键名（本机 TortoiseGit 就是这种情况）是有效的可读产品名，
                // 用 Equals(menuText, keyName) 判定会把它误标成「注册表键名」（v0.4 复查发现）。
                bool hasOwnName = mui.Length > 0 || nameHint.Length > 0 || clsidName.Length > 0;
                var menuText = mui.Length > 0 ? mui
                    : nameHint.Length > 0 ? MenuNameResolver.Indirect(nameHint)
                    : clsidName.Length > 0 ? MenuNameResolver.Indirect(clsidName)
                    : keyName;
                var nameFromKey = !hasOwnName;

                bool blocked = guid.Length > 0 && IsBlocked(guid);

                var detail = dll.Length > 0 ? dll : (guid.Length > 0 ? guid : "未指向 CLSID");
                // 键名是 GUID 时不重复显示（GUID 已在上面用来解析，写出来只是噪声）
                if (!string.Equals(keyName, menuText, StringComparison.OrdinalIgnoreCase) && !LooksLikeGuid(keyName))
                    detail += $"　·　键名 {keyName}";
                detail += $"　·　{loc.hive}";

                result.Add(new MenuItem
                {
                    Id = $"com|{loc.hive}|{loc.label}|{name}",
                    Tab = "shellex",
                    Group = loc.label,
                    Name = menuText,
                    NameFromKey = nameFromKey,
                    // 名字只来自 CLSID 描述（注册表里没有 MUIVerb、也没有键默认值）时，去问一次处理程序本身：
                    // 夸克这种项在菜单里写的是「上传到夸克网盘」，注册表里只有 "Quark AI Context Menu"，
                    // 用户按菜单上看到的字搜是搜不到的。
                    NeedsTitleProbe = mui.Length == 0 && nameHint.Length == 0 && guid.Length > 0,
                    NameSource = mui.Length > 0 ? "MUIVerb" : nameHint.Length > 0 ? "键默认值" : clsidName.Length > 0 ? "CLSID 描述" : "注册表键名",
                    Sub = detail,
                    Kind = "COM 扩展",
                    Blocked = blocked,
                    Invalid = invalid,
                    InvalidReason = reason,
                    Guid = guid.Length > 0 ? guid : null,
                    Hive = loc.hive,
                    Path = keyPath,
                    CanBlock = guid.Length > 0,
                    CanDelete = true
                });
            }
        }

        return Order(result);
    }

    /// <summary>
    /// 传统「命令型」菜单项：shell\&lt;动词&gt;。抖音壁纸、ToDesk 快传、微信输入法隔空传送、Git、
    /// cmd/PowerShell 这些全部注册在这里，没有 CLSID —— 只扫 ContextMenuHandlers 必然漏掉它们。
    /// </summary>
    private static List<MenuItem> ScanVerbs()
    {
        var result = new List<MenuItem>();

        foreach (var loc in VerbLocations)
        {
            foreach (var name in Reg.SubKeyNames(loc.hive, loc.path))
            {
                var keyPath = $@"{loc.path}\{name}";
                if (!Reg.Exists(loc.hive, keyPath)) continue;

                var command = Reg.ReadString(loc.hive, keyPath + @"\command", null) ?? "";
                var handler = Reg.ReadString(loc.hive, keyPath, "ExplorerCommandHandler")?.Trim() ?? "";
                bool looksGuid = LooksLikeGuid(handler);

                var exe = "";
                if (command.Length > 0)
                {
                    var split = Sys.SplitCommand(command);
                    exe = split?.exe is { Length: > 0 } e ? Sys.Expand(e) : "";
                }

                // 名字解析链集中在 MenuNameResolver：MUIVerb → 键默认值 → CLSID 语言资源 / 描述
                // → exe 文件描述 → Windows 内置动词表 → 注册表键名（并标记「这是键名」）。
                // 「小米互传」这类只有 ExplorerCommandHandler、注册表里没有任何文字，
                // 会先落成键名，扫描完再由子进程问 COM 要真实标题补上。
                var hasOwnText = !string.IsNullOrWhiteSpace(Reg.ReadString(loc.hive, keyPath, "MUIVerb"))
                                 || !string.IsNullOrWhiteSpace(Reg.ReadString(loc.hive, keyPath, null));
                var (menuText, nameFromKey, nameSource) =
                    MenuNameResolver.ResolveVerb(loc.hive, keyPath, name, looksGuid ? handler : "", exe);

                bool invalid = false;
                string reason = "";
                // 只对「写死了路径」的命令判失效。裸程序名（powershell.exe、cmd.exe）走 PATH 解析，
                // 拿 File.Exists 判会全被判成失效 —— 这是 v0.3 之前「失效 9 项」里的一批误报。
                var isBareName = exe.Length > 0 && !Path.IsPathRooted(exe);
                if (exe.Length > 0 && !isBareName && !File.Exists(exe))
                {
                    invalid = true;
                    reason = "命令指向的程序不存在：" + exe;
                }

                bool programOnly = Reg.Read(loc.hive, keyPath, "ProgrammaticAccessOnly").Existed;
                bool legacy = Reg.Read(loc.hive, keyPath, "LegacyDisable").Existed;
                bool blocked = looksGuid ? IsBlocked(handler) : legacy;

                var kind = looksGuid ? "命令 · COM 处理程序" : "命令";
                if (programOnly) kind += " · 程序专用";

                var sub = command.Length > 0 ? command
                    : looksGuid ? $"ExplorerCommandHandler {handler}"
                    : "未登记 command（由 shell 或 DLL 内部实现）";
                sub += $"　·　键名 {name}　·　{loc.hive}";
                if (nameFromKey) sub += "　·　文字来源：注册表键名";

                var isSystem = exe.Length > 0 &&
                               exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                   StringComparison.OrdinalIgnoreCase);

                result.Add(new MenuItem
                {
                    Id = $"verb|{loc.hive}|{loc.label}|{name}",
                    Tab = "shellex",
                    Group = loc.label,
                    Name = menuText,
                    NameFromKey = nameFromKey,
                    NameSource = nameSource,
                    // 只有「注册了 COM 处理程序、自己又没写文字」的项才值得起子进程去问，
                    // 其它项要么注册表就有文字，要么问了也没有。
                    NeedsTitleProbe = looksGuid && !hasOwnText,
                    Sub = sub,
                    Kind = kind,
                    Blocked = blocked,
                    Invalid = invalid,
                    InvalidReason = reason,
                    Guid = looksGuid ? handler : null,
                    Hive = loc.hive,
                    Path = keyPath,
                    IsVerb = true,
                    IsSystem = isSystem,
                    CanBlock = true,
                    CanDelete = true
                });
            }
        }

        return Order(result);
    }

    /// <summary>
    /// 由应用包（MSIX / 稀疏包）注册的右键菜单项。
    ///
    /// 用户现场：夸克能关掉了，但 TortoiseGit 关不掉；百度网盘「自动备份该文件夹」也一直在。
    /// 前者是应用包声明的新版菜单项（Win11 新菜单），后者是包 + 经典动词并存 ——
    /// 它们都不在 `shellex\ContextMenuHandlers`，改注册表没有作用点。
    /// 这里把它们如实列出来，并标成「应用包」，避免用户以为是工具漏扫。
    /// </summary>
    private static List<MenuItem> ScanPackaged()
    {
        var result = new List<MenuItem>();

        foreach (var e in PackagedMenuScanner.Scan())
        {
            var name = e.DisplayName.Length > 0 ? e.DisplayName : e.PackageFamily;
            var detail = $"新版菜单项 {e.VerbId}　·　{e.Clsid}　·　{e.PackageFullName}";
            if (e.Packages.Count > 1) detail += $"　·　{e.Packages.Count} 个包重复声明";
            if (e.ServerFullPath.Length > 0 && !e.ServerExists) detail += $"　·　服务器文件已不存在：{e.ServerFullPath}";

            result.Add(new MenuItem
            {
                Id = $"pkg|{e.Clsid}|{e.ItemType}",
                Tab = "shellex",
                Group = e.Group,
                Name = name,
                Sub = detail,
                Kind = "应用包",
                // 没有可改的键、没有单项开关：只能卸载整个扩展包。开关置灰是如实的，
                // 给一个点了没用的开关才是骗人。
                CanBlock = false,
                CanDelete = false,
                IsPackage = true,
                IsSystem = e.IsSystem,
                ServerPath = e.ServerFullPath,
                PackageFullName = e.PackageFullName,
                InstallLocation = e.InstallLocation,
                PackageCount = e.Packages.Count
            });

            if (e.ServerFullPath.Length > 0 && !e.ServerExists)
                Log.Warn("cm.scan.pkg", e.PackageFullName, "包声明的服务器文件不存在", e.ServerFullPath);
        }

        return result;
    }

    /// <summary>
    /// 展开 "@C:\path\app.dll,-123" 这类间接字符串（shell 的语言资源引用）。
    /// 展开失败就原样返回，绝不编造 —— 菜单里写的是什么就照原样展示。
    /// v0.4 起统一走 MenuNameResolver.Indirect，这里只保留一个薄封装，避免两套实现跑偏。
    /// </summary>
    private static string ResolveIndirect(string raw) => MenuNameResolver.Indirect(raw);

    /// <summary>
    /// 解析 CLSID → 友好名 + 服务器 DLL。依次尝试：
    ///   HKCR\CLSID\{guid}            常规 64 位注册
    ///   HKCR\Wow6432Node\CLSID\{guid} 32 位扩展（大量旧式 shell 扩展只注册在这里）
    ///   HKCU\Software\Classes\CLSID\{guid} 当前用户私有注册
    /// 找不到返回 false（由调用方标记为「CLSID 不存在」）。
    /// </summary>
    private static bool TryResolveClsid(string guid, out string friendly, out string dll)
    {
        friendly = "";
        dll = "";

        var candidates = new (Hive hive, string path)[]
        {
            (Hive.HKCR, $@"CLSID\{guid}"),
            (Hive.HKCR, $@"Wow6432Node\CLSID\{guid}"),
            (Hive.HKCU, $@"Software\Classes\CLSID\{guid}")
        };

        foreach (var (hive, path) in candidates)
        {
            if (!Reg.Exists(hive, path)) continue;

            friendly = Reg.ReadString(hive, path, null)?.Trim() ?? "";

            var server = Reg.ReadString(hive, path + @"\InprocServer32", null)?.Trim() ?? "";
            if (server.Length == 0)
                server = Reg.ReadString(hive, path + @"\LocalServer32", null)?.Trim() ?? "";
            dll = CleanServerPath(server);

            return true;
        }

        return false;
    }

    /// <summary>键名/默认值是否形如 {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}。</summary>
    private static bool LooksLikeGuid(string s)
    {
        if (s.Length < 38 || s[0] != '{' || s[^1] != '}') return false;
        for (int i = 1; i < s.Length - 1; i++)
        {
            var c = s[i];
            if (!(char.IsAsciiHexDigit(c) || c == '-')) return false;
        }
        return true;
    }

    /// <summary>把 InprocServer32 的值清洗成真实文件路径：展开环境变量、去引号、去尾部参数。</summary>
    private static string CleanServerPath(string raw)
    {
        if (raw.Length == 0) return "";

        var s = Sys.Expand(raw).Trim();

        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            if (end > 1) return s.Substring(1, end - 1).Trim();
        }

        // 无引号时按第一个 ".dll" / ".exe" 截断（例如 "C:\a\b.dll /Embedding"）
        foreach (var ext in new[] { ".dll", ".exe", ".ocx" })
        {
            var idx = s.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return s.Substring(0, idx + ext.Length).Trim();
        }

        return s;
    }

    public static bool IsBlocked(string guid)
    {
        return Reg.Read(Hive.HKCU, BlockedPath, guid).Existed
            || Reg.Read(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked", guid).Existed;
    }

    private static List<MenuItem> ScanSendTo()
    {
        var result = new List<MenuItem>();
        var dir = Sys.SendToPath;

        void AddFile(string file, bool blocked)
        {
            var isDir = Directory.Exists(file);
            string target = "";
            if (!isDir && file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                target = ResolveShortcut(file);

            var invalid = !isDir && target.Length > 0 && !File.Exists(target) && !Directory.Exists(target);

            result.Add(new MenuItem
            {
                Id = "sendto|" + System.IO.Path.GetFileName(file),
                Tab = "sendto",
                Group = blocked ? "已屏蔽（data\\sendto-disabled）" : "发送到",
                Name = System.IO.Path.GetFileNameWithoutExtension(file),
                Sub = isDir ? "文件夹（子菜单）" : (target.Length > 0 ? target : file),
                Kind = isDir ? "发送到 · 子菜单" : "发送到 · 快捷方式",
                Blocked = blocked,
                Invalid = invalid,
                InvalidReason = invalid ? "目标不存在：" + target : "",
                FilePath = file,
                CanDelete = !isDir
            });
        }

        try
        {
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir))
                    AddFile(f, false);
        }
        catch (Exception ex) { Log.Error("cm.scan-sendto", dir, "枚举发送到目录", ex); }

        try
        {
            if (Directory.Exists(Paths.SendToDisabled))
                foreach (var f in Directory.GetFiles(Paths.SendToDisabled))
                    AddFile(f, true);
        }
        catch (Exception ex) { Log.Error("cm.scan-sendto", Paths.SendToDisabled, "枚举已屏蔽项", ex); }

        return result.OrderBy(i => i.Blocked).ThenBy(i => i.Name).ToList();
    }

    private static string ResolveShortcut(string lnk)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return "";
            var shell = Activator.CreateInstance(type);
            if (shell == null) return "";
            var sc = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            if (sc == null) return "";
            var target = sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
            return target ?? "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 「新建」子菜单的真实来源：ShellNew 键。
    ///
    /// 三种形态都要扫（前两种 v0.3 起扫，第三种 v1.8 补上）：
    ///   a) .ext\ShellNew                    ← 记事本、压缩文件夹这类
    ///   b) .ext\&lt;ProgID&gt;\ShellNew          ← WPS、SolidWorks 这类带自己 ProgID 的
    ///   c) &lt;ProgID&gt;\ShellNew                ← 「文本文档」在这里：本机是
    ///      HKLM\SOFTWARE\Classes\txtfile\ShellNew，而 .txt 的默认 ProgID 是 txtfilelegacy，
    ///      只沿「扩展名往下找」永远碰不到它 —— 这就是用户反馈「新建里看不到 txt」的根因。
    /// 菜单文字取自 MenuText / ItemName，取不到再用 ProgID 或扩展名的显示名。
    /// </summary>
    private static List<MenuItem> ScanShellNew()
    {
        var result = new List<MenuItem>();

        foreach (var hive in new[] { Hive.HKCU, Hive.HKLM })
        {
            var basePath = hive == Hive.HKCU ? @"Software\Classes" : @"SOFTWARE\Classes";

            // 形态 c 要反查「这个 ProgID 属于哪些扩展名」，两条线索都用上：
            //   扩展名默认值指过去的     → 主关联
            //   扩展名的 OpenWithProgids → 打开方式候选（txtfile 只能靠这条反查到 .txt）
            var extProgId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var extOpenWith = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var nestedPids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ext in Reg.SubKeyNames(hive, basePath))
            {
                if (!ext.StartsWith('.')) continue;

                var extPath = $@"{basePath}\{ext}";

                var defPid = (Reg.ReadString(hive, extPath, null) ?? "").Trim();
                if (defPid.Length > 0) extProgId[ext] = defPid;

                var openWith = Reg.ValueNames(hive, $@"{extPath}\OpenWithProgids");
                if (openWith.Length > 0) extOpenWith[ext] = openWith.ToList();

                // 直接挂壳 + ProgID 嵌套，各取正常与已屏蔽两种形态
                var holders = new List<(string holderPath, string progId)> { (extPath, "") };
                foreach (var sub in Reg.SubKeyNames(hive, extPath))
                    holders.Add(($@"{extPath}\{sub}", sub));

                foreach (var (holderPath, progId) in holders)
                {
                    var normal = $@"{holderPath}\ShellNew";
                    var disabled = $@"{holderPath}\ShellNew.disabled";
                    bool hasNormal = Reg.Exists(hive, normal);
                    bool hasDisabled = Reg.Exists(hive, disabled);
                    if (!hasNormal && !hasDisabled) continue;

                    var keyPath = hasNormal ? normal : disabled;
                    var (typeText, detail, invalid, reason) = ReadShellNewKind(hive, keyPath);

                    // 已经作为「扩展名\ProgID\ShellNew」收录过的，形态 c 不再重复列一遍
                    if (progId.Length > 0) nestedPids.Add(progId);

                    // 菜单文字：MenuText > ItemName > ProgID 显示名 > 扩展名
                    var menuText = ResolveIndirect(Reg.ReadString(hive, keyPath, "MenuText") ?? "");
                    if (menuText.Length == 0)
                        menuText = ResolveIndirect(Reg.ReadString(hive, keyPath, "ItemName") ?? "");
                    if (menuText.Length == 0 && progId.Length > 0)
                        menuText = (Reg.ReadString(Hive.HKCR, progId, null) ?? "").Trim();
                    if (menuText.Length == 0)
                    {
                        var p = (Reg.ReadString(Hive.HKCR, ext, null) ?? "").Trim();
                        menuText = p.Length > 0 ? (Reg.ReadString(Hive.HKCR, p, null) ?? "").Trim() : "";
                    }
                    if (menuText.Length == 0) menuText = ext;

                    var desc = Reg.ReadString(Hive.HKCR, ext, null) ?? ext;
                    var where = progId.Length > 0 ? $"{ext}\\{progId}" : ext;

                    result.Add(new MenuItem
                    {
                        Id = $"new|{hive}|{keyPath}",
                        Tab = "new",
                        Group = hive == Hive.HKCU ? "新建（当前用户）" : "新建（系统）",
                        Name = menuText,
                        Sub = $"{ext} · {desc} · {typeText}" + (detail.Length > 0 ? " · " + detail : "") +
                              $"　·　{where}　·　{hive}",
                        Kind = "新建项",
                        Blocked = hasDisabled && !hasNormal,
                        Invalid = invalid,
                        InvalidReason = reason,
                        Hive = hive,
                        Path = keyPath,
                        CanDelete = true
                    });
                }
            }

            result.AddRange(ScanProgIdShellNew(hive, basePath, extProgId, extOpenWith, nestedPids));
        }

        return Order(result);
    }

    /// <summary>
    /// 形态 c：ProgID 自己挂着 ShellNew（`Classes\txtfile\ShellNew`）。
    /// 这种项没有「扩展名」这一层目录，屏蔽/删除都得作用在 ProgID 键上 ——
    /// SetBlocked 里算出的 parent 正好是 ProgID 名，改名逻辑不用另写。
    /// </summary>
    private static List<MenuItem> ScanProgIdShellNew(Hive hive, string basePath,
        Dictionary<string, string> extProgId, Dictionary<string, List<string>> extOpenWith,
        HashSet<string> nestedPids)
    {
        var result = new List<MenuItem>();

        try
        {
            // 用原始 RegistryKey 枚举：Classes 下有 5000+ 键，逐个走 Reg.Exists 要重开 base key，
            // 这里只打开一次，逐键查子键名。
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                hive == Hive.HKCU ? Microsoft.Win32.RegistryHive.CurrentUser : Microsoft.Win32.RegistryHive.LocalMachine,
                Microsoft.Win32.RegistryView.Default);
            using var classes = baseKey.OpenSubKey(basePath, false);
            if (classes == null) return result;

            foreach (var pid in classes.GetSubKeyNames())
            {
                if (pid.StartsWith('.') || pid.StartsWith('*')) continue;
                if (nestedPids.Contains(pid)) continue;

                using var pk = classes.OpenSubKey(pid, false);
                if (pk == null) continue;

                var subs = pk.GetSubKeyNames();
                bool hasNormal = subs.Any(s => string.Equals(s, "ShellNew", StringComparison.OrdinalIgnoreCase));
                bool hasDisabled = !hasNormal &&
                                   subs.Any(s => string.Equals(s, "ShellNew.disabled", StringComparison.OrdinalIgnoreCase));
                if (!hasNormal && !hasDisabled) continue;

                // 反查扩展名：查不到就不列 —— 没有任何扩展名指向的 ProgID，
                // 用户「新建」里根本看不到，列出来只是噪声。
                // 主关联（扩展名默认值指过来的）排前面，同一 ProgID 常被 .gitignore 这类
                // 纯文本扩展名一起挂在 OpenWithProgids 里，按长度排让 .txt 这种先露出来。
                var exts = new List<string>();
                foreach (var kv in extProgId)
                    if (string.Equals(kv.Value, pid, StringComparison.OrdinalIgnoreCase)) exts.Add(kv.Key);
                foreach (var kv in extOpenWith)
                    if (kv.Value.Any(v => string.Equals(v, pid, StringComparison.OrdinalIgnoreCase)) &&
                        !exts.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                        exts.Add(kv.Key);
                if (exts.Count == 0) continue;
                exts = exts.OrderBy(e => e.Length).ThenBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();
                var extLabel = exts.Count <= 3
                    ? string.Join("、", exts)
                    : string.Join("、", exts.Take(3)) + $" 等 {exts.Count} 个扩展名";

                var keyPath = $@"{basePath}\{pid}\" + (hasNormal ? "ShellNew" : "ShellNew.disabled");
                var (typeText, detail, invalid, reason) = ReadShellNewKind(hive, keyPath);

                // 名字：MenuText > ItemName > ProgID 默认值 > FriendlyTypeName > 内置类型名 > ProgID
                var menuText = ResolveIndirect(Reg.ReadString(hive, keyPath, "MenuText") ?? "");
                if (menuText.Length == 0)
                    menuText = ResolveIndirect(Reg.ReadString(hive, keyPath, "ItemName") ?? "");
                var nameSource = "ShellNew 文字";
                if (menuText.Length == 0)
                {
                    menuText = ResolveIndirect(Reg.ReadString(Hive.HKCR, pid, null) ?? "");
                    nameSource = "ProgID 默认值";
                }
                if (menuText.Length == 0)
                {
                    menuText = ResolveIndirect(Reg.ReadString(Hive.HKCR, pid, "FriendlyTypeName") ?? "");
                    nameSource = "ProgID 类型名";
                }
                if (menuText.Length == 0 && ProgIdBuiltinNames.TryGetValue(pid, out var builtin))
                {
                    menuText = builtin;
                    nameSource = "内置类型名";
                }
                var nameFromKey = menuText.Length == 0;
                if (nameFromKey)
                {
                    menuText = pid;
                    nameSource = "ProgID 键名";
                }

                result.Add(new MenuItem
                {
                    Id = $"new|{hive}|{keyPath}",
                    Tab = "new",
                    Group = hive == Hive.HKCU ? "新建（当前用户）" : "新建（系统）",
                    Name = menuText,
                    NameFromKey = nameFromKey,
                    NameSource = nameSource,
                    Sub = $"{extLabel} · {typeText}" + (detail.Length > 0 ? " · " + detail : "") +
                          $"　·　ProgID {pid}　·　{hive}",
                    Kind = "ProgID 级新建",
                    Blocked = hasDisabled && !hasNormal,
                    Invalid = invalid,
                    InvalidReason = reason,
                    Hive = hive,
                    Path = keyPath,
                    CanDelete = true
                });
            }
        }
        catch (Exception ex)
        {
            Log.Error("cm.scan.shellnew", $"{hive}\\{basePath}", "枚举 ProgID 级 ShellNew", ex);
        }

        return result;
    }

    /// <summary>读 ShellNew 键的「新建方式」：空文件 / 模板文件 / 命令 / 二进制。</summary>
    private static (string typeText, string detail, bool invalid, string reason) ReadShellNewKind(Hive hive, string keyPath)
    {
        if (Reg.Read(hive, keyPath, "NullFile").Existed) return ("空文件", "", false, "");

        if (Reg.Read(hive, keyPath, "FileName").Existed)
        {
            var file = Sys.Expand(Reg.ReadString(hive, keyPath, "FileName") ?? "");
            if (file.Length > 0 && !File.Exists(file))
                return ("模板文件", file, true, "模板文件不存在：" + file);
            return ("模板文件", file, false, "");
        }

        if (Reg.Read(hive, keyPath, "Command").Existed)
            return ("命令", Reg.ReadString(hive, keyPath, "Command") ?? "", false, "");

        if (Reg.Read(hive, keyPath, "Data").Existed) return ("二进制", "", false, "");

        return ("未知", "", false, "");
    }

    /// <summary>
    /// 少数 ProgID 在注册表里一个字都没有（`txtfile` 连默认值都是空），
    /// 菜单文字由 shell32 按资源给出。这里只补确认过的几个，不猜。
    /// </summary>
    private static readonly Dictionary<string, string> ProgIdBuiltinNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["txtfile"] = "文本文档"
    };

    // ---------------- 操作 ----------------

    public static (bool ok, string message) SetBlocked(MenuItem item, bool blocked)
    {
        try
        {
            switch (item.Tab)
            {
                case "shellex":
                {
                    // COM 扩展（或命令型里的 ExplorerCommandHandler）：统一走 Blocked GUID 列表
                    if (!item.IsVerb || item.Guid != null)
                    {
                        if (item.Guid == null) return (false, "该项没有 CLSID，无法屏蔽");

                        if (blocked)
                        {
                            SnapshotEngine.Capture("右键菜单-屏蔽", new[] { new RegRef(Hive.HKCU, BlockedPath, item.Guid) }, item.Name);
                            var ok = Reg.WriteString(Hive.HKCU, BlockedPath, item.Guid, "");
                            Log.Op("cm.block", item.Guid, "写入 Blocked", ok);
                            return (ok, ok ? "已屏蔽，重启资源管理器后生效" : "写入 Blocked 失败，见日志");
                        }

                        SnapshotEngine.Capture("右键菜单-恢复", new[] { new RegRef(Hive.HKCU, BlockedPath, item.Guid) }, item.Name);
                        var removed = Reg.DeleteValue(Hive.HKCU, BlockedPath, item.Guid);
                        Log.Op("cm.unblock", item.Guid, "移除 Blocked", removed);
                        return (removed, removed ? "已恢复，重启资源管理器后生效" : "移除 Blocked 失败，见日志");
                    }

                    // 命令型菜单项：LegacyDisable 是 shell 官方认可的「保留键、但从菜单里隐藏」
                    if (blocked)
                    {
                        SnapshotEngine.Capture("右键菜单-屏蔽", new[] { new RegRef(item.Hive, item.Path, "LegacyDisable") }, item.Name);
                        var ok = WriteStringMaybeElevated(item.Hive, item.Path, "LegacyDisable", "");
                        Log.Op("cm.legacy", $"{item.Hive}\\{item.Path}", "写 LegacyDisable", ok);
                        return (ok, ok ? "已屏蔽，重启资源管理器后生效" : "写入 LegacyDisable 失败，见日志");
                    }
                    else
                    {
                        SnapshotEngine.Capture("右键菜单-恢复", new[] { new RegRef(item.Hive, item.Path, "LegacyDisable") }, item.Name);
                        var ok = DeleteValueMaybeElevated(item.Hive, item.Path, "LegacyDisable");
                        Log.Op("cm.legacy", $"{item.Hive}\\{item.Path}", "删 LegacyDisable", ok);
                        return (ok, ok ? "已恢复，重启资源管理器后生效" : "移除 LegacyDisable 失败，见日志");
                    }
                }

                case "sendto":
                {
                    if (item.FilePath == null) return (false, "找不到文件路径");
                    var name = System.IO.Path.GetFileName(item.FilePath);

                    if (blocked)
                    {
                        Paths.EnsureDir(Paths.SendToDisabled);
                        var dest = System.IO.Path.Combine(Paths.SendToDisabled, name);
                        File.Move(item.FilePath, dest, true);
                        Log.Info("cm.sendto-block", item.FilePath, "移入 sendto-disabled", dest);
                        return (true, "已移出「发送到」，重启资源管理器后生效");
                    }

                    var back = System.IO.Path.Combine(Sys.SendToPath, name);
                    if (File.Exists(back))
                        return (false, "发送到目录里已有同名项，未覆盖：" + name);
                    Paths.EnsureDir(Sys.SendToPath);
                    File.Move(item.FilePath, back, true);
                    Log.Info("cm.sendto-restore", item.FilePath, "移回发送到", back);
                    return (true, "已恢复到「发送到」");
                }

                case "new":
                {
                    var parent = System.IO.Path.GetDirectoryName(item.Path)!.Replace('/', '\\');
                    string oldName, newName;
                    if (blocked) { oldName = "ShellNew"; newName = "ShellNew.disabled"; }
                    else { oldName = "ShellNew.disabled"; newName = "ShellNew"; }

                    if (item.Hive == Hive.HKLM && !Elevation.IsAdmin())
                    {
                        var res = Elevation.Run("shellnew", new Dictionary<string, string>
                        {
                            ["hive"] = "HKLM",
                            ["parent"] = parent,
                            ["old"] = oldName,
                            ["new"] = newName
                        });
                        return (res.Ok, res.Message);
                    }

                    var ok = Reg.RenameKey(item.Hive, parent, oldName, newName);
                    Log.Op("cm.shellnew", $"{item.Hive}\\{parent}", $"{oldName} → {newName}", ok);
                    return (ok, ok ? "已" + (blocked ? "屏蔽" : "恢复") + "，重启资源管理器后生效" : "改名失败，见日志");
                }
            }

            return (false, "未知类型");
        }
        catch (Exception ex)
        {
            Log.Error("cm.setblocked", item.Id, blocked ? "屏蔽" : "恢复", ex);
            return (false, ex.Message);
        }
    }

    private static bool WriteStringMaybeElevated(Hive hive, string path, string name, string value)
    {
        if (hive == Hive.HKLM && !Elevation.IsAdmin())
        {
            var res = Elevation.Run("reg", new Dictionary<string, string>
            {
                ["hive"] = "HKLM",
                ["path"] = path,
                ["name"] = name,
                ["kind"] = "string",
                ["value"] = value,
                ["mode"] = "set"
            });
            return res.Ok;
        }

        var ok = Reg.WriteString(hive, path, name, value);
        // 写完回读确认：权限不足时 .NET 有时不抛异常，只是没写进去
        return ok && Reg.Read(hive, path, name).Existed;
    }

    private static bool DeleteValueMaybeElevated(Hive hive, string path, string name)
    {
        if (hive == Hive.HKLM && !Elevation.IsAdmin())
        {
            var res = Elevation.Run("reg", new Dictionary<string, string>
            {
                ["hive"] = "HKLM",
                ["path"] = path,
                ["name"] = name,
                ["mode"] = "delete"
            });
            return res.Ok;
        }

        var ok = Reg.DeleteValue(hive, path, name);
        return ok && !Reg.Read(hive, path, name).Existed;
    }

    public static (bool ok, string message) Delete(MenuItem item)
    {
        try
        {
            switch (item.Tab)
            {
                case "shellex":
                case "new":
                {
                    // 整棵子树入快照：命令型键下面还有 command 子键，只记值会恢复成空壳
                    var snap = SnapshotEngine.CaptureTree("右键菜单-永久删除", item.Hive, item.Path, item.Name);
                    if (snap == null) return (false, "快照失败，操作已中止（未做任何删除）");

                    string error;
                    bool ok;
                    if (item.Hive == Hive.HKLM && !Elevation.IsAdmin())
                    {
                        var res = Elevation.Run("reg", new Dictionary<string, string>
                        {
                            ["hive"] = "HKLM",
                            ["path"] = item.Path,
                            ["mode"] = "deletekey"
                        });
                        ok = res.Ok && !Reg.Exists(Hive.HKLM, item.Path);
                        error = res.Message;
                    }
                    else
                    {
                        ok = Reg.DeleteKeyEx(item.Hive, item.Path, out error);
                    }

                    Log.Op("cm.delete", $"{item.Hive}\\{item.Path}", "永久删除菜单项", ok, error);
                    return (ok, ok
                        ? "已删除注册表项（不是屏蔽），重启资源管理器后生效；需要时可在版本快照里恢复"
                        : "删除失败：" + error);
                }

                case "sendto":
                {
                    if (item.FilePath == null) return (false, "找不到文件路径");
                    var dir = System.IO.Path.Combine(Paths.SendToTrash, Paths.Stamp());
                    Paths.EnsureDir(dir);
                    var dest = System.IO.Path.Combine(dir, System.IO.Path.GetFileName(item.FilePath));
                    File.Move(item.FilePath, dest, true);
                    Log.Info("cm.sendto-delete", item.FilePath, "移入 sendto-trash", dest);
                    return (true, "已移入 data\\sendto-trash，未直接删除");
                }
            }

            return (false, "未知类型");
        }
        catch (Exception ex)
        {
            Log.Error("cm.delete", item.Id, "永久删除", ex);
            return (false, ex.Message);
        }
    }

    /// <summary>手动快照：Blocked 列表 + 所有菜单项键（含子键）。</summary>
    public static Snap? CaptureAll(string note)
    {
        var refs = new List<RegRef>();

        foreach (var v in Reg.ValueNames(Hive.HKCU, BlockedPath))
            refs.Add(new RegRef(Hive.HKCU, BlockedPath, v));

        foreach (var item in ScanAll())
        {
            if (item.Tab == "snapshots" || item.FilePath != null) continue;
            refs.AddRange(SnapshotEngine.RefsOf(item.Hive, item.Path));
        }

        return SnapshotEngine.Capture("手动", refs, note.Length > 0 ? note : "手动保存");
    }
}

public sealed class ContextMenuModule : ModuleBase
{
    private List<MenuItem> _items = new();

    /// <summary>当前标签：五个右键位置之一，或 sendto / new / snapshots。</summary>
    private string _tab = "文件";

    private string _filter = "all";
    private string _search = "";
    private ScrollViewer? _root;
    private StackPanel? _page;
    private StackPanel? _listHost;
    private string _summaryText = "";

    /// <summary>「应用包注册的菜单项」折叠组的展开状态。</summary>
    private bool _pkgExpanded;

    /// <summary>已改动、但资源管理器还没重启的项数（重启提示条靠它）。</summary>
    private int _pending;

    public override string Id => "menu";
    public override string Title => "右键菜单";
    public override string Desc => "关掉不想看到的菜单项，也能救回误删的";
    public override string Glyph => "\uE8FD";

    public override string Stat
    {
        get
        {
            if (_items.Count == 0) return "未扫描";
            return $"{_items.Count(i => i.Blocked)} 项已屏蔽 · {_items.Count(i => i.Invalid)} 项失效";
        }
    }

    public override string StatusText => _summaryText;

    public override IEnumerable<NavAction> NavActions => new[]
    {
        new NavAction("保存当前快照", () =>
        {
            var snap = ContextScanner.CaptureAll("手动保存");
            if (snap != null) Dialog.Info("已保存", $"快照 {snap.Id}，共 {snap.Size} 项。");
        }),
        new NavAction("恢复指定版本", () =>
        {
            _tab = "snapshots";
            Render();
            Status.Set("在版本列表里选一个版本点「恢复」");
        }),
        new NavAction("检查图标叠加", () =>
        {
            // 「图标恢复不了」多半不是菜单的问题：叠加图标是另一套注册，单独体检一次
            Dialog.TextPanel("图标叠加体检",
                "右键菜单与文件图标上的角标是两套注册。这里查叠加图标：被 Blocked 误挡、DLL 缺失、超出 15 个上限。",
                IconOverlays.Report());
        })
    };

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

    /// <summary>开发期截图用：直接落到某个标签。传 __banner 是假装有未生效改动，验提示条版式。</summary>
    internal void DevShowTab(string tab)
    {
        if (tab.Length == 0) return;
        if (tab == "__banner") { _pending = 3; _tab = "文件"; Render(); return; }
        // 验「切标签保留搜索」：先在「文件」里搜 git，再按真实按钮走一次切标签
        if (tab == "__find")
        {
            _tab = "文件";
            _search = "git";
            Render();
            ShowTab("文件夹");
            return;
        }
        if (tab == "__pkg") { _tab = "文件"; _filter = "pkg"; _pkgExpanded = true; Render(); return; }
        if (tab is "snapshots" or "sendto" or "new" || IsLocTab(tab)) _tab = tab;
        Render();
    }

    /// <summary>
    /// 切标签。v1.8：搜索词跨标签保留 —— 典型用法是把 TortoiseGit 这类项一次关干净，
    /// 在「文件」里搜 git，切到「文件夹」「文件夹背景」还是同一个词，不用每换一页重输。
    /// 筛选项不保留：各标签的「COM 扩展 / 命令 / 应用包 / 已屏蔽」是分别算的，
    /// 沿用旧筛选项会出现「按钮都不见了、列表却还空着」。
    /// </summary>
    private void ShowTab(string id)
    {
        if (_tab == id) return;
        if (_filter != "all") _filter = "all";
        _tab = id;
        Render();
    }

    /// <summary>每次进入回到初始展示：清搜索、回「菜单项」Tab、筛选复位（v0.3 反馈）。</summary>
    public override void ResetOnEnter()
    {
        _tab = "文件";
        _filter = "all";
        _search = "";
        _pkgExpanded = false;
        _root?.ScrollToTop();
    }

    private void Scan()
    {
        try { _items = ContextScanner.ScanAll(); }
        catch (Exception ex)
        {
            Log.Error("cm.scan", "context-menu", "扫描失败", ex);
            _items = new List<MenuItem>();
            Dialog.Info("扫描失败", ex.Message);
        }

        ProbeMenuTitles();
    }

    /// <summary>
    /// 给「注册表里没有文字」的项补真实标题（v0.4 反馈第 2 条）。
    ///
    /// 这些项（如小米互传）只在 shell 里注册了一个 ExplorerCommandHandler，菜单文字由
    /// COM 处理程序运行时给出，注册表里一个字都没有。做法：起一个自己的子进程去
    /// CoCreateInstance 问 GetTitle，拿回 "使用小米互传发送" 这种真文字，缓存复用。
    ///
    /// 用子进程而不是在 UI 进程里直接问，是为了把第三方扩展的崩溃与卡死隔离开：
    /// 崩了只是少补几个名字，卡死有超时。整个过程异步，界面不等待。
    /// </summary>
    private void ProbeMenuTitles()
    {
        var needed = _items
            .Where(i => i.NeedsTitleProbe && !string.IsNullOrEmpty(i.Guid))
            .Select(i => i.Guid!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var missing = MenuNameResolver.NotCached(needed);
        if (missing.Count == 0) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        Task.Run(() => MenuNameResolver.Probe(missing)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || t.Result.IsEmpty) return;
            var found = t.Result;
            MenuNameResolver.Remember(found);

            dispatcher.BeginInvoke(new Action(() =>
            {
                var patched = 0;
                foreach (var item in _items)
                {
                    if (item.Guid == null || !found.TryGetValue(item.Guid, out var title)) continue;
                    item.Name = title;
                    item.NameFromKey = false;
                    item.NameSource = "处理程序自报标题";
                    // 描述列里那句「文字来源：注册表键名」也要跟着撤掉，否则名字已经对了、
                    // 说明还写着「这是键名」，自相矛盾
                    item.Sub = item.Sub.Replace("　·　文字来源：注册表键名", "");
                    patched++;
                }
                if (patched > 0)
                {
                    _items = ContextScanner.SortForDisplay(_items);
                    RenderList();
                    Log.Info("cm.titles", "context-menu", "补齐菜单项标题", $"patched={patched} probed={missing.Count}");
                }
            }));
        });
    }

    /// <summary>右键位置标签。五个位置各占一个标签，不再挤在一条长列表里。</summary>
    internal static readonly string[] LocTabs = { "文件", "所有文件与文件夹", "文件夹", "文件夹背景", "驱动器" };

    private static bool IsLocTab(string t) => Array.IndexOf(LocTabs, t) >= 0;

    private void Render()
    {
        if (_page == null) return;

        _page.Children.Clear();
        _summaryText = $"{_items.Count(i => i.Blocked)} 项已屏蔽 · {_items.Count(i => i.Invalid)} 项失效";

        var headRight = Ui.H(8);
        headRight.Children.Add(Ui.Text(_summaryText, 12.5, "Text2"));
        // 重启按钮常驻：改多少项都由用户自己按一次，不再每改一次自动重启
        var restartBtn = Ui.Btn("重启资源管理器", RestartNow, _pending > 0 ? "BtnPrimary" : "Btn");
        restartBtn.ToolTip = _pending > 0
            ? $"有 {_pending} 项改动还没生效，点这里一次性落地"
            : "菜单项只在资源管理器启动时读一次；改完点这里生效";
        headRight.Children.Add(restartBtn);
        headRight.Children.Add(Ui.Btn("重新扫描", () => { Scan(); Render(); }, "Btn"));
        _page.Children.Add(Ui.PageHead("右键菜单",
            "开关控制「这一项是否出现在右键菜单」：关闭 = 屏蔽（写 Blocked / 写 LegacyDisable / 移出目录 / 键改名），不删内容。"
            + "改完不会自动重启资源管理器 —— 连着改几项，最后点右上角「重启资源管理器」一次性生效。",
            headRight));

        _page.Children.Add(BuildTabs());

        if (_tab == "snapshots")
        {
            _listHost = null;
            _page.Children.Add(BuildSnapshots());
            Status.Set($"共 {SnapshotEngine.List().Count} 个版本 · 最多保留 {AppConfig.I.ContextMenu.MaxVersions} 个");
            return;
        }

        if (_pending > 0) _page.Children.Add(BuildPendingBanner());

        _page.Children.Add(BuildTools());

        _listHost = Ui.V(0);
        _page.Children.Add(_listHost);
        RenderList();
    }

    /// <summary>
    /// 「改了但还没生效」的提示条。
    ///
    /// 这是「夸克关不掉、TortoiseGit 救不回」最常见的真正原因：注册表已经改了，
    /// 但资源管理器不重启就一直用内存里的旧列表。以前只在状态栏写一句「重启后生效」，
    /// 状态栏两秒后就被别的消息顶掉，等于没说。
    /// </summary>
    private FrameworkElement BuildPendingBanner()
    {
        // 用 Grid 而不是横向 StackPanel：横向 StackPanel 给子元素的可用宽度是无限的，
        // 带 Wrap 的说明文字永远不会换行，只会被卡片裁掉（提示条第一版就是这样糊成两行）。
        var bar = new Grid { MinHeight = 44 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = Ui.Glyph("\uE7BA", 15, "Amber");
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Margin = new Thickness(0, 0, 10, 0);
        bar.Children.Add(icon);

        var text = Ui.V(4);
        text.Children.Add(Ui.Text($"已改动 {_pending} 项，尚未生效", 12.5, "Amber", FontWeights.SemiBold));
        text.Children.Add(Ui.Text(
            "资源管理器启动时就把菜单项读进内存了，不重启看不到变化。可继续改别的项，改完点右边的按钮一次重启。",
            11, "Text3", null, true));
        Grid.SetColumn(text, 1);
        bar.Children.Add(text);

        var restart = Ui.Btn("重启资源管理器", RestartNow, "BtnPrimary");
        restart.VerticalAlignment = VerticalAlignment.Center;
        restart.Margin = new Thickness(14, 0, 0, 0);
        Grid.SetColumn(restart, 2);
        bar.Children.Add(restart);

        var card = Ui.Card(bar, new Thickness(14, 10, 14, 10), "Surface2", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    private void RenderList()
    {
        if (_listHost == null) return;
        _listHost.Children.Clear();

        var filtered = _items.Where(i => InTab(i) && Matches(i)).ToList();

        if (filtered.Count == 0)
        {
            _listHost.Children.Add(Ui.Empty(IsLocTab(_tab)
                ? "这个位置没有匹配项"
                : "当前筛选下没有匹配项"));
            Status.Set($"{_summaryText}（当前标签 0 项）");
            return;
        }

        // 位置标签下每页只有一组，就不再加组标题了；用一行统计交代构成。
        if (IsLocTab(_tab)) _listHost.Children.Add(BuildTabSummary(filtered));

        _listHost.Children.Add(BuildColumnHeader());

        // 注册表项与应用包分开放：前者能关，后者只能卸载包。
        // 混在一起排会让人以为「21 项都关得掉」，点下去才发现开关是灰的。
        var reg = filtered.Where(i => !i.IsPackage).ToList();
        var pkg = filtered.Where(i => i.IsPackage).ToList();

        if (reg.Count > 0)
        {
            var rows = Ui.V(0);
            foreach (var item in reg) rows.Children.Add(BuildRow(item));
            _listHost.Children.Add(Ui.Card(rows, new Thickness(0), "Surface", 8, "Line"));
        }

        if (pkg.Count > 0) _listHost.Children.Add(BuildPackageGroup(pkg));

        Status.Set($"{_summaryText}（当前标签 {filtered.Count} 项）");
    }

    /// <summary>
    /// 应用包注册的项：默认收起。它们数量不小（本机 40 项，微软自家占一半），
    /// 但它们**没有单项开关**，全摊在列表里只会把真正能关的那些挤下去。
    ///
    /// v1.8：组里第一屏先给一段说明。上一版只在每行放一个「为什么」按钮，
    /// 用户看不懂「应用包」是什么东西，也不会去点那三个字。
    /// </summary>
    private FrameworkElement BuildPackageGroup(List<MenuItem> list)
    {
        var rows = Ui.V(0);
        rows.Children.Add(BuildPackageNote());
        foreach (var item in list) rows.Children.Add(BuildRow(item));

        var meta = $"{list.Count} 项　·　由 MSIX / 稀疏包声明，注册表里没有可摘的键";
        var expanded = _pkgExpanded || _filter == "pkg";

        var fold = Ui.Fold("由应用包注册的菜单项（工具内无法单独关闭）", meta, rows, expanded, v => _pkgExpanded = v);
        fold.Margin = new Thickness(0, 10, 0, 0);
        return fold;
    }

    /// <summary>应用包分组开头的一段白话说明。「应用包」这个词本身对用户没有意义。</summary>
    private FrameworkElement BuildPackageNote()
    {
        var v = Ui.V(4);
        v.Children.Add(Ui.Text("这类菜单项不是注册表里的一项，而是应用安装包（MSIX / 稀疏包）在清单里声明的。",
            11.5, "Text2", null, true));
        v.Children.Add(Ui.Text("清单不可改、注册表里也没有对应键，所以工具这边没有作用点，只能如实列出来，不提供开关。"
            + "想让它消失只有两条路：在应用自己的设置里关掉「资源管理器集成 / 右键菜单」，或者卸载那个包。",
            11.5, "Text3", null, true));
        v.Children.Add(Ui.Text("点每行的「详情」能看到是哪个包声明的、装在哪里、以及卸载命令（文字可选中复制）。",
            11.5, "Text3", null, true));

        var card = Ui.Card(v, new Thickness(14, 10, 14, 10), "Surface2", 6, "Line");
        card.Margin = new Thickness(0, 0, 0, 8);
        return card;
    }

    /// <summary>标签内的构成说明：COM 扩展 / 命令 / 应用包各几项，已屏蔽几项。</summary>
    private FrameworkElement BuildTabSummary(List<MenuItem> list)
    {
        var shown = list.Count(i => !i.Blocked);
        var pkg = list.Count(i => i.IsPackage);
        var com = list.Count(i => !i.IsVerb && !i.IsPackage);
        var verb = list.Count(i => i.IsVerb);

        var parts = new List<string> { $"共 {list.Count} 项", $"显示 {shown}" };
        if (list.Count - shown > 0) parts.Add($"已屏蔽 {list.Count - shown}");
        if (com > 0) parts.Add($"COM 扩展 {com}");
        if (verb > 0) parts.Add($"命令 {verb}");
        if (pkg > 0) parts.Add($"应用包 {pkg}");

        var t = Ui.Text(string.Join("　·　", parts), 11.5, "Text3");
        t.Margin = new Thickness(16, 0, 16, 6);
        return t;
    }

    /// <summary>列标题：明确「名称 = 右键菜单里看到的文字」，以及右侧开关的含义。</summary>
    private FrameworkElement BuildColumnHeader()
    {
        var g = new Grid { Margin = new Thickness(16, 0, 16, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

        g.Children.Add(Ui.Text("菜单文字（与右键菜单一致）　·　说明", 11.5, "Text3"));

        var type = Ui.Text("类型", 11.5, "Text3");
        Grid.SetColumn(type, 1);
        g.Children.Add(type);

        var op = Ui.Text("操作", 11.5, "Text3");
        op.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(op, 2);
        g.Children.Add(op);

        var sw = Ui.Text("显示", 11.5, "Text3");
        sw.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(sw, 3);
        g.Children.Add(sw);

        return g;
    }

    /// <summary>
    /// 标签栏：五个右键位置各占一格，后面接「发送到 / 新建 / 版本快照」。
    /// 竖着一长条列表最难受的是「想找文件夹上的项，得滚过几十条文件项」，所以按位置拆开。
    /// </summary>
    private FrameworkElement BuildTabs()
    {
        var tabs = Ui.H(4);
        var strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        void Add(string id, string label, int count, bool primary)
        {
            var btn = Ui.Btn(count > 0 ? $"{label} {count}" : label, () => ShowTab(id),
                primary ? "BtnPrimary" : "Btn");
            btn.Margin = new Thickness(0, 0, 4, 0);
            strip.Children.Add(btn);
        }

        foreach (var loc in LocTabs)
        {
            var n = _items.Count(i => i.Tab == "shellex" && i.Group == loc);
            Add(loc, loc, n, _tab == loc);
        }

        var sep = new Border
        {
            Width = 1,
            Margin = new Thickness(6, 2, 10, 2),
            Background = Theme.Get("Line")
        };
        strip.Children.Add(sep);

        Add("sendto", "发送到", _items.Count(i => i.Tab == "sendto"), _tab == "sendto");
        Add("new", "新建", _items.Count(i => i.Tab == "new"), _tab == "new");
        Add("snapshots", "版本快照", SnapshotEngine.List().Count, _tab == "snapshots");

        tabs.Children.Add(strip);
        tabs.Margin = new Thickness(0, 0, 0, 8);
        return tabs;
    }

    private FrameworkElement BuildTools()
    {
        var tools = Ui.H(10);
        // 只重建列表，输入框始终保持焦点；initial 回填 _search，避免「框空着但列表仍被过滤」
        tools.Children.Add(Ui.Search("搜索名称、命令或路径", 250, t => { _search = t; RenderList(); }, _search));

        var filters = Ui.H(4);
        var scope = _items.Where(InTab).ToList();
        var total = scope.Count;
        var blocked = scope.Count(i => i.Blocked);
        var invalid = scope.Count(i => i.Invalid);
        var com = scope.Count(i => !i.IsVerb && !i.IsPackage);
        var verb = scope.Count(i => i.IsVerb);
        var pkg = scope.Count(i => i.IsPackage);

        void AddFilter(string id, string label, int count)
        {
            var b = Ui.Btn($"{label} {count}", () => { _filter = id; Render(); }, _filter == id ? "BtnPrimary" : "Btn");
            filters.Children.Add(b);
        }
        AddFilter("all", "全部", total);
        if (com > 0) AddFilter("com", "COM 扩展", com);
        if (verb > 0) AddFilter("verb", "命令", verb);
        if (pkg > 0) AddFilter("pkg", "应用包", pkg);
        AddFilter("blocked", "已屏蔽", blocked);
        AddFilter("invalid", "失效", invalid);
        tools.Children.Add(filters);

        tools.Margin = new Thickness(0, 0, 0, 8);
        return tools;
    }

    /// <summary>当前标签是否包含这一项。</summary>
    private bool InTab(MenuItem i)
        => IsLocTab(_tab)
            ? i.Tab == "shellex" && i.Group == _tab
            : i.Tab == _tab;

    private bool Matches(MenuItem i)
    {
        if (_filter == "blocked" && !i.Blocked) return false;
        if (_filter == "invalid" && !i.Invalid) return false;
        if (_filter == "com" && (i.IsVerb || i.IsPackage)) return false;
        if (_filter == "verb" && !i.IsVerb) return false;
        if (_filter == "pkg" && !i.IsPackage) return false;
        if (_search.Length == 0) return true;
        return i.Name.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || i.Sub.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || i.Group.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || i.Kind.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private FrameworkElement BuildRow(MenuItem item)
    {
        var g = new Grid { Margin = new Thickness(16, 8, 16, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

        var text = Ui.V(2);
        var nameRow = Ui.H(8);
        var name = Ui.Text(item.Name, 12.5, item.Blocked ? "Text3" : "Text");
        if (item.Blocked) name.TextDecorations = TextDecorations.Strikethrough;
        nameRow.Children.Add(name);
        if (item.Invalid) nameRow.Children.Add(Ui.Tag("失效", "Red", "RedDim"));
        // 名字退化成注册表键名时明确标出来：不是我们偷懒，是注册表里就没有菜单文字，
        // 用户搜「小米互传」搜不到时至少知道该按什么键名找（v0.4 反馈第 2 条）。
        if (item.NameFromKey) nameRow.Children.Add(Ui.Tag("注册表键名", "Text3", "Surface2"));
        if (item.IsPackage) nameRow.Children.Add(Ui.Tag("应用包", "Amber", "Surface2"));
        nameRow.Children.Add(Ui.Tag(item.Group, "Text3", "Surface2"));
        text.Children.Add(nameRow);

        text.Children.Add(Ui.Text(item.Invalid ? item.InvalidReason : item.Sub, 11, item.Invalid ? "Red" : "Text3", null, true));
        g.Children.Add(text);

        var kind = Ui.Text(item.Kind, 11, item.Kind.StartsWith("COM") ? "Text2" : "Text3");
        kind.TextTrimming = TextTrimming.CharacterEllipsis;
        kind.ToolTip = item.Kind;
        Grid.SetColumn(kind, 1);
        kind.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(kind);

        var actions = Ui.H(6);
        if (item.IsPackage)
        {
            // 应用包项没有可改的键：给「详情」把机制和包名讲清楚，
            // 不再给开关 —— 摆一个点不动的开关比不摆更让人困惑（v1.8 用户反馈）。
            actions.Children.Add(Ui.Btn("详情", () => ShowPackageInfo(item), "BtnMini"));
        }
        else
        {
            // 已屏蔽的项直接给「还原」按钮：开关在右侧、被划掉的文字又容易被忽略，
            // 「救回来」这个动作必须一眼看得见（TortoiseGit 那次就是找不到入口）。
            if (item.Blocked && item.CanBlock)
                actions.Children.Add(Ui.Btn("还原", () => Toggle(item, false), "BtnMini"));

            if (item.Tab == "shellex"
                || (item.Tab == "sendto" && item.CanDelete && !item.Blocked)
                || item.Tab == "new")
            {
                actions.Children.Add(Ui.Btn("删除", () => DeleteItem(item), "BtnMini"));
            }
        }
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(actions, 2);
        actions.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(actions);

        // 开关语义 = 「这一项是否出现在右键菜单里」。开启是常态，全部关闭反而像出故障；
        // 关闭即屏蔽。放在最右侧，与列标题「显示」对齐。
        // 应用包项没有作用点，这里放一个不可动摇的「—」，让列不错位，也不假装能点。
        if (item.IsPackage)
        {
            var dash = Ui.Text("—", 12, "Text3");
            dash.HorizontalAlignment = HorizontalAlignment.Center;
            dash.ToolTip = "由应用包清单声明，注册表里没有可关的键 —— 点「详情」看说明";
            Grid.SetColumn(dash, 3);
            dash.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(dash);
        }
        else
        {
            var sw = Ui.Switch(!item.Blocked, v => Toggle(item, !v), item.CanBlock);
            sw.ToolTip = "开启 = 出现在右键菜单；关闭 = 屏蔽（不删除）";
            sw.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(sw, 3);
            sw.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(sw);
        }

        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        };
        if (item.Blocked) row.Opacity = 0.75;
        return row.HoverRow();
    }

    /// <summary>
    /// 应用包项的详情。这里不提供「一键卸载扩展包」：那是 Remove-AppxPackage，
    /// 一旦失败该应用的右键集成就没了，恢复要重装。把命令给出来，让用户自己决定。
    /// 弹窗内文字全部可选中复制（包全名、路径、命令都是要拿去别处用的）。
    /// </summary>
    private void ShowPackageInfo(MenuItem item)
    {
        var (summary, body) = PackageDetailText(item);
        Dialog.Info("应用包注册的菜单项 · 详情", summary, body, selectable: true, width: 560);
    }

    /// <summary>应用包项的详情文字（弹窗与开发期截图共用同一份，避免截图和真弹窗对不上）。</summary>
    internal static (string summary, string body) PackageDetailText(MenuItem item)
    {
        var summary =
            $"菜单项：{item.Name}\n"
            + $"声明它的包：{item.PackageFullName}\n"
            + $"安装位置：{(item.InstallLocation.Length > 0 ? item.InstallLocation : "(未知)")}\n"
            + $"服务器：{(item.ServerPath.Length > 0 ? item.ServerPath : "(清单未声明)")}"
            + (item.PackageCount > 1 ? $"\n共有 {item.PackageCount} 个包重复声明了这一项。" : "");

        var body =
            "这类菜单项由安装包（MSIX / 稀疏包）在打包时就写进了应用清单（AppxManifest.xml），"
            + "Windows 11 从清单里读出来渲染进右键菜单。它不在注册表里，没有可以屏蔽的 GUID，"
            + "也没有可以改名的键 —— 这就是工具里没有开关的原因，不是漏做。\n\n"
            + "要让它消失只有两条路：\n"
            + "① 打开这个应用自己的设置，找「资源管理器集成」「右键菜单」「扩展到资源管理器」这类开关关掉；\n"
            + "② 卸载这个扩展包：\n"
            + $"     Remove-AppxPackage {item.PackageFullName}\n"
            + "   桌面程序本身不受影响，但该应用的所有右键项会一起消失；恢复需要重装或重新注册包。";

        return (summary, body);
    }

    /// <summary>立即重启资源管理器，把改动落地。</summary>
    private void RestartNow()
    {
        _pending = 0;
        Sys.RestartExplorer();
        Status.Set("已重启资源管理器，改动现在生效");
        Render();
    }

    /// <summary>
    /// 记一次「已改但未生效」。v1.8 起**不再自动重启**：
    /// 以前每改一项就排一次 1.4 秒后的重启，用户连改十条就是一次重启，
    /// 但改到一半窗口被关掉、正在拖文件被中断都属于打脸 —— 把重启交给用户按按钮。
    /// </summary>
    private void MarkPending()
    {
        _pending++;
        Render();
    }

    private void Toggle(MenuItem item, bool blocked)
    {
        try
        {
            var (ok, message) = ContextScanner.SetBlocked(item, blocked);
            if (!ok) Dialog.Info("未生效", message);
            else Status.Set(message);

            Scan();
            // 成功才安排重启；失败直接重画，别让提示条出来背锅
            if (ok) MarkPending(); else Render();
            Nav.Window?.RefreshChrome();
        }
        catch (Exception ex)
        {
            Log.Error("cm.toggle", item.Id, "切换屏蔽", ex);
            Dialog.Info("操作失败", ex.Message);
            Render();
        }
    }

    private void DeleteItem(MenuItem item)
    {
        var hint = item.Tab == "sendto"
            ? "会先移入 data\\sendto-trash，不直接抹除。"
            : item.IsSystem
                ? "这是 Windows 自带的菜单项，删掉可能影响系统右键菜单；删除前会存整键快照，可在版本快照里恢复。"
                : "这是删除不是屏蔽，删掉后只能靠快照恢复。";

        if (!Dialog.Confirm("永久删除", $"{item.Name}（{item.Group}）", "删除", true, hint)) return;

        var (ok, message) = ContextScanner.Delete(item);
        if (!ok) Dialog.Info("删除失败", message);
        else Status.Set(message);

        Scan();
        if (ok) MarkPending(); else Render();
        Nav.Window?.RefreshChrome();
    }

    private FrameworkElement BuildSnapshots()
    {
        var list = SnapshotEngine.List();
        if (list.Count == 0)
        {
            return Ui.Empty("还没有快照。改动前会自动生成，也可以点导航栏的「保存当前快照」。");
        }

        var rows = Ui.V(0);
        foreach (var snap in list)
        {
            var g = new Grid { Margin = new Thickness(16, 9, 16, 9) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = Ui.V(2);
            var title = Ui.H(8);
            title.Children.Add(Ui.Text(snap.Time, 12.5, "Text"));
            title.Children.Add(Ui.Tag(snap.Kind, "Text3", "Surface2"));
            text.Children.Add(title);
            text.Children.Add(Ui.Text($"{snap.Size} 项 · {snap.Note}", 11, "Text3"));
            g.Children.Add(text);

            var btns = Ui.H(6);

            var restore = Ui.Btn("恢复", () =>
            {
                if (!Dialog.Confirm("恢复快照", $"恢复到 {snap.Time} 的状态？恢复前会自动把当前状态再存一版。", "恢复"))
                    return;
                var (ok, message) = SnapshotEngine.Restore(snap.Id);
                Dialog.Info(ok ? "已恢复" : "部分失败", message);
                Scan();
                Render();
                Nav.Window?.RefreshChrome();
            }, "BtnMini");
            btns.Children.Add(restore);

            var del = Ui.Btn("删除", () =>
            {
                if (!Dialog.Confirm("删除这个版本", $"{snap.Time}（{snap.Kind}，{snap.Size} 项）", "删除", true,
                        $"不会真删文件：移到 {Paths.Relative(Paths.SnapshotsTrash)}\\，需要时可以直接拷回。"))
                    return;
                var (ok, message) = SnapshotEngine.Delete(snap.Id);
                if (!ok) Dialog.Info("删除失败", message); else Status.Set(message);
                Scan();
                Render();
                Nav.Window?.RefreshChrome();
            }, "BtnMini");
            btns.Children.Add(del);

            Grid.SetColumn(btns, 1);
            btns.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(btns);

            rows.Children.Add(new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = Theme.Get("RowLine"),
                Child = g
            }.HoverRow());
        }

        return Ui.Card(rows, new Thickness(0), "Surface", 8, "Line");
    }

    protected override FrameworkElement CreateSettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("右键菜单 设置", "快照与显示方式。"));

        var box = Ui.V(0);
        box.Children.Add(ToggleRow("改动前自动快照", "任何屏蔽 / 删除前都先存一版，可在版本 Tab 恢复。",
            () => AppConfig.I.ContextMenu.AutoSnapshot,
            v => { AppConfig.I.ContextMenu.AutoSnapshot = v; AppConfig.I.Save(); }));

        // v1.8：自动重启已取消（改一项重启一次会把正在用的文件夹窗口关掉），
        // 这里只留一句说明，不再给一个指向废弃行为的开关。
        var noAuto = Ui.V(3);
        noAuto.Children.Add(Ui.Text("改动后不自动重启资源管理器", 13, "Text"));
        noAuto.Children.Add(Ui.Text("改完点页面右上角「重启资源管理器」一次性生效。菜单项只在资源管理器启动时读一次，"
            + "所以连续改多项可以攒着一起重启；需要立刻看到效果时也可以点下面的按钮。", 11.5, "Text3", null, true));
        noAuto.Margin = new Thickness(16, 12, 16, 12);
        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = noAuto
        });

        var limitRow = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        limitRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        limitRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var limitText = Ui.V(2);
        limitText.Children.Add(Ui.Text("快照上限", 13, "Text"));
        limitText.Children.Add(Ui.Text("超出后淘汰最旧的版本，范围 10~500。", 11.5, "Text3"));
        limitRow.Children.Add(limitText);

        var limitInput = Ui.Input(AppConfig.I.ContextMenu.MaxVersions.ToString());
        limitInput.Width = 80;
        limitInput.LostFocus += (_, _) =>
        {
            if (int.TryParse(limitInput.Text, out var v))
            {
                AppConfig.I.ContextMenu.MaxVersions = Math.Clamp(v, 10, 500);
                AppConfig.I.Save();
                Status.Set($"快照上限已设为 {AppConfig.I.ContextMenu.MaxVersions}");
            }
        };
        Grid.SetColumn(limitInput, 1);
        limitInput.VerticalAlignment = VerticalAlignment.Center;
        limitRow.Children.Add(limitInput);

        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = limitRow
        });

        var restart = Ui.Btn("重启资源管理器", () => { Sys.RestartExplorer(); Status.Set("已重启资源管理器"); });
        restart.Margin = new Thickness(16, 12, 16, 12);
        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = restart
        });

        page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));

        page.Children.Add(Ui.Text("扫描范围：shellex\\ContextMenuHandlers（COM 扩展）+ shell\\<动词>（命令）+ ShellNew（新建），都在当前用户与系统两套注册表里查；"
            + "另外读一遍应用包清单（PackagedCom），把 Windows 11 新版菜单里由 MSIX / 稀疏包声明的项也列出来 —— 那些在注册表里没有对应键。",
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
