using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StartupManager.Gui.Helpers;

/// <summary>
/// Centralized Fluent 2 animation primitives:
/// - Respects SystemParameters.ClientAreaAnimation (skips transitions when OS animations are off).
/// - Always cancels in-flight animations before starting new ones so rapid clicks never stack.
/// - Never animates DataGrid rows individually (container-level fade only).
/// </summary>
internal static class FluentMotionHelper
{
    public static readonly Duration DurationFast = new(TimeSpan.FromMilliseconds(120));
    public static readonly Duration DurationNormal = new(TimeSpan.FromMilliseconds(180));
    public static readonly Duration DurationDialog = new(TimeSpan.FromMilliseconds(160));
    public static readonly Duration DurationNav = new(TimeSpan.FromMilliseconds(220));

    public static bool AnimationsEnabled => SystemParameters.ClientAreaAnimation;

    private static IEasingFunction CreateEaseOut() =>
        new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>
    /// Fluent page-switch entrance: fade in + 8px upward slide (180ms CubicEase).
    /// Cancels any previous transition on the same element before beginning.
    /// </summary>
    public static void AnimatePageEntrance(UIElement page, double offsetY = 8.0)
    {
        var translate = EnsureTranslateTransform(page);

        // Cancel any running animations so rapid clicks never overlap or stall.
        page.BeginAnimation(UIElement.OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);

        if (!AnimationsEnabled)
        {
            page.Opacity = 1.0;
            translate.Y = 0.0;
            return;
        }

        page.Opacity = 0.0;
        translate.Y = offsetY;

        var ease = CreateEaseOut();
        var fade = new DoubleAnimation(0.0, 1.0, DurationNormal)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) => page.Opacity = 1.0;

        var slide = new DoubleAnimation(offsetY, 0.0, DurationNormal)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        slide.Completed += (_, _) => translate.Y = 0.0;

        page.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>
    /// Smoothly glides the active navigation indicator bar vertically to targetY (180ms CubicEase).
    /// </summary>
    public static void AnimateNavIndicator(UIElement indicator, double targetY, bool instant = false)
    {
        var translate = EnsureTranslateTransform(indicator);
        translate.BeginAnimation(TranslateTransform.YProperty, null);

        if (instant || !AnimationsEnabled)
        {
            translate.Y = targetY;
            return;
        }

        var anim = new DoubleAnimation(targetY, DurationNormal)
        {
            EasingFunction = CreateEaseOut(),
        };
        translate.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    /// <summary>
    /// Smoothly resizes the navigation rail column (220 ⇄ 56 DIP) with a CubicEase glide.
    /// The base value is set to the target up front so an interrupted animation never snaps back.
    /// </summary>
    public static void AnimateNavWidth(ColumnDefinition column, double targetDip, bool animate, Action? onCompleted = null)
    {
        double fromDip = column.ActualWidth > 0 ? column.ActualWidth : column.Width.Value;
        column.BeginAnimation(ColumnDefinition.WidthProperty, null);

        if (!animate || !AnimationsEnabled || Math.Abs(fromDip - targetDip) < 0.5)
        {
            column.Width = new GridLength(targetDip);
            onCompleted?.Invoke();
            return;
        }

        column.Width = new GridLength(targetDip);
        var anim = new GridLengthAnimation
        {
            From = new GridLength(fromDip),
            To = new GridLength(targetDip),
            Duration = DurationNav,
            EasingFunction = CreateEaseOut(),
            FillBehavior = FillBehavior.Stop,
        };
        anim.Completed += (_, _) =>
        {
            column.BeginAnimation(ColumnDefinition.WidthProperty, null);
            column.Width = new GridLength(targetDip);
            onCompleted?.Invoke();
        };
        column.BeginAnimation(ColumnDefinition.WidthProperty, anim);
    }

    /// <summary>
    /// Animates a FrameworkElement's Width (used for the search box during rail collapse).
    /// Pass animate:false during window resizing to keep resizing crisp.
    /// </summary>
    public static void AnimateWidth(FrameworkElement element, double targetDip, bool animate)
    {
        double fromDip = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
        element.BeginAnimation(FrameworkElement.WidthProperty, null);

        if (!animate || !AnimationsEnabled || double.IsNaN(fromDip) || Math.Abs(fromDip - targetDip) < 0.5)
        {
            element.Width = targetDip;
            return;
        }

        element.Width = targetDip;
        var anim = new DoubleAnimation(fromDip, targetDip, DurationNav)
        {
            EasingFunction = CreateEaseOut(),
            FillBehavior = FillBehavior.Stop,
        };
        element.BeginAnimation(FrameworkElement.WidthProperty, anim);
    }

    /// <summary>
    /// Fades a navigation label out (then collapses it) or in (+10px slide from the icon).
    /// A monotonically increasing token stored in Tag guards against stale Completed callbacks
    /// when the user rapidly toggles the rail.
    /// </summary>
    public static void AnimateNavLabel(FrameworkElement label, bool show, bool animate, double slideDistance = 10.0)
    {
        label.BeginAnimation(UIElement.OpacityProperty, null);
        var translate = EnsureTranslateTransform(label);
        translate.BeginAnimation(TranslateTransform.XProperty, null);

        int token = (label.Tag as int? ?? 0) + 1;
        label.Tag = token;

        if (!animate || !AnimationsEnabled)
        {
            label.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            label.Opacity = 1.0;
            translate.X = 0.0;
            return;
        }

        var ease = CreateEaseOut();

        if (show)
        {
            label.Visibility = Visibility.Visible;
            label.Opacity = 0.0;
            translate.X = -slideDistance;

            var fade = new DoubleAnimation(0.0, 1.0, DurationNormal)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            };
            fade.Completed += (_, _) =>
            {
                if ((label.Tag as int?) != token) return;
                label.BeginAnimation(UIElement.OpacityProperty, null);
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                label.Opacity = 1.0;
                translate.X = 0.0;
            };

            var slide = new DoubleAnimation(-slideDistance, 0.0, DurationNormal)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            };

            label.BeginAnimation(UIElement.OpacityProperty, fade);
            translate.BeginAnimation(TranslateTransform.XProperty, slide);
        }
        else
        {
            var fade = new DoubleAnimation(label.Opacity, 0.0, DurationNormal)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            };
            fade.Completed += (_, _) =>
            {
                if ((label.Tag as int?) != token) return;
                label.BeginAnimation(UIElement.OpacityProperty, null);
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                label.Opacity = 1.0;
                translate.X = 0.0;
                label.Visibility = Visibility.Collapsed;
            };

            var slide = new DoubleAnimation(0.0, -slideDistance, DurationNormal)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            };

            label.BeginAnimation(UIElement.OpacityProperty, fade);
            translate.BeginAnimation(TranslateTransform.XProperty, slide);
        }
    }

    /// <summary>Animates a control's Padding (nav item horizontal inset 12 → 0).</summary>
    public static void AnimateNavItemPadding(Control item, Thickness target, bool animate)
    {
        var from = item.Padding;
        item.BeginAnimation(Control.PaddingProperty, null);

        if (!animate || !AnimationsEnabled)
        {
            item.Padding = target;
            return;
        }

        item.Padding = target;
        var anim = new ThicknessAnimation(from, target, DurationNav)
        {
            EasingFunction = CreateEaseOut(),
            FillBehavior = FillBehavior.Stop,
        };
        item.BeginAnimation(Control.PaddingProperty, anim);
    }

    /// <summary>Animates an element's Margin (nav host inset 8 → 4).</summary>
    public static void AnimateMargin(FrameworkElement element, Thickness target, bool animate)
    {
        var from = element.Margin;
        element.BeginAnimation(FrameworkElement.MarginProperty, null);

        if (!animate || !AnimationsEnabled)
        {
            element.Margin = target;
            return;
        }

        element.Margin = target;
        var anim = new ThicknessAnimation(from, target, DurationNav)
        {
            EasingFunction = CreateEaseOut(),
            FillBehavior = FillBehavior.Stop,
        };
        element.BeginAnimation(FrameworkElement.MarginProperty, anim);
    }

    /// <summary>
    /// Subtle container-only fade for initial list load or filter result change.
    /// Never moves or delays individual DataGrid rows, keeping virtualization and typing fast.
    /// </summary>
    public static void AnimateListContainerFade(UIElement container)
    {
        container.BeginAnimation(UIElement.OpacityProperty, null);

        if (!AnimationsEnabled)
        {
            container.Opacity = 1.0;
            return;
        }

        var fade = new DoubleAnimation(0.65, 1.0, DurationFast)
        {
            EasingFunction = CreateEaseOut(),
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) => container.Opacity = 1.0;
        container.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>
    /// Subtle Fluent ContentDialog entrance: fade in + 0.97 -> 1.0 scale (160ms CubicEase).
    /// </summary>
    public static void AnimateDialogEntrance(FrameworkElement root)
    {
        root.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = EnsureScaleTransform(root);

        root.BeginAnimation(UIElement.OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (!AnimationsEnabled)
        {
            root.Opacity = 1.0;
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            return;
        }

        root.Opacity = 0.0;
        scale.ScaleX = 0.97;
        scale.ScaleY = 0.97;

        var ease = CreateEaseOut();
        var fade = new DoubleAnimation(0.0, 1.0, DurationDialog)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) => root.Opacity = 1.0;

        var scaleX = new DoubleAnimation(0.97, 1.0, DurationDialog)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        scaleX.Completed += (_, _) => scale.ScaleX = 1.0;

        var scaleY = new DoubleAnimation(0.97, 1.0, DurationDialog)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        scaleY.Completed += (_, _) => scale.ScaleY = 1.0;

        root.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            return existing;
        var t = new TranslateTransform();
        element.RenderTransform = t;
        return t;
    }

    private static ScaleTransform EnsureScaleTransform(UIElement element)
    {
        if (element.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            return existing;
        var s = new ScaleTransform(1, 1);
        element.RenderTransform = s;
        return s;
    }
}
