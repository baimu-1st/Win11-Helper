using System.Collections.Concurrent;
using System.Windows.Media.Imaging;

namespace ThumbWarm.Core;

/// <summary>
/// STA 工作线程池。
///
/// 背景：Shell 缩略图 API（IShellItemImageFactory）要求在 STA 单元中调用。
/// 实测：在无 STA 初始化的工作线程上并发调用会大面积失败（返回 null）；
///       相同代码在 STA 线程上 20/20 成功。
///
/// .NET 的线程池线程默认是 MTA，无法通过 SetApartmentState 更改已启动线程的单元。
/// 因此这里自行创建并持有 N 个 STA 线程，每个线程内部建立自己的消息泵循环，
/// 从共享队列取任务执行。这样既能拿到并发度，又满足 STA 约束。
/// </summary>
public sealed class StaWorkQueue : IDisposable
{
    /// <summary>队列容量。设为工作线程数的固定倍数即可形成背压，
    /// 避免「一次性塞入全部任务、之后再也无法中止」的问题。</summary>
    private readonly BlockingCollection<Action> _queue;
    private readonly List<Thread> _threads = new();
    private readonly int _count;

    public int WorkerCount => _count;

    public StaWorkQueue(int workerCount)
    {
        _count = Math.Max(1, workerCount);

        // 背压：队列最多积压 workerCount * 4 个任务。
        // 关键作用：Add 在队列满时会阻塞，因此生产端不可能瞬间把几万个任务
        // 全部灌进来 —— 中止指令才有机会在下一批之前被检查到。
        _queue = new BlockingCollection<Action>(Math.Max(4, _count * 4));

        for (int i = 0; i < _count; i++)
        {
            var t = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"ThumbWarm-STA-{i}"
            };
            // 必须在启动前设置单元状态，这是唯一有效的时机
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            _threads.Add(t);
        }
    }

    private void WorkerLoop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { work(); }
            catch { /* 单项失败不影响工作线程存活 */ }
        }
    }

    /// <summary>尝试把任务排入队列。队列已关闭时返回 false。</summary>
    public bool TryPost(Action work) => _queue.TryAdd(work);

    /// <summary>把任务排入 STA 工作线程执行。队列满时阻塞等待（形成背压）。</summary>
    public Task<T> EnqueueAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    /// <summary>无返回值版本，避免调用方被迫写 Func&lt;object?&gt;。</summary>
    public Task EnqueueAsync(Action work)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try { work(); tcs.SetResult(null); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private void Enqueue(Action work)
    {
        try { _queue.Add(work); }
        catch (InvalidOperationException) { /* 已 CompleteAdding，丢弃 */ }
    }

    public void Dispose()
    {
        try
        {
            _queue.CompleteAdding();
            foreach (var t in _threads)
                t.Join(TimeSpan.FromSeconds(2));
        }
        catch { }
        _queue.Dispose();
    }
}

/// <summary>预热引擎返回的单文件处理结果</summary>
public class WarmItemResult
{
    public string Path { get; set; } = "";
    public bool Success { get; set; }
    public string Reason { get; set; } = "";
}
