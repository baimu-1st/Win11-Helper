using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

public sealed class HotkeyEntry
{
    public uint Mods { get; init; }
    public uint Vk { get; init; }
    public string Combo { get; init; } = "";
    public string KeyName { get; init; } = "";

    /// <summary>0 已占用 / 1 占用但认不出 / 2 未占用</summary>
    public int State { get; set; } = 2;

    /// <summary>0 系统自带 / 1 第三方应用 / 2 未知 / 3 空闲。分组只认这一项。</summary>
    public int Category { get; set; } = 3;

    public string App { get; set; } = "";
    public string Func { get; set; } = "";
    public string Error { get; set; } = "";

    /// <summary>认不出占用者时的推测文案（带「疑似」，不冒充事实）。</summary>
    public string Guess { get; set; } = "";

    /// <summary>
    /// 「未知」的成因归类，只填能证实的部分：系统保留（F12）/ 同族批量占用 / 单个程序占用。
    /// 为什么需要它：光写「未知」，用户没法判断该不该去查、去查谁。
    /// 这个字段回答的是「为什么不知道」，而不是「是谁」。
    /// </summary>
    public string Cause { get; set; } = "";

    /// <summary>点过「捕获」、真按了一次，但观察期内没有任何窗口响应。</summary>
    public bool TestedNoResponse { get; set; }

    /// <summary>
    /// 结论是怎么来的：实测 / 实测记录 / 人工表 / 内置表 / 推测。
    /// 界面据此标可信度 —— 用户需要知道「微信」是问出来的还是猜出来的。
    /// </summary>
    public string Source { get; set; } = "";

    /// <summary>实测证据（进程、窗口类名、尺寸、耗时、清场动作），多行文本。</summary>
    public string Evidence { get; set; } = "";

    /// <summary>实测得到的响应窗口形态：overlay（全屏覆盖层）/ window（普通窗口）/ 空。</summary>
    public string Kind { get; set; } = "";

    /// <summary>本条的占用者是通过「真按下一次看谁响应」得到的。</summary>
    public bool Measured { get; set; }

    /// <summary>实测当时的响应进程名（Weixin.exe）。人工表/内置表为空。</summary>
    public string Process { get; set; } = "";

    /// <summary>这条占用结论是什么时候测出来的。空 = 人工表 / 内置表 / 老记录无时间戳。</summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>
    /// 实测结论已过期：占用它的程序可能已经换人。
    /// 这台机器上 Ctrl+Alt+A 就在 7 天内从微信换成了 WorkBuddy —— 旧名字比「未知」更害人，
    /// 它会带着用户去查一个根本不再持有该键的程序，还挂着「实测」的招牌。
    /// </summary>
    public bool Stale { get; set; }

    /// <summary>本次会话里刚被「捕获」测过，列表上打标记，便于确认结果。</summary>
    public bool Fresh { get; set; }

    /// <summary>
    /// 这个组合键「通常是干什么用的」，来自 <see cref="HotkeyScanner.Focus"/>（截图 / 取色一类）。
    /// 与 Func 分开：Func 是「本机实测出的作用」，Note 是「这个键在软件生态里的通行用途」。
    /// 两者可能不一致 —— 本机 WorkBuddy 抢了 Ctrl+Alt+A 就是这种情形，混成一个字段会互相污染。
    /// </summary>
    public string Note { get; set; } = "";

    /// <summary>状态文案。实测过但没人响应时明确写出来 —— 那和「没测过」是两件事。</summary>
    public string StateText => State switch
    {
        0 => "已占用",
        1 => TestedNoResponse ? "已占用 · 按下无响应" : "已占用 · 未知",
        _ => "空闲"
    };

    /// <summary>
    /// 占用者文案。作用是空的时候只写应用名，不留一个孤零零的「·」。
    /// 认不出是谁但有成因结论时，写成因而不是写一句猜测 ——「同族批量占用 10/26」是可复核的事实，
    /// 「疑似 系统辅助工具」只是印象，后者对排查没有帮助。
    /// </summary>
    public string Occupier => App.Length > 0
        ? (Func.Length > 0 ? $"{App} · {Func}" : App)
        : Cause.Length > 0 ? Cause
        : Guess.Length > 0 ? "疑似 " + Guess : "—";
}

/// <summary>
/// 一条「这个组合键归谁」的记录。人工映射库（hotkey-map.json）与实测库（hotkey-observed.json）共用。
/// Source 记录结论来路，Evidence 存实测证据；两者都可为空，表示老格式或人工填写。
/// </summary>
public sealed class OccupierInfo
{
    public string App { get; init; } = "";
    public string Func { get; init; } = "";

    /// <summary>实测得到的响应窗口形态：overlay / window / 空（人工表或旧记录）。</summary>
    public string Kind { get; init; } = "";

    public string Source { get; init; } = "";
    public string Evidence { get; init; } = "";

    /// <summary>实测当时响应方进程名（Weixin.exe）。旧记录没有这一项，为空时不做过期校验。</summary>
    public string Process { get; init; } = "";

    /// <summary>这条记录是什么时候测的。空 = 老记录没写时间戳。</summary>
    public DateTime? At { get; init; }
}

/// <summary>
/// 全局热键全景（需求 4 章）。只做「试注册 → 立即注销」判断是否被占用。
///
/// 占用者分四层（后者不覆盖前者）：
///   ① data\hotkey-map.json（人工维护，优先级最高）
///   ② data\hotkey-observed.json（本程序「捕获」实测所得，自动累积）
///   ③ 内置 Windows 默认快捷键表（含 Win+数字 = 任务栏第 N 项）
///   ④ 都命中不了 → 标「已占用 · 未知」，并给一句「疑似」推测
/// 「未占用（空闲）」默认不进列表：它不告诉你任何可行动的信息，只让列表变长。
///
/// v0.3 新增「捕获」：真按下一次组合键，立刻判定占用并落盘，见 HotkeyCapture。
/// 精确到进程的归因仍需注入 DLL 抓 WM_HOTKEY，不在当前范围，页面上明示。
/// </summary>
public static class HotkeyScanner
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    public const int CatSystem = 0;
    public const int CatApp = 1;
    public const int CatUnknown = 2;
    public const int CatFree = 3;

    public static string MapPath => Paths.HotkeyMap;

    /// <summary>实测结果落盘位置。与人工映射库分开：程序只追加这里，人手改 map.json 不会互相踩。</summary>
    public static string ObservedPath => Path.Combine(Paths.Data, "hotkey-observed.json");

    /// <summary>
    /// 实测记录格式版本：
    ///   1（v0.4.2）= 只有 app/func，作用靠「是否全屏」推断；
    ///   2（v0.4.3）= 增加 kind（overlay/window），作用改由窗口结构判定。
    ///
    /// 为什么要版本号：v0.4.2 把微信 Ctrl+Alt+W（打开主界面，主窗口最大化）误写成「截图」。
    /// 老记录里 app 是对的、func 可能是错的，读回来时只保留 app，把 func 清空等重新捕获复核 ——
    /// 宁可显示「微信」而不写一个错的作用，也不把错误结论当成事实继续用。
    /// </summary>
    public const int ObservedVersion = 2;

    private static List<HotkeyEntry>? _warm;
    private static readonly object _warmLock = new();

    /// <summary>
    /// 启动后台预热（v1.5）：程序起来就扫一遍，结果留给热键页和侧边栏摘要。
    ///
    /// 为什么要预热：2026-12 那次用户报的是「按 Ctrl+Alt+A 弹不出微信截图」，
    /// 但侧边栏摘要只会写「未扫描」—— 他没有任何理由点进热键页去查。
    /// 结论要在用户还没想起来查的时候就已经摆在最外层。
    /// 这里只拿「谁占着」，不做归因：归因要真实触发一次功能（弹截图），不能开机就干。
    /// </summary>
    public static void Warmup()
    {
        try
        {
            var list = Scan();
            lock (_warmLock) _warm = list;
            Log.Info("hotkey.warmup", "scan", "启动预热扫描",
                $"total={list.Count} occupied={list.Count(e => e.State != 2)} " +
                $"focus={list.Count(e => e.Note.Length > 0 && e.State != 2)}");
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.warmup", "scan", "启动预热扫描", ex);
        }
    }

    /// <summary>看预热结果，不消费（侧边栏摘要用）。</summary>
    public static List<HotkeyEntry>? PeekWarm()
    {
        lock (_warmLock) return _warm;
    }

    /// <summary>取走预热结果（热键页首次进入用），之后由页面自己管这份数据。</summary>
    public static List<HotkeyEntry>? TakeWarm()
    {
        lock (_warmLock)
        {
            var w = _warm;
            _warm = null;
            return w;
        }
    }

    public static List<HotkeyEntry> Scan()
    {        var map = LoadMap();
        var observed = LoadObserved();
        var entries = new List<HotkeyEntry>();
        var sw = Stopwatch.StartNew();
        int id = 0xB000;

        foreach (var (mods, vk) in Candidates())
        {
            id++;
            var e = Evaluate(mods, vk, id, map, observed);
            MarkFocus(e);
            entries.Add(e);
        }

        sw.Stop();
        var occupied = entries.Count(e => e.State != 2);
        Log.Info("hotkey.scan", "RegisterHotKey", "全景试注册",
            $"total={entries.Count} occupied={occupied} " +
            $"system={entries.Count(e => e.Category == CatSystem && e.State != 2)} " +
            $"app={entries.Count(e => e.Category == CatApp)} " +
            $"unknown={entries.Count(e => e.Category == CatUnknown)} " +
            $"ms={sw.ElapsedMilliseconds}");
        return entries;
    }

    /// <summary>
    /// 单个组合键判定（捕获用）：不限于候选表，任意组合都能测。
    /// 返回的 entry 已带分类；是否落盘由调用方决定（Scan 不落盘）。
    ///
    /// replay=true 时先做一次「实测归因」（HotkeyProbe）：真实注入该组合键，
    /// 观察随后约 2.8 秒内谁在前台开了新窗口，并按响应窗口的形状（有没有标题栏、占多少虚拟屏、
    /// 是不是置顶）区分「呼出主界面」与「截图/录屏覆盖层」。
    /// 这是唯一能拿到微信/QQ/输入法这类「运行时注册、注册表不写」占用者的手段。
    /// 代价是会真的触发一次该功能，所以由设置项 HotkeyCfg.ReplayOnCapture 控制。
    /// </summary>
    public static HotkeyEntry Probe(uint mods, uint vk, bool replay = false, int id = 0xBFFF, bool forceInject = false)
    {
        var map = LoadMap();
        var observed = LoadObserved();

        // 先做一次静态判定。三个用处：
        //   ① 空闲的组合键不必注入 —— 没有响应方，测了只是白发一次按键，还要白等观察窗口；
        //   ② 已知属于 Windows 的组合绝不注入 —— Ctrl+Shift+Esc 会真的弹出任务管理器、
        //      Win+L 会直接锁屏，为了「验证」而打扰用户是不可接受的；
        //   ③ 人工表已明确归属的也不必注入。
        //
        // forceInject 是给「重点键」开的口子：占用方若用 WH_KEYBOARD_LL 低级钩子吞键，
        // RegisterHotKey 会照常返回成功，静态判定永远是「空闲」—— 这类占用只有真按一次才看得见。
        // 所以截图/取色这类键，允许在「判为空闲」时也注入，用真实按键去暴露钩子型占用者。
        var quick = Evaluate(mods, vk, id, map, observed, null);

        ProbeHit? hit = null;
        // 注意 State 的取值：0 = 已占用且认出了人，1 = 已占用但认不出，2 = 空闲。
        // 0 和 1 都要实测 —— 1 恰恰是「最需要实测」的那一类（认不出是谁才要按下看谁响应）。
        bool mayInject = replay
                      && (quick.State != 2 || forceInject)       // 被占用（含「已占用 · 未知」）；或是要求强测的重点键
                      && quick.Category != CatSystem             // 不是系统保留键
                      && quick.Source != "人工表"
                      && quick.Source != "内置表";

        if (mayInject)
        {
            try
            {
                hit = HotkeyProbe.Fire(mods, vk);
            }
            catch (Exception ex)
            {
                // 实测失败不影响静态判定：退回原结论，绝不把失败编造成一个应用名
                Log.Error("hotkey.replay", HotkeyText.Compose(mods, vk), "实测归因失败", ex);
            }
        }

        var entry = hit == null ? quick : Evaluate(mods, vk, id, map, observed, hit);
        MarkFocus(entry);
        Log.Info("hotkey.probe", entry.Combo, "捕获后判定",
            $"state={entry.State} category={entry.Category} occupier={entry.Occupier} source={entry.Source} measured={entry.Measured}");
        return entry;
    }

    private static HotkeyEntry Evaluate(uint mods, uint vk, int id,
        Dictionary<string, OccupierInfo> map,
        Dictionary<string, OccupierInfo> observed,
        ProbeHit? measured = null)
    {
        var entry = new HotkeyEntry
        {
            Mods = mods,
            Vk = vk,
            Combo = HotkeyText.Compose(mods, vk),
            KeyName = HotkeyText.KeyName(vk)
        };

        bool ok = RegisterHotKey(IntPtr.Zero, id, mods, vk);
        if (ok)
        {
            UnregisterHotKey(IntPtr.Zero, id);

            // 注册成功、但实测确实有人响应 → 占用方是用 WH_KEYBOARD_LL 这类低级钩子吞的键。
            // 这种占用 RegisterHotKey 完全看不见（它不占用注册表命名空间），静态判定会误报「空闲」，
            // 而用户实际按下去是「没反应」或「弹出来的不是我以为的程序」。只有实测能揭穿。
            if (measured is { Usable: true } hooked)
            {
                entry.State = 0;
                entry.App = hooked.AppName;
                entry.Func = hooked.Action;
                entry.Process = hooked.ProcessName;
                entry.VerifiedAt = DateTime.Now;
                entry.Kind = hooked.Kind == RespKind.Overlay ? "overlay" : hooked.Kind == RespKind.Window ? "window" : "";
                entry.Source = "实测（钩子占用）";
                entry.Measured = true;
                entry.Evidence = hooked.Evidence;
                entry.Category = IsSystemApp(hooked.ProcessName) || IsSystemApp(hooked.AppName) ? CatSystem : CatApp;
                return entry;
            }

            entry.State = 2;
            entry.Category = CatFree;
            return entry;
        }

        var err = Marshal.GetLastWin32Error();
        if (err != ERROR_HOTKEY_ALREADY_REGISTERED)
        {
            entry.State = 1;
            entry.Category = CatUnknown;
            entry.Error = $"探测失败（Win32 {err}）";
            entry.Guess = "探测被系统拒绝，可能受安全软件影响";
            return entry;
        }

        entry.State = 0;
        var key = HotkeyText.NormKey(entry.Combo);

        // 优先级：人工表 > 本次实测 > 实测记录库 > 内置表 > Windows 默认表 > 推测。
        // 实测排在所有静态表之前 —— 静态表回答「这个键通常干什么」，
        // 实测回答「这台机器上确实是哪个进程」，后者才是用户要的答案。
        if (map.TryGetValue(key, out var who) && who.App.Length > 0)
        {
            entry.App = who.App;
            entry.Func = who.Func;
            entry.Source = "人工表";
            entry.Category = who.App.Equals("Windows", StringComparison.OrdinalIgnoreCase) ? CatSystem : CatApp;
        }
        else if (measured is { Usable: true } hit)
        {
            entry.App = hit.AppName;
            entry.Func = hit.Action;
            entry.Process = hit.ProcessName;
            entry.VerifiedAt = DateTime.Now;
            entry.Kind = hit.Kind == RespKind.Overlay ? "overlay" : hit.Kind == RespKind.Window ? "window" : "";
            entry.Source = "实测";
            entry.Measured = true;
            entry.Evidence = hit.Evidence;
            // 系统组件（截图工具、资源管理器…）归「系统占用」，别让用户去第三方软件里找
            entry.Category = IsSystemApp(hit.ProcessName) || IsSystemApp(hit.AppName) ? CatSystem : CatApp;
        }
        else if (observed.TryGetValue(key, out var obs) && obs.App.Length > 0)
        {
            entry.App = obs.App;
            entry.Func = obs.Func;
            entry.Kind = obs.Kind;
            entry.Source = obs.Source.Length > 0 ? obs.Source : "实测记录";
            entry.Evidence = obs.Evidence;
            entry.Process = obs.Process;
            entry.VerifiedAt = obs.At;

            // 只有本版（v2）真测出来的记录才挂「实测」标签。旧记录的结论是「按置顶推断」的，
            // 保留作用但不冒充实测 —— 用户要能分清「确定」和「推断」。
            entry.Measured = obs.Source == "实测";
            entry.Category = IsSystemApp(obs.App) ? CatSystem : CatApp;

            // 记录会过期。占用者换人时，这条旧记录会变成一个「带实测招牌的错误答案」。
            // 判据两条：① 记录里的响应进程已经不在运行；② 记录超过保鲜期。
            bool gone = obs.Process.Length > 0 && !ProcessAlive(obs.Process);
            bool old = obs.At is { } at && DateTime.Now - at > StaleAfter;
            if (gone || old)
            {
                entry.Stale = true;
                entry.Source = gone
                    ? $"实测记录（{obs.Process} 已不在运行，占用者可能已换人）"
                    : $"实测记录（{(int)(DateTime.Now - obs.At!.Value).TotalDays} 天前实测，占用者可能已换人）";
            }
        }
        else if (BuiltInTable().TryGetValue(key, out var bi) && bi.App.Length > 0)
        {
            entry.App = bi.App;
            entry.Func = bi.Func;
            entry.Source = "内置表";
            entry.Category = CatSystem;
        }
        else if (WindowsDefault(mods, vk, out var winFunc))
        {
            // Win+8 / Win+K 这类「问了一圈都不知道是谁」的，其实多半是系统自己保留的
            entry.App = "Windows";
            entry.Func = winFunc;
            entry.Source = "内置表";
            entry.Category = CatSystem;
        }
        else
        {
            entry.State = 1;
            entry.Category = CatUnknown;
            var (cause, guess) = ExplainUnknown(mods, vk);
            entry.Cause = cause;
            entry.Guess = guess;
            entry.Source = "推测";
            // 上次实测的结论（按下无人响应）要继承过来：否则重启程序就退回「未知」，
            // 用户会以为测试没生效，反复去测同一个键。
            if (observed.TryGetValue(key, out var wasSilent) && wasSilent.Kind == "silent")
            {
                entry.TestedNoResponse = true;
                entry.Source = "实测（无响应）";
                entry.Evidence = wasSilent.Evidence;
            }

            // 实测跑了但没有任何窗口响应：把这句话说清楚，别让用户以为没测过
            if (measured is { Responded: false, Evidence.Length: > 0 })
            {
                entry.Evidence = measured.Evidence;
                entry.TestedNoResponse = true;
                entry.Source = "实测（无响应）";
            }
        }

        return entry;
    }

    // ── 「未知」的成因 ─────────────────────────────────────────
    // 用户看到的困惑是「占着，但按下去没反应」。这两件事并不矛盾：
    //   · 1409 只证明「有一个活着的线程注册了它」，不证明「有人处理它」；
    //   · 注册者可以卡死、被挂起、只在特定窗口里响应，或收到 WM_HOTKEY 后什么都不做；
    //   · 还有一类是 Windows 自己留着不给任何人用的（F12）。
    // 这一层不猜「是谁」，只回答「属于哪种情况」，因为后者可以证实。

    /// <summary>每个修饰键族的占用统计（26 个字母），按需计算并缓存。</summary>
    private static readonly Dictionary<uint, (int occupied, int total)> _familyCache = new();

    private static (int occupied, int total) Family(uint mods)
    {
        if (_familyCache.TryGetValue(mods, out var v)) return v;

        int occ = 0;
        int id = 0xE100;
        for (uint vk = 0x41; vk <= 0x5A; vk++)
        {
            if (RegisterHotKey(IntPtr.Zero, id++, mods, vk)) UnregisterHotKey(IntPtr.Zero, id - 1);
            else occ++;
        }

        v = (occ, 26);
        _familyCache[mods] = v;
        return v;
    }

    private static string ModName(uint mods)
    {
        // Win 放在最前面：习惯写法是 Win+Shift+A，不是 Shift+Win+A
        var parts = new List<string>();
        if ((mods & HotkeyText.MOD_WIN) != 0) parts.Add("Win");
        if ((mods & HotkeyText.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & HotkeyText.MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & HotkeyText.MOD_SHIFT) != 0) parts.Add("Shift");
        return parts.Count > 0 ? string.Join("+", parts) : "裸键";
    }

    /// <summary>给「未知」定成因。返回（列上显示的短标签, 悬停看的长解释）。</summary>
    private static (string label, string guess) ExplainUnknown(uint mods, uint vk)
    {
        // 裸 F12 是调试器保留键，MSDN《RegisterHotKey》明写：
        // 「F12 is reserved for use by the debugger at all times」。
        // 所以它一定是 1409，且按下去一定没有任何动作 —— 没有哪个软件在抢，是系统自己留着。
        if (mods == 0 && vk == 0x7B)
            return ("系统保留 · F12 归调试器",
                    "F12 是系统保留给调试器的（MSDN 明文规定不应被注册为热键）。"
                    + "任何程序试注册都会得到「已被占用」，按下去也不会有任何反应 —— 这条不是故障，也不必去查谁占了。");

        // 同族批量占用：一个组件把整族键一次注册掉（系统 shell 的 Win 族、输入法、桌面增强工具都是这个路数）。
        // 判据用「同族 26 个键里被占的个数」，因为单键的 1409 分不出「批量占位」和「真有人用」。
        // 阈值取 8：本机实测 Ctrl+Shift 只有 4 个（钉钉截图 + 三个零散注册），
        // 那不是批量占位，是几个程序各自注册 —— 这类应该保留「单个程序占用 + 去实测」的指引。
        if (mods != 0)
        {
            var (occ, total) = Family(mods);
            if (occ >= 8)
                return ($"同族批量占用 · {occ}/{total}",
                        $"{ModName(mods)} 这一族 {total} 个键里有 {occ} 个同时被占，"
                        + "说明是某个常驻组件一次注册了一族（系统 shell、输入法、桌面/键盘增强工具都是这种模式），"
                        + "而不是每个键各有一个软件在抢。这类占位常常「注册了但没有可见作用」——"
                        + "按键被它收走，它却什么也不做。");
        }

        return ("单个程序占用",
                "只有一个程序持有这组键。点行尾「捕获」会真按下一次并观察谁响应："
                + "有窗口响应就能归因到具体程序；没有任何窗口响应，说明持有者是在后台静默处理，"
                + "或者它已经不再处理这组键了（注册还在，功能没了）。");
    }

    /// <summary>实测记录的保鲜期。超过就提示复核，理由见 <see cref="HotkeyEntry.Stale"/>。</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(3);

    /// <summary>记录里的响应进程是否还活着。取不到（权限等）时保守返回 true —— 宁可不判过期。</summary>
    private static bool ProcessAlive(string processName)
    {
        try
        {
            var name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processName[..^4]
                : processName;
            return Process.GetProcessesByName(name).Length > 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 实测写入：把「这组键被谁占用」记下来，下次扫描直接复用。
    /// 只在确实被占用且已经有名字时写 —— 未知项写进去没有任何信息增益。
    /// </summary>
    public static void Remember(HotkeyEntry entry)
    {
        // 「测过但没人响应」没有占用者名字，仍然值得落盘：它把「未知」推进成了「按下无响应」，
        // 下次扫描能直接复用，不必重新注入（注入本身对系统是一次真实按键）。
        bool silent = entry.App.Length == 0 && entry.TestedNoResponse;

        if (entry.State == 2) return;
        if (entry.App.Length == 0 && !silent) return;

        // 只写「实测」结论。静态表（内置表/人工表）与旧记录的转述不该覆盖实测库 ——
        // 否则一条旧记录会被反复写成新记录，看起来像刚测过。
        if (!entry.Measured && !silent) return;

        try
        {
            Paths.EnsureDir(Paths.Data);
            var root = new JsonObject();
            if (File.Exists(ObservedPath))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(ObservedPath)) is JsonObject old)
                        root = old;
                }
                catch (Exception ex)
                {
                    // 坏文件不静默覆盖：改名留证后重建
                    var bad = ObservedPath + ".corrupt." + Paths.Stamp();
                    File.Move(ObservedPath, bad, true);
                    Log.Warn("hotkey.observed", Paths.Relative(ObservedPath), "实测库损坏，已改名留证", Paths.Relative(bad), ex.Message);
                }
            }

            root[entry.Combo] = new JsonObject
            {
                ["app"] = entry.App,
                ["func"] = entry.Func,
                ["kind"] = silent ? "silent" : entry.Kind,
                ["ver"] = ObservedVersion,
                ["source"] = entry.Source,
                // 证据一并存下来：下次扫描虽然不重测，但 ToolTip 仍能给出「凭什么说是它」
                ["evidence"] = entry.Evidence,
                // 进程名是过期校验的依据：占用者进程都不在了，这条记录就不该再被当事实用。
                ["process"] = entry.Process,
                ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["by"] = "捕获"
            };

            // 中文不转义：这份文件用户会自己打开看（设置页「查看」直接打开它），
            // 默认编码器会把「微信」写成 \u5FAE\u4FE1，读起来像乱码。
            File.WriteAllText(ObservedPath, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
            Log.Info("hotkey.observed", entry.Combo, "记录实测占用者",
                $"{entry.Occupier} source={entry.Source} measured={entry.Measured}");
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.observed", Paths.Relative(ObservedPath), "写入实测库", ex);
        }
    }

    /// <summary>
    /// 是否算「Windows 自带」。
    /// 实测归因拿到的是进程名（SnippingTool.exe）或中文显示名（截图工具），两种形态都要认，
    /// 否则 Win+Shift+S 会被归到「应用占用」，用户会去第三方软件里找一个根本不存在的占用者。
    /// </summary>
    private static bool IsSystemApp(string app)
    {
        if (app.Length == 0) return false;
        if (app.Equals("Windows", StringComparison.OrdinalIgnoreCase)) return true;

        var processes = new[] { "explorer", "SystemSettings", "ShellExperienceHost", "StartMenuExperienceHost",
            "SearchHost", "Taskmgr", "LockApp", "LogonUI", "dwm", "TextInputHost",
            "SnippingTool", "ScreenClippingHost", "ScreenSketch", "ApplicationFrameHost", "PickerHost" };
        if (processes.Any(n => app.StartsWith(n, StringComparison.OrdinalIgnoreCase))) return true;

        var display = new[] { "截图工具", "Windows 资源管理器", "任务管理器", "Windows 搜索", "Windows 设置", "Windows 外壳" };
        return display.Any(n => app.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 扩展点 ④：占用者文案 = 内置表 + data\hotkey-map.json（明文，程序只读）。
    /// 想让「未知」变少，直接往 json 里加条目即可，不用改代码、不用重编译。
    /// key 现在按「组合键语义」归一化：{"Ctrl+Alt+A"}、{"a+alt+ctrl"} 指向同一个键。
    /// </summary>
    private static Dictionary<string, OccupierInfo> LoadMap()
    {
        // 只装人工维护的条目。内置表单独查（BuiltInTable）—— 两者的可信度不同，
        // 混在同一个字典里会让「内置表」被标成「人工表」，还会把实测结果挡住（v0.4.2 踩过）。
        var map = new Dictionary<string, OccupierInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(Paths.HotkeyMap)) return map;
            using var doc = JsonDocument.Parse(File.ReadAllText(Paths.HotkeyMap));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                // 支持 {"Win+E": {"app": "...", "func": "..."}} 或 {"Win+E": "应用 · 功能"}
                if (prop.Value.ValueKind == JsonValueKind.Object &&
                    prop.Value.TryGetProperty("app", out var app) &&
                    prop.Value.TryGetProperty("func", out var func))
                {
                    map[HotkeyText.NormKey(prop.Name)] = new OccupierInfo
                    {
                        App = app.GetString() ?? "",
                        Func = func.GetString() ?? "",
                        Source = "人工表"
                    };
                }
                else if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var s = prop.Value.GetString() ?? "";
                    var parts = s.Split('·', 2);
                    map[HotkeyText.NormKey(prop.Name)] = new OccupierInfo
                    {
                        App = parts.Length == 2 ? parts[0].Trim() : s,
                        Func = parts.Length == 2 ? parts[1].Trim() : "",
                        Source = "人工表"
                    };
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.map", Paths.Relative(Paths.HotkeyMap), "读取映射库失败，使用内置映射", ex);
        }
        return map;
    }

    private static Dictionary<string, OccupierInfo> LoadObserved()
    {
        var result = new Dictionary<string, OccupierInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(ObservedPath)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(ObservedPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var app = prop.Value.TryGetProperty("app", out var a) ? a.GetString() ?? "" : "";
                var func = prop.Value.TryGetProperty("func", out var f) ? f.GetString() ?? "" : "";
                var src = prop.Value.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "";
                var ev = prop.Value.TryGetProperty("evidence", out var e) ? e.GetString() ?? "" : "";
                var kind = prop.Value.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
                var ver = prop.Value.TryGetProperty("ver", out var v) && v.TryGetInt32(out var vi) ? vi : 1;

                // v1 记录的作用是「是否全屏」推出来的，可能把「呼出主界面（主窗口最大化）」写成「截图」。
                // 但旧证据里其实已经记了「是否置顶」—— 覆盖层几乎必然置顶，最大化主窗口不会。
                // 有置顶 → 保留原作用（大概率是对的截图/录屏）；没置顶 → 作用作废，等重新捕获复核。
                if (ver < 2 && app.Length > 0)
                {
                    // 系统键（Windows / 截图工具 / 资源管理器…）交给内置表，别用一条旧记录把它遮住
                    if (IsSystemApp(app)) continue;

                    bool wasTopMost = ev.Contains("置顶", StringComparison.Ordinal)
                                   || ev.Contains("半透明", StringComparison.Ordinal);

                    if (func.Length > 0 && wasTopMost)
                    {
                        if (kind.Length == 0) kind = "overlay";
                        src = "实测记录（旧版，按置顶推断）";
                    }
                    else
                    {
                        if (func.Length > 0)
                        {
                            ev = (ev.Length > 0 ? ev + "\n" : "")
                                 + $"（旧版记录推断的作用「{func}」已作废：当时只按「是否全屏」判断，"
                                 + "无法区分「主界面最大化」和「截图覆盖层」。重新捕获一次即可按窗口结构复核。）";
                            func = "";
                        }
                        src = "实测记录（旧版，待复核）";
                        kind = "";
                    }
                }

                // 「实测过，但按下没人响应」也是一条结论。它没有占用者名字，
                // 但能告诉用户「别再指望这个键」——存下来，下次扫描仍标「按下无响应」，
                // 而不是退回一句笼统的「未知」，让人以为从来没测过。
                if (app.Length == 0 && kind == "silent")
                {
                    result[HotkeyText.NormKey(prop.Name)] = new OccupierInfo
                    {
                        App = "",
                        Func = "",
                        Kind = "silent",
                        Source = "实测（无响应）",
                        Evidence = ev
                    };
                    continue;
                }

                if (app.Length > 0)
                {
                    // 没有任何作用信息的系统键记录（例如只剩「Windows」三个字）不如内置表，
                    // 留着只会把「Windows · 任务管理器」挡成「Windows」。
                    if (func.Length == 0 && kind.Length == 0 && IsSystemApp(app)) continue;

                    var proc = prop.Value.TryGetProperty("process", out var pn) ? pn.GetString() ?? "" : "";
                    DateTime? at = null;
                    if (prop.Value.TryGetProperty("at", out var atEl) &&
                        atEl.GetString() is { } atText &&
                        DateTime.TryParse(atText, out var parsed))
                        at = parsed;

                    result[HotkeyText.NormKey(prop.Name)] = new OccupierInfo
                    {
                        App = app,
                        Func = func,
                        Kind = kind,
                        Source = src.Length > 0 ? src : "实测记录",
                        Evidence = ev,
                        Process = proc,
                        At = at
                    };
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.observed", Paths.Relative(ObservedPath), "读取实测库失败", ex);
        }
        return result;
    }

    /// <summary>
    /// 内置的「已知归属」表：只放本程序会试探、且归属确定的组合。
    /// 单独一张表是因为它排在实测之后 —— 内置表说的是「这个键通常干什么」，
    /// 实测说的是「这台机器上确实是哪个进程」，后者优先。
    /// </summary>
    private static Dictionary<string, OccupierInfo> BuiltInTable()
    {
        var map = new Dictionary<string, OccupierInfo>(StringComparer.OrdinalIgnoreCase);
        void Add(string combo, string app, string func)
            => map[HotkeyText.NormKey(combo)] = new OccupierInfo { App = app, Func = func, Source = "内置表" };

        Add("Ctrl+Shift+Esc", "Windows", "任务管理器");
        Add("Alt+Tab", "Windows", "任务切换");
        Add("Alt+F4", "Windows", "关闭当前窗口");
        Add("Alt+Space", "Windows", "窗口菜单");
        return map;
    }

    /// <summary>
    /// Windows 11 自带快捷键表（只覆盖本程序会试探的组合）。
    /// 这些组合即使对应功能当前没有目标（比如任务栏只钉了 3 个程序），
    /// Explorer 仍然占着 Win+1..9，所以试注册必然失败 —— 那是系统保留，不是第三方抢占。
    /// </summary>
    private static readonly Dictionary<string, string> WinLetter = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = "快速设置",
        ["B"] = "把焦点移到通知区域",
        ["C"] = "Copilot / 聊天",
        ["D"] = "显示或隐藏桌面",
        ["E"] = "文件资源管理器",
        ["F"] = "反馈中心",
        ["G"] = "Xbox Game Bar",
        ["H"] = "语音输入",
        ["I"] = "设置",
        ["J"] = "提示（旧版）",
        ["K"] = "投放（连接无线显示器）",
        ["L"] = "锁定屏幕",
        ["M"] = "最小化所有窗口",
        ["N"] = "通知中心与日历",
        ["O"] = "锁定设备方向",
        ["P"] = "选择投影模式",
        ["Q"] = "搜索",
        ["R"] = "运行",
        ["S"] = "搜索",
        ["T"] = "在任务栏应用间循环",
        ["U"] = "辅助功能设置",
        ["V"] = "剪贴板历史",
        ["W"] = "小组件",
        ["X"] = "快速链接菜单",
        ["Z"] = "贴靠布局"
    };

    private static bool WindowsDefault(uint mods, uint vk, out string func)
    {
        func = "";

        if (mods == HotkeyText.MOD_WIN)
        {
            if (vk >= 0x30 && vk <= 0x39)
            {
                int n = (int)vk - 0x30;
                func = n == 0 ? "任务栏第 10 个应用（系统保留）" : $"任务栏第 {n} 个应用（系统保留）";
                return true;
            }

            var letter = HotkeyText.KeyName(vk);
            if (letter.Length == 1 && WinLetter.TryGetValue(letter, out var f))
            {
                func = f;
                return true;
            }

            if (vk == 0x70) { func = "帮助"; return true; }
        }

        if (mods == (HotkeyText.MOD_WIN | HotkeyText.MOD_SHIFT) && vk == 0x53) { func = "截图工具（区域截图）"; return true; }
        if (mods == (HotkeyText.MOD_WIN | HotkeyText.MOD_CONTROL) && vk == 0x44) { func = "新建虚拟桌面"; return true; }
        if (mods == (HotkeyText.MOD_WIN | HotkeyText.MOD_CONTROL) && vk == 0x46) { func = "关闭当前虚拟桌面"; return true; }

        // 下面几个不带字母，但同样是系统保留：Win+Tab / Win+Space / Win+Esc
        if (mods == HotkeyText.MOD_WIN && vk == 0x09) { func = "任务视图"; return true; }
        if (mods == HotkeyText.MOD_WIN && vk == 0x20) { func = "输入法 / 键盘布局切换"; return true; }
        if (mods == HotkeyText.MOD_WIN && vk == 0x1B) { func = "退出放大镜（系统）"; return true; }

        if (mods == HotkeyText.MOD_ALT && vk == 0x09) { func = "任务切换"; return true; }
        if (mods == HotkeyText.MOD_ALT && vk == 0x73) { func = "关闭当前窗口"; return true; }
        if (mods == HotkeyText.MOD_ALT && vk == 0x20) { func = "窗口菜单"; return true; }
        if (mods == (HotkeyText.MOD_CONTROL | HotkeyText.MOD_SHIFT) && vk == 0x1B) { func = "任务管理器"; return true; }

        return false;
    }

    // v0.4.4 起，「未知」不再按组合键猜归属（「疑似 输入法、Office 或显卡驱动」这种话对排查没有帮助），
    // 改为回答「属于哪种情况」：系统保留 / 同族批量占用 / 单个程序占用。见 ExplainUnknown。

    /// <summary>
    /// 重点关注：截图 / 取色这类「被顶掉就有可见后果」的键，外加与截图键成对注册的微信主界面键。
    ///
    /// Note 的写法有约定：**第一个「·」之前是分类标签**（截图 / 取色 / 微信主界面），
    /// 行内标签直接用这一段，所以「Ctrl+Alt+W 是呼出主界面」不会被标成「截图键」。
    ///
    /// 为什么单列一组（v1.4）：2026-12 本机事故 —— WorkBuddy 注册了 Ctrl+Alt+A，微信截图再也唤不起来，
    /// 用户看到的现象却是「截图显示不正常」，白往 DPI 和版本上查了两轮。两个教训：
    ///   ① 候选表只扫了 Ctrl+Alt / Ctrl+Shift 四族，Ctrl+字母、Alt+字母这两族（截图软件最爱用的）压根不在表里；
    ///   ② 就算扫到了，也埋在「未知占用」的折叠组里，用户看不到「按了没反应」和「被谁占了」之间的因果。
    /// 所以这些键无条件列出（含空闲态），并且置顶 —— 截图键出了问题，第一个该看的就是它。
    /// </summary>
    public static readonly (uint mods, uint vk, string note)[] Focus =
    {
        (HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT, 0x41, "截图 · 微信 / QQ / 企业微信 / 多数截图工具默认值"),
        (HotkeyText.MOD_ALT, 0x41, "截图 · 旧版微信与部分工具的默认值"),
        (HotkeyText.MOD_CONTROL | HotkeyText.MOD_SHIFT, 0x41, "截图 · QQ 默认值"),
        (HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT, 0x57, "微信主界面 · 呼出微信，常与截图的 Ctrl+Alt+A 挨着注册"),
        (HotkeyText.MOD_WIN | HotkeyText.MOD_SHIFT, 0x53, "截图 · Windows 自带截图条"),
        (0, 0x2C, "截图 · PrintScreen，系统或第三方截图工具常接管"),
        (HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT, 0x51, "取色 · 部分工具默认值，也常兼截图"),
    };

    /// <summary>取 Note 的分类标签（第一个「·」之前那一段）。行内标签用它，别把主界面键标成截图。</summary>
    public static string FocusTag(string note)
    {
        if (note.Length == 0) return "";
        int i = note.IndexOf('·');
        var tag = (i > 0 ? note[..i] : note).Trim();
        return tag.Length > 6 ? tag[..6] : tag;
    }

    /// <summary>这一条是不是「截图」类重点键。侧边栏摘要只把截图类算进「截图键冲突」。</summary>
    public static bool IsShotKey(HotkeyEntry e)
        => e.Note.Length > 0 && FocusTag(e.Note).StartsWith("截图", StringComparison.Ordinal);

    /// <summary>是否是重点键（截图 / 取色一类）。捕获时用它决定「静态判为空闲也照样实测」。</summary>
    public static bool IsFocus(uint mods, uint vk)
    {
        foreach (var f in Focus)
            if (f.mods == mods && f.vk == vk) return true;
        return false;
    }

    /// <summary>命中 <see cref="Focus"/> 的条目补上通行用途说明 —— UI 靠 Note 判断要不要置顶。</summary>
    private static void MarkFocus(HotkeyEntry e)
    {
        foreach (var f in Focus)
        {
            if (f.mods == e.Mods && f.vk == e.Vk && f.note.Length > 0)
            {
                e.Note = f.note;
                return;
            }
        }
    }

    private static IEnumerable<(uint mods, uint vk)> Candidates()
    {
        var set = new HashSet<(uint, uint)>();
        void Add(uint mods, uint vk) => set.Add((mods, vk));

        uint[] modSets =
        {
            0, HotkeyText.MOD_CONTROL, HotkeyText.MOD_ALT, HotkeyText.MOD_SHIFT, HotkeyText.MOD_WIN,
            HotkeyText.MOD_CONTROL | HotkeyText.MOD_SHIFT,
            HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT,
            HotkeyText.MOD_WIN | HotkeyText.MOD_SHIFT
        };

        for (uint vk = 0x70; vk <= 0x7B; vk++) // F1..F12
            foreach (var m in modSets) Add(m, vk);

        for (uint vk = 0x41; vk <= 0x5A; vk++) // A..Z
        {
            Add(HotkeyText.MOD_WIN, vk);
            Add(HotkeyText.MOD_WIN | HotkeyText.MOD_SHIFT, vk);
            Add(HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT, vk);
            Add(HotkeyText.MOD_CONTROL | HotkeyText.MOD_SHIFT, vk);

            // v1.4：补上 Ctrl+字母、Alt+字母两族。原表只扫 Ctrl+Alt / Ctrl+Shift，
            // 而微信截图（Ctrl+Alt+A）、QQ 截图（Ctrl+Shift+A）、各类工具的自定义键大量落在这两族里 ——
            // 漏掉它们等于「最该查的键查不到」，2026-12 那次就是这么漏的。
            Add(HotkeyText.MOD_CONTROL, vk);
            Add(HotkeyText.MOD_ALT, vk);
        }

        for (uint vk = 0x30; vk <= 0x39; vk++) Add(HotkeyText.MOD_WIN, vk);

        Add(0, 0x2C);                                             // PrintScreen 常被截图工具接管

        Add(HotkeyText.MOD_CONTROL | HotkeyText.MOD_SHIFT, 0x1B); // Ctrl+Shift+Esc
        Add(HotkeyText.MOD_ALT, 0x09);                            // Alt+Tab
        Add(HotkeyText.MOD_ALT, 0x73);                            // Alt+F4
        Add(HotkeyText.MOD_ALT, 0x20);                            // Alt+Space
        Add(HotkeyText.MOD_WIN, 0x09);                            // Win+Tab
        Add(HotkeyText.MOD_WIN, 0x20);                            // Win+Space

        return set.OrderBy(x => x.Item1).ThenBy(x => x.Item2);
    }

    public static string Compose(uint mods, uint vk) => HotkeyText.Compose(mods, vk);
}

public sealed class HotkeyModule : ModuleBase
{
    private List<HotkeyEntry> _entries = new();
    private string _sort = "combo";
    private bool _asc = true;
    private string _search = "";
    private TextBox? _searchBox;   // 本页视图不整体重建，ResetOnEnter 必须连框里的字一起清
    private ScrollViewer? _root;
    private StackPanel? _page;
    private StackPanel? _rows;
    private TextBlock? _summary;
    private bool _scanned;
    private bool _showFreeCaptured;

    // 折叠状态放在模块内（不落盘）。值 = 是否收起：
    // 系统自带那组默认收起（用户主要看的是「谁抢了我的键」），应用与未知默认展开。
    private readonly Dictionary<int, bool> _folded = new()
    {
        [FocusCat] = false,
        [HotkeyScanner.CatSystem] = true,
        [HotkeyScanner.CatApp] = false,
        [HotkeyScanner.CatUnknown] = false
    };

    private const int ColCombo = 250;
    private const int ColState = 132;
    private const int ColAction = 74;

    /// <summary>「重点关注」分组的折叠键。用 -1 与 CatSystem/CatApp/… 的 0..3 区分开。</summary>
    private const int FocusCat = -1;

    public override string Id => "hotkeys";
    public override string Title => "全局热键";
    public override string Desc => "查清哪个组合键被谁占用了";
    public override string Glyph => "\uE765";

    public override string Stat
    {
        get
        {
            // 还没进过本页时用启动预热的结果，别让侧边栏一直挂着「未扫描」——
            // 那等于把唯一一条能主动提示「你的截图键被顶了」的通道关掉。
            var src = _entries.Count > 0 ? _entries : HotkeyScanner.PeekWarm();
            if (src == null || src.Count == 0) return "未扫描";

            var sys = src.Count(e => e.Category == HotkeyScanner.CatSystem && e.State != 2);
            var app = src.Count(e => e.Category == HotkeyScanner.CatApp);
            var unk = src.Count(e => e.Category == HotkeyScanner.CatUnknown);

            // 侧边栏摘要优先报冲突：这类键被顶掉时症状是「按了没反应」，
            // 用户根本不会想到来查热键页 —— 把结论推到最外层，才可能被看见。
            // 分两个口径：只有「截图」类才叫截图键冲突；Ctrl+Alt+W 是呼出主界面，混进去会误导。
            var focusHit = src.Count(e => e.Note.Length > 0 && e.State != 2);
            var shotHit = src.Count(e => HotkeyScanner.IsShotKey(e) && e.State != 2);
            if (shotHit > 0) return $"截图键冲突 {shotHit} · 应用 {app} · 未知 {unk}";
            if (focusHit > 0) return $"重点键冲突 {focusHit} · 应用 {app} · 未知 {unk}";

            return $"应用 {app} · 未知 {unk} · 系统 {sys}";
        }
    }

    // 页面右上角已有「重新扫描」，不再重复放一个同名入口
    public override IEnumerable<NavAction> NavActions => Array.Empty<NavAction>();

    protected override FrameworkElement CreateView()
    {
        _page = Ui.Page();
        _summary = Ui.Text("", 12.5, "Text2");

        var headRight = Ui.H(8);
        headRight.Children.Add(_summary);
        headRight.Children.Add(Ui.Btn("重新扫描", () => { Scan(); Render(); }, "BtnPrimary"));
        _page.Children.Add(Ui.PageHead("全局热键",
            "逐个试注册判断占用。「捕获」会真按一次，按响应窗口的形状区分「主界面」与「截图覆盖层」。",
            headRight));

        var tools = Ui.H(12);
        var (searchRoot, searchBox) = Ui.SearchBox("搜索组合键或占用者，如 a+ctrl+alt", 320,
            t => { _search = t; RenderRows(); }, _search);
        _searchBox = searchBox;
        tools.Children.Add(searchRoot);
        tools.Children.Add(Ui.Btn("捕获组合键", () => Capture(null), "Btn"));
        tools.Children.Add(Ui.Text("顺序无关：Ctrl+Alt+A＝a+ctrl+alt＝alt+a+ctrl", 11.5, "Text3"));
        tools.Margin = new Thickness(0, 0, 0, 10);
        _page.Children.Add(tools);

        _page.Children.Add(BuildHeader());
        _rows = Ui.V(0);
        _page.Children.Add(_rows);

        var note = Ui.V(4);
        note.Margin = new Thickness(2, 16, 0, 0);
        note.Children.Add(Ui.Text("关于「空闲」「未知」与「捕获」", 11.5, "Text2", FontWeights.SemiBold));
        note.Children.Add(Ui.Text(
            "空闲 = 这个组合键当前没有任何程序注册，可以让给你的自定义工具用，默认不显示（设置页可打开）。" +
            "「已占用 · 未知」= 确实被占，但没法读出是谁；后面的短语是成因归类（系统保留 / 同族批量占用 / 单个程序占用），不是猜出来的名字。",
            11.5, "Text3", null, true));
        note.Children.Add(Ui.Text(
            "「占着，但按下去没反应」是正常的：注册（RegisterHotKey）只说明有个活着的程序把键收走了，"
            + "不说明它收到后会做事 —— 它可能只在特定窗口里响应、可能卡住或被挂起、也可能注册了却什么都不做。"
            + "「F12」属于系统保留（留给调试器），永远占着且永远不会有反应，不必去查。"
            + "系统或常驻组件批量注册的键（例如 Win / Win+Shift 一族）也常见这种「占位大于功能」的情况。",
            11.5, "Text3", null, true));
        note.Children.Add(Ui.Text(
            "「捕获」= 点一下后真按下一次组合键，本程序会拦住这次按键，判定结果直接补进列表并记进 data\\hotkey-observed.json；" +
            "判定为 Windows 自带的组合会自动归到「系统占用」组。Ctrl+Alt+Del 属安全序列，任何用户态程序都抓不到。",
            11.5, "Text3", null, true));
        note.Children.Add(Ui.Text(
            "「作用」不是查表猜的，是看响应窗口的形状推的：无标题栏 + 占满整个虚拟屏 + 置顶 = 截图/录屏的覆盖层；"
            + "有标题栏、非置顶、是该进程最大的窗口 = 主界面被呼出。同一组键（例如微信 Ctrl+Alt+A 与 Ctrl+Alt+W）"
            + "弹出的窗口形状不同，结论就不同，这一点在证据里逐条写明，可复核。",
            11.5, "Text3", null, true));
        note.Children.Add(Ui.Text(
            "只覆盖用 RegisterHotKey 注册的全局热键；应用内部的快捷键（菜单、编辑器命令）不在本页范围。",
            11.5, "Text3", null, true));
        _page.Children.Add(note);

        _root = Ui.Scroll(_page);
        return _root;
    }

    private FrameworkElement BuildHeader()
    {
        var g = new Grid { Margin = new Thickness(16, 0, 16, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColCombo) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColState) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColAction) });

        g.Children.Add(HeaderCell("组合键", "combo", 0));
        g.Children.Add(HeaderCell("状态", "state", 1));
        g.Children.Add(HeaderCell("占用者", "occupier", 2));

        var op = Ui.Text("捕获", 11.5, "Text3");
        op.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(op, 3);
        g.Children.Add(op);
        return g;
    }

    private FrameworkElement HeaderCell(string text, string key, int col)
    {
        var arrow = _sort == key ? (_asc ? " ▲" : " ▼") : " ⇅";
        var btn = new Button
        {
            Content = Ui.Text(text + arrow, 11.5, "Text3"),
            Style = (Style)Application.Current.Resources["IconBtn"],
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0),
            Height = 24,
            Width = double.NaN
        };
        btn.Click += (_, _) =>
        {
            if (_sort == key) _asc = !_asc;
            else { _sort = key; _asc = true; }
            Render();
        };
        Grid.SetColumn(btn, col);
        return btn;
    }

    public override void OnEnter()
    {
        if (!_scanned)
        {
            // 启动预热扫过一次就直接用，省掉用户点进来还要等一遍扫描；
            // 预热结果被取走后再进来就正常重扫（ResetOnEnter 会把 _scanned 复位）。
            var warm = HotkeyScanner.TakeWarm();
            if (warm is { Count: > 0 }) _entries = warm;
            else Scan();
            _scanned = true;
        }
        Render();
    }

    public override void Refresh() => Render();

    /// <summary>每次进入都回到初始展示：清掉搜索、排序、折叠与「刚捕获」标记（v0.3 反馈）。</summary>
    public override void ResetOnEnter()
    {
        _search = "";
        if (_searchBox != null) _searchBox.Text = "";   // 视图常驻，光清状态会留下「框里有字却全量显示」
        _sort = "combo";
        _asc = true;
        _showFreeCaptured = false;
        _folded[FocusCat] = false;
        _folded[HotkeyScanner.CatSystem] = true;
        _folded[HotkeyScanner.CatApp] = false;
        _folded[HotkeyScanner.CatUnknown] = false;
        foreach (var e in _entries) e.Fresh = false;
        _scanned = false;      // 交给 OnEnter 重新扫描一次，回来后看到的是最新占用情况
        _root?.ScrollToTop();
    }

    private void Scan()
    {
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            _entries = HotkeyScanner.Scan();
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.scan", "RegisterHotKey", "扫描热键", ex);
            Dialog.Info("扫描失败", ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private List<HotkeyEntry> Visible(int category)
    {
        if (category == HotkeyScanner.CatUnknown && !AppConfig.I.Hotkey.ShowUnknown)
            return new List<HotkeyEntry>();

        IEnumerable<HotkeyEntry> q = _entries.Where(e => e.Category == category);
        if (_search.Length > 0) q = q.Where(Matches);

        var list = q.ToList();
        list.Sort(Compare);
        return list;
    }

    /// <summary>
    /// 组合键搜索：先按组合键语义比（顺序无关、别名等价），不是组合键写法再退回文本包含。
    /// 返回 true 的项一定命中，false 表示「明确是组合键查询但不匹配」，null 表示该走文本匹配。
    /// </summary>
    internal static bool? MatchCombo(string combo, string query) => HotkeyText.MatchCombo(combo, query);

    private bool Matches(HotkeyEntry e)
    {
        var byCombo = HotkeyText.MatchCombo(e.Combo, _search);
        if (byCombo.HasValue) return byCombo.Value;

        return e.Combo.Contains(_search, StringComparison.OrdinalIgnoreCase)
               || e.Occupier.Contains(_search, StringComparison.OrdinalIgnoreCase)
               || e.App.Contains(_search, StringComparison.OrdinalIgnoreCase)
               || e.StateText.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private int Compare(HotkeyEntry a, HotkeyEntry b)
    {
        int r = _sort switch
        {
            "state" => a.State.CompareTo(b.State),
            "occupier" => CompareOccupier(a, b),
            _ => CompareCombo(a, b)
        };
        return _asc ? r : -r;
    }

    private static int CompareCombo(HotkeyEntry a, HotkeyEntry b)
    {
        int ma = ModRank(a.Mods), mb = ModRank(b.Mods);
        if (ma != mb) return ma.CompareTo(mb);
        return a.Vk.CompareTo(b.Vk);
    }

    private static int ModRank(uint mods)
    {
        // 归一化顺序：Ctrl → Win → Alt → Shift
        int rank = 0;
        if ((mods & HotkeyText.MOD_CONTROL) != 0) rank += 1;
        if ((mods & HotkeyText.MOD_WIN) != 0) rank += 2;
        if ((mods & HotkeyText.MOD_ALT) != 0) rank += 4;
        if ((mods & HotkeyText.MOD_SHIFT) != 0) rank += 8;
        return rank;
    }

    private static int CompareOccupier(HotkeyEntry a, HotkeyEntry b)
    {
        // 有名有姓的排前面，未知与空闲始终末位（需求 HK-7）
        bool na = a.App.Length == 0, nb = b.App.Length == 0;
        if (na != nb) return na ? 1 : -1;
        if (na && nb) return CompareCombo(a, b);
        var c = string.Compare(a.App, b.App, StringComparison.OrdinalIgnoreCase);
        if (c != 0) return c;
        c = string.Compare(a.Func, b.Func, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : CompareCombo(a, b);
    }

    private void Render()
    {
        if (_page == null || _rows == null) return;

        if (_summary != null)
        {
            var sys = _entries.Count(e => e.Category == HotkeyScanner.CatSystem && e.State != 2);
            var app = _entries.Count(e => e.Category == HotkeyScanner.CatApp);
            var unk = _entries.Count(e => e.Category == HotkeyScanner.CatUnknown);
            var free = _entries.Count(e => e.Category == HotkeyScanner.CatFree);
            _summary.Text = $"已占用 {sys + app + unk} · 应用 {app} · 未知 {unk} · 系统 {sys}" +
                            (AppConfig.I.Hotkey.ShowFree ? $" · 空闲 {free}" : "");
        }

        // 表头箭头跟着排序变：第 3 个子元素是表头（0 页头 / 1 工具条 / 2 表头）
        if (_page.Children.Count > 2 && _page.Children[2] is FrameworkElement old)
        {
            _page.Children.RemoveAt(2);
            _page.Children.Insert(2, BuildHeader());
            _ = old;
        }

        RenderRows();
        Status.Set(_summary?.Text ?? "");
    }

    private void RenderRows()
    {
        if (_rows == null) return;
        _rows.Children.Clear();

        var groups = new (int cat, string title, string hint)[]
        {
            (HotkeyScanner.CatApp, "应用占用", "第三方程序注册的全局热键"),
            (HotkeyScanner.CatUnknown, "未知占用", "确实被占，但读不出是谁（括号里是能证实的成因）"),
            (HotkeyScanner.CatSystem, "系统占用", "Windows 自带快捷键")
        };

        // 有搜索词时一律展开：否则命中的项被折叠藏起来，用户会以为「没搜到」。
        // 这是 v0.3 反馈里「a+ctrl+alt 搜不到」的真实原因之一。
        bool searching = _search.Length > 0;

        // 重点键单独成组，下面三个常规分组里不再重复出现（同一行出现两次反而让人看不清）。
        // 搜索时不分组，命中的项留在它原本的归类里 —— 否则「搜 Ctrl+Alt+A」会只搜到置顶那份，
        // 用户仍不知道它属于「应用占用」还是「未知占用」。
        var focusKeys = _entries.Where(e => e.Note.Length > 0).Select(e => (e.Mods, e.Vk)).ToHashSet();

        int total = 0;
        if (!searching)
        {
            var focusList = _entries
                .Where(e => e.Note.Length > 0)
                .OrderBy(e => e.State)          // 已占用的排前面：空闲的截图键不是问题
                .ThenBy(e => e.Combo, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (focusList.Count > 0)
            {
                total += focusList.Count;
                var fbox = Ui.V(0);
                foreach (var e in focusList) fbox.Children.Add(BuildRow(e));

                var ftip = Ui.Text(
                    "截图 / 取色类软件的常用键（含与截图键成对注册的微信主界面键），无条件列出（含空闲态）——"
                    + "这些键被别的程序顶掉时，症状不是「报错」，而是「按了没反应」或「弹出来的不是你以为的那个程序」，"
                    + "极易被误判成显示或系统问题。显示「已占用 · 未知」时点行尾「捕获」，真按一次就能指名道姓。"
                    + "占用者名字带「待复核」= 这条记录已超过 3 天、或当年的响应进程已经退出，"
                    + "很可能已经换人（Ctrl+Alt+A 这类键一年能被三个软件轮流抢），同样点「捕获」刷新即可。",
                    11, "Text3", null, true);
                ftip.Margin = new Thickness(16, 8, 16, 10);
                fbox.Children.Add(ftip);

                bool fexpanded = !_folded.TryGetValue(FocusCat, out var fc) || !fc;
                _rows.Children.Add(Ui.Fold("重点关注", $"冲突高发键 · {focusList.Count} 项", fbox, fexpanded));
            }
        }

        foreach (var (cat, title, hint) in groups)
        {
            var list = Visible(cat)
                .Where(e => searching || !focusKeys.Contains((e.Mods, e.Vk)))
                .ToList();
            total += list.Count;
            if (list.Count == 0) continue;

            var box = Ui.V(0);
            foreach (var e in list) box.Children.Add(BuildRow(e));

            if (cat == HotkeyScanner.CatUnknown)
            {
                var tip = Ui.Text("「未知」不等于「没用」：注册只说明有程序把键收走了，不说明它收到后会做事。"
                    + "括号里写的是能证实的成因 —— 系统保留（F12）、同族批量占用（某个常驻组件一次注册了一族）、"
                    + "单个程序占用。点行尾「捕获」真按下一次：有窗口响应就能指名道姓；"
                    + "没有任何响应则标为「已占用 · 按下无响应」，说明持有者在静默处理或已不再处理这组键。",
                    11, "Text3", null, true);
                tip.Margin = new Thickness(16, 8, 16, 10);
                box.Children.Add(tip);
            }

            bool expanded = searching || !_folded.TryGetValue(cat, out var collapsed) || !collapsed;
            var fold = Ui.Fold(title, $"{hint} · {list.Count} 项", box, expanded, on =>
            {
                _folded[cat] = !on;
                Log.Info("hotkey.fold", cat.ToString(), on ? "展开分组" : "收起分组", "ok");
            });
            _rows.Children.Add(fold);
        }

        // 空闲组：设置里打开，或本次捕获到了空闲组合时临时显示一次
        var free = Visible(HotkeyScanner.CatFree);
        if ((AppConfig.I.Hotkey.ShowFree || (_showFreeCaptured && free.Count > 0)) && free.Count > 0)
        {
            var box = Ui.V(0);
            foreach (var e in free) box.Children.Add(BuildRow(e));
            bool expanded = searching || !_folded.TryGetValue(HotkeyScanner.CatFree, out var c) || !c;
            _rows.Children.Add(Ui.Fold("未占用（空闲）", $"{free.Count} 个组合键可以让给自定义工具", box, expanded));
        }

        if (total == 0)
            _rows.Children.Add(Ui.Empty(searching ? "没有匹配的组合键" : "没有匹配的组合键"));
    }

    private FrameworkElement BuildRow(HotkeyEntry e)
    {
        var g = new Grid { Margin = new Thickness(16, 7, 16, 7) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColCombo) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColState) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ColAction) });

        var comboRow = Ui.H(8);
        var combo = Ui.Text(e.Combo, 12.5, "Text");
        combo.FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas, Segoe UI");
        comboRow.Children.Add(combo);
        if (e.Fresh) comboRow.Children.Add(Ui.Tag("刚捕获", "Accent", "SelBg"));

        // 重点键打标：用户看到 Ctrl+Alt+A 这一行时，得先知道「这键本来是干什么用的」，
        // 才连得上「按了没反应 = 被别的程序抢了」这条因果。
        // 标签取自 Note 的分类段（第一个「·」之前），所以 Ctrl+Alt+W 显示「微信主界面」而不是「截图键」。
        if (e.Note.Length > 0)
        {
            var tagText = HotkeyScanner.FocusTag(e.Note);
            bool shot = HotkeyScanner.IsShotKey(e);
            var focusTag = Ui.Tag(tagText, shot ? "Amber" : "Text2", "Surface2");
            focusTag.Margin = new Thickness(6, 0, 0, 0);
            focusTag.ToolTip = e.Note;
            comboRow.Children.Add(focusTag);
        }

        g.Children.Add(comboRow);

        var (color, bg) = e.Category switch
        {
            HotkeyScanner.CatSystem => ("Text2", "Surface2"),
            HotkeyScanner.CatApp => ("Amber", "Surface2"),
            HotkeyScanner.CatUnknown => ("Text3", "Surface2"),
            _ => ("Green", "Surface2")
        };
        var stateText = e.Category == HotkeyScanner.CatSystem ? "系统占用"
            : e.Category == HotkeyScanner.CatFree ? "空闲"
            : e.StateText;   // 认得出人 = 已占用；实测过没人响应 = 已占用 · 按下无响应；没测过 = 已占用 · 未知
        var tag = Ui.Tag(stateText, color, bg);
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(tag, 1);
        g.Children.Add(tag);

        // 占用者：实测得来的加一个「实测」小标签 —— 用户得能分清「这台机器上确实是微信」
        // 和「按常见归属猜的疑似」。
        var whoBox = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var who = Ui.Text(e.Occupier, 12, e.App.Length > 0 ? "Text2" : "Text3");
        who.TextTrimming = TextTrimming.CharacterEllipsis;
        whoBox.Children.Add(who);

        if (e.Stale)
        {
            // 「待复核」压过「实测」：一条过期记录的杀伤力比「未知」更大 ——
            // 它会让人带着一个错名字去别的软件里翻设置。
            var stale = Ui.Tag("待复核", "Amber");
            stale.Margin = new Thickness(6, 0, 0, 0);
            stale.ToolTip = $"这条结论来自 {(e.VerifiedAt is { } t ? t.ToString("yyyy-MM-dd HH:mm") : "更早")} 的实测，"
                          + "占用者可能已经换人。点行尾「捕获」重测一次即可刷新；确认前别按这个名字去查。";
            whoBox.Children.Add(stale);
        }
        else if (e.Measured)
        {
            var measured = Ui.Tag("实测", "Green");
            measured.Margin = new Thickness(6, 0, 0, 0);
            measured.ToolTip = "真实按下一次、观察谁响应得到，不是查表推测";
            whoBox.Children.Add(measured);
        }

        Grid.SetColumn(whoBox, 2);
        g.Children.Add(whoBox);

        if (e.Evidence.Length > 0) whoBox.ToolTip = e.Evidence;
        else if (e.Error.Length > 0) whoBox.ToolTip = e.Error;
        else if (e.Guess.Length > 0) whoBox.ToolTip = e.Guess;

        // 行尾「捕获」：按下真实组合键复核这一行。捕获到的组合与这一行不同也没关系，
        // 会作为新的组合补进列表 —— 用户往往是想先按一下确认自己记的对不对。
        var cap = Ui.Btn("捕获", () => Capture(e), "BtnMini");
        cap.ToolTip = "按下真实组合键，重新判定占用者";
        cap.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(cap, 3);
        cap.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(cap);

        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();

        if (e.Fresh)
        {
            row.SetResourceReference(Border.BackgroundProperty, "SelBg");
            row.MouseLeave += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "SelBg");
        }
        return row;
    }

    /// <summary>
    /// 捕获 → 判定 → 合并进列表 → 落盘。
    /// anchor 为触发捕获的那一行（可为 null，表示「测一个新组合」）。
    /// </summary>
    private void Capture(HotkeyEntry? anchor)
    {
        var picked = HotkeyCapture.Pick(Nav.Window,
            anchor != null ? $"当前行：{anchor.Combo}" : "");
        if (picked is not { } p) return;

        HotkeyEntry entry;
        try
        {
            // 捕获后立刻实测一次：真按下，看谁响应。
            // 这是微信/QQ 这类「不写注册表」的占用者唯一能被认出来的方式。
            //
            // 重点键（截图/取色）连「静态判为空闲」也照样实测：低级键盘钩子型占用不会让
            // RegisterHotKey 失败，静态看永远是空闲，只有真按一次才能看见谁把它吃了。
            entry = HotkeyScanner.Probe(p.mods, p.vk,
                replay: AppConfig.I.Hotkey.ReplayOnCapture,
                forceInject: HotkeyScanner.IsFocus(p.mods, p.vk));
            HotkeyScanner.Remember(entry);
        }
        catch (Exception ex)
        {
            Log.Error("hotkey.capture", "probe", "捕获后判定", ex);
            Dialog.Info("判定失败", ex.Message);
            return;
        }

        foreach (var e in _entries) e.Fresh = false;
        entry.Fresh = true;

        // 同一组合键只保留一条：捕获的结果就是最新事实
        _entries.RemoveAll(e => e.Mods == entry.Mods && e.Vk == entry.Vk);
        _entries.Add(entry);

        // 捕获结果落在哪一组，就把那一组展开；空闲组临时显示，避免「测了却看不到」
        _folded[entry.Category] = false;
        if (entry.Category == HotkeyScanner.CatFree) _showFreeCaptured = true;

        _sort = "combo";
        _asc = true;
        Render();
        Nav.Window?.RefreshChrome();

        var verdict = entry.State == 2
            ? "空闲：当前没有任何程序注册这个组合键。"
            : $"已占用：{entry.Occupier}";

        // 把「凭什么这么说」摊开给用户看：实测证据 + 归类说明 + 落盘位置。
        // 之前只有一句「已占用 · 未知」，用户明明看到微信弹了截图也拿不到名字 —— 那是没做实测归因。
        var notes = new List<string>();
        if (entry.Evidence.Length > 0) notes.Add(entry.Evidence);
        if (entry.Category == HotkeyScanner.CatSystem)
            notes.Add("判定为 Windows 自带组合，已归到「系统占用」组。");
        else if (entry.State != 2 && entry.Category != HotkeyScanner.CatFree)
            notes.Add("已记入 data\\hotkey-observed.json，下次扫描直接复用。");

        if (entry.State != 2 && !entry.Measured && AppConfig.I.Hotkey.ReplayOnCapture)
            notes.Add("本次没能确认占用者：按下后没有任何窗口响应。可能是驱动或服务层消费，或响应方在后台没有窗口。");

        Dialog.Info($"已捕获 {entry.Combo}", verdict, notes.Count > 0 ? string.Join("\n", notes) : null);
    }

    protected override FrameworkElement CreateSettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("全局热键 设置", "只影响列表显示，不改变系统热键。"));

        var box = Ui.V(0);
        box.Children.Add(SettingsRow("显示未占用（空闲）的组合", "空闲项不提供「该动哪里」的信息，默认不显示；想找可用组合时再打开。",
            () => AppConfig.I.Hotkey.ShowFree, v => { AppConfig.I.Hotkey.ShowFree = v; AppConfig.I.Save(); Render(); }));
        box.Children.Add(SettingsRow("显示「已占用 · 未知」项", "关掉后只列出能说出占用者的已占用项。",
            () => AppConfig.I.Hotkey.ShowUnknown, v => { AppConfig.I.Hotkey.ShowUnknown = v; AppConfig.I.Save(); Render(); }));

        // v0.4.2：实测归因开关。默认开 —— 不开就永远认不出微信这类「不写注册表」的占用者。
        box.Children.Add(SettingsRow("捕获时实测归因（会真实触发一次该功能）",
            "按下要捕获的组合键后，再真实触发一次并观察哪个程序响应 —— 这是识别微信、QQ、输入法这类运行时注册热键的唯一手段；"
            + "响应窗口的形状（标题栏 / 占屏比 / 置顶 / 新建还是复用）决定作用是「呼出主界面」还是「截图」。"
            + "代价是会真的执行一次该功能（例如弹一次截图），随后自动按 Esc 收掉；不想被触发就关掉，只做静态判定。",
            () => AppConfig.I.Hotkey.ReplayOnCapture,
            v => { AppConfig.I.Hotkey.ReplayOnCapture = v; AppConfig.I.Save(); }));

        var aliasRow = BuildFileRow("进程名显示别名（可手工扩展）", Paths.Relative(Paths.HotkeyAliases),
            "明文 JSON，程序只读；格式：{\"Weixin\": \"微信\"}。微信 4.x 的版本信息里只有 Weixin、没有中文名，靠这张表显示成「微信」。",
            () =>
            {
                try
                {
                    if (!File.Exists(Paths.HotkeyAliases))
                    {
                        Paths.EnsureDir(Paths.Data);
                        File.WriteAllText(Paths.HotkeyAliases,
                            "{\n  \"Weixin\": \"微信\",\n  \"WeChat\": \"微信\",\n  \"SnippingTool\": \"截图工具\"\n}\n");
                        Log.Info("hotkey.alias", Paths.Relative(Paths.HotkeyAliases), "创建别名表模板", "ok");
                    }
                    Sys.OpenFile(Paths.HotkeyAliases);
                }
                catch (Exception ex)
                {
                    Log.Error("hotkey.alias", Paths.HotkeyAliases, "打开别名表", ex);
                    Dialog.Info("打开失败", ex.Message);
                }
            }, "编辑");
        box.Children.Add(aliasRow);

        var mapRow = BuildFileRow("功能名映射库（人工维护）", Paths.Relative(HotkeyScanner.MapPath),
            "明文 JSON，程序只读；格式：{\"Win+E\": {\"app\": \"Windows\", \"func\": \"文件资源管理器\"}}。键名顺序随便写，读取时按组合键语义归一化。",
            () =>
            {
                try
                {
                    if (!File.Exists(HotkeyScanner.MapPath))
                    {
                        Paths.EnsureDir(Paths.Data);
                        File.WriteAllText(HotkeyScanner.MapPath,
                            "{\n  \"Snipaste+F1\": { \"app\": \"Snipaste\", \"func\": \"截图与贴图\" }\n}\n");
                        Log.Info("hotkey.map", Paths.Relative(HotkeyScanner.MapPath), "创建映射库模板", "ok");
                    }
                    Sys.OpenFile(HotkeyScanner.MapPath);
                }
                catch (Exception ex)
                {
                    Log.Error("hotkey.map", HotkeyScanner.MapPath, "打开映射库", ex);
                    Dialog.Info("打开失败", ex.Message);
                }
            }, "编辑");
        box.Children.Add(mapRow);

        var obsRow = BuildFileRow("实测结果库（程序写入）", Paths.Relative(HotkeyScanner.ObservedPath),
            "每次「捕获」判定成功后自动追加，优先级低于人工映射库。删掉它只会让历史实测结果失效，不影响系统。",
            () =>
            {
                if (File.Exists(HotkeyScanner.ObservedPath)) Sys.OpenFile(HotkeyScanner.ObservedPath);
                else Dialog.Info("还没有实测记录", "先在热键页点一次「捕获」。");
            }, "查看");
        box.Children.Add(obsRow);

        page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));

        page.Children.Add(Ui.Text("精确到进程的占用者归因（注入 DLL 抓 WM_HOTKEY）尚未实现；「捕获」只解决「这组键到底有没有被占、是不是系统自带」。",
            11.5, "Text3", null, true).WithMargin(2, 14, 0, 0));

        return Ui.Scroll(page);
    }

    private static FrameworkElement BuildFileRow(string title, string path, string desc, Action act, string btnText)
    {
        var row = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);
        text.Children.Add(Ui.Text(title, 13, "Text"));
        text.Children.Add(Ui.Text(path, 11.5, "Text3"));
        text.Children.Add(Ui.Text(desc, 11, "Text3", null, true));
        row.Children.Add(text);

        var btn = Ui.Btn(btnText, act, "Btn");
        Grid.SetColumn(btn, 1);
        btn.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(btn);

        return new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = row
        };
    }

    private static FrameworkElement SettingsRow(string title, string desc, Func<bool> get, Action<bool> set)
    {
        var g = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);
        text.Children.Add(Ui.Text(title, 13, "Text"));
        text.Children.Add(Ui.Text(desc, 11.5, "Text3", null, true));
        g.Children.Add(text);

        var sw = Ui.Switch(get(), v => set(v));
        Grid.SetColumn(sw, 1);
        sw.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(sw);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }
}
