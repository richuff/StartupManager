using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StartupManager.Core;
using StartupManager.Core.Hanami;
using StartupManager.Core.Models;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

public partial class App : System.Windows.Application
{
    /// <summary>Session-wide ownership so only one GUI process is ever alive.
    /// A second launch signals <see cref="_activation"/> and quits instead of opening a window.</summary>
    private const string SingleInstanceName = @"Local\StartupManager.Gui.SingleInstance";
    private const string ActivateName = @"Local\StartupManager.Gui.Activate";

    private static Mutex? _singleInstance;
    private static EventWaitHandle? _activation;
    private static System.Windows.Threading.DispatcherTimer? _activationTimer;

    private static System.Windows.Media.ImageSource? _appIcon;

    /// <summary>The app icon decoded once at startup; used for window icons and the top bar.</summary>
    public static System.Windows.Media.ImageSource? AppIcon => _appIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 管理员子进程：只执行一次启用/禁用，不创建主窗口，也不参与单实例检查。
        if (e.Args.Length >= 1 && ElevationHelper.IsApplyCommand(e.Args[0]))
        {
            Environment.Exit(ElevationHelper.Apply(e.Args));
            return;
        }

        // Sync Windows system accent color (fallback #0067C0) into DynamicResource tokens.
        AccentColorHelper.Initialize();

        // Apply the branded icon to every window, including dialogs and prompts.
        _appIcon = LoadAppIcon();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnAnyWindowLoaded));

        // Headless delayed launcher (injected as a Run entry) must not show a window.
        if (e.Args.Length >= 1 && e.Args[0] == "--delayed-launch")
        {
            StartupService.RunDelayedLauncher();
            Shutdown();
            return;
        }

        // Identity diagnostic: write token facts to a file and exit, so the GUI's
        // identity can be compared with the MCP server's without a debugger.
        // (WinExe has no console, so output goes to a file.)
        if (e.Args.Any(a => a.Equals("--whoami", StringComparison.OrdinalIgnoreCase)))
        {
            var outPath = e.Args.Length >= 2 && !e.Args[1].StartsWith("--", StringComparison.Ordinal)
                ? e.Args[1]
                : System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "startupmanager-whoami-gui.txt");
            try
            {
                System.IO.File.WriteAllText(outPath,
                    StartupManager.Core.ProcessIdentity.Describe("GUI"));
            }
            catch { /* nothing we can do headlessly */ }

            // Shutdown() is asynchronous and StartupUri would still create the main
            // window; exit hard so the diagnostic runs without flashing a UI.
            Environment.Exit(0);
            return;
        }

        // Regenerate the app icon (developer utility).
        if (e.Args.Length >= 2 && e.Args[0] == "--make-icon")
        {
            var preview = e.Args.Length >= 3 ? e.Args[2] : null;
            IconFactory.Generate(e.Args[1], preview);
            Current.Shutdown(0);
            return;
        }

        // Off-screen render-to-PNG preview (used to validate styling without a desktop session).
        if (e.Args.Length >= 2 && e.Args[0] == "--render-preview")
        {
            try
            {
                var target = e.Args.Length >= 3 ? e.Args[2] : "Startup";
                RenderPreview(e.Args[1], target);
                Environment.Exit(0);
                return;
            }
            catch (Exception ex)
            {
                System.IO.File.WriteAllText(e.Args[1] + ".err.txt", ex.ToString());
                Environment.Exit(1);
                return;
            }
        }

        // Batch UI smoke-check + preview suite (renders main pages & dialogs, validates real HWND/DWM).
        if (e.Args.Length >= 2 && e.Args[0] == "--smoke-check")
        {
            try
            {
                RunSmokeCheck(e.Args[1]);
                Environment.Exit(0);
                return;
            }
            catch (Exception ex)
            {
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(e.Args[1], "smoke-error.txt"), ex.ToString());
                Environment.Exit(1);
                return;
            }
        }

        // 资源管理器右键「上传到花见」：无界面执行一次上传后退出。
        // 必须放在单实例检查之前，否则第二个进程只会把已有窗口叫到前台，上传不会被执行。
        if (e.Args.Length >= 1 && TryGetUploadTarget(e.Args, out var uploadTarget))
        {
            Environment.Exit(UploadFileHeadless(uploadTarget));
            return;
        }

        // Interactive GUI path: only one alive process per session is allowed.
        // A second launch pings the owner and quits instead of opening another window.
        if (!ClaimSingleInstance())
        {
            SignalActivation();
            // Shutdown() is asynchronous and StartupUri would still flash the main
            // window; exit hard so the second launch disappears without a UI.
            Environment.Exit(0);
            return;
        }
        StartActivationWatch();

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AccentColorHelper.Shutdown();
        base.OnExit(e);
    }

    /// <summary>
    /// 判断这次启动是不是「上传到花见」。两种入口都兼容：
    /// 旧版右键菜单传 <c>--upload-file "&lt;路径&gt;"</c>；
    /// Win11「共享对象（发送到）」直接以文件路径作为唯一参数。
    /// </summary>
    private static bool TryGetUploadTarget(string[] args, out string path)
    {
        if (args.Any(a => a.Equals("--upload-file", StringComparison.OrdinalIgnoreCase)))
        {
            // 没有找到文件参数时也走无界面分支，由 UploadFileHeadless 给出明确提示。
            path = args.FirstOrDefault(a =>
                !a.StartsWith("--", StringComparison.Ordinal) && System.IO.File.Exists(a)) ?? "";
            return true;
        }

        if (args.Length == 1 && System.IO.File.Exists(args[0]))
        {
            path = args[0];
            return true;
        }

        path = "";
        return false;
    }

    /// <summary>
    /// 资源管理器右键「上传到花见」的无界面入口。成功时静默退出，
    /// 未配置或失败时用消息框提示（WinExe 没有控制台）。
    /// </summary>
    private static int UploadFileHeadless(string filePath)
    {
        var settings = HanamiSettingsStore.Load();
        if (!settings.IsConfigured)
        {
            MessageBox.Show(
                "尚未配置花见服务器地址。\n请打开启动项管理器，在「设置 → 花见上传」中填写并保存。",
                "上传到花见", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 2;
        }

        try
        {
            using var client = new HanamiClient(settings);
            client.UploadFileAsync(filePath).GetAwaiter().GetResult();

            // 记住会话，后续上传不必重新登录；缓存失败不影响“已上传”的结果。
            try { HanamiSettingsStore.Save(settings); }
            catch { /* 会话缓存失败忽略 */ }

            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"上传到花见失败：\n{ex.Message}", "上传到花见",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
    }

    /// <summary>Take session-wide ownership of the GUI. The <see cref="_singleInstance"/>
    /// mutex stays referenced for the process lifetime so the OS keeps it alive.</summary>
    /// <returns>true only in the process permitted to show the main window.</returns>
    private static bool ClaimSingleInstance()
    {
        _singleInstance = new Mutex(true, SingleInstanceName, out var firstInstance);
        if (!firstInstance) return false;
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
        return true;
    }

    /// <summary>Notify the owning instance to foreground its window. Opens the named
    /// activation event read-only, which exists only if the owner is running.</summary>
    private static void SignalActivation()
    {
        try
        {
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
            signal.Set();
        }
        catch
        {
            // No owner is alive to receive the signal; nothing to do.
        }
    }

    /// <summary>Wake the visible window when another launch signals <see cref="_activation"/>.</summary>
    private static void StartActivationWatch()
    {
        _activationTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _activationTimer.Tick += (_, _) =>
        {
            if (_activation is { } handle && handle.WaitOne(0)) BringOwnerToFront();
        };
        _activationTimer.Start();
    }

    private static void BringOwnerToFront()
    {
        var window = Current.MainWindow;
        if (window is null) return;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
    }

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_appIcon is not null && sender is Window w && w.Icon is null)
            w.Icon = _appIcon;
    }

    /// <summary>Decode the embedded multi-size .ico for use as the window/taskbar icon.</summary>
    private static System.Windows.Media.ImageSource? LoadAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
                uri, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var frame = decoder.Frames
                .OrderByDescending(f => f.PixelWidth)
                .FirstOrDefault();
            if (frame is null) return null;
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null; // icon is cosmetic; never block startup over it
        }
    }

    private static void RenderPreview(string path, string target = "Startup")
    {
        if (string.Equals(target, "DialogConfirm", StringComparison.OrdinalIgnoreCase))
        {
            var dlg = Dialogs.AppDialog.CreateForPreview(new Dialogs.AppDialogOptions
            {
                Kind = Dialogs.AppDialogKind.Confirm,
                Title = "确认删除",
                Message = "确定要删除启动项 “ExampleUpdater” 吗？删除后该程序将不再随 Windows 自动启动。",
                Detail = "位置：当前用户注册表 (HKCU\\...\\Run)\n命令：\"C:\\Program Files\\Example\\updater.exe\" --tray",
                PrimaryText = "删除",
                SecondaryText = "取消",
                IsDanger = true,
            });
            RenderFrameworkElement(dlg, path, 440, 290);
            return;
        }

        if (string.Equals(target, "AddWindow", StringComparison.OrdinalIgnoreCase))
        {
            var add = new AddWindow(Enum.GetNames<EntryLocation>().ToList());
            RenderFrameworkElement(add, path, 540, 440);
            return;
        }

        if (string.Equals(target, "UploadProgress", StringComparison.OrdinalIgnoreCase))
        {
            // 上传进度窗口的离屏预览：三种状态各一条记录。
            var tracker = new UploadTracker();
            var running = tracker.Begin("Example.Setup.exe", 48L * 1024 * 1024);
            running.Report(31L * 1024 * 1024, 48L * 1024 * 1024);
            tracker.Begin("剪贴板：花见长文本示例…", 186 * 1024)
                .Complete("文本较长（186 KB），已作为文件 clipboard-20261215-171015.txt 上传");
            tracker.Begin("backup.zip", 12L * 1024 * 1024)
                .Fail("上传超时，请检查花见服务器地址与网络。");

            var progress = new UploadProgressWindow(tracker);
            RenderFrameworkElement(progress, path, 680, 460);
            return;
        }

        var window = new MainWindow();
        if (window.DataContext is MainWindowViewModel vm)
        {
            // Synchronously populate entries so the off-screen preview reflects real startup rows.
            var svc = new StartupService();
            var entries = svc.GetAllEntries();
            var selfStarter = svc.IsDelayedSelfStarterInstalled();
            var applyMethod = typeof(MainWindowViewModel).GetMethod(
                "ApplyRefresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var versionField = typeof(MainWindowViewModel).GetField(
                "_refreshVersion", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int ver = versionField?.GetValue(vm) is int v ? v : 0;
            applyMethod?.Invoke(vm, new object[] { ver, entries, selfStarter });
        }

        window.SelectPageForPreview(target);
        RenderFrameworkElement(window, path, 1120, 720);

        // Diagnostic: how many entries loaded, and how many icons resolved.
        try
        {
            var vm2 = (MainWindowViewModel)window.DataContext;
            var all = vm2.EntriesView.Cast<StartupEntry>().ToList();
            var total = all.Count;
            var withPath = all.Count(e => !string.IsNullOrEmpty(e.FilePath));
            var iconOk = 0;
            foreach (var e in all)
                if (!string.IsNullOrEmpty(e.FilePath) && ShellIcon.GetSmallIcon(e.FilePath) is not null)
                    iconOk++;
            System.IO.File.WriteAllText(path + ".diag.txt",
                $"target={target} entries={total} withPath={withPath} iconOk={iconOk}\n");
        }
        catch (Exception ex)
        {
            System.IO.File.WriteAllText(path + ".diag.txt", "diag error: " + ex.Message + "\n");
        }
    }

    private static void RunSmokeCheck(string outDir)
    {
        System.IO.Directory.CreateDirectory(outDir);
        var log = new System.Text.StringBuilder();

        // 1. Live HWND + DWM Mica / Rounded Corners / Accent verification on MainWindow
        var main = new MainWindow();
        main.ShowActivated = false;
        main.Left = -20000;
        main.Top = -20000;
        main.Show();

        // Synchronously populate entries so previews reflect real data.
        if (main.DataContext is MainWindowViewModel vm)
        {
            var svc = new StartupService();
            var entries = svc.GetAllEntries();
            var selfStarter = svc.IsDelayedSelfStarterInstalled();
            var applyMethod = typeof(MainWindowViewModel).GetMethod(
                "ApplyRefresh", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var versionField = typeof(MainWindowViewModel).GetField(
                "_refreshVersion", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int ver = versionField?.GetValue(vm) is int v ? v : 0;
            applyMethod?.Invoke(vm, new object[] { ver, entries, selfStarter });
            log.AppendLine($"EntriesLoaded={entries.Count} Delayed={vm.DelayedEntries.Count} Queues={vm.Queues.Count} McpServers={vm.McpServers.Count}");
        }

        log.AppendLine($"SupportsRoundedCorners={WindowBackdropHelper.SupportsRoundedCorners}");
        log.AppendLine($"SupportsMica={WindowBackdropHelper.SupportsMica}");
        log.AppendLine($"UsingSystemAccent={AccentColorHelper.UsingSystemAccent} Accent=#{AccentColorHelper.CurrentAccent.R:X2}{AccentColorHelper.CurrentAccent.G:X2}{AccentColorHelper.CurrentAccent.B:X2}");

        foreach (var page in new[] { "Startup", "Delayed", "Queues", "McpServers", "Settings" })
        {
            main.SelectPageForPreview(page);
            RenderWindowContent(main, System.IO.Path.Combine(outDir, $"after-{page.ToLowerInvariant()}.png"), 1120, 720);
        }

        // Also render compact navigation mode (narrow width 760px)
        main.SelectPageForPreview("Startup");
        RenderWindowContent(main, System.IO.Path.Combine(outDir, "after-compact-nav.png"), 760, 620);

        main.Hide();

        // 2. Render AppDialog (Danger Confirmation)
        var confirmDlg = Dialogs.AppDialog.CreateForPreview(new Dialogs.AppDialogOptions
        {
            Kind = Dialogs.AppDialogKind.Confirm,
            Title = "确认删除",
            Message = "确定要删除启动项 “ExampleUpdater” 吗？删除后该程序将不再随 Windows 自动启动。",
            Detail = "位置：当前用户注册表 (HKCU\\...\\Run)\n命令：\"C:\\Program Files\\Example\\updater.exe\" --tray",
            PrimaryText = "删除",
            SecondaryText = "取消",
            IsDanger = true,
        });
        RenderWindowContent(confirmDlg, System.IO.Path.Combine(outDir, "after-dialog-confirm.png"), 440, 290);

        // 3. Render all 5 standalone windows (verify XAML instantiation + visual layout)
        var addWin = new AddWindow(Enum.GetNames<EntryLocation>().ToList());
        RenderWindowContent(addWin, System.IO.Path.Combine(outDir, "after-add-window.png"), 540, 440);

        var queueWin = new EditQueueItemWindow(isNew: true);
        RenderWindowContent(queueWin, System.IO.Path.Combine(outDir, "after-edit-queue.png"), 540, 400);

        var mcpEditWin = new EditMcpServerWindow(isNew: true);
        RenderWindowContent(mcpEditWin, System.IO.Path.Combine(outDir, "after-edit-mcp.png"), 620, 560);

        var mcpInfoWin = new McpWindow();
        RenderWindowContent(mcpInfoWin, System.IO.Path.Combine(outDir, "after-mcp-info.png"), 700, 620);

        var aboutWin = new AboutWindow();
        RenderWindowContent(aboutWin, System.IO.Path.Combine(outDir, "after-about.png"), 440, 280);

        log.AppendLine("All 5 pages + compact mode + AppDialog + 5 standalone windows rendered cleanly.");
        System.IO.File.WriteAllText(System.IO.Path.Combine(outDir, "smoke-report.txt"), log.ToString());
    }

    private static void RenderFrameworkElement(Window window, string path, int width, int height)
        => RenderWindowContent(window, path, width, height);

    private static void RenderWindowContent(Window window, string path, int width, int height)
    {
        if (window.Content is not FrameworkElement content) return;

        var fallbackBg = Current?.TryFindResource("WindowBackdropFallbackBrush") as Brush
                         ?? new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3));

        // Ensure layout uses requested viewport dimensions (including responsive SizeChanged checks).
        window.Width = width;
        if (window.SizeToContent != SizeToContent.Height)
            window.Height = height;

        content.Measure(new Size(width, window.SizeToContent == SizeToContent.Height ? double.PositiveInfinity : height));
        var actualH = window.SizeToContent == SizeToContent.Height
            ? Math.Max(180, (int)Math.Ceiling(content.DesiredSize.Height))
            : height;
        content.Arrange(new Rect(0, 0, width, actualH));
        content.UpdateLayout();

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(fallbackBg, null, new Rect(0, 0, width, actualH));
            var vb = new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            dc.DrawRectangle(vb, null, new Rect(0, 0, width, actualH));
        }

        var bmp = new RenderTargetBitmap(width, actualH, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = System.IO.File.Create(path);
        encoder.Save(fs);
    }
}
