using System.IO;
using System.Text;

namespace KZManager;

/// <summary>读写 Chrome++ 配置文件 (chrome++.ini)，统一管理标签增强与老板键等便携选项。</summary>
public static class ChromePlusIni
{
    public sealed class Settings
    {
        public bool RightClickClose { get; set; }
        public bool OpenUrlNewTab { get; set; } = true;
        public bool HoverTab { get; set; }
        public bool ShowPassword { get; set; } = true;
        public string BossKey { get; set; } = "";
    }

    public static string? ResolvePath(string? chromeExe)
    {
        if (string.IsNullOrWhiteSpace(chromeExe)) return null;
        var dir = Path.GetDirectoryName(chromeExe);
        if (string.IsNullOrWhiteSpace(dir)) return null;
        return Path.Combine(dir, "chrome++.ini");
    }

    public static Settings Load(string? chromeExe)
    {
        var s = new Settings();
        var path = ResolvePath(chromeExe);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return s;
        try
        {
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('[')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var k = line[..eq].Trim().ToLowerInvariant();
                var v = line[(eq + 1)..].Trim();
                switch (k)
                {
                    case "right_click_close": s.RightClickClose = v == "1"; break;
                    case "open_url_new_tab":  s.OpenUrlNewTab = v != "0"; break;
                    case "hover_tab":         s.HoverTab = v == "1"; break;
                    case "show_password":     s.ShowPassword = v != "0"; break;
                    case "boss_key":          s.BossKey = v; break;
                }
            }
        }
        catch { }
        return s;
    }

    public static bool Save(string? chromeExe, Settings s)
    {
        var path = ResolvePath(chromeExe);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["right_click_close"] = s.RightClickClose ? "1" : "0",
                ["open_url_new_tab"]  = s.OpenUrlNewTab ? "1" : "0",
                ["hover_tab"]         = s.HoverTab ? "1" : "0",
                ["show_password"]     = s.ShowPassword ? "1" : "0",
                ["boss_key"]          = (s.BossKey ?? "").Trim(),
                // 双击关标签/滚轮切标签由 KZ 内核原生处理（含时间戳防漏与手势防弹窗），避免重复触发
                ["double_click_close"] = "0",
                ["wheel_tab"]          = "0",
                ["wheel_tab_when_press_rbutton"] = "0",
                ["keep_last_tab"]      = "0",
                ["open_bookmark_new_tab"] = "0",
            };

            var lines = File.ReadAllLines(path, Encoding.UTF8).ToList();
            for (int i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(';') || trimmed.StartsWith('[')) continue;
                var eq = lines[i].IndexOf('=');
                if (eq <= 0) continue;
                var key = lines[i][..eq].Trim();
                if (updates.TryGetValue(key, out var val))
                    lines[i] = $"{key}={val}";
            }
            File.WriteAllLines(path, lines, new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }
}
