#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;

namespace Win11Toolbox.Dev;

/// <summary>
/// 仅 Debug 构建可用的自渲染截图入口（--shot &lt;png&gt; --page &lt;id&gt;）。
/// 用途：开发期逐页核对布局，不依赖屏幕截图，也不会进入 Release 包。
/// </summary>
public static class DevShot
{
    public static void Run(MainWindow win, string path, string page, string tab = "", int waitMs = 2200,
        string scroll = "", string pkg = "")
    {
        win.Show();

        win.Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(1200);
            try
            {
                win.Navigate(page);

                // 子标签（例如 C盘软件的 AppData）：命令行带上 --tab data 就直接落过去
                if (tab.Length > 0 && win.CurrentModule is Modules.SoftwareModule sw)
                    sw.DevShowTab(tab);
                if (tab.Length > 0 && win.CurrentModule is Modules.ContextMenuModule cm)
                    cm.DevShowTab(tab);

                // D盘安装器没有可拖的东西：命令行给个包路径直接载入
                if (pkg.Length > 0 && win.CurrentModule is Modules.InstallerModule im)
                    im.LoadForDev(pkg);
            }
            catch (Exception ex)
            {
                Log.Error("dev.shot", page, "切换页面", ex);
            }

            await Task.Delay(Math.Max(300, waitMs));

            try
            {
                if (scroll.Length > 0 && win.Content is DependencyObject dob)
                {
                    var sv = FindScroll(dob);
                    if (sv != null)
                    {
                        if (scroll == "end") sv.ScrollToEnd(); else sv.ScrollToTop();
                        await Task.Delay(400);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("dev.shot", page, "滚动页面", "fail", ex.Message);
            }

            try
            {
                // 渲染窗口内容而不是 Window 本身：WindowChrome 会给 Window 视觉加偏移，
                // 直接 Render(win) 会把标题栏裁掉。
                var root = win.Content as FrameworkElement ?? win;
                int w = Math.Max(400, (int)root.ActualWidth);
                int h = Math.Max(300, (int)root.ActualHeight);
                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(root);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var fs = File.Create(path);
                encoder.Save(fs);
                Log.Info("dev.shot", path, "自渲染截图", $"{w}x{h} page={page}");
            }
            catch (Exception ex)
            {
                Log.Error("dev.shot", path, "渲染截图", ex);
            }

            Shutdown();
        }, DispatcherPriority.Background);
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var inner = FindScroll(child);
            if (inner != null) return inner;
        }
        return null;
    }

    private static void Shutdown() => Application.Current.Shutdown(0);
}
#endif
