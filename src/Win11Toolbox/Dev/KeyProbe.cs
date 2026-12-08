#if DEBUG
using System.Runtime.InteropServices;

namespace Win11Toolbox.Dev;

/// <summary>
/// 按键注入探针（仅 DEBUG 自检使用）：装一个 WH_KEYBOARD_LL 钩子，用 SendInput 注入一段
/// 「按下 / 弹起」序列，把钩子实际收到的事件原样返回。
///
/// 存在的理由：v0.4.1 用户反馈「F12 捕获不了」。这里有两种完全不同的可能 ——
/// (a) 我们的 UI 把成功当取消丢了；(b) Windows 根本不让低级钩子看到 F12。
/// 前者改代码即可，后者要另想办法（例如提示用户换键）。只有注入实测能区分，
/// 所以这条断言不查代码、只查事实。
/// </summary>
internal static class KeyProbe
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint PM_REMOVE = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint INPUT_KEYBOARD = 1;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public POINT Pt;
        public uint LPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort WVk;
        public ushort WScan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint Msg;
        public ushort WParamL, WParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mi;
        [FieldOffset(0)] public KEYBDINPUT Ki;
        [FieldOffset(0)] public HARDWAREINPUT Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion U;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin,
        uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    /// <summary>把 (vk, down) 序列翻成 SendInput 需要的 INPUT 数组。</summary>
    private static INPUT[] Build(IReadOnlyList<(int vk, bool down)> seq)
    {
        var inputs = new INPUT[seq.Count];
        for (int i = 0; i < seq.Count; i++)
        {
            inputs[i] = new INPUT
            {
                Type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    Ki = new KEYBDINPUT
                    {
                        WVk = (ushort)seq[i].vk,
                        WScan = 0,
                        Flags = seq[i].down ? 0u : KEYEVENTF_KEYUP,
                        Time = 0,
                        ExtraInfo = IntPtr.Zero
                    }
                }
            };
        }
        return inputs;
    }

    /// <summary>
    /// 只注入、不装钩子。给「端到端验证」用：此时产品自己的捕获钩子正在监听，
    /// 探针若也装一个钩子会抢在它前面把键吞掉（钩子链里后装的先被调用），
    /// 结果就是被测对象永远收不到事件 —— 测出来是假失败。
    /// </summary>
    public static (uint sent, string error) Inject(IReadOnlyList<(int vk, bool down)> seq)
    {
        try
        {
            var inputs = Build(seq);
            var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            return (sent, sent == inputs.Length ? "" : $"只送出 {sent}/{inputs.Length}，Win32 {Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            return (0, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 注入一段按键序列，返回钩子实际收到的事件（vk + 是否按下）。
    /// 必须在有消息泵能力的线程调用（WPF UI 线程满足）。
    /// </summary>
    public static (List<(int vk, bool down)> events, string error) Run(IReadOnlyList<(int vk, bool down)> seq, int timeoutMs = 700)
    {
        var received = new List<(int vk, bool down)>();
        HookProc? proc = null;
        var hook = IntPtr.Zero;

        try
        {
            proc = (nCode, wParam, lParam) =>
            {
                if (nCode < 0) return CallNextHookEx(hook, nCode, wParam, lParam);

                var msg = (int)wParam;
                var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
                bool up = msg is WM_KEYUP or WM_SYSKEYUP;
                if (down || up) received.Add(((int)data.VkCode, down));

                // 自检期间的按键一律吞掉：注入的 Ctrl+F9 / F12 不能在别的应用里真的触发动作
                return 1;
            };

            hook = SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                return (received, $"SetWindowsHookEx 失败，Win32 {Marshal.GetLastWin32Error()}");

            var inputs = Build(seq);

            var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (sent != inputs.Length)
                return (received, $"SendInput 只送出 {sent}/{inputs.Length}，Win32 {Marshal.GetLastWin32Error()}");

            // 泵消息：低级钩子回调是跟着消息泵一起被调用的，不泵就永远收不到
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline && received.Count < seq.Count)
            {
                while (PeekMessage(out var m, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(ref m);
                    DispatchMessage(ref m);
                }
                System.Threading.Thread.Sleep(10);
            }

            return (received, "");
        }
        catch (Exception ex)
        {
            return (received, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            GC.KeepAlive(proc);
        }
    }
}
#endif
