using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KZManager;

/// <summary>针对多选实例的批量配置修改对话框（仅修改勾选启用的项，其余字段保持不变）。</summary>
public sealed class BatchEditOptions
{
    public bool ApplyTags;
    public string Tags = "";
    public bool AppendTags = true;

    public bool ApplyPlatform;
    public string Platform = "windows";

    public bool ApplyRegion;
    public string Region = "";

    public bool ApplyTimezone;
    public string Timezone = "";

    public bool ApplyLang;
    public string Lang = "";

    public bool ApplyProxy;
    public string Proxy = "";

    public bool ApplyNode;
    public string Node = "";

    public bool ApplyRows;
    public string Rows = "1";

    public bool ApplySidebar;
    public string Sidebar = "on";

    public bool ApplyMouseGestures;
    public bool MouseGestures = true;

    public bool ApplyWebRtc;
    public string WebRtc = "strict";

    public bool ApplyKillSwitch;
    public bool KillSwitch;

    public bool ApplyCnBypass;
    public bool CnBypass = true;

    public bool ApplyDefaultUrl;
    public string DefaultAccountUrl = "";

    public bool ApplyExtra;
    public string Extra = "";

    public bool RandomizeFingerprint;

    public bool HasAnyChange =>
        ApplyTags || ApplyPlatform || ApplyRegion || ApplyTimezone || ApplyLang ||
        ApplyProxy || ApplyNode || ApplyRows || ApplySidebar || ApplyMouseGestures ||
        ApplyWebRtc || ApplyKillSwitch || ApplyCnBypass || ApplyDefaultUrl ||
        ApplyExtra || RandomizeFingerprint;

    public void ApplyTo(Profile p, IReadOnlyDictionary<string, string>? nodeLabelToLink = null)
    {
        if (ApplyTags)
        {
            if (AppendTags && !string.IsNullOrWhiteSpace(p.tags))
            {
                var cur = p.tags.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                var add = Tags.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                              .Select(x => x.Trim()).Where(x => x.Length > 0);
                foreach (var t in add)
                    if (!cur.Contains(t, StringComparer.OrdinalIgnoreCase)) cur.Add(t);
                p.tags = string.Join(",", cur);
            }
            else
            {
                p.tags = Tags.Trim();
            }
        }
        if (ApplyPlatform) p.platform = Platform;
        if (ApplyRegion) p.region = Region.Trim();
        if (ApplyTimezone) p.timezone = Timezone.Trim();
        if (ApplyLang) p.lang = Lang.Trim();
        if (ApplyProxy) p.proxy = Proxy.Trim();
        if (ApplyNode)
        {
            var parts = Node.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(x => x.Trim()).Where(x => x.Length > 0)
                            .Select(seg => (nodeLabelToLink != null && nodeLabelToLink.TryGetValue(seg, out var lk)) ? lk : seg);
            p.node = string.Join("|", parts);
        }
        if (ApplyRows) p.rows = Rows;
        if (ApplySidebar) p.sidebar = Sidebar;
        if (ApplyMouseGestures) p.mouseGestures = MouseGestures;
        if (ApplyWebRtc) p.webrtc = WebRtc;
        if (ApplyKillSwitch) p.killSwitch = KillSwitch;
        if (ApplyCnBypass) p.cnBypass = CnBypass;
        if (ApplyDefaultUrl) p.defaultAccountUrl = DefaultAccountUrl.Trim();
        if (ApplyExtra) p.extra = Extra.Trim();
    }
}

public static class BatchEditDialog
{
    static Brush ResBrush(string key) => Application.Current.Resources[key] as Brush ?? Brushes.Transparent;
    static FontFamily ResFont(string key) => Application.Current.Resources[key] as FontFamily ?? new FontFamily("Microsoft YaHei UI");

    public static BatchEditOptions? Show(Window owner, List<string> targetNames, List<NodeEntry> nodes)
    {
        BatchEditOptions? result = null;
        var win = new Window
        {
            Title = $"批量修改实例配置（已选 {targetNames.Count} 个实例）",
            Width = 720,
            Height = 640,
            MinWidth = 600,
            MinHeight = 480,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ResBrush("B_Bg"),
            FontFamily = ResFont("F_Ui"),
            Foreground = ResBrush("B_Text"),
            ResizeMode = ResizeMode.CanResize
        };

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var previewList = string.Join("、", targetNames.Take(6)) + (targetNames.Count > 6 ? $" 等 {targetNames.Count} 个" : "");
        var header = new Border
        {
            Background = ResBrush("B_AccentSoft"),
            BorderBrush = ResBrush("B_Accent"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 12),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = $"目标实例：{previewList}",
                        Foreground = ResBrush("B_Text"),
                        FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = "只有勾选了左侧复选框的字段才会覆盖/写入目标实例；未勾选字段保持各实例原值不变。",
                        Foreground = ResBrush("B_TextDim"),
                        FontSize = 11.5,
                        Margin = new Thickness(0, 3, 0, 0)
                    }
                }
            }
        };
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var form = new Grid();
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var scroll = new ScrollViewer
        {
            Content = form,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        CheckBox AddRow(string label, UIElement editor)
        {
            int r = form.RowDefinitions.Count;
            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var chk = new CheckBox
            {
                Content = label,
                Foreground = ResBrush("B_Text"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 6, 10, 6)
            };
            editor.IsEnabled = false;
            chk.Checked += (_, _) => editor.IsEnabled = true;
            chk.Unchecked += (_, _) => editor.IsEnabled = false;

            Grid.SetRow(chk, r);
            Grid.SetColumn(chk, 0);
            if (editor is FrameworkElement fe) fe.Margin = new Thickness(0, 5, 0, 5);
            Grid.SetRow(editor, r);
            Grid.SetColumn(editor, 1);
            form.Children.Add(chk);
            form.Children.Add(editor);
            return chk;
        }

        TextBox MakeBox(string text = "", string tip = "") => new()
        {
            Style = Application.Current.Resources["Input"] as Style,
            Text = text,
            ToolTip = tip,
            Height = 32
        };

        ComboBox MakeCombo(IEnumerable<string> items, int selIdx = 0, bool editable = false)
        {
            var cb = new ComboBox
            {
                Style = Application.Current.Resources["Combo"] as Style,
                ItemContainerStyle = Application.Current.Resources["ComboItem"] as Style,
                IsEditable = editable,
                Height = 32
            };
            foreach (var it in items) cb.Items.Add(it);
            if (cb.Items.Count > 0 && selIdx >= 0 && selIdx < cb.Items.Count) cb.SelectedIndex = selIdx;
            return cb;
        }

        // 1. 标签
        var tagPanel = new DockPanel();
        var cmbTagMode = MakeCombo(new[] { "追加到原标签", "覆盖原标签" }, 0);
        cmbTagMode.Width = 128;
        cmbTagMode.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(cmbTagMode, Dock.Right);
        var txtTags = MakeBox("", "多个标签用逗号分隔，如 养号,日区,主力");
        tagPanel.Children.Add(cmbTagMode);
        tagPanel.Children.Add(txtTags);
        var chkTags = AddRow("修改标签", tagPanel);

        // 2. 平台
        var cmbPlat = MakeCombo(new[] { "windows", "macos", "linux" }, 0);
        var chkPlat = AddRow("操作系统平台", cmbPlat);

        // 3. 地区
        var cmbRegion = MakeCombo(new[] { "", "US", "JP", "HK", "SG", "TW", "KR", "GB", "DE", "FR", "CA", "AU" }, 0, editable: true);
        cmbRegion.ToolTip = "国家代码（如 US/JP/HK），留空则由名称与时区自动推断";
        var chkRegion = AddRow("声明地区", cmbRegion);

        // 4. 时区 & 语言
        var txtTz = MakeBox("", "如 America/New_York、Asia/Tokyo、Europe/London");
        var chkTz = AddRow("时区 (timezone)", txtTz);

        var txtLang = MakeBox("", "如 en-US,en 或 ja-JP,ja,en-US,en");
        var chkLang = AddRow("浏览器语言", txtLang);

        // 5. 代理 URI & 节点池
        var txtProxy = MakeBox("", "如 socks5://127.0.0.1:10808（留空表示清空直连）");
        var chkProxy = AddRow("固定代理 URI", txtProxy);

        var nodePanel = new DockPanel();
        var btnPickNodes = new Button
        {
            Content = "从节点库选择…",
            Style = Application.Current.Resources["BtnSubtle"] as Style,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 0, 0)
        };
        DockPanel.SetDock(btnPickNodes, Dock.Right);
        var txtNode = new TextBox
        {
            Style = Application.Current.Resources["Input"] as Style,
            AcceptsReturn = true,
            Height = 56,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ToolTip = "每行一个节点或使用 | 分隔（留空表示清空节点池）"
        };
        btnPickNodes.Click += (_, _) =>
        {
            if (nodes.Count == 0)
            {
                MessageBox.Show("节点库为空，请先导入节点。", "选择节点池");
                return;
            }
            var picked = NodePickerDialog.Show(win, nodes, txtNode.Text);
            if (picked != null) txtNode.Text = picked;
        };
        nodePanel.Children.Add(btnPickNodes);
        nodePanel.Children.Add(txtNode);
        var chkNode = AddRow("节点 / 节点池", nodePanel);

        // 6. WebRTC / 熔断 / 国内分流
        var cmbWebRtc = MakeCombo(new[] { "strict", "disable_non_proxied_udp", "public_only" }, 0);
        var chkWebRtc = AddRow("WebRTC 策略", cmbWebRtc);

        var cmbKill = MakeCombo(new[] { "开启（代理断开绝不直连）", "关闭" }, 0);
        var chkKill = AddRow("断线熔断器", cmbKill);

        var cmbCn = MakeCombo(new[] { "开启（国内直连加速）", "关闭（全部流量走代理）" }, 0);
        var chkCn = AddRow("国内直连分流", cmbCn);

        // 7. 书签栏 / 侧边栏 / 手势 / 启动页 / 附加参数
        var cmbRows = MakeCombo(new[] { "1", "2", "3" }, 0);
        var chkRows = AddRow("书签栏行数", cmbRows);

        var cmbSidebar = MakeCombo(new[] { "on", "off" }, 0);
        var chkSidebar = AddRow("右侧栏", cmbSidebar);

        var cmbGestures = MakeCombo(new[] { "开启（右键手势）", "关闭" }, 0);
        var chkGestures = AddRow("鼠标手势", cmbGestures);

        var txtDefaultUrl = MakeBox("", "如 https://accounts.google.com/（留空为默认主页）");
        var chkDefaultUrl = AddRow("默认打开网址", txtDefaultUrl);

        var txtExtra = MakeBox("", "附加 Chromium 启动命令行参数");
        var chkExtra = AddRow("附加启动参数", txtExtra);

        var chkRandomFp = new CheckBox
        {
            Content = "同时为每个已选实例生成全新独立随机 Seed 及相容硬件指纹（自动跳过 master 主控）",
            Foreground = ResBrush("B_Amber"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 6)
        };
        int randRow = form.RowDefinitions.Count;
        form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(chkRandomFp, randRow);
        Grid.SetColumnSpan(chkRandomFp, 2);
        form.Children.Add(chkRandomFp);

        // 底部按钮
        var foot = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var btnCancel = new Button
        {
            Content = "取消",
            Style = Application.Current.Resources["BtnGhost"] as Style,
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnCancel.Click += (_, _) => win.Close();

        var btnApply = new Button
        {
            Content = $"应用到 {targetNames.Count} 个实例",
            Style = Application.Current.Resources["BtnPrimary"] as Style,
            Padding = new Thickness(18, 7, 18, 7)
        };
        btnApply.Click += (_, _) =>
        {
            var opts = new BatchEditOptions
            {
                ApplyTags = chkTags.IsChecked == true,
                Tags = txtTags.Text,
                AppendTags = cmbTagMode.SelectedIndex == 0,
                ApplyPlatform = chkPlat.IsChecked == true,
                Platform = cmbPlat.SelectedItem?.ToString() ?? "windows",
                ApplyRegion = chkRegion.IsChecked == true,
                Region = cmbRegion.Text ?? "",
                ApplyTimezone = chkTz.IsChecked == true,
                Timezone = txtTz.Text,
                ApplyLang = chkLang.IsChecked == true,
                Lang = txtLang.Text,
                ApplyProxy = chkProxy.IsChecked == true,
                Proxy = txtProxy.Text,
                ApplyNode = chkNode.IsChecked == true,
                Node = txtNode.Text,
                ApplyRows = chkRows.IsChecked == true,
                Rows = cmbRows.SelectedItem?.ToString() ?? "1",
                ApplySidebar = chkSidebar.IsChecked == true,
                Sidebar = cmbSidebar.SelectedItem?.ToString() ?? "on",
                ApplyMouseGestures = chkGestures.IsChecked == true,
                MouseGestures = cmbGestures.SelectedIndex == 0,
                ApplyWebRtc = chkWebRtc.IsChecked == true,
                WebRtc = cmbWebRtc.SelectedItem?.ToString() ?? "strict",
                ApplyKillSwitch = chkKill.IsChecked == true,
                KillSwitch = cmbKill.SelectedIndex == 0,
                ApplyCnBypass = chkCn.IsChecked == true,
                CnBypass = cmbCn.SelectedIndex == 0,
                ApplyDefaultUrl = chkDefaultUrl.IsChecked == true,
                DefaultAccountUrl = txtDefaultUrl.Text,
                ApplyExtra = chkExtra.IsChecked == true,
                Extra = txtExtra.Text,
                RandomizeFingerprint = chkRandomFp.IsChecked == true
            };
            if (!opts.HasAnyChange)
            {
                MessageBox.Show("请至少勾选一项要批量修改的参数。", "批量修改", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (opts.ApplyProxy && !string.IsNullOrWhiteSpace(opts.Proxy)
                && !Fingerprint.ValidProxy(opts.Proxy, out var pErr))
            {
                MessageBox.Show("代理 URI 格式有误：" + pErr, "批量修改", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            result = opts;
            win.Close();
        };
        foot.Children.Add(btnCancel);
        foot.Children.Add(btnApply);
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);

        win.Content = root;
        win.ShowDialog();
        return result;
    }
}
