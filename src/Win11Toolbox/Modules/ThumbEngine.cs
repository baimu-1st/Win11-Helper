using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

public sealed class ThumbRec
{
    public long Ticks { get; set; }
    public long Size { get; set; }
}

/// <summary>增量记录：完整路径 + 修改时间 + 文件大小，未变更跳过（需求 6.1）。</summary>
public sealed class ThumbRecordStore
{
    public Dictionary<string, ThumbRec> Files { get; set; } = new();

    public static ThumbRecordStore Load()
    {
        var store = new ThumbRecordStore();
        try
        {
            var text = SecureStore.LoadText(Paths.ThumbRecord, out var error);
            if (text == null)
            {
                if (error != null) Log.Warn("thumb.record", Paths.Relative(Paths.ThumbRecord), "记录文件损坏，重建", "reset", error);
                return store;
            }
            var loaded = JsonSerializer.Deserialize<ThumbRecordStore>(text);
            if (loaded?.Files != null) store = loaded;
        }
        catch (Exception ex)
        {
            Log.Error("thumb.record", Paths.Relative(Paths.ThumbRecord), "加载增量记录", ex);
        }
        return store;
    }

    public void Save()
    {
        try
        {
            var text = JsonSerializer.Serialize(this);
            if (!SecureStore.SaveText(Paths.ThumbRecord, text, out var error))
                Log.Error("thumb.record", Paths.Relative(Paths.ThumbRecord), "保存增量记录", error ?? "未知");
            else
                Log.Info("thumb.record", Paths.Relative(Paths.ThumbRecord), "保存增量记录", $"entries={Files.Count}");
        }
        catch (Exception ex)
        {
            Log.Error("thumb.record", Paths.Relative(Paths.ThumbRecord), "保存增量记录", ex);
        }
    }

    public long EstimatedBytes => Files.Count * 96L;
}

public sealed class ThumbProgress
{
    public int Total { get; set; }
    public int Done { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public string Current { get; set; } = "";
    public TimeSpan Elapsed { get; set; }

    public double Speed => Elapsed.TotalSeconds > 0 ? (Done + Failed) / Elapsed.TotalSeconds : 0;
    public int Percent
    {
        get
        {
            int todo = Total - Skipped;
            if (todo <= 0) return 100;
            return Math.Clamp((Done + Failed) * 100 / todo, 0, 100);
        }
    }

    public string Eta
    {
        get
        {
            if (Speed <= 0.1) return "—";
            int remain = Total - Skipped - Done - Failed;
            if (remain <= 0) return "完成";
            var ts = TimeSpan.FromSeconds(remain / Speed);
            return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours} 小时 {ts.Minutes} 分" : $"{ts.Minutes} 分 {ts.Seconds} 秒";
        }
    }
}

public sealed class ThumbFailure
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>
/// 并发预热引擎（移植 ThumbWarm）：只读源文件，靠 Shell 自己写缓存。
/// 中止/暂停在每个任务执行前检查，最坏只等一批（2N 个文件）。
/// </summary>
public sealed class ThumbEngine
{
    // 扩展点 ③：新增可预热的格式只改这两张表。注意「列入 ≠ 系统能生成」——
    // HEIF/RAW 需要装对应解码器（HEIF 图像扩展 / 相机厂商 RAW 扩展），
    // 系统没装就会落进失败列表；这是预期行为，不要用图标兜底掩盖（SIIGBF_THUMBNAILONLY）。
    public static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif",
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".raf", ".rw2", ".orf", ".pef", ".srw"
    };

    public static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".avi", ".mkv", ".wmv", ".m4v", ".mpg", ".mpeg", ".flv", ".webm"
    };

    private static readonly string[] ExcludeDirs =
    {
        "$RECYCLE.BIN", "System Volume Information", ".git", "node_modules", ".vs", "bin", "obj"
    };

    private volatile bool _pause;
    private volatile bool _abort;

    public ConcurrentBag<ThumbFailure> Failures { get; } = new();
    public Dictionary<string, int> RootCounts { get; } = new();

    public void Pause() => _pause = true;
    public void Resume() => _pause = false;
    public void Abort() => _abort = true;

    public static bool IsSupported(string path)
    {
        var ext = Path.GetExtension(path);
        return ImageExts.Contains(ext) || VideoExts.Contains(ext);
    }

    /// <summary>建议并发：clamp(ceil(核心数/2), 1, 8)。8 是 Shell 内部锁的收益拐点。</summary>
    public static (int value, string reason) SuggestConcurrency()
    {
        int cores = Environment.ProcessorCount;
        int value = Math.Clamp((int)Math.Ceiling(cores / 2.0), 1, 8);
        return (value, $"推荐 {value} · {cores} 核");
    }

    public static string SuggestReasonText() => SuggestConcurrency().reason;

    public static List<string> EnumerateFiles(string root, CancellationToken ct)
    {
        root = ThumbShell.ToBackslash(root);
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (ExcludeDirs.Any(x => name.Equals(x, StringComparison.OrdinalIgnoreCase))) continue;
                    try
                    {
                        if (File.GetAttributes(sub).HasFlag(FileAttributes.Hidden)) continue;
                    }
                    catch { continue; }
                    stack.Push(sub);
                }
            }
            catch { continue; }

            try
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    try
                    {
                        if (File.GetAttributes(f).HasFlag(FileAttributes.Hidden)) continue;
                    }
                    catch { continue; }
                    if (IsSupported(f)) result.Add(f);
                }
            }
            catch { continue; }
        }

        return result;
    }

    public async Task<ThumbProgress> RunAsync(IEnumerable<string> roots, int concurrency, int thumbSize,
        ThumbRecordStore store, IProgress<ThumbProgress> progress, CancellationToken ct)
    {
        _pause = false;
        _abort = false;
        RootCounts.Clear();

        var all = new List<string>();
        foreach (var root in roots)
        {
            if (ct.IsCancellationRequested) break;
            var files = EnumerateFiles(root, ct);
            RootCounts[root] = files.Count;
            all.AddRange(files);
        }

        var pending = new List<string>();
        int skipped = 0;
        foreach (var f in all)
        {
            if (TryFingerprint(f, out var ticks, out var size) &&
                store.Files.TryGetValue(f.ToLowerInvariant(), out var rec) &&
                rec.Ticks == ticks && rec.Size == size)
                skipped++;
            else
                pending.Add(f);
        }

        var sw = Stopwatch.StartNew();
        var stats = new ThumbProgress { Total = all.Count, Skipped = skipped };
        int done = 0, failed = 0;
        long lastReport = 0;

        void Report(string current)
        {
            var now = DateTime.UtcNow.Ticks;
            var prev = Volatile.Read(ref lastReport);
            if (now - prev < TimeSpan.TicksPerMillisecond * 120) return;
            if (Interlocked.CompareExchange(ref lastReport, now, prev) != prev) return;

            stats.Done = Volatile.Read(ref done);
            stats.Failed = Volatile.Read(ref failed);
            stats.Current = current;
            stats.Elapsed = sw.Elapsed;
            progress.Report(stats);
        }

        var retry = new ConcurrentDictionary<string, byte>();

        bool ProcessOne(string file)
        {
            var thumb = ThumbShell.GetThumbnail(file, thumbSize);
            if (thumb != null)
            {
                if (TryFingerprint(file, out var t, out var s))
                    store.Files[file.ToLowerInvariant()] = new ThumbRec { Ticks = t, Size = s };
                Interlocked.Increment(ref done);
                return true;
            }
            return false;
        }

        bool Stopping() => _abort || ct.IsCancellationRequested;

        async Task WaitPaused()
        {
            while (_pause && !Stopping())
            {
                try { await Task.Delay(60, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        await RunPass(pending, concurrency, file =>
        {
            if (!ProcessOne(file))
            {
                retry[file] = 1;
                Interlocked.Increment(ref failed);
            }
            Report(file);
        }, Stopping, WaitPaused).ConfigureAwait(false);

        if (!Stopping() && !retry.IsEmpty && retry.Count <= Math.Max(1, pending.Count / 2))
        {
            var again = retry.Keys.ToList();
            await RunPass(again, Math.Max(1, Math.Min(2, concurrency / 4)), file =>
            {
                if (ProcessOne(file))
                {
                    Interlocked.Decrement(ref failed);
                    retry.TryRemove(file, out _);
                }
                Report(file);
            }, Stopping, WaitPaused).ConfigureAwait(false);
        }

        foreach (var file in retry.Keys)
            Failures.Add(new ThumbFailure { Path = file, Reason = Diagnose(file) });

        sw.Stop();
        stats.Done = Volatile.Read(ref done);
        stats.Failed = Volatile.Read(ref failed);
        stats.Elapsed = sw.Elapsed;
        stats.Current = "";
        progress.Report(stats);

        Log.Info("thumb.run", string.Join(";", roots), "预热结束",
            $"total={stats.Total} skipped={stats.Skipped} done={stats.Done} failed={stats.Failed} ms={sw.ElapsedMilliseconds}");
        return stats;
    }

    private static async Task RunPass(List<string> files, int concurrency, Action<string> onEach,
        Func<bool> shouldStop, Func<Task> waitPaused)
    {
        if (files.Count == 0) return;

        int workers = Math.Max(1, concurrency);
        int batch = Math.Max(1, workers * 2);
        using var queue = new StaWorkQueue(workers);

        for (int start = 0; start < files.Count; start += batch)
        {
            if (shouldStop()) break;
            await waitPaused().ConfigureAwait(false);
            if (shouldStop()) break;

            int end = Math.Min(start + batch, files.Count);
            var tasks = new List<Task>(end - start);
            for (int i = start; i < end; i++)
            {
                var file = files[i];
                tasks.Add(queue.EnqueueAsync(() =>
                {
                    if (shouldStop()) return;
                    onEach(file);
                }));
            }

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static bool TryFingerprint(string path, out long ticks, out long size)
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
        catch { return false; }
    }

    public static string Diagnose(string path)
    {
        try
        {
            if (!File.Exists(path)) return "文件不存在";
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".heic" or ".heif") return "缺少 HEIF 图像扩展";
            if (ImageExts.Contains(ext) && ext is not ".jpg" and not ".jpeg" and not ".png"
                and not ".bmp" and not ".gif" and not ".tif" and not ".tiff" and not ".webp")
                return "缺少 RAW 解码扩展";

            using var fs = File.OpenRead(path);
            return "系统无法解码该文件";
        }
        catch (UnauthorizedAccessException) { return "权限不足"; }
        catch (IOException) { return "文件被占用或读取失败"; }
        catch { return "未知原因"; }
    }

    /// <summary>缩略图缓存占用（只读统计，不改动）。</summary>
    public static long CacheSizeBytes() => CacheStat().bytes;

    /// <summary>
    /// 系统缩略图缓存统计（%LocalAppData%\Microsoft\Windows\Explorer\thumbcache_*.db）。
    /// 注意：这是 Windows 自己的缓存池，资源管理器浏览、文件对话框、其他看图软件都会往里写，
    /// 刚装完系统、什么都没预热也常有 100~300MB。它不是本程序的占用，本程序只「催」系统生成。
    /// </summary>
    public static (long bytes, int files) CacheStat()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Explorer");
            if (!Directory.Exists(dir)) return (0, 0);
            long total = 0;
            int count = 0;
            foreach (var f in Directory.GetFiles(dir, "thumbcache_*.db"))
            {
                total += new FileInfo(f).Length;
                count++;
            }
            return (total, count);
        }
        catch { return (0, 0); }
    }
}
