using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;

namespace StartupManager.Gui.Helpers;

/// <summary>
/// Applies native Windows 11 DWM visuals (rounded corners, Mica backdrop, and reserved dark-mode attribute)
/// with clean opaque solid-color fallbacks on Windows 10 or systems without desktop composition.
/// Also provides a lightweight owner-window dim adorner for modal Fluent ContentDialogs.
/// </summary>
internal static class WindowBackdropHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_MAINWINDOW = 2;      // Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled(out bool enabled);

    /// <summary>True on Windows 11 (21H2, build 22000+) where DWM rounded corners are supported.</summary>
    public static bool SupportsRoundedCorners =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>True on Windows 11 (22H2, build 22621+) where DWMWA_SYSTEMBACKDROP_TYPE (Mica) is supported.</summary>
    public static bool SupportsMica =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) && IsCompositionEnabled();

    /// <summary>Human-readable summary shown on the Settings page.</summary>
    public static string DescribeBackdropState(bool micaActive) =>
        micaActive
            ? "Mica 云母材质（Windows 11 原生）"
            : SupportsRoundedCorners
                ? "纯色层填充（Windows 11 圆角）"
                : "纯色层填充（兼容回退模式）";

    private static bool IsCompositionEnabled()
    {
        try
        {
            return DwmIsCompositionEnabled(out var enabled) == 0 && enabled;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Attaches native Win11 rounded corners, optional Mica backdrop, and WindowChrome frame settings
    /// once the HWND is initialized. Never uses AllowsTransparency=True.
    /// </summary>
    public static void Attach(Window window, bool useMica = true, bool isDark = false, Action<bool>? onApplied = null)
    {
        void ApplyNow()
        {
            var micaApplied = ApplyCore(window, useMica, isDark);
            onApplied?.Invoke(micaApplied);
        }

        var helper = new WindowInteropHelper(window);
        if (helper.Handle != IntPtr.Zero)
        {
            ApplyNow();
        }
        else
        {
            void OnSourceInitialized(object? s, EventArgs e)
            {
                window.SourceInitialized -= OnSourceInitialized;
                ApplyNow();
            }

            window.SourceInitialized += OnSourceInitialized;
        }
    }

    private static bool ApplyCore(Window window, bool useMica, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            ApplyFallbackBackground(window);
            return false;
        }

        // Reserve dark mode attribute for future dark-theme support (0 = Light, 1 = Dark).
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            try
            {
                int darkValue = isDark ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkValue, sizeof(int));
            }
            catch { /* non-fatal on older builds */ }
        }

        // Apply Windows 11 rounded corners (DWMWCP_ROUND = 2).
        if (SupportsRoundedCorners)
        {
            try
            {
                int cornerPref = DWMWCP_ROUND;
                _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }
            catch { /* non-fatal */ }
        }

        // Attempt Mica backdrop on Windows 11 22H2+ when requested.
        if (useMica && SupportsMica)
        {
            try
            {
                var source = HwndSource.FromHwnd(hwnd);
                if (source?.CompositionTarget is not null)
                {
                    // Extend frame across entire client area so DWM paints Mica behind transparent WPF pixels.
                    var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
                    int hrFrame = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                    int backdrop = DWMSBT_MAINWINDOW;
                    int hrBackdrop = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

                    if (hrFrame == 0 && hrBackdrop == 0)
                    {
                        source.CompositionTarget.BackgroundColor = Colors.Transparent;
                        window.Background = Brushes.Transparent;
                        if (WindowChrome.GetWindowChrome(window) is { } chrome)
                            chrome.GlassFrameThickness = new Thickness(0, 0, 0, 1);
                        return true;
                    }
                }
            }
            catch
            {
                // Fall through cleanly to opaque fallback below.
            }
        }

        ApplyFallbackBackground(window);
        return false;
    }

    private static void ApplyFallbackBackground(Window window)
    {
        // Solid opaque Fluent canvas so Win10 / unsupported systems never get black or click-through frames.
        var fallbackBrush = Application.Current?.TryFindResource("WindowBackdropFallbackBrush") as Brush
                            ?? new SolidColorBrush(Color.FromRgb(0xF3, 0xF3, 0xF3));
        window.Background = fallbackBrush;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero && HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
        {
            target.BackgroundColor = fallbackBrush is SolidColorBrush scb
                ? scb.Color
                : Color.FromRgb(0xF3, 0xF3, 0xF3);
        }

        if (WindowChrome.GetWindowChrome(window) is { } chrome)
        {
            // GlassFrameThickness=1 preserves the native Win10/Win11 drop shadow without full-client glass artifacts.
            chrome.GlassFrameThickness = new Thickness(0, 0, 0, 1);
        }
    }

    /// <summary>
    /// Shows a Fluent dim backdrop adorner over the owner window while a modal ContentDialog is open.
    /// Dispose the returned token in a finally block to remove the dim overlay cleanly.
    /// </summary>
    public static IDisposable ShowOwnerDimOverlay(Window? owner)
    {
        if (owner?.Content is not UIElement rootElement || !owner.IsVisible)
            return NoOpDisposable.Instance;

        var layer = AdornerLayer.GetAdornerLayer(rootElement);
        if (layer is null)
            return NoOpDisposable.Instance;

        var adorner = new DimOverlayAdorner(rootElement);
        layer.Add(adorner);
        return new OverlayLease(layer, adorner);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class OverlayLease : IDisposable
    {
        private readonly AdornerLayer _layer;
        private readonly DimOverlayAdorner _adorner;
        private bool _disposed;

        public OverlayLease(AdornerLayer layer, DimOverlayAdorner adorner)
        {
            _layer = layer;
            _adorner = adorner;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _layer.Remove(_adorner); } catch { /* owner may already be closing */ }
        }
    }

    private sealed class DimOverlayAdorner : Adorner
    {
        private readonly SolidColorBrush _brush;

        public DimOverlayAdorner(UIElement adornedElement) : base(adornedElement)
        {
            IsHitTestVisible = false;
            var targetColor = Application.Current?.TryFindResource("DialogOverlayColor") is Color c
                ? c
                : Color.FromArgb(0x4D, 0x00, 0x00, 0x00);

            _brush = new SolidColorBrush(Color.FromArgb(0, targetColor.R, targetColor.G, targetColor.B));

            if (FluentMotionHelper.AnimationsEnabled)
            {
                var anim = new ColorAnimation(targetColor, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                _brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
            }
            else
            {
                _brush.Color = targetColor;
            }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            drawingContext.DrawRectangle(_brush, null, new Rect(AdornedElement.RenderSize));
        }
    }
}
