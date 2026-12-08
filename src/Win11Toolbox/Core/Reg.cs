using System.Security;
using Microsoft.Win32;

namespace Win11Toolbox.Core;

public enum Hive { HKCU, HKLM, HKCR }

/// <summary>注册表位置引用（hive + 子键路径 + 值名，值名为 null 表示默认值）。</summary>
public readonly struct RegRef
{
    public Hive Hive { get; }
    public string Path { get; }
    public string? Name { get; }

    public RegRef(Hive hive, string path, string? name = null)
    {
        Hive = hive;
        Path = path;
        Name = name;
    }

    public override string ToString()
    {
        var n = Name == null || Name.Length == 0 ? "(默认)" : Name;
        return $"{Hive}\\{Path}\\{n}";
    }
}

/// <summary>一个值在某时刻的完整状态，含「原本不存在」。</summary>
public sealed class RegValue
{
    public bool Existed { get; init; }
    public RegistryValueKind Kind { get; init; } = RegistryValueKind.Unknown;
    public object? Value { get; init; }

    public string Display => !Existed ? "(不存在)" : Kind switch
    {
        RegistryValueKind.DWord => Convert.ToInt32(Value ?? 0).ToString(),
        RegistryValueKind.QWord => Convert.ToInt64(Value ?? 0L).ToString(),
        RegistryValueKind.String or RegistryValueKind.ExpandString => Value?.ToString() ?? "(空字符串)",
        RegistryValueKind.MultiString => string.Join(" | ", (string[]?)Value ?? Array.Empty<string>()),
        _ => Value?.ToString() ?? "(空)"
    };
}

/// <summary>
/// 注册表读写封装。所有写入路径都要求调用方先 Read 捕获原值（需求 OP-3 / 不变量 9）。
/// HKCR 只用于读取（合并视图），写入一律落到显式的 HKCU\Software\Classes 或 HKLM\Software\Classes。
/// </summary>
public static class Reg
{
    private static RegistryKey OpenBase(Hive hive) => hive switch
    {
        Hive.HKCU => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default),
        Hive.HKLM => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default),
        _ => RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Default)
    };

    private static RegistryKey? Open(Hive hive, string path, bool writable, bool create = false)
    {
        var baseKey = OpenBase(hive);
        try
        {
            return create ? baseKey.CreateSubKey(path, writable) : baseKey.OpenSubKey(path, writable);
        }
        finally
        {
            baseKey.Dispose();
        }
    }

    public static bool Exists(Hive hive, string path)
    {
        using var key = Open(hive, path, false);
        return key != null;
    }

    public static RegValue Read(Hive hive, string path, string? name)
    {
        try
        {
            using var key = Open(hive, path, false);
            if (key == null) return new RegValue { Existed = false };

            var actual = name ?? "";
            var names = key.GetValueNames();
            if (!names.Any(n => string.Equals(n, actual, StringComparison.OrdinalIgnoreCase)))
                return new RegValue { Existed = false };

            var raw = key.GetValue(actual, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var kind = key.GetValueKind(actual);
            return new RegValue { Existed = true, Kind = kind, Value = raw };
        }
        catch (Exception ex)
        {
            Log.Error("reg.read", $"{hive}\\{path}\\{name ?? "(默认)"}", "读取注册表值", ex);
            return new RegValue { Existed = false };
        }
    }

    public static int ReadInt(Hive hive, string path, string? name, int fallback)
    {
        var v = Read(hive, path, name);
        if (!v.Existed || v.Value == null) return fallback;
        try { return Convert.ToInt32(v.Value); } catch { return fallback; }
    }

    public static string? ReadString(Hive hive, string path, string? name)
    {
        var v = Read(hive, path, name);
        return v.Existed ? v.Value?.ToString() : null;
    }

    public static bool Write(Hive hive, string path, string? name, object value, RegistryValueKind kind)
    {
        try
        {
            using var key = Open(hive, path, true, create: true);
            if (key == null) return false;
            key.SetValue(name ?? "", value, kind);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("reg.write", $"{hive}\\{path}\\{name ?? "(默认)"}", $"写入 {value}", ex);
            return false;
        }
    }

    public static bool WriteDword(Hive hive, string path, string? name, int value)
        => Write(hive, path, name, value, RegistryValueKind.DWord);

    public static bool WriteString(Hive hive, string path, string? name, string value)
        => Write(hive, path, name, value, RegistryValueKind.String);

    public static bool DeleteValue(Hive hive, string path, string? name)
    {
        try
        {
            using var key = Open(hive, path, true);
            if (key == null) return true;
            key.DeleteValue(name ?? "", throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("reg.delete-value", $"{hive}\\{path}\\{name ?? "(默认)"}", "删除注册表值", ex);
            return false;
        }
    }

    public static bool DeleteKey(Hive hive, string path, bool recursive = false)
        => DeleteKeyEx(hive, path, out _);

    /// <summary>
    /// 删除整键并回读确认。失败时把真实原因带出来 ——
    /// 「点了删除、确认了、什么都没发生」正是 v0.3 反馈里的那条（HKLM 需要提权，静默失败最误导）。
    /// </summary>
    public static bool DeleteKeyEx(Hive hive, string path, out string error)
    {
        error = "";
        try
        {
            var baseKey = OpenBase(hive);
            try
            {
                baseKey.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            }
            finally
            {
                baseKey.Dispose();
            }

            if (Exists(hive, path))
            {
                error = "删除后该键仍然存在（权限不足或键被占用）";
                Log.Error("reg.delete-key", $"{hive}\\{path}", "删除后回读仍存在", new InvalidOperationException(error));
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("reg.delete-key", $"{hive}\\{path}", "删除注册表项", ex);
            return false;
        }
    }

    public static string[] SubKeyNames(Hive hive, string path)
    {
        try
        {
            using var key = Open(hive, path, false);
            return key == null ? Array.Empty<string>() : key.GetSubKeyNames();
        }
        catch { return Array.Empty<string>(); }
    }

    public static string[] ValueNames(Hive hive, string path)
    {
        try
        {
            using var key = Open(hive, path, false);
            return key == null ? Array.Empty<string>() : key.GetValueNames();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>同层改名（用于 ShellNew → ShellNew.disabled）。</summary>
    public static bool RenameKey(Hive hive, string parentPath, string oldName, string newName)
    {
        try
        {
            var baseKey = OpenBase(hive);
            try
            {
                using var parent = baseKey.OpenSubKey(parentPath, writable: true);
                if (parent == null) return false;
                parent.DeleteSubKeyTree(newName, throwOnMissingSubKey: false);
                // .NET 无 RegRenameKey 包装，用「复制值 + 删旧键」实现数据迁移
                using var src = parent.OpenSubKey(oldName, false);
                if (src == null) return false;
                using var dst = parent.CreateSubKey(newName, true);
                CopyValues(src, dst);
                parent.DeleteSubKeyTree(oldName, throwOnMissingSubKey: false);
                return true;
            }
            finally
            {
                baseKey.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Error("reg.rename-key", $"{hive}\\{parentPath}\\{oldName}", $"改名为 {newName}", ex);
            return false;
        }
    }

    public static void CopyValues(RegistryKey src, RegistryKey dst)
    {
        foreach (var name in src.GetValueNames())
        {
            var value = src.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            RegistryValueKind kind;
            try { kind = src.GetValueKind(name); } catch { kind = RegistryValueKind.String; }
            if (value == null) continue;
            dst.SetValue(name, value, kind);
        }
        foreach (var sub in src.GetSubKeyNames())
        {
            using var s = src.OpenSubKey(sub, false);
            if (s == null) continue;
            using var d = dst.CreateSubKey(sub, true);
            CopyValues(s, d);
        }
    }

    /// <summary>非破坏性写权限探测（DP-25）：能打开写句柄即视为有权限，不写任何值。</summary>
    public static bool CanWrite(Hive hive, string path)
    {
        try
        {
            using var key = Open(hive, path, true);
            return key != null;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (SecurityException) { return false; }
        catch { return false; }
    }

    public static RegistryValueKind ParseKind(string? kind) => kind switch
    {
        "dword" => RegistryValueKind.DWord,
        "qword" => RegistryValueKind.QWord,
        "expand" => RegistryValueKind.ExpandString,
        "multi" => RegistryValueKind.MultiString,
        "binary" => RegistryValueKind.Binary,
        _ => RegistryValueKind.String
    };

    public static Hive ParseHive(string? hive) => hive?.ToUpperInvariant() switch
    {
        "HKLM" => Hive.HKLM,
        "HKCR" => Hive.HKCR,
        _ => Hive.HKCU
    };
}
