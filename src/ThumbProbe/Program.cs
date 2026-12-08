using System.Diagnostics;
using System.IO;
using System.Text;
using ThumbWarm.Core;

// 验证工具：在真实目录上测试 IShellItemImageFactory 缩略图生成与并发预热
// 用法: ThumbProbe.exe <目录> [并发数]

var target = args.Length > 0 ? args[0] : @"C:\Windows\Web\Wallpaper";
var conc = args.Length > 1 && int.TryParse(args[1], out var c) ? c : 8;

Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine($"目标目录: {target}");
Console.WriteLine($"并发数:   {conc}");
Console.WriteLine($"CPU 核数: {Environment.ProcessorCount}");
Console.WriteLine(new string('-', 70));

if (!Directory.Exists(target))
{
    Console.WriteLine("目录不存在。");
    return 1;
}

var files = WarmEngine.EnumerateFiles(target, CancellationToken.None);
Console.WriteLine($"扫描到受支持文件: {files.Count} 个");
if (files.Count == 0) { Console.WriteLine("无文件可处理。"); return 0; }

foreach (var ext in files.GroupBy(f => Path.GetExtension(f).ToLowerInvariant())
                         .OrderByDescending(g => g.Count()).Take(8))
    Console.WriteLine($"  {ext.Key,-8} {ext.Count()}");

Console.WriteLine(new string('-', 70));

// 单文件计时，测单次 GetImage 成本
var sample = files.First();
var swOne = Stopwatch.StartNew();
var t1 = ShellThumbnail.GetThumbnail(sample, 256);
swOne.Stop();
Console.WriteLine($"[单文件] {(t1 != null ? "成功" : "失败")}  {swOne.ElapsedMilliseconds} ms  ({t1?.PixelWidth}x{t1?.PixelHeight})");
Console.WriteLine($"         {Path.GetFileName(sample)}");

// 冷/热对比：同一文件再取一次
var swTwo = Stopwatch.StartNew();
var t2 = ShellThumbnail.GetThumbnail(sample, 256);
swTwo.Stop();
Console.WriteLine($"[再取一次] {(t2 != null ? "成功" : "失败")}  {swTwo.ElapsedMilliseconds} ms");

Console.WriteLine(new string('-', 70));

// 全量并发预热
var state = new AppState();
var engine = new WarmEngine();
var sw = Stopwatch.StartNew();
int lastPct = -1;

var result = await engine.RunAsync(
    new[] { target },
    conc,
    256,
    state,
    new Progress<WarmProgress>(p =>
    {
        if (p.Percent != lastPct && p.Percent % 10 == 0)
        {
            lastPct = p.Percent;
            Console.WriteLine($"  {p.Percent,3}%  完成 {p.Done}  失败 {p.Failed}  {p.FilesPerSecond:F1}/s  {p.Elapsed:mm\\:ss}");
        }
    }),
    _ => { },
    CancellationToken.None);

sw.Stop();
Console.WriteLine(new string('-', 70));
Console.WriteLine($"预热完成");
Console.WriteLine($"  完成: {result.Done}");
Console.WriteLine($"  跳过: {result.Skipped}");
Console.WriteLine($"  失败: {result.Failed}");
Console.WriteLine($"  耗时: {result.Elapsed:mm\\:ss\\.fff}  (墙钟 {sw.Elapsed:mm\\:ss\\.fff})");
Console.WriteLine($"  速度: {result.FilesPerSecond:F1} 文件/秒");
Console.WriteLine($"  记录: {state.Records.Count} 项");

if (!engine.Failures.IsEmpty)
{
    Console.WriteLine();
    Console.WriteLine("失败明细:");
    foreach (var f in engine.Failures.Take(10))
        Console.WriteLine($"  [{f.Reason}] {f.Path}");
}

// 增量验证：立即重跑，应全部跳过
Console.WriteLine(new string('-', 70));
Console.WriteLine("增量验证（立刻重跑同一目录）:");
var engine2 = new WarmEngine();
var r2 = await engine2.RunAsync(new[] { target }, conc, 256, state,
    new Progress<WarmProgress>(_ => { }), _ => { }, CancellationToken.None);
Console.WriteLine($"  完成 {r2.Done} / 跳过 {r2.Skipped} / 失败 {r2.Failed} —— 预期完成 0、跳过 {files.Count}");

return 0;
