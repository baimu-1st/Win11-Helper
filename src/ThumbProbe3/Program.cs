using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using ThumbWarm.Core;

namespace ThumbProbe3;

// 验证：Shell COM 在不同线程单元（STA / MTA / 线程池）下的行为差异
// 这决定预热引擎能否用 Parallel.ForEachAsync 并发调用
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        const string path = @"C:\Windows\Web\Wallpaper\Windows\img0.jpg";

        Console.WriteLine($"主线程 ApartmentState: {Thread.CurrentThread.GetApartmentState()}");
        Console.WriteLine();

        // 1) 主线程（STA）
        Console.WriteLine("[1] 主线程直接调用");
        TryCall(path);

        // 2) 手动创建 MTA 线程
        Console.WriteLine("[2] 手动创建的 MTA 线程");
        var mta = new Thread(() => TryCall(path));
        mta.SetApartmentState(ApartmentState.MTA);
        mta.Start();
        mta.Join();

        // 3) 线程池线程（实际就是 MTA）
        Console.WriteLine("[3] 线程池线程（MTA）");
        Task.Run(() => TryCall(path)).Wait();

        // 4) 显式 STA 线程池
        Console.WriteLine("[4] 显式创建的 STA 线程");
        var sta = new Thread(() => TryCall(path));
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        // 5) 并发：多个 STA 线程同时跑
        Console.WriteLine("[5] 8 个 STA 线程并发调用");
        var results = new System.Collections.Concurrent.ConcurrentBag<bool>();
        var threads = new List<Thread>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 8; i++)
        {
            var t = new Thread(() => results.Add(ShellThumbnail.GetThumbnail(path, 256) != null));
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            threads.Add(t);
        }
        foreach (var t in threads) t.Join();
        sw.Stop();
        Console.WriteLine($"    成功 {results.Count(x => x)}/8, 耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static void TryCall(string path)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bmp = ShellThumbnail.GetThumbnail(path, 256);
            sw.Stop();
            Console.WriteLine($"    {(bmp != null ? $"成功 {bmp.PixelWidth}x{bmp.PixelHeight}" : "失败")}  {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    异常 {ex.GetType().Name}: {ex.Message}");
        }
    }
}
