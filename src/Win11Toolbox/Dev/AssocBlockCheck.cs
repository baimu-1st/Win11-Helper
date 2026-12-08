using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Win11Toolbox.Core;
using Win11Toolbox.Modules;

namespace Win11Toolbox.Dev;

/// <summary>
/// 「打开方式」屏蔽检查（v0.4.6）。
///
/// 用户现场：在候选程序里关掉百度网盘 / 百度网盘播放器 / HBuilder，右键「打开方式」里照样有。
/// 根因不是注册表写失败，而是**写错了位置** ——
///   Applications\BaiduNetdisk.exe    空壳键（没有 shell\open\command），
///   Applications\BaiduNetdisk.open   真正的登记，NoOpenWith 必须写在这里。
/// 旧版去重时让空壳先占位，开关只作用在空壳上，等于没关。
/// 这个检查把「一个程序在 Applications 下到底有几个登记项、各自有没有 NoOpenWith」摊开，
/// 并可选择做一次「全写 → 回读 → 原样还原」的往返验证。
/// </summary>
public static class AssocBlockCheck
{
    public static void Run(string filter, bool apply)
    {
        var lines = new List<string>();
        void W(string s) { lines.Add(s); Console.WriteLine(s); }

        W("== 「打开方式」候选登记项检查" + (apply ? "（会写入并还原）" : "（只读）") + " ==");
        W("");

        var all = AssocScanner.ScanCandidates();
        var hit = all.Where(c =>
        {
            if (filter.Length == 0) return true;
            return c.Exe.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || c.Keys.Any(k => k.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        if (hit.Count == 0)
        {
            W($"没有匹配「{filter}」的候选。");
            return;
        }

        int multi = all.Count(c => c.KeyCount > 1);
        W($"候选总数 {all.Count}，其中 {multi} 个程序有多条登记项（同 exe 多 ProgID）。");
        W("");

        foreach (var c in hit)
        {
            W($"[{c.Name}]  {c.Exe}");
            W($"  路径    {(c.Path.Length > 0 ? c.Path : "(无 command，空壳条目)")}");
            W($"  登记项  {c.KeyCount} 个：{string.Join("、", c.Keys)}");
            W($"  已屏蔽  {c.BlockDetail}"
                + (c.Blocked ? "  → 全部命中，列表里应消失"
                   : c.Partial ? "  → 部分命中，这就是「关了还能看到」" : "  → 未屏蔽"));

            var noCmd = c.Keys.Where(k => AssocScanner.ResolveExe($@"Applications\{k}").Length == 0).ToList();
            if (noCmd.Count > 0) W($"  空壳    {string.Join("、", noCmd)}（没有 shell\\open\\command）");

            var traces = AssocScanner.FindOpenWithTraces(c);
            W($"  历史痕迹 {traces.Count} 处"
                + (traces.Count > 0 ? "：" + string.Join("、", traces.Take(6).Select(t => t.path.Replace("Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\FileExts", "FileExts") + "\\" + t.name)) : ""));

            if (apply) RoundTrip(c, W);
            W("");
        }

        try
        {
            Paths.EnsureDir(Path.Combine(Paths.Data, "tmp"));
            var p = Path.Combine(Paths.Data, "tmp", $"assocblock-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(p, string.Join("\r\n", lines) + "\r\n", new System.Text.UTF8Encoding(false));
            W("");
            W("log: " + p);
            Console.WriteLine("log: " + p);
        }
        catch (Exception ex)
        {
            Log.Error("dev.assocblock", "写盘", "打开方式登记项检查", ex);
        }
    }

    /// <summary>把该程序全部登记项写成 NoOpenWith，回读，再按原状还原。只动 NoOpenWith 一个值。</summary>
    private static void RoundTrip(AssocScanner.AppCandidate c, Action<string> W)
    {
        var original = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in c.Keys)
            original[k] = Reg.Read(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith").Existed;

        if (original.Values.All(v => v))
        {
            W("  往返    跳过（全部登记项已有 NoOpenWith，直接改会覆盖别人的痕迹，只读展示即可）");
            return;
        }

        try
        {
            foreach (var k in c.Keys)
                Reg.WriteString(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith", "");

            var after = c.Keys.Select(k =>
                Reg.Read(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith").Existed).ToList();
            var ok = after.All(v => v);
            W($"  往返    写 {c.Keys.Count} 项 → 回读 {after.Count(v => v)} 项带 NoOpenWith → "
                + (ok ? "PASS" : "FAIL"));
        }
        finally
        {
            foreach (var (k, existed) in original)
                if (!existed) Reg.DeleteValue(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith");
            var back = c.Keys.Count(k =>
                Reg.Read(Hive.HKCU, $@"Software\Classes\Applications\{k}", "NoOpenWith").Existed);
            W($"  还原    回读 {back} 项仍带 NoOpenWith → {back} == {original.Values.Count(v => v)} → "
                + (back == original.Values.Count(v => v) ? "PASS" : "FAIL"));
        }
    }
}
