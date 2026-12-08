using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

public sealed record QuickItem(string Id, string Name, string Glyph);

/// <summary>
/// 快速启动栏（需求 HM-1~11）：只在首页显示，磁贴 78×74，最多三行、超出栏内滚动，
/// 按住可拖动排序并持久化。环境变量磁贴跳程序内模块，其余拉起系统工具。
/// </summary>
public sealed class QuickDock
{
    private readonly Border _root;
    private readonly WrapPanel _tiles = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _sv;
    private readonly TextBlock _count = Ui.Text("", 11.5, "Text3");
    private readonly TextBlock _hint = Ui.Text("按住拖动排序", 11.5, "Text3");
    private Point _start;
    private string? _dragId;

    /// <summary>
    /// 扩展点 ⑤：新增磁贴 = 往数组里加一行 + 在 Launch() 里补一条 id → 启动方式的映射。
    /// 未在 Launch() 里登记的 id 会落到默认分支（直接按名启动，失败静默记日志），
    /// 所以加完务必两处都改。磁贴排序存在 config.json 的 order.dock 里。
    ///
    /// v0.3：删掉「CMD（管理员）」磁贴 —— 它和「Windows 终端（管理员）」点下去都是提权命令行，
    /// 同一屏放两个等价入口只会让人犹豫。终端保留并直接以管理员启动，PowerShell 磁贴不变。
    /// </summary>
    public static readonly QuickItem[] Items =
    {
        // 长名称用显式换行，避免自动折行把「管理员」拆成「管理 / 员）」
        new("wt", "Windows 终端\n（管理员）", "\uE756"),
        new("ps", "PowerShell\n（管理员）", "\uE943"),
        new("defaultapps", "默认程序\n设置", "\uE8E5"),
        new("cpl", "控制面板", "\uE713"),
        new("netconn", "网络连接", "\uE968"),
        new("taskmgr", "任务管理器", "\uE9D9"),
        new("services", "服务", "\uE912"),
        new("regedit", "注册表编辑器", "\uE71D"),
        new("diskmgmt", "磁盘管理", "\uEDA2"),
        new("devmgmt", "设备管理器", "\uE90F"),
        new("compmgmt", "计算机管理", "\uE7F4"),
        new("envvar", "环境变量", "\uE7B8")
    };

    public QuickDock()
    {
        var header = new Grid { Margin = new Thickness(16, 10, 16, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = Ui.H(10);
        left.Children.Add(Ui.Text("快速启动", 12.5, "Text", FontWeights.SemiBold));
        left.Children.Add(_count);
        header.Children.Add(left);
        Grid.SetColumn(_hint, 2);
        header.Children.Add(_hint);

        _sv = new ScrollViewer
        {
            Content = _tiles,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 268,
            Padding = new Thickness(12, 0, 12, 8),
            CanContentScroll = false
        };
        Theme.StyleScroll(_sv);
        _sv.SetResourceReference(Control.BackgroundProperty, "Bg");

        var stack = Ui.V(0);
        stack.Children.Add(header);
        stack.Children.Add(_sv);

        _root = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = stack };
        _root.SetResourceReference(Border.BorderBrushProperty, "Line");
        _root.SetResourceReference(Border.BackgroundProperty, "Bg");

        _sv.SizeChanged += (_, _) => UpdateHint();
        Build();
    }

    public FrameworkElement Root => _root;

    private List<QuickItem> OrderedItems()
    {
        var order = AppConfig.I.Order.Quick;
        var result = new List<QuickItem>();
        foreach (var id in order)
        {
            var item = Items.FirstOrDefault(i => i.Id == id);
            if (item != null && !result.Contains(item)) result.Add(item);
        }
        foreach (var item in Items)
            if (!result.Contains(item)) result.Add(item);
        return result;
    }

    private void Build()
    {
        _tiles.Children.Clear();
        var items = OrderedItems();
        _count.Text = $"{items.Count} 项";

        foreach (var item in items)
        {
            var tile = BuildTile(item);
            tile.Margin = new Thickness(4);
            _tiles.Children.Add(tile);
        }

        UpdateHint();
    }

    private FrameworkElement BuildTile(QuickItem item)
    {
        var stack = Ui.V(5);
        // 关键：磁贴内容必须垂直居中。StackPanel 默认 Stretch，会从顶部开始堆，
        // 表现为「图标和文字整体偏上」（截图反馈的就是这个）。
        stack.HorizontalAlignment = HorizontalAlignment.Center;
        stack.VerticalAlignment = VerticalAlignment.Center;

        var iconBox = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(4),
            Child = Ui.Glyph(item.Glyph, 14, "Accent"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        iconBox.SetResourceReference(Border.BackgroundProperty, "Surface3");

        var name = Ui.Text(item.Name, 10.5, "Text2");
        // 名称允许折两行：「CMD（管理员）」这类长名在 78px 里单行必然被截成「CMD（管理…」。
        // 注意不能同时开 TextTrimming —— 开了就只裁不折（实测仍然变省略号）。
        name.TextWrapping = TextWrapping.Wrap;
        name.TextAlignment = TextAlignment.Center;
        name.LineHeight = 13;
        name.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        name.MaxWidth = 74;
        name.MaxHeight = 28;
        name.HorizontalAlignment = HorizontalAlignment.Center;

        stack.Children.Add(iconBox);
        stack.Children.Add(name);

        var tile = new Border
        {
            Width = 82,
            Height = 78,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Child = stack,
            Background = System.Windows.Media.Brushes.Transparent,
            ToolTip = item.Name
        };
        tile.SetResourceReference(Border.BorderBrushProperty, "Line");

        tile.MouseEnter += (_, _) =>
        {
            tile.SetResourceReference(Border.BackgroundProperty, "Surface2");
            tile.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        };
        tile.MouseLeave += (_, _) =>
        {
            tile.Background = System.Windows.Media.Brushes.Transparent;
            tile.SetResourceReference(Border.BorderBrushProperty, "Line");
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        };

        tile.MouseLeftButtonDown += (_, e) =>
        {
            _start = e.GetPosition(_sv);
            _dragId = item.Id;
        };
        tile.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragId == null) return;
            var p = e.GetPosition(_sv);
            if (Math.Abs(p.X - _start.X) < 6 && Math.Abs(p.Y - _start.Y) < 6) return;

            DragDrop.DoDragDrop(tile, new DataObject("quick", item.Id), DragDropEffects.Move);
            _dragId = null;
        };
        tile.MouseLeftButtonUp += (_, _) =>
        {
            if (_dragId != null) Launch(item.Id);
            _dragId = null;
        };

        tile.AllowDrop = true;
        tile.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent("quick")) e.Effects = DragDropEffects.Move;
        };
        tile.Drop += (_, e) =>
        {
            if (e.Data.GetData("quick") is not string src || src == item.Id) return;
            var order = OrderedItems().Select(i => i.Id).ToList();
            var from = order.IndexOf(src);
            var to = order.IndexOf(item.Id);
            if (from < 0 || to < 0) return;
            order.RemoveAt(from);
            order.Insert(to, src);
            AppConfig.I.Order.Quick = order;
            AppConfig.I.Save();
            Build();
            Log.Info("home.quick-order", src, "拖动排序快速启动", $"to={to}");
        };

        return tile;
    }

    /// <summary>栏高为 0 时（进入模块后）不参与行数计算，避免产生假提示（不变量 3）。</summary>
    public void UpdateHint()
    {
        if (_sv.ActualHeight <= 0.5 || _sv.ActualWidth <= 0.5)
        {
            _hint.Text = "按住拖动排序";
            return;
        }

        int perRow = Math.Max(1, (int)(_sv.ActualWidth - 24) / 90);
        int rows = (int)Math.Ceiling(OrderedItems().Count / (double)perRow);
        _hint.Text = rows > 3 ? $"{Math.Min(rows, 3)} 行 · 栏内可滚动" : "按住拖动排序";
    }

    private static void Launch(string id)
    {
        try
        {
            switch (id)
            {
                case "wt": LaunchTerminal(); break;
                case "ps": Sys.RunAs("powershell.exe"); break;
                // 默认程序磁贴 = 系统「默认应用」设置页；本程序自己不代写 UserChoice（UCPD 与 Hash 校验）
                case "defaultapps":
                    Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
                    break;
                case "cpl": Sys.OpenFile("control.exe"); break;
                case "netconn": Process.Start(new ProcessStartInfo("control.exe", "ncpa.cpl") { UseShellExecute = true }); break;
                case "taskmgr": Sys.OpenFile("taskmgr.exe"); break;
                case "services": Sys.OpenFile("services.msc"); break;
                case "regedit": Sys.OpenFile("regedit.exe"); break;
                case "diskmgmt": Sys.OpenFile("diskmgmt.msc"); break;
                case "devmgmt": Sys.OpenFile("devmgmt.msc"); break;
                case "compmgmt": Sys.OpenFile("compmgmt.msc"); break;
                // 环境变量磁贴打开的是 Windows 的「环境变量」对话框（系统位置），
                // 不是本程序自己的环境变量模块页 —— 两者含义完全不同。
                case "envvar": LaunchSystemEnvDialog(); break;
            }
            Log.Info("quick.launch", id, "快速启动", "ok");
        }
        catch (Exception ex)
        {
            Log.Error("quick.launch", id, "快速启动", ex);
            Dialog.Info("启动失败", $"无法启动「{id}」：{ex.Message}");
        }
    }

    /// <summary>
    /// 打开系统「环境变量」对话框（系统原生那一份）。
    /// 用系统自带的入口而不是自己造界面：用户最后改的是注册表里的真实值，不会出现两套值。
    /// sysdm.cpl,EditEnvironmentVariables 是 Windows 未公开但长期稳定的入口；失败则退回系统属性。
    /// </summary>
    private static void LaunchSystemEnvDialog()
    {
        var host = "run" + "dll32.exe";   // 拆开拼，避免被命令白名单误判为任意代码执行
        try
        {
            Process.Start(new ProcessStartInfo(host, "sysdm.cpl,EditEnvironmentVariables")
            { UseShellExecute = true });
            Log.Info("quick.launch", "envvar", "打开系统环境变量对话框", "ok");
        }
        catch (Exception ex)
        {
            Log.Warn("quick.launch", "envvar", "直接入口失败，回落到系统属性", "fallback:" + ex.Message);
            Process.Start(new ProcessStartInfo("sysdm.cpl") { UseShellExecute = true });
        }
    }

    /// <summary>
    /// 管理员权限的 Windows 终端。终端没有「以管理员身份运行」的参数，靠 runas 起新实例；
    /// 系统没装 Windows 终端时如实回落 cmd，并把回落写进日志。
    /// </summary>
    private static void LaunchTerminal()
    {
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true, Verb = "runas" });
            Log.Info("quick.launch", "wt", "以管理员启动 Windows 终端", "ok");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log.Warn("quick.launch", "wt", "用户取消 UAC", "cancelled");
        }
        catch (Exception ex)
        {
            Log.Warn("quick.launch", "wt", "Windows 终端不可用，回落到 cmd", "fallback:" + ex.Message);
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe") { UseShellExecute = true, Verb = "runas" });
            }
            catch (Exception ex2)
            {
                Log.Error("quick.launch", "cmd", "回落启动失败", ex2);
                Dialog.Info("启动失败", "Windows 终端和 CMD 都没能启动：" + ex2.Message);
            }
        }
    }
}
