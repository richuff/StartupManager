using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace StartupManager.Gui.Helpers;

/// <summary>
/// Resolves the Windows system accent color (falling back to Windows 11 Blue #0067C0),
/// derives an accessible Fluent 2 color ramp, updates DynamicResource tokens, and listens
/// for live OS theme/accent changes.
/// </summary>
internal static class AccentColorHelper
{
    public static readonly Color DefaultAccent = Color.FromRgb(0x00, 0x67, 0xC0);

    private static bool _listening;

    /// <summary>Currently active base accent color.</summary>
    public static Color CurrentAccent { get; private set; } = DefaultAccent;

    /// <summary>True if the accent came from the OS rather than the #0067C0 fallback.</summary>
    public static bool UsingSystemAccent { get; private set; }

    public static void Initialize()
    {
        ApplySystemAccent();
        if (_listening) return;
        _listening = true;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public static void Shutdown()
    {
        if (!_listening) return;
        _listening = false;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Color or UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(ApplySystemAccent));
        }
    }

    public static void ApplySystemAccent()
    {
        var (accent, fromSystem) = ReadSystemAccentColor();
        CurrentAccent = accent;
        UsingSystemAccent = fromSystem;

        var res = Application.Current?.Resources;
        if (res is null) return;

        // Compute Fluent 2 Light-mode accent ramp (ensure WCAG >= 4.5:1 contrast with white button text).
        var primaryFill = RelativeLuminance(accent) is > 0.16 and <= 0.45
            ? EnsureDarkEnoughForLightSurface(accent)
            : accent;
        var hover = AdjustLightness(primaryFill, -0.06);
        var pressed = AdjustLightness(primaryFill, -0.13);
        var textAccent = EnsureDarkEnoughForLightSurface(accent);
        var lightFill = Color.FromArgb(0x14, primaryFill.R, primaryFill.G, primaryFill.B);
        var selectedFill = Color.FromArgb(0x1C, primaryFill.R, primaryFill.G, primaryFill.B);
        var borderTint = Color.FromArgb(0x55, primaryFill.R, primaryFill.G, primaryFill.B);
        var onAccent = RelativeLuminance(primaryFill) > 0.45
            ? Color.FromRgb(0x1B, 0x1B, 0x1B)
            : Colors.White;

        SetColorAndBrush(res, "AccentColor", "AccentBrush", primaryFill);
        SetColorAndBrush(res, "AccentHoverColor", "AccentHoverBrush", hover);
        SetColorAndBrush(res, "AccentPressedColor", "AccentPressedBrush", pressed);
        SetColorAndBrush(res, "AccentTextColor", "AccentTextBrush", textAccent);
        SetColorAndBrush(res, "AccentLightFillColor", "AccentLightFillBrush", lightFill);
        SetColorAndBrush(res, "AccentSelectedFillColor", "AccentSelectedFillBrush", selectedFill);
        SetColorAndBrush(res, "AccentBorderTintColor", "AccentBorderTintBrush", borderTint);
        SetColorAndBrush(res, "OnAccentTextColor", "OnAccentTextBrush", onAccent);
    }

    private static void SetColorAndBrush(ResourceDictionary res, string colorKey, string brushKey, Color color)
    {
        res[colorKey] = color;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[brushKey] = brush;
    }

    private static (Color Color, bool FromSystem) ReadSystemAccentColor()
    {
        // 1. Prefer HKCU\Software\Microsoft\Windows\DWM\AccentColor (ABGR DWORD) — exact Win10/11 accent.
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int raw)
            {
                uint abgr = unchecked((uint)raw);
                byte r = (byte)(abgr & 0xFF);
                byte g = (byte)((abgr >> 8) & 0xFF);
                byte b = (byte)((abgr >> 16) & 0xFF);
                var c = Color.FromRgb(r, g, b);
                if (IsUsableAccent(c))
                    return (c, true);
            }
        }
        catch { /* fallback below */ }

        // 2. Fallback to WPF's SystemParameters.WindowGlassColor.
        try
        {
            var glass = SystemParameters.WindowGlassColor;
            var opaque = Color.FromRgb(glass.R, glass.G, glass.B);
            if (IsUsableAccent(opaque))
                return (opaque, true);
        }
        catch { /* fallback below */ }

        // 3. Final fallback: Windows 11 Blue #0067C0.
        return (DefaultAccent, false);
    }

    private static bool IsUsableAccent(Color c)
    {
        // Reject pure black / pure white / near-transparent invalid values.
        var lum = RelativeLuminance(c);
        return lum is > 0.015 and < 0.92;
    }

    private static Color EnsureDarkEnoughForLightSurface(Color c)
    {
        // Ensure >= 4.5:1 contrast against white (#FFFFFF) for accent text labels/links.
        var candidate = c;
        for (int i = 0; i < 12; i++)
        {
            double contrast = (1.0 + 0.05) / (RelativeLuminance(candidate) + 0.05);
            if (contrast >= 4.5) return candidate;
            candidate = AdjustLightness(candidate, -0.05);
        }
        return candidate;
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static Color AdjustLightness(Color c, double deltaL)
    {
        RgbToHsl(c, out double h, out double s, out double l);
        l = Math.Clamp(l + deltaL, 0.08, 0.92);
        return HslToRgb(h, s, l);
    }

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;

        l = (max + min) / 2.0;
        if (d < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }

        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (Math.Abs(max - r) < 1e-6)
            h = (g - b) / d + (g < b ? 6 : 0);
        else if (Math.Abs(max - g) < 1e-6)
            h = (b - r) / d + 2;
        else
            h = (r - g) / d + 4;
        h /= 6.0;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        if (s < 1e-6)
        {
            byte gray = (byte)Math.Round(l * 255);
            return Color.FromRgb(gray, gray, gray);
        }

        static double HueToRgb(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 1.0 / 2.0) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }

        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        byte r = (byte)Math.Round(HueToRgb(p, q, h + 1.0 / 3.0) * 255);
        byte g = (byte)Math.Round(HueToRgb(p, q, h) * 255);
        byte b = (byte)Math.Round(HueToRgb(p, q, h - 1.0 / 3.0) * 255);
        return Color.FromRgb(r, g, b);
    }
}
