using System.Diagnostics;
using ThumbWarm.Core;
namespace ConcurrencyCheck;
internal static class P
{
    [STAThread]
    private static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var root = @"C:/Windows/Web/Wallpaper";
        var files = WarmEngine.EnumerateFiles(root, CancellationToken.None);
        Console.WriteLine($"测试文件: {files.Count} 个");
        Console.WriteLine($"主线程单元: {Thread.CurrentThread.GetApartmentState()}");
        Console.WriteLine();

        // Parallel.ForEachAsync 的并发行为（线程池 = MTA）
        var state = new AppState();
        var engine = new WarmEngine();
        var sw = Stopwatch.StartNew();
        var r = engine.RunAsync(new[] { root }, 8, 256, state,
            new Progress<WarmProgress>(_ => { }), _ => { }, CancellationToken.None)
            .GetAwaiter().GetResult();
        sw.Stop();
        Console.WriteLine($"[Parallel.ForEachAsync 并发8] 完成 {r.Done} 跳过 {r.Skipped} 失败 {r.Failed}, {sw.ElapsedMilliseconds} ms");

        if (!engine.Failures.IsEmpty)
            foreach (var f in engine.Failures.Take(3))
                Console.WriteLine($"  失败: [{f.Reason}] {f.Path}");
    }
}
