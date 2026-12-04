using System.Windows;
using Microsoft.Win32;
using StartupManager.Core.Models;
using StartupManager.Gui.Dialogs;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

/// <summary>Fluent 2 modal dialog to add a new startup or delayed-startup entry.</summary>
public partial class AddWindow : Window
{
    public new string Name { get; private set; } = "";
    public string Command { get; private set; } = "";
    public string Location { get; private set; } = nameof(EntryLocation.CurrentUserRun);
    public bool Enabled { get; private set; } = true;
    public int DelaySeconds { get; private set; } = 30;

    public AddWindow(List<string> locations, string? fixedLocation = null, bool showDelay = false)
    {
        InitializeComponent();
        WindowBackdropHelper.Attach(this, useMica: false);

        if (showDelay)
        {
            Title = "添加延迟启动项";
            TitleText.Text = "添加延迟启动项";
            DelayLabel.Visibility = Visibility.Visible;
            DelayBox.Visibility = Visibility.Visible;
        }

        if (fixedLocation is not null)
        {
            LocationCombo.ItemsSource = new[] { new LocationItem(fixedLocation) };
            LocationCombo.SelectedIndex = 0;
            LocationCombo.IsEnabled = false;
        }
        else
        {
            LocationCombo.ItemsSource = locations.Select(l => new LocationItem(l)).ToList();
            LocationCombo.SelectedIndex = 0;
        }

        Loaded += (_, _) =>
        {
            FluentMotionHelper.AnimateDialogEntrance(DialogRoot);
            NameBox.Focus();
        };
    }

    /// <summary>A location combo entry: Chinese text for display, enum name for the value.</summary>
    public sealed class LocationItem
    {
        public string Value { get; }
        public string Display { get; }
        public LocationItem(string value)
        {
            Value = value;
            Display = Enum.TryParse<EntryLocation>(value, out var loc) ? loc.Describe() : value;
        }
        public override string ToString() => Display;
    }

    private void AutoNameFromCommand()
    {
        if (!string.IsNullOrWhiteSpace(NameBox.Text))
            return;
        var exe = StartupEntry.TryExtractExecutable(CommandBox.Text.Trim());
        if (string.IsNullOrEmpty(exe))
            return;
        var file = System.IO.Path.GetFileName(exe);
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            file = file[..^4];
        if (!string.IsNullOrEmpty(file))
            NameBox.Text = file;
    }

    private void CommandBox_OnLostFocus(object sender, RoutedEventArgs e) => AutoNameFromCommand();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe|批处理 (*.bat;*.cmd)|*.bat;*.cmd|所有文件 (*.*)|*.*",
            Title = "选择要启动的程序",
        };
        if (dlg.ShowDialog(this) == true)
        {
            CommandBox.Text = $"\"{dlg.FileName}\"";
            AutoNameFromCommand();
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Name = NameBox.Text.Trim();
        Command = CommandBox.Text.Trim();
        Location = (LocationCombo.SelectedItem as LocationItem)?.Value
                   ?? nameof(EntryLocation.CurrentUserRun);
        Enabled = EnabledBox.IsChecked != false;

        if (string.IsNullOrEmpty(Name) || string.IsNullOrEmpty(Command))
        {
            AppDialog.Warning("输入有误", "名称和命令都不能为空。", owner: this);
            return;
        }

        if (DelayBox.Visibility == Visibility.Visible)
        {
            var text = DelayBox.Text.Trim();
            if (text.Length == 0)
            {
                DelaySeconds = 30;
            }
            else if (!int.TryParse(text, out var d) || d < 0)
            {
                AppDialog.Warning("输入有误", "延迟秒数必须是一个非负整数。", owner: this);
                return;
            }
            else
            {
                DelaySeconds = d;
            }
        }

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
