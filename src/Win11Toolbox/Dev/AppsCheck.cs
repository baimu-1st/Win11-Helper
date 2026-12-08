#if DEBUG
using System.IO;
using System.Text;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 开发期诊断：把「已装软件」的清点结果摊平成文本，用来核对判据是否可靠
/// （--apps 只读清点；--apps-size &lt;关键词&gt; 顺带量一次目录占用）。
///
/// 为什么要这个：界面里折叠了系统软件，肉眼只能看到用户应用那一层；
/// 判据写错时表现是「某个程序不见了」，只看界面查不出是漏扫还是被判成系统。
/// </summary>
public static class AppsCheck
{
    public static void Run(string filter, bool measure)
    {
        var lines = new List<string>();
        void W(string s) { lines.Add(s); Console.WriteLine(s); }

        W("== 已装软件清点（只读） ==");
        W("");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        AppInventory.ScanResult data;
        try
        {
            data = AppInventory.Scan();
        }
        catch (Exception ex)
        {
            W("扫描失败：" + ex.Message);
            Save(lines);
            return;
        }
        sw.Stop();

        var c = AppInventory.SystemDriveLetter;
        var onC = data.Apps.Where(a => a.OnC).ToList();
        var offC = data.Apps.Where(a => !a.OnC && a.HasPath).ToList();
        var noPath = data.Apps.Where(a => !a.HasPath).ToList();

        W($"卸载登记项 {data.UninstallEntries} · 商店包 {data.StorePackages} · 保留 {data.Apps.Count} 条 · 耗时 {sw.ElapsedMilliseconds} ms");
        W($"C 盘 {onC.Count} 个（用户 {onC.Count(a => !a.IsSystem)} / 系统 {onC.Count(a => a.IsSystem)}） · 其它盘 {offC.Count} 个 · 路径未知 {noPath.Count} 个");
        W("");

        var pick = onC.Where(a => !a.IsSystem).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (filter.Length > 0)
            pick = pick.Where(a => a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                || a.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        var cache = AppInventory.LoadCache();
        W($"── 用户应用（{pick.Count}）──");
        foreach (var a in pick)
        {
            if (measure && a.HasPath)
            {
                var (bytes, files) = AppInventory.Measure(a.Path);
                a.Size = bytes;
                a.Files = files;
                if (bytes >= 0) cache[a.Path] = (bytes, files, DateTime.Now);
            }
            var size = a.Size >= 0 ? Sys.FormatBytes(a.Size) : "—";
            W($"{size,10} | {a.Kind} | {a.Name} {a.Version} | {a.Publisher} | {a.Path}");
        }
        if (measure) { AppInventory.SaveCache(cache); W($"(大小已写入缓存 {cache.Count} 条)"); }
        W("");

        W("── 系统软件（前 40 条，共 " + onC.Count(a => a.IsSystem) + "）──");
        foreach (var a in onC.Where(a => a.IsSystem).OrderBy(a => a.Name).Take(40))
            W($"{(a.IsFramework ? "[库]" : "    ")} {a.Kind} | {a.Name} | {a.Path}");
        W("");

        if (noPath.Count > 0)
        {
            W($"── 路径未知（前 15 条，共 {noPath.Count}）──");
            foreach (var a in noPath.Take(15)) W($"{a.Name} | {a.UninstallKey}");
            W("");
        }

        if (data.Notes.Count > 0)
        {
            W("── 备注 ──");
            foreach (var n in data.Notes) W("· " + n);
        }

        Save(lines);
    }

    private static void Save(List<string> lines)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Paths.Data, "tmp"));
            var p = Path.Combine(Paths.Data, "tmp", $"apps-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(p, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            Console.WriteLine("log: " + p);
        }
        catch (Exception ex)
        {
            Log.Error("dev.apps", "write", "写清单日志", ex);
        }
    }
}
#endif
