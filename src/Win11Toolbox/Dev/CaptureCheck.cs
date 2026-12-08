#if DEBUG
using System.IO;
using System.Text;
using System.Threading;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 捕获功能的端到端验证（仅 DEBUG，`--captest` 触发）。
///
/// 为什么要这一层：v0.4.1 的 bug 是「Pick 把成功当取消」，纯逻辑自检查不出来，
/// 因为它坏在 ShowDialog 的返回值这一环。这里真的弹出捕获窗、真的从外部注入一次 F12，
/// 再看 Pick 有没有把 (0, F12) 交回来 —— 有，就说明整条链路（钩子 → 判定 → 返回值）通了。
///
/// 注入必须由另一个线程做，且不能装钩子：钩子链里后装的先被调用，
/// 探针若也装一个并 return 1，产品自己的钩子就永远收不到事件，测出来是假失败。
/// </summary>
internal static class CaptureCheck
{
    public static void Run()
    {
        // 这里 MainWindow 还没建，捕获窗是本进程唯一的窗口。
        // 默认 ShutdownMode=OnLastWindowClose 会在第一次关窗时把应用关掉，
        // 第二次 ShowDialog 就会立刻返回 false —— 那是测试装置的坑，不是产品的。
        System.Windows.Application.Current.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;

        var lines = new List<string> { $"捕获端到端验证  {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };

        // 两个场景：单键 F12（查「能不能单独成键」）+ Ctrl+F9（查「修饰键自跟踪是否生效」）。
        var cases = new (string name, (int vk, bool down)[] seq, uint mods, uint vk)[]
        {
            ("F12 单键", new[] { (0x7B, true), (0x7B, false) }, 0u, 0x7Bu),
            ("Ctrl + F9", new[] { (0xA2, true), (0x78, true), (0x78, false), (0xA2, false) },
                HotkeyText.MOD_CONTROL, 0x78u)
        };

        var allOk = true;
        foreach (var (name, seq, wantMods, wantVk) in cases)
        {
            var injector = new Thread(() =>
            {
                // 等捕获窗装好钩子再注入。太早注入会漏到系统（F12 可能真的触发别的程序）。
                Thread.Sleep(1000);
                var (sent, err) = KeyProbe.Inject(seq);
                Log.Info("dev.captest", name, "注入按键", $"sent={sent} err={err}");
            })
            { IsBackground = true, Name = "captest-injector" };
            injector.Start();

            var picked = HotkeyCapture.Pick(null, $"　·　自动化验证：{name}");
            injector.Join(5000);

            var ok = picked is { } p && p.mods == wantMods && p.vk == wantVk;
            allOk &= ok;
            lines.Add(ok
                ? $"[PASS] {name} → Pick 返回 {HotkeyText.Compose(picked!.Value.mods, picked.Value.vk)}"
                : $"[FAIL] {name} → Pick 返回 {(picked is { } q ? HotkeyText.Compose(q.mods, q.vk) : "null（成功被当成取消）")}");
        }

        Directory.CreateDirectory(Paths.Temp);
        var path = Path.Combine(Paths.Temp, $"captest-{Paths.Stamp()}.log");
        File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
        Log.Info("dev.captest", "result", "捕获端到端验证", allOk ? "pass" : "fail");
    }
}
#endif
