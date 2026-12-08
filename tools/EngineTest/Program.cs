using System.Diagnostics;
using System.IO;
using ThumbWarm.Core;

// 端到端验证 WarmEngine 的暂停 / 中止响应。
//
// 验证点：
//   A. 中止：对大批文件发起预热，短时间后调用 Abort()，测量多久返回，
//      并确认返回后 Done 计数不再增长（说明真的停了）。
//   B. 暂停：调用 Pause() 后确认 Done 计数冻结；Resume() 后恢复增长。
//
// 用法：EngineTest <目录> [并发数]

var dir = args.Length > 0 ? args[0] : @"C:\Windows\Web\Wallpaper";
var conc = args.Length > 1 && int.TryParse(args[1], out var c) ? c : 8;

var outFile = Path.Combine(AppContext.BaseDirectory, "engine_test_result.txt");
var log = new List<string>();
void L(string s) { log.Add(s); Console.WriteLine(s); }

var files = WarmEngine.EnumerateFiles(dir, CancellationToken.None);
L($"目录: {dir}");
L($"枚举到文件: {files.Count}, 并发: {conc}");
L(new string('-', 60));

if (files.Count < 20) { L("文件太少，无法测试。"); File.WriteAllLines(outFile, log); return; }

// ---------------- A. 中止响应 ----------------
L("[A] 中止响应测试");
{
    var engine = new WarmEngine();
    var state = new AppState();
    var cts = new CancellationTokenSource();

    int lastSeen = 0;
    var progressCount = 0;
    var progress = new Progress<WarmProgress>(p =>
    {
        Interlocked.Increment(ref progressCount);
        Volatile.Write(ref lastSeen, p.Done + p.Failed);
    });

    var sw = Stopwatch.StartNew();
    var task = engine.RunAsync(new[] { dir }, conc, 256, state, progress,
        _ => { }, cts.Token);

    // 跑到有一点进度后触发中止
    int waited = 0;
    while (Volatile.Read(ref lastSeen) < 5 && waited < 3000)
    {
        Thread.Sleep(50);
        waited += 50;
    }

    var abortStart = Stopwatch.StartNew();
    engine.Abort();
    cts.Cancel();

    bool finished;
    try
    {
        finished = task.Wait(TimeSpan.FromSeconds(30));
    }
    catch (AggregateException)
    {
        finished = true;
    }
    abortStart.Stop();

    // 检查是否抛出了异常（中止场景不该抛到调用方）
    string failInfo = "无异常";
    if (task.IsFaulted && task.Exception != null)
        failInfo = string.Join(" | ", task.Exception.InnerExceptions.Select(e => e.GetType().Name + ": " + e.Message));
    else if (task.IsCanceled)
        failInfo = "TaskCanceled（已取消状态，非异常）";

    var doneAtAbort = Volatile.Read(ref lastSeen);
    Thread.Sleep(500);
    var doneAfter = Volatile.Read(ref lastSeen);

    L($"  中止前已完成: {doneAtAbort}");
    L($"  Abort() 到 RunAsync 返回: {abortStart.ElapsedMilliseconds} ms");
    L($"  RunAsync 是否已返回: {finished}");
    L($"  返回后 500ms 再采样: {doneAfter} (应与中止时接近，证明真的停了)");
    L($"  最终任务状态: {(finished ? (task.IsCompletedSuccessfully ? "正常结束" : task.IsFaulted ? "异常" : "取消") : "仍未返回 ✗")}");
    L($"  异常详情: {failInfo}");
    L($"  进度回调次数: {progressCount}");
}

L(new string('-', 60));

// ---------------- B. 暂停 / 继续 ----------------
L("[B] 暂停 / 继续测试");
{
    var engine = new WarmEngine();
    var state = new AppState();
    var cts = new CancellationTokenSource();

    int lastSeen = 0;
    var progress = new Progress<WarmProgress>(p => Volatile.Write(ref lastSeen, p.Done + p.Failed));

    var task = engine.RunAsync(new[] { dir }, conc, 256, state, progress,
        _ => { }, cts.Token);

    // 等有进度
    int waited = 0;
    while (Volatile.Read(ref lastSeen) < 3 && waited < 3000) { Thread.Sleep(50); waited += 50; }

    engine.Pause();
    Thread.Sleep(300);
    int atPause = Volatile.Read(ref lastSeen);
    Thread.Sleep(700);
    int afterPauseWait = Volatile.Read(ref lastSeen);

    L($"  暂停时已完成: {atPause}");
    L($"  暂停后等 700ms: {afterPauseWait} (增量 {afterPauseWait - atPause}，应接近 0)");

    engine.Resume();
    Thread.Sleep(700);
    int afterResume = Volatile.Read(ref lastSeen);
    L($"  继续后等 700ms: {afterResume} (增量 {afterResume - atPause}，应 > 0)");

    // 收尾
    engine.Abort();
    cts.Cancel();
    try { task.Wait(TimeSpan.FromSeconds(20)); } catch { }
    L("  收尾完成");
}

L(new string('-', 60));
L("测试结束。");

File.WriteAllLines(outFile, log);
