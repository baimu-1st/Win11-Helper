using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

public sealed class OptWrite
{
    public Hive Hive { get; init; } = Hive.HKCU;
    public string Path { get; init; } = "";
    public string? Name { get; init; }
    public object Value { get; init; } = 0;
    public RegistryValueKind Kind { get; init; } = RegistryValueKind.DWord;

    public RegRef Ref => new(Hive, Path, Name);
}

public sealed class OptTier
{
    public string Label { get; init; } = "";
    public List<OptWrite> Writes { get; init; } = new();
    public List<RegRef> Deletes { get; init; } = new();
    public bool Risky { get; set; }
    public string RiskHint { get; set; } = "";
}

public sealed class OptItem
{
    public string Id { get; init; } = "";
    public string Group { get; init; } = "";
    public string Title { get; init; } = "";
    public string Desc { get; init; } = "";
    public string Effect { get; init; } = "";
    public List<OptTier> Tiers { get; init; } = new();
    public bool Elevated { get; init; }
    public bool Enabled { get; init; } = true;
    public string DisabledHint { get; init; } = "";
    public Func<int>? DetectOverride { get; init; }
    /// <summary>
    /// 旧「偏好档」（v0.1~v0.2 的「按我的偏好设好」用）。v0.3 起一键预设入口已移除，
    /// 只作为每项的参考标注保留，不参与任何写入；删掉它要改 22 处初始化，收益不大。
    /// </summary>
    public int Fav { get; init; }

    public IEnumerable<RegRef> AllRefs
        => Tiers.SelectMany(t => t.Writes.Select(w => w.Ref).Concat(t.Deletes)).Distinct();

    /// <summary>读实际值判断当前停在哪个档；-1 表示不匹配任何档（手工改过）。</summary>
    public int Detect()
    {
        if (DetectOverride != null)
        {
            try { return DetectOverride(); } catch { return -1; }
        }

        for (int i = 0; i < Tiers.Count; i++)
            if (Matches(Tiers[i])) return i;

        return -1;
    }

    public bool Matches(OptTier tier)
    {
        foreach (var d in tier.Deletes)
            if (Reg.Exists(d.Hive, d.Path)) return false;

        foreach (var w in tier.Writes)
        {
            var cur = Reg.Read(w.Hive, w.Path, w.Name);
            if (!cur.Existed) return false;
            if (w.Kind == RegistryValueKind.DWord)
            {
                try { if (Convert.ToInt32(cur.Value) != Convert.ToInt32(w.Value)) return false; }
                catch { return false; }
            }
            else
            {
                if (!string.Equals(cur.Value?.ToString() ?? "", w.Value?.ToString() ?? "", StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }
}

/// <summary>
/// 21 个档位项（需求 8.3）。**每个数组的第 0 个元素恒为 Windows 出厂默认值，顺序不得调换**。
/// 档位名用真实取值，不写「已优化 / 未优化」。
///
/// 与需求表的一处偏差：右键菜单风格一项，需求表写的是「空值 / 删键」，但 Windows 11 默认
/// （Win11 风格精简菜单）对应的是该 CLSID 键不存在；只有创建空值键才会切到 Win10 风格完整菜单。
/// 这里按实际系统行为实现（第 0 档 = 删键 = Win11 风格），已在已知问题里记录。
///
/// v0.4.5：2026-11 安全更新（KB5132061）后系统改看新 CLSID {51668040-…}，只写旧的 {86ca1aa0-…}
/// 不再生效 —— 会出现「切到 Win10 风格没反应、再切回 Win11 也切不回来」的双向失效。
/// 现在两处 CLSID 一起写（Win10）一起删（Win11），并按「系统是否已接管新 CLSID」判断当前档位。
/// </summary>
public static class OptimizeCatalog
{
    private const string Adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    /// <summary>旧版右键菜单处理器 CLSID（Win11 24H2 及更早有效）。</summary>
    public const string CtxClsidOld = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";

    /// <summary>2026-11 安全更新起接管的新处理器 CLSID，只有两处都覆盖才会退回 Win10 经典菜单。</summary>
    public const string CtxClsidNew = @"Software\Classes\CLSID\{51668040-5e31-4023-bbe3-149163bd80f1}";
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";

    /// <summary>商店应用（MSIX）的安装根目录。Windows 设置里「新的应用将保存到」写的就是这个值。</summary>
    public const string AppxKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx";
    public const string AppxRootDefault = @"C:\Program Files\WindowsApps";
    public const string AppxRootAlt = @"D:\WindowsApps";
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public const string GroupExplorer = "explorer";
    public const string GroupShell = "shell";
    public const string GroupSystem = "system";

    public static readonly (string id, string name, string hint)[] Groups =
    {
        (GroupExplorer, "资源管理器与桌面", "6 项"),
        (GroupShell, "开始菜单与任务栏", "7 项"),
        (GroupSystem, "系统、更新与安全", "10 项")
    };

    public static readonly List<OptItem> Items = Build();

    public static OptItem? Get(string id) => Items.FirstOrDefault(i => i.Id == id);

    /// <summary>
    /// 右键菜单当前是否停在 Win10 经典风格。
    ///
    /// 判据必须区分系统版本：
    ///   ① 2026-11 安全更新后，系统改看 {51668040-…}，新键在 = 经典菜单，旧键写不写都不算数；
    ///   ② 之前的系统只看 {86ca1aa0-…}，那就按旧键判断。
    /// 「系统已接管新 CLSID」用 HKLM 里是否存在该注册来判定 —— 旧系统根本不注册它。
    /// 这就是用户反馈的「切到 Win11 却切不回来」的根因：旧实现只删旧键，新键还在，界面却报了 Win11。
    /// </summary>
    public static bool CtxClassicMenu()
    {
        var newInUse = Reg.Exists(Hive.HKLM, CtxClsidNew);
        var newOverridden = Reg.Exists(Hive.HKCU, CtxClsidNew + @"\InprocServer32");
        if (newInUse) return newOverridden;

        return Reg.Exists(Hive.HKCU, CtxClsidOld + @"\InprocServer32");
    }

    private static OptWrite D(string path, string? name, int value)
        => new() { Hive = Hive.HKCU, Path = path, Name = name, Value = value, Kind = RegistryValueKind.DWord };

    private static OptWrite D(Hive hive, string path, string? name, int value)
        => new() { Hive = hive, Path = path, Name = name, Value = value, Kind = RegistryValueKind.DWord };

    private static OptWrite S(string path, string? name, string value)
        => new() { Hive = Hive.HKCU, Path = path, Name = name, Value = value, Kind = RegistryValueKind.String };

    private static OptWrite S(Hive hive, string path, string? name, string value)
        => new() { Hive = hive, Path = path, Name = name, Value = value, Kind = RegistryValueKind.String };

    private static OptTier T(string label, params OptWrite[] writes)
        => new() { Label = label, Writes = writes.ToList() };

    /// <summary>删除整个注册表键的档位；右键菜单风格要一次删掉两处 CLSID，所以按数组收。</summary>
    private static OptTier TDel(string label, params RegRef[] refs)
        => new() { Label = label, Deletes = refs.ToList() };

    private static OptTier Risky(OptTier tier, string hint)
    {
        tier.Risky = true;
        tier.RiskHint = hint;
        return tier;
    }

    /// <summary>
    /// 扩展点 ②：新增优化项就往对应分组段落末尾 list.Add(...)，页面顺序 = 这里的顺序。
    /// 铁律：Tiers[0] 必须是 Windows 出厂默认值，新档位只能往右追加，不许插到前面或调换顺序
    /// （配置里存的 optimize.levels 是档位序号，插序会让老配置指向错档）。
    /// 新的提权项记得 Elevated = true，并确认 Elevation.Execute 支持所需的 kind。
    /// </summary>
    private static List<OptItem> Build()
    {
        var list = new List<OptItem>();

        // ---------- 资源管理器与桌面 ----------
        list.Add(new OptItem
        {
            Id = "ctxClassic",
            Group = GroupExplorer,
            Title = "右键菜单风格",
            // 档位名统一说「Win11 风格 / Win10 风格」：原先把两档写成「紧凑菜单 / 完整菜单」，
            // 用户看不出哪个是自己想要的 Win10 风格（v0.4 反馈第 6 条）。
            // 实现对应关系：Win11 风格 = 两个 CLSID 键都不存在；Win10 风格 = 两处 InprocServer32 都写空值。
            Desc = "Windows 11 风格是精简版（系统默认取值），Windows 10 风格是带「复制 / 粘贴 / 发送到」的完整菜单。",
            Effect = "重启资源管理器",
            Fav = 1,
            // 2026-11 安全更新后系统改看新 CLSID，判档不能只看旧键，否则会出现
            // 「界面显示已是 Win11 风格、实际还是经典菜单」—— 也就是用户反馈的「切不回来」。
            DetectOverride = () => CtxClassicMenu() ? 1 : 0,
            Tiers =
            {
                // 两处都要删：只删旧键在新系统上没有任何效果（这正是 v0.4.4 及更早版本的缺陷）
                TDel("Windows 11 风格",
                    new RegRef(Hive.HKCU, CtxClsidOld),
                    new RegRef(Hive.HKCU, CtxClsidNew)),
                T("Windows 10 风格",
                    S(CtxClsidOld + @"\InprocServer32", null, ""),
                    S(CtxClsidNew + @"\InprocServer32", null, ""))
            }
        });

        list.Add(new OptItem
        {
            Id = "desktopThisPC",
            Group = GroupExplorer,
            Title = "桌面显示「此电脑」",
            Desc = "桌面图标里的「此电脑」。",
            Effect = "刷新桌面",
            Fav = 1,
            Tiers =
            {
                T("不显示", D($@"{Explorer}\HideDesktopIcons\NewStartPanel", "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", 1)),
                T("显示", D($@"{Explorer}\HideDesktopIcons\NewStartPanel", "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", 0))
            }
        });

        list.Add(new OptItem
        {
            Id = "launchThisPC",
            Group = GroupExplorer,
            Title = "资源管理器的打开位置",
            Desc = "打开「此电脑」时落在主文件夹还是直接列出磁盘。",
            Effect = "立即",
            Fav = 1,
            Tiers = { T("主文件夹", D(Adv, "LaunchTo", 2)), T("此电脑", D(Adv, "LaunchTo", 1)) }
        });

        list.Add(new OptItem
        {
            Id = "showExt",
            Group = GroupExplorer,
            Title = "文件扩展名",
            Desc = "资源管理器是否显示已知文件类型的扩展名。",
            Effect = "立即",
            Fav = 1,
            Tiers = { T("隐藏", D(Adv, "HideFileExt", 1)), T("显示", D(Adv, "HideFileExt", 0)) }
        });

        list.Add(new OptItem
        {
            Id = "showHidden",
            Group = GroupExplorer,
            Title = "隐藏文件",
            Desc = "是否显示带隐藏属性的文件和文件夹。",
            Effect = "立即",
            Fav = 0,
            Tiers = { T("不显示", D(Adv, "Hidden", 2)), T("显示", D(Adv, "Hidden", 1)) }
        });

        list.Add(new OptItem
        {
            Id = "noRecent",
            Group = GroupExplorer,
            Title = "最近使用的文件",
            Desc = "是否记录并在「快速访问」里显示最近打开的文件。",
            Effect = "登录后",
            Fav = 1,
            Tiers = { T("记录并显示", D(Adv, "Start_TrackDocs", 1)), T("不记录", D(Adv, "Start_TrackDocs", 0)) }
        });

        // ---------- 开始菜单与任务栏 ----------
        list.Add(new OptItem
        {
            Id = "taskbarLeft",
            Group = GroupShell,
            Title = "任务栏对齐方式",
            Desc = "Windows 11 默认居中，可以改回左对齐。",
            Effect = "重启资源管理器",
            Fav = 1,
            Tiers = { T("居中", D(Adv, "TaskbarAl", 1)), T("左对齐", D(Adv, "TaskbarAl", 0)) }
        });

        // v0.3 移除「开始菜单搜索的联网结果」：实测 HKCU\Software\Policies\...\Explorer 与
        // HKCU\...\CurrentVersion\Search 两处写入都被系统/安全软件拒绝（新建子键即 Access Denied），
        // 两档都落不了地。留着只会让用户点完看到「未生效」，不如不提供 —— 需要时在系统设置里改。
        list.Add(new OptItem
        {
            Id = "searchMode",
            Group = GroupShell,
            Title = "任务栏搜索框",
            Desc = "完整搜索框、收成图标，或完全隐藏。",
            Effect = "重启资源管理器",
            Fav = 1,
            Tiers =
            {
                T("完整搜索框", D(@"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 2)),
                T("收成图标", D(@"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 1)),
                T("完全隐藏", D(@"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 0))
            }
        });

        list.Add(new OptItem
        {
            Id = "hideTaskView",
            Group = GroupShell,
            Title = "任务视图按钮",
            Desc = "任务栏上的任务视图（虚拟桌面）按钮。",
            Effect = "立即",
            Fav = 1,
            Tiers = { T("显示", D(Adv, "ShowTaskViewButton", 1)), T("隐藏", D(Adv, "ShowTaskViewButton", 0)) }
        });

        list.Add(new OptItem
        {
            Id = "hideWidgets",
            Group = GroupShell,
            Title = "小组件按钮",
            Desc = "任务栏左上角的小组件入口。",
            Effect = "立即",
            Fav = 1,
            Tiers = { T("显示", D(Adv, "TaskbarDa", 1)), T("隐藏", D(Adv, "TaskbarDa", 0)) }
        });

        list.Add(new OptItem
        {
            Id = "clockSeconds",
            Group = GroupShell,
            Title = "任务栏时钟精度",
            Desc = "时钟只显示时分，或精确到秒（22H2 起支持）。",
            Effect = "立即",
            Fav = 1,
            Tiers = { T("时分", D(Adv, "ShowSecondsInSystemClock", 0)), T("时分秒", D(Adv, "ShowSecondsInSystemClock", 1)) }
        });

        list.Add(new OptItem
        {
            Id = "resumeOff",
            Group = GroupShell,
            Title = "跨设备「继续」",
            Desc = "在「蓝牙和设备 › 移动设备」里继续手机上的活动。",
            Effect = "立即",
            Fav = 0,
            Enabled = false,
            DisabledHint = "24H2 起键名随版本变动，尚未验证；v0.1 只读展示，等确认后开放",
            Tiers = { T("开", D(Adv, "CrossDeviceResume", 1)), T("关", D(Adv, "CrossDeviceResume", 0)) }
        });

        // ---------- 系统、更新与安全 ----------
        list.Add(new OptItem
        {
            Id = "notifOff",
            Group = GroupSystem,
            Title = "系统通知",
            Desc = "是否弹出应用与系统的通知横幅。",
            Effect = "立即",
            Fav = 1,
            Tiers =
            {
                T("弹出通知", D(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 1)),
                T("全部关闭", D(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0))
            }
        });

        list.Add(new OptItem
        {
            Id = "longPaths",
            Group = GroupSystem,
            Title = "长路径支持",
            Desc = "解除 260 字符路径上限，部分开发工具需要。",
            Effect = "重启",
            Elevated = true,
            Fav = 1,
            Tiers =
            {
                T("关闭（260）", D(Hive.HKLM, @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 0)),
                T("开启（32767）", D(Hive.HKLM, @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 1))
            }
        });

        list.Add(new OptItem
        {
            Id = "fastStartup",
            Group = GroupSystem,
            Title = "快速启动",
            Desc = "休眠式启动，开机更快；双系统或需要彻底关机时关闭。",
            Effect = "关机后",
            Elevated = true,
            Fav = 0,
            Tiers =
            {
                T("开", D(Hive.HKLM, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 1)),
                T("关", D(Hive.HKLM, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0))
            }
        });

        list.Add(new OptItem
        {
            Id = "darkApps",
            Group = GroupSystem,
            Title = "系统与应用主题",
            Desc = "同时控制系统界面与应用（含资源管理器）的深浅色。",
            Effect = "立即",
            Fav = 1,
            Tiers =
            {
                T("浅色", D(Personalize, "AppsUseLightTheme", 1), D(Personalize, "SystemUsesLightTheme", 1)),
                T("深色", D(Personalize, "AppsUseLightTheme", 0), D(Personalize, "SystemUsesLightTheme", 0))
            }
        });

        list.Add(new OptItem
        {
            Id = "winUpdateOff",
            Group = GroupSystem,
            Title = "Windows 更新安装方式",
            Desc = "自动下载安装，或只在你手动检查时更新。",
            Effect = "立即",
            Elevated = true,
            Fav = 0,
            Tiers =
            {
                T("自动下载安装", D(Hive.HKLM, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 0)),
                Risky(T("只手动检查", D(Hive.HKLM, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 1)),
                    "会停用 Windows Update 与传递优化服务，安全补丁不再自动安装。确认要这样设置？")
            }
        });

        list.Add(new OptItem
        {
            Id = "appxRoot",
            Group = GroupSystem,
            Title = "商店应用的安装位置",
            Desc = "Microsoft Store 里的应用（MSIX）装到哪个盘。只影响之后新装的应用，已装的不会自动搬家。",
            Effect = "新装应用时生效",
            Elevated = true,
            Fav = 0,
            DetectOverride = () =>
            {
                var v = Reg.Read(Hive.HKLM, AppxKey, "PackageRoot");
                return AppxRootTier(v.Existed ? v.Value?.ToString() : null);
            },
            Tiers =
            {
                T("C 盘（默认）", S(Hive.HKLM, AppxKey, "PackageRoot", AppxRootDefault)),
                T("D 盘", S(Hive.HKLM, AppxKey, "PackageRoot", AppxRootAlt))
            }
        });

        list.Add(new OptItem
        {
            Id = "uacOff",
            Group = GroupSystem,
            Title = "用户账户控制提示",
            Desc = "UAC 的提示时机与桌面调暗行为，改完需重启。",
            Effect = "重启",
            Elevated = true,
            Fav = 0,
            Tiers =
            {
                T("仅应用更改时",
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1),
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 5),
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 1)),
                T("始终通知",
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1),
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 2),
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 1)),
                T("不调暗桌面",
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1),
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 5),
                    D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 0)),
                Risky(T("从不通知",
                        D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 0),
                        D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 0),
                        D(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 0)),
                    "彻底关闭 UAC 后，任何程序都能以管理员权限静默运行，恶意软件同样如此。确认关闭？")
            }
        });

        list.Add(BuildFirewall("fwDomain", "Windows 防火墙 · 域配置文件", "domainprofile", "DomainProfile", "加入域的网络。"));
        list.Add(BuildFirewall("fwPrivate", "Windows 防火墙 · 专用配置文件", "privateprofile", "StandardProfile", "家庭与工作网络。"));
        list.Add(BuildFirewall("fwPublic", "Windows 防火墙 · 公用配置文件", "publicprofile", "PublicProfile", "咖啡厅、机场等公用网络。"));

        return list;
    }

    private static OptItem BuildFirewall(string id, string title, string profile, string regProfile, string desc)
    {
        const string fwBase = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
        string regPath = $@"{fwBase}\{regProfile}";

        return new OptItem
        {
            Id = id,
            Group = GroupSystem,
            Title = title,
            Desc = desc + " 关掉后此网络类型不再过滤入站连接。",
            Effect = "立即",
            Elevated = true,
            Fav = 0,
            DetectOverride = () => Reg.ReadInt(Hive.HKLM, regPath, "EnableFirewall", 1) == 1 ? 0 : 1,
            Tiers =
            {
                new OptTier { Label = "开", Writes = new List<OptWrite>() },
                Risky(new OptTier { Label = "关", Writes = new List<OptWrite>() },
                    $"关闭「{title.Replace("Windows 防火墙 · ", "")}」会让该网络类型完全失去防火墙保护。确认关闭？")
            }
        };
    }

    /// <summary>
    /// 注册表值 → 档位序号（纯函数，自检直接钉）。空值 / 不存在 = 系统默认（C 盘）；
    /// 认不出的路径返回 -1，界面会显示「不匹配档位」而不是硬塞进某一档。
    /// </summary>
    public static int AppxRootTier(string? value)
    {
        var s = (value ?? "").TrimEnd('\\');
        if (s.Length == 0) return 0;
        if (s.Equals(AppxRootDefault, StringComparison.OrdinalIgnoreCase)) return 0;
        if (s.Equals(AppxRootAlt, StringComparison.OrdinalIgnoreCase)) return 1;
        return -1;
    }

    /// <summary>防火墙档位没有注册表写入，走 netsh（提权子进程）。</summary>
    public static string FirewallProfile(string id) => id switch
    {
        "fwDomain" => "domainprofile",
        "fwPrivate" => "privateprofile",
        _ => "publicprofile"
    };
}

public sealed record OptApplyResult(bool Ok, string Message);

/// <summary>档位应用与回退：快照 → 记原值 → 写 → 回读校验 → 更新档位记录。</summary>
public static class OptimizeService
{
    public static OptApplyResult Apply(OptItem item, int tierIndex)
    {
        if (!item.Enabled) return new OptApplyResult(false, item.DisabledHint);
        if (tierIndex < 0 || tierIndex >= item.Tiers.Count) return new OptApplyResult(false, "档位不存在");

        var tier = item.Tiers[tierIndex];

        try
        {
            if (AppConfig.I.Optimize.AutoSnapshot)
                SnapshotEngine.Capture("系统优化", item.AllRefs, item.Title);

            SaveOriginals(item);

            // 防火墙：netsh
            if (item.Id.StartsWith("fw", StringComparison.Ordinal))
            {
                var state = tierIndex == 0 ? "on" : "off";
                var res = Elevation.Run("netsh",
                    new Dictionary<string, string> { ["command"] = $"advfirewall set {OptimizeCatalog.FirewallProfile(item.Id)} state {state}" });
                if (!res.Ok) return new OptApplyResult(false, res.Message);
                return Finish(item, tierIndex, $"防火墙已{state switch { "on" => "开启", _ => "关闭" }}");
            }

            // 关闭更新的档位要顺带停服务
            if (item.Id == "winUpdateOff" && tierIndex == 1)
            {
                var res = Elevation.Run("winupdate", new Dictionary<string, string> { ["mode"] = "off" });
                if (!res.Ok) return new OptApplyResult(false, res.Message);
                return Finish(item, tierIndex, "已改为只手动检查，相关服务已停用");
            }

            // 商店应用安装位置：要建目录 + 写 HKLM，走专门的提权任务（一次 UAC 做完两件事）
            if (item.Id == "appxRoot")
            {
                var target = tierIndex == 0 ? OptimizeCatalog.AppxRootDefault : OptimizeCatalog.AppxRootAlt;
                var (okRoot, msgRoot) = OptimizeService.SetAppxRoot(target);
                if (!okRoot) return new OptApplyResult(false, msgRoot);
                return Finish(item, tierIndex, msgRoot);
            }

            // 删除键（HKCU 为主）
            foreach (var d in tier.Deletes)
            {
                if (!Reg.DeleteKey(d.Hive, d.Path, recursive: true))
                    return new OptApplyResult(false, "删除注册表键失败，见日志");
            }

            var writes = tier.Writes.Where(w => !tier.Deletes.Any(d => d.Hive == w.Hive && d.Path == w.Path)).ToList();
            var elevated = writes.Where(w => w.Hive == Hive.HKLM).ToList();
            var local = writes.Where(w => w.Hive != Hive.HKLM).ToList();

            foreach (var w in local)
            {
                if (!Reg.Write(w.Hive, w.Path, w.Name, w.Value, w.Kind))
                    return new OptApplyResult(false, $"写入失败：{w.Path}\\{w.Name}");
                Log.Info("opt.write", w.Ref.ToString(), $"写 {w.Value}", $"item={item.Id} tier={tierIndex}");
            }

            if (elevated.Count > 0 && !Elevation.IsAdmin())
            {
                if (item.Id == "winUpdateOff")
                {
                    var res = Elevation.Run("winupdate", new Dictionary<string, string> { ["mode"] = "on" });
                    if (!res.Ok) return new OptApplyResult(false, res.Message);
                }
                else
                {
                    var ops = elevated.Select(w => new
                    {
                        hive = "HKLM",
                        path = w.Path,
                        name = w.Name ?? "",
                        kind = w.Kind == RegistryValueKind.DWord ? "dword" : "string",
                        value = w.Value?.ToString() ?? "",
                        mode = "set"
                    }).ToList();

                    var res = Elevation.Run("regbatch",
                        new Dictionary<string, string> { ["json"] = JsonSerializer.Serialize(ops) });
                    if (!res.Ok) return new OptApplyResult(false, res.Message);
                }
            }
            else
            {
                foreach (var w in elevated)
                {
                    if (!Reg.Write(w.Hive, w.Path, w.Name, w.Value, w.Kind))
                        return new OptApplyResult(false, $"写入失败：{w.Path}\\{w.Name}");
                    Log.Info("opt.write", w.Ref.ToString(), $"写 {w.Value}", $"item={item.Id} tier={tierIndex} elevated=true");
                }
            }

            return Finish(item, tierIndex, "已应用");
        }
        catch (Exception ex)
        {
            Log.Error("opt.apply", item.Id, $"应用档位 {tierIndex}", ex);
            return new OptApplyResult(false, ex.Message);
        }
    }

    /// <summary>
    /// 把商店应用安装根目录指到 target。目录不存在会先建出来 —— 只有注册表值而没有这个目录时，
    /// 装应用会直接失败（0x80073CF9）。刻意不手工设 ACL：部署时系统会接管该目录的权限，
    /// 手工设错反而更难收拾；真出问题，用设置页再把这一项切一次即可。
    /// </summary>
    public static (bool ok, string message) SetAppxRoot(string target)
    {
        try
        {
            if (Elevation.IsAdmin())
            {
                Directory.CreateDirectory(target);
                var ok = Reg.Write(Hive.HKLM, OptimizeCatalog.AppxKey, "PackageRoot", target, RegistryValueKind.String);
                Log.Op("appx.root", target, "设置商店应用安装根目录", ok, "admin");
                return (ok, ok ? $"新装的商店应用将保存到 {target}" : "写入注册表失败，见日志");
            }

            var res = Elevation.Run("appxroot", new Dictionary<string, string> { ["path"] = target });
            return (res.Ok, res.Ok ? $"新装的商店应用将保存到 {target}" : res.Message);
        }
        catch (Exception ex)
        {
            Log.Error("appx.root", target, "设置安装根目录", ex);
            return (false, ex.Message);
        }
    }

    private static OptApplyResult Finish(OptItem item, int tierIndex, string message)
    {
        AppConfig.I.Optimize.Levels[item.Id] = tierIndex;
        AppConfig.I.Save();

        var actual = item.Detect();
        var verified = actual == tierIndex;

        Log.Info("opt.apply", item.Id, $"应用档位 {tierIndex}（{item.Tiers[tierIndex].Label}）",
            verified ? "ok" : "written-but-unverified");

        if (!verified)
            return new OptApplyResult(false, "写入后回读不一致，档位未变。请检查权限或安全软件拦截（见日志）");

        return new OptApplyResult(true, message);
    }

    /// <summary>第一次改某项前记录原值；之后重复改不再覆盖，保证能退回最初状态。</summary>
    private static void SaveOriginals(OptItem item)
    {
        if (AppConfig.I.Optimize.Originals.ContainsKey(item.Id)) return;

        var entries = new List<SnapValueEntry>();
        foreach (var r in item.AllRefs)
        {
            var v = Reg.Read(r.Hive, r.Path, r.Name);
            entries.Add(new SnapValueEntry
            {
                Hive = r.Hive.ToString(),
                Path = r.Path,
                Name = r.Name,
                KeyExisted = Reg.Exists(r.Hive, r.Path),
                Existed = v.Existed,
                Kind = v.Kind.ToString(),
                Value = v.Value?.ToString()
            });
        }

        AppConfig.I.Optimize.Originals[item.Id] = JsonSerializer.Serialize(entries);
        Log.Info("opt.originals", item.Id, "记录改动前原值", $"refs={entries.Count}");
    }

    /// <summary>全部回到系统默认：只还原本程序改过的项（需求 OP-4）。</summary>
    public static (int ok, int failed, List<string> failures) RevertAll()
    {
        int ok = 0, failed = 0;
        var failures = new List<string>();

        foreach (var item in OptimizeCatalog.Items)
        {
            if (!AppConfig.I.Optimize.Originals.TryGetValue(item.Id, out var json)) continue;

            try
            {
                var entries = JsonSerializer.Deserialize<List<SnapValueEntry>>(json);
                if (entries == null) continue;

                SnapshotEngine.Capture("系统优化-回退", item.AllRefs, item.Title);

                var hklm = entries.Where(e => e.Hive == "HKLM").ToList();
                var local = entries.Where(e => e.Hive != "HKLM").ToList();

                foreach (var e in local)
                    RestoreEntry(e);

                if (hklm.Count > 0)
                {
                    var ops = hklm.Select(e => new
                    {
                        hive = e.Hive,
                        path = e.Path,
                        name = e.Name ?? "",
                        kind = e.Kind == "DWord" ? "dword" : "string",
                        value = e.Value ?? "",
                        mode = e.Existed ? "set" : "delete"
                    }).ToList();

                    var res = Elevation.Run("regbatch",
                        new Dictionary<string, string> { ["json"] = JsonSerializer.Serialize(ops) });
                    if (!res.Ok) { failed++; failures.Add(item.Title + "：" + res.Message); continue; }
                }

                AppConfig.I.Optimize.Originals.Remove(item.Id);
                AppConfig.I.Optimize.Levels[item.Id] = 0;
                ok++;
                Log.Info("opt.revert", item.Id, "回退到改动前原值", "ok");
            }
            catch (Exception ex)
            {
                failed++;
                failures.Add(item.Title);
                Log.Error("opt.revert", item.Id, "回退", ex);
            }
        }

        AppConfig.I.Save();
        return (ok, failed, failures);
    }

    private static void RestoreEntry(SnapValueEntry e)
    {
        var hive = Reg.ParseHive(e.Hive);
        var kind = Enum.TryParse<RegistryValueKind>(e.Kind, out var k) ? k : RegistryValueKind.String;
        if (!e.Existed)
        {
            Reg.DeleteValue(hive, e.Path, e.Name);
            return;
        }

        object value = kind switch
        {
            RegistryValueKind.DWord => int.TryParse(e.Value, out var i) ? i : 0,
            RegistryValueKind.QWord => long.TryParse(e.Value, out var l) ? l : 0L,
            _ => e.Value ?? ""
        };
        Reg.Write(hive, e.Path, e.Name, value, kind);
    }

    public static int DeviatedCount()
    {
        int n = 0;
        foreach (var item in OptimizeCatalog.Items)
        {
            if (item.Detect() > 0) n++;
        }
        return n;
    }

    /// <summary>
    /// 当前值与任何一档都不相等（Detect() == -1）。通常是被别的工具 / 手工改过，
    /// 界面需要如实说明「这几项认不出来」，而不是硬塞进某个档位。
    /// </summary>
    public static int UnmatchedCount()
    {
        int n = 0;
        foreach (var item in OptimizeCatalog.Items)
            if (item.Detect() == -1) n++;
        return n;
    }

    public static int DeviatedIn(string group)
    {
        int n = 0;
        foreach (var item in OptimizeCatalog.Items.Where(i => i.Group == group))
            if (item.Detect() > 0) n++;
        return n;
    }
}
