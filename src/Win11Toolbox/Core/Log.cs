using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Win11Toolbox.Core;

/// <summary>
/// 结构化运行日志（明文 JSONL，按天切分，默认保留 7 天）。
///
/// 每行固定字段：
///   ts     时间
///   lvl    INFO / WARN / ERROR
///   scene  触发场景（如 opt.apply / cm.block / ctxmenu.block / thumbnail.run）
///   target 操作对象（注册表路径、文件路径、后缀、动作名）
///   action 操作内容（写入什么值、移动到哪里）
///   result ok / skip / fail / cancelled 及必要的量化结果
///   error  异常文本（无异常为 null）
///   pid    进程号（提权子进程另起一行，便于串起来看）
///
/// 设计取舍：同步追加写，不排队。本程序所有写操作都是低频人工触发，
/// 日志丢失比日志慢更严重；高频操作（缩略图逐文件）只记汇总，不逐条记。
/// </summary>
public static class Log
{
    private const int KeepDays = 7;
    private const int RingCapacity = 1000;

    private static readonly object Gate = new();
    private static readonly Queue<string> Ring = new();
    private static string _dir = "";
    private static int _pid;

    public static string Dir => _dir;
    public static string TodayFile => _dir.Length == 0 ? "" : Path.Combine(_dir, DateTime.Now.ToString("yyyy-MM-dd") + ".log");

    public static void Init(string dataDir)
    {
        _dir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(_dir);
        _pid = Environment.ProcessId;
        Cleanup();
        Info("app.start", "Win11Toolbox.exe", "进程启动", $"pid={_pid}");
    }

    public static void Info(string scene, string target, string action, string result = "ok")
        => Write("INFO", scene, target, action, result, null);

    public static void Warn(string scene, string target, string action, string result, string? error = null)
        => Write("WARN", scene, target, action, result, error);

    public static void Error(string scene, string target, string action, Exception ex, string? result = null)
        => Write("ERROR", scene, target, action, result ?? "fail", ex.ToString());

    public static void Error(string scene, string target, string action, string error, string? result = null)
        => Write("ERROR", scene, target, action, result ?? "fail", error);

    public static void Op(string scene, string target, string action, bool ok, string? detail = null)
        => Write(ok ? "INFO" : "ERROR", scene, target, action, ok ? "ok" : "fail", ok ? null : detail);

    private static void Write(string lvl, string scene, string target, string action, string result, string? error)
    {
        string line;
        try
        {
            line = JsonSerializer.Serialize(new
            {
                ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                lvl,
                scene,
                target,
                action,
                result,
                error,
                pid = _pid
            });
        }
        catch
        {
            return;
        }

        lock (Gate)
        {
            Ring.Enqueue(line);
            while (Ring.Count > RingCapacity) Ring.Dequeue();
            try
            {
                if (_dir.Length > 0)
                    File.AppendAllText(TodayFile, line + Environment.NewLine);
            }
            catch
            {
                // 日志本身失败不得影响主流程（磁盘满 / 只读目录）
            }
        }

        Debug.WriteLine(line);
    }

    /// <summary>日志页只读尾部，避免一次读入整月日志。</summary>
    public static string[] Tail(int count = 300)
    {
        lock (Gate) return Ring.Reverse().Take(count).Reverse().ToArray();
    }

    public static string[] Files()
    {
        try
        {
            if (_dir.Length == 0 || !Directory.Exists(_dir)) return Array.Empty<string>();
            return Directory.GetFiles(_dir, "*.log").OrderByDescending(f => f).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private static void Cleanup()
    {
        try
        {
            var limit = DateTime.Now.AddDays(-KeepDays);
            foreach (var f in Directory.GetFiles(_dir, "*.log"))
            {
                if (File.GetLastWriteTime(f) < limit)
                    File.Delete(f); // 仅清理超过保留期的本程序日志
            }
        }
        catch { }
    }
}
