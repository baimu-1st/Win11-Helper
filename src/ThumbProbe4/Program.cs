using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ThumbProbe4;

// 用与 ThumbWarm.Core.ShellThumbnail 完全相同的声明，但把异常暴露出来
internal static class Program
{
    private const uint SIIGBF_RESIZETOFIT = 0x00;
    private const uint SIIGBF_BIGGERSIZEOK = 0x01;
    private const uint SIIGBF_THUMBNAILONLY = 0x08;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; public SIZE(int a, int b) { cx = a; cy = b; } }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    // 与主实现一致：PreserveSig = false
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [STAThread]
    private static void Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        // 测试正斜杠 / 反斜杠 / 混合分隔符，以及小图 / 大图
        string[] paths =
        {
            @"C:\Windows\Web\Wallpaper\Windows\img0.jpg",      // 全反斜杠，大图
            @"C:\Windows\ImmersiveControlPanel\Images\Apps.png", // 162 字节小图
            @"C:\Windows\ImmersiveControlPanel\Images\Gaming.png",
            @"C:\Windows\System32\@WLOGO_96x96.png",            // 96x96 小图
        };

        foreach (var p in paths)
        {
            Console.WriteLine($"--- {p}");
            TestOne(p);
        }
    }

    private static void TestOne(string path)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hbm = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, iid, out factory);
            if (factory == null) { Console.WriteLine("  factory=null"); return; }

            int hr = factory.GetImage(new SIZE(256, 256),
                SIIGBF_RESIZETOFIT | SIIGBF_BIGGERSIZEOK | SIIGBF_THUMBNAILONLY, out hbm);
            Console.WriteLine($"  hr=0x{hr:X8} hbm=0x{hbm:X}");

            if (hr == 0 && hbm != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero,
                    System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                Console.WriteLine($"  -> {src.PixelWidth}x{src.PixelHeight}");
            }
            else Console.WriteLine("  -> 失败");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  异常: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (hbm != IntPtr.Zero) DeleteObject(hbm);
            if (factory != null) Marshal.ReleaseComObject(factory);
        }
    }
}
