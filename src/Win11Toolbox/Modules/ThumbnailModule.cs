using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>
/// 缩略图预热页。列表内部滚动（可视高度取行高整数倍，不露半行），
/// 进度控制台吸底固定，列表在它上方滚。
/// </summary>
public sealed class ThumbnailModule : ModuleBase
{
    private readonly ThumbRecordStore _store = ThumbRecordStore.Load();
    private ThumbEngine? _engine;
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _paused;

    private Grid? _root;
    private StackPanel? _listRows;
    private ScrollViewer? _listScroll;
    private TextBlock? _selText;
    private TextBlock? _cacheText;
    private TextBlock? _currentText;
    private TextBlock? _statText;
    private ProgressBar? _bar;
    private Button? _startBtn;
    private Button? _pauseBtn;
    private Button? _stopBtn;
    private Slider? _slider;
    private TextBlock? _hintText;
    private TextBlock? _failText;
    private TextBox? _searchBox;
    private CheckBox? _onlyInvalidBox;
    private string _search = "";
    private bool _onlyInvalid;
    private const int RowCompact = 44;
    private const int RowLoose = 62;

    public override string Id => "thumbs";
    public override string Title => "缩略图预热";
    public override string Desc => "让大媒体库在资源管理器里瞬间出图";
    public override string Glyph => "\uE91B";

    public override string Stat
    {
        get
        {
            var dirs = AppConfig.I.Thumbnail.Dirs;
            if (dirs.Count == 0) return "尚未添加目录";
            var invalid = dirs.Count(d => !Directory.Exists(d));
            return $"{dirs.Count} 个目录" + (invalid > 0 ? $" · {invalid} 个失效" : "");
        }
    }

    public override string StatusText => _selText?.Text ?? "";

    protected override FrameworkElement CreateView()
    {
        _root = new Grid();
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 0 });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _root.Children.Add(BuildHead());

        var listHost = BuildList();
        Grid.SetRow(listHost, 1);
        _root.Children.Add(listHost);

        var console = BuildConsole();
        Grid.SetRow(console, 2);
        _root.Children.Add(console);

        NormalizeSelection();
        RenderList();
        return _root;
    }

    public override void OnEnter()
    {
        NormalizeSelection();
        RenderList();
        UpdateSelectionText();
        UpdateCacheText();
    }

    /// <summary>每次进入回到初始展示：清搜索与「只看失效」，滚动回顶部（v0.3 反馈）。</summary>
    public override void ResetOnEnter()
    {
        _search = "";
        _onlyInvalid = false;
        if (_searchBox != null) _searchBox.Text = "";
        if (_onlyInvalidBox != null) _onlyInvalidBox.IsChecked = false;
        _listScroll?.ScrollToTop();
    }

    private void NormalizeSelection()
    {
        var cfg = AppConfig.I.Thumbnail;
        cfg.Dirs = cfg.Dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (cfg.SelectedDirs.Count == 0 && cfg.Dirs.Count > 0)
            cfg.SelectedDirs = cfg.Dirs.Where(Directory.Exists).ToList();

        cfg.SelectedDirs = cfg.SelectedDirs.Where(d => cfg.Dirs.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    private FrameworkElement BuildHead()
    {
        var head = Ui.V(6);
        head.Margin = new Thickness(30, 18, 30, 12);

        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = Ui.V(3);
        left.Children.Add(Ui.Text("缩略图预热", 21, "Text", FontWeights.SemiBold));
        left.Children.Add(Ui.Text("只读源文件，靠系统自己生成并写入缩略图缓存；增量跳过未改动的文件。按住某一行即可上下拖动调整顺序。", 12, "Text2", null, true));
        titleRow.Children.Add(left);

        var right = Ui.H(8);
        _cacheText = Ui.Text("", 11.5, "Text3");
        right.Children.Add(_cacheText);
        right.Children.Add(Ui.Btn("添加目录", AddDirectories, "BtnPrimary"));
        Grid.SetColumn(right, 1);
        right.VerticalAlignment = VerticalAlignment.Center;
        titleRow.Children.Add(right);

        head.Children.Add(titleRow);

        var tools = Ui.H(10);
        tools.Margin = new Thickness(0, 6, 0, 0);
        _selText = Ui.Text("", 11.5, "Text3");
        tools.Children.Add(_selText);
        tools.Children.Add(Ui.Btn("全选", () => SetAllSelected(true), "BtnMini"));
        tools.Children.Add(Ui.Btn("全不选", () => SetAllSelected(false), "BtnMini"));
        tools.Children.Add(Ui.Btn("移除失效", RemoveInvalid, "BtnMini"));

        // 保留引用：页面不重建，重新进入时要能把输入痕迹清掉
        var (searchRoot, searchBox) = Ui.SearchBox("搜索路径", 200, t => { _search = t; RenderList(); }, _search);
        _searchBox = searchBox;
        tools.Children.Add(searchRoot);

        var only = new CheckBox { Content = "只看失效", IsChecked = _onlyInvalid, VerticalAlignment = VerticalAlignment.Center };
        _onlyInvalidBox = only;
        only.Checked += (_, _) => { _onlyInvalid = true; RenderList(); };
        only.Unchecked += (_, _) => { _onlyInvalid = false; RenderList(); };
        tools.Children.Add(only);

        head.Children.Add(tools);
        return head;
    }

    private FrameworkElement BuildList()
    {
        var card = Ui.Card(null, new Thickness(0), "Surface", 8, "Line");
        card.Margin = new Thickness(30, 0, 30, 0);

        _listRows = Ui.V(0);
        _listScroll = new ScrollViewer
        {
            Content = _listRows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false
        };
        Theme.StyleScroll(_listScroll);
        _listScroll.SetResourceReference(Control.BackgroundProperty, "Surface");
        card.Child = _listScroll;

        _listScroll.SizeChanged += (_, _) => SnapListHeight();
        return card;
    }

    /// <summary>可视高度取行高整数倍，避免底部露出半行（需求 SH-14）。</summary>
    private void SnapListHeight()
    {
        if (_listScroll == null) return;
        int rowH = AppConfig.I.Thumbnail.ListMode == "loose" ? RowLoose : RowCompact;
        double avail = _listScroll.ActualHeight;
        if (avail <= 0) return;

        int rows = Math.Max(1, (int)(avail / rowH));
        double target = rows * rowH;
        if (Math.Abs(_listScroll.Height - target) > 0.5 && !double.IsNaN(target))
            _listScroll.Height = target;
    }

    private void RenderList()
    {
        if (_listRows == null) return;
        _listRows.Children.Clear();

        var cfg = AppConfig.I.Thumbnail;
        var dirs = cfg.Dirs.AsEnumerable();

        if (_onlyInvalid) dirs = dirs.Where(d => !Directory.Exists(d));
        if (_search.Length > 0) dirs = dirs.Where(d => d.Contains(_search, StringComparison.OrdinalIgnoreCase));

        var list = dirs.ToList();
        if (list.Count == 0)
        {
            _listRows.Children.Add(Ui.Empty(cfg.Dirs.Count == 0 ? "还没有目录，点右上角「添加目录」" : "当前筛选下没有目录"));
            UpdateSelectionText();
            return;
        }

        foreach (var dir in list) _listRows.Children.Add(BuildDirRow(dir));

        UpdateSelectionText();
        SnapListHeight();
    }

    private FrameworkElement BuildDirRow(string dir)
    {
        bool exists = Directory.Exists(dir);
        bool selected = AppConfig.I.Thumbnail.SelectedDirs.Contains(dir, StringComparer.OrdinalIgnoreCase);
        bool loose = AppConfig.I.Thumbnail.ListMode == "loose";

        var g = new Grid { Margin = new Thickness(14, loose ? 8 : 0, 10, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = selected && exists,
            IsEnabled = exists,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        check.Checked += (_, _) => SetSelected(dir, true);
        check.Unchecked += (_, _) => SetSelected(dir, false);
        g.Children.Add(check);

        var text = Ui.V(2);
        text.VerticalAlignment = VerticalAlignment.Center;
        var path = Ui.Text(dir, 12.5, exists ? "Text" : "Text3");
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        if (!exists) path.TextDecorations = TextDecorations.Strikethrough;
        text.Children.Add(path);

        var meta = Ui.H(8);
        if (!exists)
        {
            meta.Children.Add(Ui.Tag("目录不存在或已改名", "Red", "RedDim"));
        }
        else
        {
            var stat = AppConfig.I.Thumbnail.DirStats.TryGetValue(dir, out var s) ? s : "";
            meta.Children.Add(Ui.Text(stat.Length > 0 ? stat : "未预热过", 11, "Text3"));
        }
        text.Children.Add(meta);

        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        var actions = Ui.H(2);
        actions.Children.Add(Ui.Btn("更换", () => ModifyDir(dir), "BtnMini"));
        actions.Children.Add(Ui.Btn("删除", () => DeleteDir(dir), "BtnMini"));
        Grid.SetColumn(actions, 2);
        actions.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(actions);

        var row = new Border
        {
            Height = loose ? RowLoose : RowCompact,
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g,
            ToolTip = "按住这一行任意位置（复选框和按钮除外）可上下拖动调整顺序",
            Cursor = Cursors.SizeAll
        }.HoverRow();

        if (!loose) g.VerticalAlignment = VerticalAlignment.Center;

        // 光标：悬停这一行就该看出「能拖」，而不是按下去才变（v0.4 反馈第 4 条）。
        // Border 上设 Cursor 会被子元素各自的默认光标盖掉一部分（文本块、StackPanel 命中时
        // 并不总继承），所以整棵可见子树都显式设一遍；按钮保持手型，复选框保持箭头。
        MarkDraggable(row, g, text, path);

        // 拖动排序：整行都能拖（v0.3 反馈：只在路径文字上能拖，手感像坏了）。
        // 复选框、按钮、输入框上的按下要放行给控件自己，否则勾不上、点不动。
        Point start = default;
        bool pressed = false;

        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsInteractive(e.OriginalSource as DependencyObject))
            {
                pressed = false;
                return;
            }
            start = e.GetPosition(row);
            pressed = true;
        };
        row.PreviewMouseLeftButtonUp += (_, _) => pressed = false;
        row.PreviewMouseMove += (_, e) =>
        {
            if (!pressed || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(row);
            if (Math.Abs(p.X - start.X) < 6 && Math.Abs(p.Y - start.Y) < 8) return;

            pressed = false;
            // 拖动期间锁住光标：鼠标滑出本行时不会跳回箭头，松手（finally）立刻还原
            Mouse.OverrideCursor = Cursors.SizeAll;
            try
            {
                DragDrop.DoDragDrop(row, new DataObject("thumbdir", dir), DragDropEffects.Move);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
        };

        row.AllowDrop = true;
        row.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent("thumbdir") ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
        row.Drop += (_, e) =>
        {
            if (e.Data.GetData("thumbdir") is not string src || string.Equals(src, dir, StringComparison.OrdinalIgnoreCase))
                return;

            var cfg = AppConfig.I.Thumbnail;
            var order = ReorderDirs(cfg.Dirs, src, dir);
            if (order.Count == 0) return;

            cfg.Dirs = order;
            AppConfig.I.Save();
            Log.Info("thumb.dir-order", src, "拖动排序目录", $"to={order.IndexOf(src)}");
            RenderList();
        };

        return row;
    }

    /// <summary>
    /// 拖动排序的纯逻辑（与 UI 解耦，便于自检）：把 src 移到 target 的位置。
    /// 返回空列表表示无需改动（找不到任一项）。
    /// </summary>    /// <summary>按下点是否落在「会响应点击」的控件上（复选框 / 按钮 / 输入框）。</summary>
    /// <summary>
    /// 把「可拖动」光标刷到整行的每一层可见元素上（v0.4 反馈第 4 条）。
    /// 单独抽成 internal 静态方法，是为了让开发期自检能构造真实控件验证 Cursor，
    /// 而不是只在代码里写一句「已设置」就当验证过。
    /// 复选框 / 按钮不传进来 —— 它们各自保留箭头与手型，否则勾不上、点不动。
    /// </summary>
    internal static void MarkDraggable(params FrameworkElement[] elements)
    {
        foreach (var e in elements) e.Cursor = Cursors.SizeAll;
    }

    private static bool IsInteractive(DependencyObject? d)
    {
        var guard = 0;
        while (d != null && guard++ < 64)
        {
            if (d is ButtonBase or TextBoxBase) return true;
            d = d is Visual visual ? VisualTreeHelper.GetParent(visual) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    internal static List<string> ReorderDirs(IReadOnlyList<string> dirs, string src, string target)
    {
        if (string.Equals(src, target, StringComparison.OrdinalIgnoreCase)) return new List<string>();

        var order = dirs.ToList();
        int from = order.FindIndex(d => string.Equals(d, src, StringComparison.OrdinalIgnoreCase));
        int to = order.FindIndex(d => string.Equals(d, target, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || to < 0) return new List<string>();

        order.RemoveAt(from);
        order.Insert(Math.Clamp(to, 0, order.Count), src);
        return order;
    }

    private FrameworkElement BuildConsole()
    {
        var box = Ui.V(6);
        box.Margin = new Thickness(14, 10, 14, 10);

        _bar = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Foreground = Theme.Get("Accent"),
            Background = Theme.Get("Surface3"),
            BorderThickness = new Thickness(0)
        };
        box.Children.Add(_bar);

        _currentText = Ui.Text("等待开始", 11.5, "Text3");
        _currentText.TextTrimming = TextTrimming.CharacterEllipsis;
        box.Children.Add(_currentText);

        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statText = Ui.Text("0 / 0 · 跳过 0 · 失败 0", 11.5, "Text3");
        line.Children.Add(_statText);

        var btns = Ui.H(6);
        _startBtn = Ui.Btn("开始", StartWarm, "BtnPrimary");
        _pauseBtn = Ui.Btn("暂停", TogglePause);
        _stopBtn = Ui.Btn("停止", StopWarm);
        _stopBtn.IsEnabled = false;
        _pauseBtn.IsEnabled = false;
        _failText = Ui.Text("", 11.5, "Red");
        var failBtn = Ui.Btn("失败列表", ShowFailures, "BtnMini");

        btns.Children.Add(_failText);
        btns.Children.Add(failBtn);
        btns.Children.Add(_startBtn);
        btns.Children.Add(_pauseBtn);
        btns.Children.Add(_stopBtn);
        Grid.SetColumn(btns, 1);
        line.Children.Add(btns);
        box.Children.Add(line);

        var conc = Ui.H(8);
        var (suggest, reason) = ThumbEngine.SuggestConcurrency();
        int value = AppConfig.I.Thumbnail.Concurrency > 0 ? AppConfig.I.Thumbnail.Concurrency : suggest;
        _slider = new Slider
        {
            Minimum = 1,
            Maximum = 16,
            Value = Math.Clamp(value, 1, 16),
            Width = 160,
            IsSnapToTickEnabled = true,
            TickFrequency = 1,
            VerticalAlignment = VerticalAlignment.Center
        };
        _hintText = Ui.Text($"并发 {value} · {reason}", 11.5, "Text3");
        _slider.ValueChanged += (_, _) =>
        {
            var v = (int)_slider.Value;
            AppConfig.I.Thumbnail.Concurrency = v;
            AppConfig.I.Thumbnail.ConcurrencyMode = "manual";
            _hintText!.Text = $"并发 {v} · 手动覆盖（{reason}）";
            AppConfig.I.Save();
        };
        conc.Children.Add(Ui.Text("并发线程", 11.5, "Text3"));
        conc.Children.Add(_slider);
        conc.Children.Add(_hintText);
        box.Children.Add(conc);

        var card = Ui.Card(box, new Thickness(0), "Surface", 8, "Line");
        card.Margin = new Thickness(30, 8, 30, 14);
        return card;
    }

    private void UpdateSelectionText()
    {
        if (_selText == null) return;
        var cfg = AppConfig.I.Thumbnail;
        var available = cfg.Dirs.Count(Directory.Exists);
        var selected = cfg.SelectedDirs.Count(d => Directory.Exists(d));
        _selText.Text = $"已选 {selected} / 可用 {available}";
        if (_startBtn != null && !_running) _startBtn.Content = selected > 0 ? $"开始（{selected}）" : "开始";
        if (_startBtn != null) _startBtn.IsEnabled = !_running && selected > 0;
    }

    private void UpdateCacheText()
    {
        if (_cacheText == null) return;
        var (bytes, files) = ThumbEngine.CacheStat();
        _cacheText.Text = $"系统缩略图缓存 {Sys.FormatBytes(bytes)}";
        // 「空库也有 200MB」不是异常：这个池子是资源管理器自己也在写的，本程序没有独立的缓存目录
        _cacheText.ToolTip =
            $"统计 %LocalAppData%\\Microsoft\\Windows\\Explorer\\thumbcache_*.db（{files} 个文件）。\n" +
            "这是 Windows 维护的共享缓存池，资源管理器浏览、文件对话框、看图软件都会往里写，\n" +
            "所以即使从没预热过也常有上百 MB。它不是本程序的占用，本程序只负责催促系统把图画出来。";
    }

    private void SetSelected(string dir, bool on)
    {
        var cfg = AppConfig.I.Thumbnail;
        cfg.SelectedDirs.RemoveAll(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase));
        if (on) cfg.SelectedDirs.Add(dir);
        AppConfig.I.Save();
        UpdateSelectionText();
    }

    private void SetAllSelected(bool on)
    {
        var cfg = AppConfig.I.Thumbnail;
        cfg.SelectedDirs = on ? cfg.Dirs.Where(Directory.Exists).ToList() : new List<string>();
        AppConfig.I.Save();
        RenderList();
        Log.Info("thumb.select", "dirs", on ? "全选可用目录" : "全不选", $"selected={cfg.SelectedDirs.Count}");
    }

    private void AddDirectories()
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择媒体目录",
                Multiselect = true
            };
            if (dlg.ShowDialog() != true) return;

            int added = 0;
            foreach (var folder in dlg.FolderNames)
            {
                var path = ThumbShell.ToBackslash(folder);
                if (AppConfig.I.Thumbnail.Dirs.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                AppConfig.I.Thumbnail.Dirs.Add(path);
                if (Directory.Exists(path)) AppConfig.I.Thumbnail.SelectedDirs.Add(path);
                added++;
                Log.Info("thumb.dir-add", path, "添加目录", "ok");
            }

            AppConfig.I.Save();
            RenderList();
            Status.Set($"已添加 {added} 个目录");
        }
        catch (Exception ex)
        {
            Log.Error("thumb.dir-add", "dirs", "添加目录", ex);
            Dialog.Info("添加失败", ex.Message);
        }
    }

    private void ModifyDir(string oldPath)
    {
        // 更换目录必须能「选」，不能在输入框里手打路径：改的是目录记录，选目录才是自然操作。
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择新的目录",
            Multiselect = false
        };
        if (Directory.Exists(oldPath)) dlg.InitialDirectory = oldPath;
        if (dlg.ShowDialog() != true) return;

        var path = ThumbShell.ToBackslash(dlg.FolderName);
        if (path.Length == 0) return;
        if (string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase)) return;

        if (AppConfig.I.Thumbnail.Dirs.Any(d => !string.Equals(d, oldPath, StringComparison.OrdinalIgnoreCase)
                                                && string.Equals(d, path, StringComparison.OrdinalIgnoreCase)))
        {
            Dialog.Info("未保存", "新路径与列表里已有记录重复。");
            return;
        }

        var cfg = AppConfig.I.Thumbnail;
        int idx = cfg.Dirs.FindIndex(d => string.Equals(d, oldPath, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        cfg.Dirs[idx] = path;

        bool wasSelected = cfg.SelectedDirs.Contains(oldPath, StringComparer.OrdinalIgnoreCase);
        cfg.SelectedDirs.RemoveAll(d => string.Equals(d, oldPath, StringComparison.OrdinalIgnoreCase));
        if (wasSelected && Directory.Exists(path)) cfg.SelectedDirs.Add(path);

        AppConfig.I.Save();
        Log.Info("thumb.dir-modify", oldPath, "更换目录记录", path);
        RenderList();
    }

    private void DeleteDir(string path)
    {
        if (!Dialog.Confirm("删除目录记录", $"只从列表移除「{path}」，不删磁盘文件，也不清理已生成的缩略图。", "移除", true)) return;

        var cfg = AppConfig.I.Thumbnail;
        cfg.Dirs.RemoveAll(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase));
        cfg.SelectedDirs.RemoveAll(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase));

        // 同时移除增量记录中该目录的条目
        var prefix = path.TrimEnd('\\') + "\\";
        var keys = _store.Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var k in keys) _store.Files.Remove(k);
        if (keys.Count > 0) _store.Save();

        AppConfig.I.Save();
        Log.Info("thumb.dir-delete", path, "移除目录记录", $"records-removed={keys.Count}");
        RenderList();
        Nav.Window?.RefreshChrome();
    }

    private void RemoveInvalid()
    {
        var invalid = AppConfig.I.Thumbnail.Dirs.Where(d => !Directory.Exists(d)).ToList();
        if (invalid.Count == 0)
        {
            Dialog.Info("没有失效目录", "当前列表里的目录都存在。");
            return;
        }

        if (!Dialog.Confirm("移除失效目录", $"共 {invalid.Count} 个目录不存在。只删记录，不删文件，也不清理缩略图。", "移除", true)) return;

        var cfg = AppConfig.I.Thumbnail;
        foreach (var d in invalid)
        {
            cfg.Dirs.RemoveAll(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase));
            cfg.SelectedDirs.RemoveAll(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase));
        }
        AppConfig.I.Save();
        Log.Info("thumb.remove-invalid", "dirs", "批量移除失效目录", $"count={invalid.Count}");
        RenderList();
        Nav.Window?.RefreshChrome();
    }

    private async void StartWarm()
    {
        if (_running) return;

        var dirs = AppConfig.I.Thumbnail.SelectedDirs.Where(Directory.Exists).ToList();
        if (dirs.Count == 0)
        {
            Dialog.Info("没有可预热的目录", "先添加目录并勾选。");
            return;
        }

        _running = true;
        _paused = false;
        _cts = new CancellationTokenSource();
        _engine = new ThumbEngine();

        if (_startBtn != null) _startBtn.IsEnabled = false;
        if (_pauseBtn != null) { _pauseBtn.IsEnabled = true; _pauseBtn.Content = "暂停"; }
        if (_stopBtn != null) _stopBtn.IsEnabled = true;
        if (_failText != null) _failText.Text = "";
        if (_currentText != null) _currentText.Text = "正在统计文件…";

        int concurrency = (int)(_slider?.Value ?? 4);
        var progress = new Progress<ThumbProgress>(UpdateConsole);

        try
        {
            Log.Info("thumb.start", string.Join(";", dirs), "开始预热", $"concurrency={concurrency} size=256");
            await _engine.RunAsync(dirs, concurrency, 256, _store, progress, _cts.Token);
            _store.Save();

            foreach (var kv in _engine.RootCounts)
                AppConfig.I.Thumbnail.DirStats[kv.Key] = $"{kv.Value} 项";
            AppConfig.I.Save();
        }
        catch (OperationCanceledException)
        {
            Log.Warn("thumb.start", "engine", "预热被中止", "cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("thumb.start", "engine", "预热失败", ex);
            Dialog.Info("预热失败", ex.Message);
        }
        finally
        {
            _running = false;
            _paused = false;
            _cts?.Dispose();
            _cts = null;
            if (_startBtn != null) _startBtn.IsEnabled = true;
            if (_pauseBtn != null) { _pauseBtn.IsEnabled = false; _pauseBtn.Content = "暂停"; }
            if (_stopBtn != null) _stopBtn.IsEnabled = false;
            UpdateSelectionText();
            RenderList();
            UpdateCacheText();
        }
    }

    private void UpdateConsole(ThumbProgress p)
    {
        if (_bar != null) _bar.Value = p.Percent;
        if (_currentText != null)
        {
            _currentText.Text = p.Current.Length > 0 ? p.Current : $"完成（{p.Percent}%）";
            _currentText.ToolTip = p.Current;
        }
        if (_statText != null)
        {
            _statText.Text = $"{p.Done + p.Failed} / {p.Total} · 跳过 {p.Skipped} · 失败 {p.Failed} · " +
                             $"{p.Speed:0.0} 个/秒 · 剩余 {p.Eta}";
        }
        if (_failText != null && _engine != null)
            _failText.Text = _engine.Failures.Count > 0 ? $"失败 {_engine.Failures.Count}" : "";
        Status.Set($"预热 {p.Percent}% · 失败 {p.Failed}");
    }

    private void TogglePause()
    {
        if (_engine == null || !_running) return;

        _paused = !_paused;
        if (_paused)
        {
            _engine.Pause();
            if (_pauseBtn != null) _pauseBtn.Content = "继续";
            Log.Info("thumb.pause", "engine", "暂停预热", "paused");
            Status.Set("已暂停");
        }
        else
        {
            _engine.Resume();
            if (_pauseBtn != null) _pauseBtn.Content = "暂停";
            Log.Info("thumb.pause", "engine", "继续预热", "resumed");
            Status.Set("已继续");
        }
    }

    private void StopWarm()
    {
        if (!_running) return;
        _engine?.Abort();
        _cts?.Cancel();
        Log.Info("thumb.stop", "engine", "中止预热", "abort");
        Status.Set("正在停止…");
    }

    private void ShowFailures()
    {
        var failures = _engine?.Failures.ToList() ?? new List<ThumbFailure>();
        if (failures.Count == 0)
        {
            Dialog.Info("没有失败项", "本次运行没有文件失败。");
            return;
        }

        var text = string.Join(Environment.NewLine, failures.Take(300).Select(f => $"{f.Path}{Environment.NewLine}    {f.Reason}"));
        var export = Dialog.TextPanel("失败列表", $"共 {failures.Count} 项。失败原因多为缺解码扩展或文件损坏。", text, "关闭", "全部重试");

        try
        {
            var file = Path.Combine(Paths.Data, $"thumb-failures-{Paths.Stamp()}.txt");
            File.WriteAllText(file, text);
            Log.Info("thumb.failures", Paths.Relative(file), "导出失败列表", $"count={failures.Count}");
            if (export) StartWarm();
        }
        catch (Exception ex)
        {
            Log.Error("thumb.failures", "failures", "导出失败列表", ex);
        }
    }

    protected override FrameworkElement CreateSettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("缩略图预热 设置", "列表外观与并发策略。"));

        var box = Ui.V(0);

        var modeRow = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var modeText = Ui.V(2);
        modeText.Children.Add(Ui.Text("列表模式", 13, "Text"));
        modeText.Children.Add(Ui.Text("紧凑单行一屏至少 10 行；宽松两行路径完整换行。", 11.5, "Text3", null, true));
        modeRow.Children.Add(modeText);

        var modes = Ui.H(6);
        void RefreshMode()
        {
            modes.Children.Clear();
            var compact = AppConfig.I.Thumbnail.ListMode != "loose";
            modes.Children.Add(Ui.Btn("紧凑", () => { AppConfig.I.Thumbnail.ListMode = "compact"; AppConfig.I.Save(); RenderList(); RefreshMode(); }, compact ? "BtnPrimary" : "Btn"));
            modes.Children.Add(Ui.Btn("宽松", () => { AppConfig.I.Thumbnail.ListMode = "loose"; AppConfig.I.Save(); RenderList(); RefreshMode(); }, compact ? "Btn" : "BtnPrimary"));
        }
        RefreshMode();
        Grid.SetColumn(modes, 1);
        modeRow.Children.Add(modes);

        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = modeRow
        });

        var dataRow = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        dataRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dataRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dataText = Ui.V(2);
        dataText.Children.Add(Ui.Text("增量记录", 13, "Text"));
        dataText.Children.Add(Ui.Text($"已记录 {_store.Files.Count} 个文件，约 {Sys.FormatBytes(_store.EstimatedBytes)}。重置后下次会全量重跑。", 11.5, "Text3", null, true));
        dataRow.Children.Add(dataText);

        var reset = Ui.Btn("重置记录", () =>
        {
            if (!Dialog.Confirm("重置增量记录", "清空已记录的文件指纹，下次预热会重新处理全部文件。不动任何源文件与系统缓存。", "重置", true)) return;
            _store.Files.Clear();
            _store.Save();
            Dialog.Info("已重置", "增量记录已清空。");
        });
        Grid.SetColumn(reset, 1);
        reset.VerticalAlignment = VerticalAlignment.Center;
        dataRow.Children.Add(reset);

        box.Children.Add(new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Theme.Get("RowLine"),
            Child = dataRow
        });

        page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));

        page.Children.Add(Ui.Text("排除规则（只读）：$RECYCLE.BIN、System Volume Information、.git、node_modules、.vs、bin、obj 与隐藏目录。",
            11.5, "Text3", null, true).WithMargin(2, 14, 0, 0));
        page.Children.Add(Ui.Text("HEIF / HEVC / RAW 扩展检测与扩容 .reg 导出未在 v0.1 实现，失败原因里会直接写明缺哪种扩展。",
            11.5, "Text3", null, true).WithMargin(2, 6, 0, 0));

        return Ui.Scroll(page);
    }
}
