using Microsoft.Win32;
using StartupManager.Core.Providers;

namespace StartupManager.Core.Hanami;

/// <summary>
/// 注册/移除文件右键的「上传到花见」。同时安装两处入口，覆盖 Windows 11 的两套菜单：
/// 1. 旧版 shell 动词（HKCU\Software\Classes\*\shell），出现在「显示更多选项」/Shift+F10；
/// 2. 「共享对象（发送到）」快捷方式，出现在 Win11 新版右键菜单里。
/// 都只写当前用户，不需要管理员权限。
/// </summary>
public static class ExplorerMenuInstaller
{
    private const string MenuKeyPath = @"Software\Classes\*\shell\HanamiUpload";
    private const string CommandPath = "上传到花见";
    private const string UploadSwitch = "--upload-file";

    public static string MenuText => CommandPath;

    /// <summary>「发送到」菜单里的快捷方式（Win11 新版右键菜单的「共享对象」）。</summary>
    public static string SendToShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "SendTo", MenuText + ".lnk");

    /// <summary>当前进程的可执行文件（右键菜单会把文件路径作为参数交给它）。</summary>
    public static string? ExecutablePath => Environment.ProcessPath;

    /// <summary>两处入口都已就绪才算安装完成。</summary>
    public static bool IsInstalled => HasShellVerb && File.Exists(SendToShortcutPath);

    private static bool HasShellVerb
    {
        get
        {
            try
            {
                using var command = Registry.CurrentUser.OpenSubKey(MenuKeyPath + @"\command");
                var value = command?.GetValue(null) as string;
                return !string.IsNullOrWhiteSpace(value) &&
                       value.Contains(UploadSwitch, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>写入右键菜单项；<paramref name="executablePath"/> 默认取当前进程。</summary>
    public static void Install(string? executablePath = null)
    {
        var exe = executablePath ?? ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new StartupManagerException("找不到启动项管理器的可执行文件，无法注册右键菜单。");

        using var menu = Registry.CurrentUser.CreateSubKey(MenuKeyPath, writable: true)
                         ?? throw new StartupManagerException("无法写入注册表（HKCU\\Software\\Classes）。");

        menu.SetValue(null, CommandPath);
        menu.SetValue("MUIVerb", CommandPath);
        menu.SetValue("Icon", $"\"{exe}\",0");
        menu.SetValue("MultiSelectModel", "Single");
        menu.SetValue("Position", "Bottom");

        using var command = menu.CreateSubKey("command", writable: true)
                            ?? throw new StartupManagerException("无法写入右键菜单命令项。");
        command.SetValue(null, $"\"{exe}\" {UploadSwitch} \"%1\"");

        // 「发送到」快捷方式不带参数：资源管理器会把选中的文件路径接在命令后面。
        var sendToDir = Path.GetDirectoryName(SendToShortcutPath);
        if (!string.IsNullOrEmpty(sendToDir)) Directory.CreateDirectory(sendToDir);
        ShellLinkHelper.Write(SendToShortcutPath, exe, null);
    }

    public static void Uninstall()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(MenuKeyPath, throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            throw new StartupManagerException("移除右键菜单失败：" + ex.Message, ex);
        }

        try
        {
            if (File.Exists(SendToShortcutPath)) File.Delete(SendToShortcutPath);
        }
        catch (Exception ex)
        {
            throw new StartupManagerException("移除「发送到」快捷方式失败：" + ex.Message, ex);
        }
    }
}