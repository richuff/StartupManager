using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using StartupManager.Core.Models;

namespace StartupManager.Core.Providers;

/// <summary>
/// Auto-start Windows services and drivers, read from the registry so no SCM
/// elevation is needed just to look. Start=2 (automatic) only; drivers are
/// included because they also run at boot. Mutation is intentionally disabled.
/// </summary>
public sealed class ServiceStartupProvider : ReadOnlyStartupProvider
{
    private static readonly object CacheLock = new();
    private static List<StartupEntry>? _cache;
    private static DateTime _cacheAt;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    public override EntryLocation Location => EntryLocation.Service;

    public override IReadOnlyList<StartupEntry> Enumerate()
    {
        lock (CacheLock)
        {
            if (_cache is not null && DateTime.UtcNow - _cacheAt < CacheTtl)
                return _cache;
        }

        var list = ReadServices();

        lock (CacheLock)
        {
            _cache = list;
            _cacheAt = DateTime.UtcNow;
        }

        return list;
    }

    private static List<StartupEntry> ReadServices()
    {
        var list = new List<StartupEntry>();

        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (services is null) return list;

            foreach (var keyName in services.GetSubKeyNames())
            {
                try
                {
                    using var key = services.OpenSubKey(keyName);
                    if (key is null) continue;

                    // Start: 0 boot, 1 system, 2 automatic, 3 manual, 4 disabled.
                    if (key.GetValue("Start") is not int start || start is not (0 or 1 or 2))
                        continue;

                    var imagePath = key.GetValue("ImagePath")?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(imagePath)) continue;

                    var displayName = key.GetValue("DisplayName")?.ToString();
                    var type = key.GetValue("Type") is int t ? t : 0;
                    var isDriver = (type & 0x10) == 0;
                    var friendlyName = ResolveDisplayName(displayName);

                    list.Add(new StartupEntry
                    {
                        Id = StartupEntry.MakeId(EntryLocation.Service, keyName),
                        Name = friendlyName ?? keyName,
                        Command = imagePath,
                        FilePath = StartupEntry.TryExtractExecutable(imagePath),
                        Location = EntryLocation.Service,
                        Enabled = true,
                        Source = $@"HKLM\SYSTEM\CurrentControlSet\Services\{keyName}" + (isDriver ? " (driver)" : ""),
                        Manufacturer = StartupEntry.ResolveManufacturer(imagePath),
                    });
                }
                catch
                {
                    // Individual keys can be unreadable/protected; skip them.
                }
            }
        }
        catch
        {
            // Registry access failure means an empty read-only view, not a crash.
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    /// <summary>
    /// Service DisplayName is often an indirect string such as
    /// "@%SystemRoot%\System32\StorSvc.dll,-100"; resolve it for a readable name.
    /// </summary>
    private static string? ResolveDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!raw.StartsWith("@", StringComparison.Ordinal)) return raw;

        try
        {
            var buffer = new StringBuilder(1024);
            return SHLoadIndirectString(raw, buffer, buffer.Capacity, IntPtr.Zero) == 0
                ? buffer.ToString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(
        string source, StringBuilder outBuffer, int outBufferSize, IntPtr reserved);
}