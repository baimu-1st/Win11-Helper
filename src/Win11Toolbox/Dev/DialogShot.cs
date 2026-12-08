#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Win11Toolbox.Core;
using Win11Toolbox.UI;

namespace Win11Toolbox.Dev;

/// <summary>
/// 开发期把弹窗版式渲染成 PNG（v1.8）。
///
/// 为什么单独做：弹窗是 ShowDialog 的模态循环，--shot 那套截不到它。
/// 「说明文字改成可选中的 TextBox」这种改动，光靠自检只能证明高度不为 0，
/// 文字挤不挤、有没有被裁，还是要看一张图。
/// 走的是 Dialog.BuildShell，与真弹窗同一套外壳，截图即所见。
/// </summary>
public static class DialogShot
{
    public static void Run(string png, string title, string message, string? hint, bool selectable, double width)
    {
        var win = Dialog.BuildShell(title, message, hint, out var body, selectable, width);

        var buttons = Ui.H(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 18, 0, 0);
        buttons.Children.Add(Ui.Btn("知道了", () => win.DialogResult = true, "BtnPrimary"));
        body.Children.Add(buttons);

        win.Loaded += (_, _) =>
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try { Capture(win, png); }
                catch (Exception ex) { Log.Error("dev.dlgshot", png, "渲染弹窗", ex); }
                win.DialogResult = true;
            };
            timer.Start();
        };

        win.ShowDialog();
        Log.Info("dev.dlgshot", png, "已渲染弹窗截图", $"selectable={selectable} width={width}");
    }

    private static void Capture(Window win, string png)
    {
        if (win.Content is not FrameworkElement root) return;

        root.UpdateLayout();
        const double dpi = 2.0;
        var w = Math.Max(1, (int)Math.Round(root.ActualWidth * dpi));
        var h = Math.Max(1, (int)Math.Round(root.ActualHeight * dpi));

        var rtb = new RenderTargetBitmap(w, h, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        rtb.Render(root);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));

        var dir = Path.GetDirectoryName(png);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(png);
        enc.Save(fs);
    }
}
#endif
