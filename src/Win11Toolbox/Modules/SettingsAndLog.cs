using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>全局设置（需求 10 章）：主题、数据目录、恢复默认排序、版本号。</summary>
public sealed class SettingsView
{
    private readonly ScrollViewer _root;
    private readonly List<(Button btn, string mode)> _themeButtons = new();

    public SettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("设置", "全局项。模块专属设置从各自页面右上角的齿轮进入。"));

        // 扩展点 ⑥：新增全局设置项 → 在这里再插一张 Ui.Card（主题 / 数据目录 / 排序各有卡片）。
        // 只放「跨模块」的项；单个模块的开关请写在该模块的 CreateSettingsView() 里，
        // 否则设置页会越堆越长，模块之间的耦合也会从这里渗进来。

        // 主题
        var themeCard = Ui.Card(null, new Thickness(16, 14, 16, 16));
        var themeBox = Ui.V(10);
        themeBox.Children.Add(Ui.Text("主题", 13, "Text", FontWeights.SemiBold));
        themeBox.Children.Add(Ui.Text("跟随系统时，Windows 切换深浅色会即时跟随。", 11.5, "Text3", null, true));

        var seg = Ui.H(6);
        seg.Margin = new Thickness(0, 4, 0, 0);
        AddThemeButton(seg, "跟随系统", "system");
        AddThemeButton(seg, "浅色", "light");
        AddThemeButton(seg, "深色", "dark");
        themeBox.Children.Add(seg);
        themeCard.Child = themeBox;
        page.Children.Add(themeCard);

        // 数据目录
        var dataCard = Ui.Card(null, new Thickness(16, 14, 16, 16));
        var dataBox = Ui.V(8);
        dataBox.Children.Add(Ui.Text("数据目录", 13, "Text", FontWeights.SemiBold));
        var pathRow = new Grid();
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pathBox = Ui.Input(Paths.Data);
        pathBox.Height = 26;
        pathBox.ToolTip = Paths.Data;
        pathBox.IsReadOnly = true;
        pathRow.Children.Add(pathBox);
        var pathBtns = Ui.H(6);
        pathBtns.Children.Add(Ui.Btn("复制", () =>
        {
            try { Clipboard.SetText(Paths.Data); Status.Set("已复制数据目录路径"); }
            catch (Exception ex) { Log.Error("settings.copy", Paths.Data, "复制路径", ex); }
        }, "BtnMini"));
        pathBtns.Children.Add(Ui.Btn("打开", () => Sys.OpenFolder(Paths.Data), "BtnMini"));
        Grid.SetColumn(pathBtns, 1);
        pathRow.Children.Add(pathBtns);
        dataBox.Children.Add(pathRow);
        dataBox.Children.Add(Ui.Text("配置、快照、日志都在这里，整包可拷到别的机器继续用。程序不写 %APPDATA%。", 11.5, "Text3", null, true));
        dataCard.Child = dataBox;
        page.Children.Add(dataCard);

        // 排序
        var orderCard = Ui.Card(null, new Thickness(16, 14, 16, 16));
        var orderBox = Ui.V(8);
        orderBox.Children.Add(Ui.Text("排序", 13, "Text", FontWeights.SemiBold));
        var orderRow = Ui.H(8);
        orderRow.Children.Add(Ui.Btn("恢复默认排序", () =>
        {
            if (!Dialog.Confirm("恢复默认排序", "模块卡片与快速启动磁贴都会回到默认顺序，当前顺序不保留。")) return;
            AppConfig.I.Order = new OrderCfg();
            AppConfig.I.Save();
            Log.Info("settings.order", "order", "恢复默认排序", "ok");
            Dialog.Info("已恢复", "下次回到首页即按默认顺序排列。");
        }));
        orderRow.Children.Add(Ui.Text("也可以直接在首页按住卡片 / 磁贴拖动。", 11.5, "Text3"));
        orderBox.Children.Add(orderRow);
        orderCard.Child = orderBox;
        page.Children.Add(orderCard);

        // 关于
        var about = Ui.V(4);
        about.Margin = new Thickness(2, 18, 0, 0);
        about.Children.Add(Ui.Text("Win11 工具箱 v0.1.0", 12, "Text2"));
        about.Children.Add(Ui.Text("单文件自包含 · 无托盘 · 无开机自启 · 不联网 · 不写 %APPDATA%", 11, "Text3"));
        page.Children.Add(about);

        _root = Ui.Scroll(page);
        RefreshThemeButtons();
    }

    public FrameworkElement Root => _root;

    private void AddThemeButton(Panel host, string label, string mode)
    {
        var btn = Ui.Btn(label, () =>
        {
            Theme.Apply(mode);
            RefreshThemeButtons();
            Status.Set($"主题已切换为「{label}」");
        }, "Btn");
        _themeButtons.Add((btn, mode));
        host.Children.Add(btn);
    }

    private void RefreshThemeButtons()
    {
        foreach (var (btn, mode) in _themeButtons)
        {
            var active = string.Equals(AppConfig.I.Theme, mode, StringComparison.OrdinalIgnoreCase);
            btn.Style = (Style)Application.Current.Resources[active ? "BtnPrimary" : "Btn"];
        }
    }
}

/// <summary>运行日志页：读 data\logs 尾部，便于核对最近一次操作做了什么。</summary>
public sealed class LogView
{
    private readonly Grid _root = new();
    private readonly TextBox _box = new();

    public LogView()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new Grid { Margin = new Thickness(30, 18, 30, 10) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(3);
        text.Children.Add(Ui.Text("运行日志", 21, "Text", FontWeights.SemiBold));
        text.Children.Add(Ui.Text("JSONL 明文，一行一次操作。保留 7 天，按天分文件。此处只展示当天文件尾部 400 行，中文已解码显示。", 12, "Text2"));
        head.Children.Add(text);

        var btns = Ui.H(8);
        btns.Children.Add(Ui.Btn("刷新", Load, "Btn"));
        btns.Children.Add(Ui.Btn("打开日志目录", () => Sys.OpenFolder(Paths.Logs), "Btn"));
        btns.Children.Add(Ui.Btn("复制最近 50 行", () =>
        {
            try
            {
                var lines = Log.Tail(50);
                Clipboard.SetText(string.Join(Environment.NewLine, lines));
                Status.Set("已复制最近 50 行日志");
            }
            catch (Exception ex) { Log.Error("log.copy", "logs", "复制日志", ex); }
        }, "Btn"));
        Grid.SetColumn(btns, 1);
        btns.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(btns);

        _root.Children.Add(head);

        _box.IsReadOnly = true;
        _box.AcceptsReturn = true;
        _box.TextWrapping = TextWrapping.NoWrap;
        _box.FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace");
        _box.FontSize = 11.5;
        _box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _box.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _box.Padding = new Thickness(10);
        _box.SetResourceReference(Control.BackgroundProperty, "Surface");
        _box.SetResourceReference(TextBox.ForegroundProperty, "Text2");
        _box.SetResourceReference(TextBox.BorderBrushProperty, "Line");
        _box.BorderThickness = new Thickness(1);

        var host = new Border { Margin = new Thickness(30, 0, 30, 22), Child = _box };
        Grid.SetRow(host, 1);
        _root.Children.Add(host);

        Load();
    }

    public FrameworkElement Root => _root;

    private void Load()
    {
        try
        {
            var file = Log.TodayFile;
            if (file.Length == 0 || !File.Exists(file))
            {
                _box.Text = "今天还没有日志。";
                return;
            }

            var all = File.ReadAllLines(file);
            var tail = all.Skip(Math.Max(0, all.Length - 400));
            // 文件里保留原始 JSONL（\uXXXX 转义）；界面解码成中文，否则一片 \u 无法核对
            _box.Text = string.Join(Environment.NewLine, tail.Select(Unescape));
            _box.ScrollToEnd();
        }
        catch (Exception ex)
        {
            _box.Text = "读取日志失败：" + ex.Message;
            Log.Error("log.read", "logs", "读取日志文件", ex);
        }
    }

    /// <summary>把 \uXXXX 转义还原成字符，便于在界面里直接读中文。</summary>
    private static string Unescape(string line)
    {
        if (line.IndexOf("\\u", StringComparison.Ordinal) < 0) return line;
        return Regex.Replace(line, @"\\u([0-9a-fA-F]{4})",
            m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
    }
}
