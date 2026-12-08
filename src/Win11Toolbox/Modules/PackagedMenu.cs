using System.IO;
using System.Xml.Linq;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>
/// 由 MSIX / 稀疏应用包（sparse package）注册的右键菜单项。
///
/// 这类项**不在 `shellex\ContextMenuHandlers` 里**，而是在包清单的
/// `desktop4:Extension Category="windows.fileExplorerContextMenus"` 中声明，
/// 运行时由系统从 `PackagedCom` 激活。Windows 11 的新版右键菜单主要就是靠这条路，
/// 所以经典注册表扫描永远看不到它们 —— 这是「工具里找不到、菜单里却一直有」
/// 那一类问题的第二个来源（第一个是 `shell\&lt;动词&gt;`，v0.3 已补）。
///
/// 只读：本类只解析，不做任何改动。
/// </summary>
public sealed class PackagedMenuEntry
{
    /// <summary>包的显示名（清单 Properties\DisplayName；解不开资源就退回发布者名）。</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>菜单项自身的 Id（清单 desktop5:Verb Id）。</summary>
    public string VerbId { get; set; } = "";

    public string Clsid { get; set; } = "";

    /// <summary>清单里的 ItemType：* / Directory / Directory\Background / Drive / AllFilesystemObjects。</summary>
    public string ItemType { get; set; } = "*";

    /// <summary>对应的右键位置（与经典项的 Group 同一套名字，便于合并到同一个标签下）。</summary>
    public string Group { get; set; } = "文件";

    public string PackageFullName { get; set; } = "";

    /// <summary>包的家族名（不含版本），用来把同一个应用的多个扩展包合并成一行。</summary>
    public string PackageFamily { get; set; } = "";

    public string Publisher { get; set; } = "";

    /// <summary>COM 服务器的相对路径（清单 com:Class Path），相对包安装目录。</summary>
    public string Server { get; set; } = "";

    public string InstallLocation { get; set; } = "";

    /// <summary>服务器相对路径拼出的绝对路径，用于判断「还在不在」。</summary>
    public string ServerFullPath { get; set; } = "";

    public bool ServerExists { get; set; }

    public bool IsSystem { get; set; }

    /// <summary>稀疏包：清单里的服务器路径相对**应用自己的安装目录**，不在包目录下。</summary>
    public bool External { get; set; }

    /// <summary>注册了同一项的多个包（WPS 就是 wpsappext1/2/3 三份重复声明）。</summary>
    public List<string> Packages { get; } = new();
}

public static class PackagedMenuScanner
{
    private const string PackagedCom = @"SOFTWARE\Classes\PackagedCom\Package";

    public static string WindowsAppsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

    /// <summary>
    /// 枚举所有包 → 读清单 → 取右键菜单声明。同一 (CLSID, 位置) 只保留一行，
    /// 但记下有几个包登记了它：用户要判断「卸哪个包」时需要这个数。
    /// </summary>
    public static List<PackagedMenuEntry> Scan()
    {
        var map = new Dictionary<string, PackagedMenuEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in Reg.SubKeyNames(Hive.HKLM, PackagedCom))
        {
            var install = Path.Combine(WindowsAppsRoot, pkg);
            var manifest = Path.Combine(install, "AppxManifest.xml");

            XDocument doc;
            try
            {
                if (!File.Exists(manifest)) continue;
                doc = XDocument.Load(manifest);
            }
            catch (Exception ex)
            {
                Log.Warn("pkgmenu.scan", pkg, "读取包清单", "fail", ex.Message);
                continue;
            }

            var root = doc.Root;
            if (root == null) continue;

            var display = PickText(
                Kid(Kid(root, "Properties"), "DisplayName"),
                Kid(Kid(root, "Properties"), "PublisherDisplayName"));
            var publisher = PickText(Kid(Kid(root, "Properties"), "PublisherDisplayName"));
            var family = pkg.Split('_')[0];

            // 稀疏包的服务器在应用目录里，包目录下当然找不到 —— 不能据此判「文件不存在」
            var external = root.Descendants().Any(e => e.Name.LocalName == "AllowExternalContent"
                                                       && string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

            // com:Class 声明了「CLSID → 相对路径」，用来判断服务器是否还在
            var servers = new Dictionary<string, (string path, string title)>(StringComparer.OrdinalIgnoreCase);
            foreach (var el in root.Descendants())
            {
                if (el.Name.LocalName != "Class") continue;
                var id = (string?)el.Attribute("Id") ?? "";
                if (id.Length == 0) continue;
                var path = (string?)el.Attribute("Path") ?? "";
                var title = el.Parent?.Attribute("DisplayName")?.Value ?? "";
                servers[id] = (path, title);
            }

            foreach (var holder in root.Descendants())
            {
                if (holder.Name.LocalName != "FileExplorerContextMenus") continue;

                foreach (var itemType in holder.Descendants())
                {
                    if (itemType.Name.LocalName != "ItemType") continue;
                    var type = (string?)itemType.Attribute("Type") ?? "*";

                    foreach (var verb in itemType.Descendants())
                    {
                        if (verb.Name.LocalName != "Verb") continue;
                        var clsid = (string?)verb.Attribute("Clsid") ?? "";
                        if (clsid.Length == 0) continue;

                        // 去重按 (CLSID, 位置) 而不是 (CLSID, ItemType)：
                        // 同一个处理器常常对 .docx/.xlsx/.pptx 逐个声明，按 ItemType 去重会出一屏重复行。
                        var key = clsid + "|" + GroupOf(type);
                        if (!map.TryGetValue(key, out var entry))
                        {
                            servers.TryGetValue(clsid, out var srv);
                            var full = srv.path is { Length: > 0 } rp ? Path.Combine(install, rp) : "";

                            entry = new PackagedMenuEntry
                            {
                                // 名字三级兜底：清单 DisplayName → 家族名末段（Microsoft.Windows.Photos → Photos）
                                // → 家族名本身。ms-resource 解不开时宁可给个英文产品名，也别写一串 ms-resource:…
                                DisplayName = display.Length > 0 ? display : ShortName(family),
                                VerbId = (string?)verb.Attribute("Id") ?? "",
                                Clsid = clsid,
                                ItemType = type,
                                Group = GroupOf(type),
                                PackageFullName = pkg,
                                PackageFamily = family,
                                Publisher = publisher,
                                Server = srv.path ?? "",
                                InstallLocation = install,
                                ServerFullPath = full,
                                ServerExists = external || (full.Length > 0 && File.Exists(full)),
                                External = external,
                                IsSystem = IsSystemPackage(family, publisher)
                            };
                            map[key] = entry;
                        }

                        if (!entry.Packages.Contains(pkg, StringComparer.OrdinalIgnoreCase))
                            entry.Packages.Add(pkg);
                    }
                }
            }
        }

        Log.Info("pkgmenu.scan", "packaged-com", "扫描应用包注册的右键菜单",
            $"entries={map.Count} packages={map.Values.SelectMany(v => v.Packages).Distinct().Count()}");

        return map.Values
            .OrderBy(e => Array.IndexOf(GroupOrder, e.Group) is var n && n >= 0 ? n : 9)
            .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static readonly string[] GroupOrder =
        { "文件", "所有文件与文件夹", "文件夹", "文件夹背景", "驱动器" };

    /// <summary>清单 ItemType → 与经典项同一套位置名。</summary>
    public static string GroupOf(string type) => type.Trim() switch
    {
        "*" => "文件",
        "AllFilesystemObjects" => "所有文件与文件夹",
        "Directory" => "文件夹",
        @"Directory\Background" => "文件夹背景",
        "Drive" => "驱动器",
        // 认不出的（个别包写具体扩展名）落到「文件」：它们本来也只在文件上出现
        _ => "文件"
    };

    /// <summary>
    /// 这是不是系统自带的包。判据用包家族名与发布者，不用「签没签名」——
    /// VSCode / Codex 这类微软签名的第三方应用不该被当成系统项。
    /// </summary>
    public static bool IsSystemPackage(string family, string publisher)
    {
        if (family.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase)) return true;
        if (family.StartsWith("MicrosoftCorporationII.", StringComparison.OrdinalIgnoreCase)) return true;
        if (family.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            && publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Microsoft.Windows.Photos → Photos；Kingsoft.WPS → WPS。</summary>
    public static string ShortName(string family)
    {
        var parts = family.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[^1] : family;
    }

    private static XElement? Kid(XElement? parent, string localName)
        => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

    /// <summary>
    /// 取可读文字。`ms-resource:xxx` 这类引用要查 PRI，这里解不了（也不值得为此引 MRT），
    /// 直接跳到下一个候选，避免界面上出现一行 `ms-resource:AppName`。
    /// </summary>
    private static string PickText(params XElement?[] candidates)
    {
        foreach (var el in candidates)
        {
            var v = el?.Value?.Trim() ?? "";
            if (v.Length == 0) continue;
            if (v.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) continue;
            return v;
        }
        return "";
    }
}
