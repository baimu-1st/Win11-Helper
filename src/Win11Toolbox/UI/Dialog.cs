using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Win11Toolbox.UI;

/// <summary>
/// 模态对话框。全部自绘，跟随当前主题。
/// 所有破坏性动作都必须经过这里，避免直接执行后无法回退。
/// </summary>
public static class Dialog
{
    private static Window? OwnerWindow => Application.Current?.MainWindow;

    public static bool Confirm(string title, string message, string okText = "确定",
        bool danger = false, string? hint = null, string cancelText = "取消")
    {
        var result = false;
        var win = Build(title, message, hint, out var body);

        var buttons = Ui.H(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 18, 0, 0);

        var cancel = Ui.Btn(cancelText, () => win.DialogResult = false);
        var ok = Ui.Btn(okText, () => win.DialogResult = true, danger ? "BtnDanger" : "BtnPrimary");
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        body.Children.Add(buttons);
        win.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) win.DialogResult = false;
            else if (e.Key == Key.Enter) win.DialogResult = true;
        };

        if (win.ShowDialog() == true) result = true;
        return result;
    }

    public static string? Prompt(string title, string label, string initial = "", string? hint = null)
    {
        string? result = null;
        var win = Build(title, label, hint, out var body);

        var input = Ui.Input(initial);
        input.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(input);

        var buttons = Ui.H(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 18, 0, 0);

        var cancel = Ui.Btn("取消", () => win.DialogResult = false);
        var ok = Ui.Btn("确定", () => win.DialogResult = true, "BtnPrimary");
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        body.Children.Add(buttons);

        win.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        win.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) win.DialogResult = false;
            else if (e.Key == Key.Enter) win.DialogResult = true;
        };

        if (win.ShowDialog() == true) result = input.Text.Trim();
        return result;
    }

    public static void Info(string title, string message, string? hint = null, bool selectable = false, double width = 460)
    {
        var win = Build(title, message, hint, out var body, selectable, width);

        var buttons = Ui.H(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 18, 0, 0);
        buttons.Children.Add(Ui.Btn("知道了", () => win.DialogResult = true, "BtnPrimary"));
        body.Children.Add(buttons);

        win.KeyDown += (_, e) => { if (e.Key is Key.Escape or Key.Enter) win.DialogResult = true; };
        win.ShowDialog();
    }

    /// <summary>多选一：返回索引，取消返回 -1。用于「清除」这类必须区分含义的场景。</summary>
    public static int Choose(string title, string message, params (string title, string desc)[] options)
    {
        int picked = -1;
        var win = Build(title, message, null, out var body);

        for (int i = 0; i < options.Length; i++)
        {
            int index = i;
            var card = Ui.Card(null, new Thickness(14, 10, 14, 10), "Surface2", 7, "Line");
            var inner = Ui.V(3);
            inner.Children.Add(Ui.Text(options[i].title, 13, "Text", FontWeights.SemiBold));
            inner.Children.Add(Ui.Text(options[i].desc, 11.5, "Text3", null, true));
            card.Child = inner;
            card.Cursor = Cursors.Hand;
            card.Margin = new Thickness(0, i == 0 ? 10 : 8, 0, 0);
            card.MouseEnter += (_, _) => card.SetResourceReference(Border.BorderBrushProperty, "Accent");
            card.MouseLeave += (_, _) => card.SetResourceReference(Border.BorderBrushProperty, "Line");
            card.MouseLeftButtonDown += (_, _) => { picked = index; win.DialogResult = true; };
            body.Children.Add(card);
        }

        var buttons = Ui.H(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 16, 0, 0);
        buttons.Children.Add(Ui.Btn("取消", () => win.DialogResult = false));
        body.Children.Add(buttons);

        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.DialogResult = false; };
        win.ShowDialog();
        return picked;
    }

    /// <summary>可滚动文本面板（失败列表、日志摘录）。返回是否点了附加按钮。</summary>
    public static bool TextPanel(string title, string message, string content,
        string okText = "关闭", string? extraText = null)
    {
        bool extra = false;
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Width = 700,
            Height = 500,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false,
            WindowStartupLocation = OwnerWindow != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = OwnerWindow,
            Title = title
        };

        var body = Ui.V(10);
        body.Children.Add(Ui.Text(title, 15, "Text", FontWeights.SemiBold));
        body.Children.Add(Ui.Text(message, 12.5, "Text2", null, true));

        var box = new TextBox
        {
            Text = content,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
            FontSize = 11.5,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(8),
            Height = 300
        };
        box.SetResourceReference(TextBox.BackgroundProperty, "Bg");
        box.SetResourceReference(TextBox.ForegroundProperty, "Text2");
        box.SetResourceReference(TextBox.BorderBrushProperty, "LineStrong");
        body.Children.Add(box);

        var buttons = Ui.H(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 6, 0, 0);
        if (extraText != null)
        {
            buttons.Children.Add(Ui.Btn(extraText, () => { extra = true; win.DialogResult = true; }));
        }
        buttons.Children.Add(Ui.Btn(okText, () => win.DialogResult = true, "BtnPrimary"));
        body.Children.Add(buttons);

        var shell = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(22, 20, 22, 18),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 8, Opacity = 0.5, Color = Colors.Black }
        };
        shell.SetResourceReference(Border.BackgroundProperty, "ModalBg");
        shell.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        shell.Child = body;

        var host = new Grid { Margin = new Thickness(18) };
        host.Children.Add(shell);
        win.Content = host;
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.DialogResult = false; };

        win.ShowDialog();
        return extra;
    }

    private static Window Build(string title, string message, string? hint, out StackPanel body,
        bool selectable = false, double width = 460)
        => BuildShell(title, message, hint, out body, selectable, width);

    /// <summary>弹窗外壳（开发期截图也用同一套，避免截图和真弹窗长得不一样）。</summary>
    internal static Window BuildShell(string title, string message, string? hint, out StackPanel body,
        bool selectable = false, double width = 460)
    {
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Height,
            Width = width,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = OwnerWindow != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Title = title
        };

        // Owner 单独设：Application.MainWindow 会被赋成「第一个构造出来的 Window」，
        // 开发期截图（--dlgshot）里第一个窗口就是弹窗自己，写进初始化器会抛
        // 「无法将 Owner 属性设置为它本身」。
        var owner = OwnerWindow;
        if (owner != null && !ReferenceEquals(owner, win)) win.Owner = owner;

        body = Ui.V(10);
        body.Children.Add(Ui.Text(title, 15, "Text", FontWeights.SemiBold));
        // 说明里有包名、路径、命令行时，文字必须能选中复制 —— 否则只能手抄
        body.Children.Add(selectable
            ? Ui.SelectableText(message, 12.5, "Text2", 320)
            : Ui.Text(message, 12.5, "Text2", null, true));

        if (!string.IsNullOrWhiteSpace(hint))
        {
            var h = selectable
                ? (FrameworkElement)Ui.SelectableText(hint!, 11.5, "Amber", 220)
                : Ui.Text(hint!, 11.5, "Amber", null, true);
            h.Margin = new Thickness(0, 2, 0, 0);
            body.Children.Add(h);
        }

        var shell = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(22, 20, 22, 18),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 8, Opacity = 0.5, Color = Colors.Black }
        };
        shell.SetResourceReference(Border.BackgroundProperty, "ModalBg");
        shell.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        shell.Child = body;

        var host = new Grid { Margin = new Thickness(18) };
        host.Children.Add(shell);
        win.Content = host;

        win.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { win.DragMove(); } catch { }
            }
        };

        return win;
    }
}
