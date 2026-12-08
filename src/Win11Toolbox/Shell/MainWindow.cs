using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;
using Win11Toolbox.UI;

namespace Win11Toolbox.Shell;

/// <summary>
/// 单窗口外壳：标题栏 34 + 常驻导航栏 52 + 内容区 + 快速启动（仅首页）+ 状态条 28。
/// 切页只替换内容区，窗口与导航栏不重建（需求 SH-3/4）。
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Grid _root = new();
    private readonly Grid _contentHost = new();
    private readonly TextBlock _title = Ui.Text("首页", 17, "Text", FontWeights.SemiBold);
    private readonly TextBlock _sub = Ui.Text("", 11.5, "Text3");
    private readonly StackPanel _actions = Ui.H(8);
    private Button _back = null!;
    private Button _gear = null!;
    private TextBlock _statusText = Ui.Text("", 11.5, "Text3");
    private Border _banner = null!;
    private RowDefinition _bannerRow = null!;
    private RowDefinition _dockRow = null!;
    private QuickDock _dock = null!;
    private Button _maxBtn = null!;

    private readonly HomeView _home = new();
    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private string _current = "home";
    private ModuleBase? _currentModule;

    /// <summary>当前展示的模块。开发期截图（--shot --tab）要切到子标签时需要。</summary>
    internal ModuleBase? CurrentModule => _currentModule;

    /// <summary>状态条上的版本号取程序集版本（csproj 里改一处即可，别在界面里写死）。</summary>
    private static string AppVersion
    {
        get
        {
            try
            {
                var v = typeof(MainWindow).Assembly.GetName().Version;
                return v == null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";
            }
            catch { return "?"; }
        }
    }

    public MainWindow()
    {
        Title = "Win11 工具箱";
        Width = AppConfig.I.Window.Width;
        Height = AppConfig.I.Window.Height;
        MinWidth = 980;
        MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        Background = Theme.Get("Bg");
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        BuildLayout();
        RestoreWindowBounds();

        Icon = LoadAppIcon();

        Nav.Window = this;
        Navigate("home");

        Closing += (_, _) => SaveBounds();
        StateChanged += (_, _) => UpdateMaxGlyph();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.LeftAlt || e.Key == Key.System) return;
            if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.Left)
            {
                e.Handled = true;
                GoBack();
            }
        };
    }

    private void BuildLayout()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });      // 0 标题栏
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });      // 1 导航栏
        _bannerRow = new RowDefinition { Height = new GridLength(0) };                    // 2 提示条
        _root.RowDefinitions.Add(_bannerRow);
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3 内容
        _dockRow = new RowDefinition { Height = GridLength.Auto };                        // 4 快速启动
        _root.RowDefinitions.Add(_dockRow);
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });      // 5 状态条

        _root.SetResourceReference(Panel.BackgroundProperty, "Bg");

        var titleBar = BuildTitleBar();
        Grid.SetRow(titleBar, 0);
        _root.Children.Add(titleBar);

        var navBar = BuildNav();
        Grid.SetRow(navBar, 1);
        _root.Children.Add(navBar);

        _banner = BuildBanner();
        _bannerRow.Height = new GridLength(0);
        Grid.SetRow(_banner, 2);
        _root.Children.Add(_banner);

        _contentHost.SetResourceReference(BackgroundProperty, "Bg");
        Grid.SetRow(_contentHost, 3);
        _root.Children.Add(_contentHost);

        _dock = new QuickDock();
        Grid.SetRow(_dock.Root, 4);
        _root.Children.Add(_dock.Root);

        var status = BuildStatus();
        Grid.SetRow(status, 5);
        _root.Children.Add(status);

        Content = _root;
    }

    /// <summary>
    /// 任务栏 / Alt+Tab / 窗口缩略图用的图标。取 ico 里最大那帧，
    /// 由系统按 DPI 缩，比在代码里硬指定 32 更清楚。
    /// </summary>
    private static ImageSource? LoadAppIcon()
    {
        try
        {
            var dec = new IconBitmapDecoder(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute),
                BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad);
            var best = dec.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
            best?.Freeze();
            return best;
        }
        catch (Exception ex)
        {
            Log.Error("ui.icon", "加载", "Assets/app.ico", ex);
            return null;
        }
    }

    private FrameworkElement BuildTitleBar()
    {
        var bar = new Grid { Background = Brushes.Transparent };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = Ui.H(8);
        left.Margin = new Thickness(14, 0, 0, 0);
        left.Children.Add(Ui.Logo(15));
        left.Children.Add(Ui.Text("Win11 工具箱", 12, "Text2"));
        bar.Children.Add(left);

        var spacer = new Border();
        Grid.SetColumn(spacer, 1);
        bar.Children.Add(spacer);

        var buttons = Ui.H(0);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;

        var min = WindowButton("\uE921", () => WindowState = WindowState.Minimized);
        _maxBtn = WindowButton("\uE922", ToggleMaximize);
        var close = WindowButton("\uE8BB", Close, true);

        buttons.Children.Add(min);
        buttons.Children.Add(_maxBtn);
        buttons.Children.Add(close);
        Grid.SetColumn(buttons, 2);
        bar.Children.Add(buttons);

        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { ToggleMaximize(); return; }
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };

        return bar;
    }

    private static Button WindowButton(string glyph, Action click, bool danger = false)
    {
        var b = new Button
        {
            Content = Ui.Glyph(glyph, 10, "Text2"),
            Width = 46,
            Height = 34,
            Style = (Style)Application.Current.Resources["IconBtn"],
            Focusable = false
        };
        b.Click += (_, _) => click();
        if (danger)
        {
            b.MouseEnter += (_, _) => b.Background = Theme.Get("RedDim");
            b.MouseLeave += (_, _) => b.ClearValue(BackgroundProperty);
        }
        return b;
    }

    private FrameworkElement BuildNav()
    {
        var nav = new Border { BorderThickness = new Thickness(0, 0, 0, 1) };
        nav.SetResourceReference(BorderBrushProperty, "Line");
        nav.SetResourceReference(BackgroundProperty, "Bg");

        var grid = new Grid { Margin = new Thickness(12, 0, 14, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _back = Ui.IconButton("\uE72B", GoBack, "返回", 32, 13);
        _back.Margin = new Thickness(0, 0, 6, 0);
        grid.Children.Add(_back);

        var titleBox = Ui.H(10);
        titleBox.Children.Add(_title);
        titleBox.Children.Add(_sub);
        Grid.SetColumn(titleBox, 1);
        grid.Children.Add(titleBox);

        var right = Ui.H(6);
        _actions.HorizontalAlignment = HorizontalAlignment.Right;
        right.Children.Add(_actions);

        _gear = Ui.IconButton("\uE713", OpenSettingsForCurrent, "设置", 32, 14);
        right.Children.Add(_gear);

        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        nav.Child = grid;
        return nav;
    }

    private Border BuildBanner()
    {
        var b = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 8, 12, 8),
            Visibility = Visibility.Collapsed
        };
        b.SetResourceReference(BorderBrushProperty, "Line");
        b.SetResourceReference(BackgroundProperty, "Surface");

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.Text("", 12, "Amber", null, true);
        text.Name = "BannerText";
        g.Children.Add(text);

        var close = Ui.IconButton("\uE711", () => { _banner.Visibility = Visibility.Collapsed; _bannerRow.Height = new GridLength(0); }, "关闭", 24, 10);
        Grid.SetColumn(close, 1);
        g.Children.Add(close);

        b.Child = g;
        return b;
    }

    private FrameworkElement BuildStatus()
    {
        var b = new Border { BorderThickness = new Thickness(0, 1, 0, 0) };
        b.SetResourceReference(BorderBrushProperty, "Line");
        b.SetResourceReference(BackgroundProperty, "Bg");

        var g = new Grid { Margin = new Thickness(16, 0, 12, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(_statusText);

        var right = Ui.H(10);
        var logs = Ui.Btn("日志", () => Navigate("logs"), "BtnMini");
        var folder = Ui.Btn("打开数据目录", () => Sys.OpenFolder(Paths.Data), "BtnMini");
        right.Children.Add(logs);
        right.Children.Add(folder);
        right.Children.Add(Ui.Text("v" + AppVersion, 11, "Text3"));
        Grid.SetColumn(right, 1);
        g.Children.Add(right);

        b.Child = g;
        Status.Changed += t => _statusText.Text = t;
        return b;
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void UpdateMaxGlyph()
    {
        if (_maxBtn.Content is TextBlock t)
            t.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void GoBack()
    {
        var parts = _current.Split('/');
        if (parts.Length > 1 && parts[1] == "settings")
            Navigate(parts[0]);
        else
            Navigate("home");
    }

    private void OpenSettingsForCurrent()
    {
        if (_current == "home" || _current == "settings")
            Navigate("settings");
        else if (!_current.Contains('/'))
            Navigate(_current + "/settings");
    }

    public void Navigate(string page)
    {
        if (_currentModule != null && _current != page) _currentModule.OnLeave();
        _current = page;
        var parts = page.Split('/');
        var id = parts[0];
        var isSettings = parts.Length > 1 && parts[1] == "settings";
        var isHome = page == "home";
        var mod = ModuleHost.Get(id);
        _currentModule = mod;

        FrameworkElement view;
        if (_pages.TryGetValue(page, out var cached))
        {
            view = cached;
        }
        else
        {
            view = page switch
            {
                "home" => _home.Root,
                "settings" => new SettingsView().Root,
                "logs" => new LogView().Root,
                _ when isSettings && mod != null => mod.SettingsView,
                _ when mod != null => mod.View,
                _ => _home.Root
            };
            _pages[page] = view;
        }

        _contentHost.Children.Clear();
        _contentHost.Children.Add(view);

        _back.Visibility = isHome ? Visibility.Collapsed : Visibility.Visible;
        _gear.Visibility = isHome || (!isSettings && mod != null) ? Visibility.Visible : Visibility.Collapsed;

        _title.Text = page switch
        {
            "home" => "首页",
            "settings" => "设置",
            "logs" => "运行日志",
            _ when isSettings && mod != null => mod.Title + " 设置",
            _ => mod?.Title ?? "首页"
        };
        _sub.Text = !isSettings && mod != null ? mod.Desc : "";

        _actions.Children.Clear();
        if (!isHome && !isSettings && mod != null)
        {
            foreach (var act in mod.NavActions)
            {
                var btn = Ui.Btn(act.Text, act.Handler, act.Primary ? "BtnPrimary" : "Btn");
                _actions.Children.Add(btn);
            }
        }

        _dockRow.Height = isHome ? GridLength.Auto : new GridLength(0);
        _dock.Root.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;

        if (isHome)
        {
            _home.Refresh();
            Status.Set(_home.Summary);
            _home.UpdateDockHint();
        }
        else if (mod != null && !isSettings)
        {
            // 先回到初始展示，再走进入逻辑：从别的页面回来时不该带着上一次的搜索词/筛选/子标签
            mod.ResetOnEnter();
            mod.OnEnter();
            Status.Set(mod.StatusText);
        }
        else
        {
            Status.Set("");
        }
    }

    /// <summary>模块内部数据变化后，让外壳刷新统计与导航动作。</summary>
    public void RefreshChrome()
    {
        if (_current == "home")
        {
            _home.Refresh();
            Status.Set(_home.Summary);
        }
        else if (_currentModule != null)
        {
            Status.Set(_currentModule.StatusText);
            _actions.Children.Clear();
            foreach (var act in _currentModule.NavActions)
                _actions.Children.Add(Ui.Btn(act.Text, act.Handler, act.Primary ? "BtnPrimary" : "Btn"));
        }
    }

    public void ShowBanner(string text)
    {
        if (_banner.Child is Grid g && g.Children[0] is TextBlock t)
        {
            t.Text = text;
            _banner.Visibility = Visibility.Visible;
            _bannerRow.Height = GridLength.Auto;
        }
        Log.Warn("shell.banner", "MainWindow", "显示提示条", "ok", text);
    }

    private void RestoreWindowBounds()
    {
        var w = AppConfig.I.Window;
        var left = w.Left;
        var top = w.Top;

        if (double.IsNaN(left) || double.IsNaN(top) ||
            left < SystemParameters.VirtualScreenLeft - 50 || top < SystemParameters.VirtualScreenTop - 50 ||
            left > SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth ||
            top > SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
        {
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = (SystemParameters.PrimaryScreenHeight - Height) / 2;
        }
        else
        {
            Left = left;
            Top = top;
        }

        if (w.Maximized) WindowState = WindowState.Maximized;
    }

    private void SaveBounds()
    {
        try
        {
            var w = AppConfig.I.Window;
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;

            if (bounds.Width > 400 && bounds.Height > 300)
            {
                w.Width = bounds.Width;
                w.Height = bounds.Height;
                w.Left = bounds.Left;
                w.Top = bounds.Top;
                w.Maximized = WindowState == WindowState.Maximized;
                AppConfig.I.Save();
            }

            foreach (var m in ModuleHost.All) m.OnExit();
        }
        catch (Exception ex)
        {
            Log.Error("shell.close", "MainWindow", "保存窗口状态", ex);
        }
    }
}
