using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace ThumbWarm.Core;

public class WarmProgress
{
    public int Total { get; set; }
    public int Done { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public string CurrentFile { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
    public double FilesPerSecond => Elapsed.TotalSeconds > 0 ? Done / Elapsed.TotalSeconds : 0;

    /// <summary>
    /// 进度百分比。只按「已处理 / 待处理」计算，不含 Skipped ——
    /// 之前把 Skipped 一开始就加进去，导致增量重跑时进度条直接从 90% 起步、
    /// 看起来像没在工作。
    /// </summary>
    public int Percent
    {
        get
        {
            int todo = Total - Skipped;
            if (todo <= 0) return 100;
            int processed = Done + Failed;
            return Math.Clamp(processed * 100 / todo, 0, 100);
        }
    }
}

public class FailureItem
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>单个文件的处理结果</summary>
public class ItemOutcome
{
    public bool Success { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>
/// 并发预热引擎。用线程池替代 Explorer 自身过低的并发度。
/// 只读访问源文件，不修改、不移动、不删除任何素材。
/// </summary>
public class WarmEngine
{
    public static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif",
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".raf", ".rw2", ".orf", ".pef", ".srw"
    };

    public static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".avi", ".mkv", ".wmv", ".m4v", ".mpg", ".mpeg", ".flv", ".webm"
    };

    /// <summary>默认排除：系统目录、隐藏目录、开发产物目录</summary>
    private static readonly string[] ExcludeDirNames =
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        ".git",
        "node_modules",
        ".vs",
        "bin",
        "obj"
    };

    private volatile bool _pause;
    private volatile bool _abort;

    public ConcurrentBag<FailureItem> Failures { get; } = new();

    public void Pause() => _pause = true;
    public void Resume() => _pause = false;
    public void Abort() => _abort = true;

    public static bool IsSupported(string path)
    {
        var ext = Path.GetExtension(path);
        return ImageExts.Contains(ext) || VideoExts.Contains(ext);
    }

    /// <summary>把根路径规范化为反斜杠并折叠重复分隔符。</summary>
    public static string NormalizeRoot(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;

        var s = path.Replace('/', '\\');
        bool unc = s.StartsWith("\\\\");

        var sb = new System.Text.StringBuilder(s.Length);
        bool prevSep = false;
        foreach (var c in s)
        {
            if (c == '\\')
            {
                if (prevSep) continue;
                prevSep = true;
            }
            else prevSep = false;
            sb.Append(c);
        }

        var result = sb.ToString();
        if (unc && !result.StartsWith("\\\\"))
            result = "\\" + result;

        return result;
    }

    /// <summary>
    /// 根据硬件配置与当前运行状态给出建议并发数。
    ///
    /// 实测数据（400 文件样本，本机 20 核，Shell 缩略图 API）：
    ///   并发 1 → 361/s，2 → 567/s，4 → 820/s，8 → 1014/s，16 → 936/s
    /// 收益在 8 之后开始回落 —— Shell 内部存在全局锁，线程再多也只是排队。
    /// 因此建议值上限设为 8，而不是按核数线性放大。
    /// </summary>
    public static (int suggested, string reason) SuggestConcurrency()
    {
        int cores = Environment.ProcessorCount;

        // 基准：核数的一半，钳制在 [2, 8] —— 8 是实测收益拐点
        int baseSuggest = Math.Clamp(cores / 2, 2, 8);

        // 读取当前 CPU 占用（采样 200ms）
        double cpuUsage = GetCpuUsage();
        string reason;

        int suggested;
        if (cpuUsage < 0.25)
        {
            suggested = baseSuggest;
            reason = $"CPU 空闲（{cpuUsage:P0}），可用满建议值";
        }
        else if (cpuUsage < 0.5)
        {
            suggested = Math.Max(2, baseSuggest * 3 / 4);
            reason = $"CPU 轻度占用（{cpuUsage:P0}），建议略降";
        }
        else if (cpuUsage < 0.75)
        {
            suggested = Math.Max(2, baseSuggest / 2);
            reason = $"CPU 中度占用（{cpuUsage:P0}），建议减半";
        }
        else
        {
            suggested = 2;
            reason = $"CPU 高占用（{cpuUsage:P0}），建议最小并发";
        }

        return (suggested, reason);
    }

    private static double GetCpuUsage()
    {
        try
        {
            using var c = new PerformanceCounter("Processor", "% Processor Time", "_Total");
            c.NextValue();
            Thread.Sleep(200);
            return c.NextValue() / 100.0;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsExcludedDir(string dirName)
    {
        foreach (var ex in ExcludeDirNames)
        {
            if (dirName.Equals(ex, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>递归枚举目录下的受支持文件，跳过排除目录。</summary>
    public static List<string> EnumerateFiles(string root, CancellationToken ct)
    {
        // 先规范化根路径：正斜杠会让 Directory.GetDirectories 产出
        // "C://Windows//Dir\file.png" 这类畸形路径，Shell API 会拒绝。
        root = NormalizeRoot(root);

        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (IsExcludedDir(name)) continue;

                try
                {
                    var attrs = File.GetAttributes(sub);
                    if (attrs.HasFlag(FileAttributes.Hidden)) continue;
                }
                catch { continue; }

                stack.Push(sub);
            }

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            foreach (var f in files)
            {
                if (File.GetAttributes(f).HasFlag(FileAttributes.Hidden)) continue;
                if (IsSupported(f)) result.Add(f);
            }
        }

        return result;
    }

    /// <summary>
    /// 执行预热。增量逻辑：指纹（修改时间 + 大小）未变的文件直接跳过。
    ///
    /// 并发实现要点：不用 Parallel.ForEachAsync —— 它跑在线程池（MTA）上，
    /// 而 Shell 缩略图 API 要求 STA，实测在 MTA 并发下会大面积失败。
    /// 这里改用自建的 StaWorkQueue，保证每个工作线程都是 STA 单元。
    /// </summary>
    public async Task<WarmProgress> RunAsync(
        IEnumerable<string> roots,
        int concurrency,
        int thumbSize,
        AppState state,
        IProgress<WarmProgress> progress,
        Action<FailureItem> onFailure,
        CancellationToken ct)
    {
        _pause = false;
        _abort = false;

        var allFiles = new List<string>();
        foreach (var root in roots)
        {
            if (ct.IsCancellationRequested) break;
            allFiles.AddRange(EnumerateFiles(root, ct));
        }

        var pending = new List<string>();
        int skipped = 0;

        foreach (var f in allFiles)
        {
            if (TryGetFingerprint(f, out var ticks, out var size) &&
                state.Records.TryGetValue(f.ToLowerInvariant(), out var rec) &&
                rec.Ticks == ticks && rec.Size == size)
            {
                skipped++;
            }
            else
            {
                pending.Add(f);
            }
        }

        var sw = Stopwatch.StartNew();
        var stats = new WarmProgress { Total = allFiles.Count, Skipped = skipped };
        int done = 0, failed = 0;

        // 进度上报节流器。多线程共享，必须用 Interlocked 保证只有一个线程
        // 通过节流门，否则并发写 lastReport 会导致上报互相顶掉、界面像卡住。
        long lastReportTicks = 0;

        void Report(string currentFile)
        {
            var now = DateTime.UtcNow.Ticks;
            var prev = Volatile.Read(ref lastReportTicks);
            if (now - prev < TimeSpan.TicksPerMillisecond * 100) return;
            // 抢到节流门的线程负责这一次上报
            if (Interlocked.CompareExchange(ref lastReportTicks, now, prev) != prev) return;

            stats.Done = Volatile.Read(ref done);
            stats.Failed = Volatile.Read(ref failed);
            stats.CurrentFile = currentFile;
            stats.Elapsed = sw.Elapsed;
            progress.Report(stats);
        }

        /// <summary>处理单个文件：成功返回 true，失败返回 false 并记录原因</summary>
        bool ProcessOne(string file)
        {
            var thumb = ShellThumbnail.GetThumbnail(file, thumbSize);
            if (thumb != null)
            {
                if (TryGetFingerprint(file, out var t, out var s))
                    state.Records[file.ToLowerInvariant()] = new FileRecord { Ticks = t, Size = s };
                Interlocked.Increment(ref done);
                return true;
            }
            return false;
        }

        // ---------- 第一轮：全量并发 ----------
        var retryCandidates = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();

        // 中止信号：_abort 由 UI 调用，ct 由 _cts.Cancel() 触发，两者任一都要停
        bool Stopping() => _abort || ct.IsCancellationRequested;

        /// 等待暂停解除。在工作线程之外 await，不占用 STA 工作线程。
        /// 注意：Task.Delay 传 ct 会在中止时抛 TaskCanceledException，
        /// 这里吞掉并返回 —— 调用方随后的 ShouldStop() 检查会接手退出流程。
        async Task WaitWhilePausedAsync()
        {
            while (_pause && !Stopping())
            {
                try { await Task.Delay(60, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        await RunPassAsync(
            pending, concurrency,
            onEach: file =>
            {
                if (!ProcessOne(file))
                {
                    retryCandidates[file] = 1;
                    Interlocked.Increment(ref failed);
                }
                Report(file);
            },
            shouldStop: Stopping,
            waitPaused: WaitWhilePausedAsync).ConfigureAwait(false);

        // ---------- 第二轮：失败文件低并发自动重试 ----------
        // 只有第一轮未被中止、且失败数不超过一半时才重试（超过一半大概率是系统性问题）
        if (!Stopping() && !retryCandidates.IsEmpty && retryCandidates.Count <= Math.Max(1, pending.Count / 2))
        {
            var retryList = retryCandidates.Keys.ToList();
            var retryConcurrency = Math.Max(1, Math.Min(2, concurrency / 4));

            await RunPassAsync(
                retryList, retryConcurrency,
                onEach: file =>
                {
                    if (ProcessOne(file))
                    {
                        // 重试成功：从失败计数与候选列表中扣回
                        Interlocked.Decrement(ref failed);
                        retryCandidates.TryRemove(file, out _);
                    }
                    Report(file);
                },
                shouldStop: Stopping,
                waitPaused: WaitWhilePausedAsync).ConfigureAwait(false);
        }

        // 重试后仍失败的（以及未进入重试轮的）进入最终失败列表
        foreach (var file in retryCandidates.Keys)
        {
            var item = new FailureItem { Path = file, Reason = DiagnoseReason(file) };
            Failures.Add(item);
            onFailure(item);
        }

        sw.Stop();
        stats.Done = Volatile.Read(ref done);
        stats.Failed = Volatile.Read(ref failed);
        stats.Elapsed = sw.Elapsed;
        stats.CurrentFile = "";
        progress.Report(stats);

        return stats;
    }

    /// <summary>
    /// 单轮执行：把 files 分批投递给 STA 线程池，并在「每个任务执行前」检查中止/暂停。
    ///
    /// 为什么必须这样写（v0.2.1 修复）：
    /// 之前是一次性把全部任务 EnqueueAsync 再 await WhenAll，任务体内部不检查任何标志位。
    /// 结果：任务全部排队后，暂停/中止再也无法生效 —— 用户点了按钮，程序仍在闷头跑完。
    ///
    /// 现在改为：
    ///   1. 分批入队（每批 = 工作线程数 * 2），批间检查中止；
    ///   2. 每个任务体开头检查 shouldStop，已中止则直接返回，不再调用 Shell API；
    ///   3. 暂停则任务体阻塞在 waitPaused 上（占住工作线程但不做实际工作）。
    /// 这样中止最坏只需等一个批次（≤ 2N 个文件）跑完，而非等全部文件。
    /// </summary>
    private static async Task RunPassAsync(
        List<string> files,
        int concurrency,
        Action<string> onEach,
        Func<bool> shouldStop,
        Func<Task> waitPaused)
    {
        if (files.Count == 0) return;

        int workers = Math.Max(1, concurrency);
        int batchSize = Math.Max(1, workers * 2);

        using var queue = new StaWorkQueue(workers);

        for (int start = 0; start < files.Count; start += batchSize)
        {
            if (shouldStop()) break;

            await waitPaused().ConfigureAwait(false);
            if (shouldStop()) break;

            int end = Math.Min(start + batchSize, files.Count);
            var batch = new List<Task>(end - start);

            for (int i = start; i < end; i++)
            {
                var captured = files[i];
                batch.Add(queue.EnqueueAsync(() =>
                {
                    // 关键：运行时检查。批次入队后用户才点中止的话，这一层的检查
                    // 能立刻拦住后续任务，不必等整轮结束。
                    if (shouldStop()) return;
                    onEach(captured);
                }));
            }

            // 等这一批跑完再投下一批，保证中止/暂停的响应粒度是「一批」而不是「一整轮」
            try { await Task.WhenAll(batch).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static bool TryGetFingerprint(string path, out long ticks, out long size)
    {
        ticks = 0;
        size = 0;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            ticks = fi.LastWriteTimeUtc.Ticks;
            size = fi.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>公开的失败原因诊断，供 UI 重试逻辑复用。</summary>
    public static string DiagnoseReasonPublic(string path) => DiagnoseReason(path);

    /// <summary>把失败原因归类，便于用户判断是装扩展还是文件本身有问题。</summary>
    private static string DiagnoseReason(string path)
    {
        try
        {
            if (!File.Exists(path)) return "文件不存在";

            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".heic" or ".heif") return "缺少 HEIF 图像扩展";
            if (ImageExts.Contains(ext) && !ext.StartsWith(".jpg") && !ext.StartsWith(".png")
                && ext is not ".bmp" and not ".gif" and not ".tif" and not ".tiff" and not ".webp")
                return "缺少 RAW 解码扩展";

            // 尝试打开读取，区分权限问题
            using var fs = File.OpenRead(path);
            return "系统无法解码该文件";
        }
        catch (UnauthorizedAccessException)
        {
            return "权限不足";
        }
        catch (IOException)
        {
            return "文件被占用或读取失败";
        }
        catch
        {
            return "未知原因";
        }
    }
}
