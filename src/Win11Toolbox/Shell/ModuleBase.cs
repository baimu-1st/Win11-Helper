using System.Windows;
using Win11Toolbox.Core;

namespace Win11Toolbox.Shell;

public sealed record NavAction(string Text, Action Handler, bool Primary = false);

/// <summary>
/// 模块契约（需求 2 章）：元数据 + 视图 + 生命周期。
/// 新增模块只需在 ModuleHost.All 里加一行，首页卡片、导航、设置入口都会自动出现。
/// 模块内可用子 Tab，但不得开独立窗口。
/// </summary>
public abstract class ModuleBase
{
    private FrameworkElement? _view;
    private FrameworkElement? _settings;

    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Desc { get; }
    public abstract string Glyph { get; }

    /// <summary>该模块是否存在需要提权的操作（首页卡片与页内标注用）。</summary>
    public virtual bool NeedsElevation => false;

    /// <summary>首页卡片底部统计，实时计算。返回空串则不显示。</summary>
    public virtual string Stat => "";

    public virtual string StatusText => "";

    public virtual IEnumerable<NavAction> NavActions => Array.Empty<NavAction>();

    public FrameworkElement View => _view ??= CreateView();

    public FrameworkElement SettingsView => _settings ??= CreateSettingsView();

    protected abstract FrameworkElement CreateView();

    protected virtual FrameworkElement CreateSettingsView() => SettingsKit.Placeholder(Title);

    public virtual void OnEnter() { }
    public virtual void OnLeave() { }
    public virtual void OnExit() { }

    /// <summary>
    /// 每次「从别处进入本页」时先把页面恢复到初始展示（v0.3 反馈）：
    /// 搜索词、筛选、子标签、折叠、滚动位置都不该被上一次的操作痕迹带进来。
    /// 页面级状态各自清理；持久化数据（勾选、配置）不受影响。
    /// </summary>
    public virtual void ResetOnEnter() { }

    /// <summary>数据变化后刷新首页卡片与状态条（由外壳调用）。</summary>
    public virtual void Refresh() { }
}

/// <summary>模块注册表。顺序以配置中的 order.mod 为准，未列出的按默认顺序追加。</summary>
public static class ModuleHost
{
    /// <summary>
    /// 扩展点 ①：新增模块只改这里——加一行 new XxxModule() 即可，
    /// 首页卡片、导航、齿轮设置入口、状态条都会自动出现（契约见上面的 ModuleBase）。
    /// 约定：模块之间不许互相调用；要用共享状态走 Shell.Status（静态事件通道）；
    /// 任何写系统的动作都要先 SnapshotEngine.Capture 再写（不变量 9）。
    /// </summary>
    public static readonly List<ModuleBase> All = new()
    {
        new Modules.HotkeyModule(),
        new Modules.ContextMenuModule(),
        new Modules.ThumbnailModule(),
        new Modules.DefaultAppModule(),
        new Modules.OptimizeModule(),
        new Modules.SoftwareModule(),
        new Modules.InstallerModule(),
        new Modules.EnvironmentModule()
    };

    public static ModuleBase? Get(string id)
        => All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    public static List<ModuleBase> Ordered()
    {
        var order = AppConfig.I.Order.Mod;
        var result = new List<ModuleBase>();
        foreach (var id in order)
        {
            var m = Get(id);
            if (m != null && !result.Contains(m)) result.Add(m);
        }
        foreach (var m in All)
            if (!result.Contains(m)) result.Add(m);
        return result;
    }

    public static void SaveOrder(IEnumerable<string> ids)
    {
        AppConfig.I.Order.Mod = ids.ToList();
        AppConfig.I.Save();
    }
}

/// <summary>底部状态条文本通道。</summary>
public static class Status
{
    public static event Action<string>? Changed;
    private static string _text = "";

    public static string Text => _text;

    public static void Set(string text)
    {
        _text = text ?? "";
        Changed?.Invoke(_text);
    }
}

/// <summary>页面导航入口，模块内部跳转用（如环境变量磁贴、PATH 行跳转）。</summary>
public static class Nav
{
    public static MainWindow? Window { get; set; }
    public static void Go(string page) => Window?.Navigate(page);
    public static void GoModuleSettings(string moduleId) => Window?.Navigate(moduleId + "/settings");
}

/// <summary>模块设置页的通用小件（后续每个模块按需替换成真实控件）。</summary>
public static class SettingsKit
{
    public static FrameworkElement Placeholder(string title)
    {
        var page = UI.Ui.Page();
        page.Children.Add(UI.Ui.PageHead(title + " 设置", "该模块暂无可调项。"));
        page.Children.Add(UI.Ui.Empty("暂无可配置项"));
        return UI.Ui.Scroll(page);
    }
}
