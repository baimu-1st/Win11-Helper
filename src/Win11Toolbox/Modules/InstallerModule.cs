using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>
/// D盘安装器：把安装包拖进来，强制装到 C 盘以外的盘。
///
/// 两条路，按安装器类型自动选，用户可以改：
///   1. **参数直传**（Inno / NSIS / MSI）——用安装器自己的官方参数把目录改成目标盘。
///      最干净：注册表、快捷方式、卸载登记全都对得上。这是首选。
///   2. **目录联接**（其余全部）——安装器不认参数时，先在 C 盘原位置挂一个指向 D 盘的
///      junction，安装器照默认路径写，文件实际落在 D 盘。装完系统看到的一切仍在 C 盘。
///
/// 刻意不做的事：不改 ProgramFilesDir、不改盘符映射、不给安装器打补丁。
/// 这些做法一次成功、后续升级卸载全乱，代价远大于省下的几个 GB。
/// </summary>
public sealed class InstallerModule : ModuleBase
{
    private static readonly string[] AllowedExt =
        { ".exe", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle" };

    private InstallPackage? _pkg;
    private List<DriveInfo> _drives = new();

    private string _target = "";
    private string _link = "";
    private string _drive = "D";
    private bool _useJunction;
    private bool _showUi;

    private bool _busy;
    private string _phase = "";
    private long _lastBytes = -1;
    private int _lastFiles = -1;
    private int _stable;
    private DateTime _startedAt;
    private CancellationTokenSource? _cts;

    private StackPanel? _page;
    private StackPanel? _result;
    private StackPanel? _links;
    private TextBlock? _phaseText;

    public override string Id => "installer";
    public override string Title => "D盘安装器";
    public override string Desc => "拖入安装包，强制装到 C 盘以外的盘";
    public override string Glyph => "\uE896";

    public override string Stat => _pkg == null ? "未拖入安装包" : _pkg.KindText;

    public override string StatusText => _busy
        ? _phase
        : _pkg == null ? "拖入安装包开始" : $"{_pkg.Title} → {_target}";

    protected override FrameworkElement CreateView()
    {
        _page = Ui.Page();
        _page.Children.Add(Ui.PageHead("D盘安装器",
            "把 .exe / .msi 安装包拖到下面的框里。工具会判断它是哪种安装器，"
            + "能用命令行改目录的直接改，不认参数的用目录联接把它重定向到别的盘。",
            BuildHead()));

        _page.Children.Add(Ui.Divider(0, 12));

        _result = Ui.V(0);
        _page.Children.Add(_result);

        _links = Ui.V(0);
        _page.Children.Add(_links);

        _page.Children.Add(BuildNotes());

        RenderResult();
        RenderLinks();
        return Ui.Scroll(_page);
    }

    private FrameworkElement BuildHead()
    {
        var h = Ui.H(8);
        h.Children.Add(Ui.Btn("选择安装包…", PickFile, "Btn"));
        return h;
    }

    public override void OnEnter()
    {
        _drives = Installer.FixedDrives();
        RenderLinks();
    }

    public override void OnLeave()
    {
        // 离开页面停轮询：安装器本身继续跑，只是不再更新这一页的数字
        _cts?.Cancel();
    }

    public override void OnExit() => _cts?.Cancel();

    /// <summary>开发期截图用：直接载入一个安装包，省掉手工拖拽。</summary>
    public void LoadForDev(string path) => Load(path);

    public override void ResetOnEnter()
    {
        // 拖入的包与进度都不清：用户从别的页面回来通常是想接着装，
        // 清掉 _phase 只会让文案与界面不一致（页面实例是缓存的，控件不会重建）。
    }

    // ---------------- 选择 / 拖拽 ----------------

    private void PickFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择安装包",
            Filter = "安装包|*.exe;*.msi;*.msix;*.appx;*.msixbundle;*.appxbundle|所有文件|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog() == true) Load(dlg.FileName);
    }

    private void OnDrop(DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

            var path = files[0];
            if (Directory.Exists(path))
            {
                Status.Set("请拖安装包文件，不是文件夹");
                return;
            }

            if (!AllowedExt.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            {
                Dialog.Info("不是安装包", $"「{Path.GetFileName(path)}」不是可识别的安装包格式。",
                    "支持 .exe / .msi / .msix / .appx。");
                return;
            }

            Load(path);
        }
        catch (Exception ex)
        {
            Log.Error("installer.drop", "drop", "处理拖入文件", ex);
            Dialog.Info("读取失败", ex.Message);
        }
    }

    private void Load(string path)
    {
        try
        {
            _drives = Installer.FixedDrives();
            var pkg = Installer.Analyse(path);
            _pkg = pkg;

            _target = Installer.SuggestDir(pkg.Title, _drives);
            _drive = Path.GetPathRoot(_target)?.TrimEnd('\\', ':') ?? "D";
            _link = $@"C:\Program Files\{Installer.Clean(pkg.Title)}";
            _useJunction = !pkg.CanPassDir;
            _showUi = false;
            _phase = "";
            _lastBytes = -1;
            _lastFiles = -1;
            _stable = 0;

            Log.Info("installer.load", path, "解析安装包",
                $"kind={pkg.Kind} product={pkg.Title} canPass={pkg.CanPassDir}");
            Status.Set($"已识别：{pkg.KindText}");
            RenderResult();
        }
        catch (Exception ex)
        {
            Log.Error("installer.load", path, "解析安装包", ex);
            Dialog.Info("无法解析", ex.Message);
        }
    }

    // ---------------- 结果区 ----------------

    private void RenderResult()
    {
        if (_result == null) return;
        _result.Children.Clear();

        if (_pkg == null)
        {
            _result.Children.Add(BuildDropZone(
                "把安装包拖到这里",
                "支持 .exe / .msi / .msix / .appx　·　拖入后自动判断安装器类型"));
            return;
        }

        // 拖入后留一条窄的投放条，方便直接换下一个包
        _result.Children.Add(BuildDropZone(
            $"已载入：{Path.GetFileName(_pkg.Path)}",
            "拖入另一个安装包可直接替换　·　或点右上角「选择安装包…」"));

        _result.Children.Add(BuildPkgCard());

        if (_pkg.Kind == PkgKind.StorePackage)
        {
            _result.Children.Add(BuildStoreCard());
            return;
        }

        _result.Children.Add(BuildTargetCard());
        _result.Children.Add(BuildModeCard());
        _result.Children.Add(BuildActionCard());
    }

    /// <summary>拖放区。整块可点，鼠标经过时边框变强调色 —— 拖拽时唯一的反馈就是它。</summary>
    private FrameworkElement BuildDropZone(string title, string hint)
    {
        FrameworkElement inner;
        if (_pkg == null)
        {
            // 空状态：竖排，图标大一点，整块就是「往这儿扔」
            var idle = Ui.V(6);
            idle.HorizontalAlignment = HorizontalAlignment.Center;
            idle.Children.Add(Ui.Glyph("\uE896", 30, "Text3"));
            idle.Children.Add(Ui.Text(title, 14.5, "Text2", FontWeights.SemiBold));
            idle.Children.Add(Ui.Text(hint, 11.5, "Text3"));
            inner = idle;
        }
        else
        {
            // 已载入：横排一行，省掉垂直空间，把注意力让给下面的参数
            var loaded = Ui.H(10);
            loaded.HorizontalAlignment = HorizontalAlignment.Center;
            loaded.Children.Add(Ui.Glyph("\uE896", 14, "Text3"));
            var txt = Ui.V(1);
            txt.Children.Add(Ui.Text(title, 12, "Text2", FontWeights.SemiBold));
            txt.Children.Add(Ui.Text(hint, 11, "Text3"));
            loaded.Children.Add(txt);
            inner = loaded;
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(0, _pkg == null ? 42 : 12, 0, _pkg == null ? 42 : 12),
            Child = inner,
            AllowDrop = true,
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 0, 12)
        };
        border.SetResourceReference(Border.BackgroundProperty, "Surface");
        border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");

        border.DragEnter += (_, e) => Accept(e, border, true);
        border.DragOver += (_, e) => Accept(e, border, true);
        border.DragLeave += (_, _) =>
        {
            border.SetResourceReference(Border.BackgroundProperty, "Surface");
            border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        };
        border.Drop += (_, e) =>
        {
            border.SetResourceReference(Border.BackgroundProperty, "Surface");
            border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
            OnDrop(e);
        };
        border.MouseLeftButtonUp += (_, _) => PickFile();

        return border;
    }

    private static void Accept(DragEventArgs e, Border border, bool hot)
    {
        var ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (!ok || !hot) return;
        border.SetResourceReference(Border.BackgroundProperty, "SelBg");
        border.SetResourceReference(Border.BorderBrushProperty, "Accent");
    }

    private FrameworkElement BuildPkgCard()
    {
        var pkg = _pkg!;
        var head = Ui.H(8);
        head.Children.Add(Ui.Text(pkg.Title, 15, "Text", FontWeights.SemiBold));
        head.Children.Add(Ui.Tag(pkg.KindText, "Accent", "AccentDim"));
        if (pkg.Version.Length > 0) head.Children.Add(Ui.Tag("v" + Sys.Truncate(pkg.Version, 18), "Text3", "Surface2"));
        head.Children.Add(Ui.Spacer());

        var meta = new List<string> { Path.GetFileName(pkg.Path), Sys.FormatBytes(pkg.Size) };
        if (pkg.Publisher.Length > 0) meta.Add(pkg.Publisher);
        if (pkg.DefaultDir.Length > 0) meta.Add("默认目录 " + pkg.DefaultDir);

        var body = Ui.V(6);
        body.Children.Add(head);
        body.Children.Add(Ui.Text(string.Join("　·　", meta), 11.5, "Text3", null, true));

        if (pkg.Note.Length > 0)
        {
            var note = Ui.Text(pkg.Note, 11.5, "Text2", null, true);
            note.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(note);
        }

        var card = Ui.Card(body, new Thickness(16, 14, 16, 14), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    private FrameworkElement BuildStoreCard()
    {
        var body = Ui.V(8);
        body.Children.Add(Ui.Text("MSIX / APPX 不能逐个改盘", 13, "Text", FontWeights.SemiBold));
        body.Children.Add(Ui.Text(
            "商店应用包由系统部署服务装进 WindowsApps，安装位置只有一个全局开关。"
            + "要改的话去「系统优化 → 商店应用的安装位置」，切到 D 盘后再装新的应用。",
            12, "Text2", null, true));

        var btn = Ui.Btn("去系统优化", () => Nav.Go("optimize"), "BtnPrimary");
        btn.HorizontalAlignment = HorizontalAlignment.Left;
        btn.Margin = new Thickness(0, 4, 0, 0);
        body.Children.Add(btn);

        var card = Ui.Card(body, new Thickness(16, 14, 16, 14), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    private FrameworkElement BuildTargetCard()
    {
        var body = Ui.V(9);

        // 盘符一排
        var row = Ui.H(6);
        row.Children.Add(Ui.Text("装到", 12.5, "Text2"));
        foreach (var d in _drives)
        {
            var root = d.Name.TrimEnd('\\', ':');
            var active = string.Equals(root, _drive, StringComparison.OrdinalIgnoreCase);
            var label = $"{root}:  {Sys.FormatBytes(Installer.Free(d))} 可用";
            var btn = Ui.Btn(label, () => SetDrive(root), active ? "BtnPrimary" : "Btn");
            row.Children.Add(btn);
        }
        body.Children.Add(row);

        var trow = Ui.H(8);
        trow.Children.Add(Ui.Text("安装目录", 12.5, "Text2"));

        var box = Ui.Input(_target, "例如 D:\\Program Files\\Foo", 460);
        box.TextChanged += (_, _) =>
        {
            _target = box.Text.Trim();
            _drive = Path.GetPathRoot(_target)?.TrimEnd('\\', ':') ?? _drive;
        };
        trow.Children.Add(box);

        var open = Ui.Btn("浏览…", () =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择安装目录" };
            try
            {
                var root = Path.GetPathRoot(_target);
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root)) dlg.InitialDirectory = root;
            }
            catch { }
            if (dlg.ShowDialog() == true && dlg.FolderName.Length > 0)
            {
                box.Text = dlg.FolderName;
                RenderResult();      // 盘符高亮要跟着变
            }
        }, "Btn");
        trow.Children.Add(open);
        body.Children.Add(trow);

        if (string.Equals(_drive, "C", StringComparison.OrdinalIgnoreCase))
        {
            var warn = Ui.Text("当前选的是 C 盘 —— 这页的意义就是把东西挪出 C 盘，确认一下是不是选错了。",
                11.5, "Amber", null, true);
            warn.Margin = new Thickness(0, 2, 0, 0);
            body.Children.Add(warn);
        }

        var card = Ui.Card(body, new Thickness(16, 14, 16, 14), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    private void SetDrive(string root)
    {
        _drive = root;
        var name = Installer.Clean(_pkg?.Title ?? "App");
        _target = $@"{root}:\Program Files\{name}";
        RenderResult();
    }

    private FrameworkElement BuildModeCard()
    {
        var body = Ui.V(8);
        body.Children.Add(Ui.Text("改盘方式", 12.5, "Text2"));

        var row = Ui.H(8);
        row.Children.Add(ModeTile("直传", "用安装器自己的参数指定目录",
            !_useJunction, _pkg?.CanPassDir == true, () =>
            {
                _useJunction = false;
                RenderResult();
            }));
        row.Children.Add(ModeTile("目录联接", "把原路径重定向到目标盘",
            _useJunction, true, () =>
            {
                _useJunction = true;
                RenderResult();
            }));
        body.Children.Add(row);

        if (_useJunction)
        {
            var lrow = Ui.H(8);
            lrow.Children.Add(Ui.Text("原路径", 12.5, "Text2"));
            var box = Ui.Input(_link, @"C:\Program Files\Foo", 460);
            box.TextChanged += (_, _) => _link = box.Text.Trim();
            lrow.Children.Add(box);
            body.Children.Add(lrow);

            body.Children.Add(Ui.Text(
                "上面这个路径是猜的，装之前请确认安装器真正会用的目录。"
                + "它会被做成指向目标盘的联接：文件实际落在目标盘，系统看到的仍是这个 C 盘路径。"
                + "该位置必须不存在或为空，在 Program Files 下会弹一次 UAC。",
                11.5, "Text3", null, true));
        }
        else if (_pkg?.Kind == PkgKind.Msi)
        {
            var check = new CheckBox
            {
                Content = "显示完整安装向导（默认只显示进度条）",
                IsChecked = _showUi,
                Margin = new Thickness(0, 2, 0, 0)
            };
            check.Checked += (_, _) => { _showUi = true; RenderResult(); };
            check.Unchecked += (_, _) => { _showUi = false; RenderResult(); };
            body.Children.Add(check);
        }

        var card = Ui.Card(body, new Thickness(16, 14, 16, 14), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    private FrameworkElement ModeTile(string title, string desc, bool active, bool enabled, Action pick)
    {
        var inner = Ui.V(3);
        inner.Children.Add(Ui.Text(title, 12.5, active ? "Accent" : "Text", FontWeights.SemiBold));
        inner.Children.Add(Ui.Text(desc, 11, "Text3", null, true));

        var tile = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 9, 14, 9),
            Child = inner,
            Width = 236,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow
        };
        tile.SetResourceReference(Border.BackgroundProperty, active ? "SelBg" : "Surface2");
        tile.SetResourceReference(Border.BorderBrushProperty, active ? "Accent" : "Line");
        if (!enabled) tile.Opacity = 0.45;

        if (enabled && !active)
        {
            tile.MouseEnter += (_, _) => tile.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
            tile.MouseLeave += (_, _) => tile.SetResourceReference(Border.BorderBrushProperty, "Line");
            tile.MouseLeftButtonUp += (_, _) => pick();
        }

        return tile;
    }

    private FrameworkElement BuildActionCard()
    {
        var body = Ui.V(8);

        var row = Ui.H(10);
        var canRun = !_busy;
        var go = Ui.Btn(_busy ? "正在安装…" : $"安装到 {_drive} 盘", RunInstall, "BtnPrimary");
        go.IsEnabled = canRun;
        row.Children.Add(go);

        if (_busy)
        {
            var check = Ui.Btn("我装完了，检查结果", () => Check(manual: true), "Btn");
            row.Children.Add(check);
        }

        var reset = Ui.Btn("重新选择", () =>
        {
            _pkg = null;
            _phase = "";
            RenderResult();
        }, "Btn");
        row.Children.Add(reset);

        body.Children.Add(row);

        // 把即将执行的命令原样摆出来：用户能核对参数，出问题时也方便自己手动跑一遍
        if (!_useJunction && _pkg is { CanPassDir: true } cmdPkg)
        {
            var (f, a) = Installer.BuildCommand(cmdPkg, _target.Trim(), _showUi);
            var cmd = Ui.Text($"将执行：{Path.GetFileName(f)} {a}", 10.5, "Text3", null, true);
            cmd.FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace");
            cmd.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(cmd);
        }

        _phaseText = Ui.Text(_phase, 12, _busy ? "Accent" : "Text2", null, true);
        if (_phase.Length > 0) _phaseText.Margin = new Thickness(0, 2, 0, 0);
        body.Children.Add(_phaseText);

        var card = Ui.Card(body, new Thickness(16, 14, 16, 16), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    // ---------------- 执行 ----------------

    private async void RunInstall()
    {
        if (_pkg == null || _busy) return;

        var target = _target.Trim().TrimEnd('\\');
        if (target.Length == 0)
        {
            Dialog.Info("先填安装目录", "目标目录不能为空。");
            return;
        }

        if (string.Equals(Path.GetPathRoot(target), "C:\\", StringComparison.OrdinalIgnoreCase)
            && !Dialog.Confirm("目标在 C 盘", $"「{target}」在系统盘上，这样装完并不会腾出空间。仍然继续？", "继续"))
            return;

        try
        {
            Directory.CreateDirectory(target);
        }
        catch (Exception ex)
        {
            Log.Error("installer.target", target, "创建目标目录", ex);
            Dialog.Info("无法创建安装目录", $"{target}\n\n{ex.Message}");
            return;
        }

        if (_useJunction && !PrepareJunction(target)) return;

        var (file, args) = _useJunction
            ? (_pkg.Path, "")
            : Installer.BuildCommand(_pkg, target, _showUi);

        if (!Start(file, args)) return;

        _busy = true;
        _startedAt = DateTime.Now;
        _lastBytes = -1;
        _lastFiles = -1;
        _stable = 0;
        _phase = _useJunction
            ? $"已挂好联接，正在启动安装器…文件会落到 {target}"
            : $"安装器已启动，目录参数 {SafeArgs(args)}";
        RenderResult();

        Log.Info("installer.run", _pkg.Path, "启动安装器",
            $"mode={(_useJunction ? "junction" : "args")} target={target} args={args}");

        await WatchAsync(target);
    }

    /// <summary>联接方式的前置动作：建目标目录 + 建联接（必要时提权）。</summary>
    private bool PrepareJunction(string target)
    {
        var link = _link.Trim().TrimEnd('\\');
        if (link.Length == 0)
        {
            Dialog.Info("先填原路径", "目录联接方式需要知道安装器默认会装到哪个目录。");
            return false;
        }

        if (string.Equals(link, target, StringComparison.OrdinalIgnoreCase))
        {
            Dialog.Info("路径重复", "原路径和目标目录不能相同。");
            return false;
        }

        // 已存在联接且指向同一目标：直接复用，不重复建
        if (Junction.IsLink(link))
        {
            var cur = Junction.GetTarget(link);
            if (string.Equals(cur, target, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("installer.junction", link, "复用已有联接", target);
                return true;
            }

            Dialog.Info("该位置已有联接", $"「{link}」已经指向 {cur}。\n先到下方列表里解除，再换成新目标。");
            return false;
        }

        (bool ok, string message) res;
        if (Elevation.IsAdmin())
        {
            res = Junction.Create(link, target);
        }
        else
        {
            var elev = Elevation.Run("junction", new Dictionary<string, string>
            {
                ["link"] = link,
                ["target"] = target
            }, 60_000);
            res = (elev.Ok, elev.Message);
        }

        if (!res.ok)
        {
            Log.Warn("installer.junction", link, "建立联接", "fail", res.message);
            Dialog.Info("联接没建成", res.message,
                "如果这个位置已经装过东西，需要先把里面的内容移到目标盘，再回来做联接。");
            return false;
        }

        Junction.Remember(link, target, _pkg?.Title ?? "");
        RenderLinks();
        Status.Set("已建立目录联接");
        return true;
    }

    private bool Start(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(_pkg?.Path ?? "") ?? AppContext.BaseDirectory
            };

            Process.Start(psi);
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 上点了「否」：这不是错误，不弹窗打断
            Log.Warn("installer.start", file, "用户取消 UAC", "cancelled");
            _phase = "已取消（UAC）。安装器没有启动。";
            RenderResult();
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("installer.start", file, "启动安装器", ex);
            Dialog.Info("启动失败", ex.Message, "可尝试右键安装包 →「以管理员身份运行」。");
            return false;
        }
    }

    /// <summary>
    /// 安装进度只能靠「目标目录长没长」来推断：安装器会自己弹 UAC 重启，
    /// 拿到的进程句柄指向的是外层 stub，Exited 事件根本不会触发（UseShellExecute=true 更是如此）。
    /// 因此采样目录 + 连续静止判定，比盯进程可靠。
    /// </summary>
    private async Task WatchAsync(string target)
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1500, token);

                var (bytes, files) = Peek(target);
                if (bytes == _lastBytes && files == _lastFiles)
                {
                    // 有内容且连续 4 次没变化（约 6 秒）→ 认为装完
                    if (files > 0 && ++_stable >= 4)
                    {
                        Finish(target, bytes, files);
                        return;
                    }
                }
                else
                {
                    _stable = 0;
                    _lastBytes = bytes;
                    _lastFiles = files;
                    var waited = (DateTime.Now - _startedAt).TotalSeconds;
                    _phase = files > 0
                        ? $"安装器运行中 · 已有 {files} 个文件，{Sys.FormatBytes(bytes)}"
                        : waited < 90
                            ? "安装器运行中…（目标目录还没有文件，可能还在向导里）"
                            : $"已等待 {waited:0} 秒，目标目录仍为空 —— 安装器可能装到了别的位置。装完点「我装完了，检查结果」。";
                    _phaseText?.SetCurrentValue(TextBlock.TextProperty, _phase);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("installer.watch", target, "等待安装完成", ex);
        }
    }

    private void Check(bool manual)
    {
        if (_pkg == null) return;
        var target = _target.Trim().TrimEnd('\\');
        var (bytes, files) = Peek(target);

        if (files == 0)
        {
            _phase = $"目标目录 {target} 里还没有文件。";
            if (!manual)
            {
                _phaseText?.SetCurrentValue(TextBlock.TextProperty, _phase);
                return;
            }

            // 手动检查也没东西 → 结束等待状态，否则按钮永远停在「正在安装…」，
            // 用户既换不了方式也重来不了。这是唯一的出口，必须留着。
            _cts?.Cancel();
            _busy = false;
            _phase = "没有检测到文件：安装器可能忽略了目录参数，或装到了别的位置。";
            RenderResult();
            Dialog.Info("目标目录是空的", _phase,
                "同样的包改用「目录联接」方式再装一次：先把原路径重定向到目标盘，安装器照默认路径写也会落到目标盘。");
            return;
        }

        Finish(target, bytes, files);
    }

    private void Finish(string target, long bytes, int files)
    {
        _cts?.Cancel();
        _busy = false;

        _phase = $"安装完成：{files} 个文件，{Sys.FormatBytes(bytes)}，位于 {target}";
        RenderResult();
        Status.Set("安装完成：" + target);
        Log.Info("installer.done", target, "安装结束", $"files={files} bytes={bytes}");

        Dialog.Info("安装完成",
            $"{_pkg?.Title} 已安装到：\n{target}\n\n已用 {Sys.FormatBytes(bytes)}。",
            _useJunction ? "原路径仍显示为 " + _link + "，它现在指向目标盘；卸载时照常走程序自带的卸载器即可。" : null);
    }

    /// <summary>只采样前 4000 个文件：装到一半时目录可能有十万个文件，全量求和会拖慢轮询。</summary>
    private static (long bytes, int files) Peek(string dir)
    {
        long bytes = 0;
        int files = 0;
        try
        {
            if (!Directory.Exists(dir)) return (0, 0);
            var opt = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var f in Directory.EnumerateFiles(dir, "*", opt))
            {
                try { bytes += new FileInfo(f).Length; } catch { }
                if (++files >= 4000) break;
            }
        }
        catch { }
        return (bytes, files);
    }

    private static string SafeArgs(string args)
        => args.Length == 0 ? "（无参数，按默认路径装）" : Sys.Truncate(args, 70);

    // ---------------- 已建立的联接 ----------------

    private void RenderLinks()
    {
        if (_links == null) return;
        _links.Children.Clear();

        var list = Junction.Load();
        if (list.Count == 0) return;

        _links.Children.Add(Ui.GroupHeader("已建立的目录联接", $"{list.Count} 条 · 存在 data\\junction-map.json"));

        var body = Ui.V(0);
        foreach (var r in list)
        {
            var alive = Junction.IsAlive(r);
            var row = new Border { Padding = new Thickness(14, 9, 14, 9) };
            row.HoverRow();

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = Ui.V(2);
            var top = Ui.H(6);
            top.Children.Add(Ui.Text(r.Link, 12.5, "Text"));
            if (!alive) top.Children.Add(Ui.Tag("已失效", "Text3", "Surface2"));
            left.Children.Add(top);
            left.Children.Add(Ui.Text($"→ {r.Target}　{(r.Product.Length > 0 ? r.Product + "　" : "")}{r.Created}",
                11, "Text3", null, true));
            grid.Children.Add(left);

            var right = Ui.H(6);
            right.Children.Add(Ui.Btn("定位", () => Sys.RevealFile(r.Link), "BtnMini"));
            right.Children.Add(Ui.Btn("解除", () =>
            {
                if (!Dialog.Confirm("解除联接",
                        $"删除 {r.Link} 这个联接？\n\n目标目录 {r.Target} 里的文件不会被动。",
                        "解除", danger: true)) return;

                var (ok, msg) = Junction.Remove(r.Link);
                if (ok) Junction.Forget(r.Link);
                Status.Set(ok ? msg : "解除失败：" + msg);
                if (!ok) Dialog.Info("解除失败", msg);
                RenderLinks();
            }, "BtnMini"));
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            row.Child = grid;
            body.Children.Add(row);
            body.Children.Add(Ui.Divider());
        }

        var card = Ui.Card(body, new Thickness(0, 0, 0, 4), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        _links.Children.Add(card);
    }

    // ---------------- 说明 ----------------

    private FrameworkElement BuildNotes()
    {
        var body = Ui.V(8);
        body.Children.Add(Ui.Text("为什么有些包没法用参数改盘", 12.5, "Text", FontWeights.SemiBold));

        var rows = new (string kind, string what)[]
        {
            ("Inno / NSIS / MSI", "有官方命令行参数，能直接把目录指到目标盘，注册表与卸载登记都对得上。首选。"),
            ("InstallShield 等", "InstallShield、WiX Burn、自解压包：参数不稳定或压根没有，装完可能仍在 C 盘 —— 用「目录联接」。"),
            ("Squirrel", "Electron 应用固定装 %LOCALAPPDATA%，只有联接这一条路。"),
            ("MSIX / APPX", "商店应用的位置由系统统一决定，只能在「系统优化」里切换全局安装盘。")
        };

        foreach (var (kind, what) in rows)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            // 固定列宽会在长类型名上溢出（「InstallShield / Burn / 自解压」就超了），
            // 改成按内容自适应 + 上限 200：短的照常一行，长的在 200 内换行，右侧永远对齐。
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = Ui.Text(kind, 12, "Text2", FontWeights.SemiBold, true);
            label.MaxWidth = 170;
            label.Margin = new Thickness(0, 0, 14, 0);
            row.Children.Add(label);
            var t = Ui.Text(what, 11.5, "Text3", null, true);
            Grid.SetColumn(t, 1);
            row.Children.Add(t);
            body.Children.Add(row);
        }

        var warn = Ui.Text(
            "不做的两件事：不改 ProgramFilesDir（会打乱所有程序的默认路径与卸载登记），"
            + "不改盘符映射（升级、修复、卸载时全部对不上）。省下的几个 GB 不值得拿系统稳定性换。",
            11, "Text3", null, true);
        warn.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(warn);

        var card = Ui.Card(body, new Thickness(16, 14, 16, 14), "Surface2", 8, "Line");
        card.Margin = new Thickness(0, 4, 0, 10);
        return card;
    }
}
