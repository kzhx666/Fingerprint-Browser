using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace KZManager;

public static class Paths
{
    /// <summary>程序所在目录。EXE 放在 KZProfiles 根目录时，这就是根。</summary>
    public static string Root { get; private set; } =
        AppContext.BaseDirectory.TrimEnd('\\');

    public static void SetRoot(string root) => Root = root.TrimEnd('\\');

    public static string ConfigFile => Path.Combine(Root, "manager.json");
    public static string NodesFile => Path.Combine(Root, "nodes.json");
    public static string NodeProxy => Path.Combine(Root, "node-proxy.py");
    public static string SnapshotPy => Path.Combine(Root, "snapshot.py");
    public static string BackupPy => Path.Combine(Root, "backup.py");
    public static string SyncPy => Path.Combine(Root, "sync-data.py");
    public static string SetPref => Path.Combine(Root, "set-pref.py");
    public static string SelfTestHtml => Path.Combine(Root, "指纹自检.html");
    public static string BackupDir => Path.Combine(Root, "_backup");
    public static string SnapDir => Path.Combine(Root, "_snapshots");

    public static string InstanceDir(string name) => Path.Combine(Root, name);
    public static string DataDir(string name) => Path.Combine(InstanceDir(name), "Data");
    public static string IconsDir => Path.Combine(Root, "icons");
    public static string IconPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        // 只允许 icon-NN，防路径穿越
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^icon-\d{2}$")) return "";
        var p = Path.Combine(IconsDir, id + ".ico");
        return File.Exists(p) ? p : "";
    }
    public static string IconPng(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^icon-\d{2}$")) return "";
        var p = Path.Combine(IconsDir, id + ".png");
        return File.Exists(p) ? p : "";
    }
    public static string ProfileDir(string name) => Path.Combine(DataDir(name), "Default");
    public static string ProfileJson(string name) => Path.Combine(InstanceDir(name), "profile.json");
}

public static class Json
{
    public static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static readonly JsonSerializerOptions Loose = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF');
            return JsonSerializer.Deserialize<T>(text, Loose);
        }
        catch { return null; }
    }

    public static void Write<T>(string path, T value)
        => File.WriteAllText(path, JsonSerializer.Serialize(value, Pretty),
                              new UTF8Encoding(false));
}

public static class Store
{
    public static AppConfig LoadConfig()
    {
        var cfg = Json.Read<AppConfig>(Paths.ConfigFile) ?? new AppConfig();
        // 便携模式自适应探测：如果程序所在目录下有 App\chrome.exe，优先使用本地相对路径
        var localApp = Path.Combine(Paths.Root, "App", "chrome.exe");
        if (File.Exists(localApp))
        {
            cfg.chromeExe = localApp;
        }
        else if (!File.Exists(cfg.chromeExe))
        {
            // 回退尝试上级或下级目录中的 App\chrome.exe
            var siblingApp = Path.Combine(Paths.Root, "..", "App", "chrome.exe");
            if (File.Exists(siblingApp))
                cfg.chromeExe = Path.GetFullPath(siblingApp);
        }
        return cfg;
    }

    public static void SaveConfig(AppConfig cfg) => Json.Write(Paths.ConfigFile, cfg);

    public static Profile LoadProfile(string name)
    {
        var p = Json.Read<Profile>(Paths.ProfileJson(name)) ?? new Profile { name = name };
        try
        {
            // Decrypt secrets on read. Decrypt() passes legacy plaintext
            // through unchanged, so existing profiles keep working.
            p.proxy = SecurityVault.Decrypt(p.proxy ?? "");
            if (p.accounts is not null)
                foreach (var a in p.accounts)
                {
                    a.PasswordMemo = SecurityVault.Decrypt(a.PasswordMemo ?? "");
                    a.TwoFactorSecret = SecurityVault.Decrypt(a.TwoFactorSecret ?? "");
                }
        }
        catch { }
        return p;
    }

    public static void SaveProfile(string name, Profile p)
    {
        var v = PathGuard.ValidateName(name);
        if (v != null) throw new ArgumentException("实例名不合法: " + v);
        var dir = Paths.InstanceDir(name);
        if (!PathGuard.IsUnder(Paths.Root, dir)) throw new ArgumentException("越界路径");
        // Clone so callers keep plaintext in memory; disk holds ciphertext.
        var onDisk = p.Clone();
        onDisk.name = name;
        try
        {
            if (!string.IsNullOrEmpty(onDisk.proxy))
                onDisk.proxy = SecurityVault.Encrypt(onDisk.proxy);
            if (onDisk.accounts is not null)
                foreach (var a in onDisk.accounts)
                {
                    if (!string.IsNullOrEmpty(a.PasswordMemo))
                        a.PasswordMemo = SecurityVault.Encrypt(a.PasswordMemo);
                    if (!string.IsNullOrEmpty(a.TwoFactorSecret))
                        a.TwoFactorSecret = SecurityVault.Encrypt(a.TwoFactorSecret);
                }
        }
        catch { }
        Directory.CreateDirectory(dir);
        Json.Write(Paths.ProfileJson(name), onDisk);
    }

    public static List<string> ListInstances()
    {
        var list = new List<string>();
        if (!Directory.Exists(Paths.Root)) return list;
        foreach (var d in Directory.GetDirectories(Paths.Root))
        {
            if (File.Exists(Path.Combine(d, "profile.json")))
                list.Add(Path.GetFileName(d));
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    /// <summary>按用户自定义顺序返回；不在顺序表里的追加到末尾（字母序）。</summary>
    public static List<string> ListInstancesOrdered(AppConfig cfg)
    {
        var all = ListInstances();
        if (cfg.order is null || cfg.order.Count == 0) return all;

        var known = new HashSet<string>(all, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var n in cfg.order)
            if (known.Contains(n)) result.Add(n);

        foreach (var n in all)
            if (!result.Contains(n, StringComparer.OrdinalIgnoreCase)) result.Add(n);
        return result;
    }

    /// <summary>把当前顺序写回 manager.json。</summary>
    public static void SaveOrder(AppConfig cfg, IEnumerable<string> names)
    {
        cfg.order = names.ToList();
        SaveConfig(cfg);
    }

    /// <summary>重命名实例：改目录、order、备份/快照子目录、快捷方式参数。</summary>
    public static bool RenameInstance(string oldName, string newName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(newName)) { error = "新名称为空"; return false; }
        if (oldName == newName) return true;
        var vOld = PathGuard.ValidateName(oldName);
        if (vOld != null) { error = "原实例名称不合法: " + vOld; return false; }
        var vNew = PathGuard.ValidateName(newName);
        if (vNew != null) { error = "新实例名称不合法: " + vNew; return false; }
        var oldDir = Paths.InstanceDir(oldName);
        var newDir = Paths.InstanceDir(newName);
        if (!PathGuard.IsUnder(Paths.Root, oldDir) || !PathGuard.IsUnder(Paths.Root, newDir))
        { error = "越界路径"; return false; }
        if (!Directory.Exists(oldDir)) { error = "原实例目录不存在"; return false; }
        if (Directory.Exists(newDir)) { error = "已存在同名实例：" + newName; return false; }

        // 关掉该实例，避免文件被占用 / 内存态覆盖
        try { ProcessQuery.KillChromeByDataDir(Paths.DataDir(oldName)); }
        catch { }

        try
        {
            Directory.Move(oldDir, newDir);
        }
        catch (Exception e) { error = "重命名目录失败：" + e.Message; return false; }

        // profile.json 里的 name 字段同步（SaveProfile 也会做，这里先写防漏）
        try
        {
            var pj = Paths.ProfileJson(newName);
            if (File.Exists(pj))
            {
                var p = Json.Read<Profile>(pj);
                if (p is not null) { p.name = newName; Json.Write(pj, p); }
            }
        }
        catch { }

        // manager.json 的 order
        try
        {
            var cfg = LoadConfig();
            if (cfg.order is not null)
            {
                for (int i = 0; i < cfg.order.Count; i++)
                    if (string.Equals(cfg.order[i], oldName, StringComparison.OrdinalIgnoreCase))
                        cfg.order[i] = newName;
                SaveConfig(cfg);
            }
        }
        catch { }

        // 备份 / 快照目录里的实例子目录
        foreach (var root in new[] { Paths.BackupDir, Paths.SnapDir })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var batch in Directory.GetDirectories(root))
                {
                    var src = Path.Combine(batch, oldName);
                    var dst = Path.Combine(batch, newName);
                    if (Directory.Exists(src) && !Directory.Exists(dst))
                        try { Directory.Move(src, dst); } catch { }
                }
            }
            catch { }
        }

        // 所有 .lnk：改 --launch "旧名" 和 --user-data-dir 里的旧路径
        try { Shortcut.RenameInAllShortcuts(oldName, newName); }
        catch { }

        return true;
    }

    public static string ExtractNodeName(string link)
    {
        if (string.IsNullOrWhiteSpace(link)) return "";
        var s = link.Trim();
        var hash = s.LastIndexOf('#');
        if (hash >= 0 && hash + 1 < s.Length)
        {
            var frag = s[(hash + 1)..].Trim();
            if (frag.Length > 0)
            {
                try { return Uri.UnescapeDataString(frag).Trim(); }
                catch { return frag; }
            }
        }
        if (s.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var body = s[8..].Split('#')[0].Trim();
                int pad = (4 - body.Length % 4) % 4;
                if (pad > 0) body += new string('=', pad);
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(body));
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("ps", out var ps))
                {
                    var v = (ps.GetString() ?? "").Trim();
                    if (v.Length > 0) return v;
                }
            }
            catch { }
        }
        return "";
    }

    public static string BuildNodeLabel(string link, string? name = null)
    {
        var nm = string.IsNullOrWhiteSpace(name) ? ExtractNodeName(link) : name.Trim();
        var s = (link ?? "").Trim();
        string basePart = "";
        try
        {
            var scheme = s.Contains("://") ? s[..s.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant() : "";
            var noFrag = s.Split('#')[0].Split('?')[0];
            if (scheme == "vmess")
            {
                var body = noFrag[8..];
                int pad = (4 - body.Length % 4) % 4;
                if (pad > 0) body += new string('=', pad);
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(body));
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var add = doc.RootElement.TryGetProperty("add", out var aEl) ? aEl.GetString() : "";
                var pt = doc.RootElement.TryGetProperty("port", out var pEl) ? pEl.ToString() : "";
                if (!string.IsNullOrEmpty(add)) basePart = $"vmess {add}:{pt}";
            }
            else if (scheme.Length > 0)
            {
                var rest = noFrag[(scheme.Length + 3)..];
                var at = rest.LastIndexOf('@');
                var hostPort = at >= 0 ? rest[(at + 1)..] : rest;
                var slash = hostPort.IndexOf('/');
                if (slash >= 0) hostPort = hostPort[..slash];
                if (hostPort.Length > 0) basePart = $"{scheme} {hostPort}";
            }
        }
        catch { }
        if (nm.Length > 0 && basePart.Length > 0) return $"{nm} · {basePart}";
        if (nm.Length > 0) return nm;
        return basePart.Length > 0 ? basePart : s;
    }

    public static string NodeDisplayName(string spec, Dictionary<string, string>? nodeByLink = null)
    {
        var s = (spec ?? "").Trim();
        if (s.Length == 0) return "";
        if (nodeByLink is not null && nodeByLink.TryGetValue(s, out var lbl) && !string.IsNullOrWhiteSpace(lbl))
            return lbl;
        return s.Contains("://") ? BuildNodeLabel(s) : s;
    }

    public static List<NodeEntry> LoadNodes()
    {
        var list = Json.Read<List<NodeEntry>>(Paths.NodesFile) ?? new List<NodeEntry>();
        bool changed = false;
        foreach (var n in list)
        {
            if (string.IsNullOrWhiteSpace(n.link)) continue;
            if (string.IsNullOrWhiteSpace(n.name))
            {
                var ext = ExtractNodeName(n.link);
                if (!string.IsNullOrEmpty(ext))
                {
                    n.name = ext;
                    n.label = BuildNodeLabel(n.link, ext);
                    changed = true;
                }
            }
            if (string.IsNullOrWhiteSpace(n.label))
            {
                n.label = BuildNodeLabel(n.link, n.name);
                changed = true;
            }
        }
        if (changed)
        {
            try { SaveNodes(list); } catch { }
        }
        return list;
    }

    static readonly object _nodesLock = new();

    public static void SaveNodes(List<NodeEntry> nodes)
    {
        lock (_nodesLock)
        {
            var tmp = Paths.NodesFile + ".tmp";
            Json.Write(tmp, nodes);
            File.Move(tmp, Paths.NodesFile, true);
        }
    }
}

public static class Py
{
    static ProcessStartInfo MakePsi(string script, string[] args)
    {
        var psi = new ProcessStartInfo("python")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";
        psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>跑 python 脚本，返回 (退出码, 标准输出, 标准错误)。</summary>
    public static (int code, string stdout, string stderr) Run(string script, params string[] args)
    {
        var psi = MakePsi(script, args);
        try
        {
            using var p = Process.Start(psi)!;
            var so = p.StandardOutput.ReadToEnd();
            var se = p.StandardError.ReadToEnd();
            p.WaitForExit(120_000);
            return (p.HasExited ? p.ExitCode : -1, so, se);
        }
        catch (Exception e)
        {
            return (-1, "", e.Message);
        }
    }

    /// <summary>支持取消令牌的异步 python 调用（用户切换节点时可立即终止旧检测）。</summary>
    public static async Task<(int code, string stdout, string stderr)> RunAsync(
        string script, CancellationToken ct, params string[] args)
    {
        var psi = MakePsi(script, args);
        try
        {
            using var p = Process.Start(psi)!;
            var soTask = p.StandardOutput.ReadToEndAsync(ct);
            var seTask = p.StandardError.ReadToEndAsync(ct);
            using var reg = ct.Register(() =>
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            });
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(35_000);
            try
            {
                await p.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var so = await soTask.ConfigureAwait(false);
            var se = await seTask.ConfigureAwait(false);
            return (p.HasExited ? p.ExitCode : -1, so, se);
        }
        catch (OperationCanceledException)
        {
            return (-2, "", "canceled");
        }
        catch (Exception e)
        {
            return (-1, "", e.Message);
        }
    }

    /// <summary>流式逐行读取 python 标准输出（用于批量并发 IP 检测实时更新 UI）。</summary>
    public static async Task<int> StreamLinesAsync(
        string script, CancellationToken ct, Action<string> onLine, params string[] args)
    {
        var psi = MakePsi(script, args);
        try
        {
            using var p = Process.Start(psi)!;
            using var reg = ct.Register(() =>
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            });
            var seTask = p.StandardError.ReadToEndAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                var line = await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                if (line.Length > 0) onLine(line);
            }
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            try { await seTask.ConfigureAwait(false); } catch { }
            return p.HasExited ? p.ExitCode : -1;
        }
        catch (OperationCanceledException)
        {
            try { /* process killed by registration */ } catch { }
            return -2;
        }
        catch
        {
            return -1;
        }
    }
}

public static class Fingerprint
{
    static readonly Dictionary<string, string> PlatformMap = new()
    {
        ["macos"] = "MacIntel",
        ["windows"] = "Win32",
        ["linux"] = "Linux x86_64",
    };

    /// <summary>剥掉 ;q=0.9 这类权重，Chromium 的 --accept-lang 会自己重新生成。</summary>
    public static string PlainLang(string lang)
        => string.Join(",", lang.Split(',')
            .Select(x => x.Split(';')[0].Trim())
            .Where(x => x.Length > 0));

    /// <summary>代理 URI 校验。返回 false 时 err 说明原因。</summary>
    public static bool ValidProxy(string proxy, out string err)
    {
        err = "";
        if (string.IsNullOrWhiteSpace(proxy)) return true;
        if (!Uri.TryCreate(proxy, UriKind.Absolute, out var u))
        { err = "不是合法 URI"; return false; }
        var s = u.Scheme.ToLowerInvariant();
        if (s is not ("http" or "https" or "socks5" or "socks" or "socks4" or "quic"))
        { err = "不支持的 scheme: " + u.Scheme; return false; }
        if (string.IsNullOrEmpty(u.Host))
        { err = "缺少主机地址"; return false; }
        if (u.Port <= 0 || u.Port > 65535)
        { err = "端口无效"; return false; }
        // 带账号密码但没 @host 的残链（如 socks5://u:p:）
        if (proxy.Contains(":") && !proxy.Contains("@") && u.UserInfo.Length == 0
            && s.StartsWith("socks"))
        {
            var tail = proxy.Substring(proxy.IndexOf("//") + 2);
            if (tail.Count(c => c == ':') >= 2)
            { err = "疑似不完整的带认证链接（缺 @host:port）"; return false; }
        }
        return true;
    }

    public static string WebRtcPolicy(Profile p)
    {
        var w = (p.webrtc ?? "").Trim();
        if (w.Length > 0) return w;
        // 默认 strict：即使没绑节点（靠全局链路出国）也不暴露本地接口。
        // 之前直连时返回 public -> default_public_interface_only，
        // WebRTC 会露本机网卡信息，Google 可拿它辅助判地区。
        return "strict";
    }

    /// <summary>为实例计算稳定的本地 CDP 调试端口（9300-9799），若已配置固定端口则直接使用。</summary>
    public static int CdpPortFor(string name, Profile? p = null)
    {
        if (p is not null && p.cdpPort >= 1024 && p.cdpPort <= 65535)
            return p.cdpPort;
        unchecked
        {
            uint h = 2166136261u;
            foreach (char ch in (name ?? ""))
                h = (h ^ ch) * 16777619u;
            return 9300 + (int)(h % 500);
        }
    }

    public static string BuildArgs(string name, Profile p, string chromeExe)
    {
        var cfg = Store.LoadConfig();
        var a = new List<string>
        {
            $"--user-data-dir=\"{Paths.DataDir(name)}\""
        };
        // 所有要关的 feature 累积到这里，最后合并成一个
        // --disable-features=...，避免多份开关互相覆盖。
        var _disabledFeatures = new List<string>();
        if (!string.IsNullOrEmpty(p.name)) a.Add($"--profile-name=\"{p.name}\"");

        // 侧边栏 "+" 需要能调起管理器的添加框，状态按钮需要自检页与出口摘要
        var mgrPath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrEmpty(mgrPath) && System.IO.File.Exists(mgrPath))
            a.Add($"--kz-manager=\"{mgrPath}\"");
        var exitSummary = ProxyPrecheck.Display(name);
        if (!string.IsNullOrEmpty(exitSummary) && exitSummary != "—")
            a.Add($"--kz-exit-info=\"{exitSummary.Replace("\"", "")}\"");
        if (File.Exists(Paths.SelfTestHtml))
            a.Add($"--kz-selftest-url=\"{SelfTestUrl(name, p)}\"");

        if (cfg.enableCdp)
            a.Add($"--remote-debugging-port={CdpPortFor(name, p)}");
        if (p.mouseGestures)
            a.Add("--mouse-gestures");
        if (!cfg.doubleClickCloseTab)
            a.Add("--no-dblclick-tab-close");
        if (!cfg.wheelSwitchTab)
            a.Add("--no-wheel-switch-tabs");
        if (!cfg.keepLastTab)
            a.Add("--no-keep-last-tab");
        if (!cfg.narrowTabs)
            a.Add("--no-narrow-tabs");
        if (string.Equals(cfg.bookmarkOpenMode, "current", StringComparison.OrdinalIgnoreCase))
            a.Add("--bookmarks-current-tab");
        else if (string.Equals(cfg.bookmarkOpenMode, "new_bg", StringComparison.OrdinalIgnoreCase))
            a.Add("--bookmarks-bg-tab");
        if (!cfg.superDrag)
            a.Add("--no-super-drag");
        else if (!string.IsNullOrWhiteSpace(cfg.superDragSearch) &&
                 !string.Equals(cfg.superDragSearch.Trim(), "https://www.google.com/search?q=", StringComparison.Ordinal))
            a.Add($"--super-drag-search={cfg.superDragSearch.Trim()}");

        // 主控浏览器只用来共享数据，不做任何伪装
        bool isMaster = string.Equals(p.role, "master", StringComparison.OrdinalIgnoreCase);
        if (!isMaster)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(p.seed ?? "", @"^\d+$"))
                a.Add($"--fingerprint={p.seed}");
            if (!string.IsNullOrEmpty(p.platform) && p.platform != "host")
                a.Add($"--fingerprint-platform={p.platform}");
            if (!string.IsNullOrEmpty(p.timezone)) a.Add($"--timezone={p.timezone}");

            // 19/20 全局 UA 画像生效（仅在非 default 时附加）
            if (!string.IsNullOrEmpty(cfg.uaProfile) &&
                !string.Equals(cfg.uaProfile, "default", StringComparison.OrdinalIgnoreCase) &&
                ProductFeatures.UaProfiles.TryGetValue(cfg.uaProfile, out var customUa) &&
                !string.IsNullOrEmpty(customUa))
            {
                a.Add($"--user-agent=\"{customUa}\"");
            }

            if (!string.IsNullOrEmpty(p.lang))
            {
                var plain = PlainLang(p.lang);
                if (plain.Length > 0)
                {
                    a.Add($"--accept-lang={plain}");
                    a.Add($"--fingerprint-lang={plain}");

                    var first = plain.Split(',')[0].Trim();
                    if (first.Length > 0) a.Add($"--lang={first}");
                }
            }
            bool hasProxyOrNode = !string.IsNullOrEmpty(p.proxy) || !string.IsNullOrEmpty(p.node);
            if (!string.IsNullOrEmpty(p.proxy))
            {
                a.Add($"--proxy-server={p.proxy}");
            }
            if (hasProxyOrNode)
            {
                // ---- 网络隔离默认策略（对 proxy 与 node 节点均统一生效）----
                _disabledFeatures.Add("DnsOverHttps");
                _disabledFeatures.Add("AsyncDns");
                a.Add("--webrtc-ip-handling-policy=disable_non_proxied_udp");

                // 国内直连分流白名单（受 p.cnBypass 控制；开启 Kill Switch 时强制全走代理不直连）
                bool useKillSwitch = p.killSwitch || cfg.globalKillSwitch;
                if (p.cnBypass && !useKillSwitch)
                {
                    var rules = new List<string>
                    {
                        "*.cn", "*.com.cn", "*.net.cn", "*.org.cn", "*.gov.cn", "*.edu.cn",
                        "*bili*", "*hdslb*", "*acgvideo*", "*acg.tv*",
                        "*taobao*", "*tmall*", "*alipay*", "*alicdn*", "*aliyun*", "*alibaba*",
                        "*1688*", "*cainiao*", "*ele.me*", "*fliggy*", "*dingtalk*", "*amap*", "*autonavi*",
                        "*qq.com*", "*gtimg*", "*qpic*", "*qlogo*", "*tencent*", "*wechat*",
                        "*weixin*", "*tenpay*", "*myqcloud*",
                        "*baidu*", "*bdstatic*", "*baidupcs*", "*hao123*", "*tieba*", "*iqiyi*",
                        "*douyin*", "*bytedance*", "*zijie*", "*toutiao*", "*feishu*", "*pstatp*", "*snssdk*", "*volces*",
                        "*kuaishou*", "*yximgs*", "*gifshow*",
                        "*jd.com*", "*360buy*", "*jdcloud*", "*jcloudcache*",
                        "*163.com*", "*126.net*", "*netease*", "*youdao*", "*ydstatic*",
                        "*weibo*", "*sina*",
                        "*zhihu*", "*zhimg*",
                        "*xiaohongshu*", "*xhscdn*",
                        "*meituan*", "*dianping*",
                        "*pinduoduo*", "*yangkeduo*",
                        "*youku*", "*sohu*", "*douyu*", "*huya*", "*mgtv*", "*cctv*", "*ifeng*", "*xinhuanet*", "*people.com*",
                        "*csdn*", "*gitee*", "*cnblogs*", "*oschina*", "*juejin*", "*v2ex*", "*segmentfault*",
                        "*12306*", "*chinamobile*", "*10010*", "*189.cn*", "*unionpay*", "*icbc*", "*ccb*", "*boc*", "*abchina*", "*cmbchina*",
                        "*wps*", "*kdocs*",
                        "<local>", "127.0.0.1", "localhost"
                    };

                    try
                    {
                        var customFile = Path.Combine(Paths.Root, "cn_bypass_domains.txt");
                        if (File.Exists(customFile))
                        {
                            foreach (var line in File.ReadAllLines(customFile))
                            {
                                var rule = line.Trim();
                                if (rule.Length > 0 && !rule.StartsWith("#") && !rules.Contains(rule))
                                    rules.Add(rule);
                            }
                        }
                        else
                        {
                            File.WriteAllText(customFile,
                                "# 自定义国内直连分流白名单 (每行一条规则，支持 * 通配符)\n" +
                                "# 示例:\n" +
                                "# *mycompany.com*\n" +
                                "# 10.0.0.0/8\n");
                        }
                    }
                    catch { }

                    var cnBypass = string.Join(";", rules);
                    a.Add($"--proxy-bypass-list=\"{cnBypass}\"");
                }
            }

            if (System.Text.RegularExpressions.Regex.IsMatch(p.fp_cores ?? "", @"^\d+$"))
                a.Add($"--fp-cores={p.fp_cores}");
            if (System.Text.RegularExpressions.Regex.IsMatch(p.fp_memory ?? "", @"^\d+$"))
            {
                var memInt = Math.Min(8, int.Parse(p.fp_memory!));
                a.Add($"--fp-memory={memInt}");
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(p.fp_screen ?? "", @"^\d+x\d+$"))
                a.Add($"--fp-screen={p.fp_screen}");
            if (System.Text.RegularExpressions.Regex.IsMatch(p.fp_dpr ?? "", @"^[\d.]+$"))
                a.Add($"--fp-dpr={p.fp_dpr}");
            if (!string.IsNullOrEmpty(p.fp_canvas)) a.Add($"--fp-canvas={p.fp_canvas}");
            if (!string.IsNullOrEmpty(p.fp_webgl)) a.Add($"--fp-webgl={p.fp_webgl}");
            if (!string.IsNullOrEmpty(p.fp_audio)) a.Add($"--fp-audio={p.fp_audio}");
            if (!string.IsNullOrEmpty(p.fp_fonts) && p.fp_fonts != "on")
                a.Add($"--fp-fonts={p.fp_fonts}");
            if (!string.IsNullOrEmpty(p.fp_dnt)) a.Add($"--fp-dnt={p.fp_dnt}");
            if (!string.IsNullOrEmpty(p.fp_touch)) a.Add($"--fp-touch={p.fp_touch}");
            if (!string.IsNullOrEmpty(p.geo)) a.Add($"--fp-geo={p.geo}");
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(p.rows ?? "", @"^\d+$"))
            a.Add($"--bookmark-bar-rows={p.rows}");

        _disabledFeatures.Add("DiceHeaderVersion2");
        _disabledFeatures.Add("NetworkServiceSandbox");
        if (_disabledFeatures.Count > 0)
            a.Add("--disable-features=" + string.Join(",", _disabledFeatures));
        // 28 实例级 DNS（默认关）
        var dnsArgs = FinalFeatures.DnsArgs(p, Store.LoadConfig());
        if (!string.IsNullOrEmpty(dnsArgs)) a.Add(dnsArgs);
        a.Add("--no-first-run");
        a.Add("--no-default-browser-check");

        // 侧边栏开关与特性控制
        if (string.Equals(p.sidebar, "off", StringComparison.OrdinalIgnoreCase))
        {
            a.Add("--disable-sidebar");
        }
        else
        {
            a.Add("--enable-sidebar");
        }

        // 上次没正常退出（exit_type=Crashed）时，Chromium 会弹「恢复页面」气泡。
        // 管理器虽然已经改成优雅关闭，但强杀/断电/任务管理器结束任务还是会留下痕迹。
        a.Add("--hide-crash-restore-bubble");
        if (!string.IsNullOrEmpty(p.extra)) a.Add(p.extra);
        return string.Join(" ", a);
    }

    public static string SelfTestUrl(string name, Profile p)
    {
        var q = new List<string>();
        void Add(string k, string v)
        {
            if (!string.IsNullOrWhiteSpace(v))
                q.Add($"{k}={Uri.EscapeDataString(v.Trim())}");
        }
        Add("seed", p.seed);
        Add("platform", p.platform);
        Add("timezone", p.timezone);
        Add("lang", p.lang);
        Add("screen", p.fp_screen);
        Add("dpr", p.fp_dpr);
        Add("cores", p.fp_cores);
        Add("memory", p.fp_memory);
        Add("geo", p.geo);
        Add("fonts", p.fp_fonts);
        Add("webrtc", WebRtcPolicy(p));
        var url = "file:///" + Paths.SelfTestHtml.Replace('\\', '/');
        return q.Count > 0 ? url + "?" + string.Join("&", q) : url;
    }
}
