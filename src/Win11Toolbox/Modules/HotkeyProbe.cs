using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>响应窗口的形状类型。</summary>
public enum RespKind
{
    Unknown = 0,

    /// <summary>全屏覆盖层：截图 / 取色 / 录屏 / 标注 这类一次性的遮罩窗口。</summary>
    Overlay = 1,

    /// <summary>普通应用窗口：主界面、面板、对话框。</summary>
    Window = 2
}

/// <summary>
/// 一次「实测归因」的结果。
///
/// 为什么需要这个东西：Windows 从来没有提供「查询某个组合键被哪个程序注册」的 API。
/// RegisterHotKey 只告诉你「被别人占了」，GetLastWin32Error 也只给 1409，拿不到是谁。
/// 微信、QQ、输入法这类程序的热键是进程运行时注册的，注册表里一个字都不写。
/// 所以「占用者」这个名字只能靠**真实按下一次，看谁响应**来取证。
/// </summary>
public sealed class ProbeHit
{
    /// <summary>是否观察到有程序响应（开了新窗口 / 前台被改）。</summary>
    public bool Responded { get; set; }

    /// <summary>进程名，如 Weixin.exe。</summary>
    public string ProcessName { get; set; } = "";

    /// <summary>exe 完整路径（拿不到时为空，不编造）。</summary>
    public string ExePath { get; set; } = "";

    /// <summary>产品名，如「微信」。取文件版本信息，取不到退回进程名。</summary>
    public string AppName { get; set; } = "";

    /// <summary>推断出的作用，如「截图（区域选择）」。推不出就留空，只用证据说话。</summary>
    public string Action { get; set; } = "";

    /// <summary>响应窗口属于覆盖层还是普通窗口 —— 作用名就是从这里推出来的。</summary>
    public RespKind Kind { get; set; } = RespKind.Unknown;

    public string WindowClass { get; set; } = "";
    public string WindowTitle { get; set; } = "";

    /// <summary>响应窗口是否覆盖了整个虚拟屏幕（多屏拼接）—— 覆盖层的第一判据。</summary>
    public bool CoversVirtual { get; set; }

    /// <summary>兼容旧字段：等价于 CoversVirtual。</summary>
    public bool Fullscreen { get; set; }

    /// <summary>窗口是否没有标题栏。覆盖层都是无边框的，普通窗口都带标题栏。</summary>
    public bool Borderless { get; set; }

    /// <summary>响应窗口是否带 WS_EX_LAYERED（半透明覆盖层）。</summary>
    public bool Layered { get; set; }

    public bool TopMost { get; set; }
    public bool ToolWindow { get; set; }

    /// <summary>窗口是注入后新建的（true）还是原本就存在、只是被重新显示（false）。</summary>
    public bool IsNewWindow { get; set; }

    /// <summary>响应窗口当时是否在前台。</summary>
    public bool Foreground { get; set; }

    /// <summary>同一进程在这次响应里新建了几个窗口（截图工具往往一次弹一整套工具栏）。</summary>
    public int NewWindowCount { get; set; }

    public int WinW { get; set; }
    public int WinH { get; set; }
    public int WinX { get; set; }
    public int WinY { get; set; }

    /// <summary>从注入到观察到响应的耗时。</summary>
    public int ElapsedMs { get; set; }

    /// <summary>多行证据，界面与日志都直接用它，便于人工复核。</summary>
    public string Evidence { get; set; } = "";

    /// <summary>探测后做的清场动作说明（例如自动按 Esc 关掉截图层）。</summary>
    public string Cleanup { get; set; } = "";

    public bool Usable => Responded && AppName.Length > 0;
}

/// <summary>
/// 判定用的窗口形状（纯数据，不含任何系统调用，便于自检逐条验证）。
///
/// v0.4.3 的核心教训：v0.4.2 只凭「是全屏 + 应用名在截图白名单里」就断言「截图」，
/// 于是 Ctrl+Alt+W（微信「打开主界面」，主窗口最大化 3208×1907）也被写成了「微信 · 截图」。
/// 真正能区分两者的信息一直都在：覆盖层**没有标题栏、占满整个虚拟屏、置顶**；
/// 主窗口**有标题栏、只占一块显示器、非置顶**。
/// </summary>
public readonly record struct WinShape(
    string Class,
    string Title,
    string AppName,
    int Width,
    int Height,
    bool CoversVirtualScreen,
    bool HasCaption,
    bool TopMost,
    bool Layered,
    bool ToolWindow,
    bool Foreground,
    bool IsNew,
    int NewWindowsOfPid,
    bool IsLargestOfPid);

/// <summary>
/// 作用推断规则。全部是纯函数：输入窗口形状，输出「覆盖层 / 普通窗口 + 作用名」。
/// 推不出就返回普通窗口 + 空作用，界面只显示占用者 —— 宁可不写，也不编一个「可能是截图」。
/// </summary>
public static class ProbeRules
{
    /// <summary>窗口类名/标题里出现这些词，基本可以直接认定是截图类 UI。</summary>
    private static readonly string[] ShotWords =
    {
        "screenshot", "screen snapshot", "screensnapshot", "screencap", "screengrab",
        "snip", "capture", "截图", "截屏"
    };

    private static readonly string[] RecordWords = { "record", "录制", "录屏" };

    /// <summary>名里就带「截图/录屏」的应用：出现全屏覆盖层时可以直接写出作用。</summary>
    private static readonly string[] ShotApps =
    {
        "微信", "wechat", "weixin", "截图", "snipaste", "pixpin", "sharex",
        "qq", "tim", "钉钉", "dingtalk", "飞书", "feishu", "lark", "企业微信", "wecom"
    };

    public static bool HasShotWord(string cls, string title)
    {
        var hay = (cls + " " + title).ToLowerInvariant();
        foreach (var w in ShotWords) if (hay.Contains(w)) return true;
        return false;
    }

    public static bool HasRecordWord(string cls, string title)
    {
        var hay = (cls + " " + title).ToLowerInvariant();
        foreach (var w in RecordWords) if (hay.Contains(w)) return true;
        return false;
    }

    public static bool IsShotApp(string app)
    {
        if (app.Length == 0) return false;
        var a = app.ToLowerInvariant();
        foreach (var n in ShotApps) if (a.Contains(n)) return true;
        return false;
    }

    /// <summary>
    /// 覆盖层的结构判据：**无标题栏 + 覆盖整个虚拟屏 + （置顶或分层）**。
    /// 三条同时成立时，微信截图、钉钉截图、系统截图工具的窗都会命中；
    /// 而最大化的主窗口必然带标题栏，一条就不成立 —— 这是 v0.4.2 误判的直接解药。
    /// </summary>
    public static bool IsOverlayShape(in WinShape s)
        => !s.HasCaption && s.CoversVirtualScreen && (s.TopMost || s.Layered);

    public static RespKind Classify(in WinShape s, out string action)
    {
        action = "";

        bool shot = HasShotWord(s.Class, s.Title);
        bool rec = HasRecordWord(s.Class, s.Title);
        bool overlay = IsOverlayShape(s);

        // ① 覆盖层：先看它是不是截图/录屏，再看应用本身有没有能力
        if (overlay)
        {
            if (rec) { action = "录屏（区域选择）"; return RespKind.Overlay; }
            if (shot || IsShotApp(s.AppName)) { action = "截图（区域选择）"; return RespKind.Overlay; }
            action = "全屏覆盖层（截图 / 取色 / 录屏）";
            return RespKind.Overlay;
        }

        // ② 普通窗口。名字里带截图词、但带标题栏的，是截图工具的编辑器窗口，不是取景框。
        if (shot) { action = "打开截图窗口"; return RespKind.Window; }
        if (rec) { action = "打开录屏窗口"; return RespKind.Window; }

        // ③ 主界面判据：带标题栏、不置顶、且是该进程最大的普通窗口
        if (s.HasCaption && !s.TopMost && !s.ToolWindow && s.IsLargestOfPid)
        {
            action = "呼出主界面";
            return RespKind.Window;
        }

        action = "打开窗口";
        return RespKind.Window;
    }
}

/// <summary>
/// 热键实测归因（v0.4.2 引入，v0.4.3 重写判定）。
///
/// 手段：向系统注入一次该组合键，在随后约 2.8 秒内观察
///   ① 前台是否换成别的进程（哪怕那个窗口还没显示出来 —— 钉钉截图助手就是先设前台再 ShowWindow）
///   ② 是否冒出新的顶层窗口 / 旧窗口由隐藏变可见 / 旧窗口突然撑大。
///
/// v0.4.3 的两处关键修正：
///   · **不再过滤 WS_EX_TOOLWINDOW**：钉钉截图助手（ScreenTool.exe）整套截图 UI 都是工具窗，
///     过滤掉就等于眼睛闭上了 —— 上一版 Ctrl+Shift+A 明明弹了截图却报「无响应」就是这个原因。
///   · **判定改用窗口结构特征**，不再靠「应用名白名单 + 是否全屏」：主窗口最大化时也「占满屏幕」，
///     结果微信的 Ctrl+Alt+W（打开主界面）被写成了「微信 · 截图」。
///
/// 安全边界：
///   · 只注入「我们刚刚自己捕获到的那一组键」，不注入任意用户输入；
///   · 注入前先抬一次所有修饰键，避免用户还按着 Ctrl/Alt 导致状态错乱；
///   · 只有判定为覆盖层时才补按 Esc 收场，并把动作写进日志与详情。
/// </summary>
public static class HotkeyProbe
{
    /// <summary>
    /// 观察窗口。微信截图窗 150~400ms 出现；系统截图工具冷启动 885ms；
    /// 钉钉截图助手（独立 exe，冷启动更慢）实测超过 1.8 秒 —— v0.4.2 的「无响应」就是等太短。
    /// </summary>
    private const int WatchMs = 2800;

    private const int PollMs = 70;

    /// <summary>找到强命中后再观察这么久，等覆盖层展开动画稳定（尺寸会从 800×600 撑到全屏）。</summary>
    private const int SettleAfterHitMs = 260;

    /// <summary>小于这个面积的窗口（气泡提示、托盘浮窗）不当响应。</summary>
    private const int MinArea = 100 * 100;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_CAPTION = 0x00C00000;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const long WS_EX_TOPMOST = 0x00000008;
    private const long WS_EX_LAYERED = 0x00080000;

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;

    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
    private const int VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4, VK_RMENU = 0xA5;
    private const int VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const int VK_ESCAPE = 0x1B;

    /// <summary>
    /// 实测一组组合键，返回谁响应了。永不抛异常：探测失败时返回 Responded=false，
    /// 调用方据此保留原来的「未知」结论，绝不把失败编造成一个应用程序名。
    /// </summary>
    public static ProbeHit Fire(uint mods, uint vk)
    {
        var hit = new ProbeHit();
        var combo = HotkeyText.Compose(mods, vk);

        try
        {
            int self = Environment.ProcessId;

            // ① 抬一次修饰键：用户刚按下 Ctrl+Alt+A，此刻可能还按着；不清理会让注入序列错乱。
            ResetModifiers();
            Settle(90);

            // ② 基线快照：连不可见的窗口一起记。
            // 系统截图工具第二次触发时会复用同一个窗口（只是重新显示），只记「可见窗口」会漏判。
            var before = new Dictionary<IntPtr, Win>();
            foreach (var w in Snap(self)) before[w.Hwnd] = w;

            var fgBefore = GetForegroundWindow();

            // ③ 注入
            var sw = Stopwatch.StartNew();
            if (!SendCombo(mods, vk))
            {
                hit.Evidence = "注入失败（SendInput 被拒绝，可能被安全软件拦截）";
                Log.Warn("hotkey.replay", combo, "实测注入失败", "SendInput", Marshal.GetLastWin32Error().ToString());
                return hit;
            }

            // ④ 观察
            var cands = new Dictionary<IntPtr, Cand>();
            var newPerPid = new Dictionary<int, int>();
            int strongAt = -1;
            int normalAt = -1;
            // 只观察到「前台切到了某个已可见的旧窗口」时记下进程名：这不足以认定占用者，
            // 但值得写进证据，否则用户看到「没有任何响应」会以为程序没看。
            string focusOnly = "";

            while (sw.ElapsedMilliseconds < WatchMs)
            {
                Settle(PollMs);
                int t = (int)sw.ElapsedMilliseconds;
                var now = Snap(self);

                // (a) 前台换到了别的进程 —— 线索，但不是结论。
                // 注意这里**不要求窗口已经可见**：钉钉截图助手先把覆盖层设为前台，再 ShowWindow，
                // 上一版因为 IsWindowVisible 判断把这一段整个丢掉了。
                //
                // 但「前台换了人」单独不够用：按 Win 类组合键时开始菜单会短暂抢走前台，
                // 松手后系统把前台「还」给原来的程序 —— 把这次归还当成响应，就会把随便一个程序
                // 判成占用者（v0.4.4 实测踩过：Win+Shift+A 把当时的前台窗口判成了占用者，还落进了实测库）。
                // 所以这里要求同时有窗口结构变化：该窗口是新建的、注入前不可见、或当时是最小化状态。
                var fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != fgBefore)
                {
                    GetWindowThreadProcessId(fg, out var fgPid);
                    if (fgPid != 0 && fgPid != (uint)self)
                    {
                        before.TryGetValue(fg, out var fgOld);
                        bool structural = fgOld == null || !fgOld.Visible || fgOld.Iconic;
                        if (structural)
                        {
                            var c = Take(cands, fg, self, t);
                            if (c != null) c.Foreground = true;
                        }
                        else if (focusOnly.Length == 0)
                        {
                            focusOnly = Describe(fg)?.ProcessName ?? "";
                        }
                    }
                }

                // (b) 新窗口 / 旧窗口重新显示 / 旧窗口突然撑大
                foreach (var w in now)
                {
                    before.TryGetValue(w.Hwnd, out var old);
                    bool isNew = old == null;
                    bool becameVisible = old is { Visible: false } && w.Visible && !w.Iconic;
                    bool grew = old is { Visible: true }
                                && Area(w) > Area(old) * 3 / 2
                                && Area(w) >= ScreenArea() * 0.25;
                    if (!isNew && !becameVisible && !grew) continue;

                    // 小窗与输入法候选窗不算响应（0×0 的 IME、提示气泡）
                    if (!Meaningful(w)) continue;

                    var c = Take(cands, w.Hwnd, self, t);
                    if (c == null) continue;
                    c.IsNew |= isNew;
                    if (isNew && !c.CountedAsNew) { c.CountedAsNew = true; newPerPid[w.Pid] = newPerPid.GetValueOrDefault(w.Pid) + 1; }
                }

                // 命中强证据后再等一小会儿，让覆盖层的展开动画把尺寸撑到位
                if (strongAt < 0 && cands.Values.Any(c => c.Info != null && IsStrong(c.Info)))
                    strongAt = t;
                else if (strongAt >= 0 && t - strongAt >= SettleAfterHitMs)
                    break;

                // 普通窗口（有标题栏、非置顶）稳定 500ms、且始终没有覆盖层出现 → 不必等满 2.8 秒。
                // 截图类覆盖层要么瞬间就出来，要么会先把前台抢走（钉钉截图助手），
                // 所以「前台是普通窗口且一直没有覆盖层」基本可以收工了，否则每次捕获都要干等 3 秒。
                bool overlaySeen = cands.Values.Any(c => c.Info != null && c.Info.Visible && IsOverlayLike(c.Info));
                if (!overlaySeen)
                {
                    bool normalFront = cands.Values.Any(c => c.Foreground && c.Info is { Visible: true } n
                                                            && HasCaption(n.Style) && (n.Ex & WS_EX_TOPMOST) == 0);
                    if (normalFront && normalAt < 0) normalAt = t;
                    if (normalAt >= 0 && t - normalAt >= 500) break;
                }
            }

            if (cands.Count == 0)
            {
                hit.Evidence = focusOnly.Length > 0
                    ? $"注入后 {WatchMs} ms 内没有窗口结构变化（无新窗口、无窗口由隐藏变可见、无最小化还原）。\n"
                      + $"期间前台切到过「{focusOnly}」，但那个窗口在注入前就已经可见，"
                      + "这多半是系统把前台还给了原来的程序，不足以认定它是占用者。\n"
                      + "可能是：该键由驱动或服务层消费、响应方在后台没有窗口、或者注册了却什么都不做。"
                    : $"注入后 {WatchMs} ms 内没有任何窗口响应（前台未变、无新窗口、无窗口由隐藏变可见）。"
                      + "可能是：该键由驱动或服务层消费、响应方在后台没有窗口、或被安全软件拦截。";
                Log.Info("hotkey.replay", combo, "实测无响应", $"watch={WatchMs}ms focusOnly={focusOnly}");
                return hit;
            }

            // ⑤ 选目标：刷新一次候选窗口的实时状态，再按证据强度打分
            var all = Snap(self);
            var largestOfPid = LargestOfPid(all);
            Cand? best = null;
            int bestScore = int.MinValue;
            var shapes = new Dictionary<IntPtr, WinShape>();

            foreach (var c in cands.Values)
            {
                if (c.Info == null) continue;
                var live = all.FirstOrDefault(w => w.Hwnd == c.Hwnd);
                if (live != null) c.Info = Merge(c.Info, live);

                var shape = ToShape(c, newPerPid, largestOfPid);
                shapes[c.Hwnd] = shape;

                int score = Score(shape, c);
                if (score > bestScore) { bestScore = score; best = c; }
                Log.Info("hotkey.cand", combo,
                    $"候选 {c.Info.ProcessName} class={c.Info.Class} title={c.Info.Title}",
                    $"score={score} {shape.Width}x{shape.Height} virtual={shape.CoversVirtualScreen} caption={shape.HasCaption} top={shape.TopMost} fg={c.Foreground} new={c.IsNew}");
            }

            if (best?.Info == null || bestScore < 10)
            {
                hit.Evidence = $"注入后有 {cands.Count} 个窗口变化，但没有一个像「被这个组合键叫出来的」"
                             + "（都是小窗、输入法候选窗或与前台无关的窗口）。";
                Log.Info("hotkey.replay", combo, "实测无有效响应", $"cands={cands.Count} best={bestScore}");
                return hit;
            }

            var win = best.Info;
            var final = shapes.TryGetValue(win.Hwnd, out var fs) ? fs : ToShape(best, newPerPid, largestOfPid);
            var kind = ProbeRules.Classify(final, out var action);

            hit.Responded = true;
            hit.ElapsedMs = best.FirstSeen;
            hit.ProcessName = win.ProcessName;
            hit.ExePath = win.ExePath;
            hit.WindowClass = win.Class;
            hit.WindowTitle = win.Title;
            hit.Kind = kind;
            hit.CoversVirtual = final.CoversVirtualScreen;
            hit.Fullscreen = final.CoversVirtualScreen;
            hit.Borderless = !final.HasCaption;
            hit.Layered = final.Layered;
            hit.TopMost = final.TopMost;
            hit.ToolWindow = final.ToolWindow;
            hit.IsNewWindow = best.IsNew;
            hit.Foreground = best.Foreground;
            hit.NewWindowCount = newPerPid.GetValueOrDefault(win.Pid);
            hit.WinW = final.Width;
            hit.WinH = final.Height;
            hit.WinX = win.Rect.Left;
            hit.WinY = win.Rect.Top;
            hit.AppName = Display(win.AppName, win.ProcessName);
            hit.Action = action;

            // ⑥ 收尾：只有覆盖层才按 Esc —— 把用户的主界面按掉是更糟糕的错误
            if (kind == RespKind.Overlay)
            {
                SendKey(VK_ESCAPE, false);
                SendKey(VK_ESCAPE, true);
                Settle(260);
                bool gone = !IsWindow(win.Hwnd) || !IsWindowVisible(win.Hwnd);
                hit.Cleanup = gone
                    ? "已自动按 Esc 关闭该覆盖层"
                    : "已尝试按 Esc 关闭覆盖层，如果还在屏幕上请手动按 Esc";
            }

            hit.Evidence = BuildEvidence(hit, final);
            Log.Info("hotkey.replay", combo, "实测归因命中",
                $"app={hit.AppName} exe={hit.ProcessName} kind={hit.Kind} action={hit.Action} " +
                $"class={hit.WindowClass} {hit.WinW}x{hit.WinH} virtual={hit.CoversVirtual} " +
                $"caption={!hit.Borderless} top={hit.TopMost} new={hit.IsNewWindow} ms={hit.ElapsedMs}");
            return hit;
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.replay", combo, "实测归因异常", ex);
            hit.Evidence = "实测异常：" + ex.Message;
            return hit;
        }
    }

    // ── 打分与形状 ─────────────────────────────────────────────

    private sealed class Cand
    {
        public IntPtr Hwnd;
        public Win? Info;
        public bool Foreground;
        public bool IsNew;
        public bool CountedAsNew;

        /// <summary>第一次被观察到的时间（相对注入）。界面上的「响应耗时」用它，
        /// 不能用整个观察窗口时长 —— 那会把 76ms 就弹出来的窗口写成 2854ms。</summary>
        public int FirstSeen;
    }

    /// <summary>命中后用来判断「已经看到确定答案了，不用再等满 2.8 秒」。</summary>
    private static bool IsStrong(Win w)
    {
        if (!w.Visible) return false;
        return ProbeRules.HasShotWord(w.Class, w.Title) || IsOverlayLike(w);
    }

    /// <summary>形状上像不像覆盖层（不看类名/标题）。</summary>
    private static bool IsOverlayLike(Win w)
    {
        var shape = new WinShape(w.Class, w.Title, w.AppName, w.W, w.H,
            CoversVirtual(w.Rect), HasCaption(w.Style), (w.Ex & WS_EX_TOPMOST) != 0,
            (w.Ex & WS_EX_LAYERED) != 0, (w.Ex & WS_EX_TOOLWINDOW) != 0,
            false, false, 0, false);
        return ProbeRules.IsOverlayShape(shape);
    }

    private static int Score(in WinShape s, Cand c)
    {
        int score = 0;

        if (ProbeRules.HasShotWord(s.Class, s.Title)) score += 100;
        if (s.CoversVirtualScreen) score += 45;
        if (!s.HasCaption) score += 20;
        if (s.TopMost) score += 10;
        if (s.Layered) score += 5;
        if (s.ToolWindow) score += 4;
        if (c.Foreground) score += 25;
        if (c.IsNew) score += 5;
        if (s.NewWindowsOfPid >= 3) score += 15;   // 一次弹一整套工具栏 = 截图类 UI
        if (s.HasCaption) score -= 8;              // 普通应用窗口

        // 面积按屏幕占比分档：截图覆盖层与主界面都很大，200×200 的浮窗不该赢
        long area = (long)s.Width * s.Height;
        long screen = ScreenArea();
        if (area >= screen * 0.25) score += 12;
        else if (area < screen * 0.02) score -= 10;

        // 「SplashScreen / Hidden Window / 无标题」这类名字说明不了用途，别让它靠面积取胜
        if (s.Title.Length > 0 && !IsGenericTitle(s.Title)) score += 6;
        else if (IsGenericTitle(s.Title)) score -= 6;

        if (ProbeRules.HasRecordWord(s.Class, s.Title)) score += 60;
        return score;
    }

    private static WinShape ToShape(Cand c, Dictionary<int, int> newPerPid, Dictionary<int, long> largestOfPid)
    {
        var w = c.Info!;
        long largest = largestOfPid.GetValueOrDefault(w.Pid);
        return new WinShape(
            w.Class, w.Title, w.AppName, w.W, w.H,
            CoversVirtual(w.Rect),
            HasCaption(w.Style),
            (w.Ex & WS_EX_TOPMOST) != 0,
            (w.Ex & WS_EX_LAYERED) != 0,
            (w.Ex & WS_EX_TOOLWINDOW) != 0,
            c.Foreground, c.IsNew,
            newPerPid.GetValueOrDefault(w.Pid),
            Area(w) >= largest && largest > 0);
    }

    private static Dictionary<int, long> LargestOfPid(List<Win> all)
    {
        var map = new Dictionary<int, long>();
        foreach (var w in all)
        {
            if (!w.Visible || w.Iconic) continue;
            long a = Area(w);
            map[w.Pid] = Math.Max(map.GetValueOrDefault(w.Pid), a);
        }
        return map;
    }

    private static string BuildEvidence(ProbeHit h, in WinShape s)
    {
        var sb = new StringBuilder();
        sb.Append("进程 ").Append(h.ProcessName);
        if (h.ExePath.Length > 0) sb.Append("（").Append(h.ExePath).Append('）');
        sb.Append('\n');

        sb.Append("窗口类名 ").Append(h.WindowClass.Length > 0 ? h.WindowClass : "-");
        if (h.WindowTitle.Length > 0) sb.Append(" 标题「").Append(h.WindowTitle).Append('」');
        sb.Append('\n');

        // 这一行是判定的原始依据：把「占虚拟屏多少、有没有标题栏、置不置顶、新开还是复用」全摊开
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int pw = (int)Math.Round(h.WinW * 100.0 / vw);
        int ph = (int)Math.Round(h.WinH * 100.0 / vh);

        sb.Append("窗口 ").Append(h.WinW).Append('×').Append(h.WinH)
          .Append(" @(").Append(h.WinX).Append(',').Append(h.WinY).Append(')')
          .Append(" · 占虚拟屏 ").Append(pw).Append("%×").Append(ph).Append('%')
          .Append(h.Borderless ? " · 无标题栏" : " · 有标题栏")
          .Append(h.TopMost ? " · 置顶" : " · 非置顶")
          .Append(h.Layered ? " · 半透明" : "")
          .Append(h.ToolWindow ? " · 工具窗口" : "")
          .Append('\n');

        sb.Append("出现方式 ").Append(h.IsNewWindow
            ? "注入后新建的窗口"
            : "注入前已存在，注入后重新显示（或由隐藏变可见）");
        if (h.Foreground) sb.Append(" · 当时在前台");
        if (h.NewWindowCount >= 3) sb.Append(" · 同一进程一次弹出 ").Append(h.NewWindowCount).Append(" 个窗口");
        sb.Append('\n');

        sb.Append("判定依据 ").Append(DescribeJudgement(h));
        sb.Append('\n');

        sb.Append("响应耗时 ").Append(h.ElapsedMs).Append(" ms");
        if (h.Cleanup.Length > 0) sb.Append('\n').Append(h.Cleanup);
        return sb.ToString();
    }

    /// <summary>把「凭什么这么判」写成一句人能复核的话，且必须与窗口的真实属性一致。</summary>
    private static string DescribeJudgement(ProbeHit h)
    {
        if (h.Kind == RespKind.Overlay)
        {
            if (h.Borderless && h.CoversVirtual)
                return "无标题栏 + 占满整个虚拟屏" + (h.TopMost ? " + 置顶" : "")
                     + " = 全屏覆盖层（截图/取色类），不是普通应用窗口";
            return "窗口名带截图/录屏特征 = 截图类界面";
        }

        if (h.Action == "呼出主界面")
            return "有标题栏、非置顶、是该进程最大的普通窗口 = 应用主界面被呼出，不是截图覆盖层";

        var parts = new List<string>();
        parts.Add(h.CoversVirtual ? "占满虚拟屏" : "未占满虚拟屏");
        parts.Add(h.Borderless ? "无标题栏" : "有标题栏");
        parts.Add(h.TopMost ? "置顶" : "非置顶");
        return string.Join("、", parts) + " = 普通应用窗口（不是截图/录屏覆盖层）";
    }

    // ── 窗口枚举 ────────────────────────────────────────────────

    private sealed class Win
    {
        public IntPtr Hwnd;
        public int Pid;
        public RECT Rect;
        public long Style;
        public long Ex;
        public bool Visible;
        public bool Iconic;
        public bool Cloaked;
        public string Class = "";
        public string Title = "";
        public string ProcessName = "";
        public string ExePath = "";
        public string AppName = "";

        public int W => Math.Max(0, Rect.Right - Rect.Left);
        public int H => Math.Max(0, Rect.Bottom - Rect.Top);
    }

    private static long Area(Win w) => (long)w.W * w.H;
    private static int ScreenArea() => Math.Max(1, GetSystemMetrics(SM_CXSCREEN) * GetSystemMetrics(SM_CYSCREEN));
    private static bool HasCaption(long style) => (style & WS_CAPTION) == WS_CAPTION;

    /// <summary>
    /// 光快照：只取差分需要的廉价字段（矩形 / 可见性 / 样式），**不过滤工具窗**。
    /// 类名和标题留到「这个窗口确实变了」时再取 —— 每次轮询都取 500 个窗口的标题太贵。
    /// </summary>
    private static List<Win> Snap(int selfPid)
    {
        var list = new List<Win>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == 0 || pid == (uint)selfPid) return true;
            if (!GetWindowRect(h, out var r)) return true;

            list.Add(new Win
            {
                Hwnd = h,
                Pid = (int)pid,
                Rect = r,
                Style = GetWindowLongPtr(h, GWL_STYLE).ToInt64(),
                Ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64(),
                Visible = IsWindowVisible(h),
                Iconic = IsIconic(h),
                Cloaked = IsCloaked(h)
            });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>补全类名/标题/进程信息（只对候选窗口调用）。</summary>
    private static Win Describe(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var pid);
        GetWindowRect(h, out var r);
        var w = new Win
        {
            Hwnd = h,
            Pid = (int)pid,
            Rect = r,
            Style = GetWindowLongPtr(h, GWL_STYLE).ToInt64(),
            Ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64(),
            Visible = IsWindowVisible(h),
            Iconic = IsIconic(h),
            Cloaked = IsCloaked(h),
            Class = ClassOf(h),
            Title = TitleOf(h)
        };
        FillProcess(w);
        return w;
    }

    private static Cand? Take(Dictionary<IntPtr, Cand> cands, IntPtr h, int selfPid, int nowMs)
    {
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == 0 || pid == (uint)selfPid) return null;

        if (!cands.TryGetValue(h, out var c))
        {
            c = new Cand { Hwnd = h, Info = Describe(h), FirstSeen = nowMs };
            cands[h] = c;
        }
        else
        {
            // 刷新：覆盖层的尺寸会在几百毫秒内从 800×600 撑到全屏
            var fresh = Describe(h);
            if (c.Info != null) c.Info = Merge(c.Info, fresh);
            else c.Info = fresh;
        }
        return c;
    }

    /// <summary>用新快照补上旧快照缺失的类名/标题/进程信息（廉价字段以新快照为准）。</summary>
    private static Win Merge(Win old, Win fresh)
    {
        fresh.Class = old.Class.Length > 0 ? old.Class : fresh.Class;
        fresh.Title = old.Title.Length > 0 ? old.Title : fresh.Title;
        fresh.ProcessName = old.ProcessName.Length > 0 ? old.ProcessName : fresh.ProcessName;
        fresh.ExePath = old.ExePath.Length > 0 ? old.ExePath : fresh.ExePath;
        fresh.AppName = old.AppName.Length > 0 ? old.AppName : fresh.AppName;
        return fresh;
    }

    /// <summary>
    /// 输入法 / 文本服务框架的辅助窗口。它们会跟着任何前台变化一起出现，
    /// 而且经常是「无标题栏 + 置顶 + 半透明」，如果参与打分会把真正的应用窗口挤掉
    /// （实测：小米文件搜索的 CiceroUIWndFrame 200×200 一度盖过了 1600×1080 的搜索窗口）。
    /// </summary>
    private static bool IsHelperClass(string cls)
    {
        foreach (var k in new[] { "IME", "MSCTF", "Cicero", "TextServices", "InputSwitch" })
            if (cls.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsGenericTitle(string title)
        => title.Equals("SplashScreen", StringComparison.OrdinalIgnoreCase)
        || title.Equals("Hidden Window", StringComparison.OrdinalIgnoreCase)
        || title.Equals("无标题", StringComparison.OrdinalIgnoreCase)
        || title.Equals("Default IME", StringComparison.OrdinalIgnoreCase);

    /// <summary>输入法候选窗、0×0 窗口、气泡提示不算「响应」。</summary>
    private static bool Meaningful(Win w)
    {
        if (w.Cloaked) return false;
        var cls = w.Class.Length > 0 ? w.Class : ClassOf(w.Hwnd);
        if (IsHelperClass(cls)) return false;

        int area = w.W * w.H;
        if (area >= MinArea) return true;

        // 小窗只有在名字明确指向截图/录屏时才算（有些工具先建一个小的取景框再撑大）
        var title = w.Title.Length > 0 ? w.Title : TitleOf(w.Hwnd);
        return ProbeRules.HasShotWord(cls, title) || ProbeRules.HasRecordWord(cls, title);
    }

    /// <summary>
    /// 是否覆盖整个虚拟屏（多屏拼接）。
    /// 这是覆盖层与「最大化主窗口」的分水岭：主窗口只占一块显示器，覆盖层铺满所有屏。
    /// 单屏机器上两者面积接近，靠「无标题栏 + 置顶」再分开。
    /// </summary>
    private static bool CoversVirtual(RECT r)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 0 || vh <= 0) return false;

        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        return w >= vw * 0.95 && h >= vh * 0.95
            && r.Left <= vx + vw * 0.03 && r.Top <= vy + vh * 0.03;
    }

    /// <summary>
    /// 进程名 → 中文显示名。
    ///
    /// 为什么必须有一张表：微信 4.x 的 Weixin.exe 里 FileDescription 和 ProductName 都只写着
    /// "Weixin"，版本信息里没有任何中文。用户要在列表里看到「微信」，就只能靠这张确定的别名表。
    /// 这不是猜测 —— 每条都是「进程名 ↔ 产品名」的固定对应，不做模糊推断。
    /// 想补别的应用，往 data\hotkey-aliases.json 加 { "进程名": "显示名" } 即可，不用改代码。
    /// </summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weixin"] = "微信",
        ["wechat"] = "微信",
        ["wechatappex"] = "微信（小程序）",
        ["wechatscreenshotwnd"] = "微信",
        ["snippingtool"] = "截图工具",
        ["screenclippinghost"] = "截图工具",
        ["screensketch"] = "截图工具",
        ["snipaste"] = "Snipaste",
        ["pixpin"] = "PixPin",
        ["sharex"] = "ShareX",
        ["qq"] = "QQ",
        ["tim"] = "TIM",
        ["dingtalk"] = "钉钉",
        ["feishu"] = "飞书",
        ["lark"] = "飞书",
        ["explorer"] = "Windows 资源管理器",
        ["taskmgr"] = "任务管理器",
        ["searchhost"] = "Windows 搜索",
        ["systemsettings"] = "Windows 设置",
        ["shellexperiencehost"] = "Windows 外壳",
        ["textinputhost"] = "输入法",
        ["wangyiyunmusic"] = "网易云音乐",
        ["cloudmusic"] = "网易云音乐",
        ["qqlive"] = "腾讯视频",
        ["potplayermini64"] = "PotPlayer",
        ["potplayermini"] = "PotPlayer",
        ["everything"] = "Everything",
        ["bandizip"] = "Bandizip",
        ["360zip"] = "360压缩",
        ["winrar"] = "WinRAR",
        ["7zfm"] = "7-Zip",
        ["code"] = "VS Code",
        ["devenv"] = "Visual Studio",
        ["idea64"] = "IntelliJ IDEA",
        ["hbuilderx"] = "HBuilderX"
    };

    private static readonly Dictionary<string, string> UserAliases = LoadUserAliases();

    private static Dictionary<string, string> LoadUserAliases()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(Paths.HotkeyAliases)) return map;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Paths.HotkeyAliases));
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return map;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var v = p.Value.GetString();
                if (!string.IsNullOrWhiteSpace(v)) map[p.Name] = v!;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("hotkey.alias", Paths.Relative(Paths.HotkeyAliases), "别名表读取失败，用内置表", "fallback", ex.Message);
        }
        return map;
    }

    /// <summary>把产品名/进程名换成用户能认出来的中文名；没有映射就返回原值。</summary>
    public static string Display(string? appName, string processName)
    {
        var bare = Path.GetFileNameWithoutExtension(processName);

        if (bare.Length > 0 && UserAliases.TryGetValue(bare, out var u1)) return u1;
        if (appName is { Length: > 0 } && UserAliases.TryGetValue(appName, out var u2)) return u2;
        if (bare.Length > 0 && Aliases.TryGetValue(bare, out var b1)) return b1;
        if (appName is { Length: > 0 } && Aliases.TryGetValue(appName, out var b2)) return b2;

        return CleanAppName(appName, processName);
    }

    private static string CleanAppName(string? desc, string processName)
    {
        var s = (desc ?? "").Trim();
        if (s.Length > 0)
        {
            foreach (var tail in new[] { " 主程序", " Application", " (x64)", " (x86)" })
                if (s.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
                    s = s[..^tail.Length].Trim();
            if (s.Length > 0) return s;
        }
        var bare = Path.GetFileNameWithoutExtension(processName);
        return bare.Length > 0 ? bare : processName;
    }

    private static void FillProcess(Win w)
    {
        try
        {
            using var p = Process.GetProcessById(w.Pid);
            w.ProcessName = p.ProcessName + ".exe";
            try { w.ExePath = p.MainModule?.FileName ?? ""; }
            catch { w.ExePath = ""; }   // 提权进程拿不到路径，不算失败
            w.AppName = w.ExePath.Length > 0 ? (Sys.FileVersionName(w.ExePath) ?? "") : "";
        }
        catch
        {
            w.ProcessName = "pid " + w.Pid;
        }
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

    // ── 注入 ────────────────────────────────────────────────────

    private static bool SendCombo(uint mods, uint vk)
    {
        var seq = new List<(int vk, bool up)>();

        if ((mods & HotkeyText.MOD_CONTROL) != 0) seq.Add((VK_LCONTROL, false));
        if ((mods & HotkeyText.MOD_SHIFT) != 0) seq.Add((VK_LSHIFT, false));
        if ((mods & HotkeyText.MOD_ALT) != 0) seq.Add((VK_LMENU, false));
        if ((mods & HotkeyText.MOD_WIN) != 0) seq.Add((VK_LWIN, false));

        seq.Add(((int)vk, false));
        seq.Add(((int)vk, true));

        // 逆序抬起
        if ((mods & HotkeyText.MOD_WIN) != 0) seq.Add((VK_LWIN, true));
        if ((mods & HotkeyText.MOD_ALT) != 0) seq.Add((VK_LMENU, true));
        if ((mods & HotkeyText.MOD_SHIFT) != 0) seq.Add((VK_LSHIFT, true));
        if ((mods & HotkeyText.MOD_CONTROL) != 0) seq.Add((VK_LCONTROL, true));

        return Send(seq);
    }

    /// <summary>把可能还按着的修饰键全部抬起，避免与注入序列叠加。</summary>
    private static void ResetModifiers()
    {
        var keys = new[]
        {
            VK_LCONTROL, VK_RCONTROL, VK_LSHIFT, VK_RSHIFT,
            VK_LMENU, VK_RMENU, VK_LWIN, VK_RWIN
        };
        Send(keys.Select(k => (k, true)).ToList());
    }

    private static bool SendKey(int vk, bool up) => Send(new List<(int, bool)> { (vk, up) });

    private static bool Send(List<(int vk, bool up)> seq)
    {
        if (seq.Count == 0) return true;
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
                        Flags = seq[i].up ? KEYEVENTF_KEYUP : 0,
                        // 方向键/Insert 等需要 EXTENDEDKEY，这里只发字母数字功能键，故不设
                        ExtraInfo = IntPtr.Zero
                    }
                }
            };
        }
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    /// <summary>
    /// 等待但不冻界面：用 DispatcherFrame 泵消息，界面在这段时间里仍能重绘。
    /// 这样用户看到的不是「未响应」，而是「正在观察…」。
    /// </summary>
    private static void Settle(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ms)
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    // ── P/Invoke ───────────────────────────────────────────────

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        // 必须带上 MOUSEINPUT：联合体按最大成员算（32 字节），只写 KEYBDINPUT 会让
        // INPUT 从 40 字节缩成 32 字节，SendInput 直接返回 0（ERROR_INVALID_PARAMETER）。
        [FieldOffset(0)] public KEYBDINPUT Ki;
        [FieldOffset(0)] public MOUSEINPUT Mi;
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

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder buf, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder buf, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int val, int size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    private static bool IsCloaked(IntPtr h)
    {
        // DWMWA_CLOAKED = 14：UWP 隐藏窗口、虚拟桌面上的其它桌面窗口都是「被遮蔽」，
        // 它们 IsWindowVisible 仍为 true，会把响应判定带偏。
        try { return DwmGetWindowAttribute(h, 14, out var v, sizeof(int)) == 0 && v != 0; }
        catch { return false; }
    }
}
