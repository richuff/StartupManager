using System.Threading;
using Microsoft.Win32;
using StartupManager.Core.Models;
using StartupManager.Core.Storage;

namespace StartupManager.Core.Providers;

/// <summary>
/// Manages "delayed" startup entries entirely within this tool, with NO
/// dependency on the Windows Task Scheduler (which needs a NuGet package and
/// is unavailable offline). We store a JSON manifest under AppData and inject a
/// single self-start entry into the current user's Run key; on logon the
/// tool's delay-launcher wakes up, waits per-item, then launches each target.
/// </summary>
public class DelayedStartupProvider : IStartupProvider
{
    private static readonly string DefaultManifestDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StartupManager", "Delayed");
    private static readonly string DefaultManifestPath = Path.Combine(DefaultManifestDir, "manifest.json");

    private static string? _manifestPathOverride;

    /// <summary>Active manifest path (tests may redirect it).</summary>
    internal static string ManifestPath => _manifestPathOverride ?? DefaultManifestPath;

    /// <summary>Redirect the manifest for isolated tests. Pass null to restore the default.</summary>
    internal static void UseManifestPathForTests(string? path) => _manifestPathOverride = path;

    private static readonly Mutex LauncherMutex = new(false, @"Local\StartupManager.DelayedLauncher");

    public EntryLocation Location => EntryLocation.Delayed;

    public bool CanWrite => true;

    private static List<DelayedRecord> ReadManifest()
    {
        var result = AtomicJsonFile.Read<List<DelayedRecord>>(ManifestPath);

        if (result.Value is not null)
        {
            if (result.UsedBackup)
                Log($"清单损坏或缺失，已从备份恢复（{result.Error ?? "主文件不存在"}）。");
            return result.Value;
        }

        if (result.Error is not null)
            Log($"清单读取失败，未加载任何延迟项：{result.Error}");
        return new List<DelayedRecord>();
    }

    private static void WriteManifest(List<DelayedRecord> records)
        => AtomicJsonFile.Write(ManifestPath, records);

    public IReadOnlyList<StartupEntry> Enumerate()
    {
        return ReadManifest().OrderBy(r => r.Order).ThenBy(r => r.Name).Select(r => new StartupEntry
        {
            Id = StartupEntry.MakeId(Location, r.Name),
            Name = r.Name,
            Command = r.Command,
            FilePath = StartupEntry.SplitCommandLine(r.Command).Exe,
            Location = Location,
            Enabled = r.Enabled,
            DelaySeconds = r.DelaySeconds,
            Source = ManifestPath,
            Manufacturer = StartupEntry.ResolveManufacturer(r.Command),
        }).ToList();
    }

    public void SetEnabled(StartupEntry entry, bool enabled)
    {
        var records = ReadManifest();
        var rec = records.FirstOrDefault(r => r.Name == entry.Name);
        if (rec is not null)
        {
            rec.Enabled = enabled;
            WriteManifest(records);
        }
    }

    public void Remove(StartupEntry entry)
    {
        var records = ReadManifest();
        records.RemoveAll(r => r.Name == entry.Name);
        WriteManifest(records);
        if (records.Count == 0) UninstallSelfStarter();
    }

    public StartupEntry Add(string name, string command, bool enabled)
    {
        var records = ReadManifest();
        var existing = records.FirstOrDefault(r => r.Name == name);
        if (existing is not null)
            throw new StartupManagerException($"名为 “{name}” 的延迟启动项已存在。");
        var (exe, _) = StartupEntry.SplitCommandLine(command);
        if (exe is null || !File.Exists(exe))
            throw new StartupManagerException($"目标可执行文件不存在或无法解析：{command}");
        records.Add(new DelayedRecord
        {
            Name = name,
            Command = command,
            Enabled = enabled,
            DelaySeconds = entry_DefaultDelay,
            Order = records.Count, // append to the end by default
        });
        WriteManifest(records);
        InstallSelfStarter();
        return new StartupEntry
        {
            Id = StartupEntry.MakeId(Location, name),
            Name = name,
            Command = command,
            FilePath = exe,
            Location = Location,
            Enabled = enabled,
            DelaySeconds = entry_DefaultDelay,
            Source = ManifestPath,
        };
    }

    private const int entry_DefaultDelay = 30;

    /// <summary>Change the delay (seconds) for an existing delayed entry.</summary>
    public void SetDelay(StartupEntry entry, int delaySeconds)
    {
        if (delaySeconds < 0) delaySeconds = 0;
        var records = ReadManifest();
        var rec = records.FirstOrDefault(r => r.Name == entry.Name);
        if (rec is not null)
        {
            rec.DelaySeconds = delaySeconds;
            WriteManifest(records);
        }
    }

    /// <summary>
    /// Called by the delay-launcher: actually start every enabled delayed entry.
    /// Each item waits its own configured delay measured from login time
    /// (absolute delay), not chained cumulatively.
    ///
    /// A per-session mutex prevents two launchers (logon + manual "launch now")
    /// from starting the same programs twice, and every outcome is written to
    /// %LocalAppData%\StartupManager\Logs\delayed.log instead of being swallowed.
    /// </summary>
    public static void LaunchAllDelayed()
    {
        var ownsMutex = false;
        try
        {
            ownsMutex = LauncherMutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // Previous launcher died without releasing it; we own it now.
            ownsMutex = true;
        }

        if (!ownsMutex)
        {
            Log("另一个延迟启动器正在运行，本次跳过。");
            return;
        }

        try
        {
            var records = ReadManifest().Where(r => r.Enabled).ToList();
            var start = DateTime.UtcNow;

            foreach (var r in records)
            {
                var elapsed = (DateTime.UtcNow - start).TotalSeconds;
                var wait = (int)(r.DelaySeconds - elapsed);
                if (wait > 0)
                    Thread.Sleep(TimeSpan.FromSeconds(wait));

                try
                {
                    var (exe, args) = StartupEntry.SplitCommandLine(r.Command);
                    if (exe is null)
                    {
                        Log($"跳过「{r.Name}」：命令为空或无法解析。");
                        continue;
                    }

                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = args ?? "",
                        UseShellExecute = true,
                        WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal,
                    };
                    System.Diagnostics.Process.Start(psi);
                    Log($"已启动「{r.Name}」：{r.Command}");
                }
                catch (Exception ex)
                {
                    Log($"启动失败「{r.Name}」：{QueueManager.DescribeLaunchError(ex)}");
                }
            }
        }
        finally
        {
            if (ownsMutex) LauncherMutex.ReleaseMutex();
        }
    }

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StartupManager", "Logs", "delayed.log");

    /// <summary>Best-effort diagnostics: stderr plus a rotating-by-day log file.</summary>
    private static void Log(string message)
    {
        try
        {
            Console.Error.WriteLine($"[DelayedStartup] {message}");
        }
        catch { /* no console in GUI mode */ }

        try
        {
            var dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* logging must never break launching */ }
    }

    /// <summary>Install / remove the injected self-start entry. Public so the GUI can toggle it.</summary>
    public static void SetSelfStarter(bool enabled)
    {
        if (enabled) InstallSelfStarter();
        else UninstallSelfStarter();
    }

    /// <summary>True if the self-start Run value exists and points at this tool.</summary>
    public static bool IsSelfStarterInstalled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
            var v = key?.GetValue("StartupManagerDelayed") as string;
            return !string.IsNullOrWhiteSpace(v);
        }
        catch { return false; }
    }

    /// <summary>
    /// Install a single self-start entry (current-user Run) that launches this
    /// tool's delay-launcher in headless mode.
    /// </summary>
    private static void InstallSelfStarter()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.SetValue("StartupManagerDelayed",
                $"\"{SelfStarterExe()}\" --delayed-launch", RegistryValueKind.String);
        }
        catch { /* best effort */ }
    }

    private static void UninstallSelfStarter()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue("StartupManagerDelayed", throwOnMissingValue: false);
        }
        catch { /* best effort */ }
    }

    /// <summary>Path to the CLI/GUI executable that hosts the delay-launcher.</summary>
    private static string SelfStarterExe()
    {
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) return exe;
        return System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "dotnet";
    }

    private class DelayedRecord
    {
        public string Name { get; set; } = "";
        public string Command { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public int DelaySeconds { get; set; } = 30;
        public int Order { get; set; } = 0;
    }
}
