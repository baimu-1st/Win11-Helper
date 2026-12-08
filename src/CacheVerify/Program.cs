using System.Diagnostics;
using System.IO;
using System.Text;
using ThumbWarm.Core;

namespace CacheVerify;

// 验证预热是否真的让系统缩略图缓存命中：
// 取一批文件，先记录首次生成耗时（冷），
// 再清空 Explorer 内存缓存的干扰因素，重复请求看是否显著变快。
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var dir = args.Length > 0 ? args[0] : @"C:\Windows\Web\Wallpaper";
        dir = WarmEngine.NormalizeRoot(dir);

        var files = WarmEngine.EnumerateFiles(dir, CancellationToken.None);
        Console.WriteLine($"目录: {dir}");
        Console.WriteLine($"文件: {files.Count} 个");
        Console.WriteLine();

        // 用全新的 AppState 强制走真实生成路径
        var state = new AppState();
        var engine = new WarmEngine();

        Console.WriteLine("[第一次] 预热（应真实调用系统生成缩略图）");
        var sw1 = Stopwatch.StartNew();
        var r1 = engine.RunAsync(new[] { dir }, 8, 256, state,
            new Progress<WarmProgress>(_ => { }), _ => { }, CancellationToken.None)
            .GetAwaiter().GetResult();
        sw1.Stop();
        Console.WriteLine($"  完成 {r1.Done} / 跳过 {r1.Skipped} / 失败 {r1.Failed}");
        Console.WriteLine($"  耗时 {sw1.ElapsedMilliseconds} ms, {r1.FilesPerSecond:F1} 文件/秒");

        Console.WriteLine();
        Console.WriteLine("[第二次] 立刻重跑（增量应全部跳过，不调用 API）");
        var engine2 = new WarmEngine();
        var sw2 = Stopwatch.StartNew();
        var r2 = engine2.RunAsync(new[] { dir }, 8, 256, state,
            new Progress<WarmProgress>(_ => { }), _ => { }, CancellationToken.None)
            .GetAwaiter().GetResult();
        sw2.Stop();
        Console.WriteLine($"  完成 {r2.Done} / 跳过 {r2.Skipped} / 失败 {r2.Failed}");
        Console.WriteLine($"  耗时 {sw2.ElapsedMilliseconds} ms");
        Console.WriteLine($"  -> 增量使重跑时间缩短 {(sw1.ElapsedMilliseconds / Math.Max(1.0, sw2.ElapsedMilliseconds)):F1} 倍");

        Console.WriteLine();
        Console.WriteLine("[第三次] 逐文件直接取缩略图，测量缓存命中后的延迟");
        var samples = files.Take(10).ToList();
        long totalMs = 0;
        int ok = 0;
        foreach (var f in samples)
        {
            var sw = Stopwatch.StartNew();
            var bmp = ShellThumbnail.GetThumbnail(f, 256);
            sw.Stop();
            if (bmp != null) { ok++; totalMs += sw.ElapsedMilliseconds; }
        }
        Console.WriteLine($"  成功 {ok}/{samples.Count}，平均 {totalMs / Math.Max(1, ok)} ms/张");
        Console.WriteLine(ok == samples.Count && totalMs / Math.Max(1, ok) < 30
            ? "  结论：命中缓存，延迟极低"
            : "  结论：延迟偏高，可能未命中缓存");

        Console.WriteLine();
        Console.WriteLine("[缓存文件] 系统 thumbcache 实际大小:");
        var cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Windows", "Explorer");
        if (Directory.Exists(cacheDir))
        {
            long total = 0;
            foreach (var f in Directory.GetFiles(cacheDir, "thumbcache_*.db"))
            {
                var fi = new FileInfo(f);
                total += fi.Length;
                Console.WriteLine($"  {fi.Name,-24} {fi.Length / 1024.0 / 1024.0:F1} MB");
            }
            Console.WriteLine($"  合计 {total / 1024.0 / 1024.0:F1} MB");
        }
    }
}
