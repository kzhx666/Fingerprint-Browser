using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace KZManager;

/// <summary>
/// 22. 批量环境操作引擎 (Batch Engine)。
/// 支持数十/数百个实例的错峰平稳批量启动、批量停止、批量分配代理与批量打标签。
/// </summary>
public static class BatchEngine
{
    public sealed class BatchResult
    {
        public int Total;
        public int Succeeded;
        public int Failed;
        public List<string> Details = new();
    }

    /// <summary>错峰批量启动实例（避免瞬时并发拉爆 CPU/内存）。</summary>
    public static async Task<BatchResult> BatchLaunchAsync(
        IEnumerable<string> names,
        AppConfig cfg,
        int delaySeconds = 2,
        Action<string>? progress = null,
        CancellationToken ct = default)
    {
        var res = new BatchResult { Total = names.Count() };
        foreach (var n in names)
        {
            if (ct.IsCancellationRequested) break;
            progress?.Invoke($"正在启动: {n} ({res.Succeeded + res.Failed + 1}/{res.Total})…");
            var lr = Launcher.Run(n, cfg, progress);
            if (lr.Ok)
            {
                res.Succeeded++;
                res.Details.Add($"{n}: 启动成功 (PID {lr.Pid})");
            }
            else
            {
                res.Failed++;
                res.Details.Add($"{n}: 启动失败 - {lr.Message}");
            }

            if (delaySeconds > 0)
            {
                await Task.Delay(delaySeconds * 1000, ct);
            }
        }
        return res;
    }

    /// <summary>批量停止实例进程（含关联的本地节点代理与转发器）。</summary>
    public static BatchResult BatchStop(IEnumerable<string> names)
    {
        var res = new BatchResult { Total = names.Count() };
        var hasNodeProxy = File.Exists(Paths.NodeProxy);
        foreach (var n in names)
        {
            var killed = ProcessQuery.KillChromeByDataDir(Paths.DataDir(n).TrimEnd('\\'));
            if (hasNodeProxy)
            {
                try { Py.Run(Paths.NodeProxy, "stop", "--workdir", Paths.InstanceDir(n)); }
                catch { }
            }
            try { ProxyRelay.StopFor(Store.LoadProfile(n).proxy ?? ""); }
            catch { }
            res.Succeeded++;
            res.Details.Add($"{n}: 终止 {killed} 个关联进程");
        }
        return res;
    }

    /// <summary>批量修改配置（如修改时区、语言、平台、UA画像等）。</summary>
    public static int BatchUpdate(IEnumerable<string> names, Action<Profile> mutator)
    {
        int count = 0;
        foreach (var n in names)
        {
            var p = Store.LoadProfile(n);
            mutator(p);
            Store.SaveProfile(n, p);
            count++;
        }
        return count;
    }

    /// <summary>为多选普通实例重新随机生成独立 Seed 与平台相容硬件参数（自动跳过 master 主控）。</summary>
    public static (int updated, int skippedMaster) RandomizeFingerprints(IEnumerable<string> names)
    {
        int updated = 0, skipped = 0;
        foreach (var n in names)
        {
            var p = Store.LoadProfile(n);
            if (string.Equals(p.role, "master", StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }
            var seed = Random.Shared.Next(100000, 9999999).ToString();
            var plat = (p.platform ?? "windows").Trim().ToLowerInvariant();
            if (plat != "macos" && plat != "linux") plat = "windows";
            p.seed = seed;
            p.fp_cores = new[] { "4", "8", "12", "16" }[Random.Shared.Next(4)];
            p.fp_memory = new[] { "4", "8" }[Random.Shared.Next(2)];
            if (plat == "macos")
            {
                p.fp_screen = new[] { "1440x900", "1728x1117", "2560x1600" }[Random.Shared.Next(3)];
                p.fp_dpr = "2";
                p.fp_webgl = new[] { "apple", "intel" }[Random.Shared.Next(2)];
            }
            else if (plat == "linux")
            {
                p.fp_screen = new[] { "1920x1080", "2560x1440" }[Random.Shared.Next(2)];
                p.fp_dpr = "1";
                p.fp_webgl = new[] { "mesa", "amd", "nvidia" }[Random.Shared.Next(3)];
            }
            else
            {
                p.fp_screen = new[] { "1920x1080", "2560x1440", "1600x900" }[Random.Shared.Next(3)];
                p.fp_dpr = new[] { "1", "1.25", "1.5" }[Random.Shared.Next(3)];
                p.fp_webgl = new[] { "nvidia", "amd", "intel" }[Random.Shared.Next(3)];
            }
            p.fp_canvas = "on";
            p.fp_audio = "on";
            p.fp_fonts = "on";
            Store.SaveProfile(n, p);
            updated++;
        }
        return (updated, skipped);
    }
}
