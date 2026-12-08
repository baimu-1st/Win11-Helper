using System.IO;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>
/// AppData 里的一个数据目录：某个应用把配置、缓存、存档写在了这里。
///
/// 与「安装目录」不同，AppData 没有登记表可查 —— 目录名和软件名经常对不上
/// （<c>Local\Google\Chrome</c> 是 Chrome，<c>Packages\OpenAI.ChatGPT-Desktop_…</c> 是 ChatGPT）。
/// 所以这里只做「尽力归属」：能对上就标出应用名，对不上就显示目录名，不硬猜。
/// </summary>
public sealed class DataFolder
{
    /// <summary>local / roaming / common 三个来源之一。</summary>
    public string Root = "";
    /// <summary>显示名（展开后的子目录名，或去掉哈希后缀的包名）。</summary>
    public string Label = "";
    /// <summary>完整的原始目录名，用于「这一行到底对应哪个目录」。</summary>
    public string RawName = "";
    public string Path = "";
    public long Size = -1;
    public int Files = -1;
    public string State = "待统计";
    /// <summary>推测归属的应用名；空串表示没对上。</summary>
    public string Owner = "";
    public bool IsPackage;
    public string Key => Path;
}

/// <summary>
/// 扫 %LOCALAPPDATA%、%APPDATA%、%PROGRAMDATA% 三个根下的数据目录。
///
/// 三条设计取舍：
///   1. **展开聚合目录**。<c>Microsoft</c>、<c>Google</c>、<c>Programs</c> 这些厂商目录下面
///      才是真正的应用（Edge / Chrome / 用户级安装的程序），只列一级等于把几十个程序合成一行。
///   2. **商店应用按包名拆开**。<c>Packages</c> 里每个包一个目录，是商店应用的数据大头，
///      包名去掉 <c>_&lt;发布者哈希&gt;</c> 后与已装软件的 Identity Name 精确对得上。
///   3. **只列目录，不碰文件内容**。大小由 UI 侧后台算，扫描本身只做枚举，几秒内完成。
/// </summary>
public static class DataFolders
{
    public const string RootLocal = "local";
    public const string RootRoaming = "roaming";
    public const string RootCommon = "common";

    public static readonly string[] RootOrder = { RootLocal, RootRoaming, RootCommon };

    public static string RootTitle(string root) => root switch
    {
        RootLocal => "本地数据（%LOCALAPPDATA%）",
        RootRoaming => "漫游数据（%APPDATA%）",
        _ => "共享数据（%PROGRAMDATA%）"
    };

    public static string RootPath(string root) => root switch
    {
        RootLocal => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        RootRoaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        _ => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
    };

    public static string RootHint(string root) => root switch
    {
        RootLocal => "缓存、索引、商店应用数据 —— 占用的大头通常在这里",
        RootRoaming => "配置、登录态、小型数据，几百 MB 量级",
        _ => "所有用户共享：安装器缓存、驱动包、组件数据"
    };

    /// <summary>这些一级目录本身不是「一个软件」，要展开到下一级才有意义。</summary>
    private static readonly HashSet<string> Aggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Packages", "Microsoft", "Google", "Adobe", "NVIDIA", "Programs",
        "Tencent", "Bytedance", "Temp", "Intel", "Apple", "CEF", "Autodesk", "Battle.net"
    };

    /// <summary>自引用的 junction，进去只会绕一圈。</summary>
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Application Data", "Temporary Internet Files", "History", "Temporary"
    };

    public static List<DataFolder> Scan()
    {
        var list = new List<DataFolder>();

        foreach (var root in RootOrder)
        {
            var basePath = RootPath(root);
            if (basePath.Length == 0 || !Directory.Exists(basePath)) continue;

            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(basePath);
            }
            catch (Exception ex)
            {
                Log.Warn("data.scan", basePath, "枚举数据目录", "fail", ex.Message);
                continue;
            }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                if (name.Length == 0 || Skipped.Contains(name)) continue;

                if (name.Equals("Packages", StringComparison.OrdinalIgnoreCase))
                {
                    ExpandPackages(list, root, dir);
                    continue;
                }

                if (Aggregates.Contains(name))
                {
                    ExpandChildren(list, root, dir, name);
                    continue;
                }

                list.Add(new DataFolder { Root = root, Label = name, RawName = name, Path = dir });
            }
        }

        return list;
    }

    private static void ExpandChildren(List<DataFolder> list, string root, string parent, string parentName)
    {
        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateDirectories(parent);
        }
        catch (Exception ex)
        {
            Log.Warn("data.scan", parent, "展开聚合目录", "fail", ex.Message);
            return;
        }

        foreach (var child in children)
        {
            var name = Path.GetFileName(child);
            if (name.Length == 0) continue;
            // Temp\.net、Microsoft\.NET 这类点开头的子目录单独看毫无意义，保留父级
            var label = name.StartsWith('.') ? parentName + "\\" + name : name;
            list.Add(new DataFolder
            {
                Root = root,
                Label = label,
                RawName = parentName + "\\" + name,
                Path = child
            });
        }
    }

    private static void ExpandPackages(List<DataFolder> list, string root, string packagesDir)
    {
        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateDirectories(packagesDir);
        }
        catch (Exception ex)
        {
            Log.Warn("data.scan", packagesDir, "枚举商店包数据", "fail", ex.Message);
            return;
        }

        foreach (var child in children)
        {
            var raw = Path.GetFileName(child);
            if (raw.Length == 0) continue;
            list.Add(new DataFolder
            {
                Root = root,
                Label = CleanPackage(raw),
                RawName = raw,
                Path = child,
                IsPackage = true
            });
        }
    }

    /// <summary>
    /// <c>OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0</c> → <c>OpenAI.ChatGPT-Desktop</c>。
    /// 与已装软件清单里的 Identity Name 同形，能直接对上；版本段（14.0.30704.0）也一并去掉。
    /// </summary>
    public static string CleanPackage(string raw)
    {
        var head = raw;
        var us = raw.IndexOf('_');
        if (us > 0) head = raw[..us];

        // 有些包名带版本：Microsoft.VCLibs.140.00_14.0.30704.0_x64__8wekyb3d8bbwe
        // 上面截断后是 Microsoft.VCLibs.140.00，属于 Identity Name 本身，不该再砍。
        return head;
    }

    /// <summary>
    /// 用已装软件清单给数据目录找主人。命中顺序：
    ///   1. 商店包：Identity Name 精确相等（最准）
    ///   2. 安装目录的末端目录名相等（Chrome → C:\Program Files\Google\Chrome）
    ///   3. 软件名去空格小写后相等或互相包含（Vision 这个名字只在长度 ≥ 4 时才让包含生效）
    /// 三条都不中就留空，界面上显示「未识别」而不是硬塞一个相近的名字。
    /// </summary>
    public static Dictionary<string, string> BuildOwnerIndex(IEnumerable<AppInventory.InstalledApp> apps)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Put(string key, string name)
        {
            if (key.Length < 2 || name.Length == 0) return;
            index.TryAdd(key, name);
        }

        foreach (var app in apps)
        {
            if (app.PackageName.Length > 0) Put(app.PackageName, app.Name);

            var dir = EndSegment(app.Path);
            if (dir.Length > 0) Put(dir, app.Name);

            Put(Compact(app.Name), app.Name);
        }

        return index;
    }

    /// <summary>给一个数据目录找主人；找不到返回空串。</summary>
    public static string GuessOwner(DataFolder f, Dictionary<string, string> index)
    {
        if (f.IsPackage && index.TryGetValue(f.Label, out var byPackage)) return byPackage;

        // Local\Google\Chrome → Chrome；Packages 已由包名处理
        var leaf = f.Label;

        if (index.TryGetValue(leaf, out var byLeaf)) return byLeaf;

        var compact = Compact(leaf);
        if (index.TryGetValue(compact, out var byCompact)) return byCompact;

        // 互相包含（Vision → 小米妙享 这类短名不做，容易误配）
        if (compact.Length >= 4)
        {
            foreach (var kv in index)
            {
                if (kv.Key.Length >= 4 &&
                    (kv.Key.Contains(compact, StringComparison.OrdinalIgnoreCase) ||
                     compact.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)))
                    return kv.Value;
            }
        }

        return "";
    }

    private static string EndSegment(string path)
    {
        if (path.Length == 0) return "";
        var trimmed = path.TrimEnd('\\');
        var i = trimmed.LastIndexOf('\\');
        return i >= 0 ? trimmed[(i + 1)..] : "";
    }

    /// <summary>去空格、点、连字符与常见公司后缀，让「Google Chrome」和「GoogleChrome」能对上。</summary>
    public static string Compact(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
