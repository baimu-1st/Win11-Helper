using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Win11Toolbox.Core;

public sealed class ElevatedRequest
{
    public string Kind { get; set; } = "";
    public Dictionary<string, string> Args { get; set; } = new();
    public string ResultPath { get; set; } = "";
}

public sealed class ElevatedResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";

    [JsonPropertyName("detail")] public string? Detail { get; set; }
}

/// <summary>
/// 提权通道（需求 2 章 / 已知坑 5）：主进程 asInvoker，个别 HKLM 写入走一次性子进程。
/// 主进程把请求写成 json 交给本 exe 的 --elevated-task 模式，等子进程退出后读结果。
/// UAC 被取消（Win32 1223）时不重试、不静默降级，如实返回原因。
/// </summary>
public static class Elevation
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public static bool IsAdmin()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static ElevatedResult Run(string kind, Dictionary<string, string> args, int timeoutMs = 120_000)
    {
        var id = Guid.NewGuid().ToString("N");
        var reqPath = Path.Combine(Paths.EnsureDir(Paths.Temp), $"elev-{id}.json");
        var resPath = Path.Combine(Paths.Temp, $"elev-{id}.result.json");

        var req = new ElevatedRequest { Kind = kind, Args = args, ResultPath = resPath };
        try
        {
            File.WriteAllText(reqPath, JsonSerializer.Serialize(req, JsonOpts));
        }
        catch (Exception ex)
        {
            Log.Error("elev.prepare", kind, "写提权请求", ex);
            return new ElevatedResult { Ok = false, Message = "无法写入提权请求文件：" + ex.Message };
        }

        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Win11Toolbox.exe");
        Log.Info("elev.start", kind, "请求提权执行", $"args={string.Join(",", args.Select(kv => kv.Key + "=" + kv.Value))}");

        try
        {
            var psi = new ProcessStartInfo(exe, $"--elevated-task \"{reqPath}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc == null) return new ElevatedResult { Ok = false, Message = "提权进程未能启动" };

            if (!proc.WaitForExit(timeoutMs))
            {
                Log.Warn("elev.timeout", kind, "等待提权子进程", "timeout", $"{timeoutMs}ms");
                return new ElevatedResult { Ok = false, Message = "提权操作超时未返回" };
            }

            if (File.Exists(resPath))
            {
                var text = File.ReadAllText(resPath);
                var result = JsonSerializer.Deserialize<ElevatedResult>(text, JsonOpts)
                             ?? new ElevatedResult { Ok = false, Message = "提权结果无法解析" };
                Log.Info("elev.finish", kind, "提权执行结束", result.Ok ? "ok" : "fail");
                if (!result.Ok) Log.Warn("elev.finish", kind, "提权执行失败", "fail", result.Message);
                return result;
            }

            Log.Warn("elev.no-result", kind, "子进程退出但无结果文件", "fail", $"exit={proc.ExitCode}");
            return new ElevatedResult { Ok = false, Message = "提权进程未返回结果（可能被安全软件拦截）" };
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 对话框点了「否」
            Log.Warn("elev.cancelled", kind, "用户取消 UAC", "cancelled");
            return new ElevatedResult { Ok = false, Message = "已取消提权（UAC），操作未执行" };
        }
        catch (Exception ex)
        {
            Log.Error("elev.start", kind, "启动提权进程", ex);
            return new ElevatedResult { Ok = false, Message = "提权启动失败：" + ex.Message };
        }
    }

    /// <summary>子进程入口。返回 true 表示本次进程只处理提权任务，调用方应立即关机。</summary>
    public static bool TryHandleChild(string[] args)
    {
        if (args.Length < 2 || args[0] != "--elevated-task") return false;

        var reqPath = args[1].Trim('"');
        var result = new ElevatedResult { Ok = false, Message = "未知错误" };
        ElevatedRequest? req = null;

        try
        {
            req = JsonSerializer.Deserialize<ElevatedRequest>(File.ReadAllText(reqPath), JsonOpts);
            if (req == null) throw new InvalidOperationException("请求内容为空");
            result = Execute(req);
        }
        catch (Exception ex)
        {
            result = new ElevatedResult { Ok = false, Message = ex.Message, Detail = ex.ToString() };
            Log.Error("elev.child", reqPath, "执行提权任务", ex);
        }
        finally
        {
            try
            {
                if (req != null && req.ResultPath.Length > 0)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(req.ResultPath)!);
                    File.WriteAllText(req.ResultPath, JsonSerializer.Serialize(result, JsonOpts));
                }
            }
            catch (Exception ex)
            {
                Log.Error("elev.child", reqPath, "写提权结果", ex);
            }
        }

        return true;
    }

    private static ElevatedResult Execute(ElevatedRequest req)
    {
        var a = req.Args;
        switch (req.Kind)
        {
            case "reg":
            {
                var hive = Reg.ParseHive(a.GetValueOrDefault("hive", "HKLM"));
                var path = a.GetValueOrDefault("path", "");
                var name = a.TryGetValue("name", out var n) && n.Length > 0 ? n : null;
                var mode = a.GetValueOrDefault("mode", "set");

                if (mode == "delete")
                    return new ElevatedResult { Ok = Reg.DeleteValue(hive, path, name), Message = "已删除值" };
                if (mode == "deletekey")
                {
                    var okDel = Reg.DeleteKeyEx(hive, path, out var err);
                    Log.Op("elev.deletekey", $"{hive}\\{path}", "提权删除整键", okDel, err);
                    return new ElevatedResult
                    {
                        Ok = okDel,
                        Message = okDel ? "已删除注册表项" : "删除失败：" + err
                    };
                }

                var kind = Reg.ParseKind(a.GetValueOrDefault("kind", "dword"));
                object value = kind switch
                {
                    Microsoft.Win32.RegistryValueKind.DWord => int.Parse(a.GetValueOrDefault("value", "0")),
                    Microsoft.Win32.RegistryValueKind.QWord => long.Parse(a.GetValueOrDefault("value", "0")),
                    _ => a.GetValueOrDefault("value", "")
                };
                var ok = Reg.Write(hive, path, name, value, kind);
                Log.Op("elev.reg", $"{hive}\\{path}\\{name ?? "(默认)"}", $"写 {value}", ok);
                return new ElevatedResult { Ok = ok, Message = ok ? "已写入" : "写入失败（见日志）" };
            }

            case "netsh":
            {
                var cmd = a.GetValueOrDefault("command", "");
                var (code, output) = RunCapture("netsh", cmd);
                var ok = code == 0;
                Log.Op("elev.netsh", "netsh " + cmd, "执行防火墙命令", ok, output);
                return new ElevatedResult { Ok = ok, Message = ok ? "已执行" : $"netsh 返回 {code}：{output}", Detail = output };
            }

            case "regbatch":
            {
                // 一次提权写多个值（UAC 只弹一次），任一条失败即整体标记失败并列出
                var json = a.GetValueOrDefault("json", "[]");
                using var doc = JsonDocument.Parse(json);
                int okCount = 0;
                var errors = new List<string>();

                foreach (var op in doc.RootElement.EnumerateArray())
                {
                    var hive = Reg.ParseHive(op.GetProperty("hive").GetString());
                    var path = op.GetProperty("path").GetString() ?? "";
                    var name = op.TryGetProperty("name", out var n) ? n.GetString() : "";
                    var mode = op.TryGetProperty("mode", out var m) ? m.GetString() : "set";

                    if (mode == "delete")
                    {
                        if (Reg.DeleteValue(hive, path, name)) okCount++;
                        else errors.Add($"删除失败 {path}\\{name}");
                        continue;
                    }

                    var kind = Reg.ParseKind(op.GetProperty("kind").GetString());
                    object value = kind switch
                    {
                        Microsoft.Win32.RegistryValueKind.DWord => int.TryParse(op.GetProperty("value").GetString(), out var i) ? i : 0,
                        Microsoft.Win32.RegistryValueKind.QWord => long.TryParse(op.GetProperty("value").GetString(), out var l) ? l : 0L,
                        _ => op.GetProperty("value").GetString() ?? ""
                    };

                    if (Reg.Write(hive, path, name, value, kind)) okCount++;
                    else errors.Add($"写入失败 {path}\\{name}");
                }

                Log.Op("elev.regbatch", "batch", $"批量写入 {okCount} 项", errors.Count == 0, string.Join("; ", errors));
                return new ElevatedResult
                {
                    Ok = errors.Count == 0,
                    Message = errors.Count == 0 ? $"已写入 {okCount} 项" : string.Join("；", errors)
                };
            }

            case "appxroot":
            {
                // 商店应用安装根目录：目录先建出来（只有值没有目录时部署会报 0x80073CF9），再写 HKLM。
                // 一次 UAC 做完两件事，避免弹两次。
                var target = a.GetValueOrDefault("path", "");
                if (target.Length == 0)
                    return new ElevatedResult { Ok = false, Message = "目标路径为空" };

                var dirOk = true;
                var dirErr = "";
                try
                {
                    Directory.CreateDirectory(target);
                }
                catch (Exception ex)
                {
                    dirOk = false;
                    dirErr = "创建目录失败：" + ex.Message;
                }

                var regOk = Reg.Write(Hive.HKLM, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx",
                    "PackageRoot", target, Microsoft.Win32.RegistryValueKind.String);

                var ok = dirOk && regOk;
                Log.Op("elev.appxroot", target, "设置商店应用安装根目录", ok,
                    dirOk ? (regOk ? "ok" : "写注册表失败") : dirErr);

                return new ElevatedResult
                {
                    Ok = ok,
                    Message = ok ? $"已指向 {target}" : (dirErr.Length > 0 ? dirErr : "写入注册表失败（见日志）")
                };
            }

            case "junction":
            {
                // 目录联接：Program Files 下建链接需要管理员，普通用户写不进去。
                // 链接内容落在文件系统上，不能靠 reg 通道，单独开一个任务类型。
                var link = a.GetValueOrDefault("link", "");
                var target = a.GetValueOrDefault("target", "");
                var (okJ, msgJ) = Modules.Junction.Create(link, target);
                Log.Op("elev.junction", link, $"建立联接 → {target}", okJ, msgJ);
                return new ElevatedResult { Ok = okJ, Message = msgJ };
            }

            case "winupdate":
            {
                var mode = a.GetValueOrDefault("mode", "off");
                bool on = mode == "on";
                var ok = Reg.WriteDword(Hive.HKLM,
                    @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", on ? 0 : 1);

                // 关闭：停用并禁用服务；开启：恢复为按需启动
                var actions = on
                    ? new[] { "config wuauserv start= demand", "config DoSvc start= demand", "start wuauserv" }
                    : new[] { "stop wuauserv", "config wuauserv start= disabled", "stop DoSvc", "config DoSvc start= disabled" };

                var details = new List<string>();
                foreach (var act in actions)
                {
                    var (code, output) = RunCapture("sc.exe", act);
                    details.Add($"{act} → {code}");
                    if (code != 0) ok = false;
                }

                Log.Op("elev.winupdate", "WindowsUpdate", on ? "恢复自动更新" : "关闭自动更新", ok, string.Join("; ", details));
                return new ElevatedResult
                {
                    Ok = ok,
                    Message = ok ? (on ? "已恢复自动下载安装" : "已改为只手动检查") : "部分服务操作失败，见日志",
                    Detail = string.Join(Environment.NewLine, details)
                };
            }

            case "service":
            {
                var name = a.GetValueOrDefault("name", "");
                var action = a.GetValueOrDefault("action", "stop");
                var (code, output) = action == "start"
                    ? RunCapture("sc.exe", $"start {name}")
                    : RunCapture("sc.exe", $"config {name} start= disabled");
                Log.Op("elev.service", name, $"服务 {action}", code == 0, output);
                return new ElevatedResult { Ok = code == 0, Message = output, Detail = output };
            }

            case "shellnew":
            {
                // ShellNew 屏蔽/恢复：同层改名，HKCU / HKLM 都可能
                var hive = Reg.ParseHive(a.GetValueOrDefault("hive", "HKLM"));
                var parent = a.GetValueOrDefault("parent", "");
                var oldName = a.GetValueOrDefault("old", "ShellNew");
                var newName = a.GetValueOrDefault("new", "ShellNew.disabled");
                var ok = Reg.RenameKey(hive, parent, oldName, newName);
                Log.Op("elev.shellnew", $"{hive}\\{parent}", $"{oldName} → {newName}", ok);
                return new ElevatedResult { Ok = ok, Message = ok ? "已改名" : "改名失败（见日志）" };
            }

            case "env-system":
            {
                var name = a.GetValueOrDefault("name", "Path");
                var value = a.GetValueOrDefault("value", "");
                var ok = Reg.WriteString(Hive.HKLM,
                    @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment", name, value);
                Log.Op("elev.env", name, "写系统环境变量", ok, $"{value.Length} 字符");
                return new ElevatedResult { Ok = ok, Message = ok ? "已写入系统环境变量" : "写入失败（见日志）" };
            }

            default:
                return new ElevatedResult { Ok = false, Message = "未知提权任务类型：" + req.Kind };
        }
    }

    private static (int code, string output) RunCapture(string exe, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "进程未能启动");
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(30_000);
            return (p.HasExited ? p.ExitCode : -1, output.Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
