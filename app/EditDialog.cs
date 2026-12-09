using System.Windows;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KZManager;

public partial class EditDialog : Window
{
    readonly Dictionary<string, Control> _ctl = new();
    string _iconValue = "";
    readonly List<NodeEntry> _nodes;
    public Profile Result { get; private set; }

    static readonly string[] Platforms = { "macos", "linux", "windows", "host" };
    static readonly string[] Timezones =
    {
        "America/New_York", "America/Los_Angeles", "America/Chicago",
        "America/Toronto", "Europe/London", "Europe/Berlin", "Europe/Paris",
        "Asia/Tokyo", "Asia/Seoul", "Asia/Shanghai", "Asia/Hong_Kong",
        "Asia/Taipei", "Asia/Singapore", "Australia/Sydney", "UTC"
    };
    static readonly string[] Langs =
    {
        "", "zh-CN,zh;q=0.9", "zh-TW,zh;q=0.9", "en-US,en;q=0.9",
        "en-GB,en;q=0.9", "ja-JP,ja;q=0.9", "ko-KR,ko;q=0.9",
        "de-DE,de;q=0.9", "fr-FR,fr;q=0.9", "es-ES,es;q=0.9",
        "ru-RU,ru;q=0.9", "pt-BR,pt;q=0.9", "it-IT,it;q=0.9"
    };

    public sealed record RegionPreset(
        string Name, string Tz, string Lang, string Platform,
        string Screen, string Dpr, string Geo);

    public static readonly RegionPreset[] Presets =
    {
        new("美国-纽约",     "America/New_York",    "en-US,en;q=0.9", "macos",   "2560x1440", "2", "40.7128,-74.0060,30"),
        new("美国-洛杉矶",   "America/Los_Angeles", "en-US,en;q=0.9", "macos",   "1920x1080", "2", "34.0522,-118.2437,30"),
        new("日本-东京",     "Asia/Tokyo",          "ja-JP,ja;q=0.9", "macos",   "2560x1440", "2", "35.6895,139.6917,30"),
        new("韩国-首尔",     "Asia/Seoul",          "ko-KR,ko;q=0.9", "windows", "1920x1080", "1", "37.5665,126.9780,30"),
        new("新加坡",        "Asia/Singapore",      "en-US,en;q=0.9", "windows", "1920x1080", "1", "1.3521,103.8198,30"),
        new("香港",          "Asia/Hong_Kong",      "zh-TW,zh;q=0.9", "windows", "1920x1080", "1", "22.3193,114.1694,30"),
        new("台湾",          "Asia/Taipei",         "zh-TW,zh;q=0.9", "windows", "1920x1080", "1", "25.0330,121.5654,30"),
        new("德国-法兰克福", "Europe/Berlin",       "de-DE,de;q=0.9", "windows", "1920x1080", "1", "50.1109,8.6821,30"),
        new("英国-伦敦",     "Europe/London",       "en-GB,en;q=0.9", "macos",   "2560x1600", "2", "51.5074,-0.1278,30"),
        new("法国-巴黎",     "Europe/Paris",        "fr-FR,fr;q=0.9", "windows", "1920x1080", "1", "48.8566,2.3522,30"),
        new("加拿大-多伦多", "America/Toronto",     "en-US,en;q=0.9", "macos",   "1920x1080", "2", "43.6532,-79.3832,30"),
        new("澳洲-悉尼",     "Australia/Sydney",    "en-US,en;q=0.9", "macos",   "2560x1440", "2", "-33.8688,151.2093,30"),
    };

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int dark = Theme.IsLight ? 0 : 1;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(h, 20, ref dark, sizeof(int));
        }
        catch { }
    }

    public EditDialog(Profile p, bool isNew)
    {
        Result = p.Clone();
        _iconValue = Result.icon ?? "";
        _nodes = Store.LoadNodes();

        Title = isNew ? "新建实例" : $"编辑实例 · {p.name}";
        Width = 940;
        // 11 个字段 × (标签 + 输入框 + 间距) 大约要 830，窗口太矮会滚动，
        // 用户看到的就是"方框只露出半截"。按屏幕工作区给足高度。
        Height = Math.Min(920, SystemParameters.WorkArea.Height - 80);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.Resources["B_Bg"];
        FontFamily = (FontFamily)Application.Current.Resources["F_Ui"];
        Foreground = (Brush)Application.Current.Resources["B_Text"];
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        UseLayoutRounding = true;
        // 和主窗口保持一致的文字渲染模式，否则两边字形/基线看着不一样
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Fixed);
        SnapsToDevicePixels = true;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------- 头部 ----------
        var head = new Border
        {
            Background = (Brush)Application.Current.Resources["B_Header"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(22, 14, 22, 14)
        };
        var headGrid = new Grid();
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = isNew ? "新建实例" : $"编辑实例 · {p.name}",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 0);
        headGrid.Children.Add(titleText);

        head.Child = headGrid;
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        // ---------- 内容 ----------
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(22, 16, 22, 8)
        };
        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = BuildColumn(new (string key, string label, Control ctl)[]
        {
            ("name",     "名称（任务栏标识）",      Text(p.name)),
             ("_icon",    "实例图标（任务栏区分）",   IconButton()),
            ("seed",     "指纹种子 seed",           Text(p.seed)),
            ("platform", "平台伪装",                Combo(Platforms, p.platform)),
            ("timezone", "时区 (IANA)",             Combo(Timezones, p.timezone)),
            ("lang",     "语言 (Accept-Language)",  Combo(Langs, p.lang)),
             ("proxy",    "代理 socks5://host:port（或 http://）",  Text(p.proxy)),
            ("rows",     "书签栏行数 1-15",          Text(p.rows)),
            ("node",     "节点 / 故障转移节点池（每行一个）", NodePoolEditor(p.node)),
            ("region",   "声明地区（如 US/JP/GB）",   Text(p.region)),
            ("geo",      "坐标 lat,lon,精度",        Text(p.geo)),
            ("defaultAccountUrl", "启动直达页 URL（可选）", Text(p.defaultAccountUrl)),
            ("tags",     "标签（搜索用）",            Text(p.tags)),
            ("extra",    "额外参数",                 Text(p.extra)),
        });
        Grid.SetColumn(left, 0);
        cols.Children.Add(left);

        var right = BuildColumn(new (string key, string label, Control ctl)[]
        {
            ("fp_cores",  "CPU 核数",        Combo(new[] { "", "4", "8", "12", "16", "24" }, p.fp_cores)),
            ("fp_memory", "内存 GB（W3C规范上限8）", Combo(new[] { "", "2", "4", "8" }, p.fp_memory)),
            ("fp_screen", "分辨率 WxH",      Combo(new[] { "", "1920x1080", "2560x1440", "1600x900", "1366x768", "3840x2160", "1280x720", "2560x1600", "1728x1117", "1440x900" }, p.fp_screen)),
            ("fp_dpr",    "像素比 DPR",      Combo(new[] { "", "1", "1.25", "1.5", "2", "3" }, p.fp_dpr)),
            ("fp_canvas", "Canvas 噪声",     Combo(new[] { "", "on", "off" }, p.fp_canvas)),
            ("fp_webgl",  "WebGL 型号",      Combo(new[] { "", "nvidia", "amd", "intel", "apple", "mesa", "off" }, p.fp_webgl)),
            ("fp_audio",  "音频噪声",        Combo(new[] { "", "on", "off" }, p.fp_audio)),
            ("fp_fonts",  "字体伪装",        Combo(new[] { "", "on", "off" }, p.fp_fonts)),
            ("webrtc",    "WebRTC IP 防泄漏", Combo(new[] { "", "strict", "public", "off", "disabled" }, p.webrtc)),
            ("sidebar",   "右侧侧边栏",       Combo(new[] { "", "on", "off" }, p.sidebar)),
            ("cnBypass",  "国内域名直连分流", Combo(new[] { "on", "off" }, p.cnBypass ? "on" : "off")),
            ("killSwitch","代理断线熔断 (Kill Switch)", Combo(new[] { "off", "on" }, p.killSwitch ? "on" : "off")),
            ("mouseGestures", "右键鼠标手势", Combo(new[] { "on", "off" }, p.mouseGestures ? "on" : "off")),
        });
        Grid.SetColumn(right, 2);
        cols.Children.Add(right);

        scroll.Content = cols;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        // ---------- 底部 ----------
        var foot = new Border
        {
            Background = (Brush)Application.Current.Resources["B_Header"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(22, 12, 22, 12)
        };
        var fg = new Grid();
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftBar = new StackPanel { Orientation = Orientation.Horizontal };
        leftBar.Children.Add(GhostButton("地区预设", RegionPresets_Click));
        leftBar.Children.Add(GhostButton("订阅", Subscribe_Click));
        leftBar.Children.Add(GhostButton("节点池", NodePool_Click));
        leftBar.Children.Add(GhostButton("一键随机", Random_Click));
        Grid.SetColumn(leftBar, 0);
        fg.Children.Add(leftBar);

        var hint = new TextBlock
        {
            Text = "留空 = 跟随 seed 推导；WebRTC：public 隐藏内网 IP，strict 只走代理 UDP",
            Foreground = (Brush)Application.Current.Resources["B_TextDim"],
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 16, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(hint, 1);
        fg.Children.Add(hint);

        var rightBar = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Button
        {
            Content = "取消",
            Style = (Style)Application.Current.Resources["Btn"],
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var save = new Button
        {
            Content = "保存",
            Style = (Style)Application.Current.Resources["BtnPrimary"],
            MinWidth = 84,
            IsDefault = true
        };
        save.Click += async (_, _) => await SaveAsync(save);
        rightBar.Children.Add(cancel);
        rightBar.Children.Add(save);
        Grid.SetColumn(rightBar, 2);
        fg.Children.Add(rightBar);

        foot.Child = fg;
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);

        Content = root;

        Loaded += (_, _) =>
        {
            scroll.ScrollToTop();
            scroll.ScrollToLeftEnd();
        };
    }

    // ---------------------------------------------------------------- 构建

    Control Text(string v) => new TextBox
    {
        Text = v ?? "",
        Style = (Style)Application.Current.Resources["Input"]
    };

    Control Combo(string[] items, string value)
    {
        var c = new ComboBox { Style = (Style)Application.Current.Resources["Combo"] };
        foreach (var i in items) c.Items.Add(i);
        c.Text = value ?? "";
        return c;
    }

    Control NodePoolEditor(string value)
    {
        var lines = new List<string>();
        foreach (var seg in (value ?? "").Split(new[] { '|', '\r', '\n' },
                                               StringSplitOptions.RemoveEmptyEntries))
        {
            var s = seg.Trim();
            if (s.Length == 0) continue;
            var hit = _nodes.FirstOrDefault(n => n.link == s || n.label == s || n.name == s);
            lines.Add(hit is not null ? hit.label : Store.NodeDisplayName(s));
        }
        return new TextBox
        {
            Style = (Style)Application.Current.Resources["Input"],
            Text = string.Join(Environment.NewLine, lines),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(8, 6, 8, 6),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 82,
        };
    }

    Button GhostButton(string text, RoutedEventHandler handler)
    {
        var b = new Button
        {
            Content = text,
            Style = (Style)Application.Current.Resources["Btn"],
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 86
        };
        b.Click += handler;
        return b;
    }

    StackPanel BuildColumn((string key, string label, Control ctl)[] fields)
    {
        var panel = new StackPanel();
        foreach (var f in fields)
        {
            var lbl = new TextBlock
            {
                Text = f.label,
                FontSize = 12.5,
                LineHeight = 17,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = (Brush)Application.Current.Resources["B_TextDim"],
                Margin = new Thickness(2, 0, 0, 5)
            };
            f.ctl.Margin = new Thickness(0, 0, 0, f.key == "node" ? 6 : 10);
            if (double.IsNaN(f.ctl.Height)) f.ctl.Height = 34;
            panel.Children.Add(lbl);
            panel.Children.Add(f.ctl);
            _ctl[f.key] = f.ctl;
            if (f.key == "node")
            {
                var nodeBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
                Button MiniBtn(string text, RoutedEventHandler h)
                {
                    var b = new Button
                    {
                        Content = text,
                        Style = (Style)Application.Current.Resources["Btn"],
                        Height = 26,
                        Padding = new Thickness(10, 0, 10, 0),
                        Margin = new Thickness(0, 0, 6, 4),
                        FontSize = 11.5,
                    };
                    b.Click += h;
                    return b;
                }
                nodeBar.Children.Add(MiniBtn("拉取订阅", Subscribe_Click));
                nodeBar.Children.Add(MiniBtn("从节点库多选", NodePool_Click));
                nodeBar.Children.Add(MiniBtn("按实测IP匹配地区", AlignRegionByRealIp_Click));
                nodeBar.Children.Add(MiniBtn("测试节点池", TestNodePool_Click));
                nodeBar.Children.Add(MiniBtn("清空", (_, _) => Set("node", "")));
                panel.Children.Add(nodeBar);
                panel.Children.Add(new TextBlock
                {
                    Text = "可直接粘贴多条节点链接、库内名称或 http(s):// 订阅链接；节点池始终展示完整节点名称。",
                    FontSize = 11,
                    Foreground = (Brush)Application.Current.Resources["B_TextDim"],
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(2, 0, 0, 10)
                });
            }
        }
        return panel;
    }

    // ---------------------------------------------------------------- 图标选择

    Control IconButton()
    {
        var btn = new Button
        {
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["Btn"],
            Padding = new Thickness(10, 0, 10, 0)
        };
        void Refresh()
        {
            var png = Paths.IconPng(_iconValue);
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (png.Length > 0 && File.Exists(png))
            {
                try
                {
                    var bi = new System.Windows.Media.Imaging.BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new System.Uri(png, System.UriKind.Absolute);
                    bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    sp.Children.Add(new Image { Source = bi, Width = 22, Height = 22,
                                               Margin = new Thickness(0, 0, 8, 0) });
                }
                catch { }
            }
            sp.Children.Add(new TextBlock {
                Text = string.IsNullOrEmpty(_iconValue) ? "默认（跟随浏览器）" : "图标 " + _iconValue,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["B_Text"] });
            sp.Children.Add(new TextBlock {
                Text = "   点击选择…", VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["B_TextDim"] });
            btn.Content = sp;
        }
        Refresh();
        btn.Click += (_, _) =>
        {
            var r = IconPickerDialog.Ask(this, _iconValue);
            if (r is null) return;
            _iconValue = r;
            Refresh();
        };
        return btn;
    }

    // ---------------------------------------------------------------- 读取

    string Get(string key)
        => _ctl.TryGetValue(key, out var c)
            ? (c is ComboBox cb ? cb.Text : ((TextBox)c).Text).Trim()
            : "";

    void Set(string key, string value)
    {
        if (!_ctl.TryGetValue(key, out var c)) return;
        if (c is ComboBox cb)
        {
            cb.Text = value;
            var hit = cb.Items.Cast<object>().FirstOrDefault(x => (x?.ToString() ?? "") == value);
            if (hit is not null) cb.SelectedItem = hit;
        }
        else ((TextBox)c).Text = value;
    }

    static bool IsHttpUrl(string s)
        => s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    string ResolveSegToLink(string seg)
    {
        var hit = _nodes.FirstOrDefault(n => string.Equals(n.label, seg, StringComparison.Ordinal))
               ?? _nodes.FirstOrDefault(n => string.Equals(n.name, seg, StringComparison.Ordinal));
        return hit?.link ?? seg;
    }

    async Task SaveAsync(Button? saveBtn = null)
    {
        var rawBefore = Get("node");
        var rawLines = rawBefore.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var subUrls = rawLines.Where(IsHttpUrl).ToList();
        if (subUrls.Count > 0)
        {
            if (saveBtn is not null) saveBtn.IsEnabled = false;
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            try
            {
                var expandedLabels = new List<string>();
                foreach (var ln in rawLines)
                {
                    if (!IsHttpUrl(ln))
                    {
                        expandedLabels.Add(ln);
                        continue;
                    }
                    var (rc, so, se) = await Task.Run(() =>
                        Py.Run(Paths.NodeProxy, "nodes", "--action", "import", "--url", ln));
                    if (rc != 0)
                    {
                        MessageBox.Show($"拉取订阅失败：\n\n{so}\n{se}", "订阅解析失败",
                                        MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }
                }
                _nodes.Clear();
                _nodes.AddRange(Store.LoadNodes());
                var importedForUrl = _nodes.Where(n => subUrls.Contains(n.source ?? "", StringComparer.OrdinalIgnoreCase)).ToList();
                if (importedForUrl.Count > 0)
                {
                    foreach (var n in importedForUrl)
                        if (!expandedLabels.Contains(n.label, StringComparer.Ordinal))
                            expandedLabels.Add(n.label);
                    Set("node", string.Join(Environment.NewLine, expandedLabels));
                    if (importedForUrl.Count > 5)
                    {
                        var pick = MessageBox.Show(
                            $"订阅已解析并入库 {importedForUrl.Count} 个节点（均已保存完整名称）。\n\n" +
                            "• 点「是」：从完整名称列表勾选本实例要使用的节点池\n" +
                            "• 点「否」：将全部解析节点加入节点池并直接保存",
                            "选择订阅节点", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                        if (pick == MessageBoxResult.Cancel) return;
                        if (pick == MessageBoxResult.Yes)
                        {
                            NodePool_Click(this, new RoutedEventArgs());
                            return;
                        }
                    }
                }
            }
            finally
            {
                Mouse.OverrideCursor = null;
                if (saveBtn is not null) saveBtn.IsEnabled = true;
            }
        }

        var r = Result;
        r.name = Get("name");
        r.seed = Get("seed");
        r.platform = Get("platform");
        r.timezone = Get("timezone");
        r.lang = Get("lang");
        r.proxy = Get("proxy");
        r.region = Get("region");
        r.rows = Get("rows");
        r.extra = Get("extra");
        r.fp_cores = Get("fp_cores");
        r.fp_memory = Get("fp_memory");
        r.fp_screen = Get("fp_screen");
        r.fp_dpr = Get("fp_dpr");
        r.fp_canvas = Get("fp_canvas");
        r.fp_webgl = Get("fp_webgl");
        r.fp_audio = Get("fp_audio");
        r.fp_fonts = Get("fp_fonts");
        r.webrtc = Get("webrtc");
        r.sidebar = Get("sidebar");
        r.geo = Get("geo");
        r.defaultAccountUrl = Get("defaultAccountUrl");
        r.tags = Get("tags");
        r.cnBypass = !string.Equals(Get("cnBypass"), "off", StringComparison.OrdinalIgnoreCase);
        r.killSwitch = string.Equals(Get("killSwitch"), "on", StringComparison.OrdinalIgnoreCase);
        r.mouseGestures = !string.Equals(Get("mouseGestures"), "off", StringComparison.OrdinalIgnoreCase);
        r.icon = _iconValue;

        var raw = Get("node");
        if (raw.Length == 0) r.node = "";
        else
        {
            var parts = raw.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                           .Select(x => x.Trim()).Where(x => x.Length > 0);
            var resolved = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var seg in parts)
            {
                var link = ResolveSegToLink(seg);
                if (seen.Add(link)) resolved.Add(link);
            }
            r.node = string.Join("|", resolved);
        }
        ProxyPrecheck.SyncExitVerdict(r.name, r);

        DialogResult = true;
        Close();
    }

    async void AlignRegionByRealIp_Click(object sender, RoutedEventArgs e)
    {
        var tmp = Result.Clone();
        tmp.proxy = Get("proxy");
        var raw = Get("node");
        var parts = raw.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        tmp.node = string.Join("|", parts.Select(seg => IsHttpUrl(seg) ? seg : ResolveSegToLink(seg)));
        if (string.IsNullOrWhiteSpace(tmp.proxy) && string.IsNullOrWhiteSpace(tmp.node))
        {
            MessageBox.Show("请先填写或选择节点 / 代理，再按真实出口 IP 探测地区。", "按实测IP匹配地区");
            return;
        }
        if (sender is Button btn) btn.IsEnabled = false;
        Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try
        {
            var res = await Task.Run(() => ProxyPrecheck.ProbeProfileExit(Result.name, tmp));
            if (!res.Ok)
            {
                MessageBox.Show($"无法探测该节点/代理的真实出口 IP：\n\n{res.Error}", "实测 IP 探测失败",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ProxyPrecheck.ApplyResultToProfile(tmp, res);
            Set("region", tmp.region);
            Set("timezone", tmp.timezone);
            Set("lang", tmp.lang);
            Set("geo", tmp.geo);
            MessageBox.Show(
                $"已按节点真实出口 IP 自动匹配：\n\n" +
                $"出口 IP：{res.Ip}\n" +
                $"国家/地区：{res.Country} ({res.Region} {res.City})\n" +
                $"时区：{tmp.timezone}\n" +
                $"语言：{tmp.lang}\n" +
                $"坐标：{tmp.geo}",
                "按实测IP匹配地区", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            if (sender is Button b2) b2.IsEnabled = true;
        }
    }

    // ---------------------------------------------------------------- 按钮

    void RegionPresets_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var p in Presets)
        {
            var mi = new MenuItem { Header = p.Name };
            mi.Click += (_, _) =>
            {
                Set("timezone", p.Tz);
                Set("lang", p.Lang);
                Set("platform", p.Platform);
                Set("fp_screen", p.Screen);
                Set("fp_dpr", p.Dpr);
                Set("geo", p.Geo);
            };
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = (UIElement)sender;
        menu.IsOpen = true;
    }

    async void Subscribe_Click(object sender, RoutedEventArgs e)
    {
        var curLines = Get("node").Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                  .Select(x => x.Trim()).ToList();
        var preUrl = curLines.FirstOrDefault(IsHttpUrl) ?? "";
        var url = InputDialog.Ask(this, "订阅链接", "粘贴订阅地址（支持 v2rayN Base64 与 Clash YAML，如 &flag=clash）", preUrl);
        if (string.IsNullOrWhiteSpace(url)) return;
        url = url.Trim();

        if (sender is Button btn) btn.IsEnabled = false;
        Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try
        {
            var (c, so, se) = await Task.Run(() =>
                Py.Run(Paths.NodeProxy, "nodes", "--action", "import", "--url", url));
            if (c != 0)
            {
                MessageBox.Show($"订阅失败：\n\n{so}\n{se}", "订阅", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            _nodes.Clear();
            _nodes.AddRange(Store.LoadNodes());
            var nonUrl = curLines.Where(l => !IsHttpUrl(l)).ToList();
            var fromSub = _nodes.Where(n => string.Equals(n.source, url, StringComparison.OrdinalIgnoreCase)).ToList();
            if (nonUrl.Count != curLines.Count && fromSub.Count > 0)
            {
                foreach (var n in fromSub)
                    if (!nonUrl.Contains(n.label, StringComparer.Ordinal)) nonUrl.Add(n.label);
                Set("node", string.Join(Environment.NewLine, nonUrl));
            }
            var r = MessageBox.Show($"{so.Trim()}\n\n是否立即打开节点选择窗口（按完整名称勾选故障转移池）？",
                                    "订阅导入成功", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (r == MessageBoxResult.Yes) NodePool_Click(this, new RoutedEventArgs());
        }
        finally
        {
            Mouse.OverrideCursor = null;
            if (sender is Button b2) b2.IsEnabled = true;
        }
    }

    void NodePool_Click(object sender, RoutedEventArgs e)
    {
        if (_nodes.Count == 0)
        {
            MessageBox.Show("节点库是空的。先点「订阅」或「拉取订阅」导入节点。", "节点池",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cur = Get("node");
        var curLabels = new HashSet<string>();
        foreach (var seg in cur.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = seg.Trim();
            if (s.Length == 0 || IsHttpUrl(s)) continue;
            var hit = _nodes.FirstOrDefault(n => n.link == s || n.label == s || n.name == s);
            curLabels.Add(hit?.label ?? s);
        }

        var win = new Window
        {
            Title = $"选择节点（共 {_nodes.Count} 个，可搜索、多选组成故障转移节点池）",
            Width = 760, Height = 600,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            WindowStyle = WindowStyle.ToolWindow
        };

        var g = new Grid { Margin = new Thickness(18) };
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var filterBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(filterBar, 0);
        var onlyAliveChk = new CheckBox
        {
            Content = "只看已测可用",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Foreground = (Brush)Application.Current.Resources["B_Text"],
        };
        DockPanel.SetDock(onlyAliveChk, Dock.Right);
        filterBar.Children.Add(onlyAliveChk);
        var searchBox = new TextBox
        {
            Style = (Style)Application.Current.Resources["Input"],
            Height = 34,
            ToolTip = "输入关键词筛选节点完整名称（如 美国 / 日本 / 德国 / Reality / TUIC）",
        };
        filterBar.Children.Add(searchBox);
        g.Children.Add(filterBar);

        var lb = new ListBox
        {
            Background = (Brush)Application.Current.Resources["B_Card"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            BorderThickness = new Thickness(1),
            SelectionMode = SelectionMode.Single,
            Foreground = (Brush)Application.Current.Resources["B_Text"]
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(lb, ScrollBarVisibility.Auto);

        var selectedSet = new HashSet<string>(curLabels, StringComparer.Ordinal);
        var countLabel = new TextBlock
        {
            Text = $"已选 {selectedSet.Count} 个节点",
            Foreground = (Brush)Application.Current.Resources["B_Accent"],
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        void UpdateCount() => countLabel.Text = $"已选 {selectedSet.Count} 个节点";

        int lastIdx = -1;
        bool suppress = false;
        void RenderItems(string kw)
        {
            lb.Items.Clear();
            lastIdx = -1;
            var k = (kw ?? "").Trim();
            foreach (var n in _nodes)
            {
                if (onlyAliveChk.IsChecked == true && !(n.delayMs > 0)) continue;
                if (k.Length > 0 && !(n.label ?? "").Contains(k, StringComparison.OrdinalIgnoreCase)
                                 && !(n.type ?? "").Contains(k, StringComparison.OrdinalIgnoreCase))
                    continue;
                int myIdx = lb.Items.Count;
                var disp = n.delayMs > 0
                    ? $"[{n.delayMs} ms] {n.label}"
                    : (!string.IsNullOrEmpty(n.status) ? $"[{n.status}] {n.label}" : n.label);
                var chk = new CheckBox
                {
                    Content = disp,
                    ToolTip = n.label,
                    Tag = n.label,
                    IsChecked = selectedSet.Contains(n.label),
                    Foreground = (Brush)Application.Current.Resources["B_Text"],
                    Padding = new Thickness(6, 4, 6, 4),
                    VerticalContentAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                void OnToggle(bool? state)
                {
                    if (suppress) return;
                    bool check = state == true;
                    if (check) selectedSet.Add(n.label);
                    else selectedSet.Remove(n.label);

                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && lastIdx >= 0 && lastIdx < lb.Items.Count && lastIdx != myIdx)
                    {
                        suppress = true;
                        int a = Math.Min(lastIdx, myIdx), b = Math.Max(lastIdx, myIdx);
                        for (int idx = a; idx <= b; idx++)
                        {
                            if (lb.Items[idx] is CheckBox row && row.Tag is string rLbl)
                            {
                                row.IsChecked = check;
                                if (check) selectedSet.Add(rLbl);
                                else selectedSet.Remove(rLbl);
                            }
                        }
                        suppress = false;
                    }
                    lastIdx = myIdx;
                    UpdateCount();
                }
                chk.Checked += (_, _) => OnToggle(true);
                chk.Unchecked += (_, _) => OnToggle(false);
                lb.Items.Add(chk);
            }
            UpdateCount();
        }
        RenderItems("");
        searchBox.TextChanged += (_, _) => RenderItems(searchBox.Text);
        onlyAliveChk.Checked += (_, _) => RenderItems(searchBox.Text);
        onlyAliveChk.Unchecked += (_, _) => RenderItems(searchBox.Text);
        Grid.SetRow(lb, 1);
        g.Children.Add(lb);

        var footBar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var leftTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var bSelVis = GhostButton("全选当前", (_, _) =>
        {
            suppress = true;
            foreach (CheckBox it in lb.Items)
            {
                it.IsChecked = true;
                if (it.Tag is string rLbl) selectedSet.Add(rLbl);
            }
            suppress = false;
            UpdateCount();
        });
        var bInvVis = GhostButton("反选", (_, _) =>
        {
            suppress = true;
            foreach (CheckBox it in lb.Items)
            {
                bool nv = it.IsChecked != true;
                it.IsChecked = nv;
                if (it.Tag is string rLbl)
                {
                    if (nv) selectedSet.Add(rLbl);
                    else selectedSet.Remove(rLbl);
                }
            }
            suppress = false;
            UpdateCount();
        });
        var bClear = GhostButton("清空", (_, _) =>
        {
            suppress = true;
            selectedSet.Clear();
            foreach (CheckBox it in lb.Items) it.IsChecked = false;
            suppress = false;
            UpdateCount();
        });
        leftTools.Children.Add(bSelVis);
        leftTools.Children.Add(bInvVis);
        leftTools.Children.Add(bClear);
        leftTools.Children.Add(countLabel);
        footBar.Children.Add(leftTools);

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var cancel = GhostButton("取消", (_, _) => win.Close());
        var ok = new Button
        {
            Content = "加入节点池",
            Style = (Style)Application.Current.Resources["BtnPrimary"],
            MinWidth = 100
        };
        ok.Click += (_, _) =>
        {
            var picked = _nodes.Where(n => selectedSet.Contains(n.label)).Select(n => n.label).ToList();
            Set("node", string.Join(Environment.NewLine, picked));
            win.Close();
        };
        bar.Children.Add(cancel);
        bar.Children.Add(ok);
        footBar.Children.Add(bar);
        Grid.SetRow(footBar, 2);
        g.Children.Add(footBar);

        win.Content = g;
        win.ShowDialog();
    }

    async void TestNodePool_Click(object sender, RoutedEventArgs e)
    {
        var raw = Get("node");
        var parts = raw.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (parts.Count == 0)
        {
            MessageBox.Show("请先填写或选择至少一个节点链接。", "测试节点池",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var spec = string.Join("|", parts.Select(seg =>
            IsHttpUrl(seg) ? seg : ResolveSegToLink(seg)));

        if (sender is Button btn) btn.IsEnabled = false;
        try
        {
            var workdir = Path.Combine(Path.GetTempPath(), "kz_pool_test_" + Environment.ProcessId);
            Directory.CreateDirectory(workdir);
            int testPort = 10980 + (Environment.ProcessId % 100);
            var (rc, so, se) = await Task.Run(() =>
            {
                var res = Py.Run(Paths.NodeProxy, "test", "--node", spec,
                                 "--port", testPort.ToString(), "--workdir", workdir);
                var (_, stOut, _) = Py.Run(Paths.NodeProxy, "status", "--workdir", workdir);
                Py.Run(Paths.NodeProxy, "stop", "--workdir", workdir);
                return (res.code, string.IsNullOrWhiteSpace(stOut) ? res.stdout : $"{res.stdout}\n\n{stOut}", res.stderr);
            });
            try { Directory.Delete(workdir, true); } catch { }
            MessageBox.Show(rc == 0 ? $"✓ 节点池可用：\n\n{so.Trim()}" : $"✗ 测试失败：\n\n{se.Trim()}\n{so.Trim()}",
                            "测试节点池", MessageBoxButton.OK,
                            rc == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            if (sender is Button b2) b2.IsEnabled = true;
        }
    }

    void Random_Click(object sender, RoutedEventArgs e)
    {
        var rnd = Random.Shared;
        var plat = Get("platform").ToLowerInvariant();
        Set("seed", rnd.Next(10000, 999999).ToString());
        Set("fp_cores", new[] { "4", "8", "12", "16" }[rnd.Next(4)]);
        Set("fp_memory", new[] { "4", "8" }[rnd.Next(2)]);
        if (plat == "macos")
        {
            Set("fp_screen", new[] { "1440x900", "1728x1117", "2560x1600" }[rnd.Next(3)]);
            Set("fp_dpr", "2");
            Set("fp_webgl", new[] { "apple", "intel" }[rnd.Next(2)]);
        }
        else if (plat == "linux")
        {
            Set("fp_screen", new[] { "1920x1080", "2560x1440" }[rnd.Next(2)]);
            Set("fp_dpr", "1");
            Set("fp_webgl", new[] { "mesa", "amd", "nvidia" }[rnd.Next(3)]);
        }
        else
        {
            Set("fp_screen", new[] { "1920x1080", "2560x1440", "1600x900" }[rnd.Next(3)]);
            Set("fp_dpr", new[] { "1", "1.25", "1.5" }[rnd.Next(3)]);
            Set("fp_webgl", new[] { "nvidia", "amd", "intel" }[rnd.Next(3)]);
        }
        Set("fp_canvas", "on");
        Set("fp_audio", "on");
        Set("fp_fonts", "on");
    }
}
