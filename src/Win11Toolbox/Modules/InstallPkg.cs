using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>安装包类型。决定「能不能用参数把安装目录改掉」，以及用哪种语法改。</summary>
public enum PkgKind
{
    Unknown,
    Inno,
    Nsis,
    Msi,
    InstallShield,
    Squirrel,
    Burn,
    Sfx,
    StorePackage
}

/// <summary>
/// 一个安装包的识别结果。全部字段在 Analyse 时一次算完，界面只读。
///
/// 「能不能改目录」不是猜的，按安装器厂商的官方参数来：
///   · Inno Setup   —— `/DIR="路径"`（官方文档 Setup Command Line Parameters）
///   · NSIS         —— `/D=路径`，必须放在命令最后、不能加引号
///   · MSI          —— `msiexec /i x.msi INSTALLDIR="路径"`
///   · 其余          —— 没有可靠的命令行入口，只能走目录联接重定向
/// 这里如实标注，不做「应该可以」的乐观假设：猜错的代价是用户装到一半发现还是 C 盘。
/// </summary>
public sealed class InstallPackage
{
    public string Path { get; init; } = "";
    public PkgKind Kind { get; init; }
    public string KindText { get; init; } = "";
    public string ProductName { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public long Size { get; init; }

    /// <summary>MSI 中实际存在的安装根目录属性名（INSTALLDIR / TARGETDIR / APPLICATIONFOLDER）。</summary>
    public string MsiDirProperty { get; init; } = "";

    /// <summary>尽力推导出的默认安装目录；推不出为空串。</summary>
    public string DefaultDir { get; init; } = "";

    /// <summary>一句话说明这个包在改盘上的能力边界。</summary>
    public string Note { get; init; } = "";

    public bool CanPassDir => Kind is PkgKind.Inno or PkgKind.Nsis or PkgKind.Msi;

    /// <summary>显示用短名（文件不存在时用作占位）。</summary>
    public string Title => ProductName.Length > 0
        ? ProductName
        : System.IO.Path.GetFileNameWithoutExtension(Path);
}

public static class Installer
{
    /// <summary>
    /// 特征串 → 类型。顺序即优先级：Inno 与 NSIS 的 stub 里常夹带别家的字符串，
    /// 但反过来很少发生，所以先命中的算数。
    /// </summary>
    private static readonly (string Sig, PkgKind Kind)[] Signatures =
    {
        ("Inno Setup Setup Data", PkgKind.Inno),
        ("InnoSetupLdr", PkgKind.Inno),
        ("Inno Setup", PkgKind.Inno),
        ("Nullsoft Install System", PkgKind.Nsis),
        ("NullsoftInst", PkgKind.Nsis),
        ("Squirrel", PkgKind.Squirrel),
        ("InstallShield", PkgKind.InstallShield),
        ("Windows Installer XML", PkgKind.Burn),
        ("7-Zip SFX", PkgKind.Sfx),
        ("WinRAR SFX", PkgKind.Sfx)
    };

    private static readonly string[] StoreExt = { ".msix", ".appx", ".msixbundle", ".appxbundle" };

    public static InstallPackage Analyse(string path)
    {
        var size = 0L;
        try { size = new FileInfo(path).Length; } catch { }

        var ext = System.IO.Path.GetExtension(path);
        if (StoreExt.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            return new InstallPackage
            {
                Path = path,
                Kind = PkgKind.StorePackage,
                KindText = "商店应用包",
                Size = size,
                Note = "MSIX / APPX 只能装进 WindowsApps，安装位置由「系统优化 → 商店应用的安装位置」决定，单个包无法改盘。"
            };
        }

        var name = "";
        var pub = "";
        var ver = "";
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            name = (info.ProductName ?? "").Trim();
            pub = (info.CompanyName ?? "").Trim();
            ver = (info.ProductVersion ?? info.FileVersion ?? "").Trim();
        }
        catch { }

        // MSI 走属性表：能拿到真正的 ProductName，以及安装根目录属性叫什么
        if (ext.Equals(".msi", StringComparison.OrdinalIgnoreCase))
        {
            var props = ReadMsiProperties(path);
            if (props.TryGetValue("ProductName", out var mn) && mn.Length > 0) name = mn;
            if (props.TryGetValue("Manufacturer", out var mp) && mp.Length > 0) pub = mp;
            if (props.TryGetValue("ProductVersion", out var mv) && mv.Length > 0) ver = mv;

            // 优先用包自己定义的安装目录属性；没有的话用标准属性 TARGETDIR 兜底 ——
            // TARGETDIR 不在 Property 表里也始终存在，但不少包的 Directory 表根本不用它，
            // 所以这里如实分成「有把握」和「只能试试」两档，别让用户以为一定能改。
            var explicitProp = new[] { "INSTALLDIR", "APPLICATIONFOLDER", "INSTALLLOCATION" }
                .FirstOrDefault(p => props.ContainsKey(p)) ?? "";
            var dirProp = explicitProp.Length > 0 ? explicitProp : "TARGETDIR";

            var defDir = explicitProp.Length > 0 && props.TryGetValue(explicitProp, out var dv) ? NormalizeDir(dv) : "";

            return new InstallPackage
            {
                Path = path,
                Kind = PkgKind.Msi,
                KindText = "MSI 安装包",
                ProductName = name,
                Publisher = pub,
                Version = ver,
                Size = size,
                MsiDirProperty = dirProp,
                DefaultDir = defDir,
                Note = explicitProp.Length > 0
                    ? $"可用 {dirProp}= 改安装目录；部分包的自定义动作会忽略它，没改成功就用「目录联接」方式。"
                    : "这个 MSI 没有专门的安装目录属性，只能试标准的 TARGETDIR；不少包不理会它，装完不在目标盘就改用「目录联接」。"
            };
        }

        var stamps = ReadStamps(path);
        var kind = PkgKind.Unknown;
        var ver2 = "";
        foreach (var (sig, k) in Signatures)
        {
            if (stamps.IndexOf(sig, StringComparison.OrdinalIgnoreCase) < 0) continue;
            kind = k;
            if (k == PkgKind.Inno)
            {
                var m = Regex.Match(stamps, @"Inno Setup Setup Data \((\d+\.\d+[\.\d]*)[^)]*\)");
                if (m.Success) ver2 = m.Groups[1].Value;
            }
            break;
        }

        // 文件名是 Setup.exe 且带 Squirrel 标记 → 是 Electron 应用的自更新安装器，
        // 它固定写 %LOCALAPPDATA%，连 /D 都不认，别让用户白试
        if (kind == PkgKind.Squirrel)
        {
            return new InstallPackage
            {
                Path = path,
                Kind = PkgKind.Squirrel,
                KindText = "Squirrel 安装器",
                ProductName = name,
                Publisher = pub,
                Version = ver,
                Size = size,
                Note = "Electron 应用的 Squirrel 安装器固定装到 %LOCALAPPDATA%，不接受任何目录参数。要换盘只能用「目录联接」。"
            };
        }

        var (kindText, note) = kind switch
        {
            PkgKind.Inno => ("Inno Setup" + (ver2.Length > 0 ? " " + ver2 : ""),
                "支持 /DIR=\"路径\" 指定安装目录，安装界面里的目录会预填成你选的盘。"),
            PkgKind.Nsis => ("NSIS",
                "支持 /D=路径 指定安装目录（必须是最后一个参数、不能加引号）。少数包把目录写死在脚本里，这种会忽略参数。"),
            PkgKind.InstallShield => ("InstallShield",
                "命令行只能通过 /v\"INSTALLDIR=...\" 传参，成功率一般；装完没生效就用「目录联接」。"),
            PkgKind.Burn => ("WiX Burn 引导器",
                "安装位置由内部子包各自决定，外层引导器无法统一改；装完若在 C 盘，用「目录联接」补救。"),
            PkgKind.Sfx => ("自解压包",
                "自解压包只负责解压，装到哪取决于解出来的东西；用「目录联接」更稳。"),
            _ => ("未识别的安装器",
                "认不出安装器类型，无法安全地传参。只能用「目录联接」把目标目录提前指向其它盘。")
        };

        return new InstallPackage
        {
            Path = path,
            Kind = kind,
            KindText = kindText,
            ProductName = name,
            Publisher = pub,
            Version = ver,
            Size = size,
            Note = note
        };
    }

    /// <summary>
    /// 生成启动参数。target 为空的 MSI 不加 INSTALLDIR（等于按默认装）。
    /// NSIS 的 /D 必须原样贴在最后，这里不加引号 —— 这是它独有的语法，
    /// 加了引号会被当成目录名的一部分（社区里最常见的踩坑）。
    /// </summary>
    public static string BuildArgs(InstallPackage pkg, string target, bool showUi = false)
    {
        var dir = target.TrimEnd('\\');
        return pkg.Kind switch
        {
            PkgKind.Inno => $"/DIR=\"{dir}\"",
            PkgKind.Nsis => $"/D={dir}",
            PkgKind.Msi => MsiArgs(pkg, dir, showUi),
            _ => ""
        };
    }

    private static string MsiArgs(InstallPackage pkg, string dir, bool showUi)
    {
        var prop = pkg.MsiDirProperty.Length > 0 ? pkg.MsiDirProperty : "INSTALLDIR";
        var assign = dir.Length > 0 ? $" {prop}=\"{dir}\"" : "";
        // /qb 只显示进度条：MSI 的向导基本不给改目录，弹出来也点不到想要的地方。
        // 需要看完整界面时由参数打开 /qn 之外的默认 UI。
        var ui = showUi ? "" : " /qb";
        return assign.Length > 0 ? $"{assign}{ui}" : ui.Trim();
    }

    /// <summary>启动命令（可直接显示给用户核对）。</summary>
    public static (string file, string args) BuildCommand(InstallPackage pkg, string target, bool showUi = false)
    {
        if (pkg.Kind == PkgKind.Msi)
            return ("msiexec.exe", $"/i \"{pkg.Path}\"" + BuildArgs(pkg, target, showUi));

        return (pkg.Path, BuildArgs(pkg, target, showUi));
    }

    /// <summary>可选目标盘：固定磁盘，按剩余空间降序。光驱/U 盘不列。</summary>
    public static List<DriveInfo> FixedDrives()
    {
        var list = new List<DriveInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    list.Add(d);
                }
                catch { }
            }
        }
        catch (Exception ex) { Log.Error("installer.drives", "GetDrives", "枚举磁盘", ex); }

        return list.OrderByDescending(d => Free(d)).ToList();
    }

    public static long Free(DriveInfo d)
    {
        try { return d.AvailableFreeSpace; } catch { return 0; }
    }

    public static long Total(DriveInfo d)
    {
        try { return d.TotalSize; } catch { return 0; }
    }

    /// <summary>
    /// 建议目标目录：优先 D 盘（用户诉求就是「装到 D」），没有 D 就挑非系统盘里剩余最大的。
    /// 盘上统一放 Program Files 子目录，和系统盘的目录习惯保持一致，找起来不费劲。
    /// </summary>
    public static string SuggestDir(string product, List<DriveInfo> drives)
    {
        var root = "C";
        var d = drives.FirstOrDefault(x => string.Equals(Root(x), "D", StringComparison.OrdinalIgnoreCase));
        var pick = d ?? drives
            .Where(x => !string.Equals(Root(x), RootOf(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(Free)
            .FirstOrDefault();

        if (pick != null) root = Root(pick);
        return $@"{root}:\Program Files\{Clean(product)}";
    }

    private static string RootOf(string path) => path.Length > 1 ? path.Substring(0, 1).ToUpperInvariant() : "C";

    private static string Root(DriveInfo d) => d.Name.TrimEnd('\\', ':');

    /// <summary>产品名 → 能当目录名的形式：去非法字符、压空格、挡掉空结果。</summary>
    public static string Clean(string name)
    {
        var bad = System.IO.Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in (name ?? ""))
            sb.Append(bad.Contains(c) ? ' ' : c);

        var s = Regex.Replace(sb.ToString(), @"\s+", " ").Trim().TrimEnd('.');
        if (s.Length == 0) s = "App";
        if (s.Length > 60) s = s.Substring(0, 60).Trim();
        return s;
    }

    /// <summary>注册表 / MSI 里的目录值可能带引号与尾部反斜杠，统一成干净路径。</summary>
    private static string NormalizeDir(string? raw)
    {
        var s = (raw ?? "").Trim().Trim('"').TrimEnd('\\');
        if (s.Length == 0) return "";
        // [ProgramFilesFolder] 这类 MSI 属性占位符没法直接当路径用
        if (s.Contains('[') || s.Contains(']')) return "";
        return s;
    }

    // ---------------- 特征串采样 ----------------

    /// <summary>
    /// 采样读文件：头 1 MB（PE 头与资源名）+ 尾 8 MB（附加数据段，Inno/NSIS 的真正标记在这里）
    /// + 中间 1 MB（部分打包器把清单放中段）。整文件读进来再 IndexOf 对几百 MB 的包不现实。
    /// 用 Latin1 解码：一个字节对一个字符，不会因为 UTF-8 断字而破坏 ASCII 标记。
    /// </summary>
    private static string ReadStamps(string path)
    {
        var sb = new StringBuilder();
        try
        {
            using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var len = fs.Length;
            AppendRange(fs, 0, Math.Min(1L << 20, len), sb);

            var tail = Math.Min(8L << 20, len);
            if (tail > 0) AppendRange(fs, len - tail, tail, sb);

            if (len > 12L << 20) AppendRange(fs, len / 2, 1L << 20, sb);
        }
        catch (Exception ex)
        {
            Log.Error("installer.scan", path, "读取安装包特征", ex);
        }
        return sb.ToString();
    }

    private static void AppendRange(FileStream fs, long offset, long count, StringBuilder sb)
    {
        if (count <= 0) return;
        var buf = new byte[count];
        fs.Seek(offset, SeekOrigin.Begin);

        int read = 0;
        while (read < count)
        {
            var n = fs.Read(buf, read, (int)(count - read));
            if (n <= 0) break;
            read += n;
        }
        if (read == 0) return;

        sb.Append(Encoding.Latin1.GetString(buf, 0, read));
    }

    // ---------------- MSI 属性表 ----------------

    /// <summary>
    /// 用 Windows Installer 的 COM 对象读 Property 表。不用 P/Invoke msi.dll：
    /// msi.dll 的接口要先 OpenDatabase 再 OpenView 再 Fetch，参数结构多、手写容易错；
    /// COM 这条路是微软官方支持的只读方式，缺了它（极少数精简系统）就返回空表，由调用方降级。
    /// </summary>
    public static Dictionary<string, string> ReadMsiProperties(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        object? inst = null;
        try
        {
            var t = Type.GetTypeFromProgID("WindowsInstaller.Installer");
            if (t == null)
            {
                Log.Warn("installer.msi", path, "读取 MSI 属性", "skip", "WindowsInstaller COM 不可用");
                return map;
            }

            inst = Activator.CreateInstance(t);
            if (inst == null) return map;

            dynamic d = inst;
            // 0 = msiOpenDatabaseModeReadOnly
            dynamic db = d.OpenDatabase(path, 0);
            dynamic view = db.OpenView("SELECT `Property`, `Value` FROM `Property`");
            view.Execute(null);

            while (true)
            {
                dynamic rec = view.Fetch();
                if (rec == null) break;
                try
                {
                    var k = (rec.StringData(1) as string ?? "").Trim();
                    var v = (rec.StringData(2) as string ?? "").Trim();
                    if (k.Length > 0) map[k] = v;
                }
                finally
                {
                    try { System.Runtime.InteropServices.Marshal.ReleaseComObject(rec); } catch { }
                }
            }

            Log.Info("installer.msi", path, "读取 MSI 属性", $"props={map.Count}");
        }
        catch (Exception ex)
        {
            Log.Warn("installer.msi", path, "读取 MSI 属性", "fail", ex.Message);
        }
        finally
        {
            if (inst != null)
            {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(inst); } catch { }
            }
        }
        return map;
    }
}
