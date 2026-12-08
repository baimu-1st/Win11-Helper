using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ThumbWarm.Core;

namespace ThumbWarm;

public partial class MainWindow : Window
{
    private readonly AppState _state = AppState.Load();
    private readonly WarmEngine _engine = new();
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _paused;
    private readonly List<FailureItem> _failures = new();

    // 紧凑行高：单行 30 DIP，900x600 窗口下列表区可容纳 10 行以上
    private const double CompactRowHeight = 30;
    private const int VisibleRowsTarget = 10;

    private static readonly Brush RowSelectedBg = new SolidColorBrush(Color.FromRgb(0xE6, 0xF1, 0xFB));
    private static readonly Brush RowDeadBg = new SolidColorBrush(Color.FromRgb(0xFC, 0xEB, 0xEB));
    private static readonly Brush BorderC = new SolidColorBrush(Color.FromArgb(0x1F, 0, 0, 0));
    private static readonly Brush TextPrimary = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x19));
    private static readonly Brush TextSecondary = new SolidColorBrush(Color.FromRgb(0x6B, 0x6B, 0x68));
    private static readonly Brush TextTertiary = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x94));
    private static readonly Brush InfoBrush = new SolidColorBrush(Color.FromRgb(0x18, 0x5F, 0xA5));
    private static readonly Brush DangerBrush = new SolidColorBrush(Color.FromRgb(0xA3, 0x2D, 0x2D));
    private static readonly Brush WarnBrush = new SolidColorBrush(Color.FromRgb(0x85, 0x4F, 0x0B));

    public MainWindow()
    {
        InitializeComponent();

        int cores = Environment.ProcessorCount;
        ConcurrencySlider.Maximum = Math.Max(4, cores * 2);
        ConcurrencySlider.Value = Math.Clamp(_state.Concurrency, 1, (int)ConcurrencySlider.Maximum);
        CoreHint.Text = $"（本机 {cores} 核，默认预留约一半 CPU 余量）";
        ConcurrencyText.Text = ((int)ConcurrencySlider.Value).ToString();

        DetectExtensions();
        CheckDirectories();
        RenderDirList();
        UpdateStatusBar();
    }

    // ---------- 页签 ----------

    private void TabWarm_Click(object sender, RoutedEventArgs e)
    {
        PageWarm.Visibility = Visibility.Visible;
        PageFail.Visibility = Visibility.Collapsed;
    }

    private void TabFail_Click(object sender, RoutedEventArgs e)
    {
        PageWarm.Visibility = Visibility.Collapsed;
        PageFail.Visibility = Visibility.Visible;
        RenderFailList();
    }

    // ---------- 目录列表（紧凑模式）----------

    private void CheckDirectories()
    {
        foreach (var d in _state.Directories)
        {
            try
            {
                if (!Directory.Exists(d.Path))
                {
                    // 区分「磁盘未挂载」与「目录已改名」
                    var root = Path.GetPathRoot(d.Path) ?? "";
                    var driveOk = !string.IsNullOrEmpty(root) && Directory.Exists(root);
                    d.DeadReason = driveOk ? "目录不存在或已改名" : "所在磁盘未挂载";
                    d.IsSelected = false;
                }
                else
                {
                    d.DeadReason = null;
                    d.FileCount = WarmEngine.EnumerateFiles(d.Path, CancellationToken.None).Count;
                }
            }
            catch
            {
                d.DeadReason = "无法访问";
                d.IsSelected = false;
            }
        }
    }

    private void RenderDirList()
    {
        DirList.Children.Clear();

        var query = SearchBox?.Text?.Trim() ?? "";
        var items = _state.Directories
            .Where(d => string.IsNullOrEmpty(query) || d.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (_state.Directories.Count == 0)
        {
            DirList.Children.Add(new TextBlock
            {
                Text = "尚未添加目录。点击右上角「添加目录」开始。",
                Margin = new Thickness(16, 20, 16, 20),
                Foreground = TextSecondary
            });
        }
        else if (items.Count == 0)
        {
            DirList.Children.Add(new TextBlock
            {
                Text = "没有匹配的目录。",
                Margin = new Thickness(16, 20, 16, 20),
                Foreground = TextSecondary
            });
        }

        foreach (var d in items)
            DirList.Children.Add(BuildCompactRow(d));

        var total = _state.Directories.Count(x => !x.IsDead);
        var dead = _state.Directories.Count(x => x.IsDead);
        var sel = _state.Directories.Count(x => x.IsSelected && !x.IsDead);
        DirSummary.Text = $"{_state.Directories.Count} 个目录 · 已选 {sel} 个" + (dead > 0 ? $" · {dead} 个失效" : "");
    }

    /// <summary>紧凑行：单行 30 DIP，一屏至少 10 行</summary>
    private Border BuildCompactRow(DirEntry d)
    {
        var row = new Border
        {
            Height = CompactRowHeight,
            Background = d.IsDead ? RowDeadBg : (d.IsSelected ? RowSelectedBg : Brushes.White),
            BorderBrush = BorderC,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Cursor = d.IsDead ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand,
            Tag = d,
            ToolTip = "点击选择/取消 · 右键复制路径"
        };

        var grid = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 复选框
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 状态点
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 路径
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 文件数
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 时间
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 操作

        // 复选框
        var cb = new Border
        {
            Width = 13, Height = 13,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Background = d.IsSelected && !d.IsDead ? InfoBrush : Brushes.Transparent,
            BorderBrush = d.IsDead
                ? new SolidColorBrush(Color.FromRgb(0xB4, 0xB2, 0xA9))
                : (d.IsSelected ? InfoBrush : new SolidColorBrush(Color.FromRgb(0x88, 0x87, 0x80))),
            BorderThickness = new Thickness(1.5)
        };
        if (d.IsDead) cb.Opacity = 0.5;
        Grid.SetColumn(cb, 0);
        grid.Children.Add(cb);

        // 路径（失效时加删除线）
        var pathText = new TextBlock
        {
            Text = d.Path,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = d.IsDead ? TextSecondary : TextPrimary,
            ToolTip = d.Path
        };
        if (d.IsDead)
            pathText.TextDecorations = TextDecorations.Strikethrough;
        else if (d.IsSelected)
            pathText.FontWeight = FontWeights.Medium;
        Grid.SetColumn(pathText, 1);
        Grid.SetColumnSpan(pathText, 2);
        grid.Children.Add(pathText);

        // 文件数 / 失效说明
        string midText, midTip;
        if (d.IsDead)
        {
            midText = d.DeadReason!;
            midTip = $"记录保留 {d.FileCount:N0} 文件";
        }
        else
        {
            midText = d.FileCount > 0 ? $"{d.FileCount:N0} 文件" : "";
            midTip = d.LastWarmed != null ? "上次预热 " + d.LastWarmed.Value.ToString("MM-dd HH:mm") : "从未预热";
        }
        var mid = new TextBlock
        {
            Text = midText,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = d.IsDead ? DangerBrush : TextTertiary,
            ToolTip = midTip
        };
        Grid.SetColumn(mid, 3);
        grid.Children.Add(mid);

        // 时间列
        var time = new TextBlock
        {
            Text = d.IsDead ? "失效" : (d.LastWarmed?.ToString("MM-dd HH:mm") ?? "—"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
            MinWidth = 78,
            Foreground = d.IsDead ? DangerBrush : TextTertiary
        };
        Grid.SetColumn(time, 4);
        grid.Children.Add(time);

        // 操作列
        if (d.IsDead)
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            var relocate = new Button
            {
                Content = "重新定位",
                FontSize = 11,
                Padding = new Thickness(8, 2, 8, 2),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xB5, 0xD4, 0xF4)),
                Foreground = InfoBrush,
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = d
            };
            relocate.Click += Relocate_Click;
            var remove = new Button
            {
                Content = "移除",
                FontSize = 11,
                Padding = new Thickness(8, 2, 8, 2),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0)),
                Foreground = TextPrimary,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(6, 0, 0, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = d
            };
            remove.Click += RemoveOne_Click;
            actions.Children.Add(relocate);
            actions.Children.Add(remove);
            Grid.SetColumn(actions, 5);
            grid.Children.Add(actions);
        }

        row.Child = grid;

        if (!d.IsDead)
        {
            row.MouseLeftButtonUp += (s, e) =>
            {
                d.IsSelected = !d.IsSelected;
                _state.Save();
                RenderDirList();
            };
        }

        // 右键复制路径（含失效目录）
        row.ContextMenu = new ContextMenu();
        var copyItem = new MenuItem { Header = "复制路径" };
        copyItem.Click += (s, e) => TryCopyToClipboard(d.Path);
        row.ContextMenu.Items.Add(copyItem);

        return row;
    }

    private void TryCopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            StatusBar.Text = $"已复制：{text}";
        }
        catch
        {
            // 剪贴板被其他进程占用时偶尔失败，不中断
        }
    }

    // ---------- 目录操作 ----------

    /// <summary>重新扫描所有目录：更新文件数与失效状态</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        _scanning = true;

        StatusBar.Text = "正在刷新目录信息…";
        var btn = sender as Button;
        if (btn != null) btn.IsEnabled = false;

        // 后台扫描，避免大目录卡 UI
        var dirs = _state.Directories.ToList();
        var counts = new int[dirs.Count];
        var deads = new string?[dirs.Count];

        await Task.Run(() =>
        {
            for (int i = 0; i < dirs.Count; i++)
            {
                var d = dirs[i];
                try
                {
                    if (!Directory.Exists(d.Path))
                    {
                        var root = Path.GetPathRoot(d.Path) ?? "";
                        var driveOk = !string.IsNullOrEmpty(root) && Directory.Exists(root);
                        deads[i] = driveOk ? "目录不存在或已改名" : "所在磁盘未挂载";
                        counts[i] = d.FileCount; // 保留旧计数
                    }
                    else
                    {
                        deads[i] = null;
                        counts[i] = WarmEngine.EnumerateFiles(d.Path, CancellationToken.None).Count;
                    }
                }
                catch
                {
                    deads[i] = "无法访问";
                }
            }
        });

        for (int i = 0; i < dirs.Count; i++)
        {
            dirs[i].FileCount = counts[i];
            dirs[i].DeadReason = deads[i];
            if (deads[i] != null) dirs[i].IsSelected = false;
        }

        if (btn != null) btn.IsEnabled = true;
        _scanning = false;

        RenderDirList();
        UpdateStatusBar();
        StatusBar.Text = $"刷新完成 · {DateTime.Now:HH:mm:ss}";
    }

    private bool _scanning;

    /// <summary>根据硬件与当前 CPU 占用给出建议并发数</summary>
    private void Suggest_Click(object sender, RoutedEventArgs e)
    {
        var (suggested, reason) = WarmEngine.SuggestConcurrency();
        ConcurrencySlider.Value = Math.Min(suggested, ConcurrencySlider.Maximum);
        SuggestHint.Text = $"建议 {suggested}：{reason}";
        _state.Concurrency = (int)ConcurrencySlider.Value;
        _state.Save();
    }

    private void AddDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要预热缩略图的目录（自动包含全部子目录）" };
        if (dlg.ShowDialog() != true) return;

        var picked = dlg.FolderName;
        var root = Path.GetPathRoot(picked) ?? "";

        // 仅本地硬盘：拒绝网络路径与可移动磁盘
        if (picked.StartsWith(@"\\"))
        {
            MessageBox.Show("不支持网络路径（NAS）。本工具仅处理本地硬盘。", "无法添加",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            var di = new DriveInfo(root);
            if (di.DriveType != DriveType.Fixed)
            {
                MessageBox.Show($"不支持 {di.DriveType} 类型的磁盘。本工具仅处理本地硬盘。", "无法添加",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        catch { }

        if (_state.Directories.Any(x => x.Path.Equals(picked, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("该目录已在列表中。", "已存在", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _state.Directories.Add(new DirEntry { Path = picked, IsSelected = true });
        _state.Save();
        CheckDirectories();
        RenderDirList();
        UpdateStatusBar();
    }

    private void RemoveDir_Click(object sender, RoutedEventArgs e)
    {
        var targets = _state.Directories.Where(x => x.IsSelected).ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show("请先点击要移除的目录。", "未选择", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var msg = $"将移除 {targets.Count} 个目录。\n\n是否同时删除它们对应的增量记录？\n（不删除则下次重新添加时仍可跳过已处理文件）";
        var r = MessageBox.Show(msg, "确认移除", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return;

        if (r == MessageBoxResult.Yes)
        {
            foreach (var t in targets)
            {
                var prefix = t.Path.TrimEnd('\\').ToLowerInvariant() + "\\";
                var keys = _state.Records.Keys.Where(k => k.StartsWith(prefix)).ToList();
                foreach (var k in keys) _state.Records.TryRemove(k, out _);
            }
        }

        foreach (var t in targets) _state.Directories.Remove(t);
        _state.Save();
        RenderDirList();
        UpdateStatusBar();
    }

    private void RemoveOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not DirEntry d) return;
        _state.Directories.Remove(d);
        _state.Save();
        RenderDirList();
        UpdateStatusBar();
    }

    /// <summary>
    /// 重新定位：目录改名后，把旧记录按 文件名+修改时间+大小 迁移到新路径，
    /// 避免几万文件全部重跑。
    /// </summary>
    private void Relocate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not DirEntry d) return;

        var dlg = new OpenFolderDialog { Title = $"重新定位：{d.Path}" };
        if (dlg.ShowDialog() != true) return;
        var newPath = dlg.FolderName;

        if (!Directory.Exists(newPath))
        {
            MessageBox.Show("所选目录不存在。", "无效目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var oldPrefix = d.Path.TrimEnd('\\').ToLowerInvariant() + "\\";
        var newPrefix = newPath.TrimEnd('\\') + "\\";
        int migrated = 0;

        var oldKeys = _state.Records.Keys.Where(k => k.StartsWith(oldPrefix)).ToList();
        var newFiles = WarmEngine.EnumerateFiles(newPath, CancellationToken.None);

        // 建索引：(文件名|修改时间|大小) -> 旧记录
        var index = new Dictionary<string, FileRecord>();
        foreach (var k in oldKeys)
        {
            var rec = _state.Records[k];
            var name = Path.GetFileName(k);
            index[$"{name}|{rec.Ticks}|{rec.Size}"] = rec;
        }

        foreach (var nf in newFiles)
        {
            try
            {
                var fi = new FileInfo(nf);
                var key = $"{fi.Name}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}";
                if (index.TryGetValue(key, out var rec))
                {
                    _state.Records[nf.ToLowerInvariant()] = rec;
                    migrated++;
                }
            }
            catch { }
        }

        // 迁移完成后清掉旧路径下的记录，避免记录重复膨胀
        foreach (var k in oldKeys)
        {
            var name = Path.GetFileName(k);
            var rec = _state.Records[k];
            var newKey = newPrefix.ToLowerInvariant() + name.ToLowerInvariant();
            if (_state.Records.ContainsKey(newKey)) _state.Records.TryRemove(k, out _);
        }

        d.Path = newPath;
        _state.Save();
        CheckDirectories();
        RenderDirList();
        UpdateStatusBar();

        MessageBox.Show($"已重新定位到：\n{newPath}\n\n成功迁移 {migrated:N0} 个文件的增量记录，这些文件无需重新预热。",
            "重新定位完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------- 预热执行 ----------

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;

        var targets = _state.Directories
            .Where(x => x.IsSelected && !x.IsDead)
            .Select(x => x.Path)
            .ToList();

        if (targets.Count == 0)
        {
            MessageBox.Show("请先点击选择至少一个有效目录（无效目录不可预热）。", "未选择目录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _running = true;
        _paused = false;
        _failures.Clear();
        FailList.Children.Clear();
        _cts = new CancellationTokenSource();

        BtnStart.IsEnabled = false;
        BtnPause.IsEnabled = true;
        BtnAbort.IsEnabled = true;
        BtnPause.Content = "暂停";

        var progress = new Progress<WarmProgress>(p =>
        {
            Prog.Value = p.Percent;
            StatDone.Text = p.Done.ToString("N0");
            StatSkip.Text = p.Skipped.ToString("N0");
            StatFail.Text = p.Failed.ToString("N0");
            StatSpeed.Text = p.Elapsed.TotalSeconds > 0.5
                ? $"{p.FilesPerSecond:F1}/s · {p.Elapsed:mm\\:ss}"
                : "—";
            CurrentFile.Text = p.CurrentFile;
        });

        try
        {
            var result = await _engine.RunAsync(
                targets,
                (int)ConcurrencySlider.Value,
                _state.ThumbnailSize,
                _state,
                progress,
                item => Dispatcher.Invoke(() =>
                {
                    _failures.Add(item);
                    FailBadge.Text = $"（{_failures.Count} 个失败）";
                }),
                _cts.Token);

            // 更新各目录的上次预热时间（仅在正常跑完时才算完整预热）
            bool aborted = _cts.IsCancellationRequested;
            if (!aborted)
            {
                foreach (var d in _state.Directories.Where(x => targets.Contains(x.Path)))
                    d.LastWarmed = DateTime.Now;
            }

            _state.Save();

            var sb = new StringBuilder();
            if (aborted)
            {
                sb.Append("预热已中止。\n\n");
                sb.Append($"已完成 {result.Done:N0} · 跳过 {result.Skipped:N0} · 失败 {result.Failed:N0}\n");
                sb.Append($"耗时 {result.Elapsed:mm\\:ss}\n\n");
                sb.Append("已完成的部分已保留。再次点击「开始预热」会从断点继续（增量跳过）。");
                MessageBox.Show(sb.ToString(), "已中止", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                sb.Append($"预热完成。\n\n完成 {result.Done:N0} · 跳过 {result.Skipped:N0} · 失败 {result.Failed:N0}\n");
                sb.Append($"耗时 {result.Elapsed:mm\\:ss}\n\n");
                sb.Append("现在打开资源管理器进入这些目录，缩略图应直接命中缓存显示。");
                MessageBox.Show(sb.ToString(), "完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户在枚举/预热途中点了中止，属于正常流程，不算错误
            StatusBar.Text = "预热已中止。";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"预热过程中出现未预期的错误：\n{ex.Message}", "出错了",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _running = false;
            BtnStart.IsEnabled = true;
            BtnPause.IsEnabled = false;
            BtnAbort.IsEnabled = false;
            _cts?.Dispose();
            _cts = null;
            CheckDirectories();
            RenderDirList();
            UpdateStatusBar();
            RenderFailList();
        }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (!_running) return;
        _paused = !_paused;
        if (_paused) { _engine.Pause(); BtnPause.Content = "继续"; StatusBar.Text = "已暂停。"; }
        else { _engine.Resume(); BtnPause.Content = "暂停"; StatusBar.Text = "继续中…"; }
    }

    private void Abort_Click(object sender, RoutedEventArgs e)
    {
        if (!_running) return;
        var r = MessageBox.Show("确定中止本次预热？已完成的部分会保留。", "中止确认",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        _engine.Abort();
        _cts?.Cancel();
    }

    private void ConcurrencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ConcurrencyText == null) return;
        ConcurrencyText.Text = ((int)e.NewValue).ToString();
        _state.Concurrency = (int)e.NewValue;
        _state.Save();
    }

    // ---------- 失败列表 ----------

    private void RenderFailList()
    {
        FailList.Children.Clear();
        FailTitle.Text = $"{_failures.Count} 个文件处理失败";

        if (_failures.Count == 0)
        {
            FailList.Children.Add(new TextBlock
            {
                Text = "暂无失败项。",
                Margin = new Thickness(16, 20, 16, 20),
                Foreground = TextSecondary
            });
            return;
        }

        foreach (var f in _failures)
        {
            var row = new Border
            {
                Height = 34,
                BorderBrush = BorderC,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Background = Brushes.White,
                ToolTip = "右键复制路径"
            };
            var g = new Grid { Margin = new Thickness(12, 0, 12, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var p = new TextBlock
            {
                Text = f.Path, FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = f.Path
            };
            Grid.SetColumn(p, 0);
            g.Children.Add(p);

            var r = new TextBlock
            {
                Text = f.Reason, FontSize = 11,
                Margin = new Thickness(14, 0, 0, 0),
                MinWidth = 130,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = f.Reason.Contains("扩展") ? WarnBrush : DangerBrush
            };
            Grid.SetColumn(r, 1);
            g.Children.Add(r);

            row.Child = g;

            // 右键复制路径
            var captured = f;
            row.ContextMenu = new ContextMenu();
            var copyPath = new MenuItem { Header = "复制路径" };
            copyPath.Click += (s, e) => TryCopyToClipboard(captured.Path);
            row.ContextMenu.Items.Add(copyPath);
            var copyReason = new MenuItem { Header = "复制路径 + 原因" };
            copyReason.Click += (s, e) => TryCopyToClipboard($"{captured.Reason}\t{captured.Path}");
            row.ContextMenu.Items.Add(copyReason);

            FailList.Children.Add(row);
        }
    }

    private void CopyAllPaths_Click(object sender, RoutedEventArgs e)
    {
        if (_failures.Count == 0)
        {
            MessageBox.Show("没有可复制的失败项。", "无内容", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var sb = new StringBuilder();
        foreach (var f in _failures)
            sb.AppendLine(f.Path);
        TryCopyToClipboard(sb.ToString().TrimEnd());
    }

    private async void RetryAll_Click(object sender, RoutedEventArgs e)
    {
        if (_failures.Count == 0) return;
        if (_running) { MessageBox.Show("预热进行中，请等待完成后再重试。", "忙", MessageBoxButton.OK, MessageBoxImage.Information); return; }

        var files = _failures.Select(f => f.Path).ToList();
        _failures.Clear();
        FailBadge.Text = "";
        RenderFailList();

        // 以低并发（2）重试这些文件，不重复计入目录记录（ProcessOne 内部会正常写入记录）
        _running = true;
        BtnStart.IsEnabled = false;
        BtnPause.IsEnabled = false;
        BtnAbort.IsEnabled = true;

        var progress = new Progress<WarmProgress>(p =>
        {
            StatDone.Text = p.Done.ToString("N0");
            StatFail.Text = p.Failed.ToString("N0");
            CurrentFile.Text = p.CurrentFile;
        });

        try
        {
            // 复用引擎：直接构造最小引擎调用，不走全量扫描
            var state = _state;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            using var queue = new StaWorkQueue(2);
            int done = 0;
            var stillFailed = new System.Collections.Concurrent.ConcurrentBag<FailureItem>();
            var cts = _cts!;

            // 分批入队 + 任务体检查中止，避免「点了中止还在闷头跑」
            const int batchSize = 8;
            for (int start = 0; start < files.Count; start += batchSize)
            {
                if (cts.IsCancellationRequested) break;
                int end = Math.Min(start + batchSize, files.Count);
                var batch = new List<Task>(end - start);

                for (int i = start; i < end; i++)
                {
                    var f = files[i];
                    batch.Add(queue.EnqueueAsync(() =>
                    {
                        if (cts.IsCancellationRequested) return;

                        var thumb = ShellThumbnail.GetThumbnail(f, state.ThumbnailSize);
                        if (thumb != null)
                        {
                            try
                            {
                                var fi = new FileInfo(f);
                                if (fi.Exists)
                                    state.Records[f.ToLowerInvariant()] = new FileRecord
                                    {
                                        Ticks = fi.LastWriteTimeUtc.Ticks,
                                        Size = fi.Length
                                    };
                            }
                            catch { }
                            Interlocked.Increment(ref done);
                        }
                        else
                        {
                            stillFailed.Add(new FailureItem { Path = f, Reason = WarmEngine.DiagnoseReasonPublic(f) });
                        }
                    }));
                }

                await Task.WhenAll(batch);
            }

            foreach (var f in stillFailed) _failures.Add(f);
            state.Save();

            if (cts.IsCancellationRequested)
            {
                StatusBar.Text = $"重试已中止 · 恢复 {done:N0} · 仍失败 {_failures.Count:N0}";
                MessageBox.Show($"重试已中止。\n\n已恢复 {done:N0} 个 · 仍失败 {_failures.Count:N0} 个",
                    "已中止", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show($"重试完成。\n\n恢复 {done:N0} 个 · 仍失败 {_failures.Count:N0} 个\n耗时 {sw.Elapsed:mm\\:ss}",
                    "重试完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            _running = false;
            BtnStart.IsEnabled = true;
            BtnAbort.IsEnabled = false;
            RenderFailList();
            FailBadge.Text = _failures.Count > 0 ? $"（{_failures.Count} 个失败）" : "";
        }
    }

    private void ExportFail_Click(object sender, RoutedEventArgs e)
    {
        if (_failures.Count == 0)
        {
            MessageBox.Show("没有可导出的失败项。", "无内容", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Filter = "文本文件|*.txt",
            FileName = $"ThumbWarm_失败清单_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (dlg.ShowDialog() != true) return;

        var sb = new StringBuilder();
        sb.AppendLine($"缩略图预热器 失败清单  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"共 {_failures.Count} 项");
        sb.AppendLine(new string('-', 80));
        foreach (var f in _failures)
            sb.AppendLine($"{f.Reason}\t{f.Path}");

        File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
        MessageBox.Show("已导出。", "完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ClearFail_Click(object sender, RoutedEventArgs e)
    {
        _failures.Clear();
        FailBadge.Text = "";
        RenderFailList();
    }

    // ---------- 辅助 ----------

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderDirList();

    /// <summary>检测 HEIC / RAW 解码扩展是否已安装</summary>
    private void DetectExtensions()
    {
        bool heic = CheckExtension("HEIF", "Microsoft.HEIFImageExtension") ||
                    CheckExtension("HEVC", "Microsoft.HEVCVideoExtension");
        bool raw = CheckExtension("RAW", "Microsoft.RawImageExtension");
        _hasHeic = heic;
        _hasRaw = raw;
    }

    private bool _hasHeic;
    private bool _hasRaw;

    private static bool CheckExtension(string _, string packageName)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(
                @"Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (key == null) return false;
            return key.GetSubKeyNames().Any(n => n.Contains(packageName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private void UpdateStatusBar()
    {
        var dead = _state.Directories.Count(x => x.IsDead);
        var parts = new List<string>
        {
            $"HEIC 扩展：{(_hasHeic ? "已安装" : "未检测到")}",
            $"RAW 扩展：{(_hasRaw ? "已安装" : "未检测到")}",
            $"增量记录：{_state.Records.Count:N0} 项"
        };
        if (dead > 0) parts.Add($"{dead} 个目录失效，需重新定位");
        if (_state.Directories.Count >= VisibleRowsTarget + 2)
            parts.Add("目录较多，可滚动查看或使用搜索框筛选");
        StatusBar.Text = string.Join("  ·  ", parts);
    }
}
