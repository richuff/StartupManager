using StartupManager.Core.Models;

namespace StartupManager.Core.Providers;

/// <summary>
/// Manages a Startup folder full of .lnk shortcut files. A shortcut present in
/// the folder is "enabled"; disabling moves it out of the Startup tree so it no
/// longer sits in the Startup folder proper. This is important: Windows walks
/// every entry in the Startup folder at logon and "opens" it, so leaving an
/// "a.lnk.disabled" file there makes Windows try to open it on every boot — and
/// leaving a SUB-FOLDER there makes Windows pop an Explorer window at every
/// boot. Disabled shortcuts therefore live under %LocalAppData% instead, which
/// still lets us enumerate and re-enable them without admin rights.
/// </summary>
public class FolderStartupProvider : IStartupProvider
{
    // Legacy suffix used by old builds that renamed shortcuts in place. We still
    // read these (and migrate them on enumerate) for backwards compatibility.
    private const string DisabledExt = ".disabled";
    // Legacy child folder inside the Startup folder. Old builds parked disabled
    // shortcuts here; Windows opened it in Explorer at logon, so we migrate the
    // contents out and delete it.
    private const string LegacyDisabledDirName = ".sm-disabled";
    // External store for disabled shortcuts, keyed by startup location. Living
    // outside the Startup folder is what keeps Explorer from opening it.
    private static readonly string DisabledRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StartupManager", "Disabled");

    public EntryLocation Location { get; }

    public bool CanWrite { get; }

    private readonly string _folderPath;
    private readonly string _disabledDir;
    private readonly string _legacyDisabledDir;

    public FolderStartupProvider(string folderPath, EntryLocation location)
    {
        _folderPath = folderPath;
        // One store per location so the per-user and all-users Startup folders
        // can both hold a disabled shortcut with the same file name.
        _disabledDir = Path.Combine(DisabledRoot, location.ToString());
        _legacyDisabledDir = Path.Combine(folderPath, LegacyDisabledDirName);
        Location = location;
        CanWrite = Directory.Exists(folderPath) && HasWriteAccess(folderPath);
    }

    private static bool HasWriteAccess(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, $".sm_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public IReadOnlyList<StartupEntry> Enumerate()
    {
        var list = new List<StartupEntry>();
        if (!Directory.Exists(_folderPath)) return list;

        // Migrate any legacy ".lnk.disabled" files and the old ".sm-disabled"
        // child folder out of the Startup tree so Windows stops opening them.
        MigrateLegacyDisabled();

        // Enabled: top-level "*.lnk" shortcuts.
        foreach (var file in Directory.EnumerateFiles(_folderPath, "*.lnk"))
            list.Add(DescribeEntry(file, enabled: true));

        // Disabled: shortcuts kept in the external store (plain "*.lnk").
        if (Directory.Exists(_disabledDir))
        {
            foreach (var file in Directory.EnumerateFiles(_disabledDir, "*.lnk"))
                list.Add(DescribeEntry(file, enabled: false));
        }

        return list;
    }

    /// <summary>Move old disabled shortcuts into the external store, then drop
    /// the legacy in-folder child directory. Best effort: never let a migration
    /// hiccup break enumeration.</summary>
    private void MigrateLegacyDisabled()
    {
        if (!Directory.Exists(_folderPath)) return;
        try
        {
            // Old builds renamed the shortcut in place: "Name.lnk.disabled".
            foreach (var file in Directory.EnumerateFiles(_folderPath, "*.lnk" + DisabledExt))
                MoveToDisabledStore(file, Path.GetFileName(file)[..^(".lnk" + DisabledExt).Length] + ".lnk");

            // Older builds parked them in ".sm-disabled" inside the Startup folder.
            if (Directory.Exists(_legacyDisabledDir))
            {
                foreach (var file in Directory.EnumerateFiles(_legacyDisabledDir, "*.lnk"))
                    MoveToDisabledStore(file, Path.GetFileName(file));

                // Windows opens the folder itself at logon, so it has to go.
                try { Directory.Delete(_legacyDisabledDir, recursive: true); } catch { }
            }
        }
        catch { /* best effort */ }
    }

    private void MoveToDisabledStore(string sourceFile, string fileName)
    {
        try
        {
            Directory.CreateDirectory(_disabledDir);
            var dest = Path.Combine(_disabledDir, fileName);
            // If a same-named entry is already stored, the legacy copy is stale.
            if (File.Exists(dest)) { File.Delete(sourceFile); return; }
            File.Move(sourceFile, dest);
        }
        catch { /* leave it; will retry next time */ }
    }

    private StartupEntry DescribeEntry(string file, bool enabled)
    {
        var fileName = Path.GetFileName(file);
        // Whether stored at top level (enabled) or in the child folder (disabled),
        // the file is always a plain "*.lnk" now.
        var entryName = fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".lnk".Length]
            : fileName;

        var read = ShellLinkHelper.Read(file);
        var target = read?.Path;
        var args = read?.Arguments;
        var command = target is null
            ? ""
            : string.IsNullOrEmpty(args) ? target : $"\"{target}\" {args}";
        return new StartupEntry
        {
            Id = StartupEntry.MakeId(Location, entryName),
            Name = entryName,
            Command = command,
            FilePath = target,
            Location = Location,
            Enabled = enabled,
            Source = file,
            Manufacturer = StartupEntry.ResolveManufacturer(target),
        };
    }

    public void SetEnabled(StartupEntry entry, bool enabled)
    {
        if (!CanWrite)
            throw new StartupManagerException($"未写入：没有权限修改 {Location.Describe()}（{_folderPath}）。");

        var fileName = entry.Source is null ? entry.Name + ".lnk" : Path.GetFileName(entry.Source);
        var baseName = fileName.EndsWith(".lnk" + DisabledExt, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^(".lnk" + DisabledExt).Length]
            : fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".lnk".Length]
                : fileName;

        var enabledPath = Path.Combine(_folderPath, baseName + ".lnk");
        var disabledPath = Path.Combine(_disabledDir, baseName + ".lnk");
        if (enabled)
        {
            Directory.CreateDirectory(_folderPath);
            if (File.Exists(disabledPath) && !File.Exists(enabledPath))
                File.Move(disabledPath, enabledPath);
        }
        else
        {
            if (File.Exists(enabledPath))
            {
                Directory.CreateDirectory(_disabledDir);
                // Avoid clobbering an already-disabled entry with the same name.
                if (File.Exists(disabledPath)) File.Delete(enabledPath);
                else File.Move(enabledPath, disabledPath);
            }
        }
    }

    public void Remove(StartupEntry entry)
    {
        if (!CanWrite)
            throw new StartupManagerException($"没有权限修改 {Location.Describe()}。");
        var file = entry.Source;
        if (file is not null && File.Exists(file))
            File.Delete(file);
    }

    public StartupEntry Add(string name, string command, bool enabled)
    {
        if (!CanWrite)
            throw new StartupManagerException(
                $"未写入：没有权限修改 {Location.Describe()}（{_folderPath}）。");
        if (string.IsNullOrWhiteSpace(command))
            throw new StartupManagerException("命令不能为空。");

        var safeName = SanitizeFileName(name);
        try
        {
            if (enabled)
                Directory.CreateDirectory(_folderPath);
            else
                Directory.CreateDirectory(_disabledDir);
        }
        catch (Exception ex)
        {
            throw new StartupManagerException($"未写入：无法创建启动文件夹 —— {ex.Message}");
        }

        var fullPath = enabled
            ? Path.Combine(_folderPath, safeName + ".lnk")
            : Path.Combine(_disabledDir, safeName + ".lnk");

        var (exe, args) = StartupEntry.SplitCommandLine(command);
        if (exe is null || !File.Exists(exe))
            throw new StartupManagerException($"目标可执行文件不存在或无法解析：{command}");

        try
        {
            ShellLinkHelper.Write(fullPath, exe, args);
        }
        catch (Exception ex)
        {
            throw new StartupManagerException($"未写入：创建快捷方式失败 —— {ex.Message}");
        }

        // Read back so a silently-blocked write is never reported as success.
        if (!File.Exists(fullPath))
            throw new StartupManagerException(
                $"写入未生效：快捷方式 “{fullPath}” 未出现在启动文件夹。可能被安全软件拦截。");

        return new StartupEntry
        {
            Id = StartupEntry.MakeId(Location, safeName),
            Name = safeName,
            Command = command,
            FilePath = exe,
            Location = Location,
            Enabled = enabled,
            Source = fullPath,
        };
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (string.IsNullOrEmpty(cleaned)) cleaned = "StartupItem";
        return cleaned;
    }
}
