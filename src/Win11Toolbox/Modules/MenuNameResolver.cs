using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>
/// 右键菜单「显示名」解析器（v0.4）。
///
/// 背景：注册表里能拿到的名字分三档，可靠性依次下降：
///   ① MUIVerb / 键默认值 —— shell 直接渲染这两处，最准。
///   ② CLSID 注册信息     —— COM 扩展的类描述，往往与菜单文字不同（写 TortoiseGit，菜单里是 Git Commit）。
///   ③ 什么都没有         —— 只剩注册表键名，如 MiDropExtMenu，用户完全认不出来。
///
/// ③ 这类项的文字由 COM 处理程序在运行时提供（实现 IExplorerCommand::GetTitle），注册表里
/// 根本没存。所以本类做两件事：
///   1. 更长的兜底链：CLSID LocalizedString → CLSID 描述 → exe 的 FileDescription → 内置动词表 → 键名。
///   2. 对仍然没有文字的项，起一个**子进程**去问 COM 要真实标题，结果缓存到 data\menu-titles.json。
///      用子进程而不是在 UI 进程里直接 CoCreateInstance，是因为 shell 扩展是第三方代码：
///      它崩了不该把工具箱一起带走，它卡住也能靠超时杀掉。
/// </summary>
public static class MenuNameResolver
{
    // ---------------- 子进程协议 ----------------
    // Win11Toolbox.exe --probe-title <输出文件> <guid> [guid...]
    // 子进程把 "guid<TAB>标题" 逐行写进输出文件后退出；父进程读文件，不依赖 stdout。
    public const string ProbeSwitch = "--probe-title";

    /// <summary>子进程入口：查标题 → 写文件 → 退出。必须在单实例互斥体之前调用。</summary>
    public static void RunProbe(string outFile, IEnumerable<string> guids)
    {
        var sb = new StringBuilder();
        foreach (var raw in guids)
        {
            var title = ComTitle(raw);
            if (title.Length > 0) sb.Append(raw).Append('\t').Append(title).Append('\n');
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outFile) ?? ".");
            File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // 子进程写不出文件就算了：父进程会当成「没查到」，回落到注册表兜底
        }
    }

    /// <summary>
    /// 问 COM 处理程序要菜单标题。只认 IExplorerCommand（ExplorerCommandHandler 注册的那类），
    /// 拿不到返回空串。任何异常都不外抛 —— 第三方扩展什么样都有。
    /// </summary>
    public static string ComTitle(string guidText)
    {
        object? obj = null;
        try
        {
            if (!Guid.TryParse(guidText, out var guid)) return "";
            var type = Type.GetTypeFromCLSID(guid, throwOnError: false);
            if (type == null) return "";

            obj = Activator.CreateInstance(type);
            if (obj is not IExplorerCommand cmd) return "";

            var hr = cmd.GetTitle(IntPtr.Zero, out var ptr);
            if (hr != 0 || ptr == IntPtr.Zero) return "";

            try { return Clean(Marshal.PtrToStringUni(ptr) ?? ""); }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }
        catch
        {
            return "";
        }
        finally
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.FinalReleaseComObject(obj); } catch { }
            }
        }
    }

    // ---------------- IExplorerCommand ----------------
    [ComImport, Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IExplorerCommand
    {
        [PreserveSig] int GetTitle(IntPtr psiItemArray, out IntPtr ppszName);
        [PreserveSig] int GetIcon(IntPtr psiItemArray, out IntPtr ppszIcon);
        [PreserveSig] int GetToolTip(IntPtr psiItemArray, out IntPtr ppszInfotip);
        [PreserveSig] int GetCanonicalName(out Guid pguidCommandName);
        [PreserveSig] int GetState(IntPtr psiItemArray, bool fOkToBeSlow, out uint pCmdState);
        [PreserveSig] int Invoke(IntPtr psiItemArray, IntPtr pbc);
        [PreserveSig] int GetFlags(out uint pFlags);
        [PreserveSig] int EnumSubCommands(out IntPtr ppEnum);
    }

    // ---------------- 标题缓存 ----------------
    private static readonly object Gate = new();
    private static ConcurrentDictionary<string, string>? _cache;

    private static ConcurrentDictionary<string, string> Cache
    {
        get
        {
            if (_cache != null) return _cache;
            lock (Gate)
            {
                if (_cache != null) return _cache;
                var dict = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    if (File.Exists(Paths.MenuTitles))
                    {
                        var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Paths.MenuTitles));
                        if (loaded != null)
                            foreach (var kv in loaded)
                                if (kv.Value.Length > 0) dict[kv.Key] = kv.Value;
                    }
                }
                catch (Exception ex)
                {
                    // 缓存坏了不影响功能：改名留证，下次重建（与其它数据文件同一策略）
                    try { File.Move(Paths.MenuTitles, Paths.MenuTitles + ".corrupt." + Paths.Stamp(), true); } catch { }
                    Log.Warn("cm.titles", Paths.MenuTitles, "标题缓存损坏，已改名留证", "reset", ex.Message);
                }
                _cache = dict;
                return _cache;
            }
        }
    }

    public static string CachedTitle(string guid) => Cache.TryGetValue(guid, out var v) ? v : "";

    public static void Remember(ConcurrentDictionary<string, string> found)
    {
        if (found.IsEmpty) return;
        foreach (var kv in found) Cache[kv.Key] = kv.Value;

        try
        {
            Paths.EnsureDir(Paths.Data);
            var plain = new Dictionary<string, string>(Cache, StringComparer.OrdinalIgnoreCase);
            var json = JsonSerializer.Serialize(plain, new JsonSerializerOptions
            {
                WriteIndented = true,
                // 中文标题直接写原文：缓存文件是给人排查用的，不该是一堆 \uXXXX
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            File.WriteAllText(Paths.MenuTitles, json);
            Log.Info("cm.titles", Paths.MenuTitles, "缓存菜单标题", $"count={plain.Count}");
        }
        catch (Exception ex)
        {
            Log.Warn("cm.titles", Paths.MenuTitles, "写标题缓存失败", "skip", ex.Message);
        }
    }

    /// <summary>这批 GUID 里还有哪些没缓存过 —— 决定要不要起子进程。</summary>
    public static List<string> NotCached(IEnumerable<string> guids)
        => guids.Where(g => g.Length > 0 && CachedTitle(g).Length == 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// 起子进程批量查标题（同步调用，请在后台线程跑）。超时或失败返回空字典，绝不阻塞界面。
    /// </summary>
    public static ConcurrentDictionary<string, string> Probe(IReadOnlyCollection<string> guids)
    {
        var result = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (guids.Count == 0) return result;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return result;

        var outFile = Path.Combine(Paths.EnsureDir(Paths.Temp), $"titles-{Paths.Stamp()}-{Environment.ProcessId}.txt");

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(ProbeSwitch);
            psi.ArgumentList.Add(outFile);
            foreach (var g in guids) psi.ArgumentList.Add(g);

            using var proc = Process.Start(psi);
            if (proc == null) return result;

            // 每个扩展最多给 1.5 秒，整体封顶 8 秒：卡死的扩展直接杀掉，不让它拖住扫描
            var timeout = Math.Min(8000, 1500 * guids.Count + 2000);
            if (!proc.WaitForExit(timeout))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                Log.Warn("cm.titles.probe", "Win11Toolbox.exe", "标题探测超时，已终止子进程", $"timeout={timeout}ms guids={guids.Count}");
                return result;
            }

            if (!File.Exists(outFile)) return result;
            foreach (var line in File.ReadAllLines(outFile))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0 || tab >= line.Length - 1) continue;
                var guid = line[..tab].Trim();
                var title = Clean(line[(tab + 1)..]);
                if (guid.Length > 0 && title.Length > 0) result[guid] = title;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("cm.titles.probe", "Win11Toolbox.exe", "标题探测失败", "skip", ex.Message);
        }

        return result;
    }

    // ---------------- 名字质量过滤 ----------------

    /// <summary>
    /// 去掉不可能是给用户看的文字：空、`&amp;` 助记符、`@dll,-123` 未展开的引用、
    /// `TODO: &lt;File description&gt;` 这类占位、以及 COM 类描述常见的 `xxx class`。
    /// </summary>
    public static string Clean(string? raw)
    {
        var s = (raw ?? "").Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&").Trim();
        if (s.Length == 0) return "";
        if (s.StartsWith('@')) return "";
        if (s.Contains('<') && s.Contains('>')) return "";
        if (s.StartsWith("TODO", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.EndsWith(" class", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return "";
        if (s.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return "";
        return s;
    }

    /// <summary>展开 "@C:\path\app.dll,-123" 这类 shell 语言资源引用；失败原样返回，不编造。</summary>
    public static string Indirect(string raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length < 2 || s[0] != '@') return s;

        try
        {
            var buf = new StringBuilder(1024);
            if (SHLoadIndirectString(s, buf, buf.Capacity, IntPtr.Zero) == 0)
            {
                var text = Clean(buf.ToString());
                if (text.Length > 0) return text;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("cm.mui", s, "展开间接字符串失败", "fallback", ex.Message);
        }
        return s;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    /// <summary>exe 的展示名：FileDescription → ProductName，过滤掉占位与空值。</summary>
    public static string ExeDisplayName(string exePath)
    {
        if (exePath.Length == 0) return "";
        try
        {
            if (!File.Exists(exePath)) return "";
            var info = FileVersionInfo.GetVersionInfo(exePath);
            var desc = Clean(info.FileDescription);
            if (desc.Length > 0) return desc;
            return Clean(info.ProductName);
        }
        catch { return ""; }
    }

    /// <summary>
    /// Windows 内置动词的中文名。只在命令指向 %SystemRoot% 下的系统程序时启用，
    /// 避免把第三方同名动词（比如某个程序自己的 find）也套上。
    /// 这些文字本来由 shell32 在运行时提供，注册表里没有，属于已知的信息缺口。
    /// </summary>
    private static readonly Dictionary<string, string> BuiltinVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["find"] = "查找",
        ["open"] = "打开",
        ["opennew"] = "在新窗口中打开",
        ["edit"] = "编辑",
        ["print"] = "打印",
        ["printto"] = "打印",
        ["printto_queue"] = "打印",
        ["properties"] = "属性",
        ["runas"] = "以管理员身份运行",
        ["runasuser"] = "以其他用户身份运行",
        ["play"] = "播放",
        ["preview"] = "预览",
        ["pintostartscreen"] = "固定到「开始」屏幕",
        ["pin"] = "固定",
        ["cmd"] = "命令提示符",
        ["powershell"] = "使用 PowerShell 打开"
    };

    public static bool IsBuiltinVerb(string keyName, string exe)
    {
        if (!BuiltinVerbs.ContainsKey(keyName)) return false;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return exe.Length > 0 && exe.StartsWith(win, StringComparison.OrdinalIgnoreCase);
    }

    public static string BuiltinVerbName(string keyName) => BuiltinVerbs.TryGetValue(keyName, out var v) ? v : "";

    /// <summary>
    /// 命令型菜单项（shell\&lt;动词&gt;）的显示名解析链。
    /// 返回 (名字, 是否退化成注册表键名, 名字来源说明)。
    /// </summary>
    public static (string name, bool fromKey, string source) ResolveVerb(
        Hive hive, string keyPath, string keyName, string handlerGuid, string exe)
    {
        var mui = Indirect(Reg.ReadString(hive, keyPath, "MUIVerb") ?? "");
        if (mui.Length > 0 && Clean(mui).Length > 0) return (mui, false, "MUIVerb");

        var def = Indirect(Reg.ReadString(hive, keyPath, null) ?? "");
        if (def.Length > 0 && Clean(def).Length > 0) return (def, false, "键默认值");

        if (handlerGuid.Length > 0)
        {
            // 先看缓存：这是 COM 处理程序亲口说的标题，比任何注册表推断都准。
            var cached = CachedTitle(handlerGuid);
            if (cached.Length > 0) return (cached, false, "处理程序自报标题");

            var localized = Indirect(Reg.ReadString(Hive.HKCR, $@"CLSID\{handlerGuid}", "LocalizedString") ?? "");
            if (localized.Length > 0 && Clean(localized).Length > 0) return (localized, false, "CLSID 语言资源");

            var clsDesc = Clean(Reg.ReadString(Hive.HKCR, $@"CLSID\{handlerGuid}", null));
            if (clsDesc.Length > 0) return (clsDesc, false, "CLSID 描述");
        }

        var exeName = ExeDisplayName(exe);
        if (exeName.Length > 0 && !string.Equals(Path.GetFileNameWithoutExtension(exe), keyName, StringComparison.OrdinalIgnoreCase))
            return (exeName, false, "程序文件描述");

        if (IsBuiltinVerb(keyName, exe))
            return (BuiltinVerbName(keyName), false, "系统内置动词表");

        return (keyName, true, "注册表键名");
    }
}
