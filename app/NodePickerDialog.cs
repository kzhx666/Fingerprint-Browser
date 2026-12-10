using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KZManager;

/// <summary>
/// 节点选择器对话框：左侧多选/搜索组成故障转移节点池，右侧集成 ping0.cc/geo 与多源 IP 纯净度/风控检查面板。
/// </summary>
public static class NodePickerDialog
{
    static Brush ResBrush(string key, Brush? fallback = null)
        => Application.Current.Resources[key] as Brush ?? fallback ?? Brushes.Transparent;

    static FontFamily ResFont(string key)
        => Application.Current.Resources[key] as FontFamily ?? new FontFamily("Microsoft YaHei UI");

    /// <summary>按 IP 纯净度评分从高到低排序（未检测节点排在后面，保持原顺序）。</summary>
    public static List<NodeEntry> SortNodesByPurity(IEnumerable<NodeEntry> src)
        => src.Select((n, idx) => (n, idx))
              .OrderByDescending(x => x.n.ipInfo != null ? 1 : 0)
              .ThenByDescending(x => x.n.ipInfo?.purityScore ?? -1)
              .ThenByDescending(x => x.n.ipInfo?.proxyConnected == true ? 1 : 0)
              .ThenBy(x => x.n.ipInfo?.latencyMs > 0
                  ? x.n.ipInfo!.latencyMs
                  : (x.n.delayMs > 0 ? x.n.delayMs!.Value : int.MaxValue))
              .ThenBy(x => x.idx)
              .Select(x => x.n)
              .ToList();

    static bool IsInsideElement(DependencyObject? source, DependencyObject target)
    {
        for (var cur = source; cur != null; cur = VisualTreeHelper.GetParent(cur))
            if (ReferenceEquals(cur, target)) return true;
        return false;
    }

    public static string? Show(Window owner, List<NodeEntry> nodes, string currentNodeValue)
    {
        var curLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seg in (currentNodeValue ?? "").Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = seg.Trim();
            if (s.Length == 0 || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            var hit = nodes.FirstOrDefault(n => n.link == s || n.label == s || n.name == s);
            curLabels.Add(hit?.label ?? s);
        }

        string? result = null;
        var selectedSet = new HashSet<string>(curLabels, StringComparer.Ordinal);
        var win = new Window
        {
            Title = $"选择节点（共 {nodes.Count} 个，可搜索、多选并实时检测出口 IP 纯净度）",
            Width = 1140,
            Height = 680,
            MinWidth = 900,
            MinHeight = 520,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ResBrush("B_Bg"),
            FontFamily = ResFont("F_Ui"),
            Foreground = ResBrush("B_Text"),
            ResizeMode = ResizeMode.CanResize
        };

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star), MinWidth = 420 });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star), MinWidth = 400 });

        // ================== 左栏：搜索 + 节点勾选列表 ==================
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(leftGrid, 0);
        Grid.SetColumn(leftGrid, 0);

        var filterBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var sortByScoreChk = new CheckBox
        {
            Content = "按纯净度高→低",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Foreground = ResBrush("B_Accent"),
            ToolTip = "将已检测节点按纯净度评分由高到低排列"
        };
        DockPanel.SetDock(sortByScoreChk, Dock.Right);
        filterBar.Children.Add(sortByScoreChk);

        var onlyAliveChk = new CheckBox
        {
            Content = "只看已测可用",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Foreground = ResBrush("B_Text"),
        };
        DockPanel.SetDock(onlyAliveChk, Dock.Right);
        filterBar.Children.Add(onlyAliveChk);

        var searchBox = new TextBox
        {
            Style = Application.Current.Resources["Input"] as Style,
            Height = 34,
            ToolTip = "输入关键词筛选节点名称（如 美国 / 日本 / 德国 / 家宽 / Reality / TUIC）",
        };
        filterBar.Children.Add(searchBox);
        Grid.SetRow(filterBar, 0);
        leftGrid.Children.Add(filterBar);

        var lb = new ListBox
        {
            Background = ResBrush("B_Card"),
            BorderBrush = ResBrush("B_Line"),
            BorderThickness = new Thickness(1),
            SelectionMode = SelectionMode.Single,
            Foreground = ResBrush("B_Text"),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(lb, ScrollBarVisibility.Disabled);
        Grid.SetRow(lb, 1);
        leftGrid.Children.Add(lb);
        root.Children.Add(leftGrid);

        // ================== 右栏：IP 纯净度 & 详细情报面板 ==================
        var rightOuter = new Border
        {
            Background = ResBrush("B_Surface"),
            BorderBrush = ResBrush("B_Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14)
        };
        Grid.SetRow(rightOuter, 0);
        Grid.SetColumn(rightOuter, 2);

        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var rHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var rBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnRecheck = new Button
        {
            Content = "检测选中",
            Style = Application.Current.Resources["BtnPrimary"] as Style,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = false
        };
        var btnOpenPing0 = new Button
        {
            Content = "ping0 ↗",
            Style = Application.Current.Resources["BtnGhost"] as Style,
            Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "在系统浏览器中打开当前 IP 的 ping0.cc 完整详情页",
            IsEnabled = false
        };
        var btnOpenIpx = new Button
        {
            Content = "ipx.al ↗",
            Style = Application.Current.Resources["BtnGhost"] as Style,
            Padding = new Thickness(9, 5, 9, 5),
            ToolTip = "在系统浏览器中打开当前 IP 的 ipx.al 健康报告页",
            IsEnabled = false
        };
        rBtns.Children.Add(btnRecheck);
        rBtns.Children.Add(btnOpenPing0);
        rBtns.Children.Add(btnOpenIpx);
        DockPanel.SetDock(rBtns, Dock.Right);
        rHeader.Children.Add(rBtns);

        rHeader.Children.Add(new TextBlock
        {
            Text = "IP 纯净度与节点详情",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResBrush("B_Text"),
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetRow(rHeader, 0);
        rightGrid.Children.Add(rHeader);

        var rSubBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var autoCheckChk = new CheckBox
        {
            Content = "点选自动检测",
            IsChecked = true,
            Foreground = ResBrush("B_TextDim"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            ToolTip = "点击列表任意节点时自动通过代理检测真实出口 IP 与多源纯净度"
        };
        DockPanel.SetDock(autoCheckChk, Dock.Left);
        rSubBar.Children.Add(autoCheckChk);

        var inspectStatus = new TextBlock
        {
            Text = "点击左侧节点即可查看",
            Foreground = ResBrush("B_TextDim"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        rSubBar.Children.Add(inspectStatus);
        Grid.SetRow(rSubBar, 1);
        rightGrid.Children.Add(rSubBar);

        var detailPanel = new StackPanel();
        var detailScroll = new ScrollViewer
        {
            Content = detailPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(detailScroll, 2);
        rightGrid.Children.Add(detailScroll);
        rightOuter.Child = rightGrid;
        root.Children.Add(rightOuter);

        // ================== 底部栏：全选 / 反选 / 清空 / 确认 ==================
        var footBar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetRow(footBar, 1);
        Grid.SetColumnSpan(footBar, 3);

        var countLabel = new TextBlock
        {
            Text = $"已选 {selectedSet.Count} 个节点",
            Foreground = ResBrush("B_Accent"),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 8, 0)
        };
        Button? btnBatchCheck = null;
        CancellationTokenSource? batchCts = null;
        void UpdateCount()
        {
            countLabel.Text = $"已选 {selectedSet.Count} 个节点";
            if (btnBatchCheck != null && batchCts == null)
                btnBatchCheck.Content = selectedSet.Count > 0 ? $"一键检测已选 ({selectedSet.Count})" : "一键检测已选";
        }

        var leftTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button MiniTool(string text, RoutedEventHandler onClick)
        {
            var b = new Button
            {
                Content = text,
                Style = Application.Current.Resources["BtnGhost"] as Style,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 6, 0)
            };
            b.Click += onClick;
            return b;
        }

        // 维护节点到列表行的快速映射，便于检测完实时刷新左侧行的小评分徽章
        var rowBadges = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var rowChecks = new List<(CheckBox chk, NodeEntry node)>();
        bool suppressToggle = false;
        int lastIdx = -1;

        leftTools.Children.Add(MiniTool("全选当前", (_, _) =>
        {
            suppressToggle = true;
            foreach (var (chk, node) in rowChecks)
            {
                chk.IsChecked = true;
                selectedSet.Add(node.label);
            }
            suppressToggle = false;
            UpdateCount();
        }));
        leftTools.Children.Add(MiniTool("反选", (_, _) =>
        {
            suppressToggle = true;
            foreach (var (chk, node) in rowChecks)
            {
                bool nv = chk.IsChecked != true;
                chk.IsChecked = nv;
                if (nv) selectedSet.Add(node.label);
                else selectedSet.Remove(node.label);
            }
            suppressToggle = false;
            UpdateCount();
        }));
        leftTools.Children.Add(MiniTool("清空", (_, _) =>
        {
            suppressToggle = true;
            selectedSet.Clear();
            foreach (var (chk, _) in rowChecks) chk.IsChecked = false;
            suppressToggle = false;
            UpdateCount();
        }));
        var cmbWorkers = new ComboBox
        {
            Style = Application.Current.Resources["Combo"] as Style,
            ItemContainerStyle = Application.Current.Resources["ComboItem"] as Style,
            Height = 30,
            Width = 86,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "批量检测并发线程数（越多越快，默认 16 线程）"
        };
        foreach (var wLbl in new[] { "8 线程", "16 线程", "24 线程", "32 线程" })
            cmbWorkers.Items.Add(wLbl);
        cmbWorkers.SelectedIndex = 1;

        btnBatchCheck = new Button
        {
            Content = selectedSet.Count > 0 ? $"一键检测已选 ({selectedSet.Count})" : "一键检测已选",
            Style = Application.Current.Resources["BtnSubtle"] as Style,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "单进程多端口并发探测所有已勾选节点的真实出口 IP 与纯净度（复用缓存；若均已检测则全量重测）"
        };
        leftTools.Children.Add(countLabel);
        leftTools.Children.Add(cmbWorkers);
        leftTools.Children.Add(btnBatchCheck);
        footBar.Children.Add(leftTools);

        var rightFoot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = MiniTool("取消", (_, _) => win.Close());
        var ok = new Button
        {
            Content = "加入节点池",
            Style = Application.Current.Resources["BtnPrimary"] as Style,
            MinWidth = 110,
            Padding = new Thickness(16, 7, 16, 7)
        };
        List<NodeEntry> GetOrderedNodes()
            => sortByScoreChk.IsChecked == true ? SortNodesByPurity(nodes) : nodes;

        void CommitAndClose()
        {
            var picked = GetOrderedNodes()
                .Where(n => !string.IsNullOrEmpty(n.label) && selectedSet.Contains(n.label))
                .Select(n => n.label!)
                .ToList();
            result = string.Join(Environment.NewLine, picked);
            win.Close();
        }

        ok.Click += (_, _) => CommitAndClose();
        rightFoot.Children.Add(cancel);
        rightFoot.Children.Add(ok);
        footBar.Children.Add(rightFoot);
        root.Children.Add(footBar);

        // ================== 状态与检查核心逻辑 ==================
        NodeEntry? activeNode = null;
        CancellationTokenSource? inspectCts = null;
        string? lastPing0Url = null;
        string? lastIpxUrl = null;
        Action? RenderItems = null;

        static string FormatRowBadge(IpPurityReport r)
            => r.sharedDevicesIp > 0
                ? $"{r.purityScore}分·{r.nativeStatus}·{r.sharedDevicesIp}台"
                : $"{r.purityScore}分·{r.nativeStatus}";

        void UpdateRowBadge(NodeEntry node)
        {
            if (rowBadges.TryGetValue(node.link ?? "", out var tb) && node.ipInfo is { } r)
            {
                tb.Text = FormatRowBadge(r);
                tb.Foreground = r.purityScore >= 85 ? ResBrush("B_Green")
                              : r.purityScore >= 70 ? ResBrush("B_Accent")
                              : r.purityScore >= 50 ? ResBrush("B_Amber")
                              : ResBrush("B_Red");
                tb.Visibility = Visibility.Visible;
            }
        }

        void RenderPlaceholder(string title, string desc)
        {
            detailPanel.Children.Clear();
            detailPanel.Children.Add(new Border
            {
                Background = ResBrush("B_Card"),
                BorderBrush = ResBrush("B_Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = title,
                            FontWeight = FontWeights.SemiBold,
                            FontSize = 14,
                            Foreground = ResBrush("B_Text"),
                            Margin = new Thickness(0, 0, 0, 8),
                            TextWrapping = TextWrapping.Wrap
                        },
                        new TextBlock
                        {
                            Text = desc,
                            Foreground = ResBrush("B_TextDim"),
                            FontSize = 12.5,
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 20
                        }
                    }
                }
            });
        }

        void RenderReport(NodeEntry node, IpPurityReport r)
        {
            detailPanel.Children.Clear();
            lastPing0Url = string.IsNullOrWhiteSpace(r.ping0Url)
                ? (string.IsNullOrWhiteSpace(r.ip) ? null : $"https://ping0.cc/ip/{Uri.EscapeDataString(r.ip)}")
                : r.ping0Url;
            lastIpxUrl = string.IsNullOrWhiteSpace(r.ipxUrl)
                ? (string.IsNullOrWhiteSpace(r.ip) ? null : $"https://ipx.al/{Uri.EscapeDataString(r.ip)}")
                : r.ipxUrl;
            btnOpenPing0.IsEnabled = !string.IsNullOrEmpty(lastPing0Url);
            btnOpenIpx.IsEnabled = !string.IsNullOrEmpty(lastIpxUrl);

            // 1. 顶部纯净度评分横幅
            var (scoreFg, scoreBg) = r.purityScore >= 85 ? (ResBrush("B_Green"), ResBrush("B_GreenSoft"))
                                   : r.purityScore >= 70 ? (ResBrush("B_Accent"), ResBrush("B_AccentSoft"))
                                   : r.purityScore >= 50 ? (ResBrush("B_Amber"), ResBrush("B_AmberSoft"))
                                   : (ResBrush("B_Red"), ResBrush("B_RedSoft"));

            var heroGrid = new Grid();
            heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var scoreStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0)
            };
            scoreStack.Children.Add(new TextBlock
            {
                Text = r.purityScore.ToString(),
                FontSize = 30,
                FontWeight = FontWeights.Bold,
                Foreground = scoreFg,
                VerticalAlignment = VerticalAlignment.Bottom
            });
            scoreStack.Children.Add(new TextBlock
            {
                Text = "/100",
                FontSize = 12,
                Foreground = ResBrush("B_TextDim"),
                Margin = new Thickness(2, 0, 0, 5),
                VerticalAlignment = VerticalAlignment.Bottom
            });
            heroGrid.Children.Add(scoreStack);

            var heroInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var gradeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            gradeRow.Children.Add(new Border
            {
                Background = scoreFg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock { Text = r.purityGrade, Foreground = Brushes.White, FontSize = 11.5, FontWeight = FontWeights.SemiBold }
            });
            gradeRow.Children.Add(new TextBlock
            {
                Text = r.latencyMs > 0 ? $"{r.ipSource} · {r.latencyMs} ms" : r.ipSource,
                Foreground = ResBrush("B_Text"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            heroInfo.Children.Add(gradeRow);
            heroInfo.Children.Add(new TextBlock
            {
                Text = r.riskSummary,
                Foreground = ResBrush("B_TextDim"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(heroInfo, 1);
            heroGrid.Children.Add(heroInfo);

            detailPanel.Children.Add(new Border
            {
                Background = scoreBg,
                BorderBrush = scoreFg,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10),
                Child = heroGrid
            });

            if (!r.proxyConnected && !string.IsNullOrWhiteSpace(r.proxyError))
            {
                detailPanel.Children.Add(new Border
                {
                    Background = ResBrush("B_AmberSoft"),
                    BorderBrush = ResBrush("B_Amber"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 10),
                    Child = new TextBlock
                    {
                        Text = $"⚠ 代理出口暂未连通（以下为节点服务器接入 IP）：{r.proxyError}",
                        Foreground = ResBrush("B_Amber"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }

            // 2. 属性徽章流 (Native/Broadcast, Usage Type, Risk Flags)
            var badges = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            void AddBadge(string text, string fgKey, string bgKey, string? tip = null)
            {
                badges.Children.Add(new Border
                {
                    Background = ResBrush(bgKey),
                    BorderBrush = ResBrush(fgKey),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 6, 6),
                    ToolTip = tip,
                    Child = new TextBlock { Text = text, Foreground = ResBrush(fgKey), FontSize = 11.5, FontWeight = FontWeights.Medium }
                });
            }

            if (r.nativeStatus == "原生 IP")
                AddBadge("原生 IP", "B_Green", "B_GreenSoft", r.nativeDetail);
            else if (r.nativeStatus == "广播 IP")
                AddBadge($"广播 IP ({r.asnCountry}→{r.countryCode})", "B_Amber", "B_AmberSoft", r.nativeDetail);
            else
                AddBadge("属性待确认", "B_TextDim", "B_Card", r.nativeDetail);

            var isRes = r.usageType.Contains("家宽") || r.usageType.Contains("住宅") || r.usageType.Contains("移动");
            AddBadge(r.usageType, isRes ? "B_Green" : "B_Accent", isRes ? "B_GreenSoft" : "B_AccentSoft");

            if (r.ipxOk)
            {
                AddBadge($"ipx.al: {r.ipxScore}分({r.ipxGrade})",
                    r.ipxScore >= 80 ? "B_Green" : r.ipxScore >= 65 ? "B_Accent" : r.ipxScore >= 50 ? "B_Amber" : "B_Red",
                    r.ipxScore >= 80 ? "B_GreenSoft" : r.ipxScore >= 65 ? "B_AccentSoft" : r.ipxScore >= 50 ? "B_AmberSoft" : "B_RedSoft",
                    r.ipxSummary);
                if (r.ipxHumanPct >= 0)
                    AddBadge($"人类流量: {r.ipxHumanPct:0.1}%",
                        r.ipxHumanPct >= 75 ? "B_Green" : r.ipxHumanPct >= 50 ? "B_Amber" : "B_Red",
                        r.ipxHumanPct >= 75 ? "B_GreenSoft" : r.ipxHumanPct >= 50 ? "B_AmberSoft" : "B_RedSoft",
                        $"Cloudflare Radar 人类 {r.ipxHumanPct:0.1}% / Bot {100.0 - r.ipxHumanPct:0.1}%");
                if (r.ipxPseudoResi)
                    AddBadge("疑似伪家宽", "B_Red", "B_RedSoft", "ipx.al 判定存在伪家宽特征");
                if (r.ipxDnsblHits > 0)
                    AddBadge($"DNSBL命中: {r.ipxDnsblHits}/{r.ipxDnsblTotal}", "B_Red", "B_RedSoft");
            }
            if (r.ippureOk)
            {
                if (r.ippureFraudScore >= 0)
                    AddBadge($"IPPure系数: {r.ippureFraudScore}%",
                        r.ippureFraudScore <= 15 ? "B_Green" : r.ippureFraudScore <= 40 ? "B_Accent" : r.ippureFraudScore <= 70 ? "B_Amber" : "B_Red",
                        r.ippureFraudScore <= 15 ? "B_GreenSoft" : r.ippureFraudScore <= 40 ? "B_AccentSoft" : r.ippureFraudScore <= 70 ? "B_AmberSoft" : "B_RedSoft",
                        "IPPure fraudScore 风险系数（越低越纯净）");
                AddBadge(r.ippureIsResidential ? "IPPure: 住宅IP" : "IPPure: 机房IP",
                    r.ippureIsResidential ? "B_Green" : "B_Amber",
                    r.ippureIsResidential ? "B_GreenSoft" : "B_AmberSoft",
                    "来自 my.ippure.com/v1/info 的 IP 属性判断");
            }
            if (r.ipqueryRisk >= 0)
                AddBadge($"ipquery风控: {r.ipqueryRisk}", r.ipqueryRisk >= 50 ? "B_Red" : r.ipqueryRisk >= 20 ? "B_Amber" : "B_Green",
                    r.ipqueryRisk >= 50 ? "B_RedSoft" : r.ipqueryRisk >= 20 ? "B_AmberSoft" : "B_GreenSoft");
            if (r.proxycheckRisk >= 0)
                AddBadge($"proxycheck风控: {r.proxycheckRisk}", r.proxycheckRisk >= 50 ? "B_Red" : r.proxycheckRisk >= 20 ? "B_Amber" : "B_Green",
                    r.proxycheckRisk >= 50 ? "B_RedSoft" : r.proxycheckRisk >= 20 ? "B_AmberSoft" : "B_GreenSoft");

            AddBadge(r.isDatacenter ? "机房/IDC: 是" : "机房/IDC: 否", r.isDatacenter ? "B_Amber" : "B_Green", r.isDatacenter ? "B_AmberSoft" : "B_GreenSoft");
            AddBadge(r.isProxy ? "Proxy: 是" : "Proxy: 否", r.isProxy ? "B_Red" : "B_TextDim", r.isProxy ? "B_RedSoft" : "B_Card");
            AddBadge(r.isVpn ? "VPN: 是" : "VPN: 否", r.isVpn ? "B_Amber" : "B_TextDim", r.isVpn ? "B_AmberSoft" : "B_Card");
            AddBadge(r.isTor ? "Tor: 是" : "Tor: 否", r.isTor ? "B_Red" : "B_TextDim", r.isTor ? "B_RedSoft" : "B_Card");
            if (r.isMobile) AddBadge("移动蜂窝网络", "B_Green", "B_GreenSoft");
            if (r.sharedDevicesIp >= 0 || r.sharedDevicesSubnet >= 0)
            {
                var devTxt = $"共享设备: 同IP {(r.sharedDevicesIp >= 0 ? r.sharedDevicesIp.ToString() : "-")} / 同段 {(r.sharedDevicesSubnet >= 0 ? r.sharedDevicesSubnet.ToString() : "-")}";
                var dFg = r.sharedDevicesIp >= 5 ? "B_Red" : r.sharedDevicesIp > 0 ? "B_Amber" : "B_Green";
                var dBg = r.sharedDevicesIp >= 5 ? "B_RedSoft" : r.sharedDevicesIp > 0 ? "B_AmberSoft" : "B_GreenSoft";
                AddBadge(devTxt, dFg, dBg, "来自 proxycheck.io 监测的同 IP 与同网段近期共享活跃设备数");
            }
            if (r.attackCount > 0)
                AddBadge($"历史攻击: {r.attackCount} 次", "B_Red", "B_RedSoft");

            detailPanel.Children.Add(badges);

            // 3. 出口 IP & Ping0.cc 核心卡片
            Border MakeCard(string cardTitle, UIElement body)
            {
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = cardTitle,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ResBrush("B_Accent"),
                    Margin = new Thickness(0, 0, 0, 8)
                });
                sp.Children.Add(body);
                return new Border
                {
                    Background = ResBrush("B_Card"),
                    BorderBrush = ResBrush("B_Line"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 10),
                    Child = sp
                };
            }

            UIElement CopyIpRow(string label, string val, string extraBadge)
            {
                var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var kTb = new TextBlock
                {
                    Text = label,
                    Width = 86,
                    Foreground = ResBrush("B_TextDim"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(kTb, Dock.Left);
                dp.Children.Add(kTb);

                var btnCopy = new Button
                {
                    Content = "复制",
                    Style = Application.Current.Resources["BtnGhost"] as Style,
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 11,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                btnCopy.Click += (_, _) =>
                {
                    try { Clipboard.SetText(val); inspectStatus.Text = $"已复制 IP：{val}"; } catch { }
                };
                DockPanel.SetDock(btnCopy, Dock.Right);
                dp.Children.Add(btnCopy);

                if (!string.IsNullOrEmpty(extraBadge))
                {
                    var b = new Border
                    {
                        Background = ResBrush("B_AccentSoft"),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 1, 6, 1),
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock { Text = extraBadge, Foreground = ResBrush("B_Accent"), FontSize = 11 }
                    };
                    DockPanel.SetDock(b, Dock.Right);
                    dp.Children.Add(b);
                }

                dp.Children.Add(new TextBox
                {
                    Text = val,
                    IsReadOnly = true,
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    Foreground = ResBrush("B_Text"),
                    FontFamily = ResFont("F_Mono"),
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });
                return dp;
            }

            void AddKvRow(Grid kvGrid, string key, string value, bool mono = false)
            {
                int rowIdx = kvGrid.RowDefinitions.Count;
                kvGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var kt = new TextBlock
                {
                    Text = key,
                    Foreground = ResBrush("B_TextDim"),
                    FontSize = 12,
                    Margin = new Thickness(0, 3, 8, 3),
                    VerticalAlignment = VerticalAlignment.Top
                };
                var vt = new TextBox
                {
                    Text = string.IsNullOrWhiteSpace(value) ? "-" : value,
                    IsReadOnly = true,
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    Foreground = ResBrush("B_Text"),
                    FontFamily = mono ? ResFont("F_Mono") : ResFont("F_Ui"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                Grid.SetRow(kt, rowIdx);
                Grid.SetColumn(kt, 0);
                Grid.SetRow(vt, rowIdx);
                Grid.SetColumn(vt, 1);
                kvGrid.Children.Add(kt);
                kvGrid.Children.Add(vt);
            }

            Grid NewKvGrid()
            {
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                return g;
            }

            var exitStack = new StackPanel();
            exitStack.Children.Add(CopyIpRow("主出口 IP", r.ip, r.ipVersion));
            if (!string.IsNullOrWhiteSpace(r.ipv4))
                exitStack.Children.Add(CopyIpRow("IPv4 出口", r.ipv4, "IPv4"));

            var kvPing = NewKvGrid();
            AddKvRow(kvPing, "ping0.cc", r.ping0GeoOk
                ? $"{r.ping0Location} | {r.ping0Asn} | {r.ping0Org}"
                : "直测未命中 / 需浏览器打开 ping0.cc ↗ 查看完整图谱");
            var devPart = (r.sharedDevicesIp >= 0 || r.sharedDevicesSubnet >= 0)
                ? $"同IP设备 {(r.sharedDevicesIp >= 0 ? r.sharedDevicesIp.ToString() : "-")} 台 / 同段 {(r.sharedDevicesSubnet >= 0 ? r.sharedDevicesSubnet.ToString() : "-")} 台"
                : "proxycheck 暂无共享记录";
            AddKvRow(kvPing, "共享人数", $"{devPart}（ping0.cc 共享人数受人机验证保护，请点右上角「ping0.cc ↗」直查）");
            AddKvRow(kvPing, "节点接入", $"{r.nodeType}://{r.server}:{r.serverPort}", mono: true);
            exitStack.Children.Add(kvPing);
            detailPanel.Children.Add(MakeCard("出口 IP 与 ping0.cc 实测", exitStack));

            // 3.5. ipx.al & IPPure 多库交叉验证卡片
            if (r.ipxOk || r.ippureOk)
            {
                var kvMulti = NewKvGrid();
                if (r.ipxOk)
                {
                    var tp = string.IsNullOrWhiteSpace(r.ipxType) ? "-" : r.ipxType;
                    var nt = string.IsNullOrWhiteSpace(r.ipxNative) ? "-" : r.ipxNative;
                    AddKvRow(kvMulti, "ipx.al 评分", $"{r.ipxScore} / 100（{r.ipxGrade}） | 类型: {tp} | {nt}{(r.ipxPseudoResi ? " | ⚠ 疑似伪家宽" : "")}");
                    if (r.ipxHumanPct >= 0)
                        AddKvRow(kvMulti, "人机流量比", $"人类 {r.ipxHumanPct:0.1}%  /  Bot {100.0 - r.ipxHumanPct:0.1}%（Cloudflare Radar）");
                    AddKvRow(kvMulti, "黑名单/暴露",
                        $"DNSBL 命中 {r.ipxDnsblHits}/{r.ipxDnsblTotal}  |  开放端口 {(string.IsNullOrWhiteSpace(r.ipxOpenPorts) ? "无" : r.ipxOpenPorts)}  |  漏洞 {r.ipxVulns}");
                    if (!string.IsNullOrWhiteSpace(r.ipxSummary))
                        AddKvRow(kvMulti, "ipx.al 诊断", r.ipxSummary);
                }
                if (r.ippureOk)
                {
                    AddKvRow(kvMulti, "IPPure 评估",
                        $"IPPure 系数 {(r.ippureFraudScore >= 0 ? r.ippureFraudScore + "%" : "-")}  |  属性: {(r.ippureIsResidential ? "住宅 IP" : "机房 IP")}  |  来源: {(r.ippureIsBroadcast ? "广播 IP" : "原生 IP")}");
                }
                detailPanel.Children.Add(MakeCard("ipx.al 与 IPPure 多库交叉体检", kvMulti));
            }

            // 4. 全量归属地与网络情报明细
            var kvDetail = NewKvGrid();
            AddKvRow(kvDetail, "归属地(中文)", string.IsNullOrWhiteSpace(r.countryCode) ? r.locationZh : $"{r.locationZh} ({r.countryCode})");
            AddKvRow(kvDetail, "国家/省/市", string.Join(" / ", new[] { r.country, r.region, r.city }.Where(x => !string.IsNullOrWhiteSpace(x))));
            AddKvRow(kvDetail, "原生对比", r.nativeDetail);
            AddKvRow(kvDetail, "时区 / 坐标", $"{r.timezone}{(string.IsNullOrEmpty(r.utcOffset) ? "" : $" (UTC{r.utcOffset})")}  |  {r.latLon}");
            AddKvRow(kvDetail, "邮编 / 货币", $"{(string.IsNullOrEmpty(r.postal) ? "-" : r.postal)}  |  {(string.IsNullOrEmpty(r.currency) ? "-" : r.currency)}");
            AddKvRow(kvDetail, "ASN 编号", string.IsNullOrWhiteSpace(r.asnCountry) ? r.asn : $"{r.asn} (注册国 {r.asnCountry} · {r.asnRir})", mono: true);
            AddKvRow(kvDetail, "ASN 名称", r.asnName);
            AddKvRow(kvDetail, "ISP 运营商", r.isp);
            AddKvRow(kvDetail, "所属组织", r.org);
            AddKvRow(kvDetail, "网段 CIDR", r.cidr, mono: true);
            AddKvRow(kvDetail, "域名 / PTR", $"{(string.IsNullOrEmpty(r.domain) ? "-" : r.domain)}  |  {(string.IsNullOrEmpty(r.reverseDns) ? "-" : r.reverseDns)}");
            AddKvRow(kvDetail, "数据源", r.sourcesUsed.Count > 0 ? string.Join(" · ", r.sourcesUsed) : "-");
            AddKvRow(kvDetail, "检测时间", r.checkedAt);
            detailPanel.Children.Add(MakeCard("IP 全部详细信息", kvDetail));
        }

        async Task InspectNodeAsync(NodeEntry node, bool forceRefresh)
        {
            activeNode = node;
            btnRecheck.IsEnabled = true;

            if (!forceRefresh && node.ipInfo is { } cached && !string.IsNullOrWhiteSpace(cached.ip))
            {
                inspectStatus.Text = $"已缓存结果（{cached.checkedAt}）";
                RenderReport(node, cached);
                return;
            }

            inspectCts?.Cancel();
            inspectCts?.Dispose();
            var cts = new CancellationTokenSource();
            inspectCts = cts;

            lastPing0Url = null;
            lastIpxUrl = null;
            btnOpenPing0.IsEnabled = false;
            btnOpenIpx.IsEnabled = false;
            inspectStatus.Text = "正在探测出口 IP 并查询 ping0 / ipx.al / IPPure / 多源风控 …";
            RenderPlaceholder($"正在检测：{node.name}",
                "1. 启动临时 sing-box 通道测量节点真实出口 IP、ping0.cc/geo 与 IPPure 实测；\n" +
                "2. 并发聚合 ipx.al（健康分/DNSBL/伪家宽/Cloudflare Radar 人机比）、ipquery、proxycheck、ip-api、ip.guide、ipwho.is。\n\n通常耗时 2~5 秒，切换其他节点可立即取消。");

            try
            {
                // 轻微防抖：用户连续快速点选时只执行最后一次
                if (!forceRefresh)
                    await Task.Delay(80, cts.Token);

                var (rc, so, se) = await Py.RunAsync(Paths.NodeProxy, cts.Token, "ipcheck", "--node", node.link, "--json");
                if (cts.Token.IsCancellationRequested || activeNode != node) return;

                if (rc == 0 && !string.IsNullOrWhiteSpace(so))
                {
                    var rep = JsonSerializer.Deserialize<IpPurityReport>(so.Trim(), Json.Loose);
                    if (rep != null && !string.IsNullOrWhiteSpace(rep.ip))
                    {
                        node.ipInfo = rep;
                        _ = Task.Run(() => { try { Store.SaveNodes(nodes); } catch { } });
                        UpdateRowBadge(node);
                        if (sortByScoreChk.IsChecked == true)
                            RenderItems?.Invoke();
                        inspectStatus.Text = $"检测完成 · 耗时 {(rep.latencyMs > 0 ? rep.latencyMs + " ms" : "-")}";
                        RenderReport(node, rep);
                        return;
                    }
                }
                inspectStatus.Text = "检测失败";
                RenderPlaceholder("出口 IP 纯净度检测失败", $"{se}\n{so}".Trim());
            }
            catch (OperationCanceledException)
            {
                // 用户切换节点或关闭窗口
            }
            catch (Exception ex)
            {
                if (activeNode == node)
                {
                    inspectStatus.Text = "检测异常";
                    RenderPlaceholder("检测异常", ex.Message);
                }
            }
        }

        btnRecheck.Click += async (_, _) =>
        {
            if (activeNode != null)
                await InspectNodeAsync(activeNode, forceRefresh: true);
        };

        btnOpenPing0.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(lastPing0Url))
            {
                try { Process.Start(new ProcessStartInfo(lastPing0Url) { UseShellExecute = true }); }
                catch { }
            }
        };

        btnOpenIpx.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(lastIpxUrl))
            {
                try { Process.Start(new ProcessStartInfo(lastIpxUrl) { UseShellExecute = true }); }
                catch { }
            }
        };

        // ================== 渲染节点列表 ==================
        bool suppressSelChanged = false;
        void RenderListItems(string kw, bool preserveActive = true)
        {
            suppressSelChanged = true;
            try
            {
                lb.Items.Clear();
                rowChecks.Clear();
                rowBadges.Clear();
                lastIdx = -1;
                var k = (kw ?? "").Trim();
                ListBoxItem? activeLbi = null;
                foreach (var n in GetOrderedNodes())
                {
                    if (onlyAliveChk.IsChecked == true && !(n.delayMs > 0)) continue;
                    if (k.Length > 0 && !(n.label ?? "").Contains(k, StringComparison.OrdinalIgnoreCase)
                                     && !(n.type ?? "").Contains(k, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int myIdx = lb.Items.Count;
                    var rowPanel = new DockPanel { Margin = new Thickness(2, 2, 2, 2) };

                    var chk = new CheckBox
                    {
                        IsChecked = selectedSet.Contains(n.label ?? ""),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    };
                    DockPanel.SetDock(chk, Dock.Left);
                    rowPanel.Children.Add(chk);

                    var badgeTb = new TextBlock
                    {
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(8, 0, 2, 0),
                        Visibility = Visibility.Collapsed
                    };
                    if (!string.IsNullOrEmpty(n.link))
                        rowBadges[n.link] = badgeTb;
                    if (n.ipInfo != null)
                    {
                        badgeTb.Text = FormatRowBadge(n.ipInfo);
                        badgeTb.Foreground = n.ipInfo.purityScore >= 85 ? ResBrush("B_Green")
                                          : n.ipInfo.purityScore >= 70 ? ResBrush("B_Accent")
                                          : n.ipInfo.purityScore >= 50 ? ResBrush("B_Amber")
                                          : ResBrush("B_Red");
                        badgeTb.Visibility = Visibility.Visible;
                    }
                    DockPanel.SetDock(badgeTb, Dock.Right);
                    rowPanel.Children.Add(badgeTb);

                    var disp = n.delayMs > 0
                        ? $"[{n.delayMs} ms] {n.label}"
                        : (!string.IsNullOrEmpty(n.status) ? $"[{n.status}] {n.label}" : n.label);

                    rowPanel.Children.Add(new TextBlock
                    {
                        Text = disp,
                        Foreground = ResBrush("B_Text"),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var lbi = new ListBoxItem
                    {
                        Content = rowPanel,
                        Tag = n,
                        ToolTip = $"{n.label}\n（提示：单击预览 IP 详情，双击行直接勾选并加入节点池）",
                        Padding = new Thickness(6, 4, 6, 4),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch
                    };

                    void OnToggle(bool? state)
                    {
                        if (suppressToggle) return;
                        bool check = state == true;
                        var key = n.label ?? "";
                        if (check) selectedSet.Add(key);
                        else selectedSet.Remove(key);

                        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && lastIdx >= 0 && lastIdx < rowChecks.Count && lastIdx != myIdx)
                        {
                            suppressToggle = true;
                            int a = Math.Min(lastIdx, myIdx), b = Math.Max(lastIdx, myIdx);
                            for (int idx = a; idx <= b; idx++)
                            {
                                rowChecks[idx].chk.IsChecked = check;
                                var rk = rowChecks[idx].node.label ?? "";
                                if (check) selectedSet.Add(rk);
                                else selectedSet.Remove(rk);
                            }
                            suppressToggle = false;
                        }
                        lastIdx = myIdx;
                        UpdateCount();
                        lb.SelectedItem = lbi;
                    }

                    chk.Checked += (_, _) => OnToggle(true);
                    chk.Unchecked += (_, _) => OnToggle(false);
                    lbi.MouseDoubleClick += (_, e) =>
                    {
                        if (IsInsideElement(e.OriginalSource as DependencyObject, chk)) return;
                        e.Handled = true;
                        suppressToggle = true;
                        chk.IsChecked = true;
                        selectedSet.Add(n.label ?? "");
                        suppressToggle = false;
                        UpdateCount();
                        CommitAndClose();
                    };
                    rowChecks.Add((chk, n));
                    lb.Items.Add(lbi);
                    if (preserveActive && ReferenceEquals(n, activeNode))
                        activeLbi = lbi;
                }
                if (activeLbi != null)
                {
                    lb.SelectedItem = activeLbi;
                    lb.ScrollIntoView(activeLbi);
                }
                UpdateCount();
            }
            finally
            {
                suppressSelChanged = false;
            }
        }
        RenderItems = () => RenderListItems(searchBox.Text, preserveActive: true);

        lb.SelectionChanged += async (_, _) =>
        {
            if (suppressSelChanged) return;
            if (lb.SelectedItem is ListBoxItem lbi && lbi.Tag is NodeEntry n)
            {
                activeNode = n;
                btnRecheck.IsEnabled = true;
                if (n.ipInfo != null || autoCheckChk.IsChecked == true)
                {
                    await InspectNodeAsync(n, forceRefresh: false);
                }
                else
                {
                    lastPing0Url = null;
                    lastIpxUrl = null;
                    btnOpenPing0.IsEnabled = false;
                    btnOpenIpx.IsEnabled = false;
                    inspectStatus.Text = "未检测（已关闭自动检测）";
                    RenderPlaceholder($"已选中：{n.name}",
                        $"协议：{n.type} | 地址：{n.label}\n\n点击右上角「检测选中」即可通过代理通道检查该节点真实出口 IP 与 ping0/多源纯净度评分。");
                }
            }
        };

        RenderListItems("", preserveActive: false);
        RenderPlaceholder("点击左侧任意节点查看 IP 全部信息",
            "选中节点后，将自动通过代理通道探测真实出口 IP，并实时聚合展示：\n" +
            "• 综合纯净度评分（0~100）与风险级别（列表默认按评分由高到低排序）\n" +
            "• ping0.cc、ipx.al、IPPure、ipquery、proxycheck、ip-api、ip.guide、ipwho.is 全量情报\n" +
            "• 提示：勾选复选框可多选组成故障转移节点池；双击任意节点行可一键添加\n" +
            "• 点击下方「一键检测已选」支持多线程极速批量评测全部所选节点");

        searchBox.TextChanged += (_, _) => RenderListItems(searchBox.Text, preserveActive: true);
        onlyAliveChk.Checked += (_, _) => RenderListItems(searchBox.Text, preserveActive: true);
        onlyAliveChk.Unchecked += (_, _) => RenderListItems(searchBox.Text, preserveActive: true);
        sortByScoreChk.Checked += (_, _) => RenderListItems(searchBox.Text, preserveActive: true);
        sortByScoreChk.Unchecked += (_, _) => RenderListItems(searchBox.Text, preserveActive: true);

        btnBatchCheck.Click += async (_, _) =>
        {
            if (batchCts != null)
            {
                try { batchCts.Cancel(); } catch { }
                btnBatchCheck.IsEnabled = false;
                inspectStatus.Text = "正在停止批量检测 …";
                return;
            }

            var picked = nodes.Where(n => !string.IsNullOrEmpty(n.label) && selectedSet.Contains(n.label)).ToList();
            if (picked.Count == 0)
            {
                inspectStatus.Text = "请先勾选需要检测的节点（或点「全选当前」）";
                return;
            }

            var uncached = picked.Where(n => n.ipInfo == null || string.IsNullOrWhiteSpace(n.ipInfo.ip)).ToList();
            var targets = uncached.Count > 0 ? uncached : picked;
            int cachedSkipped = picked.Count - targets.Count;
            int workers = cmbWorkers.SelectedIndex switch { 0 => 8, 2 => 24, 3 => 32, _ => 16 };

            inspectCts?.Cancel();
            inspectCts?.Dispose();
            inspectCts = null;

            var cts = new CancellationTokenSource();
            batchCts = cts;
            cmbWorkers.IsEnabled = false;
            int done = 0, okCnt = 0, failCnt = 0;
            int total = targets.Count;
            btnBatchCheck.Content = $"停止检测 (0/{total})";
            inspectStatus.Text = cachedSkipped > 0
                ? $"批量 {workers} 线程并发检测 {total} 个节点（跳过已缓存 {cachedSkipped} 个）…"
                : $"批量 {workers} 线程并发检测 {total} 个节点 …";

            var tmpFile = Path.Combine(Path.GetTempPath(), $"kz_ipbatch_{Environment.ProcessId}_{Guid.NewGuid():N}.json");
            try
            {
                File.WriteAllText(tmpFile, JsonSerializer.Serialize(targets.Select(n => n.link).ToList()), System.Text.Encoding.UTF8);

                await Py.StreamLinesAsync(Paths.NodeProxy, cts.Token, line =>
                {
                    if (!line.StartsWith("{")) return;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var rootEl = doc.RootElement;
                        int idx = rootEl.TryGetProperty("idx", out var idxEl) ? idxEl.GetInt32() : -1;
                        bool okItem = rootEl.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                        IpPurityReport? rep = null;
                        if (okItem && rootEl.TryGetProperty("report", out var repEl))
                            rep = JsonSerializer.Deserialize<IpPurityReport>(repEl.GetRawText(), Json.Loose);

                        var node = (idx >= 0 && idx < targets.Count) ? targets[idx] : null;
                        win.Dispatcher.InvokeAsync(() =>
                        {
                            done++;
                            if (node != null && rep != null && !string.IsNullOrWhiteSpace(rep.ip))
                            {
                                okCnt++;
                                node.ipInfo = rep;
                                UpdateRowBadge(node);
                                if (activeNode == node || activeNode == null)
                                {
                                    activeNode = node;
                                    btnRecheck.IsEnabled = true;
                                    RenderReport(node, rep);
                                }
                            }
                            else
                            {
                                failCnt++;
                            }
                            btnBatchCheck.Content = $"停止检测 ({done}/{total})";
                            inspectStatus.Text = $"批量 {workers} 线程检测中：{done}/{total}（成功 {okCnt} · 失败 {failCnt}）";
                            if (sortByScoreChk.IsChecked == true && done % 5 == 0)
                                RenderItems?.Invoke();
                        });
                        if (done % 8 == 0)
                            _ = Task.Run(() => { try { Store.SaveNodes(nodes); } catch { } });
                    }
                    catch { }
                }, "ipcheck-batch", "--file", tmpFile, "--workers", workers.ToString());
            }
            catch (OperationCanceledException)
            {
                // 用户手动停止或关闭窗口
            }
            finally
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                _ = Task.Run(() => { try { Store.SaveNodes(nodes); } catch { } });
                bool wasCancelled = cts.IsCancellationRequested;
                cts.Dispose();
                batchCts = null;
                btnBatchCheck.IsEnabled = true;
                cmbWorkers.IsEnabled = true;
                UpdateCount();
                if (sortByScoreChk.IsChecked == true)
                    RenderItems?.Invoke();
                if (wasCancelled)
                {
                    inspectStatus.Text = $"已停止批量检测：完成 {done}/{total}（已保存 {okCnt} 条结果）";
                }
                else
                {
                    var tested = picked.Where(x => x.ipInfo != null).Select(x => x.ipInfo!).ToList();
                    int g85 = tested.Count(x => x.purityScore >= 85);
                    int g70 = tested.Count(x => x.purityScore is >= 70 and < 85);
                    int g50 = tested.Count(x => x.purityScore is >= 50 and < 70);
                    int g0 = tested.Count(x => x.purityScore < 50);
                    inspectStatus.Text = $"批量检测完成：{okCnt}/{total} 成功 · 极净{g85} 纯净{g70} 中性{g50} 高危{g0}";
                }
            }
        };

        win.Closed += (_, _) =>
        {
            try { inspectCts?.Cancel(); inspectCts?.Dispose(); } catch { }
            try { batchCts?.Cancel(); batchCts?.Dispose(); } catch { }
        };

        win.Content = root;
        win.ShowDialog();
        return result;
    }
}
