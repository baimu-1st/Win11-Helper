using System.Text;

namespace Win11Toolbox.Modules;

/// <summary>
/// 组合键文本 ↔ (修饰键集合 + 虚拟键) 的解析与归一化。
///
/// 需求（v0.3 用户反馈）：Ctrl、Alt、Shift、Win、Tab 等都必须当成独立词汇，
/// 任意顺序都要等价 —— "Ctrl+Alt+A"、"ctrl+a+alt"、"a+alt+ctrl"、"A + ALT + CTRL"
/// 都必须被认成同一个组合键，搜索、映射库键名、捕获结果三处共用这一套规则。
///
/// 归一化后的展示顺序固定为 Ctrl → Win → Alt → Shift → 主键，
/// 这样列表排序、去重、写配置文件都不会因为输入顺序不同而出现「同一组合键两条记录」。
/// </summary>
public static class HotkeyText
{
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;

    /// <summary>修饰键别名表。值 = 规范化后的修饰键位。</summary>
    private static readonly Dictionary<string, uint> Mods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = MOD_CONTROL,
        ["control"] = MOD_CONTROL,
        ["ctl"] = MOD_CONTROL,
        ["ctl."] = MOD_CONTROL,
        ["alt"] = MOD_ALT,
        ["shift"] = MOD_SHIFT,
        ["win"] = MOD_WIN,
        ["windows"] = MOD_WIN,
        ["winkey"] = MOD_WIN,
        ["⊞"] = MOD_WIN
    };

    /// <summary>具名键。别名一律小写，比较时统一小写再查。</summary>
    private static readonly Dictionary<string, uint> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["esc"] = 0x1B,
        ["escape"] = 0x1B,
        ["tab"] = 0x09,
        ["space"] = 0x20,
        ["空格"] = 0x20,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["回车"] = 0x0D,
        ["backspace"] = 0x08,
        ["bksp"] = 0x08,
        ["insert"] = 0x2D,
        ["ins"] = 0x2D,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pgup"] = 0x21,
        ["pageup"] = 0x21,
        ["prior"] = 0x21,
        ["pgdn"] = 0x22,
        ["pagedown"] = 0x22,
        ["next"] = 0x22,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["capslock"] = 0x14,
        ["printscreen"] = 0x2C,
        ["prtsc"] = 0x2C,
        ["pause"] = 0x13,
        ["numlock"] = 0x90,
        ["scrolllock"] = 0x91,
        ["菜单"] = 0x5D,
        ["menu"] = 0x5D,
        // 标点：用英文名写，避免和分隔符 + 打架
        ["minus"] = 0xBD,
        ["equal"] = 0xBB,
        ["comma"] = 0xBC,
        ["period"] = 0xBE,
        ["slash"] = 0xBF,
        ["backslash"] = 0xDC,
        ["semicolon"] = 0xBA,
        ["quote"] = 0xDE,
        ["backquote"] = 0xC0,
        ["lbracket"] = 0xDB,
        ["rbracket"] = 0xDD
    };

    /// <summary>把 "Ctrl + Alt + A" 这类文本拆成 (修饰键, 虚拟键)。无法识别返回 null。</summary>
    public static (uint mods, uint vk)? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        uint mods = 0;
        uint vk = 0;
        int keys = 0;

        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim();
            if (t.Length == 0) continue;

            if (Mods.TryGetValue(t, out var m)) { mods |= m; continue; }

            if (VkOf(t) is not { } v) return null;
            vk = v;
            keys++;
        }

        return keys == 1 ? (mods, vk) : null;
    }

    /// <summary>单个词（不含 +）→ 虚拟键。字母、数字、F1..F24、具名键。</summary>
    public static uint? VkOf(string token)
    {
        var t = token.Trim();
        if (t.Length == 0) return null;

        if (t.Length == 1)
        {
            var c = char.ToUpperInvariant(t[0]);
            if (c is >= 'A' and <= 'Z') return c;
            if (c is >= '0' and <= '9') return c;
        }

        if (t.Length is 2 or 3 && char.ToUpperInvariant(t[0]) == 'F' &&
            int.TryParse(t.AsSpan(1), out var n) && n is >= 1 and <= 24)
            return (uint)(0x70 + n - 1);

        return Keys.TryGetValue(t, out var vk) ? vk : null;
    }

    /// <summary>虚拟键 → 展示名（与 Compose 的输出保持一致，供捕获结果与老数据互通）。</summary>
    public static string KeyName(uint vk)
    {
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x70 + 1);
        if (vk is >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x30 and <= 0x39) return ((char)vk).ToString();

        return vk switch
        {
            0x1B => "Esc",
            0x09 => "Tab",
            0x20 => "Space",
            0x0D => "Enter",
            0x08 => "Backspace",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PgUp",
            0x22 => "PgDn",
            0x26 => "Up",
            0x28 => "Down",
            0x25 => "Left",
            0x27 => "Right",
            0x14 => "CapsLock",
            0x2C => "PrintScreen",
            0x13 => "Pause",
            0x90 => "NumLock",
            0x91 => "ScrollLock",
            0x5D => "Menu",
            0xBD => "Minus",
            0xBB => "Equal",
            0xBC => "Comma",
            0xBE => "Period",
            0xBF => "Slash",
            0xDC => "Backslash",
            0xBA => "Semicolon",
            0xDE => "Quote",
            0xC0 => "Backquote",
            0xDB => "LBracket",
            0xDD => "RBracket",
            _ => "VK" + vk.ToString("X2")
        };
    }

    /// <summary>规范化展示：Ctrl + Win + Alt + Shift + 主键（固定顺序，便于比较与去重）。</summary>
    public static string Compose(uint mods, uint vk)
    {
        var parts = new List<string>(5);
        if ((mods & MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & MOD_WIN) != 0) parts.Add("Win");
        if ((mods & MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & MOD_SHIFT) != 0) parts.Add("Shift");
        parts.Add(KeyName(vk));
        return string.Join(" + ", parts);
    }

    /// <summary>
    /// 归一化文本：能解析就输出规范顺序（"a+ctrl+alt" → "Ctrl + Alt + A"），
    /// 解析不了原样返回（宁可显示原样，也不猜着改写用户写的字）。
    /// </summary>
    public static string Normalize(string? text)
    {
        var parsed = Parse(text);
        return parsed is { } p ? Compose(p.mods, p.vk) : (text ?? "").Trim();
    }

    /// <summary>去空格小写后的规范键：用于字典去重（同组合键不同写法必须落到同一个键）。</summary>
    public static string NormKey(string? text)
    {
        var parsed = Parse(text);
        if (parsed is { } p) return $"{p.mods}|{p.vk}";
        return (text ?? "").Replace(" ", "").ToLowerInvariant();
    }

    /// <summary>
    /// 组合键搜索。三种情况：
    ///   · 查询能解析成完整组合键（带主键）→ 按 (修饰键, 主键) 精确比较，顺序无关；
    ///   · 查询只含修饰键（"ctrl+alt"）→ 视为「包含这些修饰键」，命中该修饰键组合下的全部项；
    ///   · 查询不是组合键写法（如 "snipaste"）→ 交给调用方的文本匹配。
    /// 返回 null 表示「这不是一个组合键查询」，调用方应回落到普通文本匹配。
    /// </summary>
    public static bool? MatchCombo(string combo, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        var q = Parse(query);
        if (q is { } qp)
        {
            // 单个字母/数字（"a"、"1"）不当作组合键查询：否则搜占用者名字里的字母会全落空。
            // F1~F24 本身是可独立使用的快捷键，保留组合键语义。
            if (qp.mods == 0 && qp.vk is < 0x70 or > 0x87) return null;

            var c = Parse(combo);
            return c is { } cp && cp.mods == qp.mods && cp.vk == qp.vk;
        }

        // 只有修饰键（或混合了无法识别的词）→ 子集匹配
        var qTokens = Tokens(query);
        if (qTokens.Count == 0 || !qTokens.All(t => IsModifierToken(t))) return null;

        uint wanted = 0;
        foreach (var t in qTokens) wanted |= Mods[t];

        var comboParsed = Parse(combo);
        if (comboParsed is { } cp2) return (cp2.mods & wanted) == wanted;

        var cTokens = Tokens(combo).Select(t => Mods.TryGetValue(t, out var m) ? m : 0).Where(m => m != 0);
        uint have = 0;
        foreach (var m in cTokens) have |= m;
        return (have & wanted) == wanted;
    }

    private static bool IsModifierToken(string token) => Mods.ContainsKey(token);

    /// <summary>拆词：去空格、小写，保留原顺序（仅用于「只有修饰键」的子集判断）。</summary>
    private static List<string> Tokens(string text)
        => (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => s.Length > 0)
            .ToList();

    /// <summary>搜索框里打了一半的组合键写入日志，便于回查「为什么这条没命中」。</summary>
    public static string DebugTokens(string text)
    {
        var sb = new StringBuilder();
        foreach (var t in Tokens(text)) sb.Append(t).Append('|');
        return sb.ToString();
    }
}
