using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Win11Toolbox.Modules;

/// <summary>
/// 通过 IShellItemImageFactory 驱动 Windows 生成缩略图并写入系统 thumbcache。
/// 这是唯一合法写入路径 —— 直接写 thumbcache_*.db 会被 Explorer 判定损坏并丢弃整库。
/// 移植自 ThumbWarm v0.2.1（原项目已验证：STA + 256 尺寸 + THUMBNAILONLY）。
/// </summary>
public static class ThumbShell
{
    private const uint SIIGBF_RESIZETOFIT = 0x00;
    private const uint SIIGBF_BIGGERSIZEOK = 0x01;
    private const uint SIIGBF_THUMBNAILONLY = 0x08;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
        public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; }
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        // size 必须按值传递，加 ref 会导致 ABI 不符、系统返回原始大图
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    /// <summary>成功即表示系统已把缩略图写入缓存。null 表示系统无法生成。必须在 STA 线程调用。</summary>
    public static BitmapSource? GetThumbnail(string path, int size = 256)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var normalized = ToBackslash(path);
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(normalized, IntPtr.Zero, iid, out factory);

            int hr = factory.GetImage(
                new SIZE(size, size),
                SIIGBF_RESIZETOFIT | SIIGBF_BIGGERSIZEOK | SIIGBF_THUMBNAILONLY,
                out hBitmap);

            if (hr != 0 || hBitmap == IntPtr.Zero) return null;

            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory != null && Marshal.IsComObject(factory)) Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>
    /// 规范化路径：正斜杠转反斜杠并折叠重复分隔符。
    /// Directory.GetDirectories 会产出 "C://a//b\c.png" 这类混合路径，Shell 解析器会拒绝。
    /// 注意不要加 \\?\ 前缀，缩略图请求加前缀必失败。
    /// </summary>
    public static string ToBackslash(string path)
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
        if (unc && !result.StartsWith("\\\\")) result = "\\" + result;
        return result;
    }
}

/// <summary>
/// STA 工作线程池。Shell 缩略图 API 要求 STA；线程池默认 MTA，并发调用会大面积失败。
/// 自建 N 个 STA 线程 + 有界队列形成背压，保证中止能在下一批之前被检查到。
/// </summary>
public sealed class StaWorkQueue : IDisposable
{
    private readonly BlockingCollection<Action> _queue;
    private readonly List<Thread> _threads = new();

    public StaWorkQueue(int workerCount)
    {
        int count = Math.Max(1, workerCount);
        _queue = new BlockingCollection<Action>(Math.Max(4, count * 4));

        for (int i = 0; i < count; i++)
        {
            var t = new Thread(WorkerLoop) { IsBackground = true, Name = $"W11Thumb-STA-{i}" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            _threads.Add(t);
        }
    }

    private void WorkerLoop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { work(); } catch { /* 单项失败不影响线程存活 */ }
        }
    }

    public Task EnqueueAsync(Action work)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try { work(); tcs.SetResult(null); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
        }
        catch (InvalidOperationException)
        {
            tcs.SetResult(null);
        }
        return tcs.Task;
    }

    public void Dispose()
    {
        try
        {
            _queue.CompleteAdding();
            foreach (var t in _threads) t.Join(TimeSpan.FromSeconds(2));
        }
        catch { }
        _queue.Dispose();
    }
}
