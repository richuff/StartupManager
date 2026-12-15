using StartupManager.Core.Storage;

namespace StartupManager.Core.Hanami;

/// <summary>
/// 花见（Hanami）中转服务的接入配置。与 MCP 记录一样存放在
/// %LOCALAPPDATA%\StartupManager 下，无需管理员权限。
/// </summary>
public sealed class HanamiSettings
{
    /// <summary>服务地址，例如 http://127.0.0.1:3000 或 http://192.168.1.10:3000。
    /// 留空表示尚未配置，此时右键上传与剪贴板同步都不可用。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>服务端 HANAMI_PASSWORD；留空表示服务端未启用密码。</summary>
    public string Password { get; set; } = "";

    /// <summary>同步到花见时展示的设备名（服务端会截断到 32 字符）。</summary>
    public string DeviceName { get; set; } = Environment.MachineName;

    /// <summary>是否把复制的文本自动上传到花见剪贴板。</summary>
    public bool ClipboardSyncEnabled { get; set; }

    /// <summary>短于此长度的文本不上传，避免把零散字符刷进服务器。</summary>
    public int MinClipboardLength { get; set; } = 8;

    /// <summary>登录成功后的 hanami_sid 会话，缓存下来避免每次上传都重新登录。</summary>
    public string SessionCookie { get; set; } = "";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl);

    public HanamiSettings Clone() => (HanamiSettings)MemberwiseClone();
}

/// <summary>
/// 花见配置的读写。沿用 <see cref="AtomicJsonFile"/> 的原子写入与备份恢复，
/// 与其他本地存储保持一致。
/// </summary>
public static class HanamiSettingsStore
{
    public static string StoreFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StartupManager", "hanami-settings.json");

    public static HanamiSettings Load()
        => Normalize(AtomicJsonFile.Read<HanamiSettings>(StoreFilePath).Value ?? new HanamiSettings());

    public static void Save(HanamiSettings settings)
        => AtomicJsonFile.Write(StoreFilePath, Normalize(settings));

    private static HanamiSettings Normalize(HanamiSettings settings)
    {
        settings.BaseUrl = (settings.BaseUrl ?? "").Trim();
        settings.Password ??= "";
        settings.DeviceName = string.IsNullOrWhiteSpace(settings.DeviceName)
            ? Environment.MachineName
            : settings.DeviceName.Trim();
        if (settings.DeviceName.Length > 32) settings.DeviceName = settings.DeviceName[..32];
        settings.MinClipboardLength = Math.Clamp(settings.MinClipboardLength, 1, 1000);
        settings.SessionCookie ??= "";
        return settings;
    }
}