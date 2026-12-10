using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KZManager;

/// <summary>实例配置，对应 profile.json。字段名与 PowerShell 版完全一致。</summary>
public sealed class Profile
{
    public string name { get; set; } = "";

    /// <summary>实例角色：空=普通实例，master=主控浏览器（不伪装，作数据源）。</summary>
    public string role { get; set; } = "";

    public string seed { get; set; } = "";
    public string platform { get; set; } = "windows";
    public string timezone { get; set; } = "";
    public string lang { get; set; } = "";
    public string proxy { get; set; } = "";
    public string rows { get; set; } = "1";
    public string extra { get; set; } = "";
    public bool enabled { get; set; } = true;

    public string fp_cores { get; set; } = "";
    public string fp_memory { get; set; } = "";
    public string fp_screen { get; set; } = "";
    public string fp_dpr { get; set; } = "";
    public string fp_canvas { get; set; } = "";
    public string fp_webgl { get; set; } = "";
    public string fp_audio { get; set; } = "";
    public string fp_fonts { get; set; } = "";
    public string fp_dnt { get; set; } = "";
    public string fp_touch { get; set; } = "";

    public string node { get; set; } = "";
    public string webrtc { get; set; } = "";
    public string sidebar { get; set; } = "on";
    public string geo { get; set; } = "";
    /// <summary>实例声明地区：US/HK/JP/... 或中文「美国」。空 = 按名称+时区自动推断。</summary>
    public string region { get; set; } = "";
    public string tags { get; set; } = "";
    /// <summary>9. 网络断线熔断器：代理不可用时绝对阻断所有流量，严禁回退直连。</summary>
    public bool killSwitch { get; set; } = false;
    /// <summary>是否启用国内直连分流白名单（关闭 Kill Switch 时生效）。</summary>
    public bool cnBypass { get; set; } = true;
    /// <summary>实例固定 CDP 端口（0 = 自动按实例名派生 9300-9799）。</summary>
    public int cdpPort { get; set; } = 0;
    /// <summary>是否启用内核右键鼠标手势。</summary>
    public bool mouseGestures { get; set; } = true;

    /// <summary>12. 绑定的多平台账号资料。</summary>
    public List<AccountEntry> accounts { get; set; } = new();
    /// <summary>12. 启动直达工作台 URL（空则打开默认主页）。</summary>
    public string defaultAccountUrl { get; set; } = "";

    /// <summary>14. 绑定的扩展插件 ID 或路径列表。</summary>
    public List<string> extensionIds { get; set; } = new();
    // 实例图标 id（icon-00 .. icon-49），为空则用默认浏览器图标
    public string icon { get; set; } = "";

    /// <summary>旧版本可能有额外字段，读进来保留，写回时原样输出。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? extraFields { get; set; }

    public Profile Clone() => new()
    {
        name = name, role = role, seed = seed, platform = platform, timezone = timezone,
        lang = lang, proxy = proxy, rows = rows, extra = extra, enabled = enabled,
        fp_cores = fp_cores, fp_memory = fp_memory, fp_screen = fp_screen,
        fp_dpr = fp_dpr, fp_canvas = fp_canvas, fp_webgl = fp_webgl,
        fp_audio = fp_audio, fp_fonts = fp_fonts, fp_dnt = fp_dnt, fp_touch = fp_touch, node = node,
        webrtc = webrtc, sidebar = sidebar, geo = geo, region = region, tags = tags, icon = icon, killSwitch = killSwitch, cnBypass = cnBypass, cdpPort = cdpPort, mouseGestures = mouseGestures, accounts = accounts.Select(x => x.Clone()).ToList(), defaultAccountUrl = defaultAccountUrl, extensionIds = new List<string>(extensionIds),
        extraFields = extraFields
    };
}

/// <summary>列表里的一行。</summary>
public sealed class InstanceRow : INotifyPropertyChanged
{
    bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; Raise(); }
    }

    public string Name { get; set; } = "";
    public string Tags { get; set; } = "";
    public string Platform { get; set; } = "";
    public string Timezone { get; set; } = "";
    public string ProxyDisplay { get; set; } = "";
    public string Seed { get; set; } = "";
    public string Rows { get; set; } = "";
    public string Status { get; set; } = "";
    public string ExitStatus { get; set; } = "";
    public string Dir { get; set; } = "";
    public bool Running { get; set; }
    public string SortKey { get; set; } = "";

    /// <summary>是否主控浏览器。</summary>
    public bool IsMaster { get; set; }
    public Visibility MasterBadge => IsMaster ? Visibility.Visible : Visibility.Collapsed;

    // 现代 UI 展示辅助属性
    public string HardwareSummary { get; set; } = "";
    public string AccountBadge { get; set; } = "";
    public Visibility HasTags => string.IsNullOrWhiteSpace(Tags) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility HasAccounts => string.IsNullOrWhiteSpace(AccountBadge) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility StartBtnVisibility => Running ? Visibility.Collapsed : Visibility.Visible;
    public Visibility StopBtnVisibility => Running ? Visibility.Visible : Visibility.Collapsed;
    public int RiskScore { get; set; }
    public string RiskLabel => RiskScore == 0 ? "安全" : RiskScore < 25 ? $"留意 ({RiskScore})" : $"冲突 ({RiskScore})";
    public bool HasRiskWarning => RiskScore > 0 && RiskScore < 25;
    public bool HasRiskError => RiskScore >= 25;
    public int CdpPort { get; set; }
    public string OsShort => (Platform ?? "windows").ToLowerInvariant() switch
    {
        "macos" => "macOS",
        "linux" => "Linux",
        _ => "Windows"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? p = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

/// <summary>全局账号与 2FA 中心表格行。</summary>
public sealed class AccountOverviewRow
{
    public string InstanceName { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Platform { get; set; } = "";
    public string Username { get; set; } = "";
    public string PasswordMemoRaw { get; set; } = "";
    public string TwoFactorSecretRaw { get; set; } = "";
    public string TotpCode { get; set; } = "—";
    public string TotpRemaining { get; set; } = "";
    public string Status { get; set; } = "正常";
    public string LoginUrl { get; set; } = "";
    public bool HasTotp => !string.IsNullOrWhiteSpace(TwoFactorSecretRaw);
    public string PasswordMask => string.IsNullOrEmpty(PasswordMemoRaw) ? "—"
        : SecurityVault.IsProtected(PasswordMemoRaw) ? "•••••••• (已加密)" : "••••••••";
}

/// <summary>健康巡检表格行。</summary>
public sealed class HealthOverviewRow
{
    public string Name { get; set; } = "";
    public int Score { get; set; }
    public string ScoreText => $"{Score} / 100";
    public string Grade => Score >= 90 ? "优秀" : Score >= 75 ? "良好" : Score >= 55 ? "需注意" : "高危";
    public string Summary { get; set; } = "";
    public bool IsHealthy => Score >= 85;
    public bool IsWarn => Score >= 60 && Score < 85;
    public bool IsDanger => Score < 60;
}

public sealed class IpPurityReport
{
    public string ip { get; set; } = "";
    public string ipv4 { get; set; } = "";
    public string ipVersion { get; set; } = "";
    public bool proxyConnected { get; set; }
    public string ipSource { get; set; } = "";
    public string proxyError { get; set; } = "";
    public int latencyMs { get; set; }
    public string nodeType { get; set; } = "";
    public string server { get; set; } = "";
    public int serverPort { get; set; }
    public string country { get; set; } = "";
    public string countryCode { get; set; } = "";
    public string locationZh { get; set; } = "";
    public string region { get; set; } = "";
    public string city { get; set; } = "";
    public string postal { get; set; } = "";
    public string timezone { get; set; } = "";
    public string utcOffset { get; set; } = "";
    public string latLon { get; set; } = "";
    public string currency { get; set; } = "";
    public string cidr { get; set; } = "";
    public string asn { get; set; } = "";
    public string asnName { get; set; } = "";
    public string asnCountry { get; set; } = "";
    public string asnRir { get; set; } = "";
    public string isp { get; set; } = "";
    public string org { get; set; } = "";
    public string domain { get; set; } = "";
    public string reverseDns { get; set; } = "";
    public bool ping0GeoOk { get; set; }
    public string ping0Location { get; set; } = "";
    public string ping0Asn { get; set; } = "";
    public string ping0Org { get; set; } = "";
    public string ping0Url { get; set; } = "";
    public bool ippureOk { get; set; }
    public int ippureFraudScore { get; set; } = -1;
    public bool ippureIsResidential { get; set; }
    public bool ippureIsBroadcast { get; set; }
    public bool ipxOk { get; set; }
    public int ipxScore { get; set; } = -1;
    public string ipxGrade { get; set; } = "";
    public string ipxType { get; set; } = "";
    public string ipxNative { get; set; } = "";
    public bool ipxPseudoResi { get; set; }
    public double ipxHumanPct { get; set; } = -1;
    public int ipxDnsblHits { get; set; }
    public int ipxDnsblTotal { get; set; }
    public string ipxOpenPorts { get; set; } = "";
    public int ipxVulns { get; set; }
    public string ipxSummary { get; set; } = "";
    public string ipxUrl { get; set; } = "";
    public int ipqueryRisk { get; set; } = -1;
    public int proxycheckRisk { get; set; } = -1;
    public string proxycheckType { get; set; } = "";
    public int sharedDevicesIp { get; set; } = -1;
    public int sharedDevicesSubnet { get; set; } = -1;
    public int attackCount { get; set; }
    public bool isDatacenter { get; set; }
    public bool isProxy { get; set; }
    public bool isVpn { get; set; }
    public bool isTor { get; set; }
    public bool isMobile { get; set; }
    public string nativeStatus { get; set; } = "";
    public string nativeDetail { get; set; } = "";
    public string usageType { get; set; } = "";
    public int purityScore { get; set; }
    public string purityGrade { get; set; } = "";
    public string riskSummary { get; set; } = "";
    public List<string> sourcesUsed { get; set; } = new();
    public string checkedAt { get; set; } = "";
}

public sealed class NodeEntry
{
    public string name { get; set; } = "";
    public string link { get; set; } = "";
    public string label { get; set; } = "";
    public string type { get; set; } = "";
    public string source { get; set; } = "";
    public string added { get; set; } = "";
    public int? delayMs { get; set; }
    public string status { get; set; } = "";
    public string testedAt { get; set; } = "";
    public IpPurityReport? ipInfo { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string LatencyText => delayMs > 0
        ? $"{delayMs} ms"
        : (string.IsNullOrEmpty(status) ? "未测" : status);

    public override string ToString() => string.IsNullOrEmpty(label) ? link : label;
}

public sealed class AppConfig
{
    public string chromeExe { get; set; } = @"D:\KZBuild\App\chrome.exe";
    public int defaultRows { get; set; } = 1;

    /// <summary>实例的自定义顺序（按名称）。空 = 按名称字母序。</summary>
    public List<string> order { get; set; } = new();

    /// <summary>界面主题：dark / light。</summary>
    public string theme { get; set; } = "dark";

    /// <summary>启动实例前做出口 IP 预检（代理挂了拦住裸奔）。</summary>
    public bool proxyPrecheck { get; set; } = true;
    /// <summary>出口 IP 国家与实例声明地区比对（默认只警告）。</summary>
    public bool regionCheck { get; set; } = true;
    /// <summary>地区不符时拦截启动（false = 只警告）。</summary>
    public bool regionCheckBlock { get; set; } = false;
    /// <summary>使用内核原生 socks5 账密认证（v11），false = 回退 Python 转发器。</summary>
    public bool nativeProxyAuth { get; set; } = true;
    /// <summary>21 审计 Webhook URL（空=不发）。</summary>
    public string webhookUrl { get; set; } = "";
    /// <summary>16 代理自动轮换（默认关）。</summary>
    public bool proxyRotation { get; set; } = false;
    /// <summary>19/20 UA 画像（default/chrome-157/iOS-safari/Android-chrome）。</summary>
    public string uaProfile { get; set; } = "default";
    /// <summary>28 实例级 DNS（按声明地区，默认关）。</summary>
    public bool perInstanceDns { get; set; } = false;
    /// <summary>9. 全局断线熔断器：任何代理异常严禁直连裸奔。</summary>
    public bool globalKillSwitch { get; set; } = false;
    /// <summary>启动实例时自动分配本地 CDP 端口，用于同步器/Cookie注入/RPA/脚本注入。</summary>
    public bool enableCdp { get; set; } = true;

    // ---- 百分 / 猫眼风格便携交互开关 ----
    public bool doubleClickCloseTab { get; set; } = true;
    public bool wheelSwitchTab { get; set; } = true;
    public bool keepLastTab { get; set; } = true;
    public bool narrowTabs { get; set; } = true;
    /// <summary>书签/书签文件夹打开方式：new_fg（前台新标签）/ new_bg（后台新标签）/ current（当前页）。</summary>
    public string bookmarkOpenMode { get; set; } = "new_fg";
    public bool superDrag { get; set; } = true;
    public string superDragSearch { get; set; } = "https://www.google.com/search?q=";

    /// <summary>
    /// 外部链接的安全路由目标实例（--route-url）。
    /// 前台没有 chrome 窗口时（例如从微信点链接），落到这个实例。
    /// 空 = 上一次前台的实例，再空 = 第一个实例。
    /// </summary>
    public string defaultInstance { get; set; } = "";
}


/// <summary>12. 平台账号资产资料。</summary>
public sealed class AccountEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 6);
    public string Platform { get; set; } = "Google"; // Google / Amazon / Facebook / Twitter / TikTok / eBay / Custom
    public string Username { get; set; } = "";
    public string PasswordMemo { get; set; } = "";
    public string TwoFactorSecret { get; set; } = "";
    public string LoginUrl { get; set; } = "";
    public string Status { get; set; } = "正常"; // 正常 / 异常 / 需二审 / 冻结
    public string Note { get; set; } = "";

    public AccountEntry Clone() => new()
    {
        Id = Id, Platform = Platform, Username = Username, PasswordMemo = PasswordMemo,
        TwoFactorSecret = TwoFactorSecret, LoginUrl = LoginUrl, Status = Status, Note = Note
    };
}

/// <summary>28. 本地工作区配置。</summary>
public sealed class WorkspaceConfig
{
    public string CurrentWorkspace { get; set; } = "默认工作区";
    public string OperatorName { get; set; } = "Admin";
    public List<string> Workspaces { get; set; } = new() { "默认工作区" };
}
