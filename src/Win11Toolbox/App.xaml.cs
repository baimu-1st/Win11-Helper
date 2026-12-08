using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox;

public partial class App : Application
{
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 提权子进程模式：不建窗口、不加载配置，做完写结果立即退出
        if (Elevation.TryHandleChild(e.Args))
        {
            Shutdown(0);
            return;
        }

        // 右键菜单标题探测子进程（右键菜单模块自己拉起的，见 MenuNameResolver）：
        // 必须排在单实例互斥体之前 —— 否则主窗口开着时会话里已经占着互斥体，
        // 子进程会被当成「重复启动」直接退出，标题永远补不上。
        var probeAt = Array.IndexOf(e.Args, Modules.MenuNameResolver.ProbeSwitch);
        if (probeAt >= 0 && e.Args.Length >= probeAt + 3)
        {
            Modules.MenuNameResolver.RunProbe(e.Args[probeAt + 1], e.Args.Skip(probeAt + 2));
            Shutdown(0);
            return;
        }

        Paths.EnsureWritable(out var writeError);
        Log.Init(Paths.Data);

        AppConfig.Load();

#if DEBUG
        // 开发期自检：不出窗口，跑完写 data\tmp\selftest-*.log 后退出（Release 包不包含）
        if (e.Args.Contains("--selftest"))
        {
            var ok = Dev.SelfTest.Run(e.Args);
            Shutdown(ok ? 0 : 1);
            return;
        }

        // 开发期端到端验证：真弹捕获窗 + 外部注入 F12，验证 Pick 能把结果交回来。
        // 这一层专门防「纯逻辑自检通过但实际按不出东西」的回归（v0.4.1 的坑）。
        if (e.Args.Contains("--captest"))
        {
            Dev.CaptureCheck.Run();
            Shutdown(0);
            return;
        }

        // 开发期实测归因探针：真实注入一次组合键，看谁响应（v0.4.2）。
        // 作用词典按这个探针拿到的窗口类名来写，不靠想象。
        var hpAt = Array.IndexOf(e.Args, "--hkprobe");
        if (hpAt >= 0)
        {
            Dev.ProbeCheck.Run(e.Args.Length > hpAt + 1 ? e.Args[hpAt + 1] : "ctrl+alt+a");
            Shutdown(0);
            return;
        }

        // 开发期只读诊断：列出所有「已占用 · 未知」的键，并给出成因线索（v0.4.4）。
        // 不注入、不弹窗，只查「注册状态 + 环境前提」。
        if (e.Args.Contains("--hkunknown"))
        {
            Dev.UnknownCheck.Run();
            Shutdown(0);
            return;
        }

        // 开发期只读诊断：打一张「修饰键 × 键」的占用矩阵，看是否某组件批量占了一整族。
        if (e.Args.Contains("--hkmatrix"))
        {
            Dev.UnknownCheck.RunMatrix();
            Shutdown(0);
            return;
        }

        if (e.Args.Contains("--hkesc"))
        {
            Dev.ProbeTrace.Esc();
            Shutdown(0);
            return;
        }

        // 开发期：把「应用包菜单项 · 详情」弹窗渲染成 PNG（v1.8）。
        // 弹窗是模态循环，--shot 截不到；这条专门用来核对可选文字的可读性。
        var dsAt = Array.IndexOf(e.Args, "--dlgshot");
        if (dsAt >= 0 && dsAt + 1 < e.Args.Length)
        {
            var pkgItem = Modules.ContextScanner.ScanAll().FirstOrDefault(i => i.IsPackage);
            if (pkgItem != null)
            {
                var (summary, body) = Modules.ContextMenuModule.PackageDetailText(pkgItem);
                Dev.DialogShot.Run(e.Args[dsAt + 1], "应用包注册的菜单项 · 详情", summary, body, true, 560);
            }
            Shutdown(0);
            return;
        }

        // 开发期端到端验证：右键菜单风格 Win11 ⇄ Win10 双向切换（v0.4.5）。
        // 会真实改写 HKCU 两处 CLSID，跑完自行还原；不重启资源管理器，屏幕上无变化。
        if (e.Args.Contains("--ctxtest"))
        {
            Dev.CtxMenuCheck.Run();
            Shutdown(0);
            return;
        }

        // 开发期诊断：把右键菜单的整条链路摊平（v1.7）。只读。
        var cmAt = Array.IndexOf(e.Args, "--ctxdump");
        if (cmAt >= 0)
        {
            var kw = e.Args.Length > cmAt + 1 && !e.Args[cmAt + 1].StartsWith("--") ? e.Args[cmAt + 1] : "";
            Dev.MenuDump.Run(kw);
            Shutdown(0);
            return;
        }

        // 开发期诊断：把「已装软件」的清点结果摊成文本（v1.1）。只读，不执行、不改注册表。
        var apAt = Array.IndexOf(e.Args, "--apps");
        if (apAt >= 0)
        {
            var filter = e.Args.Length > apAt + 1 && !e.Args[apAt + 1].StartsWith("--") ? e.Args[apAt + 1] : "";
            Dev.AppsCheck.Run(filter, e.Args.Contains("--apps-size"));
            Shutdown(0);
            return;
        }

        // 开发期诊断：「打开方式」里关不掉某程序时，摊开它在 Applications 下的全部登记项（v0.4.6）。
        // 默认只读；带 --assocblock-apply 才做一次「全写 → 回读 → 原样还原」。
        var abAt = Array.IndexOf(e.Args, "--assocblock");
        if (abAt >= 0)
        {
            var filter = e.Args.Length > abAt + 1 && !e.Args[abAt + 1].StartsWith("--") ? e.Args[abAt + 1] : "";
            Dev.AssocBlockCheck.Run(filter, e.Args.Contains("--assocblock-apply"));
            Shutdown(0);
            return;
        }

        // 开发期窗口取证：把注入后每一帧的全部顶层窗口做差分，用来定「覆盖层 vs 普通窗口」的判据（v0.4.3）。
        var htAt = Array.IndexOf(e.Args, "--hktrace");
        if (htAt >= 0)
        {
            var combo = e.Args.Length > htAt + 1 ? e.Args[htAt + 1] : "ctrl+alt+a";
            var ms = e.Args.Length > htAt + 2 && int.TryParse(e.Args[htAt + 2], out var m) ? m : 3000;
            Dev.ProbeTrace.Run(combo, ms);
            Shutdown(0);
            return;
        }
#endif

        Theme.Install(this);

        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            Log.Error("app.crash", "AppDomain", "未捕获异常", ex ?? new Exception("unknown"));
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("app.crash", "Task", "未观察的任务异常", args.Exception);
            args.SetObserved();
        };

        _mutex = new Mutex(true, @"Local\Win11Toolbox.SingleInstance", out var created);
#if DEBUG
        // 开发期截图（--shot）不与用户正在跑的实例互斥：只是渲染一页 PNG 后立刻退出，
        // 否则「本机已经开着工具箱」时永远没法核对布局。
        bool devShot = e.Args.Contains("--shot");
#else
        bool devShot = false;
#endif
        if (!created && !devShot)
        {
            MessageBox.Show("Win11 工具箱已经在运行。", "Win11 工具箱", MessageBoxButton.OK, MessageBoxImage.Information);
            Log.Warn("app.start", "Win11Toolbox.exe", "重复启动已阻止", "exit");
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        var win = new MainWindow();
        if (writeError.Length > 0)
            win.ShowBanner($"数据目录不可写（{writeError}），请把程序移到普通目录，例如 D:\\Tools\\");
        else if (AppConfig.I.LoadWarning != null)
            win.ShowBanner(AppConfig.I.LoadWarning);

        MainWindow = win;
        win.Show();

        // 启动后台预热热键扫描（v1.5）：让「截图键冲突」这类结论在用户点开热键页之前就出现在侧边栏。
        // 后台线程、不弹窗、失败只写日志 —— 不打扰是前提。
        Task.Run(Modules.HotkeyScanner.Warmup);

#if DEBUG
        // 开发期逐页截图，核对布局用；Release 包不包含这段代码
        if (e.Args.Length >= 2 && e.Args[0] == "--shot")
        {
            var page = e.Args.Length >= 4 && e.Args[2] == "--page" ? e.Args[3] : "home";
            var tab = Array.IndexOf(e.Args, "--tab") is var ti && ti > 0 && ti + 1 < e.Args.Length
                ? e.Args[ti + 1] : "";
            var wi = Array.IndexOf(e.Args, "--wait");
            var wait = wi > 0 && wi + 1 < e.Args.Length && int.TryParse(e.Args[wi + 1], out var ms) ? ms : 2200;
            var si = Array.IndexOf(e.Args, "--scroll");
            var scroll = si > 0 && si + 1 < e.Args.Length ? e.Args[si + 1] : "";
            var pi = Array.IndexOf(e.Args, "--pkg");
            var pkg = pi > 0 && pi + 1 < e.Args.Length ? e.Args[pi + 1] : "";
            Dev.DevShot.Run(win, e.Args[1], page, tab, wait, scroll, pkg);
        }
#endif
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            Log.Info("app.exit", "Win11Toolbox.exe", "进程退出", $"code={e.ApplicationExitCode}");
        }
        catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 单个操作失败不得导致进程崩溃（需求 12 章稳定性）
        Log.Error("app.ui-exception", "Dispatcher", "界面线程未处理异常", e.Exception);
        e.Handled = true;
        Dialog.Info("操作失败", e.Exception.Message, "错误已写入 data\\logs，可在底部状态条打开日志。");
    }
}
