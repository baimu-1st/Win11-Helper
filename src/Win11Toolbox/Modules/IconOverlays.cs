using System.IO;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

public sealed class OverlayEntry
{
    /// <summary>加载次序。资源管理器只取前 15 个，排在后面的等于没注册。</summary>
    public int Rank { get; init; }

    public Hive Hive { get; init; }
    public string Key { get; init; } = "";
    public string Guid { get; init; } = "";
    public string Desc { get; init; } = "";
    public string Dll { get; init; } = "";
    public bool DllExists { get; init; }
    public bool Blocked { get; init; }

    public string Name => Key.Trim();
}

/// <summary>
/// 图标叠加（ShellIconOverlayIdentifiers）只读体检。
///
/// 用户说「TortoiseGit 的图标恢复不了」。叠加图标与右键菜单是两套注册：
///   · 右键菜单 → `shellex\ContextMenuHandlers\{GUID}`
///   · 叠加图标 → `ShellIconOverlayIdentifiers\&lt;名字&gt; = {GUID}`
/// 名字相同不代表 GUID 相同。把它们摊开，同时能查三件最常见的事：
///   ① 有没有被 Shell Extensions\Blocked 顺手挡住（同一个 CLSID 兼作菜单项时会发生）；
///   ② DLL 还在不在（卸载残留）；
///   ③ 是不是排在 15 名之后 —— 资源管理器只加载前 15 个，多出来的永远不显示。
/// </summary>
public static class IconOverlays
{
    /// <summary>资源管理器的硬上限。超出部分静默丢弃，没有任何提示。</summary>
    public const int Limit = 15;

    public static List<OverlayEntry> Scan()
    {
        var found = new List<(string key, Hive hive, string guid)>();

        foreach (var hive in new[] { Hive.HKLM, Hive.HKCU })
        {
            var path = hive == Hive.HKLM
                ? @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers"
                : @"Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers";

            foreach (var key in Reg.SubKeyNames(hive, path))
            {
                var guid = Reg.ReadString(hive, $@"{path}\{key}", null)?.Trim() ?? "";
                if (guid.Length == 0) continue;
                found.Add((key, hive, guid));
            }
        }

        var result = new List<OverlayEntry>();
        var rank = 0;

        // 资源管理器按「名字的字母序」挑前 15 个；名字前导空格就是常见的插队手段。
        foreach (var (key, hive, guid) in found.OrderBy(f => f.key, StringComparer.OrdinalIgnoreCase))
        {
            rank++;
            var desc = "";
            var dll = "";
            foreach (var (h, p) in new[]
            {
                (Hive.HKCR, $@"CLSID\{guid}"),
                (Hive.HKCR, $@"Wow6432Node\CLSID\{guid}"),
                (Hive.HKCU, $@"Software\Classes\CLSID\{guid}")
            })
            {
                if (!Reg.Exists(h, p)) continue;
                desc = Reg.ReadString(h, p, null)?.Trim() ?? "";
                dll = (Reg.ReadString(h, p + @"\InprocServer32", null) ?? "").Trim().Trim('"');
                break;
            }

            result.Add(new OverlayEntry
            {
                Rank = rank,
                Hive = hive,
                Key = key,
                Guid = guid,
                Desc = desc,
                Dll = dll,
                DllExists = dll.Length > 0 && File.Exists(Sys.Expand(dll)),
                Blocked = ContextScanner.IsBlocked(guid)
            });
        }

        return result;
    }

    /// <summary>文字报告，直接丢进 TextPanel。</summary>
    public static string Report()
    {
        var list = Scan();
        var sb = new System.Text.StringBuilder();

        sb.AppendLine($"注册 {list.Count} 项，资源管理器只加载前 {Limit} 项 —— 排在第 {Limit + 1} 位之后的等于没注册。");
        sb.AppendLine();

        foreach (var e in list)
        {
            var flags = new List<string>();
            if (e.Rank > Limit) flags.Add("超出上限，不会显示");
            if (e.Blocked) flags.Add("被 Blocked 列表挡住");
            if (e.Dll.Length > 0 && !e.DllExists) flags.Add("DLL 不存在");

            var mark = flags.Count == 0 ? "  " : "! ";
            sb.AppendLine($"{mark}{e.Rank,2}. {e.Name}　{e.Guid}");
            sb.AppendLine($"     {e.Desc}{(e.Desc.Length > 0 ? "" : "（无描述）")}　·　{e.Dll}");
            if (flags.Count > 0) sb.AppendLine("     → " + string.Join("；", flags));
        }

        var bad = list.Where(e => e.Blocked || (e.Dll.Length > 0 && !e.DllExists) || e.Rank > Limit).ToList();
        sb.AppendLine();
        sb.AppendLine(bad.Count == 0
            ? "没有发现被挡住、缺文件或超出上限的项。若图标仍不显示，问题在被「图标叠加」那个应用自己（TortoiseGit：设置 → 图标叠加，以及 TGitCache 是否在跑）。"
            : $"有 {bad.Count} 项存在问题，见上面标 ! 的行。");

        return sb.ToString();
    }
}
