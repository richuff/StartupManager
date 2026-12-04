using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui.Dialogs;

public enum AppDialogKind
{
    Info,
    Success,
    Warning,
    Error,
    Confirm,
    Prompt,
}

public sealed class AppDialogOptions
{
    public AppDialogKind Kind { get; init; } = AppDialogKind.Info;
    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public string? Detail { get; init; }
    public string PrimaryText { get; init; } = "确定";
    public string? SecondaryText { get; init; }
    public bool IsDanger { get; init; }
    public string? InputPlaceholder { get; init; }
    public string? InitialInput { get; init; }
    public Window? Owner { get; init; }
}

public sealed class AppDialogResult
{
    public bool Confirmed { get; init; }
    public string? InputText { get; init; }
}

/// <summary>
/// Native Fluent 2 ContentDialog replacement for System.Windows.MessageBox and modal input prompts.
/// Features Win11 rounded corners, owner dim backdrop, semantic vector icons, focus cycling,
/// Win11 button ordering (Cancel left, Primary right), and safe default focus on danger confirmations.
/// </summary>
public partial class AppDialog : Window
{
    // Crisp Fluent vector geometries (24x24 viewbox normalized by Stretch="Uniform")
    private static readonly Geometry InfoGeometry = Geometry.Parse(
        "M12,2 A10,10 0 1,1 2,12 A10,10 0 0,1 12,2 Z M12,7.2 A1.1,1.1 0 1,0 12,9.4 A1.1,1.1 0 1,0 12,7.2 Z M11,11 H13 V17 H11 Z");
    private static readonly Geometry SuccessGeometry = Geometry.Parse(
        "M9.5,16.2 L5.3,12 L6.7,10.6 L9.5,13.4 L17.3,5.6 L18.7,7 L9.5,16.2 Z");
    private static readonly Geometry WarningGeometry = Geometry.Parse(
        "M12,3 L22,20 H2 L12,3 Z M11,9 V14 H13 V9 H11 Z M11,15.8 V17.8 H13 V15.8 H11 Z");
    private static readonly Geometry ErrorGeometry = Geometry.Parse(
        "M12,2 A10,10 0 1,1 2,12 A10,10 0 0,1 12,2 Z M8.7,7.3 L7.3,8.7 L10.6,12 L7.3,15.3 L8.7,16.7 L12,13.4 L15.3,16.7 L16.7,15.3 L13.4,12 L16.7,8.7 L15.3,7.3 L12,10.6 Z");
    private static readonly Geometry ConfirmGeometry = Geometry.Parse(
        "M12,2 A10,10 0 1,1 2,12 A10,10 0 0,1 12,2 Z M11.9,6.8 C10.1,6.8 8.9,7.9 8.8,9.5 H10.6 C10.7,8.7 11.2,8.3 11.9,8.3 C12.7,8.3 13.2,8.7 13.2,9.4 C13.2,10.0 12.8,10.3 12.1,10.8 C11.3,11.3 10.9,11.9 10.9,13.1 V13.6 H12.6 V13.2 C12.6,12.5 12.9,12.1 13.6,11.6 C14.4,11.1 15.0,10.4 15.0,9.3 C15.0,7.8 13.8,6.8 11.9,6.8 Z M11,15.2 V17 H12.8 V15.2 H11 Z");

    private readonly AppDialogOptions _options;

    private AppDialog(AppDialogOptions options)
    {
        InitializeComponent();
        _options = options;

        WindowBackdropHelper.Attach(this, useMica: false);
        ApplyOptions(options);
        Loaded += OnLoaded;
    }

    private void ApplyOptions(AppDialogOptions opt)
    {
        Title = opt.Title;
        TitleText.Text = string.IsNullOrWhiteSpace(opt.Title) ? "提示" : opt.Title;
        MessageText.Text = opt.Message;
        MessageText.Visibility = string.IsNullOrWhiteSpace(opt.Message)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(opt.Detail))
        {
            DetailBox.Text = opt.Detail;
            DetailCard.Visibility = Visibility.Visible;
        }

        if (opt.Kind == AppDialogKind.Prompt)
        {
            InputBox.Visibility = Visibility.Visible;
            TextBoxAssist.SetPlaceholder(InputBox, opt.InputPlaceholder ?? "");
            InputBox.Text = opt.InitialInput ?? "";
        }

        ConfigureIcon(opt.Kind, opt.IsDanger);
        ConfigureButtons(opt);
    }

    private void ConfigureIcon(AppDialogKind kind, bool isDanger)
    {
        (string bgKey, string fgKey, Geometry geom) = (kind, isDanger) switch
        {
            (AppDialogKind.Success, _) => ("SuccessBgBrush", "SuccessFillBrush", SuccessGeometry),
            (AppDialogKind.Warning, _) => ("WarningBgBrush", "WarningFillBrush", WarningGeometry),
            (AppDialogKind.Error, _) => ("DangerBgBrush", "DangerFillBrush", ErrorGeometry),
            (AppDialogKind.Confirm, true) => ("DangerBgBrush", "DangerFillBrush", WarningGeometry),
            (AppDialogKind.Confirm, false) => ("InfoBgBrush", "AccentBrush", ConfirmGeometry),
            (AppDialogKind.Prompt, _) => ("InfoBgBrush", "AccentBrush", InfoGeometry),
            _ => ("InfoBgBrush", "InfoFillBrush", InfoGeometry),
        };

        IconBadge.SetResourceReference(BackgroundProperty, bgKey);
        IconPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, fgKey);
        IconPath.Data = geom;
    }

    private void ConfigureButtons(AppDialogOptions opt)
    {
        var hasSecondary = !string.IsNullOrWhiteSpace(opt.SecondaryText)
                           || opt.Kind is AppDialogKind.Confirm or AppDialogKind.Prompt;

        PrimaryBtn.Content = string.IsNullOrWhiteSpace(opt.PrimaryText) ? "确定" : opt.PrimaryText;

        if (opt.IsDanger)
        {
            PrimaryBtn.Style = TryFindResource("DangerFillButtonStyle") as Style ?? PrimaryBtn.Style;
        }
        else
        {
            PrimaryBtn.Style = TryFindResource("PrimaryButtonStyle") as Style ?? PrimaryBtn.Style;
        }

        if (hasSecondary)
        {
            SecondaryBtn.Visibility = Visibility.Visible;
            SecondaryBtn.Content = string.IsNullOrWhiteSpace(opt.SecondaryText) ? "取消" : opt.SecondaryText;
            SecondaryBtn.IsCancel = true;

            // Danger confirmations must NOT auto-trigger destructive action on Enter.
            PrimaryBtn.IsDefault = !opt.IsDanger;
        }
        else
        {
            SecondaryBtn.Visibility = Visibility.Collapsed;
            PrimaryBtn.IsDefault = true;
            PrimaryBtn.IsCancel = true;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        FluentMotionHelper.AnimateDialogEntrance(DialogRoot);

        if (_options.Kind == AppDialogKind.Prompt)
        {
            InputBox.Focus();
            InputBox.SelectAll();
        }
        else if (_options.IsDanger && SecondaryBtn.Visibility == Visibility.Visible)
        {
            // Danger confirmation focuses Cancel by default so Enter/Space never deletes accidentally.
            SecondaryBtn.Focus();
        }
        else
        {
            PrimaryBtn.Focus();
        }
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnSecondaryClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // ==================== Unified Public Static API ====================

    public static void Info(
        string title,
        string message,
        string? detail = null,
        string primaryText = "确定",
        Window? owner = null)
        => Show(new AppDialogOptions
        {
            Kind = AppDialogKind.Info,
            Title = title,
            Message = message,
            Detail = detail,
            PrimaryText = primaryText,
            Owner = owner,
        });

    public static void Success(
        string title,
        string message,
        string? detail = null,
        string primaryText = "确定",
        Window? owner = null)
        => Show(new AppDialogOptions
        {
            Kind = AppDialogKind.Success,
            Title = title,
            Message = message,
            Detail = detail,
            PrimaryText = primaryText,
            Owner = owner,
        });

    public static void Warning(
        string title,
        string message,
        string? detail = null,
        string primaryText = "确定",
        Window? owner = null)
        => Show(new AppDialogOptions
        {
            Kind = AppDialogKind.Warning,
            Title = title,
            Message = message,
            Detail = detail,
            PrimaryText = primaryText,
            Owner = owner,
        });

    public static void Error(
        string title,
        string message,
        string? detail = null,
        string primaryText = "确定",
        Window? owner = null)
        => Show(new AppDialogOptions
        {
            Kind = AppDialogKind.Error,
            Title = title,
            Message = message,
            Detail = detail,
            PrimaryText = primaryText,
            Owner = owner,
        });

    public static bool Confirm(
        string title,
        string message,
        string primaryText = "确定",
        string secondaryText = "取消",
        bool isDanger = false,
        string? detail = null,
        Window? owner = null)
        => Show(new AppDialogOptions
        {
            Kind = AppDialogKind.Confirm,
            Title = title,
            Message = message,
            Detail = detail,
            PrimaryText = primaryText,
            SecondaryText = secondaryText,
            IsDanger = isDanger,
            Owner = owner,
        }).Confirmed;

    public static bool ConfirmDanger(
        string title,
        string message,
        string primaryText = "删除",
        string secondaryText = "取消",
        string? detail = null,
        Window? owner = null)
        => Confirm(title, message, primaryText, secondaryText, isDanger: true, detail: detail, owner: owner);

    public static string? Prompt(
        string title,
        string message,
        string placeholder = "",
        string? initialText = null,
        string primaryText = "确定",
        string secondaryText = "取消",
        Window? owner = null)
    {
        var result = Show(new AppDialogOptions
        {
            Kind = AppDialogKind.Prompt,
            Title = title,
            Message = message,
            InputPlaceholder = placeholder,
            InitialInput = initialText,
            PrimaryText = primaryText,
            SecondaryText = secondaryText,
            Owner = owner,
        });

        return result.Confirmed ? result.InputText : null;
    }

    public static AppDialogResult Show(AppDialogOptions options)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            return dispatcher.Invoke(() => ShowOnUiThread(options));

        return ShowOnUiThread(options);
    }

    private static AppDialogResult ShowOnUiThread(AppDialogOptions options)
    {
        var owner = ResolveOwner(options.Owner);
        var dialog = new AppDialog(options);

        if (owner is not null)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        using (WindowBackdropHelper.ShowOwnerDimOverlay(owner))
        {
            var confirmed = dialog.ShowDialog() == true;
            return new AppDialogResult
            {
                Confirmed = confirmed,
                InputText = confirmed ? dialog.InputBox.Text.Trim() : null,
            };
        }
    }

    /// <summary>
    /// Internal preview helper used by --render-preview to create an off-screen sample dialog.
    /// </summary>
    internal static AppDialog CreateForPreview(AppDialogOptions options) => new(options);

    private static Window? ResolveOwner(Window? explicitOwner)
    {
        if (explicitOwner is not null && explicitOwner.IsLoaded && explicitOwner.IsVisible)
            return explicitOwner;

        var app = Application.Current;
        if (app is null) return null;

        var active = app.Windows.OfType<Window>()
            .FirstOrDefault(w => w.IsActive && w.IsLoaded && w.IsVisible && w is not AppDialog);
        if (active is not null) return active;

        if (app.MainWindow is { IsLoaded: true, IsVisible: true } main)
            return main;

        return app.Windows.OfType<Window>()
            .FirstOrDefault(w => w.IsLoaded && w.IsVisible && w is not AppDialog);
    }
}
