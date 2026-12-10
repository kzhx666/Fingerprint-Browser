using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace KZManager;

public partial class MainWindow : Window
{
    readonly ObservableCollection<InstanceRow> _rows = new();
    readonly Dictionary<string, Process> _launched = new();
    AppConfig _cfg = new();
    string _filter = "";
    string _sortCol = "";
    bool _sortAsc = true;

    PinWatcher? _pinWatcher;
    System.Threading.CancellationTokenSource? _aumidCts;
    System.Windows.Threading.DispatcherTimer? _totpTimer;
    bool _inspectorOpen = true;
    bool _loadingSettings;
    string _inspTotpSecret = "";
    readonly ObservableCollection<AccountOverviewRow> _accountRows = new();
    readonly ObservableCollection<HealthOverviewRow> _healthRows = new();

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(this);
        _cfg = Store.LoadConfig();
        Theme.Apply(_cfg.theme);
        TxtThemeIcon.Text = Theme.IsLight ? "☾" : "☀";
        RootLabel.Text = Paths.Root;
        Grid.ItemsSource = _rows;
        GridAccounts.ItemsSource = _accountRows;
        GridHealth.ItemsSource = _healthRows;
        Grid.AllowDrop = true;
        // 拖拽过程中强制显示四向箭头，别用系统默认的拖放光标
        Grid.GiveFeedback += (_, e) =>
        {
            e.UseDefaultCursors = false;
            Mouse.SetCursor(Cursors.Hand);
            e.Handled = true;
        };
        Grid.PreviewMouseLeftButtonDown += Grid_PreviewMouseLeftButtonDown;
        Grid.PreviewMouseMove += Grid_PreviewMouseMove;
        Grid.Drop += Grid_Drop;
        Grid.DragOver += Grid_DragOver;
        Grid.DragLeave += (_, _) => DropLine.Visibility = Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            RefreshKernelInfo();
            RefreshVaultIndicator();
            RefreshList();
            if (_rows.Count > 0 && Grid.SelectedIndex < 0)
                Grid.SelectedIndex = 0;

            // 监听任务栏固定目录：右键固定出来的空参数快捷方式自动修掉
            _pinWatcher = new PinWatcher(_cfg.chromeExe, Dispatcher, SetStatus);

            // 后台兜底：每 2 秒给所有实例的窗口补独立 AUMID + 实例图标。
            // 覆盖 GUI 启动、用户新开窗口、以及窗口重建等情况。
            MenuProxyPrecheck.IsChecked = _cfg.proxyPrecheck;
            MenuRegionCheck.IsChecked = _cfg.regionCheck;
            MenuRegionBlock.IsChecked = _cfg.regionCheckBlock;
            _aumidCts = new System.Threading.CancellationTokenSource();
            var token = _aumidCts.Token;
            Task.Run(() => WindowAumid.ApplyLoop(token), token);
            Task.Run(() => WindowIcon.ApplyLoop(token), token);
            // 智能默认浏览器：前台是哪个实例，点链接就落哪个实例
            Task.Run(() => SmartDefault.Run(token), token);

            // 每秒刷新一次 2FA 实时动态验证码（详情抽屉 & 账号中心）
            _totpTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _totpTimer.Tick += (_, _) => TickLiveTotp();
            _totpTimer.Start();

            if (Environment.GetCommandLineArgs().Contains("--edit-first") && _rows.Count > 0)
            {
                Grid.SelectedIndex = 0;
                Dispatcher.BeginInvoke(new Action(() => BtnEdit_Click(this, new RoutedEventArgs())));
            }
        };
    }

    void RefreshKernelInfo()
    {
        try
        {
            string chromeVer = "未找到内核";
            string major = "—";
            if (File.Exists(_cfg.chromeExe))
            {
                var vi = FileVersionInfo.GetVersionInfo(_cfg.chromeExe);
                chromeVer = string.IsNullOrWhiteSpace(vi.ProductVersion) ? (vi.FileVersion ?? "未知") : vi.ProductVersion;
                major = chromeVer.Split('.')[0];
            }
            string cppVer = "未检测到 Chrome++";
            var appDir = Path.GetDirectoryName(_cfg.chromeExe) ?? "";
            var vdll = Path.Combine(appDir, "version.dll");
            if (File.Exists(vdll))
            {
                var cvi = FileVersionInfo.GetVersionInfo(vdll);
                var cv = string.IsNullOrWhiteSpace(cvi.ProductVersion) ? (cvi.FileVersion ?? "") : cvi.ProductVersion;
                cppVer = string.IsNullOrWhiteSpace(cv) ? "Chrome++ 已就绪" : $"Chrome++ {cv}";
            }
            NavKernelPill.Text = major == "—" ? "未配置内核" : $"Chromium {major}";
            KpiKernel.Text = chromeVer;
            KpiKernelSub.Text = cppVer;
        }
        catch { }
    }

    void RefreshVaultIndicator()
    {
        bool unlocked = !SecurityVault.IsLocked;
        VaultDot.Fill = (Brush)Application.Current.Resources[unlocked ? "B_Green" : "B_Amber"];
        TxtSidebarVault.Text = unlocked
            ? "保险箱：已解锁"
            : (SecurityVault.IsInitialized ? "保险箱：已锁定" : "保险箱：未初始化");
    }

    // ---------------------------------------------------------------- 列表

    void RefreshList()
    {
        var prevName = Selected?.Name;
        var prevChecked = _rows.Where(x => x.IsSelected).Select(x => x.Name)
                               .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var running = ProcessQuery.ChromeDataDirs();
        var nodes = Store.LoadNodes();
        var nodeByLink = new Dictionary<string, string>();
        foreach (var n in nodes)
            if (!string.IsNullOrEmpty(n.link)) nodeByLink[n.link] = n.label;

        var allNames = Store.ListInstances();
        int totalAccounts = 0;
        int totalRunning = 0;
        int totalRisky = 0;

        var items = new List<InstanceRow>();
        // 没有列排序时用「自定义顺序」，点列头才临时按列排
        var source = string.IsNullOrEmpty(_sortCol)
            ? Store.ListInstancesOrdered(_cfg)
            : allNames;
        foreach (var name in source)
        {
            var p = Store.LoadProfile(name);
            var dataDir = Paths.DataDir(name).TrimEnd('\\');
            var isRunning = running.ContainsKey(dataDir);
            if (isRunning) totalRunning++;
            var accCount = p.accounts?.Count ?? 0;
            totalAccounts += accCount;
            var diag = FingerprintDiagnostic.Diagnose(p);
            if (diag.RiskScore > 0) totalRisky++;

            if (!string.IsNullOrEmpty(_filter))
            {
                if (_filter == "运行中")
                {
                    if (!isRunning) continue;
                }
                else
                {
                    var hay = $"{name} {p.tags} {p.platform} {p.timezone} {p.region} {p.seed} {p.fp_webgl}".ToLowerInvariant();
                    if (!hay.Contains(_filter)) continue;
                }
            }

            var isMaster = string.Equals(p.role, "master", StringComparison.OrdinalIgnoreCase);
            var coresTxt = string.IsNullOrWhiteSpace(p.fp_cores) ? "自动核" : $"{p.fp_cores}C";
            var memTxt = string.IsNullOrWhiteSpace(p.fp_memory) ? "自动内存" : $"{p.fp_memory}G";
            var gpuTxt = string.IsNullOrWhiteSpace(p.fp_webgl) ? "自动 GPU" : p.fp_webgl;
            var accBadge = accCount > 0
                ? (p.accounts!.Any(a => !string.IsNullOrWhiteSpace(a.TwoFactorSecret)) ? $"{accCount} 账号 · 2FA" : $"{accCount} 账号")
                : "";

            items.Add(new InstanceRow
            {
                Name = name,
                IsMaster = isMaster,
                Tags = p.tags,
                Platform = p.platform,
                Timezone = p.timezone,
                ProxyDisplay = ProxyText(p, nodeByLink),
                Seed = p.seed,
                Rows = p.rows,
                Status = isRunning ? $"运行中 ({running[dataDir]})" : "未运行",
                ExitStatus = ProxyPrecheck.Display(name),
                Dir = Paths.InstanceDir(name),
                Running = isRunning,
                HardwareSummary = $"{coresTxt} · {memTxt} · {gpuTxt}",
                AccountBadge = accBadge,
                RiskScore = diag.RiskScore,
                CdpPort = Fingerprint.CdpPortFor(name, p)
            });
        }

        if (!string.IsNullOrEmpty(_sortCol))
        {
            items = _sortCol switch
            {
                "Seed" => _sortAsc ? items.OrderBy(x => Num(x.Seed)).ToList()
                                   : items.OrderByDescending(x => Num(x.Seed)).ToList(),
                "Rows" => _sortAsc ? items.OrderBy(x => Num(x.Rows)).ToList()
                                   : items.OrderByDescending(x => Num(x.Rows)).ToList(),
                "Name" => _sortAsc ? items.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList()
                                   : items.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                "Tags" => _sortAsc ? items.OrderBy(x => x.Tags, StringComparer.OrdinalIgnoreCase).ToList()
                                   : items.OrderByDescending(x => x.Tags, StringComparer.OrdinalIgnoreCase).ToList(),
                "Platform" => _sortAsc ? items.OrderBy(x => x.Platform, StringComparer.OrdinalIgnoreCase).ToList()
                                       : items.OrderByDescending(x => x.Platform, StringComparer.OrdinalIgnoreCase).ToList(),
                "Timezone" => _sortAsc ? items.OrderBy(x => x.Timezone, StringComparer.OrdinalIgnoreCase).ToList()
                                       : items.OrderByDescending(x => x.Timezone, StringComparer.OrdinalIgnoreCase).ToList(),
                _ => items
            };
        }

        // 主控浏览器永远置顶（稳定排序，不影响组内顺序）
        items = items.OrderByDescending(x => x.IsMaster).ToList();

        _rows.Clear();
        foreach (var r in items)
        {
            if (prevChecked.Contains(r.Name)) r.IsSelected = true;
            r.PropertyChanged += Row_PropertyChanged;
            _rows.Add(r);
        }
        _lastRowCheckIdx = -1;

        if (!string.IsNullOrEmpty(prevName))
        {
            var match = _rows.FirstOrDefault(x => string.Equals(x.Name, prevName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) Grid.SelectedItem = match;
        }

        // 更新 KPI 概览与侧栏徽章
        KpiTotal.Text = allNames.Count.ToString();
        KpiRunning.Text = totalRunning.ToString();
        KpiRiskCount.Text = totalRisky.ToString();
        KpiRiskCount.Foreground = (Brush)Application.Current.Resources[totalRisky == 0 ? "B_Green" : "B_Amber"];
        NavProfileCount.Text = allNames.Count.ToString();
        NavAccountCount.Text = totalAccounts.ToString();

        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var runCount = _rows.Count(x => x.Running);
        var suffix = string.IsNullOrEmpty(_filter) ? "" : $"（已过滤，共 {allNames.Count} 个）";
        CountText.Text = $"显示 {_rows.Count} 个{suffix} · 运行中 {runCount} 个";
        UpdateButtons();
        UpdateSelectionBar();
        UpdateInspector();
    }

    int _lastRowCheckIdx = -1;
    bool _suppressSelSync;

    void Row_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_suppressSelSync && e.PropertyName == nameof(InstanceRow.IsSelected))
            UpdateSelectionBar();
    }

    void UpdateSelectionBar()
    {
        int cnt = _rows.Count(x => x.IsSelected);
        BatchActionBar.Visibility = cnt > 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchSelText.Text = $"已勾选 {cnt} 个实例";
        BtnBatchStart.Content = cnt > 0 ? $"启动已选 ({cnt})" : "批量启动";
        BtnBatchStop.Content = cnt > 0 ? $"停止已选 ({cnt})" : "批量停止";
        _suppressSelSync = true;
        ChkSelectAll.IsChecked = cnt == 0 ? false : (cnt == _rows.Count && _rows.Count > 0 ? true : null);
        _suppressSelSync = false;
    }

    void ChkRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox chk || chk.DataContext is not InstanceRow row) return;
        int idx = _rows.IndexOf(row);
        if (idx < 0) return;
        bool isChecked = chk.IsChecked == true;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _lastRowCheckIdx >= 0 && _lastRowCheckIdx < _rows.Count && _lastRowCheckIdx != idx)
        {
            _suppressSelSync = true;
            int a = Math.Min(_lastRowCheckIdx, idx), b = Math.Max(_lastRowCheckIdx, idx);
            for (int i = a; i <= b; i++)
                _rows[i].IsSelected = isChecked;
            _suppressSelSync = false;
            UpdateSelectionBar();
        }
        _lastRowCheckIdx = idx;
    }

    List<string> RequireCheckedInstances(string actionTitle)
    {
        var names = _rows.Where(x => x.IsSelected).Select(x => x.Name).ToList();
        if (names.Count == 0)
        {
            MessageBox.Show("请先在列表最左侧勾选至少一个实例。\n（小技巧：支持 Shift+点击复选框连选，或点表头全选当前列表）",
                            actionTitle, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return names;
    }

    void BtnBatchMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.ContextMenu is not null)
        {
            b.ContextMenu.PlacementTarget = b;
            b.ContextMenu.IsOpen = true;
        }
    }

    void BtnBatchSelectAll_Click(object sender, RoutedEventArgs e)
    {
        _suppressSelSync = true;
        foreach (var r in _rows) r.IsSelected = true;
        _suppressSelSync = false;
        UpdateSelectionBar();
    }

    void BtnBatchInvert_Click(object sender, RoutedEventArgs e)
    {
        _suppressSelSync = true;
        foreach (var r in _rows) r.IsSelected = !r.IsSelected;
        _suppressSelSync = false;
        UpdateSelectionBar();
    }

    void BtnBatchClearSel_Click(object sender, RoutedEventArgs e)
    {
        _suppressSelSync = true;
        foreach (var r in _rows) r.IsSelected = false;
        _suppressSelSync = false;
        UpdateSelectionBar();
    }

    static long Num(string s) => long.TryParse(s, out var v) ? v : 0;

    static string ShortNodeTitle(string spec, Dictionary<string, string> nodeByLink)
    {
        var full = Store.NodeDisplayName(spec, nodeByLink);
        var dot = full.IndexOf(" · ", StringComparison.Ordinal);
        return dot > 0 ? full[..dot] : full;
    }

    static string ProxyText(Profile p, Dictionary<string, string> nodeByLink)
    {
        if (!string.IsNullOrEmpty(p.proxy)) return p.proxy;
        if (string.IsNullOrEmpty(p.node)) return "直连";

        var parts = p.node.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (parts.Count == 2)
            return $"{ShortNodeTitle(parts[0], nodeByLink)} + {ShortNodeTitle(parts[1], nodeByLink)}";
        if (parts.Count > 2)
            return $"{ShortNodeTitle(parts[0], nodeByLink)} 等 {parts.Count} 节点 (自动)";

        var one = parts[0];
        return Store.NodeDisplayName(one, nodeByLink);
    }

    InstanceRow? Selected => Grid.SelectedItem as InstanceRow;

    void UpdateButtons()
    {
        var sel = Selected;
        BtnStart.IsEnabled = sel is { Running: false };
        BtnStop.IsEnabled = sel is { Running: true };
        BtnEdit.IsEnabled = sel is not null;
        BtnClone.IsEnabled = sel is not null;
        BtnMore.IsEnabled = sel is not null;
    }

    void SetStatus(string s) => StatusText.Text = s;

    // ---------------------------------------------------------------- 事件

    // ---------------------------------------------------------------- 拖拽排序

    Point _dragStart;
    InstanceRow? _dragRow;
    bool _dragging;

    void Grid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragging = false;
        _dragRow = null;
        // 只有按在拖动把手列才允许拖拽排序（避开复选框列与文字列，点其它地方只是选中）
        var pt = e.GetPosition(Grid);
        double col0W = Grid.Columns.Count > 0 ? Grid.Columns[0].ActualWidth : 0; // 复选框列
        double col1W = Grid.Columns.Count > 1 ? Grid.Columns[1].ActualWidth : 0; // 手柄列
        // 允许在复选框右边缘至手柄列右侧区域按住拖动
        if (pt.X >= col0W - 4 && pt.X <= col0W + col1W + 6)
            _dragRow = RowAt(pt);
    }

    void Grid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragRow is null || _dragging) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStart.X) < 14 && Math.Abs(pos.Y - _dragStart.Y) < 14) return;

        // 有搜索过滤时不让拖，否则重排会乱
        if (!string.IsNullOrEmpty(_filter))
        {
            SetStatus("请先清空搜索框再拖动排序");
            _dragRow = null;
            return;
        }
        _dragging = true;
        Mouse.OverrideCursor = Cursors.Hand;
        try
        {
            DragDrop.DoDragDrop(Grid, _dragRow, DragDropEffects.Move);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
        _dragging = false;
        _dragRow = null;
    }

    /// <summary>算出插入位置的 Y 坐标（在 Grid 坐标系里）。</summary>
    double InsertionY(double y)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (Grid.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow row) continue;
            var p = row.TranslatePoint(new Point(0, 0), Grid);
            if (y < p.Y + row.ActualHeight / 2) return p.Y;
            if (y < p.Y + row.ActualHeight) return p.Y + row.ActualHeight;
        }
        if (_rows.Count > 0 &&
            Grid.ItemContainerGenerator.ContainerFromIndex(_rows.Count - 1) is DataGridRow last)
            return last.TranslatePoint(new Point(0, last.ActualHeight), Grid).Y;
        return y;
    }

    void Grid_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(InstanceRow)) is not InstanceRow || !string.IsNullOrEmpty(_filter))
        {
            e.Effects = DragDropEffects.None;
            DropLine.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Move;
        var y = InsertionY(e.GetPosition(Grid).Y);
        DropLine.Margin = new Thickness(6, Math.Max(0, y - 1), 6, 0);
        DropLine.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    void Grid_Drop(object sender, DragEventArgs e)
    {
        DropLine.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(typeof(InstanceRow)) is not InstanceRow src) return;
        var target = RowAt(e.GetPosition(Grid));
        if (target is null || ReferenceEquals(src, target)) return;

        var from = _rows.IndexOf(src);
        var to = _rows.IndexOf(target);
        if (from < 0 || to < 0) return;

        // 落到目标行上方还是下方，按鼠标位置判断
        var rowEl = (DataGridRow)Grid.ItemContainerGenerator.ContainerFromItem(target);
        if (rowEl is not null)
        {
            var p = e.GetPosition(rowEl);
            if (p.Y > rowEl.ActualHeight / 2) to++;
        }
        if (to > from) to--;
        if (to < 0) to = 0;
        if (to == from) return;

        _rows.Move(from, to);
        _sortCol = "";                       // 手动拖过就回到自定义顺序
        foreach (var c in Grid.Columns) c.SortDirection = null;
        Store.SaveOrder(_cfg, _rows.Select(x => x.Name));
        SetStatus($"已调整顺序：{src.Name} → 第 {to + 1} 位");
    }

    InstanceRow? RowAt(Point pt)
    {
        // 先走视觉树
        var hit = Grid.InputHitTest(pt) as DependencyObject;
        while (hit is not null and not DataGridRow)
            hit = VisualTreeHelper.GetParent(hit);
        if (hit is DataGridRow r && r.Item is InstanceRow ir) return ir;

        // 兜底：按 Y 坐标反算行号
        for (int i = 0; i < _rows.Count; i++)
        {
            if (Grid.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow row)
                continue;
            try
            {
                var p = row.TranslatePoint(new Point(0, 0), Grid);
                if (pt.Y >= p.Y && pt.Y <= p.Y + row.ActualHeight) return _rows[i];
            }
            catch { }
        }
        return null;
    }

    void MoveSelected(int delta)
    {
        var sel = Selected;
        if (sel is null) return;
        if (!string.IsNullOrEmpty(_filter))
        {
            SetStatus("请先清空搜索框再调整顺序");
            return;
        }
        var from = _rows.IndexOf(sel);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= _rows.Count) return;

        _rows.Move(from, to);
        _sortCol = "";
        foreach (var c in Grid.Columns) c.SortDirection = null;
        Store.SaveOrder(_cfg, _rows.Select(x => x.Name));
        Grid.SelectedItem = sel;
        SetStatus($"已调整顺序：{sel.Name} → 第 {to + 1} 位");
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BtnClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _filter = SearchBox.Text.Trim().ToLowerInvariant();
        SyncFilterChipHighlight();
        RefreshList();
    }

    void BtnClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        UpdateInspector();
    }

    void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var col = e.Column.SortMemberPath;
        if (string.IsNullOrEmpty(col)) return;
        if (_sortCol == col) _sortAsc = !_sortAsc;
        else { _sortCol = col; _sortAsc = true; }

        foreach (var c in Grid.Columns) c.SortDirection = null;
        e.Column.SortDirection = _sortAsc
            ? System.ComponentModel.ListSortDirection.Ascending
            : System.ComponentModel.ListSortDirection.Descending;
        RefreshList();
    }

    void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected is { Running: false }) StartInstance(Selected);
    }

    protected override void OnClosed(EventArgs e)
    {
        _totpTimer?.Stop();
        _pinWatcher?.Dispose();
        _aumidCts?.Cancel();
        _aumidCts?.Dispose();
        base.OnClosed(e);
    }

    void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshKernelInfo();
        RefreshVaultIndicator();
        RefreshList();
        if (ViewAccounts.Visibility == Visibility.Visible) RefreshAccountsGrid();
        else if (ViewProxies.Visibility == Visibility.Visible) { RefreshProxyPool(); RefreshNodeLibrary(); }
        else if (ViewExtensions.Visibility == Visibility.Visible) RefreshExtensions();
        SetStatus("已刷新全部数据");
    }

    void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        var next = Theme.Toggle();
        TxtThemeIcon.Text = next == "light" ? "☾" : "☀";
        _cfg.theme = next;
        Store.SaveConfig(_cfg);
        RefreshVaultIndicator();
        UpdateInspector();
        SetStatus(next == "light" ? "已切换到浅色主题" : "已切换到深色主题");
    }

    void BtnNew_Click(object sender, RoutedEventArgs e)
    {
        var name = InputDialog.Ask(this, "新建实例", "实例名称（同时作为目录名）", "新实例");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var vNewErr = PathGuard.ValidateName(name);
        if (vNewErr is not null)
        {
            MessageBox.Show("实例名称无效：" + vNewErr, "新建实例", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (Directory.Exists(Paths.InstanceDir(name)))
        {
            MessageBox.Show("同名实例已存在。", "新建实例", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var p = new Profile
        {
            name = name,
            seed = Random.Shared.Next(10000, 999999).ToString(),
            platform = "windows",
            timezone = "America/New_York",
            rows = _cfg.defaultRows.ToString()
        };

        var dlg = new EditDialog(p, true) { Owner = this };
        if (dlg.ShowDialog() != true)
        {
            try { Directory.Delete(Paths.InstanceDir(name), true); } catch { }
            return;
        }
        Store.SaveProfile(name, dlg.Result);
        RefreshList();
        SetStatus($"已创建实例 {name}");
    }

    void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel is null) return;
        var p = Store.LoadProfile(sel.Name);
        var dlg = new EditDialog(p, false) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var newName = (dlg.Result.name ?? "").Trim();
        if (newName.Length == 0) { MessageBox.Show("名称不能为空", "编辑实例"); return; }

        if (!string.Equals(newName, sel.Name, StringComparison.Ordinal))
        {
            if (!Store.RenameInstance(sel.Name, newName, out var err))
            {
                MessageBox.Show("改名失败：" + err, "编辑实例",
                                MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
        Store.SaveProfile(newName, dlg.Result);
        RefreshList();
        SetStatus($"已保存 {newName}");
    }

    void BtnClone_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel is null) return;
        var name = InputDialog.Ask(this, "克隆实例", "新实例名称", sel.Name + "-副本");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var vCloneErr = PathGuard.ValidateName(name);
        if (vCloneErr is not null)
        {
            MessageBox.Show("克隆实例名称无效：" + vCloneErr, "克隆实例", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (Directory.Exists(Paths.InstanceDir(name)))
        {
            MessageBox.Show("同名实例已存在。", "克隆实例", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var srcData = Paths.DataDir(sel.Name);
        var withData = false;
        if (Directory.Exists(srcData))
        {
            long size = 0;
            try
            {
                size = new DirectoryInfo(srcData).EnumerateFiles("*", SearchOption.AllDirectories)
                                                 .Sum(f => f.Length);
            }
            catch { }
            var r = MessageBox.Show(
                $"要连数据目录一起复制吗？\n\n是 = 完整克隆（书签/密码/历史/扩展/登录态，约 {size / 1024 / 1024} MB）\n否 = 只复制配置\n\n完整克隆会跳过缓存目录。",
                "克隆实例", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            withData = r == MessageBoxResult.Yes;
        }

        SetStatus(withData ? $"正在完整克隆 {sel.Name} …" : "正在克隆配置 …");
        var args = new List<string> { "clone", "--from", sel.Name, "--to", name, "--force" };
        if (withData) args.Add("--with-data");
        var (code, so, se) = Py.Run(Paths.SnapshotPy, args.ToArray());
        if (code != 0)
        {
            MessageBox.Show($"克隆失败：\n\n{so}\n{se}", "克隆", MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("克隆失败");
            return;
        }
        RefreshList();
        SetStatus($"已克隆：{sel.Name} → {name}");
    }

    void BtnMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.ContextMenu is not null)
        {
            b.ContextMenu.PlacementTarget = b;
            b.ContextMenu.IsOpen = true;
        }
    }

    // ---------------------------------------------------------------- 启动 / 停止

    void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } r) StartInstance(r);
    }

    void StartInstance(InstanceRow row)
    {
        var r = Launcher.Run(row.Name, _cfg, SetStatus);

        if (!r.Ok)
        {
            MessageBox.Show(r.Message, "启动", MessageBoxButton.OK, MessageBoxImage.Warning);
            SetStatus($"{row.Name} 启动失败");
            return;
        }

        SetStatus(r.GoogleInjected
            ? $"已启动 {row.Name}（谷歌登录凭据已注入）"
            : $"已启动 {row.Name}（未配置谷歌登录凭据）");

        Task.Delay(1200).ContinueWith(_ => Dispatcher.Invoke(RefreshList));
    }

    void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel is null) return;

        var dataDir = Paths.DataDir(sel.Name).TrimEnd('\\');
        var killed = ProcessQuery.KillChromeByDataDir(dataDir);

        if (File.Exists(Paths.NodeProxy))
            Py.Run(Paths.NodeProxy, "stop", "--workdir", Paths.InstanceDir(sel.Name));
        try { ProxyRelay.StopFor(Store.LoadProfile(sel.Name).proxy ?? ""); }
        catch { }

        SetStatus($"已停止 {sel.Name}（结束 {killed} 个进程）");
        RefreshList();
    }

    // ---------------------------------------------------------------- 菜单

    string? NeedSelection()
    {
        var sel = Selected;
        if (sel is null)
            MessageBox.Show("先在列表里选中一个实例。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        return sel?.Name;
    }

    void MenuMoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    void MenuMoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

    void MenuResetOrder_Click(object sender, RoutedEventArgs e)
    {
        _sortCol = "";
        foreach (var c in Grid.Columns) c.SortDirection = null;
        var r = MessageBox.Show("恢复成按名称字母序？（自定义顺序会被清空）", "恢复默认顺序",
                                MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        Store.SaveOrder(_cfg, Array.Empty<string>());
        RefreshList();
        SetStatus("已恢复默认顺序");
    }

    // ---------------------------------------------------------------- 重刷快捷方式图标

    void MenuRefreshIcons_Click(object sender, RoutedEventArgs e)
    {
        var dirs = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        };
        var wshType = Type.GetTypeFromProgID("WScript.Shell");
        if (wshType is null) return;
        dynamic wsh = Activator.CreateInstance(wshType)!;

        int fixedCount = 0, noIcon = 0;
        var details = new System.Text.StringBuilder();
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var lnk in Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories))
            {
                try
                {
                    dynamic sc = wsh.CreateShortcut(lnk);
                    string args = sc.Arguments ?? "";
                    var m = System.Text.RegularExpressions.Regex.Match(
                        args, @"--launch\s+""([^""]+)""");
                    if (!m.Success) continue;
                    var name = m.Groups[1].Value;
                    var p = Store.LoadProfile(name);
                    var ico = Paths.IconPath(p.icon ?? "");
                    if (ico.Length == 0) { noIcon++; continue; }

                    sc.IconLocation = ico + ",0";
                    sc.Save();
                    // 顺带修 AUMID（WScript.Shell 保存会清掉）
                    Shortcut.SetLnkAumid(lnk, WindowAumid.IdFor(name));
                    fixedCount++;
                    details.AppendLine($"  {Path.GetFileName(lnk)} → {name} → {p.icon}");
                }
                catch { }
            }
        }

        SetStatus($"已重刷 {fixedCount} 个快捷方式图标");
        MessageBox.Show(
            $"已按实例配置重刷快捷方式图标。\n\n" +
            $"已设置图标: {fixedCount} 个\n" +
            $"未配置图标（保持默认）: {noIcon} 个\n\n" +
            (details.Length > 0 ? details.ToString() : "") +
            "\n如果任务栏还显示旧图标，重启一下资源管理器：" +
            "\n  Stop-Process -Name explorer -Force",
            "重刷完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------------------------------------------------------------- 出口地区比对开关

    void MenuRegionCheck_Click(object sender, RoutedEventArgs e)
    {
        _cfg.regionCheck = MenuRegionCheck.IsChecked;
        Store.SaveConfig(_cfg);
        SetStatus(_cfg.regionCheck ? "已开启出口地区比对" : "已关闭出口地区比对");
    }

    void MenuRegionBlock_Click(object sender, RoutedEventArgs e)
    {
        _cfg.regionCheckBlock = MenuRegionBlock.IsChecked;
        Store.SaveConfig(_cfg);
        SetStatus(_cfg.regionCheckBlock
            ? "地区不符将拦截启动" : "地区不符只警告，不拦截");
    }

    // ---------------------------------------------------------------- 健康评分

    void MenuHealthScore_Click(object sender, RoutedEventArgs e)
    {
        var r = HealthScore.Evaluate(_cfg);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"内核: {r.KernelNote}");
        sb.AppendLine($"实例平均: {r.Average:F0} 分（{r.Items.Count} 个实例）");
        sb.AppendLine();
        foreach (var it in r.Items.OrderBy(x => x.Score))
            sb.AppendLine($"{it.Score,3}  {it.Name}  {it.Summary}");
        MessageBox.Show(sb.ToString(), "实例健康评分",
                        MessageBoxButton.OK,
                        r.Average >= 85 ? MessageBoxImage.Information
                                        : MessageBoxImage.Warning);
        SetStatus($"健康评分：平均 {r.Average:F0} 分");
    }

    // ---------------------------------------------------------------- 内核补丁自检

    void MenuKernelCheck_Click(object sender, RoutedEventArgs e)
    {
        var r = KernelSelfCheck.Check(_cfg.chromeExe);
        if (r.Ok)
        {
            MessageBox.Show($"✓ {r.Note}\n\n{r.DllPath}", "内核补丁自检",
                            MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show($"✗ {r.Note}\n\n" +
                            string.Join("\n", r.Issues) +
                            $"\n\n{r.DllPath}\nSHA-256: {r.Sha256}\n{r.PatchCheckNote}",
                            "内核补丁自检", MessageBoxButton.OK,
                            MessageBoxImage.Warning);
        }
        SetStatus(r.Note);
    }

    // ---------------------------------------------------------------- 出口预检开关

    void MenuProxyPrecheck_Click(object sender, RoutedEventArgs e)
    {
        _cfg.proxyPrecheck = MenuProxyPrecheck.IsChecked;
        Store.SaveConfig(_cfg);
        SetStatus(_cfg.proxyPrecheck
            ? "已开启启动前出口 IP 预检"
            : "已关闭出口 IP 预检（代理挂了不再拦截）");
    }

    // ---------------------------------------------------------------- 智能默认浏览器

    void MenuSmartDefault_Click(object sender, RoutedEventArgs e)
    {
        SmartDefault.Enabled = MenuSmartDefault.IsChecked;
        if (SmartDefault.Enabled)
        {
            var inst = SmartDefault.ApplyNow();
            SetStatus("智能默认浏览器已开启" +
                      (inst.Length > 0 ? $"：外部链接落到 → {inst}" : "：等待第一次记录"));
        }
        else
        {
            SetStatus("智能默认浏览器已关闭（外部链接仍可路由，但不再自动记录实例）");
        }
    }

    void MenuSmartDefaultStatus_Click(object sender, RoutedEventArgs e)
    {
        var inst = SmartDefault.ApplyNow();
        var state = SmartDefault.Enabled ? "开启" : "关闭";
        var target = inst.Length > 0 ? inst : "（还没有记录，将回退到第一个实例）";
        var msg = "智能默认浏览器：" + state + "\n\n" +
                  "当前点外部链接会落到：\n  " + target + "\n\n" +
                  "规则：\n" +
                  "1. 前台就是浏览器 → 用它；\n" +
                  "2. 前台不是浏览器（微信/QQ/邮件里点链接）→ 用最后用过的实例；\n" +
                  "3. 都没有 → 配置的默认实例 → 第一个实例。\n\n" +
                  "目标实例已在运行时，链接会转发过去在原窗口开新标签，不会新开窗口。\n\n" +
                  "实现上不修改任何共享配置，每次启动都带明确的 profile 路径。\n\n" +
                  "—— 当前决策 ——\n" + SmartDefault.Diagnose();
        MessageBox.Show(msg, "智能默认浏览器",
                        MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------------------------------------------------------------- 指纹冲突诊断 (调用 FingerprintDiagnostic)

    void MenuConsistency_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel is null) return;
        var p = Store.LoadProfile(sel.Name);

        string BuildReportText(Profile prof, out FingerprintDiagnostic.DiagnosticReport d)
        {
            d = FingerprintDiagnostic.Diagnose(prof);
            var sb = new StringBuilder();
            sb.AppendLine($"实例：{sel.Name}  |  平台：{prof.platform}  |  Seed：{prof.seed}");
            sb.AppendLine($"风险评分：{d.RiskScore} / 100  |  判定：{(d.Passed ? "✓ 通过" : "⚠ 存在冲突")}");
            sb.AppendLine("--------------------------------------------------");
            foreach (var it in d.Items)
            {
                var icon = it.Level == "error" ? "✗ [高危]" : it.Level == "warning" ? "⚠ [警告]" : "✓ [正常]";
                sb.AppendLine($"{icon} {it.Title}");
                sb.AppendLine($"   说明：{it.Detail}");
                if (!string.IsNullOrEmpty(it.Suggestion))
                    sb.AppendLine($"   建议：{it.Suggestion}");
                sb.AppendLine();
            }
            sb.AppendLine($"CDP 端口：{Fingerprint.CdpPortFor(sel.Name, prof)}  |  国内直连分流：{(prof.cnBypass && !prof.killSwitch ? "开启" : "关闭(全代理)")}");
            return sb.ToString();
        }

        var reportText = BuildReportText(p, out var diag);
        TxtHealthReport.Text = reportText;

        var win = new Window
        {
            Title = $"指纹冲突诊断 · {sel.Name} (风险分 {diag.RiskScore})",
            Width = 740,
            Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"]
        };
        win.SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(win);
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = diag.Passed ? $"✓ 指纹冲突诊断通过 (风险分 {diag.RiskScore})" : $"⚠ 检测到指纹冲突 (风险分 {diag.RiskScore})",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        };
        System.Windows.Controls.Grid.SetRow(title, 0);
        root.Children.Add(title);

        var tb = new TextBox
        {
            Text = reportText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei"),
            FontSize = 12,
            Padding = new Thickness(10),
            Background = (Brush)Application.Current.Resources["B_Card"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"]
        };
        System.Windows.Controls.Grid.SetRow(tb, 1);
        root.Children.Add(tb);

        var btnBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        if (diag.RiskScore > 0)
        {
            var autoFixBtn = new Button
            {
                Content = "一键修复冲突",
                Style = (Style)Application.Current.Resources["BtnSubtle"],
                MinWidth = 110,
                Margin = new Thickness(0, 0, 10, 0)
            };
            autoFixBtn.Click += async (_, _) =>
            {
                autoFixBtn.IsEnabled = false;
                Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
                try
                {
                    ProxyPrecheck.Result? livePre = null;
                    if (!string.IsNullOrWhiteSpace(p.node) || !string.IsNullOrWhiteSpace(p.proxy))
                    {
                        SetStatus($"正在探测 {sel.Name} 节点真实出口 IP …");
                        livePre = await Task.Run(() => ProxyPrecheck.ProbeProfileExit(sel.Name, p));
                        if (!livePre.Ok)
                        {
                            MessageBox.Show($"探测真实出口 IP 失败，仅执行基础指纹修复：\n\n{livePre.Error}",
                                            "真实出口探测提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                    var fixes = FingerprintDiagnostic.AutoFix(p, livePre);
                    if (fixes.Count == 0)
                    {
                        MessageBox.Show("未检出需要自动修复的项（或当前节点未能测通真实出口 IP）。", "指纹冲突诊断");
                        return;
                    }
                    Store.SaveProfile(sel.Name, p);
                    ProxyPrecheck.SyncExitVerdict(sel.Name, p);
                    RefreshList();
                    UpdateInspector();
                    var nextText = BuildReportText(p, out var nextDiag);
                    tb.Text = "✓ 已执行自动修复：\n• " + string.Join("\n• ", fixes) + "\n\n" + nextText;
                    TxtHealthReport.Text = nextText;
                    title.Text = nextDiag.Passed ? $"✓ 指纹冲突诊断通过 (风险分 {nextDiag.RiskScore})" : $"⚠ 仍有待处理项 (风险分 {nextDiag.RiskScore})";
                    win.Title = $"指纹冲突诊断 · {sel.Name} (风险分 {nextDiag.RiskScore})";
                    SetStatus($"已按真实出口 IP 修复 {sel.Name} 的 {fixes.Count} 项冲突");
                }
                finally
                {
                    Mouse.OverrideCursor = null;
                    autoFixBtn.IsEnabled = true;
                }
            };
            btnBar.Children.Add(autoFixBtn);
        }

        var close = new Button
        {
            Content = "确定",
            Style = (Style)Application.Current.Resources["BtnPrimary"],
            MinWidth = 90,
            IsCancel = true
        };
        close.Click += (_, _) => win.Close();
        btnBar.Children.Add(close);
        System.Windows.Controls.Grid.SetRow(btnBar, 2);
        root.Children.Add(btnBar);

        win.Content = root;
        win.ShowDialog();
        RefreshList();
        if (ViewAccounts.Visibility == Visibility.Visible) RefreshAccountsGrid();
    }

    // ---------------------------------------------------------------- 任务栏显示

    const string TaskbarAdvKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

    static int ReadGlomLevel()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(TaskbarAdvKey);
            var v = k?.GetValue("TaskbarGlomLevel");
            return v is int i ? i : 0;
        }
        catch { return 0; }
    }

    static bool WriteGlomLevel(int level)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(TaskbarAdvKey, writable: true);
            if (k is null) return false;
            k.SetValue("TaskbarGlomLevel", level, Microsoft.Win32.RegistryValueKind.DWord);
            return true;
        }
        catch { return false; }
    }

    void MenuTaskbar_Click(object sender, RoutedEventArgs e)
    {
        var cur = ReadGlomLevel();
        var curText = cur switch
        {
            0 => "始终合并（默认，所有浏览器窗口挤成一个按钮）",
            1 => "任务栏满了才合并",
            2 => "从不合并（每个窗口单独一个按钮）",
            _ => $"未知（{cur}）"
        };

        var ans = MessageBox.Show(
            "Chromium 的所有实例共用同一个 AppUserModelID，\n" +
            "Windows 默认会把它们合并成一个任务栏按钮。\n\n" +
            $"当前设置：{curText}\n\n" +
            "改成「从不合并」后，每个浏览器窗口都会有自己的按钮，\n" +
            "点哪个就切到哪个，不会串。\n\n" +
            "注意：这是 Windows 全局设置，会影响所有程序的任务栏。\n\n" +
            "要改成「从不合并」吗？",
            "任务栏显示方式", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        if (ans == MessageBoxResult.Cancel) return;
        var target = ans == MessageBoxResult.Yes ? 2 : 0;

        if (!WriteGlomLevel(target))
        {
            MessageBox.Show("写注册表失败，可能没有权限。", "任务栏显示方式",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetStatus(target == 2 ? "任务栏已改为每窗口单独显示" : "任务栏已恢复合并显示");

        var r = MessageBox.Show(
            "设置已保存，需要重启资源管理器才生效。\n\n" +
            "现在重启吗？（会关掉所有资源管理器窗口，浏览器不受影响）",
            "重启资源管理器", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (r == MessageBoxResult.Yes)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("explorer"))
                    p.Kill();
            }
            catch { }
            Task.Delay(1500).ContinueWith(_ =>
            {
                try { Process.Start("explorer.exe"); } catch { }
            });
            SetStatus("资源管理器已重启");
        }
    }

    // ---------------------------------------------------------------- 快捷方式

    void MenuShortcut_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel is null) return;

        if (!File.Exists(_cfg.chromeExe))
        {
            MessageBox.Show($"找不到 chrome.exe：\n{_cfg.chromeExe}", "创建快捷方式",
                            MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // 快捷方式指向 KZManager.exe --launch，而不是直接调 chrome.exe。
        // 这样点它和管理器里点「启动」走的是同一套流程：
        // 解析节点 → 写 WebRTC pref → 起节点代理 → 注入谷歌凭据 → 启动。
        var managerExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(managerExe) || !File.Exists(managerExe))
        {
            MessageBox.Show("拿不到管理器自身路径，无法创建快捷方式。", "创建快捷方式",
                            MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var choice = MessageBox.Show(
            $"给「{sel.Name}」创建快捷方式。\n\n" +
            "是 = 放桌面（之后可以右键固定到任务栏）\n" +
            "否 = 放开始菜单\n" +
            "取消 = 不创建",
            "创建快捷方式", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return;

        var dir = choice == MessageBoxResult.Yes ? Shortcut.DesktopDir : Shortcut.StartMenuDir;
        var lnk = Path.Combine(dir, sel.Name + ".lnk");

        var iconPath = Paths.IconPath(Store.LoadProfile(sel.Name).icon ?? "");
        var ok = Shortcut.Create(lnk, managerExe, Launcher.ShortcutArgs(sel.Name),
                                 Path.GetDirectoryName(managerExe) ?? "",
                                 $"{sel.Name} - KZ 多开实例", out var err, iconPath);
        if (!ok)
        {
            MessageBox.Show($"创建失败：\n{err}", "创建快捷方式",
                            MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        SetStatus($"已创建快捷方式: {lnk}");
        MessageBox.Show(
            $"已创建：\n{lnk}\n\n" +
            $"目标：{managerExe}\n" +
            $"参数：{Launcher.ShortcutArgs(sel.Name)}\n\n" +
            "点它会走和管理器「启动」完全一样的流程：\n" +
            "  解析节点 → 写 WebRTC pref → 起节点代理 → 注入谷歌凭据 → 启动\n\n" +
            "【固定到任务栏】\n" +
            "把桌面这个快捷方式直接【拖到任务栏】上。\n" +
            "不要用「右键运行中的浏览器窗口 → 固定到任务栏」——\n" +
            "Windows 那样只会记住 chrome.exe 路径，所有参数都会丢，\n" +
            "点开就是一个没有指纹的空白 profile。",
            "创建完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------------------------------------------------------------- 删除

    static long DirSize(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try { total += f.Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    /// <summary>删目录，先清只读属性（浏览器数据里有一堆）。</summary>
    static bool DeleteDir(string path)
    {
        if (!Directory.Exists(path)) return true;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
        }
        catch { }
        try { Directory.Delete(path, true); return !Directory.Exists(path); }
        catch { return false; }
    }

    sealed class SnapshotMeta
    {
        public string name { get; set; } = "";
        public string source { get; set; } = "";
    }

    void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected;
        if (sel is null) return;
        var name = sel.Name;

        // ---- 统计会删掉什么 ----
        var info = new DeleteDialog.Info
        {
            Name = name,
            IsMaster = sel.IsMaster,
            Running = sel.Running,
            InstanceBytes = DirSize(Paths.InstanceDir(name))
        };

        if (Directory.Exists(Paths.BackupDir))
        {
            foreach (var batch in Directory.GetDirectories(Paths.BackupDir))
            {
                var d = Path.Combine(batch, name);
                if (Directory.Exists(d)) { info.BackupCount++; info.BackupBytes += DirSize(d); }
            }
        }

        var snapDirs = new List<string>();
        if (Directory.Exists(Paths.SnapDir))
        {
            foreach (var snap in Directory.GetDirectories(Paths.SnapDir))
            {
                var meta = Json.Read<SnapshotMeta>(Path.Combine(snap, "meta.json"));
                if (meta is not null && string.Equals(meta.source, name, StringComparison.OrdinalIgnoreCase))
                {
                    info.SnapshotCount++;
                    info.SnapshotBytes += DirSize(snap);
                    snapDirs.Add(snap);
                }
            }
        }

        // ---- 确认 ----
        var opt = DeleteDialog.Ask(this, info);
        if (opt is null || !opt.Confirmed) return;

        SetStatus($"正在删除 {name} …");
        Mouse.OverrideCursor = Cursors.Wait;
        var errors = new List<string>();
        try
        {
            // 1. 结束进程
            var killed = ProcessQuery.KillChromeByDataDir(Paths.DataDir(name).TrimEnd('\\'));
            if (File.Exists(Paths.NodeProxy))
                Py.Run(Paths.NodeProxy, "stop", "--workdir", Paths.InstanceDir(name));
            try { ProxyRelay.StopFor(Store.LoadProfile(name).proxy ?? ""); }
            catch { }
            if (killed > 0) SetStatus($"已结束 {killed} 个进程，正在删除文件 …");

            // 2. 实例目录
            if (!DeleteDir(Paths.InstanceDir(name)))
                errors.Add($"实例目录删除失败: {Paths.InstanceDir(name)}");

            // 3. 从 manager.json 的顺序里摘掉
            _cfg.order = _cfg.order.Where(x => !string.Equals(x, name, StringComparison.OrdinalIgnoreCase)).ToList();
            Store.SaveConfig(_cfg);

            // 4. 备份
            if (opt.DeleteBackups && Directory.Exists(Paths.BackupDir))
            {
                foreach (var batch in Directory.GetDirectories(Paths.BackupDir))
                {
                    var d = Path.Combine(batch, name);
                    if (Directory.Exists(d) && !DeleteDir(d))
                        errors.Add($"备份删除失败: {d}");
                    // 批次目录空了就一起删
                    try
                    {
                        if (Directory.Exists(batch) &&
                            !Directory.EnumerateFileSystemEntries(batch).Any())
                            Directory.Delete(batch);
                    }
                    catch { }
                }
            }

            // 5. 快照
            if (opt.DeleteSnapshots)
            {
                foreach (var snap in snapDirs)
                    if (!DeleteDir(snap))
                        errors.Add($"快照删除失败: {snap}");
            }
        }
        finally { Mouse.OverrideCursor = null; }

        RefreshList();

        if (errors.Count == 0)
        {
            SetStatus($"已彻底删除 {name}，释放 {DeleteDialog.Human(info.TotalBytes)}");
            MessageBox.Show(
                $"已彻底删除「{name}」。\n\n" +
                $"释放空间：{DeleteDialog.Human(info.TotalBytes)}\n" +
                $"已清理：实例目录" +
                (opt.DeleteBackups && info.BackupCount > 0 ? $"、备份 {info.BackupCount} 份" : "") +
                (opt.DeleteSnapshots && info.SnapshotCount > 0 ? $"、快照 {info.SnapshotCount} 个" : ""),
                "删除完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            SetStatus("删除完成，但有残留");
            MessageBox.Show("删除完成，但以下内容没能删掉（可能被占用）：\n\n" + string.Join("\n", errors),
                "部分失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void MenuOpenDir_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        Process.Start(new ProcessStartInfo("explorer.exe", Paths.InstanceDir(n)) { UseShellExecute = true });
    }

    void MenuSelfTest_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        if (!File.Exists(Paths.SelfTestHtml))
        {
            MessageBox.Show($"找不到自检页：\n{Paths.SelfTestHtml}", "指纹自检",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var p = Store.LoadProfile(n);
        var url = Fingerprint.SelfTestUrl(n, p);
        var args = Fingerprint.BuildArgs(n, p, _cfg.chromeExe) + $" \"{url}\"";
        try
        {
            var stPsi = new ProcessStartInfo(_cfg.chromeExe, args)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_cfg.chromeExe) ?? ""
            };
            GoogleOAuth.ApplyTo(stPsi);
            Process.Start(stPsi);
            SetStatus($"已打开指纹自检：{n}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开失败：{ex.Message}", "指纹自检",
                            MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void MenuHealth_Click(object sender, RoutedEventArgs e)
    {
        var nodes = Store.LoadNodes();
        var nodeByLink = new Dictionary<string, string>();
        foreach (var n in nodes)
            if (!string.IsNullOrEmpty(n.link)) nodeByLink[n.link] = n.label;

        var sb = new StringBuilder();
        int ok = 0, bad = 0;
        var all = Store.ListInstances();
        var seedMap = new Dictionary<string, List<string>>();

        foreach (var name in all)
        {
            var p = Store.LoadProfile(name);
            if (!string.IsNullOrEmpty(p.seed))
            {
                if (!seedMap.TryGetValue(p.seed, out var l)) seedMap[p.seed] = l = new();
                l.Add(name);
            }
        }

        foreach (var name in all)
        {
            var p = Store.LoadProfile(name);
            var issues = new List<string>();
            var notes = new List<string>();

            if (string.IsNullOrEmpty(p.seed)) issues.Add("没有 seed（指纹不会生效）");
            else if (!p.seed.All(char.IsDigit)) issues.Add($"seed 不是数字：{p.seed}");
            else
            {
                notes.Add($"seed {p.seed} / {p.platform} / {p.timezone}");
                if (seedMap.TryGetValue(p.seed, out var dup) && dup.Count > 1)
                    issues.Add($"seed 与 {string.Join(", ", dup.Where(x => x != name))} 重复");
            }

            if (!string.IsNullOrEmpty(p.node) && !p.node.Contains("://"))
                issues.Add("节点存的是名字，启动时会自动解析（若库里没有会失败）");

            var dd = Paths.DataDir(name);
            if (!Directory.Exists(dd)) issues.Add("数据目录不存在（首次启动会自动创建）");
            else
            {
                try
                {
                    var mb = new DirectoryInfo(dd).EnumerateFiles("*", SearchOption.AllDirectories)
                                                  .Sum(f => f.Length) / 1024 / 1024;
                    notes.Add($"数据 {mb} MB");
                }
                catch { }
            }

            if (issues.Count > 0) { bad++; sb.AppendLine($"[{name}]  有问题"); foreach (var i in issues) sb.AppendLine("    ! " + i); }
            else { ok++; sb.AppendLine($"[{name}]  正常"); }
            foreach (var nt in notes) sb.AppendLine("    - " + nt);
            sb.AppendLine();
        }

        sb.Insert(0, $"正常 {ok} / 有问题 {bad} / 共 {all.Count}\n\n");
        sb.AppendLine($"全局：谷歌登录  {GoogleOAuth.Describe()}");
        if (!File.Exists(_cfg.chromeExe)) sb.AppendLine($"全局：找不到 chrome.exe -> {_cfg.chromeExe}");
        else sb.AppendLine($"全局：chrome.exe 正常（{new FileInfo(_cfg.chromeExe).Length / 1024 / 1024} MB）");

        MessageBox.Show(sb.ToString(), "健康巡检");
        SetStatus($"健康巡检：正常 {ok} / 有问题 {bad}");
    }

    void MenuBackupOne_Click(object sender, RoutedEventArgs e)
        => BackupDialog.Show(this, false, Selected?.Name ?? "");

    void MenuRestoreOne_Click(object sender, RoutedEventArgs e)
        => BackupDialog.Show(this, true, Selected?.Name ?? "");

    void MenuBackup_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var op = InputDialog.Ask(this, "备份",
            "输入操作：\n  s  备份当前实例\n  v  校验书签数量\n  l  列出全部备份\n  p  清理旧备份",
            "v");
        if (string.IsNullOrWhiteSpace(op)) return;
        op = op.Trim().ToLowerInvariant();

        (int code, string so, string se) r = op switch
        {
            "s" => Py.Run(Paths.BackupPy, "save", "--from", n, "--tag", "manual"),
            "l" => Py.Run(Paths.BackupPy, "list"),
            "p" => Py.Run(Paths.BackupPy, "prune", "--keep", "20"),
            _ => Py.Run(Paths.BackupPy, "verify", "--instance", n)
        };
        MessageBox.Show((r.so + r.se).Trim(), "备份");
        SetStatus(op == "s" ? $"已备份 {n}" : "备份操作完成");
    }

    void MenuSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var snap = InputDialog.Ask(this, "创建快照", "快照名称", DateTime.Now.ToString("MMdd-HHmm"));
        if (string.IsNullOrWhiteSpace(snap)) return;
        snap = snap.Trim();
        var vSnapErr = PathGuard.ValidateName(snap);
        if (vSnapErr is not null)
        {
            MessageBox.Show("快照名称无效：" + vSnapErr, "创建快照", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetStatus($"正在创建快照 {snap} …");
        var (c, so, se) = Py.Run(Paths.SnapshotPy, "create", "--from", n, "--name", snap.Trim(), "--force");
        MessageBox.Show((so + se).Trim(), c == 0 ? "快照已创建" : "快照失败");
        SetStatus(c == 0 ? $"快照已创建：{snap}" : "快照失败");
    }

    void MenuRestore_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var (c0, list, _) = Py.Run(Paths.SnapshotPy, "list");
        if (c0 != 0) { MessageBox.Show(list, "快照列表"); return; }
        var snap = InputDialog.Ask(this, "从快照还原",
            $"把快照还原到「{n}」（会先自动备份当前状态）\n\n{list}", "");
        if (string.IsNullOrWhiteSpace(snap)) return;
        snap = snap.Trim();
        var vRestErr = PathGuard.ValidateName(snap);
        if (vRestErr is not null)
        {
            MessageBox.Show("快照名称无效：" + vRestErr, "从快照还原", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetStatus($"正在还原快照 {snap} …");
        var (c, so, se) = Py.Run(Paths.SnapshotPy, "restore",
                                 "--name", snap.Trim(), "--to", n, "--new-seed");
        MessageBox.Show((so + se).Trim(), c == 0 ? "已还原" : "还原失败");
        RefreshList();
    }

    void MenuSync_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var src = InputDialog.Ask(this, "同步数据",
            $"把哪个实例的数据同步到「{n}」？\n（书签 / 历史 / 密码 / 扩展）", "");
        if (string.IsNullOrWhiteSpace(src)) return;
        src = src.Trim();
        var vSyncErr = PathGuard.ValidateName(src);
        if (vSyncErr is not null)
        {
            MessageBox.Show("源实例名称无效：" + vSyncErr, "同步数据", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!Store.ListInstances().Contains(src))
        {
            MessageBox.Show($"实例不存在：{src}", "同步", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SetStatus("同步前自动备份 …");
        Py.Run(Paths.BackupPy, "save", "--from", n, "--tag", "auto");
        SetStatus($"正在同步 {src} → {n} …");
        var (c, so, se) = Py.Run(Paths.SyncPy, "--from", src, "--to", n, "--what", "all");
        MessageBox.Show((so + se).Trim(), c == 0 ? "同步完成" : "同步失败");
        RefreshList();
    }

    void MenuNodes_Click(object sender, RoutedEventArgs e)
    {
        var (c, so, se) = Py.Run(Paths.NodeProxy, "nodes", "--action", "list");
        var body = (so + se).Trim();
        if (body.Length == 0) body = "节点库是空的。";

        var r = MessageBox.Show(
            body + "\n\n要不要拉取订阅入库？（是 = 输入订阅链接）",
            "节点库", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        var url = InputDialog.Ask(this, "订阅链接", "粘贴订阅地址（http/https）", "");
        if (string.IsNullOrWhiteSpace(url)) return;
        SetStatus("正在拉取订阅 …");
        var (c2, so2, se2) = Py.Run(Paths.NodeProxy, "nodes", "--action", "import", "--url", url.Trim());
        MessageBox.Show((so2 + se2).Trim(), c2 == 0 ? "订阅" : "订阅失败");
        RefreshList();
    }

    // =========================================================================
    // 现代商业级多开控制台导航与新功能事件处理
    // =========================================================================

    void SetActiveNav(Button activeBtn, Grid activeView)
    {
        var navStyle = (Style)FindResource("NavBtn");
        NavProfiles.Style = navStyle;
        NavAccounts.Style = navStyle;
        NavProxies.Style = navStyle;
        NavSync.Style = navStyle;
        NavHealth.Style = navStyle;
        NavExtensions.Style = navStyle;
        NavAutomation.Style = navStyle;
        NavSettings.Style = navStyle;
        activeBtn.Style = (Style)FindResource("NavBtnActive");

        ViewProfiles.Visibility = Visibility.Collapsed;
        ViewAccounts.Visibility = Visibility.Collapsed;
        ViewProxies.Visibility = Visibility.Collapsed;
        ViewSync.Visibility = Visibility.Collapsed;
        ViewHealth.Visibility = Visibility.Collapsed;
        ViewExtensions.Visibility = Visibility.Collapsed;
        ViewAutomation.Visibility = Visibility.Collapsed;
        ViewSettings.Visibility = Visibility.Collapsed;
        activeView.Visibility = Visibility.Visible;
    }

    void NavProfiles_Click(object sender, RoutedEventArgs e) => SetActiveNav(NavProfiles, ViewProfiles);

    void NavAccounts_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavAccounts, ViewAccounts);
        RefreshAccountsGrid();
    }

    void NavProxies_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavProxies, ViewProxies);
        RefreshProxyPool();
        RefreshNodeLibrary();
    }

    void NavSync_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavSync, ViewSync);
        RefreshSyncViews();
        UpdateSyncStatusPill();
    }

    void NavHealth_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavHealth, ViewHealth);
        if (_healthRows.Count == 0) RunHealthScanAll(showToast: false);
    }

    void NavExtensions_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavExtensions, ViewExtensions);
        RefreshExtensions();
    }

    void NavAutomation_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavAutomation, ViewAutomation);
        try
        {
            var tokPath = System.IO.Path.Combine(Paths.Root, "_api-token");
            if (File.Exists(tokPath)) TxtApiToken.Text = File.ReadAllText(tokPath).Trim();
            else TxtApiToken.Text = "(启动 --api 模式后自动生成)";
        }
        catch { }
        var n = Selected?.Name ?? Store.ListInstances().FirstOrDefault() ?? "默认环境";
        var cPort = Fingerprint.CdpPortFor(n, Store.LoadProfile(n));
        TxtSnippet.Text = FrameworkConnector.GetConnectionInfo(n, cPort).PlaywrightPython;
    }

    void NavSettings_Click(object sender, RoutedEventArgs e)
    {
        SetActiveNav(NavSettings, ViewSettings);
        LoadSettingsView();
    }

    // ---- KPI 卡片点击 ----
    void KpiKernel_Click(object sender, MouseButtonEventArgs e) => MenuKernelCheck_Click(this, new RoutedEventArgs());

    void KpiRisk_Click(object sender, MouseButtonEventArgs e)
    {
        SetActiveNav(NavHealth, ViewHealth);
        RunHealthScanAll(showToast: true);
    }

    // ---- 行内快捷操作 ----
    InstanceRow? SelectRowByTag(object sender)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string name) return null;
        var row = _rows.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (row is not null) Grid.SelectedItem = row;
        return row;
    }

    void RowStart_Click(object sender, RoutedEventArgs e)
    {
        if (SelectRowByTag(sender) is { Running: false } row)
            StartInstance(row);
    }

    void RowStop_Click(object sender, RoutedEventArgs e)
    {
        if (SelectRowByTag(sender) is { Running: true })
            BtnStop_Click(this, new RoutedEventArgs());
    }

    void RowEdit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectRowByTag(sender) is not null)
            BtnEdit_Click(this, new RoutedEventArgs());
    }

    void RowMore_Click(object sender, RoutedEventArgs e)
    {
        if (SelectRowByTag(sender) is null) return;
        if (sender is Button btn)
        {
            ProfileActionMenu.PlacementTarget = btn;
            ProfileActionMenu.IsOpen = true;
        }
    }

    // ---- 右侧实时详情抽屉 ----
    void BtnToggleInspector_Click(object sender, RoutedEventArgs e)
    {
        _inspectorOpen = !_inspectorOpen;
        InspectorCol.Width = _inspectorOpen ? new GridLength(304) : new GridLength(0);
        InspectorPanel.Visibility = _inspectorOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateInspector()
    {
        var sel = Selected;
        if (sel is null)
        {
            InspectorEmpty.Visibility = Visibility.Visible;
            InspectorContent.Visibility = Visibility.Collapsed;
            _inspTotpSecret = "";
            return;
        }

        InspectorEmpty.Visibility = Visibility.Collapsed;
        InspectorContent.Visibility = Visibility.Visible;

        var p = Store.LoadProfile(sel.Name);
        var diag = FingerprintDiagnostic.Diagnose(p);

        InspName.Text = sel.Name;
        InspPlatform.Text = sel.OsShort;
        InspSeed.Text = $"Seed: {(string.IsNullOrWhiteSpace(p.seed) ? "未设置" : p.seed)}";
        InspCdp.Text = $"CDP: {Fingerprint.CdpPortFor(sel.Name, p)}";

        if (diag.RiskScore == 0)
        {
            InspRiskTitle.Text = "指纹逻辑相容";
            InspRiskSub.Text = "风险分 0 / 100 · 未检出冲突";
            InspRiskCard.BorderBrush = (Brush)Application.Current.Resources["B_Green"];
        }
        else if (diag.RiskScore < 25)
        {
            InspRiskTitle.Text = "存在轻微提示";
            InspRiskSub.Text = $"风险分 {diag.RiskScore} / 100 · 建议查看";
            InspRiskCard.BorderBrush = (Brush)Application.Current.Resources["B_Amber"];
        }
        else
        {
            InspRiskTitle.Text = "检测到高危指纹冲突";
            InspRiskSub.Text = $"风险分 {diag.RiskScore} / 100 · 建议立即修复";
            InspRiskCard.BorderBrush = (Brush)Application.Current.Resources["B_Red"];
        }

        // 实时 2FA 预览（优先展示该环境首个带 TOTP 密钥的账号）
        var totpAcc = p.accounts?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.TwoFactorSecret));
        if (totpAcc is not null)
        {
            _inspTotpSecret = totpAcc.TwoFactorSecret;
            InspTotpLabel.Text = $"2FA · {totpAcc.Platform} ({totpAcc.Username})";
            InspTotpCard.Visibility = Visibility.Visible;
            RenderInspectorTotp();
        }
        else
        {
            _inspTotpSecret = "";
            InspTotpCard.Visibility = Visibility.Collapsed;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"平台 / 架构 : {sel.OsShort} ({(string.IsNullOrWhiteSpace(p.platform) ? "windows" : p.platform)})");
        sb.AppendLine($"处理器 / 内存: {(string.IsNullOrWhiteSpace(p.fp_cores) ? "自动" : p.fp_cores + " 核")} / {(string.IsNullOrWhiteSpace(p.fp_memory) ? "自动" : p.fp_memory + " GB")}");
        sb.AppendLine($"屏幕 / DPR  : {(string.IsNullOrWhiteSpace(p.fp_screen) ? "自动" : p.fp_screen)} ({(string.IsNullOrWhiteSpace(p.fp_dpr) ? "自动" : p.fp_dpr + "x")})");
        sb.AppendLine($"WebGL GPU   : {(string.IsNullOrWhiteSpace(p.fp_webgl) ? "自动匹配" : p.fp_webgl)}");
        sb.AppendLine($"时区 / 语言 : {(string.IsNullOrWhiteSpace(p.timezone) ? "自动" : p.timezone)} | {(string.IsNullOrWhiteSpace(p.lang) ? "自动" : p.lang)}");
        sb.AppendLine($"WebRTC 策略 : {Fingerprint.WebRtcPolicy(p)}");
        var poolLinks = string.IsNullOrWhiteSpace(p.node)
            ? new List<string>()
            : p.node.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var fixedPort = poolLinks.Count > 0 ? Launcher.NodePortFor(sel.Name) : 0;
        if (poolLinks.Count > 1)
        {
            var libMap = Store.LoadNodes().Where(x => !string.IsNullOrEmpty(x.link))
                              .ToDictionary(x => x.link, x => x.label, StringComparer.Ordinal);
            sb.AppendLine($"代理 / 出口 : 故障自动切换 ({poolLinks.Count} 节点 · 固定端口 {fixedPort})");
            foreach (var lk in poolLinks)
                sb.AppendLine($"  • {Store.NodeDisplayName(lk, libMap)}");
        }
        else if (poolLinks.Count == 1)
        {
            sb.AppendLine($"代理 / 出口 : {sel.ProxyDisplay} (固定端口 {fixedPort})");
        }
        else
        {
            sb.AppendLine($"代理 / 出口 : {sel.ProxyDisplay}");
        }
        sb.AppendLine($"断线熔断    : {(p.killSwitch ? "开启 (严禁直连)" : "关闭")} | 国内分流: {(p.cnBypass && !p.killSwitch ? "开启" : "关闭")}");
        sb.AppendLine($"鼠标手势    : {(p.mouseGestures ? "开启" : "关闭")} | 侧边栏: {(p.sidebar == "off" ? "隐藏" : "显示")}");
        sb.Append($"绑定账号/扩展: {p.accounts?.Count ?? 0} 个账号 · {p.extensionIds?.Count ?? 0} 个扩展");
        InspDetails.Text = sb.ToString();
    }

    void RenderInspectorTotp()
    {
        if (string.IsNullOrWhiteSpace(_inspTotpSecret)) return;
        var (ok, code, rem, err) = TotpHelper.Generate(_inspTotpSecret);
        if (ok)
        {
            InspTotpCode.Text = code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
            InspTotpTimer.Text = $"剩余 {rem}s 自动刷新";
        }
        else
        {
            InspTotpCode.Text = "已锁定";
            InspTotpTimer.Text = err;
        }
    }

    void TickLiveTotp()
    {
        if (ViewProfiles.Visibility == Visibility.Visible && InspTotpCard.Visibility == Visibility.Visible)
            RenderInspectorTotp();

        if (ViewAccounts.Visibility == Visibility.Visible && _accountRows.Any(x => x.HasTotp))
        {
            foreach (var r in _accountRows)
            {
                if (!r.HasTotp) continue;
                var (ok, code, rem, err) = TotpHelper.Generate(r.TwoFactorSecretRaw);
                r.TotpCode = ok ? (code.Length == 6 ? $"{code[..3]} {code[3..]}" : code) : err;
                r.TotpRemaining = ok ? $"{rem}s" : "";
            }
            GridAccounts.Items.Refresh();
        }
    }

    void BtnInspCopyTotp_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_inspTotpSecret)) return;
        var (ok, code, rem, err) = TotpHelper.Generate(_inspTotpSecret);
        if (!ok) { MessageBox.Show("无法生成 2FA 验证码：" + err, "2FA", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        Clipboard.SetText(code);
        SetStatus($"已复制 2FA 验证码：{code}（剩余 {rem}s）");
    }

    // ---- TAB 1: 全局账号与 2FA 中心 ----
    void RefreshAccountsGrid()
    {
        _accountRows.Clear();
        int totpCount = 0;
        foreach (var name in Store.ListInstancesOrdered(_cfg))
        {
            var p = Store.LoadProfile(name);
            if (p.accounts is null) continue;
            foreach (var a in p.accounts)
            {
                string codeTxt = "—", remTxt = "";
                if (!string.IsNullOrWhiteSpace(a.TwoFactorSecret))
                {
                    totpCount++;
                    var (ok, code, rem, err) = TotpHelper.Generate(a.TwoFactorSecret);
                    codeTxt = ok ? (code.Length == 6 ? $"{code[..3]} {code[3..]}" : code) : err;
                    remTxt = ok ? $"{rem}s" : "";
                }
                _accountRows.Add(new AccountOverviewRow
                {
                    InstanceName = name,
                    AccountId = a.Id,
                    Platform = a.Platform,
                    Username = a.Username,
                    PasswordMemoRaw = a.PasswordMemo,
                    TwoFactorSecretRaw = a.TwoFactorSecret,
                    TotpCode = codeTxt,
                    TotpRemaining = remTxt,
                    Status = string.IsNullOrWhiteSpace(a.Status) ? "正常" : a.Status,
                    LoginUrl = a.LoginUrl
                });
            }
        }
        NavAccountCount.Text = _accountRows.Count.ToString();
        TxtAccountsSummary.Text = $"共聚合 {_accountRows.Count} 条平台账号（其中 {totpCount} 条已绑定实时 2FA 动态验证）";
    }

    void BtnAccountsManage_Click(object sender, RoutedEventArgs e)
    {
        if (GridAccounts.SelectedItem is AccountOverviewRow row)
        {
            var match = _rows.FirstOrDefault(x => string.Equals(x.Name, row.InstanceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) Grid.SelectedItem = match;
        }
        if (Selected is null && _rows.Count > 0) Grid.SelectedIndex = 0;
        MenuAccounts2FA_Click(this, new RoutedEventArgs());
        RefreshAccountsGrid();
    }

    void BtnAccountsRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshAccountsGrid();
        SetStatus("已刷新全局账号与 2FA 列表");
    }

    void BtnAccCopyTotp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not AccountOverviewRow r) return;
        if (!r.HasTotp) { SetStatus("该账号未绑定 2FA 密钥"); return; }
        var (ok, code, rem, err) = TotpHelper.Generate(r.TwoFactorSecretRaw);
        if (!ok) { MessageBox.Show("无法生成 2FA 验证码：" + err, "2FA", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        Clipboard.SetText(code);
        SetStatus($"已复制 [{r.InstanceName}] {r.Username} 的 2FA 码：{code}（剩余 {rem}s）");
    }

    void BtnAccCopyPwd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not AccountOverviewRow r) return;
        if (string.IsNullOrEmpty(r.PasswordMemoRaw)) { SetStatus("该账号未保存密码备忘"); return; }
        var plain = SecurityVault.Decrypt(r.PasswordMemoRaw);
        if (plain.StartsWith("[")) { MessageBox.Show("保险箱未解锁，请先解锁主密码后再复制。", "本地保险箱", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        Clipboard.SetText(plain);
        SetStatus($"已复制 [{r.InstanceName}] {r.Username} 的密码到剪贴板");
    }

    // ---- TAB 2: 代理池 / 节点库子视图 ----
    void BtnSubProxyPool_Click(object sender, RoutedEventArgs e)
    {
        BtnSubProxyPool.Style = (Style)FindResource("ChipBtnActive");
        BtnSubNodeLib.Style = (Style)FindResource("ChipBtn");
        ProxyPoolCard.Visibility = Visibility.Visible;
        ProxyPoolActions.Visibility = Visibility.Visible;
        NodeLibCard.Visibility = Visibility.Collapsed;
        NodeLibActions.Visibility = Visibility.Collapsed;
        RefreshProxyPool();
    }

    void BtnSubNodeLib_Click(object sender, RoutedEventArgs e)
    {
        BtnSubProxyPool.Style = (Style)FindResource("ChipBtn");
        BtnSubNodeLib.Style = (Style)FindResource("ChipBtnActive");
        ProxyPoolCard.Visibility = Visibility.Collapsed;
        ProxyPoolActions.Visibility = Visibility.Collapsed;
        NodeLibCard.Visibility = Visibility.Visible;
        NodeLibActions.Visibility = Visibility.Visible;
        RefreshNodeLibrary();
    }

    void RefreshNodeLibrary()
    {
        GridNodes.ItemsSource = Store.LoadNodes();
    }

    async void BtnImportSub_Click(object sender, RoutedEventArgs e)
    {
        var url = InputDialog.Ask(this, "从订阅链接全量刷新",
            "粘贴订阅地址（支持 v2rayN Base64 与 Clash YAML，如 ?token=...&flag=clash；\n每次拉取成功后会全量替换节点库，不保留旧节点）：", "");
        if (string.IsNullOrWhiteSpace(url)) return;
        url = url.Trim();

        if (sender is Button btn) btn.IsEnabled = false;
        Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        SetStatus("正在拉取订阅（自动探测直连/本地代理）并全量刷新节点库 …");
        try
        {
            var (rc, so, se) = await Task.Run(() =>
                Py.Run(Paths.NodeProxy, "nodes", "--action", "import", "--url", url));
            RefreshNodeLibrary();
            RefreshList();
            if (rc == 0)
            {
                SetStatus(so.Trim());
                MessageBox.Show(so.Trim(), "订阅全量刷新成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                SetStatus("订阅拉取失败");
                MessageBox.Show($"拉取失败：\n\n{so}\n{se}", "订阅刷新", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            Mouse.OverrideCursor = null;
            if (sender is Button b2) b2.IsEnabled = true;
        }
    }

    async void BtnImportNodes_Click(object sender, RoutedEventArgs e)
    {
        var raw = InputDialog.AskMultiline(this, "批量导入代理节点或订阅链接",
            "每行一条（支持 vless:// / vmess:// / trojan:// / ss:// / hy2:// / tuic:// / anytls://，也可直接填 http(s):// 订阅链接）：");
        if (string.IsNullOrWhiteSpace(raw)) return;

        var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var subUrls = lines.Where(l => l.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                    || l.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).ToList();
        var directLinks = lines.Except(subUrls).Where(l => l.Contains("://")).ToList();

        var subMsgs = new List<string>();
        if (subUrls.Count > 0)
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            SetStatus($"正在拉取 {subUrls.Count} 个订阅链接 …");
            try
            {
                foreach (var u in subUrls)
                {
                    var (rc, so, se) = await Task.Run(() =>
                        Py.Run(Paths.NodeProxy, "nodes", "--action", "import", "--url", u));
                    subMsgs.Add(rc == 0 ? $"✓ {so.Trim()}" : $"✗ {u}: {(so + se).Trim()}");
                }
            }
            finally { Mouse.OverrideCursor = null; }
        }

        int added = 0, dup = 0;
        var existing = Store.LoadNodes();
        if (directLinks.Count > 0)
        {
            var byLink = existing.Where(x => !string.IsNullOrEmpty(x.link))
                                 .ToDictionary(x => x.link, StringComparer.Ordinal);
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            foreach (var link in directLinks)
            {
                var scheme = link[..link.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant();
                var name = Store.ExtractNodeName(link);
                var label = Store.BuildNodeLabel(link, name);
                if (byLink.TryGetValue(link, out var ex))
                {
                    if (string.IsNullOrWhiteSpace(ex.name) && !string.IsNullOrEmpty(name))
                    {
                        ex.name = name;
                        ex.label = label;
                    }
                    dup++;
                    continue;
                }
                var entry = new NodeEntry
                {
                    name = name,
                    label = label,
                    link = link,
                    type = scheme,
                    source = "manual",
                    added = now
                };
                existing.Add(entry);
                byLink[link] = entry;
                added++;
            }
            Store.SaveNodes(existing);
        }

        RefreshNodeLibrary();
        RefreshList();
        var total = Store.LoadNodes().Count;
        var summary = (subMsgs.Count > 0 ? string.Join("\n", subMsgs) + "\n\n" : "")
                    + (directLinks.Count > 0 ? $"直链新增：{added} 个，跳过/补全：{dup} 个\n" : "")
                    + $"当前节点库总数：{total} 个";
        SetStatus($"节点导入完成 · 库内共 {total} 个节点");
        MessageBox.Show(summary, "节点库");
    }

    static string FormatNodeDisplayWithSpeed(NodeEntry n)
        => n.delayMs > 0
            ? $"[{n.delayMs} ms] {n.label}"
            : (!string.IsNullOrEmpty(n.status) ? $"[{n.status}] {n.label}" : n.label);

    async void BtnSpeedtestNodes_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.IsEnabled = false;
        Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        SetStatus("正在并发测速全部节点（延迟低且可用的会自动排到最前面）…");
        try
        {
            var (rc, so, se) = await Task.Run(() => Py.Run(Paths.NodeProxy, "nodes", "--action", "speedtest"));
            RefreshNodeLibrary();
            RefreshList();
            var msg = (so + "\n" + se).Trim();
            SetStatus(rc == 0 ? so.Trim() : "节点测速出错");
            MessageBox.Show(msg, rc == 0 ? "节点库测速完成" : "测速失败",
                            MessageBoxButton.OK, rc == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            if (sender is Button b2) b2.IsEnabled = true;
        }
    }

    void BtnPurgeDeadNodes_Click(object sender, RoutedEventArgs e)
    {
        var nodes = Store.LoadNodes();
        int bad = nodes.Count(x => (x.delayMs is <= 0) || x.status == "超时" || x.status == "xhttp暂不支持" || x.status == "解析失败" || x.status == "协议不支持");
        if (bad == 0)
        {
            MessageBox.Show("当前没有标记为失效/不支持的节点。\n\n请先点「一键测速」测出死节点后再清理。", "清理失效节点",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show($"确定删除 {bad} 个测速超时 / 不支持的失效节点吗？\n\n（可用节点和未测节点都会保留）", "清理失效节点",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        var (_, so, _) = Py.Run(Paths.NodeProxy, "nodes", "--action", "purge-dead");
        RefreshNodeLibrary();
        RefreshList();
        SetStatus(so.Trim());
        MessageBox.Show(so.Trim(), "清理完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void BtnDeleteNode_Click(object sender, RoutedEventArgs e)
    {
        if (GridNodes.SelectedItem is not NodeEntry sel)
        {
            MessageBox.Show("请先在节点列表中选中一条记录。", "节点库");
            return;
        }
        var nodes = Store.LoadNodes();
        nodes.RemoveAll(x => string.Equals(x.link, sel.link, StringComparison.Ordinal));
        Store.SaveNodes(nodes);
        RefreshNodeLibrary();
        SetStatus($"已删除节点：{sel.label}");
    }

    void MenuAssignNodePool_Click(object sender, RoutedEventArgs e)
    {
        var targets = _rows.Where(x => x.IsSelected).Select(x => x.Name).ToList();
        if (targets.Count == 0 && Selected is not null) targets.Add(Selected.Name);
        if (targets.Count == 0)
        {
            MessageBox.Show("请先选择至少一个浏览器实例。", "分配节点池");
            return;
        }
        AssignNodePoolDialog(targets, null);
    }

    void BtnAssignNodesToProfiles_Click(object sender, RoutedEventArgs e)
    {
        var prePicked = GridNodes.SelectedItems.Cast<NodeEntry>()
                                 .Where(x => !string.IsNullOrWhiteSpace(x.link))
                                 .Select(x => x.link)
                                 .ToList();
        AssignNodePoolDialog(null, prePicked);
    }

    void AssignNodePoolDialog(List<string>? fixedTargets, List<string>? prePickedLinks)
    {
        var nodes = Store.LoadNodes();
        if (nodes.Count == 0 && (prePickedLinks is null || prePickedLinks.Count == 0))
        {
            MessageBox.Show("节点库为空，请先导入节点链接。", "分配节点池",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var allNames = Store.ListInstances();
        if (allNames.Count == 0)
        {
            MessageBox.Show("当前没有实例可分配。", "分配节点池");
            return;
        }

        var win = new Window
        {
            Title = "分配多节点故障转移池（固定出口，断线自动切换）",
            Width = 740,
            Height = 520,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            WindowStyle = WindowStyle.ToolWindow,
        };

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(new TextBlock
        {
            Text = "为选中的实例配置多个节点组成故障转移池：本地 SOCKS5 端口永久固定，当前节点不通时自动切换备用节点。",
            Foreground = (Brush)Application.Current.Resources["B_TextDim"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });

        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        System.Windows.Controls.Grid.SetRow(cols, 1);
        root.Children.Add(cols);

        var leftCol = new DockPanel();
        var lTitle = new TextBlock { Text = "1. 选择节点池成员（支持搜索完整名字，可多选）", Margin = new Thickness(0, 0, 0, 6), FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(lTitle, Dock.Top);
        leftCol.Children.Add(lTitle);
        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(searchRow, Dock.Top);
        var onlyAliveChk = new CheckBox
        {
            Content = "只看可用",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = (Brush)Application.Current.Resources["B_Text"],
        };
        DockPanel.SetDock(onlyAliveChk, Dock.Right);
        searchRow.Children.Add(onlyAliveChk);
        var searchNode = new TextBox
        {
            Style = (Style)Application.Current.Resources["Input"],
            Height = 30,
            ToolTip = "输入关键词过滤节点名称 / 协议",
        };
        searchRow.Children.Add(searchNode);
        leftCol.Children.Add(searchRow);
        var lbNodes = new ListBox
        {
            SelectionMode = SelectionMode.Single,
            Background = (Brush)Application.Current.Resources["B_Card"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(lbNodes, ScrollBarVisibility.Auto);
        var preSet = new HashSet<string>(prePickedLinks ?? new List<string>(), StringComparer.Ordinal);
        var nodeCountLbl = new TextBlock
        {
            Text = $"已选 {preSet.Count} 个节点",
            Foreground = (Brush)Application.Current.Resources["B_Accent"],
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        var nodeSubBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(nodeSubBar, Dock.Bottom);
        bool nodeSuppress = false;
        int nodeLastIdx = -1;
        void UpdateNodeCnt() => nodeCountLbl.Text = $"已选 {preSet.Count} 个节点";
        Button SmallNodeBtn(string txt, RoutedEventHandler h)
        {
            var b = new Button
            {
                Content = txt,
                Style = (Style)Application.Current.Resources["Btn"],
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 0, 6, 0),
                FontSize = 11.5,
            };
            b.Click += h;
            return b;
        }
        nodeSubBar.Children.Add(SmallNodeBtn("全选当前", (_, _) =>
        {
            nodeSuppress = true;
            foreach (CheckBox c in lbNodes.Items)
            {
                c.IsChecked = true;
                if (c.Tag is string lk && lk.Length > 0) preSet.Add(lk);
            }
            nodeSuppress = false;
            UpdateNodeCnt();
        }));
        nodeSubBar.Children.Add(SmallNodeBtn("反选", (_, _) =>
        {
            nodeSuppress = true;
            foreach (CheckBox c in lbNodes.Items)
            {
                bool nv = c.IsChecked != true;
                c.IsChecked = nv;
                if (c.Tag is string lk && lk.Length > 0)
                {
                    if (nv) preSet.Add(lk);
                    else preSet.Remove(lk);
                }
            }
            nodeSuppress = false;
            UpdateNodeCnt();
        }));
        nodeSubBar.Children.Add(SmallNodeBtn("清空", (_, _) =>
        {
            nodeSuppress = true;
            preSet.Clear();
            foreach (CheckBox c in lbNodes.Items) c.IsChecked = false;
            nodeSuppress = false;
            UpdateNodeCnt();
        }));
        nodeSubBar.Children.Add(nodeCountLbl);
        leftCol.Children.Add(nodeSubBar);

        void RenderAssignNodes(string kw)
        {
            lbNodes.Items.Clear();
            nodeLastIdx = -1;
            var k = (kw ?? "").Trim();
            foreach (var n in NodePickerDialog.SortNodesByPurity(nodes))
            {
                if (onlyAliveChk.IsChecked == true && !(n.delayMs > 0)) continue;
                if (k.Length > 0 && !(n.label ?? "").Contains(k, StringComparison.OrdinalIgnoreCase)
                                 && !(n.type ?? "").Contains(k, StringComparison.OrdinalIgnoreCase))
                    continue;
                int myIdx = lbNodes.Items.Count;
                var txt = n.ipInfo != null
                    ? $"[{n.ipInfo.purityScore}分·{n.ipInfo.nativeStatus}] {FormatNodeDisplayWithSpeed(n)}"
                    : FormatNodeDisplayWithSpeed(n);
                var chk = new CheckBox
                {
                    Content = txt,
                    ToolTip = n.label,
                    Tag = n.link,
                    IsChecked = preSet.Contains(n.link),
                    Foreground = (Brush)Application.Current.Resources["B_Text"],
                    Padding = new Thickness(6, 4, 6, 4),
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                void OnNodeCheck(bool? state)
                {
                    if (nodeSuppress) return;
                    bool check = state == true;
                    if (check) preSet.Add(n.link);
                    else preSet.Remove(n.link);
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && nodeLastIdx >= 0 && nodeLastIdx < lbNodes.Items.Count && nodeLastIdx != myIdx)
                    {
                        nodeSuppress = true;
                        int a = Math.Min(nodeLastIdx, myIdx), b = Math.Max(nodeLastIdx, myIdx);
                        for (int idx = a; idx <= b; idx++)
                        {
                            if (lbNodes.Items[idx] is CheckBox row && row.Tag is string rLk)
                            {
                                row.IsChecked = check;
                                if (check) preSet.Add(rLk);
                                else preSet.Remove(rLk);
                            }
                        }
                        nodeSuppress = false;
                    }
                    nodeLastIdx = myIdx;
                    UpdateNodeCnt();
                }
                chk.Checked += (_, _) => OnNodeCheck(true);
                chk.Unchecked += (_, _) => OnNodeCheck(false);
                lbNodes.Items.Add(chk);
            }
            UpdateNodeCnt();
        }
        RenderAssignNodes("");
        searchNode.TextChanged += (_, _) => RenderAssignNodes(searchNode.Text);
        onlyAliveChk.Checked += (_, _) => RenderAssignNodes(searchNode.Text);
        onlyAliveChk.Unchecked += (_, _) => RenderAssignNodes(searchNode.Text);
        leftCol.Children.Add(lbNodes);
        System.Windows.Controls.Grid.SetColumn(leftCol, 0);
        cols.Children.Add(leftCol);

        var rightCol = new DockPanel();
        var rTitle = new TextBlock { Text = "2. 选择目标浏览器实例（可勾选多个）", Margin = new Thickness(0, 0, 0, 6), FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(rTitle, Dock.Top);
        rightCol.Children.Add(rTitle);
        var lbProf = new ListBox
        {
            SelectionMode = SelectionMode.Single,
            Background = (Brush)Application.Current.Resources["B_Card"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
        };
        var tgtSet = new HashSet<string>(fixedTargets ?? _rows.Where(x => x.IsSelected).Select(x => x.Name),
                                         StringComparer.OrdinalIgnoreCase);
        foreach (var nm in allNames)
        {
            lbProf.Items.Add(new CheckBox
            {
                Content = $"{nm}  (固定端口 {Launcher.NodePortFor(nm)})",
                Tag = nm,
                IsChecked = tgtSet.Contains(nm),
                Foreground = (Brush)Application.Current.Resources["B_Text"],
                Padding = new Thickness(6, 4, 6, 4),
                VerticalContentAlignment = VerticalAlignment.Center,
            });
        }
        rightCol.Children.Add(lbProf);
        System.Windows.Controls.Grid.SetColumn(rightCol, 2);
        cols.Children.Add(rightCol);

        var bar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var appendChk = new CheckBox
        {
            Content = "追加到已有节点池末尾（不勾选则覆盖原节点）",
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["B_Text"],
        };
        bar.Children.Add(appendChk);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var bCancel = new Button { Content = "取消", Style = (Style)Application.Current.Resources["Btn"], Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        bCancel.Click += (_, _) => win.Close();
        var bApply = new Button { Content = "保存节点池", Style = (Style)Application.Current.Resources["BtnPrimary"], IsDefault = true };
        bApply.Click += (_, _) =>
        {
            var pickedLinks = nodes.Select(n => n.link).Where(lk => preSet.Contains(lk)).ToList();
            if (pickedLinks.Count == 0 && prePickedLinks is not null)
                pickedLinks.AddRange(prePickedLinks);
            if (pickedLinks.Count == 0)
            {
                MessageBox.Show("请至少勾选一个节点。", "分配节点池");
                return;
            }
            var targetInsts = lbProf.Items.OfType<CheckBox>()
                                    .Where(i => i.IsChecked == true && i.Tag is string s && s.Length > 0)
                                    .Select(i => (string)i.Tag)
                                    .ToList();
            if (targetInsts.Count == 0)
            {
                MessageBox.Show("请至少勾选一个实例。", "分配节点池");
                return;
            }
            bool append = appendChk.IsChecked == true;
            foreach (var nm in targetInsts)
            {
                var prof = Store.LoadProfile(nm);
                var merged = new List<string>();
                if (append && !string.IsNullOrWhiteSpace(prof.node))
                {
                    merged.AddRange(prof.node.Split(new[] { '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                             .Select(x => x.Trim()).Where(x => x.Length > 0));
                }
                foreach (var lk in pickedLinks)
                    if (!merged.Contains(lk, StringComparer.Ordinal)) merged.Add(lk);
                prof.node = string.Join("|", merged);
                Store.SaveProfile(nm, prof);
                ProxyPrecheck.SyncExitVerdict(nm, prof);
            }
            win.Close();
            RefreshList();
            UpdateInspector();
            SetStatus($"已为 {targetInsts.Count} 个实例配置 {pickedLinks.Count} 个节点（故障自动切换）");
        };
        btns.Children.Add(bCancel);
        btns.Children.Add(bApply);
        bar.Children.Add(btns);
        System.Windows.Controls.Grid.SetRow(bar, 2);
        root.Children.Add(bar);

        win.Content = root;
        win.ShowDialog();
    }

    void RefreshProxyPool()
    {
        GridProxies.ItemsSource = ProxyManager.LoadPool();
    }

    void RefreshExtensions()
    {
        GridExtensions.ItemsSource = ExtensionManager.ListAvailable();
    }

    void RefreshSyncViews()
    {
        var names = Store.ListInstances();
        CmbSyncMaster.ItemsSource = names;
        if (CmbSyncMaster.SelectedIndex < 0 && names.Count > 0) CmbSyncMaster.SelectedIndex = 0;
        var checks = new List<CheckBox>();
        foreach (var n in names)
        {
            var cb = new CheckBox { Content = n, IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
            var inst = n;
            cb.Checked += (_, _) => ActionSynchronizer.ToggleExcludeSlave(inst, false);
            cb.Unchecked += (_, _) => ActionSynchronizer.ToggleExcludeSlave(inst, true);
            checks.Add(cb);
        }
        ListSyncSlaves.ItemsSource = checks;
    }

    void UpdateSyncStatusPill()
    {
        if (!ActionSynchronizer.IsRunning)
        {
            TxtSyncState.Text = "未启动";
            TxtSyncState.Foreground = (Brush)Application.Current.Resources["B_TextDim"];
            SyncStatusPill.Background = (Brush)Application.Current.Resources["B_Surface"];
        }
        else if (ActionSynchronizer.IsPaused)
        {
            TxtSyncState.Text = "已暂停";
            TxtSyncState.Foreground = (Brush)Application.Current.Resources["B_Amber"];
            SyncStatusPill.Background = (Brush)Application.Current.Resources["B_AmberSoft"];
        }
        else
        {
            TxtSyncState.Text = "同步运行中";
            TxtSyncState.Foreground = (Brush)Application.Current.Resources["B_Green"];
            SyncStatusPill.Background = (Brush)Application.Current.Resources["B_GreenSoft"];
        }
    }

    void BtnSyncSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var it in ListSyncSlaves.Items)
            if (it is CheckBox cb) cb.IsChecked = true;
    }

    void BtnSyncSelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var it in ListSyncSlaves.Items)
            if (it is CheckBox cb) cb.IsChecked = false;
    }

    // ---- TAB 4: 健康巡检与一键修复 ----
    void RunHealthScanAll(bool showToast)
    {
        var rep = HealthScore.Evaluate(_cfg);
        TxtHealthKernelBanner.Text = $"内核状态：{rep.KernelNote}  ·  平均健康分：{rep.Average:F0} / 100（共 {rep.Items.Count} 个环境）";
        _healthRows.Clear();
        var sb = new StringBuilder();
        sb.AppendLine($"【全量指纹健康巡检报告 · {DateTime.Now:HH:mm:ss}】");
        sb.AppendLine($"内核：{rep.KernelNote}");
        sb.AppendLine($"平均分：{rep.Average:F1} / 100（共 {rep.Items.Count} 个环境）");
        sb.AppendLine("--------------------------------------------------");
        foreach (var it in rep.Items.OrderBy(x => x.Score))
        {
            _healthRows.Add(new HealthOverviewRow { Name = it.Name, Score = it.Score, Summary = it.Summary });
            sb.AppendLine($"{it.Score,3} 分 | {it.Name,-18} | {it.Summary}");
        }
        TxtHealthReport.Text = sb.ToString();
        if (showToast) SetStatus($"健康巡检完成：平均 {rep.Average:F0} 分");
    }

    void BtnHealthScanAll_Click(object sender, RoutedEventArgs e) => RunHealthScanAll(showToast: true);

    void BtnHealthFixAll_Click(object sender, RoutedEventArgs e)
    {
        int fixedProfiles = 0, fixedItems = 0;
        var logs = new StringBuilder();
        foreach (var name in Store.ListInstances())
        {
            var p = Store.LoadProfile(name);
            var fixes = FingerprintDiagnostic.AutoFix(p);
            if (fixes.Count > 0)
            {
                Store.SaveProfile(name, p);
                ProxyPrecheck.SyncExitVerdict(name, p);
                fixedProfiles++;
                fixedItems += fixes.Count;
                logs.AppendLine($"✓ {name}：{string.Join("；", fixes)}");
            }
        }
        RefreshList();
        RunHealthScanAll(showToast: false);
        if (fixedProfiles > 0)
        {
            TxtHealthReport.Text = $"【一键修复完成：共修复 {fixedProfiles} 个环境的 {fixedItems} 项冲突】\n\n" + logs + "\n" + TxtHealthReport.Text;
            SetStatus($"已自动修复 {fixedProfiles} 个环境的 {fixedItems} 项指纹冲突");
        }
        else
        {
            SetStatus("全部环境指纹逻辑均无自动可修复冲突");
            MessageBox.Show("所有环境均未发现需要自动修复的指纹冲突。", "健康与自检");
        }
    }

    // ---- TAB 7: 系统与安全设置 ----
    void LoadSettingsView()
    {
        _loadingSettings = true;
        try
        {
            TxtSetChromeExe.Text = _cfg.chromeExe;
            ChkSetPrecheck.IsChecked = _cfg.proxyPrecheck;
            ChkSetRegionCheck.IsChecked = _cfg.regionCheck;
            ChkSetRegionBlock.IsChecked = _cfg.regionCheckBlock;
            ChkSetKillSwitch.IsChecked = _cfg.globalKillSwitch;
            ChkSetNativeAuth.IsChecked = _cfg.nativeProxyAuth;
            ChkSetEnableCdp.IsChecked = _cfg.enableCdp;
            ChkSetSmartDefault.IsChecked = SmartDefault.Enabled;

            // 便携交互增强（百分/猫眼 + Chrome++）
            ChkSetDblClickClose.IsChecked = _cfg.doubleClickCloseTab;
            ChkSetWheelSwitchTab.IsChecked = _cfg.wheelSwitchTab;
            ChkSetKeepLastTab.IsChecked = _cfg.keepLastTab;
            ChkSetNarrowTabs.IsChecked = _cfg.narrowTabs;
            ChkSetSuperDrag.IsChecked = _cfg.superDrag;

            var cp = ChromePlusIni.Load(_cfg.chromeExe);
            ChkSetRightClickClose.IsChecked = cp.RightClickClose;
            ChkSetOpenUrlNewTab.IsChecked = cp.OpenUrlNewTab;
            ChkSetHoverTab.IsChecked = cp.HoverTab;
            ChkSetShowPassword.IsChecked = cp.ShowPassword;
            TxtSetBossKey.Text = cp.BossKey;

            CmbSetBookmarkOpen.ItemsSource = new[]
            {
                "前台新标签页打开 (推荐)",
                "后台新标签页打开",
                "当前标签页直接打开"
            };
            CmbSetBookmarkOpen.SelectedIndex = _cfg.bookmarkOpenMode switch
            {
                "new_bg" => 1,
                "current" => 2,
                _ => 0
            };

            CmbSetUaProfile.ItemsSource = ProductFeatures.UaProfiles.Keys.ToList();
            CmbSetUaProfile.SelectedItem = ProductFeatures.UaProfiles.ContainsKey(_cfg.uaProfile ?? "default")
                ? _cfg.uaProfile : "default";

            RefreshKernelInfo();
            TxtSetKernelInfo.Text = $"当前内核：{KpiKernel.Text}  |  增强组件：{KpiKernelSub.Text}  |  工作区：{Paths.Root}";
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    void SaveChromePlusFromUi()
    {
        ChromePlusIni.Save(_cfg.chromeExe, new ChromePlusIni.Settings
        {
            RightClickClose = ChkSetRightClickClose.IsChecked == true,
            OpenUrlNewTab = ChkSetOpenUrlNewTab.IsChecked == true,
            HoverTab = ChkSetHoverTab.IsChecked == true,
            ShowPassword = ChkSetShowPassword.IsChecked == true,
            BossKey = TxtSetBossKey.Text.Trim()
        });
    }

    void SettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _cfg.proxyPrecheck = ChkSetPrecheck.IsChecked == true;
        _cfg.regionCheck = ChkSetRegionCheck.IsChecked == true;
        _cfg.regionCheckBlock = ChkSetRegionBlock.IsChecked == true;
        _cfg.globalKillSwitch = ChkSetKillSwitch.IsChecked == true;
        _cfg.nativeProxyAuth = ChkSetNativeAuth.IsChecked == true;
        _cfg.enableCdp = ChkSetEnableCdp.IsChecked == true;
        SmartDefault.Enabled = ChkSetSmartDefault.IsChecked == true;

        _cfg.doubleClickCloseTab = ChkSetDblClickClose.IsChecked == true;
        _cfg.wheelSwitchTab = ChkSetWheelSwitchTab.IsChecked == true;
        _cfg.keepLastTab = ChkSetKeepLastTab.IsChecked == true;
        _cfg.narrowTabs = ChkSetNarrowTabs.IsChecked == true;
        _cfg.superDrag = ChkSetSuperDrag.IsChecked == true;

        MenuProxyPrecheck.IsChecked = _cfg.proxyPrecheck;
        MenuRegionCheck.IsChecked = _cfg.regionCheck;
        MenuRegionBlock.IsChecked = _cfg.regionCheckBlock;
        MenuSmartDefault.IsChecked = SmartDefault.Enabled;

        Store.SaveConfig(_cfg);
        SaveChromePlusFromUi();
        SetStatus("系统策略与便携增强设置已保存");
    }

    void CmbSetBookmarkOpen_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        _cfg.bookmarkOpenMode = CmbSetBookmarkOpen.SelectedIndex switch
        {
            1 => "new_bg",
            2 => "current",
            _ => "new_fg"
        };
        Store.SaveConfig(_cfg);
        SetStatus("书签打开方式已保存（重启实例生效）");
    }

    void BtnSaveBossKey_Click(object sender, RoutedEventArgs e)
    {
        SaveChromePlusFromUi();
        var k = TxtSetBossKey.Text.Trim();
        SetStatus(string.IsNullOrEmpty(k) ? "已清空老板键" : $"老板键已设置为 {k}（重启实例生效）");
    }

    void BtnBrowseKernel_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择定制内核 chrome.exe",
            Filter = "Chromium 内核 (chrome.exe)|chrome.exe|可执行文件 (*.exe)|*.exe"
        };
        if (ofd.ShowDialog(this) != true) return;
        _cfg.chromeExe = ofd.FileName;
        Store.SaveConfig(_cfg);
        LoadSettingsView();
        SetStatus("已更新定制内核路径：" + ofd.FileName);
    }

    void CmbSetUaProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        if (CmbSetUaProfile.SelectedItem is string prof)
        {
            _cfg.uaProfile = prof;
            Store.SaveConfig(_cfg);
            SetStatus($"全局 UA 画像已切换为：{prof}");
        }
    }

    void BtnOpenRootDir_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", Paths.Root) { UseShellExecute = true }); }
        catch { }
    }

    // 智能指纹生成 (Smart Fingerprint Generator)
    void BtnSmartGen_Click(object sender, RoutedEventArgs e)
    {
        var name = InputDialog.Ask(this, "智能指纹生成", "环境名称", "智能环境-" + Random.Shared.Next(100, 999));
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var vErr = PathGuard.ValidateName(name);
        if (vErr is not null) { MessageBox.Show("名称非法: " + vErr, "智能生成"); return; }
        if (Directory.Exists(Paths.InstanceDir(name))) { MessageBox.Show("已存在同名环境", "智能生成"); return; }

        var prof = SmartFingerprint.Generate(name, "windows");
        Store.SaveProfile(name, prof);
        RefreshList();
        SetStatus($"已智能生成相容环境方案: {name}");
        MessageBox.Show($"已智能生成全套相容方案：\n\n平台: {prof.platform}\nCPU: {prof.fp_cores}核\n内存: {prof.fp_memory}GB\n分辨率: {prof.fp_screen} (DPR {prof.fp_dpr})\nWebGL: {prof.fp_webgl}\n时区: {prof.timezone}", "智能生成成功");
    }

    // 批量启动 (Batch Launch)：优先只针对勾选实例；无勾选时提示全部启动
    void BtnBatchStart_Click(object sender, RoutedEventArgs e)
    {
        var checkedRows = _rows.Where(x => x.IsSelected).ToList();
        List<string> names;
        string prompt;
        if (checkedRows.Count > 0)
        {
            names = checkedRows.Where(x => !x.Running).Select(x => x.Name).ToList();
            if (names.Count == 0)
            {
                MessageBox.Show($"已勾选的 {checkedRows.Count} 个实例全部处于运行中。", "批量启动",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            prompt = $"确认错峰启动已勾选的 {names.Count} 个实例？"
                   + (names.Count < checkedRows.Count ? $"\n（其中 {checkedRows.Count - names.Count} 个已在运行将跳过）" : "");
        }
        else
        {
            names = Store.ListInstances();
            if (names.Count == 0) return;
            prompt = $"当前未勾选任何实例，确认错峰启动全部 {names.Count} 个环境？";
        }

        var r = MessageBox.Show(prompt, "批量启动", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        _ = Task.Run(async () =>
        {
            var res = await BatchEngine.BatchLaunchAsync(names, _cfg, 2, s => Dispatcher.Invoke(() => SetStatus(s)));
            Dispatcher.Invoke(() =>
            {
                RefreshList();
                SetStatus($"批量启动完成：成功 {res.Succeeded}/{res.Total}" + (res.Failed > 0 ? $"，失败 {res.Failed}" : ""));
                if (res.Failed > 0)
                    MessageBox.Show(string.Join("\n", res.Details.Take(20)), "批量启动结果", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        });
    }

    // 批量停止 (Batch Stop)：优先只停止勾选实例；无勾选时确认后停止全部
    void BtnBatchStop_Click(object sender, RoutedEventArgs e)
    {
        var checkedNames = _rows.Where(x => x.IsSelected).Select(x => x.Name).ToList();
        List<string> names;
        if (checkedNames.Count > 0)
        {
            if (MessageBox.Show($"确认停止已勾选的 {checkedNames.Count} 个实例？", "批量停止",
                                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            names = checkedNames;
        }
        else
        {
            names = Store.ListInstances();
            if (names.Count == 0) return;
            if (MessageBox.Show($"当前未勾选实例，确认停止全部 {names.Count} 个环境进程？", "批量停止",
                                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var res = BatchEngine.BatchStop(names);
            RefreshList();
            SetStatus($"已停止 {res.Total} 个实例（含节点代理与转发器）");
        }
        finally { Mouse.OverrideCursor = null; }
    }

    void BatchEdit_Click(object sender, RoutedEventArgs e)
    {
        var targets = RequireCheckedInstances("批量修改配置");
        if (targets.Count == 0) return;

        var nodes = Store.LoadNodes();
        var opts = BatchEditDialog.Show(this, targets, nodes);
        if (opts is null || !opts.HasAnyChange) return;

        var runningDirs = ProcessQuery.ChromeDataDirs();
        int runningCnt = targets.Count(n => runningDirs.ContainsKey(Paths.DataDir(n).TrimEnd('\\')));
        if (runningCnt > 0)
        {
            var ans = MessageBox.Show(
                $"选中的实例中有 {runningCnt} 个正在运行，修改后的配置将在重启对应实例后生效。\n\n是否继续写入配置？",
                "批量修改配置", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ans != MessageBoxResult.Yes) return;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var nd in nodes)
        {
            if (!string.IsNullOrWhiteSpace(nd.label) && !string.IsNullOrWhiteSpace(nd.link))
                map[nd.label] = nd.link;
            if (!string.IsNullOrWhiteSpace(nd.name) && !string.IsNullOrWhiteSpace(nd.link) && !map.ContainsKey(nd.name))
                map[nd.name] = nd.link;
        }

        int changed = BatchEngine.BatchUpdate(targets, p => opts.ApplyTo(p, map));
        int randCnt = 0, skippedMaster = 0;
        if (opts.RandomizeFingerprint)
            (randCnt, skippedMaster) = BatchEngine.RandomizeFingerprints(targets);

        RefreshList();
        UpdateInspector();
        var msg = $"已批量更新 {changed} 个实例的配置"
                + (opts.RandomizeFingerprint ? $"，重随指纹 {randCnt} 个" + (skippedMaster > 0 ? $"（跳过 {skippedMaster} 个主控）" : "") : "");
        SetStatus(msg);
        MessageBox.Show(msg, "批量修改完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    async void BatchAutoAlign_Click(object sender, RoutedEventArgs e)
    {
        var targets = RequireCheckedInstances("批量真实 IP 地域对齐");
        if (targets.Count == 0) return;

        if (MessageBox.Show(
                $"将通过各实例配置的节点/代理实测真实出口 IP，自动对齐国家、时区、语言与经纬度坐标（共 {targets.Count} 个实例）。\n\n未配置代理的实例将自动跳过。是否开始？",
                "批量地域对齐", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        Mouse.OverrideCursor = Cursors.Wait;
        SetStatus($"正在批量探测 {targets.Count} 个实例的真实出口 IP …");
        int okCnt = 0, skipCnt = 0, failCnt = 0, done = 0;
        var lines = new System.Collections.Concurrent.ConcurrentBag<string>();

        try
        {
            using var sem = new System.Threading.SemaphoreSlim(3);
            var tasks = targets.Select(async name =>
            {
                await sem.WaitAsync();
                try
                {
                    var p = Store.LoadProfile(name);
                    if (string.IsNullOrWhiteSpace(p.proxy) && string.IsNullOrWhiteSpace(p.node))
                    {
                        Interlocked.Increment(ref skipCnt);
                        lines.Add($"- {name}: 未配置节点/代理，已跳过");
                        return;
                    }
                    var res = await Task.Run(() => ProxyPrecheck.ProbeProfileExit(name, p));
                    if (res.Ok)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            ProxyPrecheck.ApplyResultToProfile(p, res);
                            Store.SaveProfile(name, p);
                            ProxyPrecheck.SyncExitVerdict(name, p);
                        });
                        Interlocked.Increment(ref okCnt);
                        lines.Add($"✓ {name}: {res.Ip} ({res.Country} · {p.timezone})");
                    }
                    else
                    {
                        Interlocked.Increment(ref failCnt);
                        lines.Add($"✗ {name}: 探测失败 - {res.Error}");
                    }
                }
                finally
                {
                    int cur = Interlocked.Increment(ref done);
                    Dispatcher.Invoke(() => SetStatus($"批量地域对齐中：{cur}/{targets.Count}（成功 {okCnt}）…"));
                    sem.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);
        }
        finally { Mouse.OverrideCursor = null; }

        RefreshList();
        UpdateInspector();
        SetStatus($"批量地域对齐完成：成功 {okCnt}，跳过 {skipCnt}，失败 {failCnt}");
        MessageBox.Show(
            $"批量地域对齐结果：成功 {okCnt} 个 · 跳过 {skipCnt} 个 · 失败 {failCnt} 个\n\n" +
            string.Join("\n", lines.Take(18)) + (lines.Count > 18 ? $"\n… 等共 {lines.Count} 条" : ""),
            "批量地域对齐完成", MessageBoxButton.OK,
            failCnt > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    void BatchRandomizeFp_Click(object sender, RoutedEventArgs e)
    {
        var targets = RequireCheckedInstances("批量重随指纹");
        if (targets.Count == 0) return;

        if (MessageBox.Show(
                $"确认重新生成已选 {targets.Count} 个实例的随机 Seed 及平台相容硬件参数（CPU/内存/分辨率/GPU）？\n（master 主控实例会自动跳过）",
                "批量重随指纹", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var (updated, skipped) = BatchEngine.RandomizeFingerprints(targets);
        RefreshList();
        UpdateInspector();
        var msg = $"已为 {updated} 个实例生成全新独立指纹" + (skipped > 0 ? $"（跳过 {skipped} 个主控）" : "");
        SetStatus(msg);
        MessageBox.Show(msg, "批量重随指纹", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void BatchCleanCache_Click(object sender, RoutedEventArgs e)
    {
        var targets = RequireCheckedInstances("批量清理缓存");
        if (targets.Count == 0) return;

        var ans = MessageBox.Show(
            $"准备清理已勾选 {targets.Count} 个实例的缓存（保留 Cookie、书签、密码、扩展）：\n\n" +
            "是 = 仅清理渲染与媒体缓存\n" +
            "否 = 深度清理（缓存 + IndexedDB + ServiceWorker）\n" +
            "取消 = 不清理",
            "批量清理缓存", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (ans == MessageBoxResult.Cancel) return;
        bool deep = ans == MessageBoxResult.No;

        long totalBytes = 0;
        int totalFiles = 0;
        foreach (var n in targets)
        {
            var rep = StorageCleaner.Clean(n, cleanCache: true, cleanIndexedDb: deep, cleanServiceWorker: deep);
            totalBytes += rep.BytesFreed;
            totalFiles += rep.FilesDeleted;
        }
        double mb = totalBytes / 1024.0 / 1024.0;
        SetStatus($"批量清理 {targets.Count} 个实例完成：释放 {mb:0.2} MB");
        MessageBox.Show($"✓ 已清理 {targets.Count} 个实例！\n\n共释放空间：{mb:0.2} MB\n共删除文件：{totalFiles} 个",
                        "批量清理缓存", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    async void BatchBackup_Click(object sender, RoutedEventArgs e)
    {
        var targets = RequireCheckedInstances("批量备份");
        if (targets.Count == 0) return;
        if (!File.Exists(Paths.BackupPy))
        {
            MessageBox.Show($"找不到备份脚本：{Paths.BackupPy}", "批量备份", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Mouse.OverrideCursor = Cursors.Wait;
        int okCnt = 0, failCnt = 0;
        var errs = new List<string>();
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var n = targets[i];
                SetStatus($"正在备份 ({i + 1}/{targets.Count})：{n} …");
                var (rc, so, se) = await Task.Run(() => Py.Run(Paths.BackupPy, "save", "--from", n, "--tag", "batch"));
                if (rc == 0) okCnt++;
                else { failCnt++; errs.Add($"{n}: {(se + so).Trim()}"); }
            }
        }
        finally { Mouse.OverrideCursor = null; }

        SetStatus($"批量备份完成：成功 {okCnt}/{targets.Count}");
        MessageBox.Show(
            failCnt == 0
                ? $"✓ 已成功备份 {okCnt} 个实例至 _backup 目录。"
                : $"备份完成：成功 {okCnt}，失败 {failCnt}\n\n" + string.Join("\n", errs.Take(10)),
            "批量备份", MessageBoxButton.OK, failCnt == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var targets = RequireCheckedInstances("批量删除实例");
        if (targets.Count == 0) return;

        var nonMasters = new List<string>();
        var skippedMasters = new List<string>();
        long totalBytes = 0;
        foreach (var n in targets)
        {
            var p = Store.LoadProfile(n);
            if (string.Equals(p.role, "master", StringComparison.OrdinalIgnoreCase))
            {
                skippedMasters.Add(n);
                continue;
            }
            nonMasters.Add(n);
            totalBytes += DirSize(Paths.InstanceDir(n));
        }

        if (nonMasters.Count == 0)
        {
            MessageBox.Show("勾选的均为主控（master）实例，为防误删已禁止批量删除主控。", "批量删除",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var win = new Window
        {
            Title = $"确认批量删除 ({nonMasters.Count} 个实例)",
            Width = 520,
            SizeToContent = SizeToContent.Height,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            WindowStyle = WindowStyle.ToolWindow,
            ResizeMode = ResizeMode.NoResize
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock
        {
            Text = $"⚠ 即将永久删除以下 {nonMasters.Count} 个实例（约 {DeleteDialog.Human(totalBytes)}）：",
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)Application.Current.Resources["B_Red"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        sp.Children.Add(new TextBlock
        {
            Text = string.Join("\n", nonMasters.Take(10).Select(x => "• " + x))
                 + (nonMasters.Count > 10 ? $"\n… 等共 {nonMasters.Count} 个实例" : "")
                 + (skippedMasters.Count > 0 ? $"\n\n（已自动排除主控：{string.Join("、", skippedMasters)}）" : ""),
            Foreground = (Brush)Application.Current.Resources["B_TextDim"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var chkDelBackups = new CheckBox
        {
            Content = "同时删除这些实例在 _backup 下的历史备份",
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            Margin = new Thickness(0, 0, 0, 14)
        };
        sp.Children.Add(chkDelBackups);

        bool confirmed = false;
        var foot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var bCancel = new Button { Content = "取消", Style = (Style)Application.Current.Resources["BtnGhost"], Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        bCancel.Click += (_, _) => win.Close();
        var bOk = new Button { Content = $"彻底删除 ({nonMasters.Count})", Style = (Style)Application.Current.Resources["BtnDanger"], Padding = new Thickness(14, 6, 14, 6) };
        bOk.Click += (_, _) => { confirmed = true; win.Close(); };
        foot.Children.Add(bCancel);
        foot.Children.Add(bOk);
        sp.Children.Add(foot);
        win.Content = sp;
        win.ShowDialog();
        if (!confirmed) return;

        bool delBackups = chkDelBackups.IsChecked == true;
        Mouse.OverrideCursor = Cursors.Wait;
        var errors = new List<string>();
        int okCnt = 0;
        try
        {
            var hasNodeProxy = File.Exists(Paths.NodeProxy);
            foreach (var name in nonMasters)
            {
                SetStatus($"正在删除 {name} …");
                ProcessQuery.KillChromeByDataDir(Paths.DataDir(name).TrimEnd('\\'));
                if (hasNodeProxy)
                {
                    try { Py.Run(Paths.NodeProxy, "stop", "--workdir", Paths.InstanceDir(name)); }
                    catch { }
                }
                try { ProxyRelay.StopFor(Store.LoadProfile(name).proxy ?? ""); }
                catch { }

                if (DeleteDir(Paths.InstanceDir(name))) okCnt++;
                else errors.Add($"实例目录删除失败: {Paths.InstanceDir(name)}");

                if (delBackups && Directory.Exists(Paths.BackupDir))
                {
                    foreach (var batch in Directory.GetDirectories(Paths.BackupDir))
                    {
                        var d = Path.Combine(batch, name);
                        if (Directory.Exists(d) && !DeleteDir(d))
                            errors.Add($"备份删除失败: {d}");
                        try
                        {
                            if (Directory.Exists(batch) && !Directory.EnumerateFileSystemEntries(batch).Any())
                                Directory.Delete(batch);
                        }
                        catch { }
                    }
                }
            }
            var delSet = new HashSet<string>(nonMasters, StringComparer.OrdinalIgnoreCase);
            _cfg.order = _cfg.order.Where(x => !delSet.Contains(x)).ToList();
            Store.SaveConfig(_cfg);
        }
        finally { Mouse.OverrideCursor = null; }

        RefreshList();
        SetStatus($"批量删除完成：成功 {okCnt}/{nonMasters.Count}");
        MessageBox.Show(
            errors.Count == 0
                ? $"已彻底删除 {okCnt} 个实例（约释放 {DeleteDialog.Human(totalBytes)}）。"
                : $"成功删除 {okCnt} 个实例，但以下项目未能删除：\n\n" + string.Join("\n", errors),
            "批量删除结果", MessageBoxButton.OK, errors.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // 多屏窗口网格平铺 (Window Tiler)
    void BtnTile_Click(object sender, RoutedEventArgs e)
    {
        int tiled = WindowTiler.TileWindows();
        SetStatus($"已网格平铺 {tiled} 个窗口");
        if (tiled == 0) MessageBox.Show("未找到打开的 Chrome 实例窗口。", "窗口平铺");
    }

    // 快捷标签与状态过滤 (Filter Chips)
    void FilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var text = (btn.Content?.ToString() ?? "").Trim();
        if (text == "全部") SearchBox.Text = "";
        else if (text == "运行中") SearchBox.Text = "运行中";
        else if (text == "Windows") SearchBox.Text = "windows";
        else if (text == "macOS") SearchBox.Text = "macos";
        else if (text == "Linux") SearchBox.Text = "linux";
        else if (text == "美区") SearchBox.Text = "us";
        else if (text == "日区") SearchBox.Text = "jp";
    }

    void SyncFilterChipHighlight()
    {
        var normal = (Style)FindResource("ChipBtn");
        var active = (Style)FindResource("ChipBtnActive");
        BtnFilterAll.Style = string.IsNullOrEmpty(_filter) ? active : normal;
        BtnFilterRunning.Style = _filter == "运行中" ? active : normal;
        BtnFilterWin.Style = _filter == "windows" ? active : normal;
        BtnFilterMac.Style = _filter == "macos" ? active : normal;
        BtnFilterLinux.Style = _filter == "linux" ? active : normal;
        BtnFilterUS.Style = _filter == "us" ? active : normal;
        BtnFilterJP.Style = _filter == "jp" ? active : normal;
    }

    // 代理导入
    void BtnImportProxies_Click(object sender, RoutedEventArgs e)
    {
        var raw = InputDialog.AskMultiline(this, "批量导入代理",
            "每行一条代理（支持 host:port:user:pass 或 http:// / socks5://user:pass@host:port）：");
        if (string.IsNullOrWhiteSpace(raw)) return;
        var (nImp, nDup, errs) = ProxyManager.ImportText(raw);
        RefreshProxyPool();
        MessageBox.Show($"导入完成！\n成功新增: {nImp} 个\n重复跳过: {nDup} 个\n错误: {errs.Count} 个", "代理导入");
    }

    // 批量测速
    void BtnTestProxies_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("正在批量测速节点…");
        var pool = ProxyManager.LoadPool();
        _ = Task.Run(async () =>
        {
            await ProxyManager.BatchTestAsync(pool);
            Dispatcher.Invoke(() => {
                RefreshProxyPool();
                SetStatus("代理批量测速完成");
            });
        });
    }

    // 自动分配代理
    void BtnAssignProxies_Click(object sender, RoutedEventArgs e)
    {
        var names = Store.ListInstances();
        int n = ProxyManager.AutoAssign("默认", names);
        RefreshList();
        MessageBox.Show($"已自动为 {n} 个环境分配代理节点。", "自动分配代理");
    }

    // 同步器控制（使用各实例真实 CDP 端口与 Win32 窗口句柄）
    void BtnSyncStart_Click(object sender, RoutedEventArgs e)
    {
        var master = CmbSyncMaster.SelectedItem?.ToString();
        if (string.IsNullOrEmpty(master)) { MessageBox.Show("请选择主控窗口", "同步器"); return; }
        SetStatus($"正在连接主控窗口 {master}…");
        var masterPort = Fingerprint.CdpPortFor(master, Store.LoadProfile(master));
        var slaves = new Dictionary<string, int>();
        foreach (var it in ListSyncSlaves.Items)
        {
            if (it is CheckBox cb && cb.IsChecked == true && cb.Content is string sName && sName != master)
            {
                slaves[sName] = Fingerprint.CdpPortFor(sName, Store.LoadProfile(sName));
            }
        }
        _ = Task.Run(async () =>
        {
            var (ok, msg) = await ActionSynchronizer.StartSyncAsync(master, masterPort, slaves);
            Dispatcher.Invoke(() => {
                SetStatus(msg);
                UpdateSyncStatusPill();
                MessageBox.Show(msg, "操作同步器");
            });
        });
    }

    void BtnSyncPause_Click(object sender, RoutedEventArgs e)
    {
        ActionSynchronizer.IsPaused = !ActionSynchronizer.IsPaused;
        UpdateSyncStatusPill();
        SetStatus(ActionSynchronizer.IsPaused ? "同步已暂停" : "同步已恢复");
    }

    void BtnSyncStop_Click(object sender, RoutedEventArgs e)
    {
        ActionSynchronizer.StopSync();
        UpdateSyncStatusPill();
        SetStatus("同步已停止");
    }

    // 地域自动联动 (Auto Align)：严格通过真实出口 IP 地址探测国家/时区/坐标，不按节点名称猜测
    void MenuAutoAlign_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var p = Store.LoadProfile(n);
        if (string.IsNullOrWhiteSpace(p.proxy) && string.IsNullOrWhiteSpace(p.node))
        {
            MessageBox.Show("当前环境未配置代理或节点，无法探测真实出口 IP。", "地域自动联动");
            return;
        }

        SetStatus($"正在通过节点/代理探测 {n} 的真实出口 IP …");
        _ = Task.Run(() =>
        {
            var res = ProxyPrecheck.ProbeProfileExit(n, p);
            if (res.Ok) ProxyPrecheck.ApplyResultToProfile(p, res);

            Dispatcher.Invoke(() =>
            {
                if (res.Ok)
                {
                    Store.SaveProfile(n, p);
                    ProxyPrecheck.SyncExitVerdict(n, p);
                    RefreshList();
                    UpdateInspector();
                    var geoTxt = string.IsNullOrWhiteSpace(p.geo) ? "-" : p.geo;
                    TxtHealthReport.Text =
                        $"【地域自动联动成功（按真实出口 IP）】\n" +
                        $"环境: {n}\n" +
                        $"实测出口 IP: {res.Ip}\n" +
                        $"真实国家/城市: {res.Country} ({res.Region} {res.City})\n" +
                        $"匹配时区: {p.timezone}\n" +
                        $"匹配语言: {p.lang}\n" +
                        $"匹配坐标: {geoTxt}";
                    SetStatus($"已按真实 IP ({res.Ip} · {res.Country}) 更新 {n}");
                    MessageBox.Show(TxtHealthReport.Text, "地域联动（按真实 IP）",
                                    MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    SetStatus("真实出口 IP 探测失败");
                    MessageBox.Show(
                        $"未能获取该节点的真实出口 IP，未做按名字瞎猜的修改：\n\n{res.Error}\n\n" +
                        "请检查节点是否连通（或多节点池中至少有一个可用节点）。",
                        "地域联动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            });
        });
    }

    // 真实浏览器跑分
    void BtnRunBench_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("正在拉起真实内核跑分探针…");
        TxtHealthReport.Text = "正在运行真实浏览器并采集 Canvas / WebGL / WebRTC / Audio / UA 探针指标，请稍候 (约10秒)…";
        _ = Task.Run(() =>
        {
            var (ok, rep, file, err) = FinalFeatures.Benchmark(_cfg.chromeExe, Selected?.Seed ?? "914410");
            Dispatcher.Invoke(() => {
                if (ok)
                {
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"【真实浏览器跑分报告 - {rep.totalScore}分】");
                    sb.AppendLine($"时间: {rep.timestamp}  Seed: {rep.seed}");
                    sb.AppendLine($"通过项: {rep.passedCount}  失败项: {rep.failedCount}");
                    sb.AppendLine("--------------------------------------------------");
                    foreach (var c in rep.checks)
                    {
                        sb.AppendLine($"  {(c.pass ? "✓" : "✗")} {c.name,-24} {c.actual}");
                    }
                    TxtHealthReport.Text = sb.ToString();
                    SetStatus($"跑分完成: {rep.totalScore}分");
                }
                else
                {
                    TxtHealthReport.Text = $"跑分失败: {err}\n报告文件: {file}";
                }
            });
        });
    }

    void BtnOpenExtDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ExtensionManager.ExtensionsDir);
        Process.Start("explorer.exe", ExtensionManager.ExtensionsDir);
    }

    void BtnRefreshExt_Click(object sender, RoutedEventArgs e)
    {
        RefreshExtensions();
        SetStatus("已刷新本地扩展库");
    }

    void BtnCopyToken_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtApiToken.Text))
        {
            Clipboard.SetText(TxtApiToken.Text);
            SetStatus("已复制 API 令牌到剪贴板");
        }
    }

    void BtnOpenScriptsDir_Click(object sender, RoutedEventArgs e)
    {
        UserscriptManager.ListScripts();
        Process.Start("explorer.exe", UserscriptManager.ScriptsDir);
    }

    // ---- Cookie 管理中心 (多行可视化导入/导出/文件读写，通过 CDP 与运行中实例实时互通) ----
    void MenuCookieManager_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var p = Store.LoadProfile(n);
        var port = Fingerprint.CdpPortFor(n, p);

        var win = new Window
        {
            Title = $"Cookie 管理中心 · {n} (CDP:{port})",
            Width = 760,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"]
        };
        win.SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(win);
        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hint = new TextBlock
        {
            Text = $"支持粘贴或导入 JSON 数组 / Netscape 格式 Cookie，也可直接从运行中实例导出（目标端口 {port}）：",
            Foreground = (Brush)Application.Current.Resources["B_TextMuted"],
            Margin = new Thickness(0, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap
        };
        System.Windows.Controls.Grid.SetRow(hint, 0);
        root.Children.Add(hint);

        var editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei"),
            FontSize = 12,
            Padding = new Thickness(10),
            Background = (Brush)Application.Current.Resources["B_Card"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"]
        };
        System.Windows.Controls.Grid.SetRow(editor, 1);
        root.Children.Add(editor);

        var bar = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

        var btnFromFile = new Button { Content = "从文件读取…", Style = (Style)Application.Current.Resources["BtnSubtle"], Margin = new Thickness(0, 0, 8, 0) };
        btnFromFile.Click += (_, _) =>
        {
            var ofd = new Microsoft.Win32.OpenFileDialog { Filter = "Cookie 文件 (*.json;*.txt)|*.json;*.txt|所有文件|*.*" };
            if (ofd.ShowDialog(win) == true)
                editor.Text = File.ReadAllText(ofd.FileName, Encoding.UTF8);
        };

        var btnExport = new Button { Content = "从浏览器导出 (JSON)", Style = (Style)Application.Current.Resources["BtnSubtle"], Margin = new Thickness(0, 0, 8, 0) };
        btnExport.Click += (_, _) =>
        {
            btnExport.IsEnabled = false;
            hint.Text = $"正在从运行中实例「{n}」(CDP:{port}) 读取全部 Cookie…";
            _ = Task.Run(async () =>
            {
                var (ok, cookies, err) = await CookieManager.ExportViaCdpAsync(port);
                Dispatcher.Invoke(() =>
                {
                    btnExport.IsEnabled = true;
                    if (!ok)
                    {
                        hint.Text = "导出失败：" + err;
                        MessageBox.Show(win, "导出失败：\n" + err, "Cookie 管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    editor.Text = CookieManager.ExportJson(cookies);
                    hint.Text = $"✓ 已从「{n}」导出 {cookies.Count} 条 Cookie（可点击「保存到文件」或复制）。";
                });
            });
        };

        var btnSaveFile = new Button { Content = "保存到文件…", Style = (Style)Application.Current.Resources["BtnSubtle"] };
        btnSaveFile.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(editor.Text)) return;
            var sfd = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"{n}-cookies.json",
                Filter = "JSON Cookie (*.json)|*.json|Netscape Cookie (*.txt)|*.txt"
            };
            if (sfd.ShowDialog(win) == true)
            {
                var text = editor.Text;
                if (sfd.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && text.TrimStart().StartsWith("["))
                    text = CookieManager.ExportNetscape(CookieManager.ParseJson(text));
                File.WriteAllText(sfd.FileName, text, Encoding.UTF8);
                hint.Text = "✓ 已保存到 " + sfd.FileName;
            }
        };

        leftBtns.Children.Add(btnFromFile);
        leftBtns.Children.Add(btnExport);
        leftBtns.Children.Add(btnSaveFile);
        DockPanel.SetDock(leftBtns, Dock.Left);
        bar.Children.Add(leftBtns);

        var btnInject = new Button { Content = "注入到实例", Style = (Style)Application.Current.Resources["BtnPrimary"], MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
        btnInject.Click += (_, _) =>
        {
            var raw = editor.Text;
            if (string.IsNullOrWhiteSpace(raw)) return;
            var items = raw.TrimStart().StartsWith("[")
                ? CookieManager.ParseJson(raw)
                : CookieManager.ParseNetscape(raw);
            if (items.Count == 0)
            {
                MessageBox.Show(win, "未解析到有效 Cookie 条目（需为 JSON 数组或制表符分隔 Netscape 格式）。", "Cookie 管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            btnInject.IsEnabled = false;
            SetStatus($"正在注入 {items.Count} 条 Cookie 到 {n}…");
            _ = Task.Run(async () =>
            {
                var (ok, cnt, err) = await CookieManager.InjectViaCdpAsync(port, items);
                Dispatcher.Invoke(() =>
                {
                    btnInject.IsEnabled = true;
                    SetStatus(ok ? $"已注入 {cnt} 条 Cookie 到 {n}" : "Cookie 注入失败");
                    hint.Text = ok ? $"✓ 已成功向「{n}」注入 {cnt} 条 Cookie。" : $"注入失败：{err}";
                    MessageBox.Show(win, ok ? $"✓ 已成功向「{n}」注入 {cnt} 条 Cookie。" : $"注入失败：\n{err}",
                        "Cookie 管理", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
                });
            });
        };

        var btnClose = new Button { Content = "关闭", Style = (Style)Application.Current.Resources["BtnSubtle"], MinWidth = 72, IsCancel = true };
        btnClose.Click += (_, _) => win.Close();
        rightBtns.Children.Add(btnInject);
        rightBtns.Children.Add(btnClose);
        bar.Children.Add(rightBtns);

        System.Windows.Controls.Grid.SetRow(bar, 2);
        root.Children.Add(bar);
        win.Content = root;
        win.ShowDialog();
        RefreshList();
        if (ViewAccounts.Visibility == Visibility.Visible) RefreshAccountsGrid();
    }

    // ---- 细粒度存储清理 (缓存 / IndexedDB / ServiceWorker，保留登录态) ----
    void MenuStorageClean_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var ans = MessageBox.Show(
            $"准备清理实例「{n}」的缓存（保留 Cookie、书签、密码、扩展）：\n\n" +
            "是 = 仅清理渲染与媒体缓存\n" +
            "否 = 深度清理（缓存 + IndexedDB + ServiceWorker）\n" +
            "取消 = 不清理",
            "细粒度存储清理", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (ans == MessageBoxResult.Cancel) return;
        bool deep = ans == MessageBoxResult.No;
        var rep = StorageCleaner.Clean(n, cleanCache: true, cleanIndexedDb: deep, cleanServiceWorker: deep);
        double mb = rep.BytesFreed / 1024.0 / 1024.0;
        SetStatus($"已清理 {n}：释放 {mb:0.2} MB");
        MessageBox.Show(
            $"✓ 清理完成！\n\n释放空间：{mb:0.2} MB\n删除文件：{rep.FilesDeleted} 个\n清理项：{(rep.CleanedTargets.Count > 0 ? string.Join(", ", rep.CleanedTargets) : "无")}",
            "细粒度存储清理", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---- 账号资产与内置 2FA TOTP 动态码面板 ----
    void MenuAccounts2FA_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var p = Store.LoadProfile(n);

        var win = new Window
        {
            Title = $"账号资产与 2FA 验证码 · {n}",
            Width = 760, Height = 520,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"]
        };
        win.SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(win);

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var btnAdd = new Button { Content = "＋ 添加账号/2FA", Style = (Style)Application.Current.Resources["BtnPrimary"], Margin = new Thickness(0, 0, 8, 0) };
        var btnCopy2fa = new Button { Content = "📋 复制选中 2FA 码", Style = (Style)Application.Current.Resources["Btn"], Margin = new Thickness(0, 0, 8, 0) };
        var btnDel = new Button { Content = "删除选中", Style = (Style)Application.Current.Resources["BtnDanger"] };
        topBar.Children.Add(btnAdd);
        topBar.Children.Add(btnCopy2fa);
        topBar.Children.Add(btnDel);
        System.Windows.Controls.Grid.SetRow(topBar, 0);
        root.Children.Add(topBar);

        var lb = new ListBox
        {
            Background = (Brush)Application.Current.Resources["B_Card"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            BorderThickness = new Thickness(1),
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            FontFamily = new FontFamily("Consolas, Microsoft YaHei")
        };
        System.Windows.Controls.Grid.SetRow(lb, 1);
        root.Children.Add(lb);

        var statusLbl = new TextBlock { Text = "提示：若开启了保险箱请先解锁主密码，动态码每秒自动刷新。", FontSize = 11, Foreground = (Brush)Application.Current.Resources["B_TextDim"], Margin = new Thickness(0, 8, 0, 0) };
        System.Windows.Controls.Grid.SetRow(statusLbl, 2);
        root.Children.Add(statusLbl);

        void Render()
        {
            int idx = lb.SelectedIndex;
            lb.Items.Clear();
            foreach (var acc in p.accounts)
            {
                string totpText = "—";
                if (!string.IsNullOrWhiteSpace(acc.TwoFactorSecret))
                {
                    var (ok, code, rem, err) = TotpHelper.Generate(acc.TwoFactorSecret);
                    totpText = ok ? $"{code} ({rem}s)" : err;
                }
                lb.Items.Add($"[{acc.Platform}] {acc.Username}   |   2FA: {totpText}   |   状态: {acc.Status}   |   备注: {acc.Note}");
            }
            if (idx >= 0 && idx < lb.Items.Count) lb.SelectedIndex = idx;
        }

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Render();
        win.Closed += (_, _) => timer.Stop();
        timer.Start();
        Render();

        btnAdd.Click += (_, _) =>
        {
            var plat = InputDialog.Ask(win, "添加账号", "平台名称（如 Google / Amazon / X / TikTok）", "Google");
            if (string.IsNullOrWhiteSpace(plat)) return;
            var user = InputDialog.Ask(win, "添加账号", "用户名 / 邮箱", "");
            if (string.IsNullOrWhiteSpace(user)) return;
            var secret = InputDialog.Ask(win, "添加 2FA 密钥（可选）", "Base32 TOTP 密钥（留空则无 2FA）", "") ?? "";
            var note = InputDialog.Ask(win, "备注（可选）", "备忘信息", "") ?? "";
            p.accounts.Add(new AccountEntry
            {
                Platform = plat.Trim(),
                Username = user.Trim(),
                TwoFactorSecret = SecurityVault.IsLocked ? secret.Trim() : SecurityVault.Encrypt(secret.Trim()),
                Note = note.Trim()
            });
            Store.SaveProfile(n, p);
            Render();
        };

        btnCopy2fa.Click += (_, _) =>
        {
            int idx = lb.SelectedIndex;
            if (idx < 0 || idx >= p.accounts.Count) return;
            var (ok, code, rem, err) = TotpHelper.Generate(p.accounts[idx].TwoFactorSecret);
            if (!ok) { MessageBox.Show("无法生成验证码：" + err, "2FA"); return; }
            Clipboard.SetText(code);
            statusLbl.Text = $"✓ 已复制 {p.accounts[idx].Username} 的 2FA 验证码：{code}（剩余 {rem}s）";
        };

        btnDel.Click += (_, _) =>
        {
            int idx = lb.SelectedIndex;
            if (idx < 0 || idx >= p.accounts.Count) return;
            p.accounts.RemoveAt(idx);
            Store.SaveProfile(n, p);
            Render();
        };

        win.Content = root;
        win.ShowDialog();
        RefreshList();
        if (ViewAccounts.Visibility == Visibility.Visible) RefreshAccountsGrid();
    }

    // ---- 隐蔽脚本注入 (Userscripts) ----
    void MenuUserscripts_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var scripts = UserscriptManager.ListScripts();
        var port = Fingerprint.CdpPortFor(n, Store.LoadProfile(n));
        var ans = MessageBox.Show(
            $"在 _scripts 目录发现 {scripts.Count} 个 JS 脚本：\n" +
            string.Join("\n", scripts.Select(s => "  • " + s.Name)) +
            $"\n\n点击「是」通过 CDP (端口 {port}) 立即注入到「{n}」，点击「否」打开脚本目录。",
            "隐蔽脚本注入 (Userscripts)", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (ans == MessageBoxResult.Cancel) return;
        if (ans == MessageBoxResult.No)
        {
            Process.Start("explorer.exe", UserscriptManager.ScriptsDir);
            return;
        }
        SetStatus($"正在向 {n} 注入隐蔽脚本…");
        _ = Task.Run(async () =>
        {
            try
            {
                using var hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var json = await hc.GetStringAsync($"http://127.0.0.1:{port}/json/list");
                using var doc = JsonDocument.Parse(json);
                string? wsUrl = null;
                foreach (var el in doc.RootElement.EnumerateArray())
                    if (el.TryGetProperty("type", out var ty) && ty.GetString() == "page" &&
                        el.TryGetProperty("webSocketDebuggerUrl", out var wp))
                    { wsUrl = wp.GetString(); break; }
                if (string.IsNullOrEmpty(wsUrl)) throw new Exception($"未连接到端口 {port}（请先启动该实例）");
                using var ws = new System.Net.WebSockets.ClientWebSocket();
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(new Uri(wsUrl), cts.Token);
                int cnt = await UserscriptManager.InjectScriptsAsync(ws, cts.Token);
                await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", System.Threading.CancellationToken.None);
                Dispatcher.Invoke(() =>
                {
                    SetStatus($"已向 {n} 注入 {cnt} 个隐蔽脚本");
                    MessageBox.Show($"✓ 已成功注册 {cnt} 个新文档启动脚本（刷新或新开页面生效）。", "隐蔽脚本注入");
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => MessageBox.Show("注入失败：" + ex.Message, "隐蔽脚本注入", MessageBoxButton.OK, MessageBoxImage.Warning));
            }
        });
    }

    // ---- 轻量 RPA / 拟人化输入 ----
    void MenuSimpleRpa_Click(object sender, RoutedEventArgs e)
    {
        var n = NeedSelection();
        if (n is null) return;
        var port = Fingerprint.CdpPortFor(n, Store.LoadProfile(n));
        var sample = "[{\"Action\":\"goto\",\"Target\":\"https://example.com\",\"DelayMs\":1500}]";
        var raw = InputDialog.Ask(this, $"轻量 RPA / 拟人输入 · {n}",
            $"输入 RPA 步骤 JSON（支持 goto/wait/click/type，或直接输入纯文本进行拟人化打字；CDP 端口 {port}）：", sample);
        if (string.IsNullOrWhiteSpace(raw)) return;

        List<SimpleRpa.RpaStep> steps;
        if (raw.TrimStart().StartsWith("["))
            steps = JsonSerializer.Deserialize<List<SimpleRpa.RpaStep>>(raw, Json.Loose) ?? new();
        else
            steps = new List<SimpleRpa.RpaStep> { new() { Action = "type", Value = raw } };

        SetStatus($"正在实例 {n} 上执行 {steps.Count} 步 RPA…");
        _ = Task.Run(async () =>
        {
            var rep = await SimpleRpa.ExecuteAsync(port, steps);
            Dispatcher.Invoke(() =>
            {
                SetStatus(rep.Ok ? $"RPA 完成 ({rep.CompletedSteps} 步)" : "RPA 失败");
                MessageBox.Show(
                    rep.Ok ? $"✓ 已完成 {rep.CompletedSteps} 步：\n\n" + string.Join("\n", rep.Logs)
                           : $"执行失败：{rep.Error}",
                    "轻量 RPA", MessageBoxButton.OK, rep.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            });
        });
    }

    // ---- 本地数据保险箱 (遮罩主密码输入 + 清晰操作面板) ----
    void MenuVault_Click(object sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title = "本地数据保险箱 (AES-256-GCM)",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"]
        };
        win.SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(win);
        var sp = new StackPanel { Margin = new Thickness(20) };

        if (!SecurityVault.IsLocked)
        {
            sp.Children.Add(new TextBlock
            {
                Text = "🔓 本地保险箱当前【已解锁】",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            });
            sp.Children.Add(new TextBlock
            {
                Text = "可一键将所有实例中的明文账号密码和 2FA TOTP 密钥加密落盘，或在离开电脑时立即锁定保险箱。",
                Foreground = (Brush)Application.Current.Resources["B_TextMuted"],
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16)
            });

            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnEnc = new Button { Content = "立即加密全部明文凭证", Style = (Style)Application.Current.Resources["BtnPrimary"], Margin = new Thickness(0, 0, 8, 0) };
            btnEnc.Click += (_, _) =>
            {
                int cnt = SecurityVault.ProtectAllProfiles();
                SetStatus($"保险箱已加密 {cnt} 个实例的敏感凭证");
                MessageBox.Show(win, $"✓ 已加密保护 {cnt} 个实例中的敏感字段。", "本地保险箱");
                win.Close();
            };
            var btnLock = new Button { Content = "锁定保险箱", Style = (Style)Application.Current.Resources["BtnSubtle"], Margin = new Thickness(0, 0, 8, 0) };
            btnLock.Click += (_, _) =>
            {
                SecurityVault.Lock();
                SetStatus("本地保险箱已锁定");
                win.Close();
            };
            var btnCancel = new Button { Content = "取消", Style = (Style)Application.Current.Resources["BtnSubtle"], IsCancel = true };
            btnCancel.Click += (_, _) => win.Close();

            bar.Children.Add(btnEnc);
            bar.Children.Add(btnLock);
            bar.Children.Add(btnCancel);
            sp.Children.Add(bar);
            win.Content = sp;
            win.ShowDialog();
            RefreshVaultIndicator();
            UpdateInspector();
            if (ViewAccounts.Visibility == Visibility.Visible) RefreshAccountsGrid();
            return;
        }

        sp.Children.Add(new TextBlock
        {
            Text = SecurityVault.IsInitialized ? "🔒 解锁本地保险箱" : "🔐 首次初始化本地保险箱",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        });
        sp.Children.Add(new TextBlock
        {
            Text = SecurityVault.IsInitialized
                ? "请输入主密码以解锁账号密码和 2FA TOTP 密钥："
                : "请设置至少 6 位主密码（随机 16 字节盐 + PBKDF2-SHA256 派生 AES-256-GCM 密钥）：",
            Foreground = (Brush)Application.Current.Resources["B_TextMuted"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var pwdBox = new PasswordBox
        {
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 13,
            Background = (Brush)Application.Current.Resources["B_Card"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            Margin = new Thickness(0, 0, 0, 14)
        };
        sp.Children.Add(pwdBox);

        var unlockBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnUnlock = new Button
        {
            Content = SecurityVault.IsInitialized ? "解锁" : "设置并解锁",
            Style = (Style)Application.Current.Resources["BtnPrimary"],
            MinWidth = 96,
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnUnlock.Click += (_, _) =>
        {
            var pwd = pwdBox.Password;
            if (!SecurityVault.SetMasterPassword(pwd))
            {
                MessageBox.Show(win, "主密码错误或长度不足 6 位。", "本地保险箱", MessageBoxButton.OK, MessageBoxImage.Warning);
                pwdBox.SelectAll();
                pwdBox.Focus();
                return;
            }
            SetStatus("本地保险箱已解锁");
            win.Close();
        };
        var btnClose = new Button { Content = "取消", Style = (Style)Application.Current.Resources["BtnSubtle"], MinWidth = 72, IsCancel = true };
        btnClose.Click += (_, _) => win.Close();
        unlockBar.Children.Add(btnUnlock);
        unlockBar.Children.Add(btnClose);
        sp.Children.Add(unlockBar);

        win.Content = sp;
        win.Loaded += (_, _) => pwdBox.Focus();
        win.ShowDialog();
        RefreshVaultIndicator();
        UpdateInspector();
        if (ViewAccounts.Visibility == Visibility.Visible) RefreshAccountsGrid();
    }


    // =========================================================================
    // 一键便携打包导出处理 (Portable Package Exporter)
    // =========================================================================

    void ChkSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox chk)
        {
            bool isChecked = chk.IsChecked == true;
            _suppressSelSync = true;
            foreach (var row in _rows)
            {
                row.IsSelected = isChecked;
            }
            _suppressSelSync = false;
            UpdateSelectionBar();
        }
    }

    void BtnPackPortable_Click(object sender, RoutedEventArgs e)
    {
        // 1. 获取选中的实例列表 (若未勾选任何复选框，但单选了某行，则默认打包当前选中行)
        var selectedNames = _rows.Where(x => x.IsSelected).Select(x => x.Name).ToList();
        if (selectedNames.Count == 0 && Selected is not null)
        {
            selectedNames.Add(Selected.Name);
        }

        if (selectedNames.Count == 0)
        {
            var r = MessageBox.Show(
                "您当前没有勾选任何实例环境。\n\n是否将列表中的【全部实例】连同绿色内核一起完整打包？",
                "一键便携打包", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            selectedNames = _rows.Select(x => x.Name).ToList();
        }

        if (selectedNames.Count == 0)
        {
            MessageBox.Show("当前没有任何可打包的实例环境。", "一键便携打包");
            return;
        }

        var confirmMsg =
            $"准备打包以下 {selectedNames.Count} 个实例环境：\n\n" +
            $"• {string.Join("\n• ", selectedNames.Take(8))}" +
            (selectedNames.Count > 8 ? $"\n... 等共 {selectedNames.Count} 个环境" : "") +
            "\n\n【打包说明 (方案一)】\n" +
            "1. 包含完整的定制 Chromium 绿色内核 (91项防关联补丁)\n" +
            "2. 包含实例指纹配置、已登录谷歌账号凭证、已装扩展与书签\n" +
            "3. 智能过滤垃圾渲染与音视频临时缓存 (大幅缩减体积)\n" +
            "4. 打包输出为立即可用的 ZIP，解压即可在任意电脑使用\n\n" +
            "点击「确定」立即开始打包导出。";

        var cr = MessageBox.Show(confirmMsg, "确认一键便携打包", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (cr != MessageBoxResult.OK) return;

        var defaultOutDir = System.IO.Path.Combine(Paths.Root, "_exports");
        Directory.CreateDirectory(defaultOutDir);

        SetStatus("正在打包便携套件 (请稍候)...");
        BtnPackPortable.IsEnabled = false;

        _ = Task.Run(async () =>
        {
            var (ok, zipPath, err) = await PortablePacker.ExportPortablePackageAsync(
                selectedNames,
                defaultOutDir,
                prog => Dispatcher.Invoke(() => SetStatus($"{prog.Status} ({prog.Percent:0}%)")));

            Dispatcher.Invoke(() =>
            {
                BtnPackPortable.IsEnabled = true;
                if (ok && File.Exists(zipPath))
                {
                    var fileInfo = new FileInfo(zipPath);
                    double mb = fileInfo.Length / 1024.0 / 1024.0;
                    SetStatus($"便携套件已生成: {fileInfo.Name} ({mb:0.1} MB)");

                    var successMsg =
                        $"🎉 一键便携套件打包成功！\n\n" +
                        $"• 导出文件: {fileInfo.Name}\n" +
                        $"• 文件大小: {mb:0.1} MB\n" +
                        $"• 包含环境: {selectedNames.Count} 个\n" +
                        $"• 存放路径:\n  {zipPath}\n\n" +
                        $"【如何在新电脑上使用】\n" +
                        $"将该 ZIP 复制到新电脑任意盘符解压，直接双击运行「KZManager.exe」即可，无需任何安装配置！\n\n" +
                        $"点击「确定」立即打开所在文件夹。";

                    var openFolder = MessageBox.Show(successMsg, "打包完成", MessageBoxButton.OKCancel, MessageBoxImage.Information);
                    if (openFolder == MessageBoxResult.OK)
                    {
                        try
                        {
                            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{zipPath}\"");
                        }
                        catch { }
                    }
                }
                else
                {
                    SetStatus("便携套件打包失败");
                    MessageBox.Show($"打包失败：{err}", "一键便携打包", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            });
        });
    }

}
