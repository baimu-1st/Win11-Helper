using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Win11Toolbox.Core;
using Win11Toolbox.Shell;
using Win11Toolbox.UI;

namespace Win11Toolbox.Modules;

/// <summary>首页：功能模块卡片（三列 / 两列自适应）+ 统计。快速启动栏由外壳单独承载（仅首页显示）。</summary>
public sealed class HomeView
{
    private readonly ScrollViewer _root;
    private readonly StackPanel _page = Ui.Page(22);
    private readonly WrapPanel _cards = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _hero = Ui.Text("工具箱", 26, "Text", FontWeights.SemiBold);
    private readonly TextBlock _heroSub = Ui.Text("", 12.5, "Text2", null, true);

    private int _columns = 3;
    private int _dragIndex = -1;
    private Point _dragStart;

    public HomeView()
    {
        _root = Ui.Scroll(_page);
        _root.SizeChanged += (_, _) => Reflow();

        var hero = Ui.H(14);
        hero.Margin = new Thickness(0, 0, 0, 4);
        hero.Children.Add(_hero);
        hero.Children.Add(Ui.Tag("个人自用", "Text3", "Surface2"));
        _page.Children.Add(hero);
        _page.Children.Add(_heroSub);
        _page.Children.Add(new Border { Height = 18 });
        _page.Children.Add(_cards);

        var note = Ui.Text("所有改动都可在日志里追到；写操作前会先留快照。", 11.5, "Text3", null, true);
        note.Margin = new Thickness(0, 22, 0, 0);
        _page.Children.Add(note);

        Refresh();
    }

    public FrameworkElement Root => _root;

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            foreach (var m in ModuleHost.Ordered())
            {
                var s = SafeStat(m);
                if (s.Length > 0) parts.Add($"{m.Title}：{s}");
            }
            return parts.Count == 0 ? "就绪" : string.Join("　·　", parts.Take(3));
        }
    }

    private static string SafeStat(ModuleBase m)
    {
        try { return m.Stat; }
        catch { return ""; }
    }

    public void Refresh()
    {
        // 按注册表实时生成，不再硬编码：v1.3 加了模块、v1.6 又加一个，
        // 这行文案每次都漏改，写着「六个」实际有七个，用户一眼就看出不对。
        var mods = ModuleHost.Ordered();
        _heroSub.Text = $"{mods.Count} 个模块：" + string.Join("、", mods.Select(m => m.Title)) + "。";
        RebuildCards();
    }

    private void Reflow()
    {
        var cols = _root.ActualWidth < 980 ? 2 : 3;
        if (cols == _columns && _cards.Children.Count > 0) return;
        _columns = cols;
        RebuildCards();
    }

    private void RebuildCards()
    {
        _cards.Children.Clear();
        double total = Math.Max(600, _root.ActualWidth - 60);
        // 每列右侧留 12 间隙，必须把列数也扣掉，否则第三张卡片会被挤到下一行
        double cardWidth = (total - 12 * _columns) / _columns;
        if (double.IsNaN(cardWidth) || cardWidth < 200) cardWidth = 300;

        var modules = ModuleHost.Ordered();
        for (int i = 0; i < modules.Count; i++)
        {
            var card = BuildCard(modules[i], cardWidth);
            card.Margin = new Thickness(0, 0, 12, 12);
            _cards.Children.Add(card);
        }
    }

    private FrameworkElement BuildCard(ModuleBase m, double width)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 14, 0),
            Child = Ui.Glyph(m.Glyph, 20, "Accent")
        };
        iconBox.SetResourceReference(Border.BackgroundProperty, "Surface3");
        grid.Children.Add(iconBox);

        var text = Ui.V(3);
        text.Children.Add(Ui.Text(m.Title, 14, "Text", FontWeights.SemiBold));
        text.Children.Add(Ui.Text(m.Desc, 12, "Text2", null, true));
        var stat = SafeStat(m);
        if (stat.Length > 0)
        {
            var st = Ui.Text(stat, 11, "Text3");
            st.Margin = new Thickness(0, 4, 0, 0);
            text.Children.Add(st);
        }
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var chevron = Ui.Glyph("\uE76C", 12, "Text3");
        chevron.Opacity = 0;
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(chevron);

        var card = Ui.Card(grid, new Thickness(16, 14, 14, 14), "Surface", 8, "Line");
        card.Width = width;
        card.Cursor = Cursors.Hand;

        card.MouseEnter += (_, _) =>
        {
            card.SetResourceReference(Border.BackgroundProperty, "Surface2");
            card.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
            chevron.Opacity = 1;
        };
        card.MouseLeave += (_, _) =>
        {
            card.SetResourceReference(Border.BackgroundProperty, "Surface");
            card.SetResourceReference(Border.BorderBrushProperty, "Line");
            chevron.Opacity = 0;
        };
        card.MouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this._root);
            _dragIndex = ModuleHost.Ordered().FindIndex(x => x.Id == m.Id);
        };
        card.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragIndex < 0) return;
            var p = e.GetPosition(this._root);
            if (Math.Abs(p.X - _dragStart.X) < 6 && Math.Abs(p.Y - _dragStart.Y) < 6) return;

            DragDrop.DoDragDrop(card, new DataObject("mod", m.Id), DragDropEffects.Move);
            _dragIndex = -1;
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            if (_dragIndex >= 0) Nav.Go(m.Id);
            _dragIndex = -1;
        };
        card.AllowDrop = true;
        card.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent("mod")) e.Effects = DragDropEffects.Move;
        };
        card.Drop += (_, e) =>
        {
            if (e.Data.GetData("mod") is not string src || src == m.Id) return;
            var order = ModuleHost.Ordered().Select(x => x.Id).ToList();
            var from = order.IndexOf(src);
            var to = order.IndexOf(m.Id);
            if (from < 0 || to < 0) return;
            order.RemoveAt(from);
            order.Insert(to, src);
            ModuleHost.SaveOrder(order);
            RebuildCards();
            Log.Info("home.reorder", src, "拖动排序模块卡片", $"to={to}");
        };

        return card;
    }

    public void UpdateDockHint() { }
}
