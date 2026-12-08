using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ThumbWarm.Core;

namespace VideoDiag;

internal static class P
{
    [STAThread]
    private static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var path = args.Length > 0 ? args[0] : @"Z:/私有云/Camera/20250809-机器人大会/VID_20250809_150244.mp4";

        Console.WriteLine($"路径: {path}");
        Console.WriteLine($"存在: {File.Exists(path)}");
        var fi = new FileInfo(path);
        if (fi.Exists) Console.WriteLine($"大小: {fi.Length:N0} 字节");
        Console.WriteLine($"驱动器类型: {new DriveInfo(Path.GetPathRoot(path)!).DriveType}");
        Console.WriteLine();

        // 直接调 Shell API，暴露真实异常
        Console.WriteLine("=== 直接调用 ShellThumbnail ===");
        var sw = Stopwatch.StartNew();
        var bmp = ShellThumbnail.GetThumbnail(path, 256);
        sw.Stop();
        Console.WriteLine($"结果: {(bmp != null ? $"{bmp.PixelWidth}x{bmp.PixelHeight}" : "null")}, {sw.ElapsedMilliseconds} ms");

        Console.WriteLine();
        Console.WriteLine("=== 暴露原始异常 ===");
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            Console.WriteLine($"SHCreateItemFromParsingName hr=0x{hr:X8}");
            if (factory != null)
            {
                var size = new SIZE(256, 256);
                int h1 = factory.GetImage(ref size, 0x08, out var hb1);
                Console.WriteLine($"GetImage(THUMBNAILONLY)  hr=0x{h1:X8}");
                int h2 = factory.GetImage(ref size, 0x00 | 0x01, out var hb2);
                Console.WriteLine($"GetImage(RESIZE|BIGGER)  hr=0x{h2:X8}");
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"异常: {ex.GetType().Name}: {ex.Message} (HR=0x{ex.HResult:X8})");
        }

        Console.WriteLine();
        Console.WriteLine("=== 对比：同目录另一个视频 ===");
        var dir = Path.GetDirectoryName(path)!;
        var others = Directory.GetFiles(dir, "*.mp4").Take(3).ToList();
        foreach (var o in others)
        {
            var sw2 = Stopwatch.StartNew();
            var b = ShellThumbnail.GetThumbnail(o, 256);
            sw2.Stop();
            Console.WriteLine($"  {(b != null ? "成功" : "失败")} {sw2.ElapsedMilliseconds,5} ms  {Path.GetFileName(o)}");
        }

        Console.WriteLine();
        Console.WriteLine("=== 并发压力测试（模拟工具实际行为）===");
        var all = Directory.GetFiles(dir, "*.mp4").ToList();
        Console.WriteLine($"目录内 mp4: {all.Count} 个");
        foreach (var c in new[] { 1, 4, 8, 16 })
        {
            var files = all.Take(16).ToList();
            int ok = 0, fail = 0;
            long totalMs = 0;
            var sw3 = Stopwatch.StartNew();
            using (var q = new StaWorkQueue(c))
            {
                var tasks = files.Select(f => q.EnqueueAsync(() =>
                {
                    var t = Stopwatch.StartNew();
                    var bmp = ShellThumbnail.GetThumbnail($" {f}".Trim(), 256);
                    t.Stop();
                    if (bmp != null) { Interlocked.Increment(ref ok); Interlocked.Add(ref totalMs, t.ElapsedMilliseconds); }
                    else Interlocked.Increment(ref fail);
                    return bmp != null;
                })).ToList();
                Task.WhenAll(tasks).GetAwaiter().GetResult();
            }
            sw3.Stop();
            Console.WriteLine($"  并发 {c,2}: 成功 {ok,2} 失败 {fail,2}  总 {sw3.ElapsedMilliseconds,5} ms  平均 {totalMs / Math.Max(1, ok),5} ms/个");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; public SIZE(int a, int b) { cx = a; cy = b; } }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(ref SIZE size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc,
        ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);
}
