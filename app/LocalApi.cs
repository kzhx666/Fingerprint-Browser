using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Linq;

namespace KZManager;

/// <summary>
/// 15: 本地 automation API。只监听 127.0.0.1，供 Playwright/脚本/外部工具
/// 批量控制实例。--api [port] 启动（默认 8790），不弹主窗口。
/// 端点：GET /instances, /health, /score；POST /launch?name=, /stop?name=
/// </summary>
public static class LocalApi
{
    static HttpListener? _listener;
    static CancellationTokenSource? _cts;
    static string _token = "";

    // P0-1: 每次启动生成随机令牌，写入 _api-token（仅本机可读），
    // 所有请求必须带 ?token= 或 X-KZ-Token 头，否则 401。
    static string TokenPath => System.IO.Path.Combine(Paths.Root, "_api-token");

    static string EnsureToken()
    {
        if (_token.Length > 0) return _token;
        try
        {
            if (System.IO.File.Exists(TokenPath))
            {
                _token = System.IO.File.ReadAllText(TokenPath).Trim();
                ProtectTokenFile(TokenPath);
            }
        }
        catch { }
        if (_token.Length < 16)
        {
            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            try
            {
                System.IO.File.WriteAllText(TokenPath, _token);
                ProtectTokenFile(TokenPath);
            }
            catch { }
        }
        return _token;
    }

    /// <summary>P2-9: 限制令牌文件的 Windows ACL 权限，仅允许当前用户读取，其他用户无权访问。</summary>
    static void ProtectTokenFile(string path)
    {
        if (!OperatingSystem.IsWindows() || !System.IO.File.Exists(path)) return;
        try
        {
            var user = Environment.UserName;
            var psi = new System.Diagnostics.ProcessStartInfo("icacls.exe",
                $"\"{path}\" /inheritance:r /grant:r \"{user}\":(F)")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }

    // P0-2: 会改变状态的端点，必须 POST
    static readonly HashSet<string> Mutating = new(StringComparer.OrdinalIgnoreCase)
    {
        "/launch", "/stop", "/import", "/rotate", "/template", "/loadset",
        "/warmup", "/screenshot", "/benchmark", "/export",
        "/proxies/import", "/proxies/test", "/align", "/cookies/inject", "/cookies/export",
        "/sync/start", "/sync/stop", "/tile", "/type", "/clean",
        "/batch/launch", "/batch/stop", "/userscripts/inject", "/rpa/run"
    };

    public static void Start(int port = 8790)
    {
        var tok = EnsureToken();
        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try { _listener.Start(); }
        catch (Exception e)
        {
            Console.Error.WriteLine("LocalApi 启动失败: " + e.Message);
            return;
        }
        Console.Error.WriteLine($"LocalApi listening on 127.0.0.1:{port}");
        Console.Error.WriteLine($"LocalApi token loaded from {TokenPath} (fingerprint: {(tok.Length > 6 ? tok.Substring(0, 6) : tok)}...)");
        _ = Task.Run(() => Loop(_cts.Token));
    }

    public static void Stop()
    {
        try { _cts?.Cancel(); _listener?.Stop(); _listener?.Close(); }
        catch { }
    }

    static async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    static void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.ContentType = "application/json; charset=utf-8";
        // P0-2: 不再返回 Access-Control-Allow-Origin: *（避免任意网页跨域调用本地 API）
        object payload;
        int code = 200;
        try
        {
            // P2-9: 优先从请求头提取令牌 (X-KZ-Token 或 Authorization: Bearer <token>)，
            // 避免令牌在 URL、代理日志、浏览器历史中泄露。
            string supplied = req.Headers["X-KZ-Token"] ?? "";
            if (string.IsNullOrEmpty(supplied))
            {
                var authHdr = req.Headers["Authorization"] ?? "";
                if (authHdr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    supplied = authHdr.Substring(7).Trim();
            }
            if (string.IsNullOrEmpty(supplied))
            {
                supplied = req.QueryString["token"] ?? "";
            }
            if (!FixedTimeEquals(supplied, EnsureToken()))
            {
                res.StatusCode = 401;
                var b = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"unauthorized: token required\"}");
                res.ContentLength64 = b.Length;
                try { res.OutputStream.Write(b, 0, b.Length); res.OutputStream.Close(); } catch { }
                return;
            }
            var path0 = req.Url?.AbsolutePath ?? "/";
            // P0-2: 状态变更端点必须 POST，GET 不能改状态
            if (Mutating.Contains(path0) &&
                !string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 405;
                var b = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"method not allowed: use POST\"}");
                res.ContentLength64 = b.Length;
                try { res.OutputStream.Write(b, 0, b.Length); res.OutputStream.Close(); } catch { }
                return;
            }
            var path = req.Url?.AbsolutePath ?? "/";
            var q = req.QueryString;
            var name = q["name"] ?? "";
            // P0-3: 任何带 name 的端点先校验，拒绝 ../ 绝对路径等
            if (name.Length > 0 && PathGuard.ValidateName(name) is string nameErr)
            {
                code = 400;
                payload = new { ok = false, error = "invalid name: " + nameErr };
                Write(res, payload, code);
                return;
            }
            switch (path)
            {
                case "/instances":
                    var list = new List<object>();
                    foreach (var n in Store.ListInstances())
                    {
                        var p = Store.LoadProfile(n);
                        list.Add(new { name = n, seed = p.seed, platform = p.platform,
                                       timezone = p.timezone, proxy = Mask(p.proxy),
                                       cdpPort = Fingerprint.CdpPortFor(n, p),
                                       running = ProcessQuery.ChromeDataDirs().ContainsKey(Paths.DataDir(n).TrimEnd('\\')) });
                    }
                    payload = new { ok = true, instances = list };
                    break;
                case "/launch":
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    var lr = Launcher.Run(name, Store.LoadConfig(), _ => { });
                    payload = new { ok = lr.Ok, name, pid = lr.Pid, cdpPort = lr.CdpPort, error = lr.Ok ? "" : (lr.Message ?? "launch failed") };
                    break;
                case "/stop":
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    var killed = ProcessQuery.KillChromeByDataDir(Paths.DataDir(name).TrimEnd('\\'));
                    payload = new { ok = true, name, killed };
                    break;
                case "/health":
                    payload = new { ok = true, kernel = KernelSelfCheck.Check().Note,
                                    time = DateTime.Now.ToString("o") };
                    break;
                case "/score":
                    var rep = HealthScore.Evaluate(Store.LoadConfig());
                    payload = new { ok = true, average = rep.Average,
                                    items = rep.Items };
                    break;
                case "/export":   // 17 批量导出
                    var names = q["names"];
                    var sel = string.IsNullOrEmpty(names)
                        ? Store.ListInstances()
                        : names.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0);
                    var file = ProductFeatures.ExportBundle(sel);
                    ProductFeatures.Log("export", string.Join(",", sel));
                    payload = new { ok = true, file, count = sel.Count() };
                    break;
                case "/import":   // 17 批量导入
                    var src = q["file"] ?? "";
                    if (string.IsNullOrEmpty(src) || !System.IO.File.Exists(src))
                    { code = 400; payload = new { ok = false, error = "missing/invalid file" }; break; }
                    var ow = string.Equals(q["overwrite"], "true", StringComparison.OrdinalIgnoreCase);
                    var (cnt, errs) = ProductFeatures.ImportBundle(src, ow);
                    ProductFeatures.Log("import", src);
                    payload = new { ok = errs.Count == 0, count = cnt, errors = errs };
                    break;
                case "/rotate":   // 16 代理轮换
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    var np = ProductFeatures.RotateProxy(name);
                    payload = new { ok = np is not null, name, rotated = np is not null };
                    break;
                case "/warmup":   // 18 Cookie 预热
                    int wp = 8791;
                    if (int.TryParse(q["cdp"] ?? "", out var wpp)) wp = wpp;
                    var wr = ProductFeatures.Warmup(wp).GetAwaiter().GetResult();
                    payload = new { ok = wr.ok, visited = wr.visited, sites = wr.sites, error = wr.error };
                    break;
                case "/audit":    // 21 日志审计
                    var ad = System.IO.Path.Combine(Paths.Root, "_audit");
                    var lines = new List<string>();
                    if (System.IO.Directory.Exists(ad))
                        foreach (var f in System.IO.Directory.GetFiles(ad, "*.jsonl").OrderByDescending(x => x).Take(3))
                            lines.AddRange(System.IO.File.ReadAllLines(f).TakeLast(50));
                    payload = new { ok = true, recent = lines.TakeLast(50).ToList() };
                    break;
                case "/ua":       // 19/20 UA 画像
                    payload = new { ok = true, profiles = ProductFeatures.UaProfiles.Keys.ToList(),
                                    current = Store.LoadConfig().uaProfile };
                    break;
                case "/templates":  // 27 配置模板
                    payload = new { ok = true, templates = FinalFeatures.Templates };
                    break;
                case "/template":   // 27 套用模板
                    var tk = q["key"] ?? "";
                    var applied = !string.IsNullOrEmpty(name) && FinalFeatures.ApplyTemplate(name, tk);
                    payload = new { ok = applied, name, key = tk };
                    break;
                                case "/proxies":    // 10 代理池列表
                    var pool = ProxyManager.LoadPool().Select(x => new {
                        x.Id, x.Name, x.Type, x.Host, x.Port,
                        Proxy = x.MaskedUri(), x.Group, x.Region,
                        x.LatencyMs, x.Alive, x.LastChecked, x.AssignedCount
                    });
                    payload = new { ok = true, proxies = pool };
                    break;
                case "/proxies/import":  // 10 批量导入代理
                    string rawText = "";
                    if (req.HasEntityBody)
                    {
                        using var sr = new System.IO.StreamReader(req.InputStream, req.ContentEncoding);
                        rawText = sr.ReadToEnd();
                    }
                    if (string.IsNullOrEmpty(rawText)) rawText = q["text"] ?? "";
                    var (nImp, nDup, pErrs) = ProxyManager.ImportText(rawText, q["group"] ?? "默认");
                    payload = new { ok = pErrs.Count == 0, imported = nImp, duplicates = nDup, errors = pErrs };
                    break;
                case "/proxies/test":    // 10 代理测速
                    var pNodes = ProxyManager.LoadPool();
                    ProxyManager.BatchTestAsync(pNodes).GetAwaiter().GetResult();
                    payload = new { ok = true, tested = pNodes.Count };
                    break;
                case "/diagnose":   // 6 指纹冲突诊断
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    var dp = Store.LoadProfile(name);
                    var diagRep = FingerprintDiagnostic.Diagnose(dp);
                    payload = new { ok = true, riskScore = diagRep.RiskScore, passed = diagRep.Passed, items = diagRep.Items };
                    break;
                case "/align":      // 8 地域网络自动联动
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    var ap = Store.LoadProfile(name);
                    var (aOk, aIp, aCountry, aTz, aLang, aGeo, aErr) = ProxyPrecheck.AutoAlignRegion(ap.proxy, ap);
                    if (aOk) Store.SaveProfile(name, ap);
                    payload = new { ok = aOk, ip = aIp, country = aCountry, timezone = aTz, lang = aLang, geo = aGeo, error = aErr };
                    break;
                case "/connect":    // 24 自动化框架直连代码
                    int cPort = !string.IsNullOrEmpty(name)
                        ? Fingerprint.CdpPortFor(name, Store.LoadProfile(name))
                        : 9222;
                    if (int.TryParse(q["port"] ?? "", out var cp)) cPort = cp;
                    var connInfo = FrameworkConnector.GetConnectionInfo(name, cPort);
                    payload = new { ok = true, cdpPort = cPort, info = connInfo };
                    break;
                case "/tile":       // 20 窗口多屏网格平铺
                    int cols = 0;
                    if (int.TryParse(q["cols"] ?? "", out var co)) cols = co;
                    var tiledCount = WindowTiler.TileWindows(cols);
                    payload = new { ok = true, tiled = tiledCount };
                    break;
                case "/clean":      // 17 环境存储细粒度清理
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    bool clCache = !string.Equals(q["cache"], "false", StringComparison.OrdinalIgnoreCase);
                    bool clIdb = string.Equals(q["idb"], "true", StringComparison.OrdinalIgnoreCase);
                    bool clSw = string.Equals(q["sw"], "true", StringComparison.OrdinalIgnoreCase);
                    var clRep = StorageCleaner.Clean(name, clCache, clIdb, clSw);
                    payload = new { ok = true, bytesFreed = clRep.BytesFreed, filesDeleted = clRep.FilesDeleted, targets = clRep.CleanedTargets };
                    break;
                case "/sync/status": // 18 同步器状态
                    payload = new { ok = true, running = ActionSynchronizer.IsRunning, master = ActionSynchronizer.MasterInstance, paused = ActionSynchronizer.IsPaused, slaves = ActionSynchronizer.ActiveSlaves };
                    break;
                case "/sync/start":  // 18 启动同步器
                    var masterName = q["master"] ?? name;
                    if (string.IsNullOrEmpty(masterName)) { code = 400; payload = new { ok = false, error = "missing master" }; break; }
                    var slavesRaw = q["slaves"] ?? "";
                    var slaveList = string.IsNullOrWhiteSpace(slavesRaw)
                        ? Store.ListInstances().Where(x => !string.Equals(x, masterName, StringComparison.OrdinalIgnoreCase)).ToList()
                        : slavesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
                    var slavePorts = new Dictionary<string, int>();
                    foreach (var sn2 in slaveList)
                        slavePorts[sn2] = Fingerprint.CdpPortFor(sn2, Store.LoadProfile(sn2));
                    var (sOk, sMsg) = ActionSynchronizer.StartSyncAsync(
                        masterName, Fingerprint.CdpPortFor(masterName, Store.LoadProfile(masterName)), slavePorts).GetAwaiter().GetResult();
                    payload = new { ok = sOk, message = sMsg, master = masterName, slaves = ActionSynchronizer.ActiveSlaves };
                    break;
                case "/sync/stop":   // 18 停止同步器
                    ActionSynchronizer.StopSync();
                    payload = new { ok = true, message = "同步已停止" };
                    break;
                case "/cookies/inject": // 13 Cookie 注入 (JSON 或 Netscape 文本)
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    string cookieBody = "";
                    if (req.HasEntityBody)
                    {
                        using var csr = new System.IO.StreamReader(req.InputStream, req.ContentEncoding);
                        cookieBody = csr.ReadToEnd();
                    }
                    if (string.IsNullOrWhiteSpace(cookieBody)) { code = 400; payload = new { ok = false, error = "empty cookie payload" }; break; }
                    var cItems = cookieBody.TrimStart().StartsWith("[")
                        ? CookieManager.ParseJson(cookieBody)
                        : CookieManager.ParseNetscape(cookieBody);
                    int ckPort = int.TryParse(q["port"] ?? "", out var ckp) ? ckp : Fingerprint.CdpPortFor(name, Store.LoadProfile(name));
                    var (ckOk, ckCnt, ckErr) = CookieManager.InjectViaCdpAsync(ckPort, cItems).GetAwaiter().GetResult();
                    payload = new { ok = ckOk, injected = ckCnt, cdpPort = ckPort, error = ckErr };
                    break;
                case "/cookies/export": // 13b Cookie 实时导出 (JSON 或 Netscape)
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    int ckExpPort = int.TryParse(q["port"] ?? "", out var ckep) ? ckep : Fingerprint.CdpPortFor(name, Store.LoadProfile(name));
                    var (ceOk, ceList, ceErr) = CookieManager.ExportViaCdpAsync(ckExpPort).GetAwaiter().GetResult();
                    var ceFmt = (q["format"] ?? "json").ToLowerInvariant();
                    payload = new {
                        ok = ceOk,
                        count = ceList.Count,
                        cdpPort = ckExpPort,
                        format = ceFmt,
                        netscape = ceFmt == "netscape" ? CookieManager.ExportNetscape(ceList) : null,
                        cookies = ceFmt == "netscape" ? null : ceList,
                        error = ceErr
                    };
                    break;
                case "/batch/launch": // 批量错峰启动
                    var bLaunchNames = string.IsNullOrWhiteSpace(q["names"])
                        ? Store.ListInstances()
                        : q["names"]!.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
                    int bDelay = int.TryParse(q["delay"] ?? "", out var bd) ? Math.Clamp(bd, 0, 10) : 2;
                    var bRep = BatchEngine.BatchLaunchAsync(bLaunchNames, Store.LoadConfig(), bDelay).GetAwaiter().GetResult();
                    payload = new { ok = bRep.Failed == 0, total = bRep.Total, succeeded = bRep.Succeeded, failed = bRep.Failed, details = bRep.Details };
                    break;
                case "/batch/stop":   // 批量停止
                    var bStopNames = string.IsNullOrWhiteSpace(q["names"])
                        ? Store.ListInstances()
                        : q["names"]!.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
                    var bStopRep = BatchEngine.BatchStop(bStopNames);
                    payload = new { ok = true, total = bStopRep.Total, succeeded = bStopRep.Succeeded, details = bStopRep.Details };
                    break;
                case "/type":         // 19 拟人化按键输入
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    string typeText = q["text"] ?? "";
                    if (string.IsNullOrEmpty(typeText) && req.HasEntityBody)
                    {
                        using var tsr = new System.IO.StreamReader(req.InputStream, req.ContentEncoding);
                        typeText = tsr.ReadToEnd();
                    }
                    int tPort = int.TryParse(q["port"] ?? "", out var tp) ? tp : Fingerprint.CdpPortFor(name, Store.LoadProfile(name));
                    var tSteps = new List<SimpleRpa.RpaStep> { new() { Action = "type", Value = typeText } };
                    var tRep = SimpleRpa.ExecuteAsync(tPort, tSteps).GetAwaiter().GetResult();
                    payload = new { ok = tRep.Ok, cdpPort = tPort, error = tRep.Error };
                    break;
                case "/userscripts/inject": // 21 隐蔽脚本注入
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    int uPort = int.TryParse(q["port"] ?? "", out var up) ? up : Fingerprint.CdpPortFor(name, Store.LoadProfile(name));
                    var (uOk, uCnt, uErr) = InjectUserscriptsOnPort(uPort).GetAwaiter().GetResult();
                    payload = new { ok = uOk, injected = uCnt, cdpPort = uPort, error = uErr };
                    break;
                case "/rpa/run":      // 25 轻量 RPA 步骤执行
                    if (string.IsNullOrEmpty(name)) { code = 400; payload = new { ok = false, error = "missing name" }; break; }
                    string rpaBody = "";
                    if (req.HasEntityBody)
                    {
                        using var rsr = new System.IO.StreamReader(req.InputStream, req.ContentEncoding);
                        rpaBody = rsr.ReadToEnd();
                    }
                    var rpaSteps = JsonSerializer.Deserialize<List<SimpleRpa.RpaStep>>(rpaBody, Json.Loose) ?? new();
                    int rPort = int.TryParse(q["port"] ?? "", out var rp) ? rp : Fingerprint.CdpPortFor(name, Store.LoadProfile(name));
                    var rpaRep = SimpleRpa.ExecuteAsync(rPort, rpaSteps).GetAwaiter().GetResult();
                    payload = new { ok = rpaRep.Ok, completed = rpaRep.CompletedSteps, logs = rpaRep.Logs, error = rpaRep.Error };
                    break;
                case "/totp":         // 2FA TOTP 动态码
                    var sec = q["secret"] ?? "";
                    var (totpOk, totpCode, totpRem, totpErr) = TotpHelper.Generate(sec);
                    payload = new { ok = totpOk, code = totpCode, remaining = totpRem, error = totpErr };
                    break;
                case "/benchmark":  // 26 逐项跑分检测报告
                    var cfgB = Store.LoadConfig();
                    var (bok, brep, bfile, berr) = FinalFeatures.Benchmark(cfgB.chromeExe, q["seed"] ?? "914410");
                    payload = new { ok = bok && brep.ok, score = brep.totalScore, passed = brep.passedCount, failed = brep.failedCount, file = bfile, failedItems = brep.failedItems, checks = brep.checks, error = berr };
                    break;
                case "/configsets":   // 22 本地配置集
                    payload = new { ok = true, sets = FinalFeatures.ConfigSets() };
                    break;
                case "/loadset":      // 22 载入配置集
                    var sn = q["name"] ?? "";
                    var (lc, le) = FinalFeatures.LoadConfigSet(sn);
                    payload = new { ok = le.Count == 0, count = lc, errors = le };
                    break;
                case "/screenshot":  // 23 屏幕截图
                    var cfgS = Store.LoadConfig();
                    var surl = q["url"] ?? "https://example.com";
                    var sc = FinalFeatures.Screenshot(cfgS.chromeExe, surl, q["tag"]);
                    payload = new { ok = sc.ok, path = sc.path, error = sc.error };
                    break;
                default:
                    code = 404;
                    payload = new { ok = false, error = "unknown endpoint",
                                    endpoints = new[] { "/instances", "/launch?name=", "/stop?name=", "/health", "/score" } };
                    break;
            }
        }
        catch (Exception e)
        {
            code = 500;
            payload = new { ok = false, error = e.Message };
        }
        Write(res, payload, code);
    }

    static void Write(HttpListenerResponse res, object payload, int code)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var buf = Encoding.UTF8.GetBytes(json);
        res.StatusCode = code;
        res.ContentLength64 = buf.Length;
        try { res.OutputStream.Write(buf, 0, buf.Length); res.OutputStream.Close(); }
        catch { }
    }

    static bool FixedTimeEquals(string a, string b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    static async Task<(bool ok, int count, string error)> InjectUserscriptsOnPort(int cdpPort)
    {
        try
        {
            using var hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var json = await hc.GetStringAsync($"http://127.0.0.1:{cdpPort}/json/list");
            using var doc = JsonDocument.Parse(json);
            string? wsUrl = null;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.TryGetProperty("type", out var ty) && ty.GetString() == "page" &&
                    el.TryGetProperty("webSocketDebuggerUrl", out var wsProp))
                {
                    wsUrl = wsProp.GetString();
                    if (!string.IsNullOrEmpty(wsUrl)) break;
                }
            }
            if (string.IsNullOrEmpty(wsUrl)) return (false, 0, $"端口 {cdpPort} 未找到 CDP 页面");
            using var ws = new System.Net.WebSockets.ClientWebSocket();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(new Uri(wsUrl), cts.Token);
            int n = await UserscriptManager.InjectScriptsAsync(ws, cts.Token);
            await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            return (true, n, "");
        }
        catch (Exception e)
        {
            return (false, 0, e.Message);
        }
    }

    static string Mask(string? proxy)
    {
        if (string.IsNullOrEmpty(proxy)) return "";
        // 永不通过 API 暴露账密
        var at = proxy.IndexOf('@');
        return at >= 0 ? proxy.Substring(0, proxy.IndexOf("://") + 3) + "***@" + proxy.Substring(at + 1)
                       : proxy;
    }
}
