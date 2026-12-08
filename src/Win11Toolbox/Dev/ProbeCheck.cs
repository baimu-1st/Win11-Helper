#if DEBUG
using System.IO;
using System.Text;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 开发期实测探针：真实注入一次组合键，走完整的产品归因链路
/// （HotkeyProbe.Fire → HotkeyScanner.Evaluate → Remember 落盘），
/// 验证「占用者 + 作用」确实能被识别出来，而不是只验证某个函数不报错。
///
/// 用法：Win11Toolbox.exe --hkprobe "ctrl+alt+a"
/// 结果写 data\tmp\hkprobe-&lt;时间戳&gt;.log。
/// </summary>
public static class ProbeCheck
{
    public static void Run(string comboText)
    {
        var lines = new List<string> { $"实测归因探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}", $"输入：{comboText}" };

        var parsed = HotkeyText.Parse(comboText);
        if (parsed == null)
        {
            lines.Add("[FAIL] 组合键解析失败");
            Finish(lines, false);
            return;
        }

        var (mods, vk) = parsed.Value;
        lines.Add($"归一化：{HotkeyText.Compose(mods, vk)}  (mods=0x{mods:X} vk=0x{vk:X})");
        lines.Add("注入中…（会真实触发该功能）");

        var entry = HotkeyScanner.Probe(mods, vk, replay: true);
        HotkeyScanner.Remember(entry);

        lines.Add("");
        var identified = entry.App.Length > 0;
        lines.Add(entry.Measured ? "[PASS] 实测归因命中"
            : identified ? $"[PASS] 静态判定命中（来源：{entry.Source}）"
            : entry.State == 2 ? "[PASS] 判定为空闲"
            : "[FAIL] 未能确认占用者");
        lines.Add($"  组合键  ：{entry.Combo}");
        lines.Add($"  状态    ：{entry.StateText}（category={entry.Category}）");
        lines.Add($"  占用者  ：{entry.App}");
        lines.Add($"  作用    ：{(entry.Func.Length > 0 ? entry.Func : "（未推断出）")}");
        lines.Add($"  显示文案：{entry.Occupier}");
        lines.Add($"  来源    ：{entry.Source}");
        lines.Add($"  实测标记：{entry.Measured}");
        if (entry.Error.Length > 0) lines.Add($"  错误    ：{entry.Error}");
        lines.Add("");
        lines.Add("── 证据 ──");
        lines.Add(entry.Evidence.Length > 0 ? entry.Evidence : "（无）");
        lines.Add("");
        lines.Add("── 落盘 ──");
        lines.Add($"  {Paths.Relative(HotkeyScanner.ObservedPath)}");
        try
        {
            if (File.Exists(HotkeyScanner.ObservedPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(HotkeyScanner.ObservedPath));
                if (doc.RootElement.TryGetProperty(entry.Combo, out var rec))
                    lines.Add("  " + rec.GetRawText().Replace("\n", " ").Replace("  ", " "));
            }
        }
        catch (Exception ex)
        {
            lines.Add("  读取落盘结果失败：" + ex.Message);
        }

        Finish(lines, entry.Measured || entry.State == 2 || entry.App.Length > 0);
    }

    private static void Finish(List<string> lines, bool ok)
    {
        try
        {
            Paths.EnsureDir(Paths.Temp);
            var path = Path.Combine(Paths.Temp, $"hkprobe-{Paths.Stamp()}.log");
            File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
            Log.Info("dev.hkprobe", "hotkey", "实测归因探针结束", ok ? "ok" : "fail");
        }
        catch (Exception ex)
        {
            Log.Error("dev.hkprobe", "hotkey", "写入探针结果失败", ex);
        }
    }
}
#endif
