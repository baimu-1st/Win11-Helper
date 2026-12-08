using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ThumbProbe2;

// 最小化诊断：逐步确认 COM 互操作的哪一环失败
internal static class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; public SIZE(int a, int b) { cx = a; cy = b; } }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        string[] samples =
        {
            @"C:\Windows\Web\Wallpaper\Windows\img0.jpg",
            @"C:\Windows\Web\Wallpaper\ThemeA\img20.jpg",
            @"C:\Windows\System32\@WLOGO_96x96.png",
        };

        Console.WriteLine($"OS: {Environment.OSVersion}");
        Console.WriteLine($"64-bit process: {Environment.Is64BitProcess}");
        Console.WriteLine();

        foreach (var path in samples)
        {
            Console.WriteLine($"--- {path}");
            Console.WriteLine($"    exists: {File.Exists(path)}");

            try
            {
                var iid = typeof(IShellItemImageFactory).GUID;
                Console.WriteLine($"    iid: {iid}");

                int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
                Console.WriteLine($"    SHCreateItemFromParsingName hr=0x{hr:X8}");

                if (hr != 0 || factory == null)
                {
                    Console.WriteLine("    -> 创建工厂失败");
                    continue;
                }

                var size = new SIZE(256, 256);

                int hr2 = factory.GetImage(size, 0x00 | 0x01 | 0x08, out IntPtr hbm);
                Console.WriteLine($"    GetImage(THUMBNAILONLY) hr=0x{hr2:X8} hbm=0x{hbm:X}");

                int hr3 = factory.GetImage(size, 0x00 | 0x01, out IntPtr hbm2);
                Console.WriteLine($"    GetImage(no-flag)       hr=0x{hr3:X8} hbm=0x{hbm2:X}");

                int hr4 = factory.GetImage(size, 0x08, out IntPtr hbm3);
                Console.WriteLine($"    GetImage(only-only)     hr=0x{hr4:X8} hbm=0x{hbm3:X}");

                if (hbm != IntPtr.Zero)
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero,
                        Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    Console.WriteLine($"    -> 带 THUMBNAILONLY 得到 {src.PixelWidth}x{src.PixelHeight}");
                    DeleteObject(hbm);
                }
                if (hbm2 != IntPtr.Zero)
                {
                    var src2 = Imaging.CreateBitmapSourceFromHBitmap(hbm2, IntPtr.Zero,
                        Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    Console.WriteLine($"    -> 不带标志得到 {src2.PixelWidth}x{src2.PixelHeight}");
                    DeleteObject(hbm2);
                }

                Marshal.ReleaseComObject(factory);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            }
            Console.WriteLine();
        }

        return 0;
    }
}
