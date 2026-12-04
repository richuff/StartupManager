using Microsoft.Win32;
using StartupManager.Core.Models;
using StartupManager.Core.Providers;

namespace StartupManager.Core;

/// <summary>
/// The façade the CLI and GUI both use. It aggregates every provider, exposes
/// unified enumeration / toggle / add / remove, computes statistics, and hosts
/// the delayed-launch entry point.
/// </summary>
public class StartupService
{
    private readonly List<IStartupProvider> _providers = new();
    private readonly QueueManager _queueManager;
    private readonly McpServerManager _mcpServers;

    public IReadOnlyList<IStartupProvider> Providers => _providers;

    public QueueManager Queues => _queueManager;

    /// <summary>Locally recorded MCP servers (name + description + config JSON).</summary>
    public McpServerManager McpServers => _mcpServers;

    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOnceSubKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";

    public StartupService() : this(null) { }

    /// <param name="queueStorePath">Optional explicit queue manifest path; null uses the default %LocalAppData% store.</param>
    /// <param name="directQueueWrite">Overwrite the queue file in place instead of temp-file + move.</param>
    public StartupService(string? queueStorePath, bool directQueueWrite = false)
    {
        _queueManager = new QueueManager(
            string.IsNullOrWhiteSpace(queueStorePath) ? QueueManager.StoreFilePath : queueStorePath,
            directQueueWrite);
        _queueManager.Load();

        _mcpServers = new McpServerManager(
            McpServerManager.StoreFilePath, directQueueWrite);
        _mcpServers.Load();

        // 64-bit and 32-bit HKLM views are separate; enumerate both so apps registered
        // under WOW6432Node are not invisible. HKCU\...\Run is not redirected.
        var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);

        _providers.Add(new RegistryStartupProvider(
            Registry.CurrentUser, RunSubKey,
            EntryLocation.CurrentUserRun, isRunOnce: false,
            TryOpenStartupApproved(RegistryHive.CurrentUser, "Run")));
        _providers.Add(new RegistryStartupProvider(
            Registry.LocalMachine, RunSubKey,
            EntryLocation.LocalMachineRun, isRunOnce: false,
            TryOpenStartupApproved(RegistryHive.LocalMachine, "Run")));
        _providers.Add(new RegistryStartupProvider(
            hklm32, RunSubKey,
            EntryLocation.LocalMachineRun32, isRunOnce: false,
            TryOpenStartupApproved(RegistryHive.LocalMachine, "Run32")));
        _providers.Add(new RegistryStartupProvider(
            Registry.CurrentUser, RunOnceSubKey,
            EntryLocation.CurrentUserRunOnce, isRunOnce: true));
        _providers.Add(new RegistryStartupProvider(
            Registry.LocalMachine, RunOnceSubKey,
            EntryLocation.LocalMachineRunOnce, isRunOnce: true));
        _providers.Add(new RegistryStartupProvider(
            hklm32, RunOnceSubKey,
            EntryLocation.LocalMachineRunOnce32, isRunOnce: true));

        _providers.Add(new FolderStartupProvider(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            EntryLocation.StartupFolder));
        _providers.Add(new FolderStartupProvider(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            EntryLocation.CommonStartupFolder));

        _providers.Add(new DelayedStartupProvider());

        // Read-only coverage: scheduled tasks and auto-start services. These appear in
        // the list and align the picture with Autoruns/Task Scheduler, but changes are
        // delegated to the Windows management tools.
        _providers.Add(new ScheduledTaskProvider());
        _providers.Add(new ServiceStartupProvider());
    }

    /// <summary>
    /// Task Manager's per-entry enable/disable record. Missing or unreadable keys are
    /// treated as "no override" instead of failing enumeration.
    /// </summary>
    private static RegistryKey? TryOpenStartupApproved(RegistryHive hive, string subKey)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            var path = $@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\{subKey}";

            // Task Manager keeps its enable/disable record in this key. It must be opened
            // writable, otherwise "enable" can move the value back to Run but the stale
            // 0x03 record keeps the entry looking disabled forever.
            try
            {
                var writable = baseKey.OpenSubKey(path, writable: true);
                if (writable is not null) return writable;
            }
            catch
            {
                // Fall through to a read-only view (e.g. HKLM without elevation).
            }

            return baseKey.OpenSubKey(path, writable: false);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<StartupEntry> GetAllEntries()
    {
        // Shell COM (used by the Startup-folder provider) must run on an STA thread.
        StartupEntry[]? result = null;
        var thread = new Thread(() =>
        {
            var all = new List<StartupEntry>();
            foreach (var p in _providers)
                all.AddRange(p.Enumerate());
            result = all.OrderBy(e => e.Location).ThenBy(e => e.Name).ToArray();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result ?? Array.Empty<StartupEntry>();
    }

    public StartupStats ComputeStats()
    {
        var entries = GetAllEntries();
        var perLocation = new Dictionary<EntryLocation, LocationStat>();
        foreach (var e in entries)
        {
            if (!perLocation.TryGetValue(e.Location, out var stat))
            {
                stat = new LocationStat { Total = 0, Enabled = 0 };
                perLocation[e.Location] = stat;
            }
            stat.Total++;
            if (e.Enabled) stat.Enabled++;
        }

        var uptimeMs = Environment.TickCount64;
        return new StartupStats
        {
            Total = entries.Count,
            Enabled = entries.Count(e => e.Enabled),
            Disabled = entries.Count(e => !e.Enabled),
            DelayedCount = entries.Count(e => e.Location == EntryLocation.Delayed),
            Uptime = TimeSpan.FromMilliseconds(uptimeMs),
            PerLocation = perLocation,
        };
    }

    private IStartupProvider? ProviderFor(EntryLocation location)
        => _providers.FirstOrDefault(p => p.Location == location);

    public void SetEnabled(StartupEntry entry, bool enabled)
    {
        var provider = ProviderFor(entry.Location)
            ?? throw new StartupManagerException("找不到对应的启动位置。");
        provider.SetEnabled(entry, enabled);
    }

    public void Remove(StartupEntry entry)
    {
        var provider = ProviderFor(entry.Location)
            ?? throw new StartupManagerException("找不到对应的启动位置。");
        provider.Remove(entry);
    }

    public StartupEntry Add(EntryLocation location, string name, string command, bool enabled)
    {
        var provider = ProviderFor(location)
            ?? throw new StartupManagerException("不支持的启动位置。");
        return provider.Add(name, command, enabled);
    }

    public void SetDelay(StartupEntry entry, int delaySeconds)
    {
        if (entry.Location != EntryLocation.Delayed)
            throw new StartupManagerException("只有延迟启动项可以设置延迟。");
        var delayed = (DelayedStartupProvider)ProviderFor(EntryLocation.Delayed)!;
        delayed.SetDelay(entry, delaySeconds);
    }

    // ---- delayed-startup convenience API ----

    public IReadOnlyList<StartupEntry> GetDelayedEntries()
        => _providers.OfType<DelayedStartupProvider>().First().Enumerate();

    public bool IsDelayedSelfStarterInstalled()
        => DelayedStartupProvider.IsSelfStarterInstalled();

    public void SetDelayedSelfStarter(bool enabled)
        => DelayedStartupProvider.SetSelfStarter(enabled);

    /// <summary>True if there is at least one delayed entry.</summary>
    public bool HasDelayedEntries()
        => GetDelayedEntries().Count > 0;

    /// <summary>
    /// Launch the enabled delayed entries right now (for testing), without
    /// waiting for the next logon. Mirrors RunDelayedLauncher but callable.
    /// </summary>
    public void LaunchDelayedNow()
        => DelayedStartupProvider.LaunchAllDelayed();

    /// <summary>Headless entry used by the injected self-start Run value.</summary>
    public static void RunDelayedLauncher()
    {
        DelayedStartupProvider.LaunchAllDelayed();
    }

    /// <summary>True if the current process is elevated (administrator).</summary>
    public static bool IsAdministrator()
    {
        try
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
