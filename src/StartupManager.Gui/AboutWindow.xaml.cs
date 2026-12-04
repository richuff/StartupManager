using System.Reflection;
using System.Windows;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

/// <summary>Fluent 2 About dialog.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        WindowBackdropHelper.Attach(this, useMica: false);
        VersionText.Text = GetVersion();
        LogoImage.Source = App.AppIcon;

        Loaded += (_, _) => FluentMotionHelper.AnimateDialogEntrance(DialogRoot);
    }

    private static string GetVersion()
    {
        var asm = typeof(AboutWindow).Assembly;
        var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }
        var v = asm.GetName().Version;
        return v is null ? "1.2.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
