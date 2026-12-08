#if DEBUG
using System.IO;
using System.Text;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 开发期端到端验证：右键菜单风格「Win11 ⇄ Win10」双向切换。
///
/// 为什么需要这个装置：v0.4.4 及更早版本只写/删旧 CLSID {86ca1aa0-…}，
/// 2026-11 安全更新（KB5132061）后系统改看新 CLSID {51668040-…}，
/// 于是「切到 Win10 没反应」「切回 Win11 切不回来」同时出现，而单元式的档位自检
/// 只看档位形状，发现不了这种「形状对、实际无效」的问题。
///
/// 用法：Win11Toolbox.exe --ctxtest
/// 会真实改写 HKCU 下两处 CLSID，跑完自动还原成进入时的状态（不重启资源管理器，
/// 所以屏幕上看不出变化，只验证注册表与档位判定）。
/// 结果写 data\tmp\ctxtest-&lt;时间戳&gt;.log。
/// </summary>
public static class CtxMenuCheck
{
    private sealed record KeyState(bool RootExists, bool InprocExists);

    public static void Run()
    {
        var lines = new List<string> { $"右键菜单风格双向切换  {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };
        var oldPath = OptimizeCatalog.CtxClsidOld;
        var newPath = OptimizeCatalog.CtxClsidNew;

        var oldBefore = Probe(oldPath);
        var newBefore = Probe(newPath);
        var levelBefore = AppConfig.I.Optimize.Levels.TryGetValue("ctxClassic", out var lv) ? lv : -1;
        var originBefore = AppConfig.I.Optimize.Originals.TryGetValue("ctxClassic", out var org) ? org : null;

        lines.Add("── 进入时的实际状态 ──");
        lines.Add($"  旧 CLSID {oldPath}");
        lines.Add($"    键存在={oldBefore.RootExists}  InprocServer32={oldBefore.InprocExists}");
        lines.Add($"  新 CLSID {newPath}");
        lines.Add($"    键存在={newBefore.RootExists}  InprocServer32={newBefore.InprocExists}");
        lines.Add($"  系统是否已接管新 CLSID（HKLM 有注册）={Reg.Exists(Hive.HKLM, newPath)}");
        lines.Add($"  Detect={OptimizeCatalog.Get("ctxClassic")?.Detect()}  CtxClassicMenu={OptimizeCatalog.CtxClassicMenu()}");

        var item = OptimizeCatalog.Get("ctxClassic");
        if (item == null)
        {
            lines.Add("[FAIL] 找不到 ctxClassic 项");
            Finish(lines, false);
            return;
        }

        bool allOk = true;
        try
        {
            // ① 切到 Win11 风格：两处 CLSID 都必须消失
            var r0 = OptimizeService.Apply(item, 0);
            var a0 = new[] { Probe(oldPath), Probe(newPath) };
            var ok0 = r0.Ok && !a0[0].RootExists && !a0[1].RootExists
                      && item.Detect() == 0 && !OptimizeCatalog.CtxClassicMenu();
            allOk &= ok0;
            lines.Add("");
            lines.Add($"[{(ok0 ? "PASS" : "FAIL")}] 切到 Windows 11 风格");
            lines.Add($"  返回：ok={r0.Ok} msg={r0.Message}");
            lines.Add($"  旧键存在={a0[0].RootExists}  新键存在={a0[1].RootExists}  Detect={item.Detect()}  经典菜单={OptimizeCatalog.CtxClassicMenu()}");

            // ② 切到 Win10 风格：两处 InprocServer32 都必须建出来
            var r1 = OptimizeService.Apply(item, 1);
            var b0 = new[] { Probe(oldPath), Probe(newPath) };
            var ok1 = r1.Ok && b0[0].InprocExists && b0[1].InprocExists
                      && item.Detect() == 1 && OptimizeCatalog.CtxClassicMenu();
            allOk &= ok1;
            lines.Add("");
            lines.Add($"[{(ok1 ? "PASS" : "FAIL")}] 切到 Windows 10 风格");
            lines.Add($"  返回：ok={r1.Ok} msg={r1.Message}");
            lines.Add($"  旧 InprocServer32={b0[0].InprocExists}  新 InprocServer32={b0[1].InprocExists}  Detect={item.Detect()}  经典菜单={OptimizeCatalog.CtxClassicMenu()}");

            // ③ 再切回 Win11：验「能变回来」—— 这正是用户报的那条
            var r2 = OptimizeService.Apply(item, 0);
            var c0 = new[] { Probe(oldPath), Probe(newPath) };
            var ok2 = r2.Ok && !c0[0].RootExists && !c0[1].RootExists
                      && item.Detect() == 0 && !OptimizeCatalog.CtxClassicMenu();
            allOk &= ok2;
            lines.Add("");
            lines.Add($"[{(ok2 ? "PASS" : "FAIL")}] 再切回 Windows 11 风格（回归用户反馈）");
            lines.Add($"  返回：ok={r2.Ok} msg={r2.Message}");
            lines.Add($"  旧键存在={c0[0].RootExists}  新键存在={c0[1].RootExists}  Detect={item.Detect()}  经典菜单={OptimizeCatalog.CtxClassicMenu()}");
        }
        catch (Exception ex)
        {
            allOk = false;
            lines.Add("[FAIL] 异常：" + ex);
        }
        finally
        {
            Restore(oldPath, oldBefore);
            Restore(newPath, newBefore);
            if (levelBefore >= 0) AppConfig.I.Optimize.Levels["ctxClassic"] = levelBefore;
            else AppConfig.I.Optimize.Levels.Remove("ctxClassic");
            if (originBefore != null) AppConfig.I.Optimize.Originals["ctxClassic"] = originBefore;
            else AppConfig.I.Optimize.Originals.Remove("ctxClassic");
            AppConfig.I.Save();

            var after = new[] { Probe(oldPath), Probe(newPath) };
            var restored = after[0] == oldBefore && after[1] == newBefore;
            allOk &= restored;
            lines.Add("");
            lines.Add($"[{(restored ? "PASS" : "FAIL")}] 还原进入时的状态");
            lines.Add($"  旧：{after[0]}  （原 {oldBefore}）");
            lines.Add($"  新：{after[1]}  （原 {newBefore}）");
        }

        Finish(lines, allOk);
    }

    private static KeyState Probe(string clsidPath)
        => new(Reg.Exists(Hive.HKCU, clsidPath),
               Reg.Exists(Hive.HKCU, clsidPath + @"\InprocServer32"));

    private static void Restore(string clsidPath, KeyState state)
    {
        if (state.InprocExists)
            Reg.Write(Hive.HKCU, clsidPath + @"\InprocServer32", null, "", Microsoft.Win32.RegistryValueKind.String);
        else if (!state.RootExists)
            Reg.DeleteKey(Hive.HKCU, clsidPath, recursive: true);
        else
            Reg.DeleteKey(Hive.HKCU, clsidPath + @"\InprocServer32", recursive: true);
    }

    private static void Finish(List<string> lines, bool ok)
    {
        lines.Insert(0, ok ? "结论：PASS 双向切换与还原均正常" : "结论：FAIL 见下方明细");
        try
        {
            Paths.EnsureDir(Paths.Temp);
            var path = Path.Combine(Paths.Temp, $"ctxtest-{Paths.Stamp()}.log");
            File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
            Log.Info("dev.ctxtest", "ctxClassic", "右键菜单风格双向切换", ok ? "ok" : "fail");
            Console.WriteLine(string.Join(Environment.NewLine, lines));
        }
        catch (Exception ex)
        {
            Log.Error("dev.ctxtest", "ctxClassic", "写入探针结果失败", ex);
        }
    }
}
#endif
