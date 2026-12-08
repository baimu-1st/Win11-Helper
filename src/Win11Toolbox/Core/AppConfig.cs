using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Win11Toolbox.Core;

public sealed class OrderCfg
{
    public List<string> Quick { get; set; } = new()
    {
        "wt", "ps", "defaultapps", "cpl", "netconn", "taskmgr", "services",
        "regedit", "diskmgmt", "devmgmt", "compmgmt", "envvar"
    };

    public List<string> Mod { get; set; } = new()
    {
        "hotkeys", "menu", "thumbs", "default", "optimize", "env"
    };
}

public sealed class HotkeyCfg
{
    public bool ShowUnknown { get; set; } = true;

    /// <summary>「空闲」默认不显示：它不提供可行动的信息。想找可用组合时在设置页打开。</summary>
    public bool ShowFree { get; set; }

    /// <summary>
    /// 捕获时做实测归因（v0.4.2）：真实注入一次该组合键，看谁在前台开了新窗口。
    /// 这是唯一能识别微信/QQ/输入法这类「运行时注册、注册表不写」占用者的手段，
    /// 代价是会真的触发一次该功能，所以给一个开关。
    /// </summary>
    public bool ReplayOnCapture { get; set; } = true;

    public string SortBy { get; set; } = "combo";
}

public sealed class ContextMenuCfg
{
    public bool AutoSnapshot { get; set; } = true;
    public int MaxVersions { get; set; } = 100;
    public string GroupBy { get; set; } = "registry";

    // v1.8 删除了 AutoRestartExplorer：改一项就自动重启资源管理器，
    // 会把用户正在拖文件的窗口、已打开的文件夹一起关掉。旧的配置项读进来会被忽略，
    // 不需要迁移 —— 重启现在由页面上的按钮触发。
}

public sealed class ThumbnailCfg
{
    public string ListMode { get; set; } = "compact";
    public string ConcurrencyMode { get; set; } = "auto";
    public int Concurrency { get; set; }
    public List<string> SelectedDirs { get; set; } = new();
    public List<string> Dirs { get; set; } = new();

    /// <summary>目录 → 「N 项」摘要，上次预热后写入，避免每次进页面全量枚举。</summary>
    public Dictionary<string, string> DirStats { get; set; } = new();
}

public sealed class DefaultAppCfg
{
    public bool AutoCheck { get; set; } = true;
    public string CandidateSort { get; set; } = "name";
    public bool BaselineOnStart { get; set; } = true;
    public bool DriftPrompt { get; set; } = true;
    public bool RecordOwnChanges { get; set; } = true;
    public int MaxChanges { get; set; } = 200;
    public int AttributeWindowHours { get; set; } = 6;

    /// <summary>六族 56 后缀（需求 DP-11）。全部可增删，预置只是省手动录入。</summary>
    public Dictionary<string, List<string>> Families { get; set; } = new()
    {
        ["doc"] = new() { ".pdf", ".docx", ".xlsx", ".pptx", ".txt", ".md" },
        ["media"] = new() { ".jpg", ".png", ".gif", ".webp", ".svg", ".mp4", ".mkv", ".mov", ".prproj", ".aep" },
        ["web"] = new() { ".html", ".htm", ".css", ".scss", ".less", ".js", ".ts" },
        ["arch"] = new() { ".zip", ".rar", ".7z", ".tar", ".iso" },
        ["dev"] = new()
        {
            ".java", ".jar", ".py", ".pyw", ".ipynb", ".go", ".c", ".cpp", ".h", ".hpp",
            ".cs", ".sln", ".csproj", ".vue", ".jsx", ".tsx"
        },
        ["cfg"] = new()
        {
            ".json", ".jsonc", ".yaml", ".yml", ".xml", ".toml", ".ini", ".conf",
            ".sql", ".db", ".sqlite", ".log"
        }
    };
}

public sealed class OptimizeCfg
{
    public bool AutoSnapshot { get; set; } = true;

    /// <summary>
    /// 切档后自动重启资源管理器。
    /// v0.4.7 起默认开：右键菜单风格这类项**必须**重启 explorer 才生效，
    /// 而原来默认 false —— 用户点了档位、界面跳到新档、菜单却纹丝不动（v0.4.6 反馈）。
    /// </summary>
    public bool AutoRestartExplorer { get; set; } = true;
    public bool ShowElevated { get; set; } = true;

    /// <summary>只记「停在第几档」（0 = 系统默认档），不记写入的具体值。</summary>
    public Dictionary<string, int> Levels { get; set; } = new();

    /// <summary>原值快照：每项第一次被本程序改动前的真实值，用于「全部回到系统默认」。</summary>
    public Dictionary<string, string> Originals { get; set; } = new();
}

public sealed class EnvironmentCfg
{
    public bool ShowAttribution { get; set; } = true;
    public bool SkipReferenced { get; set; } = true;
    public int BackupCount { get; set; } = 20;
}

public sealed class WindowCfg
{
    public double Width { get; set; } = 1220;
    public double Height { get; set; } = 800;
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public bool Maximized { get; set; }
}

/// <summary>配置模型（明文形态见需求 11.4）。</summary>
public sealed class AppConfig
{
    public static AppConfig I { get; private set; } = new();

    public int Schema { get; set; } = 1;
    public string Theme { get; set; } = "system";
    public OrderCfg Order { get; set; } = new();
    public HotkeyCfg Hotkey { get; set; } = new();
    public ContextMenuCfg ContextMenu { get; set; } = new();
    public ThumbnailCfg Thumbnail { get; set; } = new();
    public DefaultAppCfg DefaultApp { get; set; } = new();
    public OptimizeCfg Optimize { get; set; } = new();
    public EnvironmentCfg Environment { get; set; } = new();
    public WindowCfg Window { get; set; } = new();

    [JsonIgnore] public string? LoadWarning { get; private set; }
    [JsonIgnore] public bool FirstRun { get; private set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public static AppConfig Load()
    {
        var cfg = new AppConfig();
        var text = SecureStore.LoadText(Paths.Config, out var error);

        if (text == null)
        {
            cfg.FirstRun = !File.Exists(Paths.Config);
            if (error != null)
            {
                cfg.LoadWarning = $"配置文件校验失败（{error}），已加载默认配置，原文件已改名留证";
                Log.Warn("config.load", Paths.Relative(Paths.Config), "加载失败，使用默认配置", "fallback", error);
            }
            I = cfg;
            return cfg;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<AppConfig>(text, JsonOpts);
            if (loaded == null) throw new JsonException("反序列化结果为空");
            Normalize(loaded);
            I = loaded;
            Log.Info("config.load", Paths.Relative(Paths.Config), "加载配置", $"theme={loaded.Theme}");
            return loaded;
        }
        catch (Exception ex)
        {
            cfg.LoadWarning = "配置文件内容无法解析，已加载默认配置：" + ex.Message;
            Log.Error("config.load", Paths.Relative(Paths.Config), "解析失败，使用默认配置", ex);
            I = cfg;
            return cfg;
        }
    }

    /// <summary>修补空集合 / 越界值，避免旧配置或手改配置把 UI 打崩。</summary>
    private static void Normalize(AppConfig c)
    {
        c.Order ??= new OrderCfg();
        c.Order.Quick ??= new List<string>();
        c.Order.Mod ??= new List<string>();
        c.Hotkey ??= new HotkeyCfg();
        c.ContextMenu ??= new ContextMenuCfg();
        c.Thumbnail ??= new ThumbnailCfg();
        c.Thumbnail.Dirs ??= new List<string>();
        c.Thumbnail.SelectedDirs ??= new List<string>();
        c.Thumbnail.DirStats ??= new Dictionary<string, string>();
        c.DefaultApp ??= new DefaultAppCfg();
        c.DefaultApp.Families ??= new DefaultAppCfg().Families;
        c.Optimize ??= new OptimizeCfg();
        c.Optimize.Levels ??= new Dictionary<string, int>();
        c.Optimize.Originals ??= new Dictionary<string, string>();
        c.Environment ??= new EnvironmentCfg();
        c.Window ??= new WindowCfg();

        if (c.ContextMenu.MaxVersions is < 10 or > 500) c.ContextMenu.MaxVersions = 100;
        if (c.Environment.BackupCount is < 5 or > 100) c.Environment.BackupCount = 20;
        if (c.DefaultApp.MaxChanges is < 20 or > 2000) c.DefaultApp.MaxChanges = 200;
        if (c.Window.Width < 900 || double.IsNaN(c.Window.Width)) c.Window.Width = 1220;
        if (c.Window.Height < 600 || double.IsNaN(c.Window.Height)) c.Window.Height = 800;

        // Schema 1 → 2：v0.4.6 及更早存的配置里 AutoRestartExplorer 一律是 false（当时默认 false），
        // 导致「右键菜单风格」切了不生效。一次性打开；之后用户主动关掉的会保留。
        if (c.Schema < 2)
        {
            c.Optimize.AutoRestartExplorer = true;
            c.Schema = 2;
        }
    }

    public void Save()
    {
        try
        {
            var text = JsonSerializer.Serialize(this, JsonOpts);
            if (!SecureStore.SaveText(Paths.Config, text, out var error))
            {
                Log.Error("config.save", Paths.Relative(Paths.Config), "保存配置", error ?? "未知错误");
                return;
            }
            Log.Info("config.save", Paths.Relative(Paths.Config), "保存配置", $"bytes={text.Length}");
        }
        catch (Exception ex)
        {
            Log.Error("config.save", Paths.Relative(Paths.Config), "保存配置", ex);
        }
    }
}
