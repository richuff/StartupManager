using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using StartupManager.Core;
using StartupManager.Core.Hanami;
using StartupManager.Core.Models;
using StartupManager.Core.Security;
using StartupManager.Gui.Dialogs;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _vm = new();
    private FileSystemWatcher? _queueWatcher;
    private System.Windows.Threading.DispatcherTimer? _queueReloadTimer;

    // System tray: closing the window hides it here instead of quitting.
    private TrayIcon? _trayIcon;
    private bool _reallyExiting;
    private System.Windows.Interop.HwndSource? _hwndSource;

    // 花见（Hanami）上传：配置、复用的 HTTP 客户端、剪贴板监听。
    private HanamiSettings _hanamiSettings = new();
    private HanamiClient? _hanamiClient;
    private ClipboardSync? _clipboardSync;
    private string _persistedSession = "";

    // 上传记录与进度窗口（窗口按需创建，记录常驻）。
    private readonly UploadTracker _uploadTracker = new();
    private UploadProgressWindow? _uploadProgressWindow;

    // Navigation & responsive collapse state
    private string _activePageTag = "Startup";
    private bool _suppressNavEvents;
    private bool _manualNavCollapsed;
    private bool _isCompactNav;
    private bool _micaActive;
    private bool _snapshotBusy;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // Apply native Windows 11 Mica backdrop + rounded corners (opaque #F3F3F3 fallback on Win10).
        WindowBackdropHelper.Attach(this, useMica: true, isDark: false, onApplied: mica =>
        {
            _micaActive = mica;
            UpdateSettingsDiagnostics();
        });

        // Show initial sort chevron on the active column header.
        ApplySortIndicator();

        // Populate static diagnostics & settings captions.
        AppIconImage.Source = App.AppIcon;
        SettingsDataDirText.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StartupManager");
        SettingsVersionText.Text = $"StartupManager v{GetAppVersion()} · 零第三方 UI 依赖 · Fluent 2 原生设计";
        PrivilegeStatusText.Text = _vm.IsAdmin ? "管理员模式" : "标准用户（按需提权）";
        UpdateSettingsDiagnostics();

        // Initial navigation: select "启动项" without entrance flicker.
        _suppressNavEvents = true;
        NavList.SelectedIndex = 0;
        BottomNavList.SelectedIndex = -1;
        _suppressNavEvents = false;
        ShowPageImmediate("Startup");

        Loaded += (_, _) => UpdateNavIndicatorPosition(instant: true);
        _vm.EntriesVisualRefreshRequested += (_, _) =>
        {
            if (StartupPage.Visibility == Visibility.Visible)
                FluentMotionHelper.AnimateListContainerFade(GridCard);
        };

        _vm.Refresh();
        SetUpQueueWatcher();
        LoadHanamiSettings();
        SetUpClipboardSync();
        SetUpTrayIcon();
    }

    private static string GetAppVersion()
    {
        var asm = typeof(MainWindow).Assembly;
        var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }
        var v = asm.GetName().Version;
        return v is null ? "1.2.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private void UpdateSettingsDiagnostics()
    {
        if (SettingsBackdropInfoText is null) return;
        var backdrop = WindowBackdropHelper.DescribeBackdropState(_micaActive);
        var accent = AccentColorHelper.UsingSystemAccent
            ? $"系统强调色 (#{AccentColorHelper.CurrentAccent.R:X2}{AccentColorHelper.CurrentAccent.G:X2}{AccentColorHelper.CurrentAccent.B:X2})"
            : "默认 Win11 蓝 (#0067C0)";
        var priv = _vm.IsAdmin ? "管理员权限" : "标准用户（修改 HKLM 时自动 UAC 按需提权）";
        SettingsBackdropInfoText.Text = $"{backdrop} · {accent} · {priv}";
    }

    /// <summary>Used by --render-preview to switch pages cleanly off-screen.</summary>
    internal void SelectPageForPreview(string tag)
    {
        _suppressNavEvents = true;
        if (tag == "Settings")
        {
            NavList.SelectedIndex = -1;
            BottomNavList.SelectedIndex = 0;
        }
        else
        {
            BottomNavList.SelectedIndex = -1;
            for (int i = 0; i < NavList.Items.Count; i++)
            {
                if (NavList.Items[i] is ListBoxItem li && Equals(li.Tag, tag))
                {
                    NavList.SelectedIndex = i;
                    break;
                }
            }
        }
        _suppressNavEvents = false;
        ShowPageImmediate(tag);
        UpdateNavIndicatorPosition(instant: true);
    }

    // ---- Navigation & Responsive Rail ----

    private void Nav_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavEvents) return;
        if (NavList.SelectedItem is not ListBoxItem item || item.Tag is not string tag) return;

        _suppressNavEvents = true;
        BottomNavList.SelectedIndex = -1;
        _suppressNavEvents = false;

        SwitchToPage(tag);
    }

    private void BottomNav_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavEvents) return;
        if (BottomNavList.SelectedItem is not ListBoxItem item || item.Tag is not string tag) return;

        _suppressNavEvents = true;
        NavList.SelectedIndex = -1;
        _suppressNavEvents = false;

        SwitchToPage(tag);
    }

    private void SwitchToPage(string tag)
    {
        if (_activePageTag == tag) return;
        _activePageTag = tag;

        var target = GetPageByTag(tag);
        StartupPage.Visibility = tag == "Startup" ? Visibility.Visible : Visibility.Collapsed;
        DelayedPage.Visibility = tag == "Delayed" ? Visibility.Visible : Visibility.Collapsed;
        QueuePage.Visibility = tag == "Queues" ? Visibility.Visible : Visibility.Collapsed;
        McpServersPage.Visibility = tag == "McpServers" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "Settings")
            UpdateSettingsDiagnostics();

        if (target is not null)
            FluentMotionHelper.AnimatePageEntrance(target);

        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => UpdateNavIndicatorPosition(instant: false)));
    }

    private void ShowPageImmediate(string tag)
    {
        _activePageTag = tag;
        StartupPage.Visibility = tag == "Startup" ? Visibility.Visible : Visibility.Collapsed;
        DelayedPage.Visibility = tag == "Delayed" ? Visibility.Visible : Visibility.Collapsed;
        QueuePage.Visibility = tag == "Queues" ? Visibility.Visible : Visibility.Collapsed;
        McpServersPage.Visibility = tag == "McpServers" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private UIElement? GetPageByTag(string tag) => tag switch
    {
        "Startup" => StartupPage,
        "Delayed" => DelayedPage,
        "Queues" => QueuePage,
        "McpServers" => McpServersPage,
        "Settings" => SettingsPage,
        _ => StartupPage,
    };

    private ListBoxItem? GetSelectedNavItem()
        => NavList.SelectedItem as ListBoxItem ?? BottomNavList.SelectedItem as ListBoxItem;

    private void UpdateNavIndicatorPosition(bool instant)
    {
        var selectedItem = GetSelectedNavItem();
        if (selectedItem is null || !NavHost.IsVisible) return;

        try
        {
            var topLeft = selectedItem.TranslatePoint(new Point(0, 0), NavHost);
            double targetY = topLeft.Y + Math.Max(0, (selectedItem.ActualHeight - NavIndicator.Height) / 2.0);
            FluentMotionHelper.AnimateNavIndicator(NavIndicator, targetY, instant);
        }
        catch { /* layout not measured yet */ }
    }

    private void OnToggleNavCollapse(object sender, RoutedEventArgs e)
    {
        _manualNavCollapsed = !_manualNavCollapsed;
        ApplyNavWidth(animate: true);
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyNavWidth(animate: false);
        UpdateNavIndicatorPosition(instant: true);
    }

    private void ApplyNavWidth(bool animate = false)
    {
        bool compact = _manualNavCollapsed || ActualWidth < 860;
        if (compact == _isCompactNav && NavColumn.Width.Value > 0) return;
        _isCompactNav = compact;

        // 导航轨道宽度、内边距与标签做同步过渡，折叠/展开更顺滑。
        var labelVis = compact ? Visibility.Collapsed : Visibility.Visible;
        AnimateLabel(NavLabelStartup);
        AnimateLabel(NavLabelDelayed);
        AnimateLabel(NavLabelQueues);
        AnimateLabel(NavLabelMcp);
        AnimateLabel(NavLabelSettings);

        void AnimateLabel(FrameworkElement label)
            => FluentMotionHelper.AnimateNavLabel(label, !compact, animate);

        // 窄窗口下优先保留名称与命令，隐藏次要的位置/发行者/延迟列。
        if (LocationColumn is not null) LocationColumn.Visibility = labelVis;
        if (PublisherColumn is not null) PublisherColumn.Visibility = labelVis;
        if (DelayColumn is not null) DelayColumn.Visibility = labelVis;
        if (SearchHost is not null)
        {
            var contentWidth = Math.Max(0, ActualWidth - (compact ? 56 : 220) - 48);
            var targetWidth = compact ? Math.Clamp(contentWidth - 300, 160, 420) : 360;
            FluentMotionHelper.AnimateWidth(SearchHost, targetWidth, animate);
        }
        if (FilterLabel is not null) FilterLabel.Visibility = labelVis;
        if (NewButtonLabel is not null) NewButtonLabel.Visibility = labelVis;
        if (PageStatusHost is not null) PageStatusHost.Visibility = labelVis;

        // 紧凑导航去掉左右内边距，避免图标在 56px 轨道内被裁切。
        FluentMotionHelper.AnimateMargin(
            NavHost,
            compact ? new Thickness(4, 6, 4, 8) : new Thickness(8, 6, 8, 8),
            animate);

        // 过渡期间保持左对齐并动画内边距，避免图标在宽轨道里瞬间跳到中心。
        const HorizontalAlignment navAlignment = HorizontalAlignment.Left;
        var navPadding = compact ? new Thickness(16, 0, 16, 0) : new Thickness(12, 0, 12, 0);
        foreach (var item in NavList.Items)
            if (item is ListBoxItem navItem)
            {
                navItem.HorizontalContentAlignment = navAlignment;
                FluentMotionHelper.AnimateNavItemPadding(navItem, navPadding, animate);
            }
        foreach (var item in BottomNavList.Items)
            if (item is ListBoxItem navItem)
            {
                navItem.HorizontalContentAlignment = navAlignment;
                FluentMotionHelper.AnimateNavItemPadding(navItem, navPadding, animate);
            }

        // 轨道动画结束后回落到“居中 + 0 内边距”的稳定布局：
        // 图标位置不变，但不再依赖精确 16px 内边距，滚动条或 DPI 取整也不会挤压图标。
        var settledCompact = compact;
        FluentMotionHelper.AnimateNavWidth(
            NavColumn,
            compact ? 56 : 220,
            animate,
            onCompleted: () => SettleNavItems(settledCompact));
    }

    private void SettleNavItems(bool compact)
    {
        if (_isCompactNav != compact) return;

        var alignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        var padding = compact ? new Thickness(0) : new Thickness(12, 0, 12, 0);
        foreach (var item in NavList.Items)
            ApplySettledNavItem(item, alignment, padding);
        foreach (var item in BottomNavList.Items)
            ApplySettledNavItem(item, alignment, padding);
    }

    private static void ApplySettledNavItem(object item, HorizontalAlignment alignment, Thickness padding)
    {
        if (item is not ListBoxItem navItem) return;
        navItem.BeginAnimation(Control.PaddingProperty, null);
        navItem.HorizontalContentAlignment = alignment;
        navItem.Padding = padding;
    }

    // ---- System Tray & WindowChrome Maximized Bounds ----

    /// <summary>确保窗口句柄存在并挂上消息钩子（托盘回调、剪贴板监听、最大化边界共用）。</summary>
    private IntPtr EnsureMessageHook()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        if (_hwndSource is null)
        {
            _hwndSource = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WindowMessageHook);
        }
        return hwnd;
    }

    /// <summary>Create the system-tray icon (Win32, no WinForms dependency).</summary>
    private void SetUpTrayIcon()
    {
        try
        {
            var hwnd = EnsureMessageHook();
            var iconPath = ExtractAppIcon();

            _trayIcon = new TrayIcon(hwnd, iconPath);
            _trayIcon.ShowRequested += ShowMainWindow;
            _trayIcon.UploadsRequested += ShowUploadProgress;
            _trayIcon.ExitRequested += ReallyExit;

            if (!_trayIcon.IsAvailable)
            {
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }
        catch
        {
            _trayIcon = null;
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == TrayIcon.TrayCallbackMessage)
        {
            _trayIcon?.HandleCallback(lParam);
            handled = true;
        }
        else if (_clipboardSync is not null && _clipboardSync.HandleMessage(msg))
        {
            handled = true;
        }
        else if (msg == 0x0024) // WM_GETMINMAXINFO: align maximized bounds to the monitor work area
        {
            handled = AdjustMaximizedRect(lParam);
        }
        return IntPtr.Zero;
    }

    private bool AdjustMaximizedRect(IntPtr lParam)
    {
        try
        {
            var monitor = MonitorFromWindow(_hwndSource?.Handle ?? IntPtr.Zero, 0x00000002 /* MONITOR_DEFAULTTONEAREST */);
            if (monitor == IntPtr.Zero) return false;

            var mi = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref mi)) return false;

            // ptMaxPosition is relative to the monitor's own top-left corner (works on multi-monitor setups).
            int maxWidth = mi.rcWork.Right - mi.rcWork.Left;
            int maxHeight = mi.rcWork.Bottom - mi.rcWork.Top;
            int posX = mi.rcWork.Left - mi.rcMonitor.Left;
            int posY = mi.rcWork.Top - mi.rcMonitor.Top;

            System.Runtime.InteropServices.Marshal.WriteInt32(lParam, 8, maxWidth);
            System.Runtime.InteropServices.Marshal.WriteInt32(lParam, 12, maxHeight);
            System.Runtime.InteropServices.Marshal.WriteInt32(lParam, 16, posX);
            System.Runtime.InteropServices.Marshal.WriteInt32(lParam, 20, posY);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private static string? ExtractAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            using var stream = Application.GetResourceStream(uri)?.Stream;
            if (stream is null) return null;

            var path = Path.Combine(Path.GetTempPath(), "startupmanager-tray.ico");
            using var fs = File.Create(path);
            stream.CopyTo(fs);
            return path;
        }
        catch { return null; }
    }

    private void ShowMainWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ReallyExit()
    {
        _reallyExiting = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
        Application.Current.Shutdown();
    }

    // ---- Queue FileSystemWatcher ----

    private void SetUpQueueWatcher()
    {
        try
        {
            var file = QueueManager.StoreFilePath;
            var dir = Path.GetDirectoryName(file);
            if (string.IsNullOrEmpty(dir)) return;

            Directory.CreateDirectory(dir);

            _queueReloadTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };
            _queueReloadTimer.Tick += (_, _) => ReloadQueuesFromDisk();
            _queueReloadTimer.Stop();

            _queueWatcher = new FileSystemWatcher(dir, Path.GetFileName(file))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
                               | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onChanged = (_, _) => ScheduleQueueReload();
            _queueWatcher.Changed += onChanged;
            _queueWatcher.Created += onChanged;
            _queueWatcher.Renamed += (_, _) => ScheduleQueueReload();
        }
        catch { /* convenience watcher */ }
    }

    private void ScheduleQueueReload()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _queueReloadTimer?.Stop();
            _queueReloadTimer?.Start();
        }));
    }

    private void ReloadQueuesFromDisk()
    {
        _queueReloadTimer?.Stop();
        try
        {
            _vm.ReloadQueues(silent: false);
        }
        catch { /* retry on next event */ }
    }

    private void OnReloadQueues(object sender, RoutedEventArgs e) => ReloadQueuesFromDisk();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyExiting && _trayIcon is not null)
        {
            e.Cancel = true;
            Hide();
            try
            {
                _trayIcon.ShowBalloon("启动项管理器", "已最小化到系统托盘，双击图标可恢复窗口。");
            }
            catch { }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _queueWatcher?.Dispose();
        _queueWatcher = null;
        _queueReloadTimer?.Stop();
        _clipboardSync?.Dispose();
        _clipboardSync = null;
        DisposeHanamiClient();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _hwndSource?.RemoveHook(WindowMessageHook);
        _hwndSource = null;
        base.OnClosed(e);
    }

    // ---- Startup Entries DataGrid ----

    private void ApplySortIndicator()
    {
        foreach (var col in Grid.Columns)
            col.SortDirection = col.SortMemberPath == _vm.SortColumn
                ? _vm.SortDir
                : (System.ComponentModel.ListSortDirection?)null;
    }

    private void Grid_OnSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var prop = e.Column.SortMemberPath;
        if (_vm.SortColumn == prop)
            _vm.SortDir = _vm.SortDir == System.ComponentModel.ListSortDirection.Ascending
                ? System.ComponentModel.ListSortDirection.Descending
                : System.ComponentModel.ListSortDirection.Ascending;
        else
        {
            _vm.SortColumn = prop;
            _vm.SortDir = System.ComponentModel.ListSortDirection.Ascending;
        }
        ApplySortIndicator();
    }

    private StartupEntry? Selected => StartupPage.Visibility == Visibility.Visible
        ? Grid.SelectedItem as StartupEntry
        : DelayGrid.SelectedItem as StartupEntry;

    private IReadOnlyList<StartupEntry> SelectedEntries
    {
        get
        {
            if (StartupPage.Visibility == Visibility.Visible)
            {
                var list = Grid.SelectedItems.Cast<StartupEntry>().ToList();
                if (list.Count == 0 && Grid.SelectedItem is StartupEntry one)
                    list.Add(one);
                return list;
            }

            return DelayGrid.SelectedItem is StartupEntry delayed
                ? new[] { delayed }
                : Array.Empty<StartupEntry>();
        }
    }

    // ---- Recorded MCP Servers Page ----

    private void McpServerList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        => ShowMcpDetail(_vm.SelectedMcpServer);

    private void ShowMcpDetail(McpServerEntry? entry)
    {
        if (entry is null)
        {
            McpEditorTitle.Text = "MCP 服务记录";
            McpDescText.Text = "请在左侧选择或新建一条 MCP 服务记录。";
            McpCommandText.Text = "—";
            McpConfigBox.Text = "";
            return;
        }

        McpEditorTitle.Text = entry.Name;
        McpDescText.Text = string.IsNullOrWhiteSpace(entry.Description) ? "（无描述）" : entry.Description;
        McpCommandText.Text = string.IsNullOrWhiteSpace(entry.Command) ? "（未填写）" : entry.Command;
        McpConfigBox.Text = entry.ConfigJson;
    }

    private void McpListMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var hasSelection = _vm.SelectedMcpServer is not null;
        McpEditMenuItem.IsEnabled = hasSelection;
        McpCopyMenuItem.IsEnabled = hasSelection;
        McpDeleteMenuItem.IsEnabled = hasSelection;
    }

    private void OnAddMcpServer(object sender, RoutedEventArgs e)
    {
        var dlg = new EditMcpServerWindow { Owner = this };
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
        {
            if (dlg.ShowDialog() != true) return;
        }

        var error = _vm.AddMcpServer(dlg.ServerName, dlg.Description, dlg.Command, dlg.ConfigJson);
        if (error is not null)
        {
            AppDialog.Warning("保存失败", error, owner: this);
            return;
        }

        McpServerList.SelectedItem = _vm.SelectedMcpServer;
        ShowMcpDetail(_vm.SelectedMcpServer);
    }

    private void OnEditMcpServer(object sender, RoutedEventArgs e)
    {
        var selected = _vm.SelectedMcpServer;
        if (selected is null) return;

        var dlg = new EditMcpServerWindow(selected) { Owner = this };
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
        {
            if (dlg.ShowDialog() != true) return;
        }

        var error = _vm.SaveMcpServer(selected, dlg.ServerName, dlg.Description, dlg.Command, dlg.ConfigJson);
        if (error is not null)
        {
            AppDialog.Warning("保存失败", error, owner: this);
            return;
        }

        ShowMcpDetail(selected);
    }

    private void OnRemoveMcpServer(object sender, RoutedEventArgs e)
    {
        var selected = _vm.SelectedMcpServer;
        if (selected is null) return;

        if (!AppDialog.ConfirmDanger(
                "删除记录",
                $"确定删除 MCP 服务记录「{selected.Name}」吗？此操作无法撤销。",
                primaryText: "删除",
                owner: this))
            return;

        _vm.RemoveMcpServer(selected);
        ShowMcpDetail(_vm.SelectedMcpServer);
    }

    private void OnCopyMcpConfig(object sender, RoutedEventArgs e)
    {
        var selected = _vm.SelectedMcpServer;
        var text = selected?.ConfigJson;
        if (string.IsNullOrWhiteSpace(text) && selected is not null)
            text = new McpServerEntry { Name = selected.Name, Command = selected.Command }
                .BuildConfigFromCommand();

        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            Clipboard.SetText(text);
            McpHint.Text = "配置已复制到剪贴板。";
        }
        catch (Exception ex)
        {
            AppDialog.Warning("复制失败", ex.Message, owner: this);
        }
    }

    // ---- Startup Toolbar Handlers ----

    private void OnRefresh(object sender, RoutedEventArgs e) => _vm.Refresh();

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        _vm.FilterText = "";
        SearchBox.Focus();
    }

    private void SearchBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        _vm.FilterText = "";
        e.Handled = true;
    }

    private void OnToggleFilter(object sender, RoutedEventArgs e)
        => FilterPopup.IsOpen = !FilterPopup.IsOpen;

    private void OnClearFilters(object sender, RoutedEventArgs e)
    {
        _vm.ClearFilters();
        FilterPopup.IsOpen = false;
    }

    private void OnOpenStartupMoreMenu(object sender, RoutedEventArgs e)
    {
        if (StartupMoreBtn.ContextMenu is { } menu)
        {
            menu.PlacementTarget = StartupMoreBtn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void OnExit(object sender, RoutedEventArgs e) => ReallyExit();

    private void OnAbout(object sender, RoutedEventArgs e)
    {
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
            new AboutWindow { Owner = this }.ShowDialog();
    }

    private void OnShowMcp(object sender, RoutedEventArgs e)
    {
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
            new McpWindow { Owner = this }.ShowDialog();
    }

    // ---- Title Bar Buttons ----

    private void OnMinimize(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnRequestClose(object sender, RoutedEventArgs e)
        => Close();

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (MaxGlyph is null || RestoreGlyph is null) return;
        var max = WindowState == WindowState.Maximized;
        MaxGlyph.Visibility = max ? Visibility.Collapsed : Visibility.Visible;
        RestoreGlyph.Visibility = max ? Visibility.Visible : Visibility.Collapsed;
        MaxBtn.ToolTip = max ? "向下还原" : "最大化";
        System.Windows.Automation.AutomationProperties.SetName(MaxBtn, max ? "向下还原" : "最大化");
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StartupManager");
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppDialog.Warning("无法打开目录", ex.Message, owner: this);
        }
    }

    // ---- 花见（Hanami）上传 ----

    private void LoadHanamiSettings()
    {
        _hanamiSettings = HanamiSettingsStore.Load();
        _persistedSession = _hanamiSettings.SessionCookie;

        HanamiUrlBox.Text = _hanamiSettings.BaseUrl;
        HanamiPasswordBox.Password = _hanamiSettings.Password;
        HanamiDeviceBox.Text = _hanamiSettings.DeviceName;
        HanamiMinLengthBox.Text = _hanamiSettings.MinClipboardLength.ToString();
        HanamiClipboardToggle.IsChecked = _hanamiSettings.ClipboardSyncEnabled;

        UpdateExplorerMenuButton();
        ApplyClipboardSyncSettings();
        UpdateHanamiStatus(_hanamiSettings.IsConfigured
            ? $"当前服务器：{_hanamiSettings.BaseUrl}"
            : "尚未配置服务器地址，右键上传与剪贴板同步不可用。");
    }

    /// <summary>在窗口消息钩子上注册剪贴板监听（窗口隐藏到托盘时依然有效）。</summary>
    private void SetUpClipboardSync()
    {
        try
        {
            _clipboardSync = new ClipboardSync(EnsureMessageHook())
            {
                Upload = UploadClipboardToHanamiAsync,
            };
            ApplyClipboardSyncSettings();
        }
        catch
        {
            _clipboardSync = null;
        }
    }

    private void ApplyClipboardSyncSettings()
    {
        if (_clipboardSync is null) return;
        _clipboardSync.MinLength = _hanamiSettings.MinClipboardLength;
        _clipboardSync.Enabled = _hanamiSettings.ClipboardSyncEnabled && _hanamiSettings.IsConfigured;
    }

    private HanamiClient GetHanamiClient() => _hanamiClient ??= new HanamiClient(_hanamiSettings);

    private void DisposeHanamiClient()
    {
        _hanamiClient?.Dispose();
        _hanamiClient = null;
    }

    /// <summary>把登录得到的会话写回配置，避免每次上传都重新登录。</summary>
    private void PersistHanamiSession()
    {
        if (_hanamiSettings.SessionCookie == _persistedSession) return;
        try
        {
            HanamiSettingsStore.Save(_hanamiSettings);
            _persistedSession = _hanamiSettings.SessionCookie;
        }
        catch
        {
            // 会话缓存失败不影响本次上传结果。
        }
    }

    private void UpdateHanamiStatus(string text)
    {
        if (SettingsHanamiStatusText is not null)
            SettingsHanamiStatusText.Text = text;
    }

    /// <summary>打开（或激活）上传进度窗口；记录本身常驻，关掉窗口后进度不丢。</summary>
    private void ShowUploadProgress()
    {
        if (_uploadProgressWindow is { IsLoaded: true })
        {
            _uploadProgressWindow.Activate();
            return;
        }

        var window = new UploadProgressWindow(_uploadTracker);
        if (IsVisible) window.Owner = this;
        window.Closed += (_, _) => _uploadProgressWindow = null;
        _uploadProgressWindow = window;
        window.Show();
        window.Activate();
    }

    private void OnShowUploadProgress(object sender, RoutedEventArgs e) => ShowUploadProgress();

    private void UpdateExplorerMenuButton()
    {
        if (HanamiMenuButton is null) return;
        HanamiMenuButton.Content = ExplorerMenuInstaller.IsInstalled ? "移除右键菜单" : "添加右键菜单";
    }

    private void OnToggleExplorerMenu(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ExplorerMenuInstaller.IsInstalled)
            {
                ExplorerMenuInstaller.Uninstall();
                UpdateHanamiStatus("已移除资源管理器右键菜单。");
            }
            else
            {
                ExplorerMenuInstaller.Install();
                UpdateHanamiStatus("已添加：Windows 11 右键「共享对象」中可见，旧版菜单在「显示更多选项」里。");
            }
            UpdateExplorerMenuButton();
        }
        catch (Exception ex)
        {
            AppDialog.Warning("操作失败", ex.Message, owner: this);
        }
    }

    private void OnSaveHanamiSettings(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(HanamiMinLengthBox.Text.Trim(), out var minLength) || minLength < 1 || minLength > 1000)
        {
            UpdateHanamiStatus("最短长度需要是 1–1000 之间的整数。");
            return;
        }

        // 允许清空地址来停用上传；填了地址就校验格式。
        if (HanamiUrlBox.Text.Trim().Length > 0 && !TryValidateHanamiUrl(HanamiUrlBox.Text, out var error))
        {
            UpdateHanamiStatus(error);
            return;
        }

        _hanamiSettings = ReadHanamiInputs(minLength);
        try
        {
            HanamiSettingsStore.Save(_hanamiSettings);
            _persistedSession = _hanamiSettings.SessionCookie;
        }
        catch (Exception ex)
        {
            AppDialog.Warning("保存失败", ex.Message, owner: this);
            return;
        }

        DisposeHanamiClient();
        ApplyClipboardSyncSettings();
        UpdateHanamiStatus(!_hanamiSettings.IsConfigured
            ? "设置已保存：未填写服务器地址，右键上传与剪贴板同步已停用。"
            : _hanamiSettings.ClipboardSyncEnabled
                ? "设置已保存，剪贴板同步已开启。"
                : "设置已保存。");
    }

    private async void OnTestHanamiConnection(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(HanamiMinLengthBox.Text.Trim(), out var minLength) || minLength < 1 || minLength > 1000)
            minLength = _hanamiSettings.MinClipboardLength;

        UpdateHanamiStatus("正在连接花见服务…");
        try
        {
            using var client = new HanamiClient(ReadHanamiInputs(minLength));
            var result = await client.TestConnectionAsync();
            UpdateHanamiStatus($"{result}（{client.BaseUrl}）");
        }
        catch (Exception ex)
        {
            UpdateHanamiStatus(ex.Message);
        }
    }

    /// <summary>读取设置页当前输入（不落盘）。</summary>
    private HanamiSettings ReadHanamiInputs(int minLength) => new()
    {
        BaseUrl = HanamiUrlBox.Text.Trim(),
        Password = HanamiPasswordBox.Password,
        DeviceName = HanamiDeviceBox.Text.Trim(),
        ClipboardSyncEnabled = HanamiClipboardToggle.IsChecked == true,
        MinClipboardLength = minLength,
        SessionCookie = _hanamiSettings.SessionCookie,
    };

    private static bool TryValidateHanamiUrl(string raw, out string error)
    {
        try
        {
            HanamiClient.ResolveBaseUri(raw);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>剪贴板监听回调：把复制的文本同步到花见。</summary>
    private async Task UploadClipboardToHanamiAsync(string text)
    {
        var bytes = Encoding.UTF8.GetByteCount(text);
        var preview = text.Length > 40 ? text[..40].ReplaceLineEndings(" ") + "…" : text;
        var task = _uploadTracker.Begin("剪贴板：" + preview, bytes);
        try
        {
            var progress = new Progress<HanamiUploadProgress>(p => task.Report(p.BytesSent, p.TotalBytes));
            var summary = await GetHanamiClient().UploadClipboardAsync(text, progress);
            PersistHanamiSession();
            task.Complete(summary);
            _vm.Status = summary + "。";
            UpdateHanamiStatus($"{summary} · {DateTime.Now:HH:mm:ss}");
        }
        catch (Exception ex)
        {
            task.Fail(ex.Message);
            _vm.Status = "剪贴板上传失败：" + ex.Message;
            UpdateHanamiStatus("剪贴板上传失败：" + ex.Message);
            _trayIcon?.ShowBalloon("花见剪贴板同步失败", ex.Message);
            throw; // 让 ClipboardSync 允许下次复制同一内容时重试
        }
    }

    /// <summary>启动项列表右键「上传到花见」：上传选中项对应的可执行文件。</summary>
    private async void OnUploadToHanami(object sender, RoutedEventArgs e)
    {
        var files = SelectedEntries
            .Select(x => x.FilePath)
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (files.Count == 0)
        {
            _vm.Status = "所选启动项没有可上传的文件。";
            return;
        }

        if (!_hanamiSettings.IsConfigured)
        {
            AppDialog.Info("上传到花见", "请先在「设置 → 花见上传」中填写服务器地址并保存。", owner: this);
            return;
        }

        _vm.IsBusy = true;
        var uploaded = 0;
        var errors = new List<string>();
        ShowUploadProgress(); // 手动上传时顺带打开进度窗口
        try
        {
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                var task = _uploadTracker.Begin(name, new FileInfo(file).Length);
                _vm.Status = $"正在上传 {name}…";
                try
                {
                    var progress = new Progress<HanamiUploadProgress>(p => task.Report(p.BytesSent, p.TotalBytes));
                    await GetHanamiClient().UploadFileAsync(file, progress);
                    task.Complete();
                    uploaded++;
                }
                catch (Exception ex)
                {
                    task.Fail(ex.Message);
                    errors.Add($"{name}：{ex.Message}");
                }
            }
            PersistHanamiSession();
        }
        finally
        {
            _vm.IsBusy = false;
        }

        if (errors.Count > 0)
        {
            _vm.Status = $"上传完成 {uploaded} 个，失败 {errors.Count} 个。";
            AppDialog.Warning("上传到花见（部分失败）", $"成功 {uploaded} 个，失败 {errors.Count} 个。",
                detail: string.Join("\n", errors), owner: this);
            return;
        }

        _vm.Status = $"已上传 {uploaded} 个文件到花见。";
        AppDialog.Success("上传到花见",
            uploaded == 1 ? $"已上传 “{Path.GetFileName(files[0])}”。" : $"已上传 {uploaded} 个文件。",
            owner: this);
    }

    // ---- Startup Grid Context Menu & Actions ----

    private void Grid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not DataGridRow)
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);

        if (dep is not DataGridRow row) return;
        if (row.IsSelected) return;

        Grid.SelectedItems.Clear();
        row.IsSelected = true;
    }

    private void GridMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var entries = SelectedEntries;
        var readOnly = entries.Count == 0 || entries.Any(x => x.IsReadOnly);

        EnableMenuItem.IsEnabled = !readOnly && entries.Any(x => !x.Enabled);
        DisableMenuItem.IsEnabled = !readOnly && entries.Any(x => x.Enabled);
        RemoveMenuItem.IsEnabled = !readOnly;
        UploadToHanamiMenuItem.IsEnabled = entries.Any(x => !string.IsNullOrWhiteSpace(x.FilePath));

        var first = entries.FirstOrDefault();
        var systemTool = entries.Count == 1 && first is not null &&
                         (first.Location is EntryLocation.ScheduledTask or EntryLocation.Service);
        SystemToolMenuItem.Visibility = systemTool ? Visibility.Visible : Visibility.Collapsed;
        SystemToolMenuItem.Header = first?.Location == EntryLocation.ScheduledTask
            ? "打开任务计划程序"
            : "打开服务管理器";
    }

    private void DelayGridMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var hasSelection = DelayGrid.SelectedItem is StartupEntry;
        DelayOpenLocMenuItem.IsEnabled = hasSelection;
        DelayRemoveMenuItem.IsEnabled = hasSelection;
        DelayUploadMenuItem.IsEnabled = DelayGrid.SelectedItem is StartupEntry { FilePath: { Length: > 0 } };
    }

    private void OnEnable(object sender, RoutedEventArgs e)
    {
        var entries = SelectedEntries;
        if (entries.Count == 0) return;

        var targets = entries.Where(x => !x.IsReadOnly && !x.Enabled).ToList();
        if (targets.Count == 0)
        {
            _vm.Status = entries.Any(x => x.IsReadOnly)
                ? "所选包含只读项（服务/计划任务），无法在此修改。"
                : "所选启动项已是启用状态。";
            return;
        }

        _vm.SetEnabled(targets, true);
    }

    private void OnDisable(object sender, RoutedEventArgs e)
    {
        var entries = SelectedEntries;
        if (entries.Count == 0) return;

        var targets = entries.Where(x => !x.IsReadOnly && x.Enabled).ToList();
        if (targets.Count == 0)
        {
            _vm.Status = entries.Any(x => x.IsReadOnly)
                ? "所选包含只读项（服务/计划任务），无法在此修改。"
                : "所选启动项已是禁用状态。";
            return;
        }

        _vm.SetEnabled(targets, false);
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries.Where(x => !x.IsReadOnly).ToList();
        if (targets.Count == 0)
        {
            _vm.Status = "所选启动项均为只读，无法删除。";
            return;
        }

        var message = targets.Count == 1
            ? $"确定要删除启动项 “{targets[0].Name}” 吗？"
            : $"确定要删除选中的 {targets.Count} 个启动项吗？";
        if (AppDialog.ConfirmDanger("确认删除", message, primaryText: "删除", owner: this))
            _vm.Remove(targets);
    }

    private void OnOpenLocation(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        var path = Selected.FilePath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            AppDialog.Info("打开位置", "找不到该启动项对应的可执行文件。", owner: this);
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppDialog.Warning("无法打开", ex.Message, owner: this);
        }
    }

    private void OnOpenSystemTool(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        var tool = Selected.Location switch
        {
            EntryLocation.ScheduledTask => "taskschd.msc",
            EntryLocation.Service => "services.msc",
            _ => null,
        };
        if (tool is null) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = tool,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppDialog.Warning("无法打开系统工具", ex.Message, owner: this);
        }
    }

    private void OnInspectEntry(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;

        var sig = SignatureVerifier.Verify(Selected.FilePath);
        var status = sig.Status switch
        {
            SignatureStatus.Valid => "有效",
            SignatureStatus.Invalid => "无效",
            SignatureStatus.Unsigned => "未检测到嵌入式签名（系统文件可能使用目录签名）",
            _ => "无法验证",
        };

        var delay = StartupImpact.EstimateLogonDelaySeconds(Selected.FilePath);
        var delayText = delay is int seconds ? $"{seconds} 秒" : "未知（进程未运行或无法读取）";

        var detail =
            $"名称：{Selected.Name}\n" +
            $"位置：{Selected.LocationText}\n" +
            $"文件：{Selected.FilePath ?? "（无）"}\n" +
            $"签名：{status}\n" +
            $"发布者：{sig.Publisher ?? "（未知）"}\n" +
            $"本次登录后启动耗时：{delayText}" +
            (string.IsNullOrEmpty(sig.Error) ? "" : $"\n详情：{sig.Error}");

        AppDialog.Info("启动项信息", $"已读取 “{Selected.Name}” 的签名与启动耗时信息：", detail: detail, owner: this);
    }

    private void Grid_OnDoubleClick(object sender, RoutedEventArgs e)
    {
        if (Selected is null) return;
        if (Selected.IsReadOnly)
        {
            _vm.Status = "只读项（服务/计划任务），请使用右键菜单打开系统工具修改。";
            return;
        }
        _vm.Toggle(Selected);
    }

    // ---- Snapshot Export / Restore (native SaveFileDialog / OpenFileDialog preserved) ----

    private void OnExportSnapshot(object sender, RoutedEventArgs e)
    {
        if (_snapshotBusy) return;

        var dlg = new SaveFileDialog
        {
            Title = "导出启动项快照",
            Filter = "启动项快照 (*.json)|*.json",
            FileName = $"startup-snapshot-{DateTime.Now:yyyyMMdd-HHmm}.json",
        };
        if (dlg.ShowDialog(this) != true) return;

        var path = dlg.FileName;
        _snapshotBusy = true;
        _vm.IsBusy = true;
        _vm.Status = "正在导出快照…";
        Task.Run(() =>
        {
            try
            {
                _vm.ExportSnapshot(path);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _snapshotBusy = false;
                    _vm.IsBusy = false;
                    _vm.Status = $"已导出快照：{path}";
                    AppDialog.Success("导出完成", "启动项状态快照已保存。", detail: path, owner: this);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _snapshotBusy = false;
                    _vm.IsBusy = false;
                    AppDialog.Warning("导出失败", ex.Message, owner: this);
                    _vm.Status = "导出快照失败";
                }));
            }
        });
    }

    private void OnRestoreSnapshot(object sender, RoutedEventArgs e)
    {
        if (_snapshotBusy) return;

        var dlg = new OpenFileDialog
        {
            Title = "从快照恢复",
            Filter = "启动项快照 (*.json)|*.json|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        if (!AppDialog.Confirm(
                "从快照恢复",
                "恢复只会修改仍然存在的启动项状态，不会重建已删除的项。\n确定继续吗？",
                primaryText: "继续恢复",
                owner: this))
            return;

        var path = dlg.FileName;
        _snapshotBusy = true;
        _vm.IsBusy = true;
        _vm.Status = "正在恢复快照…";
        Task.Run(() =>
        {
            try
            {
                var result = _vm.RestoreSnapshot(path);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _snapshotBusy = false;
                    _vm.Refresh();
                    var summary = $"共 {result.Total} 项，变更 {result.Changed}，未变 {result.Unchanged}，" +
                                  $"缺失 {result.Missing}，失败 {result.Failed}。";
                    var errDetail = result.Errors.Count > 0
                        ? string.Join("\n", result.Errors.Take(8))
                        : null;

                    if (result.Failed > 0)
                        AppDialog.Warning("恢复完成（含失败项）", summary, detail: errDetail, owner: this);
                    else
                        AppDialog.Success("恢复完成", summary, detail: errDetail, owner: this);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _snapshotBusy = false;
                    _vm.IsBusy = false;
                    AppDialog.Error("恢复失败", ex.Message, owner: this);
                    _vm.Status = "恢复快照失败";
                }));
            }
        });
    }

    // ---- Keyboard Shortcuts ----

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (StartupPage.Visibility != Visibility.Visible)
                SelectPageForPreview("Startup");
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F5 && !_vm.IsBusy)
        {
            _vm.Refresh();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete &&
            StartupPage.Visibility == Visibility.Visible &&
            Keyboard.FocusedElement is not TextBox &&
            Grid.SelectedItems.Count > 0)
        {
            OnRemove(this, e);
            e.Handled = true;
        }
    }

    // ---- Add & Delayed Startup ----

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var dlg = new AddWindow(_vm.Locations.ToList()) { Owner = this };
        bool? ok;
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
            ok = dlg.ShowDialog();

        if (ok == true)
        {
            if (!Enum.TryParse<EntryLocation>(dlg.Location, out var loc))
            {
                AppDialog.Warning("添加失败", "无效的启动位置。", owner: this);
                return;
            }
            _vm.Add(dlg.Name, dlg.Command, loc, dlg.Enabled);
        }
    }

    private void OnAddDelayed(object sender, RoutedEventArgs e)
    {
        var dlg = new AddWindow(_vm.Locations.ToList(),
            fixedLocation: nameof(EntryLocation.Delayed), showDelay: true) { Owner = this };
        bool? ok;
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
            ok = dlg.ShowDialog();

        if (ok == true)
        {
            try
            {
                _vm.AddDelayed(dlg.Name, dlg.Command, dlg.Enabled, dlg.DelaySeconds);
            }
            catch (Exception ex)
            {
                AppDialog.Warning("添加失败", ex.Message, owner: this);
            }
        }
    }

    private void OnToggleDelayedSelfStarter(object sender, RoutedEventArgs e)
        => _vm.ToggleDelayedSelfStarter();

    private void OnLaunchDelayedNow(object sender, RoutedEventArgs e) => _vm.LaunchDelayedNow();

    private void DelayGrid_OnCellEdit(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Row.Item is StartupEntry entry)
            _vm.SaveDelayed(entry);
    }

    // ---- Execution Queue Handlers ----

    private void QueueListMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var hasSelection = _vm.SelectedQueue is not null;
        QueueRenameMenuItem.IsEnabled = hasSelection;
        QueueDeleteMenuItem.IsEnabled = hasSelection;
    }

    private void QueueGridMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var idx = QueueGrid.SelectedIndex;
        var hasSelection = idx >= 0 && QueueGrid.SelectedItem is QueueItem;
        QueueItemEditMenuItem.IsEnabled = hasSelection;
        QueueItemRemoveMenuItem.IsEnabled = hasSelection;
        QueueItemUpMenuItem.IsEnabled = hasSelection && idx > 0;
        QueueItemDownMenuItem.IsEnabled = hasSelection && idx < QueueGrid.Items.Count - 1;
    }

    private void OnAddQueue(object sender, RoutedEventArgs e)
    {
        var input = AppDialog.Prompt("新建队列", "请输入新执行队列的名称：", placeholder: "例如：工作环境", owner: this);
        if (string.IsNullOrWhiteSpace(input)) return;
        _vm.AddQueue(input.Trim());
    }

    private void OnRemoveQueue(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedQueue is null)
        {
            AppDialog.Info("提示", "请先在左侧选择一个队列。", owner: this);
            return;
        }
        if (AppDialog.ConfirmDanger(
                "确认删除",
                $"确定删除队列 “{_vm.SelectedQueue.Name}” 吗？队列内的配置将被移除。",
                primaryText: "删除",
                owner: this))
            _vm.RemoveQueue(_vm.SelectedQueue.Id);
    }

    private void OnEditQueue(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedQueue is null)
        {
            AppDialog.Info("提示", "请先在左侧选择一个队列。", owner: this);
            return;
        }

        var current = _vm.SelectedQueue.Name;
        var input = AppDialog.Prompt("重命名队列", "请输入新的队列名称：", placeholder: "队列名称", initialText: current, owner: this);
        if (string.IsNullOrWhiteSpace(input)) return;

        var name = input.Trim();
        if (name == current) return;
        _vm.RenameQueue(_vm.SelectedQueue.Id, name);
    }

    private void OnStartQueue(object sender, RoutedEventArgs e) => _vm.StartSelectedQueue();

    private void OnAddQueueItem(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedQueue is null)
        {
            AppDialog.Info("提示", "请先新建并选择一个队列。", owner: this);
            return;
        }

        var dlg = new EditQueueItemWindow(isNew: true) { Owner = this };
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
        {
            if (dlg.ShowDialog() != true) return;
        }

        try
        {
            _vm.AddQueueItem(_vm.SelectedQueue.Id, dlg.ItemName, dlg.Command,
                dlg.Enabled, dlg.DelaySeconds);
        }
        catch (Exception ex)
        {
            AppDialog.Warning("添加失败", ex.Message, owner: this);
        }
    }

    private void OnRemoveQueueItem(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is not QueueItem item) return;
        if (_vm.SelectedQueue is null) return;
        if (AppDialog.ConfirmDanger(
                "确认删除",
                $"确定从队列中删除 “{item.Name}” 吗？",
                primaryText: "删除",
                owner: this))
            _vm.RemoveQueueItem(_vm.SelectedQueue.Id, item.Name);
    }

    private void QueueGrid_OnCellEdit(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Row.Item is QueueItem item)
            _vm.SaveQueueItem(item);
    }

    // ---- Queue Item Drag & Drop Reordering ----

    private Point _dragStart;
    private int _dragFromIndex = -1;

    private void QueueGrid_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragFromIndex = -1;

        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not DataGridRow)
        {
            if (dep is System.Windows.Controls.Primitives.ButtonBase or TextBox)
                return;
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        }

        if (dep is DataGridRow row)
            _dragFromIndex = QueueGrid.Items.IndexOf(row.Item);
    }

    private void QueueGrid_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (_dragFromIndex < 0 || _dragFromIndex >= QueueGrid.Items.Count) return;

        var delta = e.GetPosition(null) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        if (QueueGrid.Items[_dragFromIndex] is not QueueItem item) return;

        DragDrop.DoDragDrop(QueueGrid,
            new DataObject(typeof(QueueItem), item),
            DragDropEffects.Move);
        _dragFromIndex = -1;
    }

    private void QueueGrid_OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(QueueItem))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void QueueGrid_OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(QueueItem))) return;
        if (e.Data.GetData(typeof(QueueItem)) is not QueueItem dragged) return;

        var from = QueueGrid.Items.IndexOf(dragged);
        if (from < 0) return;

        var targetRow = FindRow(e.OriginalSource as DependencyObject);
        var to = targetRow is null ? QueueGrid.Items.Count - 1 : QueueGrid.Items.IndexOf(targetRow.Item);
        if (to < 0) return;

        _vm.MoveQueueItem(from, to);
        QueueGrid.SelectedIndex = to;
        e.Handled = true;
    }

    private static DataGridRow? FindRow(DependencyObject? dep)
    {
        while (dep is not null and not DataGridRow)
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        return dep as DataGridRow;
    }

    private void OnQueueItemMoveUp(object sender, RoutedEventArgs e) => MoveSelectedQueueItem(-1);
    private void OnQueueItemMoveDown(object sender, RoutedEventArgs e) => MoveSelectedQueueItem(+1);

    private void OnEditQueueItem(object sender, RoutedEventArgs e)
    {
        if (QueueGrid.SelectedItem is not QueueItem item)
        {
            AppDialog.Info("提示", "请先在队列中选中一项。", owner: this);
            return;
        }

        var dlg = new EditQueueItemWindow(item) { Owner = this };
        using (WindowBackdropHelper.ShowOwnerDimOverlay(this))
        {
            if (dlg.ShowDialog() != true) return;
        }

        var error = _vm.EditQueueItem(item, dlg.ItemName, dlg.Command,
            dlg.DelaySeconds, dlg.Enabled);
        if (error is not null)
        {
            AppDialog.Warning("修改失败", error, owner: this);
            return;
        }

        QueueGrid.Items.Refresh();
    }

    private void MoveSelectedQueueItem(int offset)
    {
        if (QueueGrid.SelectedItem is not QueueItem) return;

        var from = QueueGrid.SelectedIndex;
        if (from < 0) return;

        var to = from + offset;
        if (to < 0 || to >= QueueGrid.Items.Count) return;

        _vm.MoveQueueItem(from, to);
        QueueGrid.SelectedIndex = to;
    }
}
