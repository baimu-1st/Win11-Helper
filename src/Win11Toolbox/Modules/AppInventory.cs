using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>
/// 已安装软件的清点（只读）。
///
/// 来源有两个，缺一不可：
///   · 卸载登记表（Uninstall）：传统安装程序写自己，但**只有一部分带 InstallLocation**，
///     本机 259 条里只有 32 条有；其余靠 DisplayIcon / UninstallString 反推。
///   · WindowsApps 里的 MSIX 清单（AppxManifest.xml）：商店应用（Codex、Terminal 等）
///     根本不在卸载登记表里，只在包目录下。
///
/// 「系统软件」的判据不用发布者一句话定死：微软自家也发 VSCode、PowerToys 这种用户级应用，
/// 一刀切会把它们藏进折叠区。这里按「装在哪 + 是什么」判断：
///   · 路径在 %SystemRoot%（C:\Windows）下 → 系统
///   · MSIX 包由 Microsoft 发布 → 系统（商店里的系统组件）
///   · 运行库/驱动/SDK/更新包 → 系统（按名称与登记表标记）
/// 第三方商店应用（OpenAI.Codex、Claude 之类）发布者不是微软，一律算用户应用。
/// </summary>
public static class AppInventory
{
    public const string KindDesktop = "桌面程序";
    public const string KindStore = "商店";

    public sealed class InstalledApp
    {
        public string Name = "";
        public string Version = "";
        public string Publisher = "";
        /// <summary>安装目录（已展开环境变量）。空串表示没解析出来。</summary>
        public string Path = "";
        public string Uninstall = "";
        public string Source = "";
        public string Kind = KindDesktop;
        /// <summary>卸载登记表键路径（诊断用；商店包为空）。</summary>
        public string UninstallKey = "";
        /// <summary>MSIX 的 Identity Name（OpenAI.Codex）；桌面程序为空。</summary>
        public string PackageName = "";
        /// <summary>同名商店包存在多个版本时，这里记有几个（只展示最新那个）。</summary>
        public int Variants = 1;
        public bool IsSystem;
        /// <summary>纯运行时 / 框架包：算系统软件，且不计入「应用」数。</summary>
        public bool IsFramework;
        /// <summary>-1 = 还没统计；>=0 = 字节数。</summary>
        public long Size = -1;
        public int Files = -1;
        /// <summary>待统计 / 统计中 / 已统计 / 无法访问 / 路径未知。</summary>
        public string SizeState = "待统计";
        public string Key = "";

        public bool OnC => Path.Length > 2 && Path[1] == ':' && char.ToUpperInvariant(Path[0]) == SystemDriveLetter;
        public bool HasPath => Path.Length > 0;
    }

    public sealed class ScanResult
    {
        public List<InstalledApp> Apps = new();
        /// <summary>扫描过程中遇到的问题（WindowsApps 权限、清单解析失败等），直接展示。</summary>
        public List<string> Notes = new();
        public int UninstallEntries;
        public int StorePackages;
    }

    public static char SystemDriveLetter
    {
        get
        {
            var raw = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd(':');
            return char.ToUpperInvariant(raw.Length > 0 ? raw[0] : 'C');
        }
    }

    private static readonly string[] UninstallRoots =
    {
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
    };

    /// <summary>系统组件的名称特征：这些即使装到 Program Files 也算系统软件。</summary>
    private static readonly Regex SystemNamePattern = new(
        @"(Visual C\+\+ .*Redistributable|\.NET (Runtime|SDK|Host|Desktop Runtime|Native)|ASP\.NET Core|语言体验包|Language Experience Pack|"
        + @"Windows (Software Development Kit|SDK|Driver Package|App Runtime|App Installer|Terminal|Subsystem)|"
        + @"Microsoft (Edge|Edge Update|EdgeWebView2|DirectX|Update Health Tools|Visual Studio Installer|Windows Desktop Runtime)|"
        + @"DirectX (End User Runtime|for Windows)|WebView2 Runtime|Windows App Runtime|"
        + @"Microsoft Visual C\+\+ (20\d\d )?Redistributable)", RegexOptions.IgnoreCase);

    /// <summary>
    /// 商店里的「外壳扩展 / 共享目标」包（ShareTarget、appext、ShellExt…）不是用户会去打开的
    /// 应用，混在主列表里纯属噪音，归到组件（折叠）一侧。
    /// </summary>
    private static readonly Regex StoreComponentPattern = new(
        @"(ShareTarget|Share$|Extension|ExtHost|appext|ShellExt|ShellSparse|Shell$|SyncClient|"
        + @"LanguageExperiencePack|\bMenu\b|DiskMgrMenu|PrimaryRuntime|Runtime$|ExtInstaller|Service$|"
        + @"ShareHost|Sparse$|Sparse_)",
        RegexOptions.IgnoreCase);

    /// <summary>明显不是「安装的应用」的登记项：补丁、更新、语言包。</summary>
    private static readonly Regex SkipNamePattern = new(
        @"^(Security Update|Update for|Hotfix for|Service Pack|KB\d{6,})", RegexOptions.IgnoreCase);

    public static ScanResult Scan()
    {
        var result = new ScanResult();

        var byKey = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { Hive.HKLM, Hive.HKCU })
        {
            var roots = hive == Hive.HKLM ? UninstallRoots : new[] { UninstallRoots[0] };
            foreach (var root in roots)
            {
                foreach (var sub in Reg.SubKeyNames(hive, root))
                {
                    result.UninstallEntries++;
                    var path = $@"{root}\{sub}";
                    var name = (Reg.ReadString(hive, path, "DisplayName") ?? "").Trim();
                    if (name.Length == 0) continue;
                    if (SkipNamePattern.IsMatch(name)) continue;
                    if (!string.IsNullOrEmpty(Reg.ReadString(hive, path, "ParentKeyName"))) continue;

                    var release = Reg.ReadString(hive, path, "ReleaseType") ?? "";
                    if (release.Equals("Update", StringComparison.OrdinalIgnoreCase)
                        || release.Equals("Hotfix", StringComparison.OrdinalIgnoreCase)
                        || release.Equals("Security Update", StringComparison.OrdinalIgnoreCase)) continue;

                    var publisher = (Reg.ReadString(hive, path, "Publisher") ?? "").Trim();
                    var install = (Reg.ReadString(hive, path, "InstallLocation") ?? "").Trim();
                    var icon = Reg.ReadString(hive, path, "DisplayIcon");
                    var uninstall = Reg.ReadString(hive, path, "UninstallString") ?? "";

                    var dir = ResolvePath(install, icon, uninstall);
                    var systemComponent = Reg.ReadInt(hive, path, "SystemComponent", 0) == 1;

                    var app = new InstalledApp
                    {
                        Name = name,
                        Version = (Reg.ReadString(hive, path, "DisplayVersion") ?? "").Trim(),
                        Publisher = publisher,
                        Path = dir,
                        Uninstall = uninstall,
                        Source = hive == Hive.HKLM ? "系统登记" : "用户登记",
                        Kind = KindDesktop,
                        UninstallKey = path
                    };
                    app.IsSystem = Classify(dir, publisher, name, systemComponent);
                    app.Key = MakeKey(app);

                    // 同名同目录只留一条（32/64 位两处常常各写一份）
                    if (byKey.TryGetValue(app.Key, out var exist))
                    {
                        if (exist.Version.Length == 0 && app.Version.Length > 0) exist.Version = app.Version;
                        continue;
                    }
                    byKey[app.Key] = app;
                }
            }
        }

        // 商店包按 Identity Name 去重：升级后旧版本目录常常还留在 WindowsApps 里，
        // 两个版本都列出来等于把「已安装的 ChatGPT」显示成两条（v1.1 实测踩到）。
        foreach (var group in ScanStore(result).GroupBy(a => a.PackageName, StringComparer.OrdinalIgnoreCase))
        {
            var best = group.OrderByDescending(a => ParseVersion(a.Version)).ThenByDescending(a => a.Path).First();
            best.Variants = group.Count();
            if (byKey.ContainsKey(best.Key)) continue;
            byKey[best.Key] = best;
        }

        result.Apps = byKey.Values.ToList();
        Log.Info("apps.scan", "inventory", "清点已安装软件",
            $"uninstall={result.UninstallEntries} store={result.StorePackages} kept={result.Apps.Count} system={result.Apps.Count(a => a.IsSystem)}");
        return result;
    }

    /// <summary>WindowsApps 下的 MSIX 包。清单里没有 &lt;Application&gt; 的是纯运行时，标为框架。</summary>
    private static List<InstalledApp> ScanStore(ScanResult result)
    {
        var list = new List<InstalledApp>();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        if (!Directory.Exists(root))
        {
            result.Notes.Add("没有找到 WindowsApps 目录，商店应用未清点。");
            return list;
        }

        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(root);
        }
        catch (Exception ex)
        {
            // 普通用户对 WindowsApps 通常没有列举权限。这时退回「包注册表」：
            // 拿得到包全名（Name_Version_Arch），拿不到清单里的发布者与显示名，
            // 判据退化为「Microsoft.* → 系统，其余 → 用户应用」。功能可用，只是名字不好看。
            result.Notes.Add("WindowsApps 无法枚举（未提权）：商店应用按包注册表列出，名称可能是包名。");
            Log.Warn("apps.scan", "WindowsApps", "枚举商店包", "denied", ex.Message);
            return ScanStoreFromRegistry(result);
        }

        foreach (var dir in dirs)
        {
            var manifest = Path.Combine(dir, "AppxManifest.xml");
            if (!File.Exists(manifest)) continue;
            result.StorePackages++;

            var pkgName = Path.GetFileName(dir);
            // 拆分包（语言包、缩放包）不是独立应用
            if (pkgName.Contains("_split.", StringComparison.OrdinalIgnoreCase)) continue;

            string text;
            try { text = File.ReadAllText(manifest); }
            catch { continue; }

            var id = Regex.Match(text, @"<Identity[^>]*>", RegexOptions.Singleline).Value;
            if (id.Length == 0) continue;

            var name = Pick(id, "Name") ?? pkgName;
            var publisher = System.Net.WebUtility.HtmlDecode(Pick(id, "Publisher") ?? "");
            var version = Pick(id, "Version") ?? "";
            var isFramework = Regex.IsMatch(text, @"<Framework>\s*true\s*</Framework>", RegexOptions.IgnoreCase);
            var hasApp = Regex.IsMatch(text, @"<Application\s");

            // 显示名：清单里常是 ms-resource: 占位，取不到就用包名（OpenAI.Codex 比 ms-resource 可读）
            var display = Regex.Match(text, @"<DisplayName>([^<]{1,120})</DisplayName>").Groups[1].Value.Trim();
            if (display.Length == 0 || display.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                display = name;

            var app = new InstalledApp
            {
                Name = display,
                Version = version,
                Publisher = ShortPublisher(publisher),
                Path = dir,
                Source = "商店包",
                Kind = KindStore,
                PackageName = name,
                IsFramework = isFramework || !hasApp || StoreComponentPattern.IsMatch(name)
            };
            // 组件归到折叠区：判 IsFramework 的那些（共享目标、外壳扩展、纯运行时）不是用户会去打开的"应用"
            app.IsSystem = app.IsFramework
                           || publisher.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase)
                           || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase);
            app.Key = MakeKey(app);
            list.Add(app);
        }

        return list;
    }

    /// <summary>
    /// 未提权时的兜底：HKCU 下的包仓库有每个用户已安装的包全名，不需要访问 WindowsApps。
    /// 目录按惯例拼成 %ProgramFiles%\WindowsApps\&lt;PackageFullName&gt;，是否存在留给后续判断。
    /// </summary>
    private static List<InstalledApp> ScanStoreFromRegistry(ScanResult result)
    {
        var list = new List<InstalledApp>();
        const string repo = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        var programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

        foreach (var full in Reg.SubKeyNames(Hive.HKCU, repo))
        {
            result.StorePackages++;
            if (full.Contains("_split.", StringComparison.OrdinalIgnoreCase)) continue;

            // Name_Version_Arch__PublisherId
            var parts = full.Split("__")[0].Split('_');
            if (parts.Length < 2) continue;
            var name = parts[0];
            var version = parts[1];

            var app = new InstalledApp
            {
                Name = name,
                Version = version,
                Publisher = "",
                Path = Path.Combine(programs, full),
                Source = "包注册表",
                Kind = KindStore,
                PackageName = name,
                IsFramework = StoreComponentPattern.IsMatch(name)
            };
            app.IsSystem = app.IsFramework || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase);
            app.Key = MakeKey(app);
            list.Add(app);
        }
        return list;
    }

    private static Version ParseVersion(string v)
        => Version.TryParse(v.Split(' ')[0], out var parsed) ? parsed : new Version(0, 0);

    private static string? Pick(string tag, string attr)
    {
        var m = Regex.Match(tag, attr + @"\s*=\s*""([^""]*)""");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>"CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US" → "Microsoft Corporation"。</summary>
    public static string ShortPublisher(string publisher)
    {
        if (publisher.Length == 0) return "";
        var cn = Regex.Match(publisher, @"CN=(""?)([^,""]+)");
        var value = cn.Success ? cn.Groups[2].Value : publisher;

        // 商店清单里常见 CN={GUID} / 13 位哈希（包发布者 ID），对用户没有任何意义，
        // 显示成 "50BDFD77-8903-..." 只会占地方，宁可留空。
        if (Regex.IsMatch(value, @"^\{?[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-", RegexOptions.IgnoreCase)) return "";
        if (Regex.IsMatch(value, @"^[0-9a-z]{12,14}$")) return "";

        return value.Length > 48 ? value[..48] : value;
    }

    private static string MakeKey(InstalledApp app)
    {
        var p = NormalizePath(app.Path);
        return (app.Name + "|" + p).ToLowerInvariant();
    }

    public static string NormalizePath(string path)
    {
        if (path.Length == 0) return "";
        var p = path.Replace('/', '\\').TrimEnd('\\');
        return p.ToLowerInvariant();
    }

    /// <summary>
    /// 从 InstallLocation / DisplayIcon / UninstallString 里推出安装目录，优先取已存在的层级。
    /// 三者都可能带引号、",0" 图标序号、"\"结尾，也可能是 .exe 或 .ico。
    /// </summary>
    public static string ResolvePath(string? installLocation, string? displayIcon, string? uninstall)
    {
        foreach (var raw in new[] { installLocation, displayIcon, uninstall })
        {
            var dir = DirFrom(raw);
            if (dir.Length == 0) continue;
            if (IsInstallerCache(dir)) continue;
            if (Directory.Exists(dir)) return dir;

            // 层级往上找：C:\Program Files\Foo\unins000.exe → ...\Foo 存在就用 Foo
            var probe = dir;
            for (int i = 0; i < 3 && probe.Length > 3; i++)
            {
                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent)) break;
                probe = parent;
                if (Directory.Exists(probe)) return probe;
            }
        }
        return "";
    }

    /// <summary>
    /// C://ProgramData//Package Cache\{GUID}、...\NVIDIA Corporation\Installer2 这类是安装器缓存，
    /// 不是程序自己的目录。把它们当安装位置展示会误导用户（"这程序才 3MB？"其实是缓存）。
    /// </summary>
    private static bool IsInstallerCache(string dir)
    {
        var p = NormalizePath(dir);
        return p.Contains(@"\package cache\")
            || p.EndsWith(@"\installer2")
            || p.Contains(@"\installer2\")
            || p.EndsWith(@"\download cache");
    }

    private static string DirFrom(string? raw)
    {
        var s = (raw ?? "").Trim().Trim('"');
        if (s.Length == 0) return "";
        s = Sys.Expand(s);

        // "C:\x\app.exe,0" / "C:\x\app.ico,-101"
        var comma = s.LastIndexOf(',');
        if (comma > 2)
        {
            var tail = s[(comma + 1)..].Trim();
            if (tail.Length > 0 && (char.IsDigit(tail[0]) || tail[0] == '-')) s = s[..comma];
        }

        if (s.StartsWith("\"", StringComparison.Ordinal))
        {
            var end = s.IndexOf('"', 1);
            if (end > 0) s = s[1..end];
        }
        else if (s.Contains(' '))
        {
            // 未加引号的 "C:\Program Files\app\unins.exe /S"：截到 .exe 为止
            var m = Regex.Match(s, @"^(.+?\.(exe|ico|dll))", RegexOptions.IgnoreCase);
            if (m.Success) s = m.Groups[1].Value;
        }

        s = s.Trim().Trim('"');
        if (s.Length == 0) return "";

        var ext = Path.GetExtension(s);
        if (ext.Length > 0) s = Path.GetDirectoryName(s) ?? "";
        return s.TrimEnd('\\');
    }

    /// <summary>
    /// 是否属于「系统软件」。判据见类注释；宁可用目录与登记表标记，不靠发布者一句话。
    /// </summary>
    public static bool Classify(string path, string publisher, string name, bool systemComponent)
    {
        if (systemComponent) return true;
        if (name.Length > 0 && SystemNamePattern.IsMatch(name)) return true;

        if (path.Length == 0) return false;
        var p = NormalizePath(path);
        var win = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (win.Length > 0 && (p == win || p.StartsWith(win + "\\"))) return true;

        return false;
    }

    /// <summary>
    /// 统计目录占用。跳过重解析点（junction 会绕回自己），忽略无权访问的子目录，
    /// 只求和文件长度 —— 不碰文件内容，不修改任何东西。
    /// </summary>
    public static (long bytes, int files) Measure(string path, CancellationToken token = default)
    {
        if (path.Length == 0 || !Directory.Exists(path)) return (-1, -1);

        long bytes = 0;
        int files = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    bytes += info.Length;
                    files++;
                }
                catch { /* 统计期间被删 / 占用，跳过 */ }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn("apps.measure", path, "统计目录", "partial", ex.Message);
        }

        return (bytes, files);
    }

    // ---------- 大小缓存 ----------

    private sealed class CacheRow
    {
        public long Bytes { get; set; }
        public int Files { get; set; }
        public long At { get; set; }
    }

    private static string CacheFile => Path.Combine(Paths.Data, "app-size-cache.json");

    public static Dictionary<string, (long bytes, int files, DateTime at)> LoadCache()
    {
        var map = new Dictionary<string, (long, int, DateTime)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(CacheFile)) return map;
            var rows = JsonSerializer.Deserialize<Dictionary<string, CacheRow>>(File.ReadAllText(CacheFile));
            if (rows == null) return map;
            foreach (var kv in rows)
                map[kv.Key] = (kv.Value.Bytes, kv.Value.Files, DateTimeOffset.FromUnixTimeSeconds(kv.Value.At).LocalDateTime);
        }
        catch (Exception ex)
        {
            Log.Warn("apps.cache", "app-size-cache.json", "读取缓存", "fail", ex.Message);
        }
        return map;
    }

    public static void SaveCache(Dictionary<string, (long bytes, int files, DateTime at)> map)
    {
        try
        {
            var rows = new Dictionary<string, CacheRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in map)
                rows[kv.Key] = new CacheRow
                {
                    Bytes = kv.Value.bytes,
                    Files = kv.Value.files,
                    At = new DateTimeOffset(kv.Value.at).ToUnixTimeSeconds()
                };
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = false }));
        }
        catch (Exception ex)
        {
            Log.Warn("apps.cache", "app-size-cache.json", "写入缓存", "fail", ex.Message);
        }
    }

    /// <summary>
    /// 合计时避免重复计数：如果一个目录套在另一个目录里（C:\Program Files\Foo 与 ...\Foo\Bar），
    /// 只算外层。返回 (合计字节, 实际参与的目录数)。
    /// </summary>
    public static (long bytes, int roots) SumDistinct(IEnumerable<InstalledApp> apps)
    {
        var paths = apps.Where(a => a.Size > 0 && a.HasPath)
                        .Select(a => a.Path)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(p => p.Length)
                        .ToList();

        var sizeByPath = apps.Where(a => a.Size > 0 && a.HasPath)
                             .GroupBy(a => NormalizePath(a.Path), StringComparer.OrdinalIgnoreCase)
                             .ToDictionary(g => g.Key, g => g.First().Size, StringComparer.OrdinalIgnoreCase);

        long sum = 0;
        int roots = 0;
        var kept = new List<string>();
        foreach (var p in paths)
        {
            var norm = NormalizePath(p);
            if (kept.Any(k => norm.StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase))) continue;
            kept.Add(norm);
            roots++;
            sum += sizeByPath.TryGetValue(norm, out var s) ? s : 0;
        }
        return (sum, roots);
    }
}
