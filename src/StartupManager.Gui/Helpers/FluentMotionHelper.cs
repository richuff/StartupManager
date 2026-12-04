using System;
using System.Windows;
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
