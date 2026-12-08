using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Win11Toolbox.Core;

namespace Win11Toolbox.UI;

/// <summary>
/// 代码构建 UI 的小工具集。全部用代码而不是 XAML：
/// 页面元素高度动态（档位条、列表行、统计），模板化收益低、调试成本高。
///
/// 扩展提示：新增页面时优先复用 V/H/Text/Btn/Card/Tag/Switch 这几个原语，
/// 新样式统一加在 Theme.cs，不要在页面里写死颜色。
/// </summary>
public static class Ui
{
    public static T Res<T>(this T el, DependencyProperty prop, string key) where T : DependencyObject
    {
        if (el is FrameworkElement fe) fe.SetResourceReference(prop, key);
        return el;
    }

    public static TextBlock Text(string text, double size = 13, string color = "Text",
        FontWeight? weight = null, bool wrap = false)
    {
        var t = new TextBlock
        {
            Text = text,
            FontSize = size,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (weight.HasValue) t.FontWeight = weight.Value;
        t.SetResourceReference(TextBlock.ForegroundProperty, color);
        return t;
    }

    public static TextBlock Sub(string text, double size = 11.5)
        => Text(text, size, "Text3", null, true);

    /// <summary>
    /// 可选中的只读文本（v1.8）。
    ///
    /// TextBlock 选不了字，说明里一旦有包全名、安装路径、Remove-AppxPackage 命令，
    /// 用户只能对着屏幕手抄。这里用只读 TextBox 顶替：
    ///   · 显式给一个空 Style —— WPF 的隐式样式在 Style 为 null 时才会套用，
    ///     而全局 TextBox 样式的模板把边框厚度写死成 1，属性改了也不消失；
    ///   · 背景透明、边框 0、无内边距，视觉上与普通说明文字一致；
    ///   · 自动换行 + 高度随内容（超过 maxHeight 才出滚动条）。
    /// </summary>
    public static TextBox SelectableText(string text, double size = 12.5, string color = "Text2",
        double maxHeight = double.PositiveInfinity)
    {
        // 模板必须自己给：只把 Style 置空的话 TextBox 拿不到 PART_ContentHost，
        // 量出来的高度是 0（自检实测 —— 弹窗里会变成一片空白）。
        var tpl = new ControlTemplate(typeof(TextBox));
        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        sv.Name = "PART_ContentHost";   // 必须用 FrameworkElementFactory.Name，SetValue(NameProperty) 不进 NameScope
        sv.SetValue(ScrollViewer.FocusableProperty, false);
        sv.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        sv.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        tpl.VisualTree = sv;

        var tb = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = size,
            IsTabStop = false,
            Style = new Style(typeof(TextBox)),
            Template = tpl,
            MaxHeight = maxHeight
        };
        tb.SetResourceReference(TextBox.ForegroundProperty, color);
        return tb;
    }

    public static TextBlock Glyph(string code, double size = 14, string color = "Text2")
    {
        var t = new TextBlock
        {
            Text = code,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, color);
        return t;
    }

    public static StackPanel V(double gap = 0)
        => new GapPanel { Orientation = Orientation.Vertical, Gap = gap };

    public static StackPanel H(double gap = 0)
        => new GapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Gap = gap };

    /// <summary>自动维护间距的 StackPanel：子元素增删时重算外边距，避免手工堆 Margin。</summary>
    public sealed class GapPanel : StackPanel
    {
        public double Gap { get; set; }

        protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
        {
            base.OnVisualChildrenChanged(visualAdded, visualRemoved);
            ApplyGap();
        }

        private void ApplyGap()
        {
            for (int i = 0; i < Children.Count; i++)
            {
                if (Children[i] is not FrameworkElement fe) continue;
                var m = fe.Margin;
                fe.Margin = Orientation == Orientation.Vertical
                    ? new Thickness(m.Left, i == 0 ? m.Top : Gap, m.Right, m.Bottom)
                    : new Thickness(i == 0 ? m.Left : Gap, m.Top, m.Right, m.Bottom);
            }
        }
    }

    public static Border Card(UIElement? child, Thickness? pad = null, string bg = "Surface",
        double radius = 8, string? border = "Line")
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Padding = pad ?? new Thickness(0)
        };
        b.SetResourceReference(Border.BackgroundProperty, bg);
        if (border != null) b.SetResourceReference(Border.BorderBrushProperty, border);
        b.BorderThickness = border == null ? new Thickness(0) : new Thickness(1);
        if (child != null) b.Child = child;
        return b;
    }

    public static Button Btn(string text, Action onClick, string style = "Btn", double? width = null)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.Resources[style] };
        if (width.HasValue) b.Width = width.Value;
        b.Click += (_, _) =>
        {
            try { onClick(); }
            catch (Exception ex)
            {
                Log.Error("ui.button", text, "按钮回调", ex);
                Dialog.Info("操作失败", ex.Message);
            }
        };
        return b;
    }

    public static Button IconButton(string glyph, Action onClick, string tip = "", double size = 32,
        double glyphSize = 14)
    {
        var b = Btn("", onClick, "IconBtn");
        b.Content = Glyph(glyph, glyphSize);
        b.Width = size;
        b.Height = size;
        if (tip.Length > 0) b.ToolTip = tip;
        return b;
    }

    /// <summary>
    /// 应用 logo（PNG 资源）。界面里用位图而不是字体图标，
    /// 保证任务栏、标题栏、帮助文档里看到的是同一个图形。
    /// </summary>
    public static Image Logo(double size = 16)
    {
        var img = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        try
        {
            var src = new BitmapImage();
            src.BeginInit();
            src.UriSource = new Uri("pack://application:,,,/Assets/mark128.png", UriKind.Absolute);
            src.CacheOption = BitmapCacheOption.OnLoad;
            src.EndInit();
            src.Freeze();
            img.Source = src;
        }
        catch (Exception ex)
        {
            Log.Error("ui.logo", "加载", "Assets/mark128.png", ex);
        }
        return img;
    }

    public static Border Tag(string text, string color = "Text3", string? bg = null)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = Text(text, 11, color)
        };
        if (bg != null) b.SetResourceReference(Border.BackgroundProperty, bg);
        return b;
    }

    /// <summary>开关：一个自绘 Border + 圆点，点击回调。拖动/键盘不做，保持简单。</summary>
    public static FrameworkElement Switch(bool value, Action<bool> changed, bool enabled = true)
    {
        bool state = value;

        var track = new Border
        {
            Width = 38,
            Height = 21,
            CornerRadius = new CornerRadius(11),
            Cursor = System.Windows.Input.Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        var knob = new Border
        {
            Width = 15,
            Height = 15,
            CornerRadius = new CornerRadius(8),
            Background = Theme.Get("White"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0)
        };
        track.Child = knob;

        void Render()
        {
            track.Background = Theme.Get(state ? "Accent" : "Surface3");
            knob.HorizontalAlignment = state ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            knob.Margin = state ? new Thickness(0, 0, 3, 0) : new Thickness(3, 0, 0, 0);
        }
        Render();

        if (!enabled)
        {
            // 由系统策略/安装程序决定的状态，这里点了也改不动 ——
            // 与其让它看起来可点然后「点了没反应」，不如明确置灰。
            track.Opacity = 0.45;
            track.Cursor = System.Windows.Input.Cursors.Arrow;
            return track;
        }

        track.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            state = !state;
            Render();
            changed(state);
        };

        return track;
    }

    /// <summary>
    /// 整行悬浮高亮。列表行的按钮在右端、描述在左端，中间隔得远时容易「串行」——
    /// 鼠标在哪一行，那一行整条底色变亮，就能确认按钮属于哪一行。所有列表行都应套用。
    /// </summary>
    public static Border HoverRow(this Border row, string key = "HoverRow")
    {
        row.Background = System.Windows.Media.Brushes.Transparent;
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, key);
        row.MouseLeave += (_, _) => row.Background = System.Windows.Media.Brushes.Transparent;
        return row;
    }

    /// <summary>
    /// 可折叠分组（标题行 + 内容）。用于「系统占用」这类默认不该占屏幕的区块：
    /// 折叠只隐藏内容，不销毁控件，展开时保持原状态。
    /// </summary>
    public static Border Fold(string title, string meta, UIElement content, bool expanded,
        Action<bool>? onToggle = null)
    {
        var arrow = Glyph(expanded ? "\uE70D" : "\uE76C", 10, "Text3");
        var head = H(8);
        head.Children.Add(arrow);
        head.Children.Add(Text(title, 13, "Text", FontWeights.SemiBold));
        if (meta.Length > 0) head.Children.Add(Text(meta, 11.5, "Text3"));

        content.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

        var headBorder = new Border
        {
            Padding = new Thickness(14, 9, 14, 9),
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = head
        };
        headBorder.HoverRow("Hover2");
        headBorder.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            expanded = !expanded;
            content.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            arrow.Text = expanded ? "\uE70D" : "\uE76C";
            onToggle?.Invoke(expanded);
        };

        var stack = V(0);
        stack.Children.Add(headBorder);
        stack.Children.Add(content);

        var card = Card(stack, new Thickness(0), "Surface", 8, "Line");
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    public static FrameworkElement Divider(double top = 0, double bottom = 0)
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, top, 0, bottom) };
        b.SetResourceReference(Border.BackgroundProperty, "Line");
        return b;
    }

    public static FrameworkElement Spacer() => new Border { Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Stretch };

    /// <summary>页面容器：外边距与交互稿一致（18 30 28），整页滚动。</summary>
    public static StackPanel Page(double top = 18)
        => new() { Orientation = Orientation.Vertical, Margin = new Thickness(30, top, 30, 28) };

    public static Grid PageHead(string title, string desc, FrameworkElement? right = null)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = V(3);
        left.Children.Add(Text(title, 21, "Text", FontWeights.SemiBold));
        if (desc.Length > 0) left.Children.Add(Text(desc, 12.5, "Text2", null, true));
        g.Children.Add(left);

        if (right != null)
        {
            Grid.SetColumn(right, 1);
            right.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(right);
        }
        return g;
    }

    public static FrameworkElement GroupHeader(string title, string right = "")
    {
        var g = new Grid { Margin = new Thickness(0, 14, 0, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(Text(title, 13, "Text", FontWeights.SemiBold));
        if (right.Length > 0)
        {
            var t = Text(right, 11.5, "Text3");
            Grid.SetColumn(t, 1);
            g.Children.Add(t);
        }
        return g;
    }

    public static ScrollViewer Scroll(UIElement content)
    {
        var sv = new ScrollViewer { Content = content };
        Theme.StyleScroll(sv);
        return sv;
    }

    public static ScrollViewer ScrollInGrid(UIElement content, double minHeightZero = 0)
    {
        var sv = Scroll(content);
        sv.MinHeight = minHeightZero;
        return sv;
    }

    public static TextBox Input(string text = "", string placeholder = "", double? width = null)
    {
        var tb = new TextBox
        {
            Text = text,
            Style = (Style)Application.Current.Resources["Input"],
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (width.HasValue) tb.Width = width.Value;
        if (placeholder.Length > 0) tb.ToolTip = placeholder;
        return tb;
    }

    /// <summary>带占位提示的搜索框（WPF TextBox 没有原生 placeholder，用叠加文本实现）。</summary>
    public static FrameworkElement Search(string placeholder, double width, Action<string> onChanged, string initial = "")
        => SearchBox(placeholder, width, onChanged, initial).root;

    /// <summary>
    /// 同 Search，但把内部 TextBox 一并交出来 ——
    /// 页面不整体重建的模块（热键、缩略图）需要它来在「重新进入页面」时清空输入痕迹。
    ///
    /// initial 参数是 v0.4 补的一个坑：页面重建（切子标签、切筛选、重新扫描）时，
    /// 输入框是新造的空白控件，但模块里的 _search 还留着上次的关键词 ——
    /// 于是「框里没字、列表却被过滤」，用户以为内容丢了。凡是重建 UI 的地方
    /// 都必须把当前 _search 回填进来，让视图与状态永远一致。
    /// </summary>
    public static (FrameworkElement root, TextBox box) SearchBox(string placeholder, double width, Action<string> onChanged,
        string initial = "")
    {
        var tb = Input(initial, placeholder, width);
        var ph = Text(placeholder, 12.5, "Text3");
        ph.Margin = new Thickness(10, 0, 0, 0);
        ph.VerticalAlignment = VerticalAlignment.Center;
        ph.IsHitTestVisible = false;
        // 有初始值时占位文字必须先收起来，否则会和用户上次输入的关键词叠在一起
        ph.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        tb.TextChanged += (_, _) =>
        {
            ph.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            onChanged(tb.Text.Trim());
        };

        var grid = new Grid { Width = width, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(tb);
        grid.Children.Add(ph);
        return (grid, tb);
    }

    public static FrameworkElement Empty(string text)
    {
        var sp = V(6) as StackPanel;
        sp.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Margin = new Thickness(0, 40, 0, 40);
        sp.Children.Add(Glyph("\uE7C3", 26, "Text3"));
        sp.Children.Add(Text(text, 12.5, "Text3"));
        return sp;
    }

    public static FrameworkElement Row2(string left, string right, string leftColor = "Text", string rightColor = "Text3")
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var l = Text(left, 12.5, leftColor, null, true);
        l.Margin = new Thickness(0, 0, 12, 0);
        g.Children.Add(l);
        var r = Text(right, 11.5, rightColor);
        Grid.SetColumn(r, 1);
        g.Children.Add(r);
        return g;
    }

    /// <summary>链式设置外边距，省掉一行赋值。</summary>
    public static T WithMargin<T>(this T el, double left, double top, double right, double bottom)
        where T : FrameworkElement
    {
        el.Margin = new Thickness(left, top, right, bottom);
        return el;
    }
}
