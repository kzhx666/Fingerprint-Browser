using System;
using System.Collections.Generic;

namespace KZManager;

/// <summary>
/// 6. 指纹冲突精准诊断器。
/// 跨维度检查语言、时区、出口地区、地理位置、平台与硬件参数的相容性，
/// 明确指出风控判定矛盾原因并给出修改建议。
/// </summary>
public static class FingerprintDiagnostic
{
    public sealed class DiagnosticItem
    {
        public string Level { get; set; } = "info"; // ok / warning / error
        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
        public string Suggestion { get; set; } = "";
    }

    public sealed class DiagnosticReport
    {
        public int RiskScore { get; set; } // 0=安全, 100=极度高危
        public bool Passed { get; set; }
        public List<DiagnosticItem> Items { get; set; } = new();
    }

    public static DiagnosticReport Diagnose(Profile p, ProxyPrecheck.Result? precheck = null)
    {
        var rep = new DiagnosticReport { RiskScore = 0, Passed = true };

        void Add(string level, string title, string detail, string suggestion, int riskWeight)
        {
            rep.Items.Add(new DiagnosticItem {
                Level = level,
                Title = title,
                Detail = detail,
                Suggestion = suggestion
            });
            if (level == "error") { rep.RiskScore += riskWeight; rep.Passed = false; }
            else if (level == "warning") { rep.RiskScore += (riskWeight / 2); }
        }

        // 1. 平台与 WebGL 显卡一致性 (Windows / macOS / Linux 全矩阵)
        var plat = (p.platform ?? "windows").ToLowerInvariant();
        var gl = (p.fp_webgl ?? "").ToLowerInvariant();
        if (plat == "macos" && (gl.Contains("nvidia") || gl.Contains("amd") || gl.Contains("mesa")))
        {
            Add("error", "系统与显卡驱动特征致命冲突",
                $"当前声明为 macOS 系统，但 WebGL 显卡配置为 {p.fp_webgl}（现代 macOS 不存在该显卡驱动栈）",
                "请将 WebGL 显卡改为 apple (Apple Silicon Metal) 或 intel (Intel Mac)", 35);
        }
        else if (plat == "windows" && (gl == "apple" || gl == "mesa"))
        {
            Add("error", "系统与显卡驱动特征冲突",
                $"当前声明为 Windows 系统，但 WebGL 显卡配置为 {p.fp_webgl}（Windows D3D11 不可能出现 Apple Metal / Linux Mesa）",
                "请将 WebGL 显卡改为 nvidia / amd / intel 或留空自动派生", 35);
        }
        else if (plat == "linux" && gl == "apple")
        {
            Add("error", "系统与显卡驱动特征冲突",
                "当前声明为 Linux 系统，但 WebGL 显卡配置为 apple (Metal)",
                "请将 WebGL 显卡改为 mesa / intel / amd / nvidia", 30);
        }

        // 1b. W3C deviceMemory 上限与桌面触控点数检查
        if (int.TryParse(p.fp_memory, out var memGb) && memGb > 8)
        {
            Add("error", "deviceMemory 超出 W3C 8GB 规范上限",
                $"当前配置内存为 {memGb} GB，而真实 Chrome 遵循 W3C 规范最高仅报告 8 GB，高值极易被反爬识别",
                "请将 fp_memory 限制在 2 / 4 / 8", 25);
        }
        if (int.TryParse(p.fp_touch, out var touchPts) && touchPts > 0)
        {
            Add("warning", "桌面环境配置了非零触控点数",
                $"当前 maxTouchPoints = {touchPts}，普通桌面浏览器通常为 0",
                "建议留空或设为 0（仅模拟触屏设备时开启）", 10);
        }
        if (string.Equals(p.fp_dnt, "1", StringComparison.OrdinalIgnoreCase))
        {
            Add("warning", "DoNotTrack (DNT=1) 易增加指纹唯一性",
                "真实 Chrome 默认不发送 DNT（navigator.doNotTrack = null），主动开启反而更显眼",
                "建议保持留空/原生状态", 8);
        }

        // 2. 平台与 DPR 屏幕缩放一致性
        if (double.TryParse(p.fp_dpr, out var dprVal))
        {
            if (plat == "macos" && Math.Abs(dprVal - 2.0) > 0.01 && Math.Abs(dprVal - 1.0) > 0.01)
            {
                Add("warning", "macOS 屏幕缩放率异常",
                    $"macOS Retina 屏幕原生 DPR 通常为 2.0，当前为 {p.fp_dpr}",
                    "建议将 DPR 设置为 2.0 以符合真实 Mac Retina 显示", 10);
            }
        }

        // 3. 目标地区（实测真实出口 IP）与 时区/语言一致性
        var expReg = ProxyPrecheck.EffectiveTargetRegion(p, precheck);
        var declReg = string.IsNullOrWhiteSpace(p.region) ? "" : ProxyPrecheck.NormalizeRegion(p.region);
        var tz = (p.timezone ?? "").ToLowerInvariant();

        if (!string.IsNullOrEmpty(expReg) && !string.IsNullOrEmpty(declReg) &&
            !string.Equals(expReg, declReg, StringComparison.OrdinalIgnoreCase))
        {
            Add("error", "声明地区与实测出口 IP 国家不符",
                $"实测节点真实出口国家为 {expReg}，但实例声明地区仍为 {declReg}",
                $"可点「一键修复冲突」根据真实出口 IP 自动调整为 {expReg} 地区配置", 25);
        }

        if (!string.IsNullOrEmpty(expReg) && !TimezoneMatchesRegion(tz, expReg))
        {
            Add("error", "时区与出口 IP 地区冲突",
                $"真实出口 IP 地区为 {expReg}，但当前时区为 {(string.IsNullOrWhiteSpace(p.timezone) ? "空" : p.timezone)}",
                $"可点「一键修复冲突」根据真实出口 IP 自动调整时区、语言与坐标", 25);
        }

        // 4. 语言与目标地区一致性
        var lang = (p.lang ?? "").ToLowerInvariant();
        if (!string.IsNullOrEmpty(expReg) && !LangMatchesRegion(lang, expReg))
        {
            Add("warning", "首选语言与出口 IP 地区不匹配",
                $"真实出口 IP 地区为 {expReg}，当前首选语言为 {(string.IsNullOrWhiteSpace(p.lang) ? "空" : p.lang)}，目标网站可能据此风控",
                $"可点「一键修复冲突」自动对齐 {expReg} 常用语言", 15);
        }

        // 5. WebRTC 与代理防泄漏检查
        var webrtc = (p.webrtc ?? "").ToLowerInvariant();
        bool hasProxy = !string.IsNullOrEmpty(p.proxy) || !string.IsNullOrEmpty(p.node);
        if (hasProxy && (webrtc == "direct" || webrtc == "off"))
        {
            Add("warning", "WebRTC 本地私网 IP 泄漏风险",
                "配置了代理，但 WebRTC 处于直连/未拦截模式，可能会向 STUN 服务器暴露真实网卡内网 IP",
                "建议将 WebRTC 策略设为 strict (禁用非代理UDP) 或 proxy", 20);
        }

        var reg = expReg;
        // 6. 预检实际出口 IP 联动核验
        if (precheck is not null && precheck.Ok && !string.IsNullOrEmpty(precheck.Country))
        {
            if (!string.IsNullOrEmpty(reg) && !string.Equals(reg, precheck.Country, StringComparison.OrdinalIgnoreCase))
            {
                Add("error", "代理出口国家与实例声明地区不符",
                    $"实例声明地区为 {reg}，但代理实际探测出口国家为 {precheck.Country} (IP: {precheck.Ip})",
                    "请更换匹配地区的代理节点，或使用「地域自动匹配」联动更新实例配置", 30);
            }
        }

        rep.RiskScore = Math.Min(100, rep.RiskScore);
        if (rep.Items.Count == 0)
        {
            Add("ok", "各维度指纹逻辑相容", "未发现软硬件、网络或地区维度的逻辑矛盾。", "继续保持当前方案。", 0);
        }

        return rep;
    }

    /// <summary>一键自动修复常见高危/告警指纹冲突（严格基于真实出口 IP 地区，不按名字猜测）。</summary>
    public static List<string> AutoFix(Profile p, ProxyPrecheck.Result? livePrecheck = null)
    {
        var fixes = new List<string>();
        var plat = (p.platform ?? "windows").ToLowerInvariant();
        var gl = (p.fp_webgl ?? "").ToLowerInvariant();

        if (plat == "macos" && (gl.Contains("nvidia") || gl.Contains("amd") || gl.Contains("mesa")))
        {
            p.fp_webgl = "apple";
            fixes.Add("WebGL 显卡已修正为 apple (macOS Apple Silicon Metal)");
        }
        else if (plat == "windows" && (gl == "apple" || gl == "mesa"))
        {
            p.fp_webgl = "nvidia";
            fixes.Add("WebGL 显卡已修正为 nvidia (Windows D3D11)");
        }
        else if (plat == "linux" && gl == "apple")
        {
            p.fp_webgl = "mesa";
            fixes.Add("WebGL 显卡已修正为 mesa (Linux OpenGL)");
        }

        if (int.TryParse(p.fp_memory, out var memGb) && memGb > 8)
        {
            p.fp_memory = "8";
            fixes.Add($"deviceMemory 已从 {memGb} GB 收敛至 W3C 上限 8 GB");
        }

        if (int.TryParse(p.fp_touch, out var touchPts) && touchPts > 0)
        {
            p.fp_touch = "";
            fixes.Add("maxTouchPoints 已恢复桌面默认 0");
        }

        if (string.Equals(p.fp_dnt, "1", StringComparison.OrdinalIgnoreCase))
        {
            p.fp_dnt = "";
            fixes.Add("doNotTrack 已恢复浏览器原生 (null)");
        }

        if (plat == "macos" && double.TryParse(p.fp_dpr, out var dprVal) &&
            Math.Abs(dprVal - 2.0) > 0.01 && Math.Abs(dprVal - 1.0) > 0.01)
        {
            p.fp_dpr = "2";
            fixes.Add($"macOS DPR 已从 {p.fp_dpr} 修正为 2 (Retina)");
        }

        bool hasProxy = !string.IsNullOrEmpty(p.proxy) || !string.IsNullOrEmpty(p.node);
        var webrtc = (p.webrtc ?? "").ToLowerInvariant();
        if (hasProxy && (webrtc == "direct" || webrtc == "off" || string.IsNullOrEmpty(webrtc)))
        {
            p.webrtc = "strict";
            fixes.Add("WebRTC 策略已加固为 strict（防止私网 IP 泄漏）");
        }

        if (livePrecheck is not null && livePrecheck.Ok && !string.IsNullOrWhiteSpace(livePrecheck.Country))
        {
            var prevReg = p.region;
            var prevTz = p.timezone;
            ProxyPrecheck.ApplyResultToProfile(p, livePrecheck);
            if (!string.Equals(prevReg, p.region, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(prevTz, p.timezone, StringComparison.OrdinalIgnoreCase))
            {
                fixes.Add($"已按节点真实出口 IP ({livePrecheck.Ip} · {livePrecheck.Country}) 修正地区={p.region}、时区={p.timezone}、语言={p.lang}");
            }
            return fixes;
        }

        var targetReg = ProxyPrecheck.EffectiveTargetRegion(p);
        var tz = (p.timezone ?? "").ToLowerInvariant();
        var lang = (p.lang ?? "").ToLowerInvariant();
        var declReg = string.IsNullOrWhiteSpace(p.region) ? "" : ProxyPrecheck.NormalizeRegion(p.region);

        ProxyPrecheck.ExitRecord? cachedExit = null;
        if (!string.IsNullOrEmpty(p.name)) ProxyPrecheck.LoadAll().TryGetValue(p.name, out cachedExit);

        if (!string.IsNullOrEmpty(targetReg) &&
            (!string.Equals(declReg, targetReg, StringComparison.OrdinalIgnoreCase) ||
             !TimezoneMatchesRegion(tz, targetReg) ||
             !LangMatchesRegion(lang, targetReg)))
        {
            SmartFingerprint.ApplyRegionDefaults(p, targetReg);
            if (cachedExit is not null && string.Equals(cachedExit.country, targetReg, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(cachedExit.timezone)) p.timezone = cachedExit.timezone;
                if (!string.IsNullOrWhiteSpace(cachedExit.geo)) p.geo = cachedExit.geo;
            }
            fixes.Add($"已按实测出口地区 ({targetReg}) 自动修正地区={p.region}、时区={p.timezone}、语言={p.lang}");
        }

        return fixes;
    }

    static bool TimezoneMatchesRegion(string tzLower, string reg) => reg switch
    {
        "US" => tzLower.StartsWith("america/") && !tzLower.Contains("toronto") && !tzLower.Contains("vancouver"),
        "JP" => tzLower.Contains("tokyo"),
        "KR" => tzLower.Contains("seoul"),
        "GB" => tzLower.Contains("london"),
        "DE" => tzLower.Contains("berlin"),
        "FR" => tzLower.Contains("paris"),
        "HK" => tzLower.Contains("hong_kong"),
        "TW" => tzLower.Contains("taipei"),
        "SG" => tzLower.Contains("singapore"),
        "CA" => tzLower.Contains("toronto") || tzLower.Contains("vancouver"),
        "AU" => tzLower.StartsWith("australia/"),
        "NL" => tzLower.Contains("amsterdam"),
        _ => true,
    };

    static bool LangMatchesRegion(string langLower, string reg)
    {
        if (string.IsNullOrWhiteSpace(langLower)) return false;
        return reg switch
        {
            "US" or "GB" or "CA" or "AU" => !langLower.StartsWith("zh") && !langLower.StartsWith("ja") && !langLower.StartsWith("ko"),
            "JP" => langLower.StartsWith("ja") || langLower.StartsWith("en"),
            "KR" => langLower.StartsWith("ko"),
            "DE" => langLower.StartsWith("de") || langLower.StartsWith("en"),
            "FR" => langLower.StartsWith("fr") || langLower.StartsWith("en"),
            "NL" => langLower.StartsWith("nl") || langLower.StartsWith("en"),
            "HK" or "TW" => langLower.StartsWith("zh-hk") || langLower.StartsWith("zh-tw") || langLower.StartsWith("en"),
            _ => true,
        };
    }
}
