using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ThumbWarm.Core;

/// <summary>一个待预热的目录条目</summary>
public class DirEntry
{
    public string Path { get; set; } = "";
    public DateTime? LastWarmed { get; set; }

    /// <summary>失效原因；null 表示目录正常。运行时状态，不持久化。</summary>
    [JsonIgnore]
    public string? DeadReason { get; set; }

    [JsonIgnore]
    public bool IsDead => DeadReason != null;

    /// <summary>文件数。运行时扫描结果，不持久化（刷新时重算）。</summary>
    [JsonIgnore]
    public int FileCount { get; set; }

    /// <summary>是否被勾选参与预热。持久化保存，重启后恢复。</summary>
    public bool IsSelected { get; set; }

    /// <summary>目录名（用于列表展示）</summary>
    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            var trimmed = Path.TrimEnd('\\', '/');
            var idx = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
        }
    }
}

/// <summary>增量记录：某个文件上次处理时的指纹</summary>
public class FileRecord
{
    public long Ticks { get; set; }
    public long Size { get; set; }
}

/// <summary>持久化配置：目录列表 + 增量记录 + 设置</summary>
public class AppState
{
    public List<DirEntry> Directories { get; set; } = new();

    /// <summary>
    /// key = 文件完整路径（小写），value = 指纹。
    ///
    /// 必须用 ConcurrentDictionary：ProcessOne 会被 N 个 STA 工作线程并发调用，
    /// 每个线程都会写入本表。用普通 Dictionary 会损坏内部桶结构，
    /// 实测抛出「A concurrent update was performed on this collection and corrupted
    /// its state」并使整轮预热失败 —— 这正是 v0.2.0「疑似没并发」的元凶之一。
    ///
    /// JSON 反序列化目标类型必须是具体类（接口不行），ConcurrentDictionary 可直接
    /// 被 System.Text.Json 反序列化，无需自定义转换器。
    /// </summary>
    public ConcurrentDictionary<string, FileRecord> Records { get; set; } = new();

    public int Concurrency { get; set; } = 8;
    public bool CompactMode { get; set; } = true;
    public int ThumbnailSize { get; set; } = 256;

    private static string StateDir =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ThumbWarm");

    private static string StateFile => System.IO.Path.Combine(StateDir, "state.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AppState Load()
    {
        try
        {
            if (File.Exists(StateFile))
            {
                var json = File.ReadAllText(StateFile);
                var state = JsonSerializer.Deserialize<AppState>(json, JsonOpts);
                if (state != null) return state;
            }
        }
        catch
        {
            // 配置损坏时回退到默认值，不阻断启动
        }
        return new AppState();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            var json = JsonSerializer.Serialize(this, JsonOpts);
            File.WriteAllText(StateFile, json);
        }
        catch
        {
            // 保存失败不抛出，避免影响预热流程
        }
    }
}
