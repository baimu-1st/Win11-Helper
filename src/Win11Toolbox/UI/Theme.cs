using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Win11Toolbox.Core;

namespace Win11Toolbox.UI;

/// <summary>
/// 设计令牌与控件样式。配色取自交互稿 v2.15 的 CSS 变量。
///
/// 主题切换采用「改画笔颜色」而不是重建界面：所有元素通过 DynamicResource 引用同一批
/// SolidColorBrush 实例，切换时只改 Color，界面即时生效且不丢状态。
/// </summary>
public static class Theme
{
    public static bool IsDark { get; private set; } = true;

    private sealed class Token
    {
        public required SolidColorBrush Brush;
        public required Color Dark;
        public required Color Light;
    }

    private static readonly Dictionary<string, Token> Tokens = new();

    public static SolidColorBrush Get(string key)
        => Tokens.TryGetValue(key, out var t) ? t.Brush : Brushes.Magenta;

    private static void Def(string key, string dark, string light)
    {
        // 不要 Freeze：主题切换靠原地修改同一个画笔的 Color，
        // 所有 DynamicResource / 直接引用都会同步更新。
        Tokens[key] = new Token
        {
            Brush = new SolidColorBrush(Parse(dark)),
            Dark = Parse(dark),
            Light = Parse(light)
        };
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public static void Install(Application app)
    {
        Def("BgPage", "#111111", "#E9E9E9");
        Def("Bg", "#1B1B1B", "#F3F3F3");
        Def("Surface", "#262626", "#FFFFFF");
        Def("Surface2", "#2E2E2E", "#F7F7F7");
        Def("Surface3", "#363636", "#ECECEC");
        Def("Line", "#14FFFFFF", "#14000000");
        Def("LineStrong", "#24FFFFFF", "#29000000");
        Def("RowLine", "#0BFFFFFF", "#0E000000");
        Def("Hover1", "#05FFFFFF", "#06000000");
        Def("Hover2", "#12FFFFFF", "#0E000000");
        Def("HoverRow", "#09FFFFFF", "#07000000");
        Def("Text", "#F2F2F2", "#1A1A1A");
        Def("Text2", "#A6A6A6", "#5F5F5F");
        Def("Text3", "#767676", "#8A8A8A");
        Def("Accent", "#60CDFF", "#0067C0");
        Def("AccentDim", "#2460CDFF", "#1A0067C0");
        Def("OnAccent", "#06202E", "#FFFFFF");
        Def("Green", "#6CCB5F", "#0F7B0F");
        Def("Amber", "#FFCF4D", "#9D5D00");
        Def("Red", "#FF8B8B", "#C42B1C");
        Def("RedDim", "#1AFF8B8B", "#14C42B1C");
        Def("ModalBg", "#2B2B2B", "#FFFFFF");
        Def("SelBg", "#0E60CDFF", "#0E0067C0");
        Def("ScrollThumb", "#29FFFFFF", "#2E000000");
        Def("White", "#FFFFFF", "#FFFFFF");

        foreach (var kv in Tokens)
            app.Resources[kv.Key] = kv.Value.Brush;

        InstallStyles(app);
        Apply(AppConfig.I.Theme, false);
    }

    public static void Apply(string mode, bool save = true)
    {
        IsDark = ResolveDark(mode);

        foreach (var kv in Tokens)
        {
            var color = IsDark ? kv.Value.Dark : kv.Value.Light;
            if (kv.Value.Brush.Color != color)
                kv.Value.Brush.Color = color;
        }

        if (save)
        {
            AppConfig.I.Theme = mode;
            AppConfig.I.Save();
        }

        Log.Info("theme.apply", mode, "应用主题", IsDark ? "dark" : "light");
    }

    private static bool ResolveDark(string mode)
    {
        if (string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            var v = Reg.ReadInt(Hive.HKCU,
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            return v == 0;
        }
        catch { return true; }
    }

    // ---------------- 样式 ----------------

    private static void InstallStyles(Application app)
    {
        app.Resources["Btn"] = ButtonStyle("Surface2", "Surface3", "Text", "Line", new Thickness(12, 6, 12, 6), 12.5, 6);
        app.Resources["BtnPrimary"] = ButtonStyle("Accent", "Accent", "OnAccent", null, new Thickness(14, 6, 14, 6), 12.5, 6);
        app.Resources["BtnDanger"] = ButtonStyle(null, null, "Red", "Red", new Thickness(12, 6, 12, 6), 12.5, 6);
        app.Resources["BtnMini"] = ButtonStyle(null, "Hover2", "Text2", "LineStrong", new Thickness(9, 3, 9, 3), 11.5, 5);
        app.Resources["IconBtn"] = ButtonStyle(null, "Hover2", "Text2", null, new Thickness(0), 12, 6, 32, 32);

        app.Resources["Input"] = InputStyle();
        var scroll = ScrollBarStyle();
        app.Resources["Scroller"] = scroll;
        app.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = scroll;
        var check = CheckBoxStyle();
        app.Resources["Check"] = check;
        app.Resources[typeof(CheckBox)] = check;
    }

    private static Style ButtonStyle(string? bg, string? hover, string fg, string? border,
        Thickness pad, double fontSize, double radius, double? width = null, double? height = null)
    {
        var style = new Style(typeof(Button));

        style.Setters.Add(new Setter(Control.PaddingProperty, pad));
        style.Setters.Add(new Setter(Control.FontSizeProperty, fontSize));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Dyn(fg)));
        style.Setters.Add(new Setter(Control.CursorProperty, System.Windows.Input.Cursors.Hand));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        // 必须显式给透明背景：完全不设 Background 会继承系统按钮主题里的白底，
        // 在深色界面上表现为一个个白方块。
        object bgValue = bg != null ? Dyn(bg) : Brushes.Transparent;
        style.Setters.Add(new Setter(Control.BackgroundProperty, bgValue));
        if (border != null) style.Setters.Add(new Setter(Control.BorderBrushProperty, Dyn(border)));
        if (width.HasValue) style.Setters.Add(new Setter(FrameworkElement.WidthProperty, width.Value));
        if (height.HasValue) style.Setters.Add(new Setter(FrameworkElement.HeightProperty, height.Value));

        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        bd.SetBinding(Border.BackgroundProperty, Tpl("Background"));
        bd.SetBinding(Border.BorderBrushProperty, Tpl("BorderBrush"));
        bd.SetValue(Border.BorderThicknessProperty, border == null ? new Thickness(0) : new Thickness(1));
        bd.SetValue(Border.SnapsToDevicePixelsProperty, true);
        bd.SetBinding(Border.PaddingProperty, Tpl("Padding"));

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        // 跟随 HorizontalContentAlignment，否则表头这类需要左对齐的按钮会被强制居中
        cp.SetBinding(ContentPresenter.HorizontalAlignmentProperty, Tpl("HorizontalContentAlignment"));
        cp.SetBinding(ContentPresenter.VerticalAlignmentProperty, Tpl("VerticalContentAlignment"));
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));

        if (hover != null)
        {
            var tr = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            tr.Setters.Add(new Setter(Control.BackgroundProperty, Dyn(hover)));
            if (fg == "Text2") tr.Setters.Add(new Setter(Control.ForegroundProperty, Dyn("Text")));
            style.Triggers.Add(tr);
        }

        var press = new Trigger { Property = Button.IsPressedProperty, Value = true };
        press.Setters.Add(new Setter(Control.OpacityProperty, 0.78));
        style.Triggers.Add(press);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(Control.OpacityProperty, 0.4));
        style.Triggers.Add(disabled);

        style.Seal();
        return style;
    }

    private static Style InputStyle()
    {
        var style = new Style(typeof(TextBox));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Dyn("Bg")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Dyn("Text")));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Dyn("LineStrong")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 12.5));
        style.Setters.Add(new Setter(System.Windows.Controls.Primitives.TextBoxBase.CaretBrushProperty, Dyn("Text")));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));

        var tpl = new ControlTemplate(typeof(TextBox));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        bd.SetBinding(Border.BackgroundProperty, Tpl("Background"));
        bd.SetBinding(Border.BorderBrushProperty, Tpl("BorderBrush"));
        bd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bd.SetValue(Border.SnapsToDevicePixelsProperty, true);

        var sv = new FrameworkElementFactory(typeof(ScrollViewer));
        // 关键：模板部件名必须用 FrameworkElementFactory.Name 赋值。
        // 用 SetValue(ScrollViewer.NameProperty, "PART_ContentHost") 不会注册到模板的 NameScope，
        // TextBoxBase.OnApplyTemplate 里的 GetTemplateChild 拿不到，结果就是「框在、字不见」（本机实测踩过）。
        sv.Name = "PART_ContentHost";
        sv.SetValue(ScrollViewer.FocusableProperty, false);
        sv.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        sv.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        sv.SetBinding(Control.PaddingProperty, Tpl("Padding"));
        bd.AppendChild(sv);
        tpl.VisualTree = bd;
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));

        var focus = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focus.Setters.Add(new Setter(Control.BorderBrushProperty, Dyn("Accent")));
        style.Triggers.Add(focus);
        style.Seal();
        return style;
    }

    private static Style CheckBoxStyle()
    {
        var style = new Style(typeof(CheckBox));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Dyn("Text2")));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 12.5));
        style.Setters.Add(new Setter(Control.CursorProperty, System.Windows.Input.Cursors.Hand));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(Control.FocusVisualStyleProperty, null));

        var tpl = new ControlTemplate(typeof(CheckBox));
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

        var box = new FrameworkElementFactory(typeof(Border));
        box.SetValue(Border.WidthProperty, 15.0);
        box.SetValue(Border.HeightProperty, 15.0);
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        box.SetValue(Border.BorderBrushProperty, Dyn("LineStrong"));
        box.SetValue(Border.BackgroundProperty, Dyn("Surface2"));
        box.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        box.Name = "Box";
        panel.AppendChild(box);

        var mark = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        mark.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 1,5 L 4,8 L 10,1"));
        mark.SetValue(System.Windows.Shapes.Path.StrokeProperty, Dyn("OnAccent"));
        mark.SetValue(System.Windows.Shapes.Path.StrokeThicknessProperty, 1.6);
        mark.SetValue(System.Windows.Shapes.Path.StrokeStartLineCapProperty, PenLineCap.Round);
        mark.SetValue(System.Windows.Shapes.Path.StrokeEndLineCapProperty, PenLineCap.Round);
        mark.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 0, 0));
        mark.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        mark.Name = "Mark";
        box.AppendChild(mark);

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.MarginProperty, new Thickness(7, 0, 0, 0));
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        panel.AppendChild(content);

        // 带 TargetName 的 Setter 只能放在模板触发器里，放 Style.Triggers 会在 Seal 时抛异常
        tpl.VisualTree = panel;
        var tr = new Trigger { Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, Value = true };
        tr.Setters.Add(new Setter(Border.BackgroundProperty, Dyn("Accent"), "Box"));
        tr.Setters.Add(new Setter(Border.BorderBrushProperty, Dyn("Accent"), "Box"));
        tr.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Mark"));
        tpl.Triggers.Add(tr);

        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        style.Seal();
        return style;
    }

    private static Style ScrollBarStyle()
    {
        // Track.Thumb 是 CLR 属性、没有对应的 DependencyProperty，
        // 用 FrameworkElementFactory 设不进去，这里直接用 XAML 解析模板。
        const string xaml = """
<ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                 TargetType="{x:Type ScrollBar}">
  <Grid Width="12" Background="Transparent">
    <Track x:Name="PART_Track" IsDirectionReversed="True">
      <Track.Thumb>
        <Thumb>
          <Thumb.Template>
            <ControlTemplate TargetType="{x:Type Thumb}">
              <Border CornerRadius="3" Margin="3,2,3,2" Background="{DynamicResource ScrollThumb}"/>
            </ControlTemplate>
          </Thumb.Template>
        </Thumb>
      </Track.Thumb>
    </Track>
  </Grid>
</ControlTemplate>
""";

        var tpl = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
        var style = new Style(typeof(System.Windows.Controls.Primitives.ScrollBar));
        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        style.Seal();
        return style;
    }

    private static DynamicResourceExtension Dyn(string key) => new(key);

    private static Binding Tpl(string path) => new(path) { RelativeSource = RelativeSource.TemplatedParent };

    public static void StyleScroll(ScrollViewer sv)
    {
        sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        sv.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        sv.CanContentScroll = false;
        sv.PanningMode = PanningMode.VerticalOnly;
        sv.SetResourceReference(Control.BackgroundProperty, "Bg");
    }
}
