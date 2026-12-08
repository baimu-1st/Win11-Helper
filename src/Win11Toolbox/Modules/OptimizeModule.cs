using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>
/// 系统优化页：置顶「点击执行」两个一次性动作，其后是 22 个档位项。
/// 每行档位条最左格恒为系统默认，顺序不可调换；选中格即写入该档的值。
/// </summary>
public sealed class OptimizeModule : ModuleBase
{
    private ScrollViewer? _root;
    private StackPanel? _page;

    public override string Id => "optimize";
    public override string Title => "系统优化";
    public override string Desc => "重装后要手动点一遍的设置，按档位一次配好";
    public override string Glyph => "\uE9D9";
    public override bool NeedsElevation => true;

    public override string Stat => $"偏离默认 {OptimizeService.DeviatedCount()} / {OptimizeCatalog.Items.Count} 项";

    public override IEnumerable<NavAction> NavActions => new[]
    {
        new NavAction("全部回到系统默认", RevertAll)
    };

    protected override FrameworkElement CreateView()
    {
        _page = Ui.Page();
        _root = Ui.Scroll(_page);
        Render();
        return _root;
    }

    public override void OnEnter() => Render();

    public override void Refresh() => Render();

    /// <summary>每次进入回到初始展示：滚回顶部（本页没有搜索/筛选，只有滚动位置会残留）。</summary>
    public override void ResetOnEnter() => _root?.ScrollToTop();

    private void Render()
    {
        if (_page == null) return;
        double offset = _root?.VerticalOffset ?? 0;

        _page.Children.Clear();

        var headRight = Ui.H(8);
        var deviated = OptimizeService.DeviatedCount();
        var unmatched = OptimizeService.UnmatchedCount();
        var statText = $"偏离默认 {deviated} / {OptimizeCatalog.Items.Count} 项";
        if (unmatched > 0) statText += $" · {unmatched} 项不匹配档位";
        headRight.Children.Add(Ui.Text(statText, 12.5, "Text2"));
        // v0.3：移除「按我的偏好设好」—— 一键批量改 22 项系统设置，用户点之前无法逐项确认，
        // 与「一格一格点、点哪格改哪格」的定位冲突。要批量回退仍可用导航栏的「全部回到系统默认」。
        _page.Children.Add(Ui.PageHead("系统优化",
            "每一行最左一格是 Windows 出厂默认值，往右是其它档位；点哪一格就写哪一格的值。", headRight));

        _page.Children.Add(BuildActions());

        foreach (var group in OptimizeCatalog.Groups)
        {
            var items = OptimizeCatalog.Items.Where(i => i.Group == group.id).ToList();
            var dev = items.Count(i => i.Detect() > 0);
            var odd = items.Count(i => i.Detect() == -1);
            _page.Children.Add(Ui.GroupHeader(group.name,
                odd > 0 ? $"{items.Count} 项 · 偏离默认 {dev} · 不匹配档位 {odd}" : $"{items.Count} 项 · 偏离默认 {dev}"));

            var rows = Ui.V(0);
            foreach (var item in items) rows.Children.Add(BuildRow(item));

            var card = Ui.Card(rows, new Thickness(0), "Surface", 8, "Line");
            _page.Children.Add(card);
        }

        var note = Ui.Text("未公开的隐藏调优项（任务栏图标大小、合并方式、开始菜单布局）改注册表无效，本页不提供。", 11.5, "Text3", null, true);
        note.Margin = new Thickness(2, 16, 0, 0);
        _page.Children.Add(note);

        if (_root != null && offset > 0)
            _root.Dispatcher.BeginInvoke(new Action(() => _root.ScrollToVerticalOffset(offset)));
    }

    private FrameworkElement BuildActions()
    {
        var rows = Ui.V(0);

        rows.Children.Add(ActionRow(
            "解除所有固定到任务栏的项目",
            "清空任务栏固定项目录，执行前整目录备份到 data\\taskbar-backup\\。不会自动钉回来。",
            "执行", UnpinTaskbar));

        rows.Children.Add(ActionRow(
            "重启资源管理器",
            "任务栏、桌面、开始菜单闪一下，1~2 秒恢复；已打开的文件夹窗口会关闭。",
            "执行", () =>
            {
                Sys.RestartExplorer();
                Status.Set("已重启资源管理器，1~2 秒内恢复");
            }));

        var header = Ui.GroupHeader("点击执行", "2 个动作 · 执行完即结束，不留状态");
        var box = Ui.V(0);
        box.Children.Add(header);
        box.Children.Add(Ui.Card(rows, new Thickness(0), "Surface", 8, "Line"));

        var wrap = Ui.V(0);
        wrap.Children.Add(box);
        return wrap;
    }

    /// <summary>
    /// 一次性动作行。两个动作统一用中性按钮（Btn）：
    /// 危险与否由确认框表达，按钮样式不一致会让同一区块看起来像两种不同优先级的东西。
    /// </summary>
    private FrameworkElement ActionRow(string title, string desc, string buttonText, Action act)
    {
        var g = new Grid { Margin = new Thickness(14, 10, 14, 10) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);
        text.Children.Add(Ui.Text(title, 13, "Text"));
        text.Children.Add(Ui.Text(desc, 11.5, "Text3", null, true));
        g.Children.Add(text);

        var btn = Ui.Btn(buttonText, act, "Btn");
        btn.MinWidth = 64;
        Grid.SetColumn(btn, 1);
        btn.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(btn);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }

    private FrameworkElement BuildRow(OptItem item)
    {
        int cur = item.Detect();

        var g = new Grid { Margin = new Thickness(16, 9, 16, 9) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(3);
        var titleRow = Ui.H(8);
        titleRow.Children.Add(Ui.Text(item.Title, 13, "Text"));
        if (item.Elevated) titleRow.Children.Add(Ui.Tag("需提权", "Amber", "Surface2"));
        if (!item.Enabled) titleRow.Children.Add(Ui.Tag("待确认", "Text3", "Surface2"));

        // 「重启资源管理器」这类项的生效开关就在行内 —— 否则用户只能去设置页找按钮，
        // 或者以为「切了没反应」（v0.4.6 右键菜单风格反馈）。
        if (item.Effect.Contains("重启资源管理器"))
        {
            var restart = Ui.Btn("重启资源管理器", () =>
            {
                Sys.RestartExplorer();
                Status.Set($"{item.Title}：正在重启资源管理器，1~2 秒后恢复");
            }, "BtnMini");
            restart.Margin = new Thickness(6, 0, 0, 0);
            restart.ToolTip = "这一项写入后必须重启资源管理器才生效";
            titleRow.Children.Add(restart);
        }
        text.Children.Add(titleRow);

        var desc = item.Desc + (item.Effect.Length > 0 ? $"　生效：{item.Effect}" : "");
        if (!item.Enabled && item.DisabledHint.Length > 0) desc += "　" + item.DisabledHint;
        text.Children.Add(Ui.Text(desc, 11.5, "Text3", null, true));

        if (cur < 0)
        {
            var mismatch = Ui.Text("当前注册表值不匹配任何档位（可能被手工改过）", 11, "Amber");
            text.Children.Add(mismatch);
        }

        g.Children.Add(text);

        var strip = BuildStrip(item, cur);
        Grid.SetColumn(strip, 1);
        strip.VerticalAlignment = VerticalAlignment.Center;
        strip.Margin = new Thickness(16, 0, 0, 0);
        g.Children.Add(strip);

        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g,
            Opacity = item.Enabled ? 1 : 0.6
        };
        return row.HoverRow();
    }

    private FrameworkElement BuildStrip(OptItem item, int cur)
    {
        var strip = Ui.H(4);

        for (int i = 0; i < item.Tiers.Count; i++)
        {
            var tier = item.Tiers[i];
            int index = i;
            bool selected = i == cur;

            var label = Ui.Text(tier.Label, 12, selected ? "OnAccent" : "Text2");
            var cell = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 4, 10, 4),
                BorderThickness = new Thickness(1),
                Background = Theme.Get(selected ? "Accent" : "Surface2"),
                BorderBrush = Theme.Get(selected ? "Accent" : "Line"),
                Child = label,
                Cursor = item.Enabled ? Cursors.Hand : Cursors.Arrow
            };

            if (i == 0) cell.ToolTip = "系统默认值";
            if (tier.Risky) cell.ToolTip = (cell.ToolTip == null ? "" : cell.ToolTip + "　") + "高危档，切换前会二次确认";

            if (item.Enabled && !selected)
            {
                cell.MouseEnter += (_, _) => cell.Background = Theme.Get("Hover2");
                cell.MouseLeave += (_, _) => cell.Background = Theme.Get("Surface2");
                cell.MouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    OnTierClick(item, index);
                };
            }

            strip.Children.Add(cell);
        }

        return strip;
    }

    private void OnTierClick(OptItem item, int index)
    {
        var needRestart = item.Effect.Contains("重启资源管理器");
        var current = item.Detect();

        // 已经是这一档还要点 —— 绝大多数情况是「菜单没变」。
        // 注册表早写对了，缺的是重启记录器：explorer 会缓存菜单处理器，不重启永远是旧菜单。
        // v0.4.6 反馈「切回 Win11 成功、再切 Win10 失效」就是这个（当时默认不自动重启）。
        if (current == index)
        {
            if (needRestart)
            {
                var again = Dialog.Confirm(
                    $"当前已是「{item.Tiers[index].Label}」",
                    "如果右键菜单看起来没变，通常是资源管理器还没重启 —— 它会缓存菜单处理器，不重启就一直是旧样式。",
                    "重启资源管理器", false);
                if (again)
                {
                    Sys.RestartExplorer();
                    Status.Set("已重启资源管理器，1~2 秒后恢复，再看右键菜单");
                }
            }
            return;
        }

        var tier = item.Tiers[index];
        if (tier.Risky)
        {
            var ok = Dialog.Confirm($"切换到「{tier.Label}」",
                $"{item.Title}：{tier.Label}", "仍然切换", true, tier.RiskHint);
            if (!ok)
            {
                Log.Info("opt.risk-cancel", item.Id, $"取消切换到档位 {index}", "cancelled");
                return;
            }
        }

        var result = OptimizeService.Apply(item, index);
        if (!result.Ok)
        {
            Dialog.Info("未生效", result.Message, "档位保持原样，没有留下「看起来选了其实没写进去」的状态。");
            Render();
            return;
        }

        Status.Set($"{item.Title}：已切到「{tier.Label}」");
        Log.Info("opt.ui", item.Id, $"点击档位 {index}（{tier.Label}）", "ok");

        // 商店应用安装位置：切档成功必须把「已装的不搬」说清楚，否则用户会以为点完就搬过去了
        if (item.Id == "appxRoot" && index == 1)
        {
            Dialog.Info("默认位置已切到 D 盘",
                "之后新装的 Microsoft Store 应用会保存到 D:\\WindowsApps。",
                "已经装好的应用不会自动搬过去：到「设置 → 应用 → 已安装的应用 → 某个应用 → 高级选项 → 移动」逐个移动。"
                + "如果新装应用报错（0x80073CF9 之类），回到这里点一次「C 盘（默认）」即可恢复，再走系统设置页重新切换。");
        }

        if (needRestart)
        {
            if (AppConfig.I.Optimize.AutoRestartExplorer)
            {
                Sys.RestartExplorer();
                Status.Set($"{item.Title}：已切到「{tier.Label}」，正在重启资源管理器");
            }
            else
            {
                // 关掉自动重启就得说清楚，不能让人对着没变化的菜单猜是"切失败了"
                var now = Dialog.Confirm("已经写入，还差重启",
                    $"「{item.Title}」已切到「{tier.Label}」。这一项必须重启资源管理器才会生效，现在重启吗？",
                    "重启资源管理器", false);
                if (now) Sys.RestartExplorer();
                else Status.Set($"{item.Title}：已写入，重启资源管理器后生效");
            }
        }

        Render();
        Nav.Window?.RefreshChrome();
    }

    private void RevertAll()
    {
        var count = AppConfig.I.Optimize.Originals.Count;
        if (count == 0)
        {
            Dialog.Info("无需回退", "本程序还没有改过任何项。手工改过的设置不会被这里覆盖。");
            return;
        }

        if (!Dialog.Confirm("全部回到系统默认",
                $"只还原本程序改过的 {count} 项，回到第一次修改前的值；手工改过、本程序没碰的项不受影响。", "回退"))
            return;

        var (ok, failed, failures) = OptimizeService.RevertAll();
        Render();
        Nav.Window?.RefreshChrome();

        if (failed == 0)
            Dialog.Info("已回退", $"已还原 {ok} 项。需重启资源管理器的项请到「点击执行」里点一次。");
        else
            Dialog.Info("部分失败", $"成功 {ok} 项，失败 {failed} 项。", string.Join(Sys.NewLine, failures.Take(6)));
    }

    private void UnpinTaskbar()
    {
        var ok = Dialog.Confirm("解除所有固定到任务栏的项目",
            "会清空任务栏固定项目录里的全部快捷方式。执行前会整目录备份到 data\\taskbar-backup\\，需要时可以手工拷回。",
            "解除固定", true, "清空后不会自动钉回来；还需要再点「重启资源管理器」才会看到任务栏清空。");
        if (!ok) return;

        var (count, message) = Sys.UnpinAllTaskbar();
        Status.Set($"已解除 {count} 个固定项");
        Dialog.Info("已解除", message);
        Nav.Window?.RefreshChrome();
    }

    protected override FrameworkElement CreateSettingsView()
    {
        var page = Ui.Page();
        page.Children.Add(Ui.PageHead("系统优化 设置", "只影响本程序的行为，不改系统。"));

        var box = Ui.V(0);
        box.Children.Add(SettingsRow("改动前自动快照", "每次写入前先存一份快照，可在右键菜单的版本页恢复。",
            () => AppConfig.I.Optimize.AutoSnapshot, v => { AppConfig.I.Optimize.AutoSnapshot = v; AppConfig.I.Save(); }));
        box.Children.Add(SettingsRow("应用后自动重启资源管理器", "默认关闭。连点多项会反复闪屏，建议改完统一到「点击执行」点一次。",
            () => AppConfig.I.Optimize.AutoRestartExplorer, v => { AppConfig.I.Optimize.AutoRestartExplorer = v; AppConfig.I.Save(); }));
        page.Children.Add(Ui.Card(box, new Thickness(0), "Surface", 8, "Line"));

        page.Children.Add(Ui.Text("本程序全程 asInvoker，只有写 HKLM / netsh 的 7 项会在执行时单独弹 UAC；取消则档位不变。",
            11.5, "Text3", null, true).WithMargin(2, 14, 0, 0));

        return Ui.Scroll(page);
    }

    private static FrameworkElement SettingsRow(string title, string desc, Func<bool> get, Action<bool> set)
    {
        var g = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = Ui.V(2);
        text.Children.Add(Ui.Text(title, 13, "Text"));
        text.Children.Add(Ui.Text(desc, 11.5, "Text3", null, true));
        g.Children.Add(text);

        var sw = Ui.Switch(get(), v => set(v));
        Grid.SetColumn(sw, 1);
        sw.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(sw);

        return new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Theme.Get("RowLine"),
            Child = g
        }.HoverRow();
    }
}
