using System.IO;

namespace Win11Toolbox.Core;

/// <summary>
/// 数据目录：exe 同级 data\，整包可拷贝迁移（需求 11.1）。
/// 不写 %APPDATA%，不把配置塞注册表。
/// </summary>
public static class Paths
{
    public static string Root { get; private set; } = AppContext.BaseDirectory;

    public static string Data => Path.Combine(Root, "data");
    public static string Config => Path.Combine(Data, "config.dat");
    public static string ConfigBak => Path.Combine(Data, "config.dat.bak");
    public static string Snapshots => Path.Combine(Data, "snapshots");

    /// <summary>「删除」快照不真删文件，挪到这里；用户可自行清理（与 sendto-trash 同一策略）。</summary>
    public static string SnapshotsTrash => Path.Combine(Data, "snapshots-trash");
    public static string SendToDisabled => Path.Combine(Data, "sendto-disabled");
    public static string SendToTrash => Path.Combine(Data, "sendto-trash");
    public static string TaskbarBackup => Path.Combine(Data, "taskbar-backup");
    public static string ThumbRecord => Path.Combine(Data, "thumb-record.db");
    public static string AssocBaseline => Path.Combine(Data, "assoc-baseline.dat");
    public static string AssocChanges => Path.Combine(Data, "assoc-changes.dat");
    public static string EnvBackup => Path.Combine(Data, "env-backup");
    public static string EnvChanges => Path.Combine(Data, "env-changes.dat");
    public static string HotkeyMap => Path.Combine(Data, "hotkey-map.json");

    /// <summary>
    /// 进程名 → 中文显示名（v0.4.2）。微信 4.x 的版本信息里只有 "Weixin"，没有中文，
    /// 要靠这张表才能显示成「微信」。程序只读，可手工往里面加条目。
    /// </summary>
    public static string HotkeyAliases => Path.Combine(Data, "hotkey-aliases.json");

    /// <summary>右键菜单项真实标题缓存（由 COM 处理程序查询得到，见 MenuNameResolver）。</summary>
    public static string MenuTitles => Path.Combine(Data, "menu-titles.json");
    public static string Logs => Path.Combine(Data, "logs");
    public static string Temp => Path.Combine(Data, "tmp");

    /// <summary>启动探测一次写权限；不可写时由外壳顶部提示迁移目录（需求 11.3）。</summary>
    public static bool EnsureWritable(out string error)
    {
        error = "";
        try
        {
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Snapshots);
            Directory.CreateDirectory(Temp);
            var probe = Path.Combine(Data, ".write-probe");
            File.WriteAllText(probe, DateTime.Now.ToString("O"));
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string EnsureDir(string path)
    {
        try { Directory.CreateDirectory(path); } catch { }
        return path;
    }

    public static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");

    public static string Relative(string full)
    {
        try
        {
            if (full.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
                return full.Substring(Root.Length).TrimStart('\\');
        }
        catch { }
        return full;
    }
}
