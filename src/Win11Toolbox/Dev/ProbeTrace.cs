#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 开发期窗口取证器（v0.4.3）。
///
/// 为什么需要它：产品里的 HotkeyProbe 只记「谁在前台 / 有没有新窗口」，
/// 判定错了也说不清错在哪。这个工具把注入后每一帧的**全部**顶层窗口
/// （含隐藏、含 WS_EX_TOOLWINDOW、含被 DWM 遮蔽的）都拍下来做差分，
/// 用真实数据回答三个问题：
///   ① Ctrl+Alt+W 呼出微信主界面时，窗口与截图覆盖层到底差在哪几个属性上？
///   ② Ctrl+Shift+A 明明弹了截图，为什么 HotkeyProbe 看不到？它在哪个过滤条件上被丢了？
///   ③ 该用哪几个属性组合，才能把「覆盖层」和「普通/最大化窗口」稳定分开？
///
/// 用法：Win11Toolbox.exe --hktrace "ctrl+shift+a" [观察毫秒]
/// 输出：data\tmp\hktrace-&lt;时间戳&gt;.log
/// </summary>
public static class ProbeTrace
{
    /// <summary>开发期清场：单独发一次 Esc（截图界面挂在屏幕上时用）。</summary>
    public static void Esc()
    {
        SendKey(0x1B, false);
        SendKey(0x1B, true);
        Sleep(300);
        Log.Info("dev.hktrace", "Esc", "已发送 Esc", "ok");
    }

    public static void Run(string comboText, int watchMs = 3000)
    {
        var L = new List<string>
        {
            $"窗口取证  {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"输入：{comboText}  观察：{watchMs} ms"
        };

        var parsed = HotkeyText.Parse(comboText);
        if (parsed == null)
        {
            L.Add("[FAIL] 组合键解析失败");
            Dump(L);
            return;
        }

        var (mods, vk) = parsed.Value;
        L.Add($"归一化：{HotkeyText.Compose(mods, vk)}  mods=0x{mods:X} vk=0x{vk:X}");
        L.Add("");
        L.Add("── 屏幕与显示器 ──");
        L.Add($"SM_CXSCREEN×SM_CYSCREEN = {GetSystemMetrics(0)}×{GetSystemMetrics(1)}");
        L.Add($"虚拟屏 {GetSystemMetrics(76)},{GetSystemMetrics(77)} {GetSystemMetrics(78)}×{GetSystemMetrics(79)}");
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr m, IntPtr hdc, ref RECT r, IntPtr d) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(m, ref mi);
            var w = mi.rcMonitor.Right - mi.rcMonitor.Left;
            var h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            L.Add($"  显示器 {w}×{h} @({mi.rcMonitor.Left},{mi.rcMonitor.Top})" +
                  $" 工作区 {mi.rcWork.Right - mi.rcWork.Left}×{mi.rcWork.Bottom - mi.rcWork.Top}");
            return true;
        }, IntPtr.Zero);

        int self = Environment.ProcessId;
        var procs = new Dictionary<int, string>();
        string ProcOf(int pid)
        {
            if (procs.TryGetValue(pid, out var s)) return s;
            try
            {
                using var p = Process.GetProcessById(pid);
                s = p.ProcessName + ".exe";
            }
            catch { s = "pid" + pid; }
            procs[pid] = s;
            return s;
        }

        // 基线：不过滤任何窗口（除了自己的）
        var before = Snap(self);
        L.Add("");
        L.Add($"── 基线（{before.Count} 个顶层窗口，含隐藏/工具窗） ──");

        var fgBefore = GetForegroundWindow();
        GetWindowThreadProcessId(fgBefore, out var fgPidBefore);
        L.Add($"前台：{Show(fgBefore, ProcOf)}");
        L.Add($"剪贴板序列号：{GetClipboardSequenceNumber()}  光标：{CursorName()}");

        L.Add("");
        L.Add("── 注入 ──");
        ResetModifiers();
        Sleep(120);

        var sw = Stopwatch.StartNew();
        if (!SendCombo(mods, vk))
        {
            L.Add("[FAIL] SendInput 被拒绝");
            Dump(L);
            return;
        }

        // 逐帧差分：与「上一帧」比，而不是与基线比。
        // 只跟基线比会漏掉「新建时不可见、稍后才显示」的窗口 —— 钉钉截图助手整批窗口都是
        // 先创建再显示，用基线差分只能看到它们 可见=False 的那一帧，误判成「没有响应」。
        IntPtr overlay = IntPtr.Zero;
        string lastFg = Show(fgBefore, ProcOf);
        string lastCursor = CursorName();
        var prev = new Dictionary<IntPtr, WinSnap>();
        foreach (var w in before) prev[w.Hwnd] = w;

        while (sw.ElapsedMilliseconds < watchMs)
        {
            Sleep(50);
            var now = Snap(self);
            int t = (int)sw.ElapsedMilliseconds;
            var seen = new HashSet<IntPtr>();

            foreach (var w in now)
            {
                seen.Add(w.Hwnd);
                if (!prev.TryGetValue(w.Hwnd, out var old))
                {
                    L.Add($"[{t,5}ms] 新窗口 {w.Describe(ProcOf)}");
                }
                else
                {
                    var why = new List<string>();
                    if (old.Visible != w.Visible) why.Add($"可见 {old.Visible}→{w.Visible}");
                    if (old.Iconic != w.Iconic) why.Add($"最小化 {old.Iconic}→{w.Iconic}");
                    if (old.Cloaked != w.Cloaked) why.Add($"DWM遮蔽 {old.Cloaked}→{w.Cloaked}");
                    if (Math.Abs(old.Wd - w.Wd) > 8 || Math.Abs(old.Ht - w.Ht) > 8)
                        why.Add($"尺寸 {old.Wd}×{old.Ht}→{w.Wd}×{w.Ht}");
                    if (old.Title != w.Title) why.Add($"标题「{old.Title}」→「{w.Title}」");
                    if (old.ExStyle != w.ExStyle) why.Add($"exstyle 0x{old.ExStyle:X}→0x{w.ExStyle:X}");
                    if (why.Count > 0)
                    {
                        L.Add($"[{t,5}ms] 变化 {w.Describe(ProcOf)}");
                        L.Add($"         └ {string.Join("；", why)}");
                    }
                }

                if (w.Visible && w.LooksLikeOverlay()) overlay = w.Hwnd;
            }

            foreach (var h in prev.Keys.Where(h => !seen.Contains(h)))
                L.Add($"[{t,5}ms] 消失 {h} （上一帧还在）");

            // (3) 前台变化
            var fg = GetForegroundWindow();
            var fgNow = Show(fg, ProcOf);
            if (fgNow != lastFg)
            {
                L.Add($"[{t,5}ms] 前台 → {fgNow}");
                lastFg = fgNow;
            }

            prev = now.ToDictionary(w => w.Hwnd, w => w);

            // (4) 光标变化：截图覆盖层几乎都会把光标切成十字
            var cur = CursorName();
            if (cur != lastCursor)
            {
                L.Add($"[{t,5}ms] 光标 {lastCursor} → {cur}");
                lastCursor = cur;
            }
        }

        L.Add("");
        L.Add($"── 结束（{watchMs} ms） ──");
        L.Add($"剪贴板序列号：{GetClipboardSequenceNumber()}  光标：{CursorName()}");
        L.Add($"前台：{Show(GetForegroundWindow(), ProcOf)}");

        // 收场：只有确实出现了「覆盖层」形状的窗口才按 Esc，避免误关用户的正常窗口
        if (overlay != IntPtr.Zero && IsWindow(overlay))
        {
            SendKey(0x1B, false);
            SendKey(0x1B, true);
            Sleep(250);
            L.Add($"清场：检测到覆盖层 {overlay}，已按 Esc（窗还活着={IsWindow(overlay)}）");
        }
        else
        {
            L.Add("清场：未检测到覆盖层形状的窗口，没有按 Esc");
        }

        Dump(L);
    }

    private static void Dump(List<string> lines)
    {
        try
        {
            Paths.EnsureDir(Paths.Temp);
            var path = Path.Combine(Paths.Temp, $"hktrace-{Paths.Stamp()}.log");
            File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
            Log.Info("dev.hktrace", "hotkey", "窗口取证结束", Paths.Relative(path));
        }
        catch (Exception ex)
        {
            Log.Error("dev.hktrace", "hotkey", "写入取证结果失败", ex);
        }
    }

    private static string Show(IntPtr h, Func<int, string> proc)
    {
        if (h == IntPtr.Zero) return "(无)";
        GetWindowThreadProcessId(h, out var pid);
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return $"{h} {proc((int)pid)} [{sb}]";
    }

    // ── 窗口快照 ────────────────────────────────────────────────

    private sealed class WinSnap
    {
        public IntPtr Hwnd;
        public int Pid;
        public string Proc = "";
        public string Cls = "";
        public string Title = "";
        public int X, Y, Wd, Ht;
        public long Style, ExStyle;
        public bool Visible, Iconic, Cloaked;
        public IntPtr Owner;


        public bool HasCaption => (Style & 0x00C00000L) == 0x00C00000L;
        public bool TopMost => (ExStyle & 0x00000008L) != 0;
        public bool Layered => (ExStyle & 0x00080000L) != 0;
        public bool ToolWindow => (ExStyle & 0x00000080L) != 0;
        public bool NoActivate => (ExStyle & 0x08000000L) != 0;

        public string Describe(Func<int, string> proc)
        {
            return $"{Hwnd} {proc(Pid)} [{Cls}] 标题「{Title}」 {Wd}×{Ht}@({X},{Y})"
                 + $" style=0x{Style:X8} ex=0x{ExStyle:X8}"
                 + $" 可见={Visible} 最小化={Iconic} 遮蔽={Cloaked} owner={Owner}"
                 + $" 标题栏={HasCaption} 置顶={TopMost} 分层={Layered} 工具窗={ToolWindow}";
        }

        /// <summary>「像全屏覆盖层」的粗判据，只用于决定要不要按 Esc 收场，不参与产品判定。</summary>
        public bool LooksLikeOverlay()
        {
            if (!Visible || Iconic) return false;
            int vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
            if (vw <= 0 || vh <= 0) return false;
            return Wd >= vw * 0.8 && Ht >= vh * 0.8;
        }
    }

    private static List<WinSnap> Snap(int selfPid)
    {
        var list = new List<WinSnap>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == 0 || pid == (uint)selfPid) return true;
            if (!GetWindowRect(h, out var r)) return true;

            var w = new WinSnap
            {
                Hwnd = h,
                Pid = (int)pid,
                Cls = ClassOf(h),
                Title = TitleOf(h),
                X = r.Left, Y = r.Top,
                Wd = r.Right - r.Left, Ht = r.Bottom - r.Top,
                Style = GetWindowLongPtr(h, -16).ToInt64(),
                ExStyle = GetWindowLongPtr(h, -20).ToInt64(),
                Visible = IsWindowVisible(h),
                Iconic = IsIconic(h),
                Owner = GetWindow(h, 4),
                Cloaked = IsCloaked(h)
            };
            list.Add(w);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string TitleOf(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static bool IsCloaked(IntPtr h)
    {
        try
        {
            if (DwmGetWindowAttribute(h, 14, out int v, sizeof(int)) != 0) return false;
            return v != 0;
        }
        catch { return false; }
    }

    private static string CursorName()
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.hCursor == IntPtr.Zero) return "?";

        // 系统光标句柄与 LoadCursor(NULL, IDC_*) 返回的是同一个共享句柄
        (int id, string name)[] known =
        {
            (32512, "箭头"), (32513, "文本I"), (32514, "等待"), (32515, "十字"),
            (32516, "上箭头"), (32642, "斜向缩放"), (32643, "斜向缩放2"),
            (32644, "水平缩放"), (32645, "垂直缩放"), (32646, "移动"), (32648, "禁止"),
            (32649, "手型"), (32650, "链接选择"), (32651, "帮助")
        };
        foreach (var (id, name) in known)
            if (LoadCursor(IntPtr.Zero, (IntPtr)id) == ci.hCursor) return name;
        return "自定义(" + ci.hCursor + ")";
    }

    // ── 注入 ────────────────────────────────────────────────────

    private static bool SendCombo(uint mods, uint vk)
    {
        var seq = new List<(int vk, bool up)>();
        if ((mods & HotkeyText.MOD_CONTROL) != 0) seq.Add((0xA2, false));
        if ((mods & HotkeyText.MOD_SHIFT) != 0) seq.Add((0xA0, false));
        if ((mods & HotkeyText.MOD_ALT) != 0) seq.Add((0xA4, false));
        if ((mods & HotkeyText.MOD_WIN) != 0) seq.Add((0x5B, false));
        seq.Add(((int)vk, false));
        seq.Add(((int)vk, true));
        if ((mods & HotkeyText.MOD_WIN) != 0) seq.Add((0x5B, true));
        if ((mods & HotkeyText.MOD_ALT) != 0) seq.Add((0xA4, true));
        if ((mods & HotkeyText.MOD_SHIFT) != 0) seq.Add((0xA0, true));
        if ((mods & HotkeyText.MOD_CONTROL) != 0) seq.Add((0xA2, true));
        return Send(seq);
    }

    private static void ResetModifiers()
        => Send(new List<(int, bool)> { (0xA2, true), (0xA3, true), (0xA0, true), (0xA1, true), (0xA4, true), (0xA5, true), (0x5B, true), (0x5C, true) });

    private static bool SendKey(int vk, bool up) => Send(new List<(int, bool)> { (vk, up) });

    private static bool Send(List<(int vk, bool up)> seq)
    {
        if (seq.Count == 0) return true;
        var inputs = new INPUT[seq.Count];
        for (int i = 0; i < seq.Count; i++)
            inputs[i] = new INPUT
            {
                Type = 1,
                U = new InputUnion { Ki = new KEYBDINPUT { WVk = (ushort)seq[i].vk, Flags = seq[i].up ? 2u : 0u } }
            };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length) Log.Warn("dev.hktrace", "SendInput", "注入被拒绝", "win32", Marshal.GetLastWin32Error().ToString());
        return sent == inputs.Length;
    }

    /// <summary>不冻界面地等（本工具在 UI 线程跑，用 Dispatcher 泵消息）。</summary>
    private static void Sleep(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    // ── P/Invoke ───────────────────────────────────────────────

    private delegate bool EnumProc(IntPtr hwnd, IntPtr l);
    private delegate bool MonitorProc(IntPtr mon, IntPtr hdc, ref RECT r, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint Type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        // 必须带上 MOUSEINPUT：联合体大小按最大的成员算（32 字节），
        // 只写 KEYBDINPUT 会让 INPUT 从 40 字节缩到 32 字节，SendInput 直接返回 0（ERROR_INVALID_PARAMETER）。
        [FieldOffset(0)] public KEYBDINPUT Ki;
        [FieldOffset(0)] public MOUSEINPUT Mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort WVk, WScan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorProc p, IntPtr d);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder b, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder b, int n);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr inst, IntPtr name);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] i, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
}
#endif
