using System.Diagnostics;
using System.IO;
using ThumbWarm.Core;

// 并发探针：验证 StaWorkQueue 真实并行度，并验证中止/暂停响应延迟。
//
// 用法：ConcProbe <目录> [并发数]
// 输出：各线程处理计数、总吞吐、中止响应耗时。

var dir = args.Length > 0 ? args[0] : @"C:\Windows\Web\Wallpaper";
var workers = args.Length > 1 && int.TryParse(args[1], out var w) ? w : 8;
var repeat = args.Length > 2 && int.TryParse(args[2], out var rp) ? Math.Max(1, rp) : 1;

// 收集待处理文件
var files = new List<string>();
foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
{
    var ext = Path.GetExtension(f).ToLowerInvariant();
    if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".tif" or ".webp" or ".mp4")
        files.Add(f);
}

// 重复 repeat 轮以放大样本量（缩略图有缓存，第二轮起主要测缓存命中路径）
var probe = new List<string>();
for (int k = 0; k < repeat; k++) probe.AddRange(files);

Console.WriteLine($"目录: {dir}");
Console.WriteLine($"文件数: {files.Count} x {repeat} 轮 = {probe.Count}, 请求并发: {workers}");
Console.WriteLine($"CPU 核数: {Environment.ProcessorCount}");
Console.WriteLine(new string('-', 60));

if (files.Count == 0)
{
    Console.WriteLine("该目录没有可测文件。");
    return;
}

// ---------- 测试 1：真实并行度 ----------
// 给每个任务记录执行线程 ID，统计各线程处理数量。
// 若只有 1 个线程有计数，说明实际是串行。
var perThread = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
var perThreadFirstSeen = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
int done = 0;

var sw = Stopwatch.StartNew();
using (var queue = new StaWorkQueue(workers))
{
    var tasks = new List<Task>(probe.Count);
    foreach (var f in probe)
    {
        var captured = f;
        tasks.Add(queue.EnqueueAsync(() =>
        {
            int tid = Environment.CurrentManagedThreadId;
            perThread.AddOrUpdate(tid, 1, (_, v) => v + 1);
            perThreadFirstSeen.TryAdd(tid, Stopwatch.GetTimestamp());

            var thumb = ShellThumbnail.GetThumbnail(captured, 256);
            if (thumb != null) Interlocked.Increment(ref done);
        }));
    }
    await Task.WhenAll(tasks);
}
sw.Stop();

Console.WriteLine($"[测试1 并行度] 耗时 {sw.ElapsedMilliseconds} ms, 成功 {done}/{probe.Count}");
Console.WriteLine($"  实际参与线程数: {perThread.Count} (请求 {workers})");
Console.WriteLine($"  吞吐: {done / Math.Max(0.001, sw.Elapsed.TotalSeconds):F0} /s");
foreach (var kv in perThread.OrderByDescending(x => x.Value).Take(6))
    Console.WriteLine($"    Thread {kv.Key,3}: {kv.Value,6} 项");
Console.WriteLine($"    ... 共 {perThread.Count} 个线程");
Console.WriteLine(new string('-', 60));

// ---------- 测试 2：中止响应延迟 ----------
// 投 200 个任务，跑起来后立刻置中止标志，测多久真正停下。
var big = new List<string>();
while (big.Count < 200) big.AddRange(files);
big = big.Take(200).ToList();

var cts = new CancellationTokenSource();
int executedAfterAbort = 0;
var abortFlag = new ManualResetEventSlim(false);

using (var queue = new StaWorkQueue(workers))
{
    int batchSize = Math.Max(1, workers * 2);
    var sw2 = Stopwatch.StartNew();

    for (int start = 0; start < big.Count; start += batchSize)
    {
        if (abortFlag.IsSet) break;
        int end = Math.Min(start + batchSize, big.Count);
        var batch = new List<Task>(end - start);

        for (int i = start; i < end; i++)
        {
            var captured = big[i];
            batch.Add(queue.EnqueueAsync(() =>
            {
                if (abortFlag.IsSet) { Interlocked.Increment(ref executedAfterAbort); return; }
                ShellThumbnail.GetThumbnail(captured, 256);
            }));
        }

        // 前两批跑完后触发中止
        if (start >= batchSize * 2 && !abortFlag.IsSet)
            abortFlag.Set();

        await Task.WhenAll(batch);
    }
    sw2.Stop();
    Console.WriteLine($"[测试2 中止响应] 中止在批次 2 触发，总耗时 {sw2.ElapsedMilliseconds} ms");
    Console.WriteLine($"  中止后仍执行的任务数: {executedAfterAbort} (应为 0)");
}

Console.WriteLine(new string('-', 60));
Console.WriteLine("探针结束。");
