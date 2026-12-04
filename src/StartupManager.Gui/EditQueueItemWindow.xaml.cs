using System.Windows;
using Microsoft.Win32;
using StartupManager.Core.Models;
using StartupManager.Gui.Dialogs;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

/// <summary>
/// Fluent 2 modal dialog to add or edit an execution-queue item: name, command, delay and enabled state.
/// </summary>
public partial class EditQueueItemWindow : Window
{
    public string ItemName { get; private set; } = "";
    public string Command { get; private set; } = "";
    public int DelaySeconds { get; private set; }
    public bool Enabled { get; private set; } = true;

    /// <summary>True when the dialog was opened to add a new item.</summary>
    public bool IsNew { get; }

    public EditQueueItemWindow(QueueItem item) : this(item.Name, item.Command, isNew: false)
    {
        DelayBox.Text = item.DelaySeconds.ToString();
        EnabledBox.IsChecked = item.Enabled;
    }

    public EditQueueItemWindow(string? name = null, string? command = null, bool isNew = true,
        int delaySeconds = 0)
    {
        InitializeComponent();
        WindowBackdropHelper.Attach(this, useMica: false);

        IsNew = isNew;
        Title = isNew ? "添加应用" : "修改队列项";
        TitleText.Text = Title;
        NameBox.Text = name ?? "";
        CommandBox.Text = command ?? "";
        DelayBox.Text = delaySeconds.ToString();
        EnabledBox.IsChecked = true;

        Loaded += (_, _) =>
        {
            FluentMotionHelper.AnimateDialogEntrance(DialogRoot);
            NameBox.Focus();
        };
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要启动的程序",
            Filter = "可执行文件 (*.exe)|*.exe|批处理 (*.bat;*.cmd)|*.bat;*.cmd|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        CommandBox.Text = $"\"{dlg.FileName}\"";

        if (string.IsNullOrWhiteSpace(NameBox.Text))
            NameBox.Text = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var command = CommandBox.Text.Trim();

        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(command))
        {
            AppDialog.Warning("输入有误", "名称和命令都不能为空。", owner: this);
            return;
        }

        if (!int.TryParse(DelayBox.Text.Trim(), out var delay) || delay < 0)
        {
            AppDialog.Warning("输入有误", "延迟秒数必须是一个非负整数。", owner: this);
            return;
        }

        ItemName = name;
        Command = command;
        DelaySeconds = delay;
        Enabled = EnabledBox.IsChecked != false;

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
