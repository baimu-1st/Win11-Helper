using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Win11Toolbox.Core;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>
/// 一次性按键捕获（需求 v0.3）：点「捕获」后弹一个小窗，用 WH_KEYBOARD_LL 底层钩子
/// 抓下一次真实按键，并把捕获期间的所有按键吞掉 —— 否则按下 Win+E 会真的打开资源管理器，
/// 按下 Alt+F4 会把窗关掉。
///
/// 为什么不用窗口的 PreviewKeyDown：
///   Win 组合键、Alt+Tab 这类由 shell 先处理，普通窗口根本收不到；底层钩子是唯一能在
///   应用动作发生之前看到并拦下来的位置。Ctrl+Alt+Del 属于安全注意序列，任何用户态钩子都
///   抓不到，这是系统限制，捕获窗里写明。
///
/// v0.4.1 修的两个根因（用户反馈「F12、Ctrl 之类常用键捕获不了，只有字母数字有反应」）：
///   1. 成败判定错了。原代码用 ShowDialog() 的返回值判断，而窗口关闭时从未设置 DialogResult，
///      WPF 一律返回 false —— 于是「真的抓到了 F12」也被当成取消丢掉，列表毫无变化。
///      现在一律以 Result 为准，DialogResult 只作为附加语义。
///   2. 修饰键状态读不到。捕获期间所有按键都被 return 1 吞掉，这些键不会进入系统输入流，
///      GetAsyncKeyState 对它们读数恒为 0 —— 按 Ctrl 时预览只有「…」，再按 A 时 mods 仍是 0，
///      于是只显示字母、永不完成捕获。现在改成在钩子回调里自己维护修饰键位掩码
///      （按下置位 / 弹起清位），完全不再依赖 GetAsyncKeyState。
/// </summary>
public static class HotkeyCapture
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int VK_ESCAPE = 0x1B;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    /// <summary>
    /// 弹出捕获窗并等待一次按键。返回 null = 用户取消 / 超时 / 钩子装不上。
    /// 必须在 UI 线程调用（ShowDialog 需要 STA）。
    /// </summary>
    public static (uint mods, uint vk)? Pick(Window? owner, string hint = "")
    {
        var win = new CaptureWindow(hint);
        if (owner is { IsLoaded: true })
        {
            win.Owner = owner;
            win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        win.ShowDialog();

        // 成败只看 Result。ShowDialog 的返回值在「未设置 DialogResult 就关闭」时恒为 false，
        // 拿它当判据会把真实捕获误当取消（v0.4.1 的根因之一）。
        var result = win.Result;

        if (result is { } r)
            Log.Info("hotkey.capture", HotkeyText.Compose(r.mods, r.vk), "捕获组合键", "ok");
        else
            Log.Info("hotkey.capture", "capture", "捕获组合键", "cancelled");
        return result;
    }

    /// <summary>捕获判定动作。</summary>
    internal enum CaptureAction
    {
        /// <summary>还不足以成为组合键：只更新预览文字，继续等。</summary>
        Preview,
        /// <summary>用户按 Esc 放弃。</summary>
        Cancel,
        /// <summary>拿到了完整的 (修饰键, 主键)。</summary>
        Captured
    }

    /// <summary>
    /// 捕获判定的纯规则（不含 UI、不含钩子）。
    ///
    /// 抽出来的理由：本次 bug 出在「UI 返回值判定」这种无法靠肉眼复核的地方。
    /// 把规则做成无副作用的静态方法，自检就能对 F12 / Ctrl / Ctrl+Alt+A / Esc 逐条断言，
    /// 而不是靠人手按一遍再猜。
    /// </summary>
    internal static class Rules
    {
        /// <summary>不带修饰键也能单独成键的虚拟键：F1~F24、PrintScreen、Pause。</summary>
        public static bool Standalone(uint vk) => vk is (>= 0x70 and <= 0x87) or 0x2C or 0x13;

        /// <summary>修饰键（含左右变体）。</summary>
        public static bool IsModifier(int vk) => vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN
            or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

        /// <summary>
        /// 处理一次「键按下」。mods 必须已经包含这个键本身（若它是修饰键），
        /// 调用方先在状态掩码里置位再调本方法，预览才能立刻显示「Ctrl + …」。
        /// </summary>
        public static (CaptureAction act, uint mods, uint vk, string text) KeyDown(int vk, uint mods)
        {
            uint v = unchecked((uint)vk);

            // Esc 单独按 = 取消；带修饰键的 Esc（Ctrl+Esc 之类）仍按组合键捕获
            if (vk == VK_ESCAPE && mods == 0) return (CaptureAction.Cancel, 0, 0, "");

            if (IsModifier(vk)) return (CaptureAction.Preview, 0, 0, ModsPreview(mods));

            // 裸字母 / 数字 / 方向键 / 符号：不当作组合键（多半是手滑），提示继续按
            if (mods == 0 && !Standalone(v))
                return (CaptureAction.Preview, 0, 0, HotkeyText.KeyName(v));

            return (CaptureAction.Captured, mods, v, HotkeyText.Compose(mods, v));
        }

        /// <summary>「Ctrl + Win + …」这样的半成品预览。</summary>
        public static string ModsPreview(uint mods)
        {
            if (mods == 0) return "…";
            var parts = new List<string>(5);
            if ((mods & HotkeyText.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((mods & HotkeyText.MOD_WIN) != 0) parts.Add("Win");
            if ((mods & HotkeyText.MOD_ALT) != 0) parts.Add("Alt");
            if ((mods & HotkeyText.MOD_SHIFT) != 0) parts.Add("Shift");
            parts.Add("…");
            return string.Join(" + ", parts);
        }

        /// <summary>
        /// 修饰键位掩码：按下置位、弹起清位。不用 GetAsyncKeyState 的原因见类注释第 2 条 ——
        /// 被钩子吞掉的键不会进入系统输入流，异步键状态读不到。
        /// </summary>
        public static uint Track(uint mods, int vk, bool down)
        {
            uint bit = vk switch
            {
                VK_CONTROL or 0xA2 or 0xA3 => HotkeyText.MOD_CONTROL,
                VK_MENU or 0xA4 or 0xA5 => HotkeyText.MOD_ALT,
                VK_SHIFT or 0xA0 or 0xA1 => HotkeyText.MOD_SHIFT,
                VK_LWIN or VK_RWIN => HotkeyText.MOD_WIN,
                _ => 0
            };
            if (bit == 0) return mods;
            return down ? mods | bit : mods & ~bit;
        }

        /// <summary>
        /// 钩子装上时先问一次系统当前按住了哪些修饰键 —— 这一侧没有「本地吞键」的干扰
        /// （按键发生在钩子安装之前），GetAsyncKeyState 在这里是可靠的。
        /// </summary>
        public static uint ReadSystemMods()
        {
            uint m = 0;
            if (Down(VK_CONTROL) || Down(0xA2) || Down(0xA3)) m |= HotkeyText.MOD_CONTROL;
            if (Down(VK_MENU) || Down(0xA4) || Down(0xA5)) m |= HotkeyText.MOD_ALT;
            if (Down(VK_SHIFT) || Down(0xA0) || Down(0xA1)) m |= HotkeyText.MOD_SHIFT;
            if (Down(VK_LWIN) || Down(VK_RWIN)) m |= HotkeyText.MOD_WIN;
            return m;
        }

        private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    private sealed class CaptureWindow : Window
    {
        private readonly TextBlock _comboText;
        private readonly TextBlock _sub;
        private HookProc? _proc;          // 必须留字段，否则委托被 GC 后钩子回调会崩
        private IntPtr _hook;
        private readonly System.Windows.Threading.DispatcherTimer _timer;
        private int _second = 12;

        /// <summary>本窗口内自己维护的修饰键位掩码。见类注释与 <see cref="Rules.Track"/>。</summary>
        private uint _mods;

        /// <summary>窗口是否已关闭，避免重复 Close / 设置 DialogResult 抛异常。</summary>
        private bool _done;

        public (uint mods, uint vk)? Result { get; private set; }

        public CaptureWindow(string hint)
        {
            Title = "捕获组合键";
            Width = 420;
            Height = 190;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            Background = System.Windows.Media.Brushes.Transparent;
            AllowsTransparency = true;

            var box = Ui.V(8);
            box.Margin = new Thickness(22, 18, 22, 18);
            box.Children.Add(Ui.Text("请按下要测的组合键", 15, "Text", FontWeights.SemiBold));
            box.Children.Add(Ui.Text(
                "捕获期间本程序会拦住所有按键，不会真的触发动作。" +
                (hint.Length > 0 ? hint : ""), 11.5, "Text3", null, true));

            _comboText = Ui.Text("…", 26, "Accent", FontWeights.SemiBold);
            _comboText.Margin = new Thickness(0, 6, 0, 2);
            box.Children.Add(_comboText);

            _sub = Ui.Text(SubHint(), 11, "Text3", null, true);
            box.Children.Add(_sub);

            var card = Ui.Card(box, new Thickness(0), "ModalBg", 10, "LineStrong");
            card.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 2,
                Opacity = 0.45,
                Color = System.Windows.Media.Colors.Black
            };
            Content = card;

            _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) =>
            {
                _second--;
                _sub.Text = SubHint();
                if (_second <= 0) Cancel();
            };

            Loaded += (_, _) => Install();
            Closed += (_, _) => Uninstall();
        }

        private string SubHint() =>
            "Esc 取消 · 需要至少一个修饰键（F1~F24 可单独使用）" +
            (_second > 0 ? $" · {_second} 秒后自动关闭" : "");

        private void Install()
        {
            // 先把「开窗这一刻已经按住」的修饰键记下来，例如用户先按住 Ctrl 再点捕获按钮
            _mods = Rules.ReadSystemMods();

            _proc = OnKey;
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                Log.Error("hotkey.capture", "SetWindowsHookEx", "安装键盘钩子", new InvalidOperationException($"Win32 {err}"));
                Dialog.Info("无法捕获", $"键盘钩子安装失败（Win32 {err}）。可能是安全软件拦截了全局钩子。");
                _done = true;
                Close();
                return;
            }
            _timer.Start();
        }

        private void Uninstall()
        {
            _timer.Stop();
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
            _proc = null;
        }

        private IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode < 0) return CallNextHookEx(_hook, nCode, wParam, lParam);

            var msg = (int)wParam;
            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var vk = (int)data.VkCode;

            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool up = msg is WM_KEYUP or WM_SYSKEYUP;

            // 先更新修饰键掩码：这样按下的若就是 Ctrl，下面预览能立刻显示「Ctrl + …」；
            // 弹起则清位，保证松开 Ctrl 后不会再误判成带修饰键的组合。
            if (down || up) _mods = Rules.Track(_mods, vk, down);

            if (down && !_done)
            {
                var (act, mods, captured, text) = Rules.KeyDown(vk, _mods);
                switch (act)
                {
                    case CaptureAction.Cancel:
                        Cancel();
                        break;
                    case CaptureAction.Preview:
                        _comboText.Text = text;
                        break;
                    case CaptureAction.Captured:
                        Finish(mods, captured, text);
                        break;
                }
            }

            return 1;   // 捕获期间吞掉所有键（按下、弹起、自动重复），避免漏到系统
        }

        private void Finish(uint mods, uint vk, string text)
        {
            if (_done) return;
            _done = true;

            Result = (mods, vk);
            _comboText.Text = text;

            // 钩子回调里直接 Close / 设 DialogResult 会重入消息循环，推到下一个消息周期做。
            // 设 DialogResult = true 会自动关闭窗口；万一窗口已不在对话框模式（异常路径），
            // 退回显式 Close，保证「捕获到了」这件事一定能被 Pick 读到（Result 已赋值）。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { DialogResult = true; }
                catch { Close(); }
            }));
        }

        private void Cancel()
        {
            if (_done) return;
            _done = true;

            Result = null;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { if (IsLoaded) DialogResult = false; }
                catch { /* 已在关闭流程中，忽略 */ }
                if (IsLoaded) Close();
            }));
        }
    }
}
