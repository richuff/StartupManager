using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace StartupManager.Gui;

/// <summary>
/// 监听系统剪贴板：收到 WM_CLIPBOARDUPDATE（Ctrl+C / 复制 / 剪切都会触发）后读出文本，
/// 去重并按长度过滤，再交给宿主注入的 <see cref="Upload"/> 同步到花见。
/// </summary>
internal sealed class ClipboardSync : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxBytes = 15 * 1024; // 服务端 /api/clipboard 的 JSON 请求体上限为 16 KB

    // 密码管理器等会设置这两个格式，表示“不要监听/同步这段内容”。
    private const string ExcludeFormatName = "ExcludeClipboardContentFromMonitorProcessing";
    private const string IgnoreFormatName = "Clipboard Viewer Ignore";

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    private readonly IntPtr _hwnd;
    private readonly bool _listening;
    private string? _lastUploaded;

    public ClipboardSync(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _listening = hwnd != IntPtr.Zero && AddClipboardFormatListener(hwnd);
    }

    /// <summary>由宿主注入的实际上传逻辑（调用花见 /api/clipboard）。</summary>
    public Func<string, Task>? Upload { get; set; }

    public bool Enabled { get; set; }

    /// <summary>短于此长度的文本不上传。</summary>
    public int MinLength { get; set; } = 8;

    /// <summary>跳过、失败等提示文案（在 UI 线程触发）。</summary>
    public event Action<string>? StatusChanged;

    public bool IsListening => _listening;

    /// <summary>在窗口 WndProc 中转发消息；返回 true 表示是本类关心的消息。</summary>
    public bool HandleMessage(int msg)
    {
        if (msg != WM_CLIPBOARDUPDATE) return false;
        if (!Enabled || !_listening) return true;

        try
        {
            HandleClipboardUpdate();
        }
        catch (ExternalException)
        {
            // 剪贴板被其他进程占用（CLIPBRD_E_CANT_OPEN），本次忽略即可。
        }

        return true;
    }

    private void HandleClipboardUpdate()
    {
        if (IsExcluded()) return;
        if (!Clipboard.ContainsText()) return;

        var text = Clipboard.GetText();
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length < Math.Max(1, MinLength)) return;

        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            StatusChanged?.Invoke($"剪贴板文本超过 {MaxBytes / 1024} KB，已跳过。");
            return;
        }

        if (text == _lastUploaded) return; // 同一段内容不重复上传

        _lastUploaded = text;
        if (Upload is { } upload)
            _ = RunUploadAsync(upload, text);
    }

    private async Task RunUploadAsync(Func<string, Task> upload, string text)
    {
        try
        {
            await upload(text);
        }
        catch
        {
            _lastUploaded = null; // 失败后允许下次复制同一段内容时重试
        }
    }

    private static bool IsExcluded()
    {
        var exclude = RegisterClipboardFormat(ExcludeFormatName);
        if (exclude != 0 && IsClipboardFormatAvailable(exclude)) return true;

        var ignore = RegisterClipboardFormat(IgnoreFormatName);
        return ignore != 0 && IsClipboardFormatAvailable(ignore);
    }

    public void Dispose()
    {
        if (_listening) RemoveClipboardFormatListener(_hwnd);
    }
}