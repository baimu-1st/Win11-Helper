using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 只读诊断：把「已占用 · 未知」的键逐条列出来，并给出成因线索。
///
/// 为什么需要它：「已占用 · 未知」只能证明 RegisterHotKey 返回了 1409，
/// 证明不了按下之后有没有人处理。用户看到的是「占着但按了没反应」，
/// 这两件事之间可能隔着好几种完全不同的原因（输入法只在输入框里生效、
/// 程序在跑但线程卡死、程序注册了却忽略了 WM_HOTKEY、前台是管理员窗口被 UIPI 拦掉…）。
/// 这个工具把能查的前提条件全查一遍，让人能按证据排除，而不是靠猜。
/// </summary>
public static class UnknownCheck
{
    /// <summary>
    /// 全组合占用矩阵：把「修饰键 × 键」的占用情况整片打出来。
    ///
    /// 单个键报「未知」看不出规律，整片打出来就能看出「某组件批量占了一族」——
    /// 例如 Win+Shift+A~Z 若整排都被占，那就是一个组件在启动时把这一族全注册了，
    /// 而不是 9 个软件各自抢了一个键。这两种情况的排查方向完全不同。
    /// </summary>
    public static void RunMatrix()
    {
        var mods = new (string name, uint bits)[]
        {
            ("(无)", 0),
            ("Ctrl", HotkeyText.MOD_CONTROL),
            ("Alt", HotkeyText.MOD_ALT),
            ("Shift", HotkeyText.MOD_SHIFT),
            ("Win", HotkeyText.MOD_WIN),
            ("Ctrl+Shift", HotkeyText.MOD_CONTROL | HotkeyText.MOD_SHIFT),
            ("Ctrl+Alt", HotkeyText.MOD_CONTROL | HotkeyText.MOD_ALT),
            ("Win+Shift", HotkeyText.MOD_WIN | HotkeyText.MOD_SHIFT),
        };

        var lines = new List<string>();
        void W(string s) { lines.Add(s); Console.WriteLine(s); }

        W("=== 占用矩阵（X=已被别的线程注册，.=空闲） ===");
        var head = "              ";
        for (int i = 0; i < 26; i++) head += (char)('A' + i);
        W(head + "   F1..F12");

        for (int m = 0; m < mods.Length; m++)
        {
            var row = $"{mods[m].name,-13} ";
            int occ = 0, total = 0;
            for (uint vk = 0x41; vk <= 0x5A; vk++)
            {
                bool free = TryRegister(mods[m].bits, vk, 0xC100 + (int)vk + m * 64, out _);
                row += free ? "." : "X";
                total++;
                if (!free) occ++;
            }
            // F1..F12 另起一段，避免字母行太长看不清
            var f = new StringBuilder();
            for (uint vk = 0x70; vk <= 0x7B; vk++)
            {
                bool free = TryRegister(mods[m].bits, vk, 0xD100 + (int)vk + m * 64, out _);
                f.Append(free ? "." : "X");
            }
            W($"{row}   {f}   ({occ}/26)");
        }

        W("");
        W("=== 同族里「已知归属」对照 ===");
        // 用产品自己的判定链路（含内置表/Windows 默认表）看同族里哪些是「有名字」的，
        // 剩下没名字的就是报「未知」的那些 —— 借此判断「是整族被占，还是个别被占」。
        var entries = HotkeyScanner.Scan();
        foreach (var (name, bits) in mods)
        {
            if (bits == 0) continue;
            var fam = entries.Where(e => e.Mods == bits && e.Vk >= 0x41 && e.Vk <= 0x5A).ToList();
            if (fam.Count == 0) continue;
            var unknown = fam.Where(e => e.State != 2 && e.Category == HotkeyScanner.CatUnknown).Select(e => e.Combo).ToList();
            var named = fam.Where(e => e.State != 2 && e.Category != HotkeyScanner.CatUnknown).Select(e => e.Combo + "→" + e.App).ToList();
            W($"  {name,-11} 占用 {fam.Count(e => e.State != 2),2}/26   未知 {unknown.Count,2}   已命名 {named.Count,2}");
            if (unknown.Count > 0) W($"      未知：{string.Join("、", unknown)}");
        }

        try
        {
            Paths.EnsureDir(Path.Combine(Paths.Data, "tmp"));
            var p = Path.Combine(Paths.Data, "tmp", $"hkmatrix-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(p, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            Console.WriteLine();
            Console.WriteLine("log: " + p);
        }
        catch (Exception ex)
        {
            Log.Error("dev.hkmatrix", "写盘", "占用矩阵", ex);
        }
    }

    public static void Run()
    {
        var lines = new List<string>();
        void W(string s)
        {
            lines.Add(s);
            Console.WriteLine(s);
        }

        var entries = HotkeyScanner.Scan();
        var unknown = entries
            .Where(e => e.State != 2 && e.Category == HotkeyScanner.CatUnknown)
            .OrderBy(e => e.Mods).ThenBy(e => e.Vk)
            .ToList();

        W("=== 已占用 · 未知 ===");
        W($"共 {entries.Count} 个候选，已占用 {entries.Count(e => e.State != 2)}，其中未知 {unknown.Count}");
        W("");
        foreach (var e in unknown)
            W($"  {e.Combo,-22} error={e.Error} guess={e.Guess}");

        // ── 环境前提：这些组件在不在，决定了「未知」大概率属于哪一类 ──
        W("");
        W("=== 环境前提 ===");
        foreach (var name in new[] { "explorer", "ctfmon", "TextInputHost", "ChsIME", "Weixin", "DingTalk" })
        {
            var ps = SafeProcs(name);
            W($"  {name,-16} {(ps.Count == 0 ? "未运行" : $"运行中 ×{ps.Count} pid={string.Join(",", ps.Select(p => p.Id))}")}");
        }

        W("");
        W($"  当前前台       {ForegroundInfo()}");
        W($"  本进程完整性   {IntegrityOf((uint)Environment.ProcessId)}");
        W($"  虚拟屏         {System.Windows.SystemParameters.VirtualScreenWidth}×{System.Windows.SystemParameters.VirtualScreenHeight}");

        // ── 逐个键做「同一线程重测」与「新线程重测」，排除探测本身的偶发失败 ──
        W("");
        W("=== 复测（同线程 / 新线程） ===");
        foreach (var e in unknown)
        {
            bool again = TryRegister(e.Mods, e.Vk, 0xC001, out var err1);
            bool onNewThread = false;
            int err2 = 0;
            var th = new System.Threading.Thread(() =>
            {
                onNewThread = TryRegister(e.Mods, e.Vk, 0xC002, out err2);
            });
            th.SetApartmentState(System.Threading.ApartmentState.STA);
            th.Start();
            th.Join();

            W($"  {e.Combo,-22} 同线程={(again ? "空闲" : "占用")} err={err1}  新线程={(onNewThread ? "空闲" : "占用")} err={err2}");
        }

        W("");
        W("=== 说明 ===");
        W("  err=1409 = 本会话里已有一个活着的线程注册了这组键。");
        W("  注册归属线程，线程退出系统自动释放 —— 所以「占用者已关闭/已卸载」不会留下占位。");
        W("  1409 只证明「有人注册」，不证明「有人处理」：注册者可以卡死、被挂起，或收到 WM_HOTKEY 后什么都不做。");

        try
        {
            Paths.EnsureDir(Path.Combine(Paths.Data, "tmp"));
            var p = Path.Combine(Paths.Data, "tmp", $"hkunknown-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(p, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            Log.Info("dev.hkunknown", "写盘", "未知占用诊断", "ok file=" + p);
            Console.WriteLine();
            Console.WriteLine("log: " + p);
        }
        catch (Exception ex)
        {
            Log.Error("dev.hkunknown", "写盘", "未知占用诊断", ex);
        }
    }

    private static List<Process> SafeProcs(string name)
    {
        try { return Process.GetProcessesByName(name).ToList(); }
        catch { return new List<Process>(); }
    }

    private static bool TryRegister(uint mods, uint vk, int id, out int err)
    {
        err = 0;
        bool ok = RegisterHotKey(IntPtr.Zero, id, mods | MOD_NOREPEAT, vk);
        if (ok) UnregisterHotKey(IntPtr.Zero, id);
        else err = Marshal.GetLastWin32Error();
        return ok;
    }

    private static string ForegroundInfo()
    {
        var h = GetForegroundWindow();
        GetWindowThreadProcessId(h, out var pid);
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return $"0x{h:X} pid={pid} 「{sb}」 完整性={IntegrityOf(pid)}";
    }

    /// <summary>读进程令牌的完整性级别。UIPI 会拦掉「低完整性进程注册的热键 & 高完整性前台窗口」。</summary>
    private static string IntegrityOf(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return "未知";
        IntPtr tok = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out tok)) return "未知";

            // 两次调用：先问长度，再取内容。缓冲区里是 TOKEN_MANDATORY_LABEL，
            // 开头一个指针指向 SID，SID 的最后 4 字节才是 RID（完整性级别）。
            GetTokenInformation(tok, TokenIntegrityLevel, IntPtr.Zero, 0, out var need);
            if (need <= 0) return "未知";
            var buf = Marshal.AllocHGlobal(need);
            try
            {
                if (!GetTokenInformation(tok, TokenIntegrityLevel, buf, need, out _))
                    return "未知";
                var sid = Marshal.ReadIntPtr(buf);
                int count = Marshal.ReadByte(sid, 1);
                int rid = Marshal.ReadInt32(sid, 8 + (count - 1) * 4);
                return rid switch
                {
                    >= 0x4000 => "系统/System",
                    >= 0x3000 => "管理员/High",
                    >= 0x2000 => "普通/Medium",
                    _ => "低/Low"
                };
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            if (tok != IntPtr.Zero) CloseHandle(tok);
            CloseHandle(h);
        }
    }

    private const uint MOD_NOREPEAT = 0x4000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public IntPtr Label;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr buf, int len, out int need);
}
