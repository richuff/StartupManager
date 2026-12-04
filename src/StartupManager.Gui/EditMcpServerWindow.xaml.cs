using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using StartupManager.Core.Models;
using StartupManager.Gui.Dialogs;
using StartupManager.Gui.Helpers;

namespace StartupManager.Gui;

/// <summary>
/// Fluent 2 modal dialog to add or edit a recorded MCP server: name, description,
/// command and paste-ready JSON config.
/// </summary>
public partial class EditMcpServerWindow : Window
{
    public string ServerName { get; private set; } = "";
    public string Description { get; private set; } = "";
    public string Command { get; private set; } = "";
    public string ConfigJson { get; private set; } = "";

    /// <summary>True when the dialog was opened to add a new record.</summary>
    public bool IsNew { get; }

    public EditMcpServerWindow(McpServerEntry entry) : this(
        entry.Name, entry.Description, entry.Command, entry.ConfigJson, isNew: false) { }

    public EditMcpServerWindow(
        string? name = null,
        string? description = null,
        string? command = null,
        string? configJson = null,
        bool isNew = true)
    {
        InitializeComponent();
        WindowBackdropHelper.Attach(this, useMica: false);

        IsNew = isNew;
        Title = isNew ? "新建 MCP 服务记录" : "编辑 MCP 服务记录";
        TitleText.Text = Title;
        NameBox.Text = name ?? "";
        DescBox.Text = description ?? "";
        CommandBox.Text = command ?? "";
        ConfigBox.Text = configJson ?? "";

        Loaded += (_, _) =>
        {
            FluentMotionHelper.AnimateDialogEntrance(DialogRoot);
            NameBox.Focus();
        };
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OnFormatConfig(this, e);
            e.Handled = true;
        }
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 MCP 服务端可执行文件",
            Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        CommandBox.Text = dlg.FileName;
        if (string.IsNullOrWhiteSpace(NameBox.Text))
            NameBox.Text = System.IO.Path.GetFileNameWithoutExtension(dlg.FileName);
        GenerateConfig();
    }

    private void GenerateConfig()
    {
        var cmd = CommandBox.Text.Trim();
        if (cmd.Length == 0)
        {
            HintText.Text = "请先填写命令 / 路径。";
            return;
        }

        ConfigBox.Text = new McpServerEntry
        {
            Name = NameBox.Text.Trim(),
            Command = cmd,
        }.BuildConfigFromCommand();
        HintText.Text = "已根据命令生成配置。";
    }

    private void OnGenerateConfig(object sender, RoutedEventArgs e) => GenerateConfig();

    private void OnFormatConfig(object sender, RoutedEventArgs e)
    {
        var text = ConfigBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            HintText.Text = "没有可格式化的 JSON。";
            return;
        }

        if (!TryFormatJson(text, out var formatted, out var error))
        {
            HintText.Text = "格式化失败：" + error;
            AppDialog.Warning("格式化失败", "这段文本不是合法的 JSON。", detail: error, owner: this);
            return;
        }

        ConfigBox.Text = formatted;
        HintText.Text = "已格式化为 2 空格缩进。";
    }

    private static readonly JsonSerializerOptions FormatOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static bool TryFormatJson(string text, out string formatted, out string error)
    {
        formatted = "";
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(text);
            formatted = JsonSerializer.Serialize(doc.RootElement, FormatOptions);
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private void OnCopyConfig(object sender, RoutedEventArgs e)
    {
        var text = ConfigBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            var entry = new McpServerEntry { Name = NameBox.Text.Trim(), Command = CommandBox.Text.Trim() };
            text = entry.BuildConfigFromCommand();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            HintText.Text = "没有可复制的配置。";
            return;
        }

        try
        {
            Clipboard.SetText(text);
            HintText.Text = "配置已复制到剪贴板。";
        }
        catch (Exception ex)
        {
            AppDialog.Warning("复制失败", ex.Message, owner: this);
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            AppDialog.Warning("输入有误", "名称不能为空。", owner: this);
            return;
        }

        ServerName = name;
        Description = DescBox.Text.Trim();
        Command = CommandBox.Text.Trim();
        ConfigJson = ConfigBox.Text;

        if (string.IsNullOrWhiteSpace(ConfigJson) && Command.Length > 0)
            ConfigJson = new McpServerEntry { Name = name, Command = Command }.BuildConfigFromCommand();

        if (!string.IsNullOrWhiteSpace(ConfigJson) &&
            TryFormatJson(ConfigJson, out var normalized, out _))
            ConfigJson = normalized;

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
