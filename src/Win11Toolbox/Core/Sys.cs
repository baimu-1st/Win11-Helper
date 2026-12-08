using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Win11Toolbox.Core;

/// <summary>外壳与系统级动作的集中实现，多处复用（重启资源管理器两处共用）。</summary>
public static class Sys
{
    public const string SendToDir = @"Microsoft\Windows\SendTo";

    public static string SendToPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "SendTo");

    public static string TaskbarPinnedPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");

    public static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path) || File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else
                Log.Warn("sys.open", path, "打开文件夹", "skip", "路径不存在");
        }
        catch (Exception ex) { Log.Error("sys.open", path, "打开文件夹", ex); }
    }

    /// <summary>
    /// 在资源管理器里定位到文件（选中它），而不是执行它。
    /// 「定位」按钮必须是这个语义：直接把 exe 跑起来对用户来说是意外后果。
    /// </summary>
    public static void RevealFile(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path))
                OpenFolder(path);
            else
                Log.Warn("sys.reveal", path, "定位文件", "skip", "路径不存在");
        }
        catch (Exception ex) { Log.Error("sys.reveal", path, "定位文件", ex); }
    }

    public static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("sys.open-file", path, "打开文件", ex); }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("sys.open-url", url, "打开链接", ex); }
    }

    /// <summary>需提权的系统工具（快速启动栏用）。UAC 不可规避。</summary>
    public static void RunAs(string exe, string args = "")
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas" };
            Process.Start(psi);
            Log.Info("sys.runas", exe, "提权启动", $"args={args}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log.Warn("sys.runas", exe, "用户取消 UAC", "cancelled");
        }
        catch (Exception ex) { Log.Error("sys.runas", exe, "提权启动", ex); }
    }

    /// <summary>重启资源管理器：一个动作只重启一次，避免连续闪屏（已知坑 7）。</summary>
    public static void RestartExplorer()
    {
        Log.Info("sys.explorer", "explorer.exe", "重启资源管理器", "start");
        Task.Run(() =>
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("explorer"))
                {
                    try { p.Kill(); } catch { }
                }
                Thread.Sleep(700);
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                Log.Info("sys.explorer", "explorer.exe", "重启资源管理器", "ok");
            }
            catch (Exception ex)
            {
                Log.Error("sys.explorer", "explorer.exe", "重启资源管理器", ex);
            }
        });
    }

    // ---------- 打开方式对话框（默认程序唯一写入路径） ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENASINFO
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? pcszFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pcszClass;
        public uint dwInFlags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pcszVerb;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr hwndParent, ref OPENASINFO poainfo);

    private const uint OAIF_ALLOW_REGISTRATION = 0x00000001;
    private const uint OAIF_REGISTER_EXT = 0x00000002;

    /// <summary>
    /// 拉起系统「打开方式」对话框。必须在 UI(STA) 线程调用。
    /// 返回 true 仅表示对话框被正常关闭，最终是否写入由系统决定，调用方需回扫确认。
    /// </summary>
    public static bool OpenWith(string ext, IntPtr owner)
    {
        try
        {
            var info = new OPENASINFO
            {
                pcszFile = ext,
                pcszClass = null,
                dwInFlags = OAIF_ALLOW_REGISTRATION | OAIF_REGISTER_EXT,
                pcszVerb = null
            };
            var hr = SHOpenWithDialog(owner, ref info);
            Log.Info("sys.openwith", ext, "拉起打开方式对话框", hr == 0 ? "ok" : $"hr=0x{hr:X8}");
            return hr == 0;
        }
        catch (Exception ex)
        {
            Log.Error("sys.openwith", ext, "拉起打开方式对话框", ex);
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);

    private static readonly IntPtr HWND_BROADCAST = new(0xffff);

    /// <summary>环境变量写入后广播 WM_SETTINGCHANGE，让新开的进程拿到新值。</summary>
    public static void BroadcastSettingChange()
    {
        try
        {
            SendMessageTimeout(HWND_BROADCAST, 0x001A, IntPtr.Zero, "Environment", 0x0002, 3000, out _);
            Log.Info("sys.broadcast", "Environment", "广播设置变更", "ok");
        }
        catch (Exception ex)
        {
            Log.Error("sys.broadcast", "Environment", "广播设置变更", ex);
        }
    }

    /// <summary>
    /// 解除所有固定到任务栏的项目：先把 .lnk 整体备份到 data\taskbar-backup\时间戳\，再移出原目录。
    /// 用「移动」而不是删除，既达到清空菜单的效果，也保留手工恢复的可能。
    /// </summary>
    public static (int count, string message) UnpinAllTaskbar()
    {
        var dir = TaskbarPinnedPath;
        try
        {
            if (!Directory.Exists(dir)) return (0, "固定项目录不存在");

            var files = Directory.GetFiles(dir, "*.lnk");
            if (files.Length == 0) return (0, "本来就没有固定项");

            var backup = Path.Combine(Paths.EnsureDir(Paths.TaskbarBackup), Paths.Stamp());
            Directory.CreateDirectory(backup);

            int moved = 0;
            foreach (var f in files)
            {
                try
                {
                    File.Move(f, Path.Combine(backup, Path.GetFileName(f)));
                    moved++;
                }
                catch (Exception ex)
                {
                    Log.Error("sys.unpin", f, "移动到备份目录", ex);
                }
            }

            Log.Info("sys.unpin", dir, "解除固定到任务栏", $"moved={moved}/{files.Length} backup={Paths.Relative(backup)}");
            return (moved, $"已解除 {moved} 个固定项，备份在 {Paths.Relative(backup)}；需再点「重启资源管理器」才会看到任务栏清空");
        }
        catch (Exception ex)
        {
            Log.Error("sys.unpin", dir, "解除固定到任务栏", ex);
            return (0, "执行失败：" + ex.Message);
        }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.#} {units[i]}";
    }

    /// <summary>把命令行字符串拆成可执行文件 + 参数（读取 ProgId 的 command 用）。</summary>
    public static (string exe, string args)? SplitCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim();

        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            if (end < 0) return (command.Trim('"'), "");
            return (command.Substring(1, end - 1), command.Substring(end + 1).Trim());
        }

        int space = command.IndexOf(' ');
        if (space < 0) return (command, "");

        // 未加引号但路径带空格（"D:\Program Files (x86)\ByteDance\douyin\douyin.exe" "--arg"）：
        // 按第一个 ".exe" 截断。只按第一个空格切会把 exe 认成 "D:\Program"，
        // 于是真实存在的程序被判成「已卸载」—— 抖音壁纸那条失效就是这么来的。
        var exeEnd = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeEnd > space)
            return (command.Substring(0, exeEnd + 4), command.Substring(exeEnd + 4).Trim());

        return (command.Substring(0, space), command.Substring(space + 1).Trim());
    }

    public static string Expand(string s)
    {
        try { return Environment.ExpandEnvironmentVariables(s); } catch { return s; }
    }

    /// <summary>
    /// 展开「间接字符串」。系统程序的名字常存成
    /// `@%CommonProgramFiles%\System\wab32res.dll,-4408` 这种资源引用，
    /// 直接显示会变成一坨路径（v0.4.6 候选列表里 `@%CommonProgramFiles%\…-4408` 就是它）。
    /// 解析失败返回空串，由调用方回退到文件名。
    /// </summary>
    public static string ResolveIndirect(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var text = Expand(s!).Trim();
        if (!text.StartsWith("@", StringComparison.Ordinal)) return text;

        try
        {
            var sb = new System.Text.StringBuilder(512);
            if (SHLoadIndirectString(text, sb, sb.Capacity, IntPtr.Zero) == 0)
            {
                var v = sb.ToString().Trim();
                return v.StartsWith("@", StringComparison.Ordinal) ? "" : v;
            }
        }
        catch { }
        return "";
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string pszSource, System.Text.StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    public static string? FileVersionName(string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            var raw = string.IsNullOrWhiteSpace(info.FileDescription) ? info.ProductName : info.FileDescription;
            if (string.IsNullOrWhiteSpace(raw)) return null;

            // 间接字符串要还原，否则界面会显示 `@%SystemRoot%\…dll,-101` 这种没人看得懂的东西
            var resolved = ResolveIndirect(raw);
            if (resolved.Length > 0) return resolved;
            return raw.TrimStart().StartsWith("@", StringComparison.Ordinal) ? null : raw;
        }
        catch { return null; }
    }

    public static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, Math.Max(0, max - 1)) + "…";

    public static string NewLine => Environment.NewLine;
}
