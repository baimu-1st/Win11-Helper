using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ThumbWarm.Core;

/// <summary>
/// 通过 IShellItemImageFactory 驱动 Windows 生成缩略图并写入系统 thumbcache。
/// 这是唯一合法路径 —— 直接写 thumbcache_*.db 会被 Explorer 判定损坏并丢弃整库。
/// </summary>
public static class ShellThumbnail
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
        // 注意：size 必须按值传递。加 ref 会导致 marshal 与原生 ABI 不符，
        // 尺寸参数被丢弃，系统返回原始大图而非缩略图。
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

    /// <summary>
    /// 为指定文件请求缩略图。成功即表示系统已将该缩略图写入其缓存。
    /// 返回 null 表示系统无法为该文件生成缩略图（格式不支持 / 缺解码扩展 / 文件损坏）。
    ///
    /// 重要：Shell 缩略图 API 要求在 STA 单元中调用。调用方必须保证当前线程是 STA，
    /// 否则在无 STA 的并发环境下会大面积失败。见 StaWorkQueue。
    /// </summary>
    /// <param name="path">文件完整路径，内部会规范化为反斜杠</param>
    /// <param name="size">请求边长，需求定为 256</param>
    public static BitmapSource? GetThumbnail(string path, int size = 256)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            // SHCreateItemFromParsingName 只接受反斜杠路径。
            // 传正斜杠或混合分隔符会抛 ArgumentException（Value does not fall within the expected range），
            // 表现为「所有文件都生成失败」。开头的 ToBackslash 是必须的。
            var normalized = ToBackslash(path);

            var iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(normalized, IntPtr.Zero, iid, out factory);

            // THUMBNAILONLY：只要真实缩略图，拒绝图标兜底。
            // 若不加此标志，系统对无法解码的文件会返回类型图标，导致误判为成功。
            int hr = factory.GetImage(
                new SIZE(size, size),
                SIIGBF_RESIZETOFIT | SIIGBF_BIGGERSIZEOK | SIIGBF_THUMBNAILONLY,
                out hBitmap);

            if (hr != 0 || hBitmap == IntPtr.Zero)
                return null;

            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            // 权限不足、路径失效、COM 调用失败等一律视为该文件处理失败
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (factory != null && Marshal.IsComObject(factory))
                Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>
    /// 把路径规范化为 Shell API 可接受的形式：
    /// 1. 正斜杠统一替换为反斜杠；
    /// 2. 折叠重复的分隔符（如 "C://Windows//A" → "C:\Windows\A"）。
    ///
    /// 第 2 点很关键：若根路径含正斜杠，Directory.GetDirectories 会产出
    /// "C://Windows//Dir\file.png" 这类混合且带重复分隔符的路径，
    /// Shell 解析器会拒绝，表现为「全部文件生成失败」。
    /// </summary>
    private static string ToBackslash(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;

        var s = path.Replace('/', '\\');

        // 折叠连续分隔符，但保留 UNC 前缀（\\server\share）
        bool unc = s.StartsWith("\\\\");
        var sb = new System.Text.StringBuilder(s.Length);
        bool prevSep = false;
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\')
            {
                if (prevSep) continue;
                prevSep = true;
            }
            else prevSep = false;
            sb.Append(c);
        }

        var result = sb.ToString();
        if (unc && result.StartsWith("\\") && !result.StartsWith("\\\\"))
            result = "\\" + result;

        return result;
    }
}
