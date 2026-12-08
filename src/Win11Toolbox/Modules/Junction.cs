using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Win11Toolbox.Core;

namespace Win11Toolbox.Modules;

/// <summary>一条目录联接记录（持久化到 data\junction-map.json，界面用来回显与解除）。</summary>
public sealed class JunctionRecord
{
    public string Link { get; set; } = "";
    public string Target { get; set; } = "";
    public string Product { get; set; } = "";
    public string Created { get; set; } = "";
}

/// <summary>
/// 目录联接（NTFS junction / IO_REPARSE_TAG_MOUNT_POINT）。
///
/// 为什么用联接而不是符号链接：symlink 要管理员或开发者模式，junction 只要对两个目录
/// 有写权限就能建；装到 D 盘后系统、安装器、快捷方式看到的仍是 C 盘原路径，
/// 360/杀软也不会当成「跨盘重定向」拦下来。
///
/// 为什么不用 `mklink /J` 调 cmd：中文路径经 cmd 会撞代码页，而且拿不到具体错误码。
/// 这里直接走 FSCTL_SET_REPARSE_POINT，成功失败都有 Win32 错误码可查。
/// </summary>
public static class Junction
{
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_ALL = 0x1 | 0x2 | 0x4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? inBuf, int inSize,
        byte[]? outBuf, int outSize, out int returned, IntPtr overlapped);

    /// <summary>目录是否是重解析点（联接或符号链接）。</summary>
    public static bool IsLink(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    /// <summary>读联接指向的目标；不是联接或读不到返回空串。</summary>
    public static string GetTarget(string path)
    {
        if (!IsLink(path)) return "";

        try
        {
            using var h = CreateFileW(path, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (h.IsInvalid) return "";

            var buf = new byte[16 * 1024];
            if (!DeviceIoControl(h, FSCTL_GET_REPARSE_POINT, null, 0, buf, buf.Length, out var got, IntPtr.Zero))
                return "";
            if (got < 16) return "";

            var tag = BitConverter.ToUInt32(buf, 0);
            if (tag != IO_REPARSE_TAG_MOUNT_POINT && tag != IO_REPARSE_TAG_SYMLINK) return "";

            var subOff = BitConverter.ToUInt16(buf, 8);
            var subLen = BitConverter.ToUInt16(buf, 10);
            if (subLen == 0) return "";

            var start = 16 + subOff;
            if (start + subLen > got) return "";

            var s = Encoding.Unicode.GetString(buf, start, subLen).TrimEnd('\0');
            // 联接存成 \??\D:\Foo 这种 NT 路径前缀，去掉才好在界面上显示
            if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s.Substring(4);
            return s;
        }
        catch (Exception ex)
        {
            Log.Error("junction.read", path, "读取联接目标", ex);
            return "";
        }
    }

    /// <summary>
    /// 建联接。link 必须不存在，或存在且为空目录 —— 非空目录不允许覆盖：
    /// 那意味着用户已经装过东西在那个位置，静默改成联接会把已有文件藏起来。
    /// </summary>
    public static (bool ok, string message) Create(string link, string target)
    {
        try
        {
            link = link.TrimEnd('\\');
            target = target.TrimEnd('\\');

            if (link.Length == 0 || target.Length == 0) return (false, "路径为空");
            if (!Path.IsPathRooted(link) || !Path.IsPathRooted(target)) return (false, "必须是绝对路径");
            if (string.Equals(link, target, StringComparison.OrdinalIgnoreCase)) return (false, "源与目标不能相同");

            // 目标盘必须存在，否则装完才发现写不进去
            var targetRoot = Path.GetPathRoot(target) ?? "";
            if (targetRoot.Length == 0 || !Directory.Exists(targetRoot))
                return (false, $"目标盘 {targetRoot} 不存在");

            Directory.CreateDirectory(target);

            if (Directory.Exists(link))
            {
                if (IsLink(link))
                {
                    var cur = GetTarget(link);
                    return string.Equals(cur, target, StringComparison.OrdinalIgnoreCase)
                        ? (true, "联接已存在，指向同一个目标")
                        : (false, $"该位置已有联接，指向 {cur}；先解除再重建");
                }

                var entries = Directory.EnumerateFileSystemEntries(link).Take(1).ToList();
                if (entries.Count > 0)
                    return (false, "该位置已存在非空目录，不能直接改成联接（先把里面的东西移走）");

                Directory.Delete(link, false);     // 空目录：删掉后重建为联接
            }
            else
            {
                // 父目录可能不存在（Program Files\厂商名\产品名），补出来
                var parent = Path.GetDirectoryName(link);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                Directory.CreateDirectory(link);
            }

            var subst = @"\??\" + target;
            var substBytes = Encoding.Unicode.GetBytes(subst);
            var printBytes = Encoding.Unicode.GetBytes(target);

            // REPARSE_DATA_BUFFER + MountPointReparseBuffer 的扁平原样布局
            var dataLen = 8 + substBytes.Length + 2 + printBytes.Length + 2;
            var buf = new byte[8 + dataLen];

            BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buf, 0);
            BitConverter.GetBytes((ushort)dataLen).CopyTo(buf, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buf, 6);
            BitConverter.GetBytes((ushort)0).CopyTo(buf, 8);                                  // SubstituteNameOffset
            BitConverter.GetBytes((ushort)substBytes.Length).CopyTo(buf, 10);                 // SubstituteNameLength
            BitConverter.GetBytes((ushort)(substBytes.Length + 2)).CopyTo(buf, 12);           // PrintNameOffset
            BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buf, 14);                 // PrintNameLength

            substBytes.CopyTo(buf, 16);
            printBytes.CopyTo(buf, 16 + substBytes.Length + 2);

            using var h = CreateFileW(link, GENERIC_WRITE, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (h.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                Log.Warn("junction.create", link, "打开目录句柄", "fail", $"win32={err}");
                return (false, $"打开目录失败（Win32 {err}），该位置通常需要管理员权限");
            }

            if (!DeviceIoControl(h, FSCTL_SET_REPARSE_POINT, buf, buf.Length, null, 0, out _, IntPtr.Zero))
            {
                var err = Marshal.GetLastWin32Error();
                Log.Warn("junction.create", link, "写入重解析点", "fail", $"win32={err}");
                return (false, $"写重解析点失败（Win32 {err}）");
            }

            Log.Op("junction.create", link, $"指向 {target}", true);
            return (true, "已建立联接");
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Error("junction.create", link, "建立联接", ex);
            return (false, "没有权限在该位置建立联接（需要管理员）");
        }
        catch (Exception ex)
        {
            Log.Error("junction.create", link, "建立联接", ex);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 删除联接本身。只删链接，目标目录里的文件一个不动 —— 这是解除重定向的正确语义。
    /// 传非联接目录进来直接拒绝，避免误删真实文件。
    /// </summary>
    public static (bool ok, string message) Remove(string link)
    {
        try
        {
            if (!IsLink(link)) return (false, "该位置不是联接，未做任何操作");

            // Directory.Delete 对重解析点只发 RemoveDirectory，不会递归删目标内容
            Directory.Delete(link, false);
            Log.Op("junction.remove", link, "删除联接", true);
            return (true, "已解除联接，目标目录内容保留");
        }
        catch (Exception ex)
        {
            Log.Error("junction.remove", link, "删除联接", ex);
            return (false, ex.Message);
        }
    }

    // ---------------- 记录 ----------------

    private static string StoreFile => Path.Combine(Paths.Data, "junction-map.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static List<JunctionRecord> Load()
    {
        try
        {
            if (!File.Exists(StoreFile)) return new List<JunctionRecord>();
            var text = File.ReadAllText(StoreFile);
            return JsonSerializer.Deserialize<List<JunctionRecord>>(text, JsonOpts) ?? new List<JunctionRecord>();
        }
        catch (Exception ex)
        {
            Log.Error("junction.store", StoreFile, "读取联接记录", ex);
            return new List<JunctionRecord>();
        }
    }

    private static void Save(List<JunctionRecord> list)
    {
        try
        {
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(StoreFile, JsonSerializer.Serialize(list, JsonOpts));
        }
        catch (Exception ex) { Log.Error("junction.store", StoreFile, "写入联接记录", ex); }
    }

    public static void Remember(string link, string target, string product)
    {
        var list = Load();
        list.RemoveAll(r => string.Equals(r.Link, link, StringComparison.OrdinalIgnoreCase));
        list.Add(new JunctionRecord
        {
            Link = link,
            Target = target,
            Product = product,
            Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
        });
        Save(list);
    }

    public static void Forget(string link)
    {
        var list = Load();
        list.RemoveAll(r => string.Equals(r.Link, link, StringComparison.OrdinalIgnoreCase));
        Save(list);
    }

    /// <summary>记录里已被用户手工删掉 / 改成真实目录的条目，回显时标注为「已失效」。</summary>
    public static bool IsAlive(JunctionRecord r) => IsLink(r.Link);
}
