using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>
/// C 盘软件：两个子标签，一个看「装在哪、占多大」，一个看「数据写了多少」。
///
/// 四条设计取舍：
///   1. **只列 C 盘**。装在 D/E 盘的程序不进安装目录列表，但在末尾交代一句，
///      否则用户会以为漏扫了。
///   2. **系统软件折叠**。运行库、驱动、SDK、系统组件数量是用户应用的好几倍，
///      展开会淹没真正的清单；默认收起，计数写在标题里。
///   3. **大小后台算、算完就地更新**。目录求和是纯 I/O，几百个目录要几十秒，
///      不能卡住界面；测完一个就改一个数字，不重建整页（重建会丢滚动位置）。
///   4. **AppData 单独一个标签**。安装目录只说明「程序多大」，真正吃掉 C 盘的是
///      缓存和用户数据；两者混在一张表里会互相干扰，分开放各自排序。
/// </summary>
public sealed class SoftwareModule : ModuleBase
{
    private AppInventory.ScanResult _data = new();
    private List<AppInventory.InstalledApp> _apps = new();
    private List<DataFolder> _folders = new();
    private Dictionary<string, string> _owners = new();
    private string _tab = "app";            // app / data
    private string _search = "";
    private string _sort = "size";          // size / name
    private bool _desc = true;              // 大小默认从大到小；名称默认 A→Z
    private bool _sysExpanded;
    private bool _sizing;
    private bool _smallShown;               // AppData：是否显示 <1 MB 的碎片目录
    private bool _commonExpanded;           // AppData：共享数据组

    private ScrollViewer? _root;
    private StackPanel? _page;
    private StackPanel? _listHost;
    private StackPanel? _sysHost;
    private TextBlock? _summary;
    private Button? _sizeBtn;
    private Button? _sortSizeBtn;
    private Button? _sortNameBtn;
    private TextBox? _searchBox;

    private readonly Dictionary<string, TextBlock> _sizeTexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _dataSizeTexts = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _resort;

    public override string Id => "software";
    public override string Title => "C盘软件";
    public override string Desc => "C 盘上的程序、安装目录，以及 AppData 里各自占了多少";
    public override string Glyph => "\uE71D";

    public override string Stat
    {
        get
        {
            if (_tab == "data")
            {
                if (_folders.Count == 0) return "未清点";
                var sized = _folders.Count(f => f.Size > 0);
                return $"{_folders.Count} 个数据目录 · 已测 {sized}";
            }

            if (_apps.Count == 0) return "未清点";
            var user = _apps.Count(a => !a.IsSystem);
            var sizedApps = _apps.Count(a => a.Size > 0);
            return $"{user} 个应用 · 已测大小 {sizedApps}";
        }
    }

    public override string StatusText
    {
        get
        {
            if (_tab == "data")
            {
                if (_folders.Count == 0) return "未清点";
                var total = _folders.Where(f => f.Size > 0).Sum(f => f.Size);
                var roots = _folders.Count(f => f.Size > 0);
                return _sizing
                    ? "正在统计数据目录大小…"
                    : $"{roots} 个目录合计 {Sys.FormatBytes(total)}";
            }

            if (_apps.Count == 0) return "未清点";
            var (bytes, roots2) = AppInventory.SumDistinct(_apps);
            return _sizing
                ? "正在统计目录大小…"
                : $"{_apps.Count} 个程序 · {roots2} 个目录合计 {Sys.FormatBytes(bytes)}";
        }
    }

    protected override FrameworkElement CreateView()
    {
        _page = Ui.Page();
        _root = Ui.Scroll(_page);
        Render();
        return _root;
    }

    public override void OnEnter()
    {
        if (_tab == "data")
        {
            ScanFolders();
            Render();
            StartDataSizing();
        }
        else
        {
            Scan();
            Render();
            StartSizing();
        }
    }

    public override void OnLeave()
    {
        // 离开页面就停：目录遍历会持续读盘，用户已经不看这页了没必要占着
        _cts?.Cancel();
        _resort?.Stop();
    }

    public override void OnExit()
    {
        _cts?.Cancel();
        _resort?.Stop();
    }

    /// <summary>每次进来回到初始展示：清搜索、回到「安装目录」标签、按大小降序、系统软件收起。</summary>
    public override void ResetOnEnter()
    {
        _tab = "app";
        _search = "";
        _sort = "size";
        _desc = true;
        _sysExpanded = false;
        _smallShown = false;
        _commonExpanded = false;
        _root?.ScrollToTop();
    }

    public override void Refresh() => Render();

#if DEBUG
    /// <summary>开发期截图用：命令行直接落到某个子标签，免得每次都手点。</summary>
    public void DevShowTab(string id) => SwitchTab(id);
#endif

    // ---------- 扫描 ----------

    private void Scan()
    {
        try
        {
            _data = AppInventory.Scan();
            var drive = AppInventory.SystemDriveLetter;
            _apps = _data.Apps.Where(a => a.OnC).ToList();

            var cache = AppInventory.LoadCache();
            var fresh = DateTime.Now.AddDays(-7);
            foreach (var app in _apps)
            {
                if (app.Path.Length == 0) { app.SizeState = "路径未知"; continue; }
                if (cache.TryGetValue(app.Path, out var row) && row.at >= fresh)
                {
                    app.Size = row.bytes;
                    app.Files = row.files;
                    app.SizeState = "已统计";
                }
            }

            Log.Info("apps.ui", "scan", "清点 C 盘应用", $"c={_apps.Count} cache={cache.Count}");
        }
        catch (Exception ex)
        {
            Log.Error("apps.ui", "scan", "清点已安装软件", ex);
            Dialog.Info("清点失败", ex.Message);
        }
    }

    /// <summary>
    /// 扫 AppData 三个根。列表只做枚举（快），大小交给后台统计 —— 与安装目录那套同一套节奏。
    /// 归属索引来自已装软件清单；清单为空时先扫一次，否则整页全是「未识别」。
    /// </summary>
    private void ScanFolders()
    {
        try
        {
            if (_apps.Count == 0) Scan();

            _folders = DataFolders.Scan();
            _owners = DataFolders.BuildOwnerIndex(_apps);

            var cache = AppInventory.LoadCache();
            var fresh = DateTime.Now.AddDays(-7);
            foreach (var f in _folders)
            {
                f.State = "待统计";
                if (cache.TryGetValue(f.Path, out var row) && row.at >= fresh)
                {
                    f.Size = row.bytes;
                    f.Files = row.files;
                    f.State = "已统计";
                }
                f.Owner = DataFolders.GuessOwner(f, _owners);
            }

            Log.Info("data.ui", "scan", "扫描 AppData 数据目录",
                $"n={_folders.Count} local={_folders.Count(f => f.Root == DataFolders.RootLocal)} " +
                $"roam={_folders.Count(f => f.Root == DataFolders.RootRoaming)} " +
                $"common={_folders.Count(f => f.Root == DataFolders.RootCommon)} owners={_owners.Count}");
        }
        catch (Exception ex)
        {
            Log.Error("data.ui", "scan", "扫描 AppData 目录", ex);
            Dialog.Info("扫描失败", ex.Message);
        }
    }

    /// <summary>后台统计数据目录大小；与安装目录那套同构，只是回填到另一组单元格。</summary>
    private void StartDataSizing()
    {
        if (_sizing) return;
        var todo = _folders.Where(f => f.State is "待统计" or "统计中").ToList();
        if (todo.Count == 0) return;

        _sizing = true;
        _sizeBtn?.SetCurrentValue(ContentControl.ContentProperty, "统计中…");
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        var cache = AppInventory.LoadCache();
        var dispatcher = Application.Current?.Dispatcher;

        _ = Task.Run(() =>
        {
            var done = 0;
            var gate = new object();
            try
            {
                // AppData 比安装目录多一个数量级（本机 800+ 个），串行要几分钟。
                // 2 路并行对 SSD 有实际收益，机械盘也不至于抖成一片；缓存写入仍然串行。
                var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token };
                Parallel.ForEach(todo.OrderBy(x => x.Path.Length), options, f =>
                {
                    var (bytes, files) = AppInventory.Measure(f.Path, token);
                    var state = bytes < 0 ? "无法访问" : "已统计";

                    lock (gate)
                    {
                        cache[f.Path] = (Math.Max(bytes, 0), Math.Max(files, 0), DateTime.Now);
                        done++;
                        if (done % 40 == 0) AppInventory.SaveCache(cache);
                    }

                    dispatcher?.BeginInvoke(() =>
                    {
                        f.Size = bytes;
                        f.Files = files;
                        f.State = state;
                        UpdateDataSizeCell(f);
                        UpdateSummary();
                    });
                });
            }
            catch (OperationCanceledException) { /* 正常中断 */ }
            catch (Exception ex)
            {
                Log.Error("data.ui", "measure", "统计数据目录", ex);
            }
            finally
            {
                AppInventory.SaveCache(cache);
                dispatcher?.BeginInvoke(() =>
                {
                    // 已被切到另一个标签 / 重新扫描：别把新任务的状态覆盖掉
                    if (token.IsCancellationRequested) return;
                    _sizing = false;
                    _resort?.Stop();
                    _sizeBtn?.SetCurrentValue(ContentControl.ContentProperty, "重新统计大小");
                    UpdateSummary();
                    UpdateRows();
                });
            }
        }, token);
    }

    /// <summary>后台统计未命中缓存的目录；每算完一个就地改数字。</summary>
    private void StartSizing()
    {
        if (_sizing) return;
        var todo = _apps.Where(a => a.Path.Length > 0 && a.SizeState is "待统计" or "统计中").ToList();
        if (todo.Count == 0) return;

        _sizing = true;
        _sizeBtn?.SetCurrentValue(ContentControl.ContentProperty, "统计中…");
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        var cache = AppInventory.LoadCache();
        var dispatcher = Application.Current?.Dispatcher;

        _ = Task.Run(() =>
        {
            var done = 0;
            try
            {
                // 外层目录先算：C:\Program Files\Foo 与 ...\Foo\Bar 同时存在时，先测外层更符合直觉
                foreach (var app in todo.OrderBy(a => a.Path.Length))
                {
                    if (token.IsCancellationRequested) break;
                    var (bytes, files) = AppInventory.Measure(app.Path, token);
                    done++;

                    var state = bytes < 0 ? "无法访问" : "已统计";
                    cache[app.Path] = (Math.Max(bytes, 0), Math.Max(files, 0), DateTime.Now);

                    dispatcher?.BeginInvoke(() =>
                    {
                        app.Size = bytes;
                        app.Files = files;
                        app.SizeState = state;
                        UpdateSizeCell(app);
                        UpdateSummary();
                    });

                    if (done % 25 == 0) AppInventory.SaveCache(cache);
                }
            }
            catch (OperationCanceledException) { /* 正常中断 */ }
            catch (Exception ex)
            {
                Log.Error("apps.ui", "measure", "统计目录大小", ex);
            }
            finally
            {
                AppInventory.SaveCache(cache);
                dispatcher?.BeginInvoke(() =>
                {
                    // 已被切到另一个标签 / 重新扫描：别把新任务的状态覆盖掉
                    if (token.IsCancellationRequested) return;
                    _sizing = false;
                    _resort?.Stop();
                    _sizeBtn?.SetCurrentValue(ContentControl.ContentProperty, "重新统计大小");
                    UpdateSummary();
                    UpdateRows();       // 补上排序与「路径未知」的收尾
                });
            }
        }, token);
    }

    // ---------- 页面 ----------

    private void Render()
    {
        if (_page == null) return;
        _resort?.Stop();
        _page.Children.Clear();
        _sizeTexts.Clear();
        _dataSizeTexts.Clear();
        _listHost = null;
        _sysHost = null;
        _sortSizeBtn = null;
        _sortNameBtn = null;

        var headRight = Ui.H(8);
        headRight.Children.Add(Ui.Btn("重新扫描", Rescan, "Btn"));
        _sizeBtn = Ui.Btn(_sizing ? "统计中…" : "重新统计大小", Resize, "Btn");
        headRight.Children.Add(_sizeBtn);

        _page.Children.Add(Ui.PageHead("C盘软件",
            "两个口径分开看：安装目录是「程序本身占多大」，AppData 是「缓存和数据占多大」。"
            + "全部只读，不执行、不修改任何东西。",
            headRight));

        _summary = Ui.Text("", 12, "Text2");
        _summary.Margin = new Thickness(0, 0, 0, 10);
        _page.Children.Add(_summary);

        _page.Children.Add(BuildTabs());
        _page.Children.Add(BuildTools());

        _listHost = Ui.V(0);
        _page.Children.Add(_listHost);

        UpdateSummary();
        UpdateRows();
    }

    private void Rescan()
    {
        _cts?.Cancel();
        _sizing = false;
        if (_tab == "data")
        {
            ScanFolders();
            Render();
            StartDataSizing();
        }
        else
        {
            Scan();
            Render();
            StartSizing();
        }
        Status.Set("已重新清点");
    }

    private void Resize()
    {
        if (_sizing) return;

        if (_tab == "data")
        {
            foreach (var f in _folders) { f.Size = -1; f.Files = -1; f.State = "待统计"; }
            Render();
            StartDataSizing();
        }
        else
        {
            foreach (var app in _apps.Where(a => a.HasPath)) { app.Size = -1; app.Files = -1; app.SizeState = "待统计"; }
            Render();           // StartSizing 里会把按钮改成「统计中…」
            StartSizing();
        }
    }

    private FrameworkElement BuildTabs()
    {
        var tabs = Ui.H(6);
        tabs.Margin = new Thickness(0, 0, 0, 8);

        void Add(string id, string label)
            => tabs.Children.Add(Ui.Btn(label, () => SwitchTab(id), _tab == id ? "BtnPrimary" : "Btn"));

        Add("app", _apps.Count == 0 ? "安装目录" : $"安装目录 {_apps.Count} 个");

        // 不把「合计 X」写进标签：那个数字要等统计完才准，写死在这里会一直显示第一次进页面时的旧值
        Add("data", _folders.Count == 0 ? "AppData" : $"AppData {_folders.Count} 个");

        return tabs;
    }

    private void SwitchTab(string id)
    {
        if (_tab == id) return;

        // 换标签必须先停掉上一个标签的统计：_sizing 是共用的，不停的话新标签会被
        // 「if (_sizing) return」挡掉，而旧任务的收尾回调又会把新标签的用户态刷掉。
        _cts?.Cancel();
        _sizing = false;

        _tab = id;
        _search = "";       // 两个口径的可搜索字段不同，不带着旧关键词切过去
        _sort = "size";
        _desc = true;

        if (id == "data")
        {
            if (_folders.Count == 0) ScanFolders();
            Render();
            StartDataSizing();
        }
        else
        {
            if (_apps.Count == 0) Scan();
            Render();
            StartSizing();
        }

        _root?.ScrollToTop();
        Status.Set(id == "data" ? "已切到 AppData 占用" : "已切到安装目录");
    }

    private FrameworkElement BuildTools()
    {
        var bar = Ui.H(10);
        bar.Margin = new Thickness(0, 2, 0, 10);

        var (box, tb) = Ui.SearchBox(
            _tab == "data" ? "搜索目录 / 归属应用 / 路径" : "搜索名称 / 发布者 / 路径",
            240, t =>
            {
                _search = t;
                Resort(toTop: true);    // 换关键词回到顶部，否则停在中间看不到命中的前几条
            }, _search);
        _searchBox = tb;
        bar.Children.Add(box);

        var sorts = Ui.H(4);
        _sortSizeBtn = MakeSortBtn("size", "按大小", "从大到小", "从小到大");
        _sortNameBtn = MakeSortBtn("name", "按名称", "A → Z", "Z → A");
        sorts.Children.Add(_sortSizeBtn);
        sorts.Children.Add(_sortNameBtn);
        bar.Children.Add(sorts);
        SyncSortButtons();

        var spinner = new Border();
        bar.Children.Add(spinner);

        return bar;
    }

    private Button MakeSortBtn(string id, string label, string down, string up)
    {
        var b = Ui.Btn(label, () => ToggleSort(id), "Btn");
        b.Tag = (label, down, up);
        return b;
    }

    /// <summary>按钮既是「选维度」也是「换方向」：点亮的那个再点一次就反向，箭头告诉当前朝向。</summary>
    private void ToggleSort(string id)
    {
        if (_sort == id) _desc = !_desc;
        else { _sort = id; _desc = id == "size"; }
        SyncSortButtons();
        Resort(toTop: true);
        Status.Set($"已按{(_sort == "size" ? "大小" : "名称")}{(_desc ? "降序" : "升序")}排序");
    }

    private void SyncSortButtons()
    {
        Sync(_sortSizeBtn, "size");
        Sync(_sortNameBtn, "name");

        void Sync(Button? b, string id)
        {
            if (b == null || b.Tag is not ValueTuple<string, string, string> tag) return;
            var (label, down, up) = tag;
            var active = _sort == id;
            b.Content = active ? $"{label}  {(_desc ? "↓" : "↑")}" : label;
            b.SetResourceReference(FrameworkElement.StyleProperty, active ? "BtnPrimary" : "Btn");
            b.ToolTip = active
                ? $"当前按{label.TrimStart('按')}{(_desc ? down : up)} · 再点一次反向"
                : $"{label}（默认{(id == "size" ? down : up)}）";
        }
    }

    /// <summary>只重排列表，不重建整页：工具栏与搜索框保持原样，滚动位置也能留在原处。</summary>
    private void Resort(bool toTop = false)
    {
        var offset = _root?.VerticalOffset ?? 0;
        UpdateRows();
        if (_root == null) return;
        if (toTop) { _root.ScrollToTop(); return; }
        // 等布局算完再回滚，否则 ScrollableHeight 还是旧值，夹取会把位置吃掉
        _root.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_root.ScrollableHeight > 0)
                _root.ScrollToVerticalOffset(Math.Min(offset, _root.ScrollableHeight));
        });
    }

    /// <summary>
    /// 统计大小期间，按大小排序的列表会随数字变化而变化。每个目录测完就整表重排会闪成跑马灯，
    /// 这里 1.5 秒节流一次：既跟着数字走，又不至于一直在重建行。名称序不受大小影响，不用重排。
    /// </summary>
    private void ScheduleResort()
    {
        if (!_sizing || _sort != "size") return;
        if (_resort == null)
        {
            _resort = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _resort.Tick += (_, _) =>
            {
                _resort?.Stop();
                if (_sizing && _sort == "size") Resort();
            };
        }
        _resort.Stop();
        _resort.Start();
    }

    private static bool Matches(AppInventory.InstalledApp app, string search)
    {
        if (search.Length == 0) return true;
        return app.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
            || app.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase)
            || app.Path.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>重建列表。搜索/排序/折叠变化走这里；统计进度不走（那边只改单元格）。</summary>
    private void UpdateRows()
    {
        if (_listHost == null) return;

        _sizeTexts.Clear();
        _dataSizeTexts.Clear();
        _listHost.Children.Clear();

        if (_tab == "data")
        {
            UpdateDataRows();
            return;
        }

        var user = _apps.Where(a => !a.IsSystem && Matches(a, _search)).ToList();
        var system = _apps.Where(a => a.IsSystem && Matches(a, _search)).ToList();

        _listHost.Children.Add(Ui.GroupHeader("应用与商店程序", $"{user.Count} 个"));
        _listHost.Children.Add(BuildListCard(user, "当前条件下没有匹配的程序"));

        var sysContent = Ui.V(0);
        _sysHost = sysContent;
        if (_sysExpanded) FillSystemRows(system);

        var fold = Ui.Fold("系统软件与组件", $"{system.Count} 个 · 运行库 / 驱动 / 外壳扩展，默认收起",
            sysContent, _sysExpanded, expanded =>
            {
                _sysExpanded = expanded;
                if (expanded) FillSystemRows(system);
            });
        fold.Margin = new Thickness(0, 12, 0, 10);
        _listHost.Children.Add(fold);

        var others = _apps.Count(a => a.Path.Length == 0 && !a.IsSystem && Matches(a, _search));
        var footNotes = new List<string>
        {
            others == 0
                ? "只统计 C 盘。装在其它盘的程序不在本页（扫描是只读的，不会去碰那些目录）。"
                : $"另有 {others} 个程序解析不出安装目录（登记项里没有 InstallLocation / DisplayIcon），无法判断在哪个盘，未列出。"
        };
        if (_sort == "size")
            footNotes.Add("按大小排序时，未测出大小的项固定排在末尾 —— 它们不是 0 字节，只是还没测。");
        var noPath = Ui.Text(string.Join("\n", footNotes), 11.5, "Text3", null, true);
        noPath.Margin = new Thickness(2, 6, 0, 0);
        _listHost.Children.Add(noPath);

        if (_data.Notes.Count > 0)
        {
            var note = Ui.Text(string.Join("　", _data.Notes), 11.5, "Amber", null, true);
            note.Margin = new Thickness(2, 4, 0, 0);
            _listHost.Children.Add(note);
        }
    }

    // ---------- AppData 标签 ----------

    /// <summary>小于这个尺寸的目录不进主列表：几十个几十 KB 的碎片会淹掉真正占地方的那几个。</summary>
    private const long SmallLimit = 1024L * 1024;

    private void UpdateDataRows()
    {
        if (_listHost == null) return;
        if (_folders.Count == 0)
        {
            _listHost.Children.Add(Ui.Card(Ui.Empty("还没扫描 AppData。点右上角「重新扫描」开始。"), new Thickness(0, 8, 0, 8)));
            return;
        }

        var pool = _folders.Where(f => MatchesFolder(f, _search)).ToList();
        if (pool.Count == 0)
        {
            _listHost.Children.Add(Ui.Card(Ui.Empty("当前条件下没有匹配的数据目录"), new Thickness(0, 8, 0, 8)));
            return;
        }

        foreach (var root in DataFolders.RootOrder)
        {
            var all = pool.Where(f => f.Root == root).ToList();
            if (all.Count == 0) continue;

            var total = all.Where(f => f.Size > 0).Sum(f => f.Size);
            var small = all.Where(f => f.Size >= 0 && f.Size < SmallLimit).ToList();
            var shown = all.Where(f => f.Size < 0 || f.Size >= SmallLimit || _smallShown).ToList();

            var box = Ui.V(0);
            foreach (var f in SortFolders(shown, _sort, _desc)) box.Children.Add(BuildDataRow(f));

            if (small.Count > 0)
            {
                var smallBytes = small.Sum(f => f.Size);
                var text = _smallShown
                    ? $"收起 {small.Count} 项小于 1 MB 的目录"
                    : $"另有 {small.Count} 项小于 1 MB（合计 {Sys.FormatBytes(smallBytes)}）· 点开显示";
                var more = Ui.Text(text, 11.5, "Accent", null, false);
                more.Cursor = System.Windows.Input.Cursors.Hand;
                more.Margin = new Thickness(16, 8, 14, 8);
                more.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _smallShown = !_smallShown;
                    UpdateRows();
                };
                box.Children.Add(more);
            }

            var measuredHere = all.Count(f => f.State == "已统计");
            var meta = measuredHere == 0
                ? $"{all.Count} 个 · 统计中"
                : $"{all.Count} 个 · 已测 {measuredHere} 个 {Sys.FormatBytes(total)}";
            if (root == DataFolders.RootCommon)
            {
                var fold = Ui.Fold(DataFolders.RootTitle(root), meta + " · 默认收起", box, _commonExpanded, e =>
                {
                    _commonExpanded = e;
                    if (e) UpdateRows();
                });
                fold.Margin = new Thickness(0, 12, 0, 6);
                _listHost.Children.Add(fold);
            }
            else
            {
                _listHost.Children.Add(Ui.GroupHeader(DataFolders.RootTitle(root), meta));
                _listHost.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));
            }
        }

        var foot = new List<string>
        {
            "AppData 没有登记表：目录名和软件名经常对不上，「归属」是按包名 / 安装目录名 / 软件名尽力匹配出来的，对不上就留空。",
            "大小只算目录里的文件，不含注册表与系统还原点。清缓存前请确认程序已退出 —— 本页只读，不做任何删除。"
        };
        if (_sort == "size")
            foot.Add("未测出大小的项固定排在末尾（它们不是 0 字节，只是还没测）。");
        var note = Ui.Text(string.Join("\n", foot), 11.5, "Text3", null, true);
        note.Margin = new Thickness(2, 8, 0, 0);
        _listHost.Children.Add(note);
    }

    private static bool MatchesFolder(DataFolder f, string search)
    {
        if (search.Length == 0) return true;
        return f.Label.Contains(search, StringComparison.OrdinalIgnoreCase)
            || f.RawName.Contains(search, StringComparison.OrdinalIgnoreCase)
            || f.Owner.Contains(search, StringComparison.OrdinalIgnoreCase)
            || f.Path.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>与安装目录同一套排序语义：名称按当前区域，大小把未测出的固定压末尾。</summary>
    public static List<DataFolder> SortFolders(IEnumerable<DataFolder> list, string sort, bool desc)
    {
        var all = list as IList<DataFolder> ?? list.ToList();

        if (sort == "name")
        {
            var byName = all.OrderBy(f => f.Label, StringComparer.CurrentCultureIgnoreCase);
            return (desc ? byName.Reverse() : byName).ToList();
        }

        static bool Known(DataFolder f) => f.Size > 0 || f.State == "已统计";
        var known = all.Where(Known);
        var unknown = all.Where(f => !Known(f))
                         .OrderBy(f => f.Label, StringComparer.CurrentCultureIgnoreCase);

        var bySize = desc ? known.OrderByDescending(f => f.Size) : known.OrderBy(f => f.Size);
        return bySize.ThenBy(f => f.Label, StringComparer.CurrentCultureIgnoreCase)
                     .Concat(unknown)
                     .ToList();
    }

    private FrameworkElement BuildDataRow(DataFolder f)
    {
        var g = new Grid { Margin = new Thickness(16, 9, 14, 9) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);

        var line = Ui.H(8);
        line.Children.Add(Ui.Text(f.Owner.Length > 0 ? f.Owner : f.Label, 13, "Text"));
        if (f.IsPackage) line.Children.Add(Ui.Tag("商店数据", "Accent", "AccentDim"));
        if (IsTemp(f)) line.Children.Add(Ui.Tag("临时文件", "Amber", "Surface2"));
        if (f.Owner.Length == 0) line.Children.Add(Ui.Tag("未识别", "Text3", "Surface2"));
        if (f.State == "无法访问") line.Children.Add(Ui.Tag("无权读取", "Amber", "Surface2"));
        text.Children.Add(line);

        var meta = Ui.V(1);
        var who = new List<string>();
        if (f.Owner.Length > 0 && !string.Equals(f.Owner, f.Label, StringComparison.OrdinalIgnoreCase))
            who.Add(f.RawName);
        else if (f.RawName.Length > 0 && !string.Equals(f.RawName, f.Label, StringComparison.Ordinal))
            who.Add(f.RawName);
        if (who.Count > 0) meta.Children.Add(Ui.Text(string.Join(" · ", who), 11.5, "Text3", null, true));

        var pathLine = Ui.Text(f.Path, 11, "Text3", null, true);
        pathLine.Cursor = System.Windows.Input.Cursors.Hand;
        pathLine.ToolTip = "点击在资源管理器里打开";
        pathLine.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenFolder(f); };
        meta.Children.Add(pathLine);
        text.Children.Add(meta);

        Grid.SetColumn(text, 0);
        g.Children.Add(text);

        var size = Ui.Text(FormatSizeData(f), 12.5, SizeColorData(f));
        size.HorizontalAlignment = HorizontalAlignment.Right;
        size.VerticalAlignment = VerticalAlignment.Center;
        size.ToolTip = f.Files > 0 ? $"{f.Files:N0} 个文件" : null;
        Grid.SetColumn(size, 1);
        g.Children.Add(size);
        _dataSizeTexts[f.Key] = size;

        var btns = Ui.H(4);
        btns.VerticalAlignment = VerticalAlignment.Center;
        btns.Children.Add(Ui.Btn("定位", () => OpenFolder(f), "BtnMini"));
        btns.Children.Add(Ui.Btn("复制路径", () =>
        {
            try
            {
                Clipboard.SetText(f.Path);
                Status.Set("路径已复制：" + f.Path);
            }
            catch (Exception ex) { Log.Error("data.ui", f.Path, "复制路径", ex); }
        }, "BtnMini"));

        Grid.SetColumn(btns, 2);
        g.Children.Add(btns);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }

    /// <summary>%LOCALAPPDATA%\Temp 及其子目录：占地方但删了不影响任何程序的数据。</summary>
    private static bool IsTemp(DataFolder f)
        => f.RawName.Equals("Temp", StringComparison.OrdinalIgnoreCase)
           || f.RawName.StartsWith("Temp\\", StringComparison.OrdinalIgnoreCase)
           || f.Path.Contains(@"\Windows\Temp", StringComparison.OrdinalIgnoreCase);

    private static string FormatSizeData(DataFolder f) => f.State switch
    {
        "待统计" => "待统计",
        "统计中" => "统计中…",
        "无法访问" => "无权读取",
        _ => f.Size <= 0 ? "—" : Sys.FormatBytes(f.Size)
    };

    private static string SizeColorData(DataFolder f)
        => f.State == "已统计" ? (f.Size > 5L * 1024 * 1024 * 1024 ? "Amber" : "Text2") : "Text3";

    private void UpdateDataSizeCell(DataFolder f)
    {
        if (_dataSizeTexts.TryGetValue(f.Key, out var t))
        {
            t.Text = FormatSizeData(f);
            t.SetResourceReference(TextBlock.ForegroundProperty, SizeColorData(f));
            t.ToolTip = f.Files > 0 ? $"{f.Files:N0} 个文件" : null;
        }
        ScheduleResort();
    }

    private void OpenFolder(DataFolder f)
    {
        if (!Directory.Exists(f.Path))
        {
            Dialog.Info("目录不存在", f.Path, "程序可能已卸载，或这个目录刚被清理掉。");
            return;
        }
        Sys.OpenFolder(f.Path);
    }

    private FrameworkElement BuildListCard(List<AppInventory.InstalledApp> list, string emptyText)
    {
        if (list.Count == 0) return Ui.Card(Ui.Empty(emptyText), new Thickness(0, 8, 0, 8));

        var box = Ui.V(0);
        foreach (var app in Ordered(list)) box.Children.Add(BuildRow(app));
        return Ui.Card(box, new Thickness(0), "Surface", 8, "Line");
    }

    private void FillSystemRows(List<AppInventory.InstalledApp> system)
    {
        if (_sysHost == null) return;
        _sysHost.Children.Clear();
        if (system.Count == 0)
        {
            _sysHost.Children.Add(Ui.Empty("没有匹配的系统项"));
            return;
        }
        foreach (var app in Ordered(system)) _sysHost.Children.Add(BuildRow(app));
    }

    private IEnumerable<AppInventory.InstalledApp> Ordered(List<AppInventory.InstalledApp> list)
        => Sort(list, _sort, _desc);

    /// <summary>
    /// 排序纯函数（自检直接钉）。
    ///
    /// 两个约定：
    ///   1. **名称序**按当前区域比较（中文得到拼音序），同名再按发布者，避免顺序随机。
    ///   2. **大小序**把「还没测 / 测不出」的项固定压在末尾，无论升降序 —— 它们不是 0 字节，
    ///      混在中间会让人以为某个程序真的只有几十 KB。同尺寸再按名称，保证稳定。
    /// </summary>
    public static List<AppInventory.InstalledApp> Sort(IEnumerable<AppInventory.InstalledApp> list, string sort, bool desc)
    {
        var all = list as IList<AppInventory.InstalledApp> ?? list.ToList();

        if (sort == "name")
        {
            var byName = all.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                            .ThenBy(a => a.Publisher, StringComparer.CurrentCultureIgnoreCase);
            return (desc ? byName.Reverse() : byName).ToList();
        }

        static bool Known(AppInventory.InstalledApp a) => a.Size > 0 || a.SizeState == "已统计";
        var known = all.Where(Known);
        var unknown = all.Where(a => !Known(a))
                         .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase);

        var bySize = desc ? known.OrderByDescending(a => a.Size) : known.OrderBy(a => a.Size);
        return bySize.ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                     .Concat(unknown)
                     .ToList();
    }

    private FrameworkElement BuildRow(AppInventory.InstalledApp app)
    {
        var g = new Grid { Margin = new Thickness(16, 9, 14, 9) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);

        var line = Ui.H(8);
        line.Children.Add(Ui.Text(app.Name, 13, "Text"));
        if (app.Kind == AppInventory.KindStore)
            line.Children.Add(Ui.Tag("商店", "Accent", "AccentDim"));
        if (app.IsFramework) line.Children.Add(Ui.Tag("组件", "Text3", "Surface2"));
        if (app.Path.Length == 0) line.Children.Add(Ui.Tag("路径未知", "Amber", "Surface2"));
        else if (app.SizeState == "无法访问") line.Children.Add(Ui.Tag("无权读取", "Amber", "Surface2"));
        text.Children.Add(line);

        var meta = Ui.V(1);
        var who = new List<string>();
        if (app.Publisher.Length > 0) who.Add(app.Publisher);
        if (app.Version.Length > 0) who.Add("v" + app.Version);
        if (who.Count > 0) meta.Children.Add(Ui.Text(string.Join(" · ", who), 11.5, "Text3"));

        if (app.Path.Length > 0)
        {
            var pathLine = Ui.Text(app.Path, 11, "Text3", null, true);
            pathLine.Cursor = System.Windows.Input.Cursors.Hand;
            pathLine.ToolTip = "点击在资源管理器里打开";
            pathLine.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenFolder(app); };
            meta.Children.Add(pathLine);
        }
        text.Children.Add(meta);

        Grid.SetColumn(text, 0);
        g.Children.Add(text);

        var size = Ui.Text(FormatSize(app), 12.5, SizeColor(app));
        size.HorizontalAlignment = HorizontalAlignment.Right;
        size.VerticalAlignment = VerticalAlignment.Center;
        size.ToolTip = app.Files > 0 ? $"{app.Files:N0} 个文件" : null;
        Grid.SetColumn(size, 1);
        g.Children.Add(size);
        _sizeTexts[app.Key] = size;

        var btns = Ui.H(4);
        btns.VerticalAlignment = VerticalAlignment.Center;
        var jump = Ui.Btn("定位", () => OpenFolder(app), "BtnMini");
        jump.IsEnabled = app.Path.Length > 0;
        btns.Children.Add(jump);

        var copy = Ui.Btn("复制路径", () =>
        {
            try
            {
                Clipboard.SetText(app.Path);
                Status.Set("路径已复制：" + app.Path);
            }
            catch (Exception ex) { Log.Error("apps.ui", app.Path, "复制路径", ex); }
        }, "BtnMini");
        copy.IsEnabled = app.Path.Length > 0;
        btns.Children.Add(copy);

        Grid.SetColumn(btns, 2);
        g.Children.Add(btns);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }

    private static string FormatSize(AppInventory.InstalledApp app) => app.SizeState switch
    {
        "待统计" => "待统计",
        "统计中" => "统计中…",
        "无法访问" => "无权读取",
        "路径未知" => "—",
        _ => app.Size <= 0 ? "—" : Sys.FormatBytes(app.Size)
    };

    private static string SizeColor(AppInventory.InstalledApp app)
        => app.SizeState == "已统计" ? (app.Size > 5L * 1024 * 1024 * 1024 ? "Amber" : "Text2") : "Text3";

    private void OpenFolder(AppInventory.InstalledApp app)
    {
        if (app.Path.Length == 0)
        {
            Dialog.Info("路径未知", $"「{app.Name}」的登记项里没有安装目录，也没有可反推的可执行文件路径。",
                "这不是权限问题，是安装程序没写 InstallLocation 与 DisplayIcon。");
            return;
        }
        if (!Directory.Exists(app.Path))
        {
            Dialog.Info("目录不存在", app.Path, "程序可能已被移动或卸载，登记表里留的是旧路径。");
            return;
        }
        Sys.OpenFolder(app.Path);
    }

    private void UpdateSizeCell(AppInventory.InstalledApp app)
    {
        if (_sizeTexts.TryGetValue(app.Key, out var t))
        {
            t.Text = FormatSize(app);
            t.SetResourceReference(TextBlock.ForegroundProperty, SizeColor(app));
            t.ToolTip = app.Files > 0 ? $"{app.Files:N0} 个文件" : null;
        }
        ScheduleResort();
    }

    private void UpdateSummary()
    {
        if (_summary == null) return;

        if (_tab == "data")
        {
            UpdateDataSummary();
            return;
        }

        var user = _apps.Count(a => !a.IsSystem);
        var store = _apps.Count(a => a.Kind == AppInventory.KindStore && !a.IsSystem);
        var sys = _apps.Count(a => a.IsSystem);
        var measured = _apps.Count(a => a.SizeState == "已统计");
        var pending = _apps.Count(a => a.HasPath && a.SizeState is "待统计" or "统计中");
        var (bytes, _) = AppInventory.SumDistinct(_apps);

        var parts = new List<string> { $"{user} 个应用（其中商店 {store} 个）", $"系统与组件 {sys} 个（已折叠）" };
        parts.Add(measured == 0 ? "大小统计中" : $"已测 {measured} 个目录，合计 {Sys.FormatBytes(bytes)}");
        if (pending > 0) parts.Add($"剩余 {pending} 个待统计");

        _summary.Text = string.Join("　·　", parts);
        _summary.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
    }

    private void UpdateDataSummary()
    {
        if (_summary == null) return;

        if (_folders.Count == 0)
        {
            _summary.Text = "还没扫描 AppData";
            _summary.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
            return;
        }

        var local = _folders.Count(f => f.Root == DataFolders.RootLocal);
        var roam = _folders.Count(f => f.Root == DataFolders.RootRoaming);
        var common = _folders.Count(f => f.Root == DataFolders.RootCommon);
        var measured = _folders.Count(f => f.State == "已统计");
        var pending = _folders.Count(f => f.State is "待统计" or "统计中");
        var bytes = _folders.Where(f => f.Size > 0).Sum(f => f.Size);
        var owned = _folders.Count(f => f.Owner.Length > 0);

        var parts = new List<string>
        {
            $"{_folders.Count} 个数据目录（本地 {local} / 漫游 {roam} / 共享 {common}）",
            $"能对上应用 {owned} 个"
        };
        parts.Add(measured == 0 ? "大小统计中" : $"已测 {measured} 个，合计 {Sys.FormatBytes(bytes)}");
        if (pending > 0) parts.Add($"剩余 {pending} 个待统计");

        _summary.Text = string.Join("　·　", parts);
        _summary.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
    }
}
