using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using StartupManager.Core.Models;

namespace StartupManager.Core.Providers;

/// <summary>
/// Scheduled tasks that run at logon or boot, read from `schtasks /query /xml`.
/// The Task Scheduler COM root folder is not accessible to every token, and the
/// task XML files under %WINDIR%\System32\Tasks are ACL-protected; schtasks returns
/// exactly the tasks the current user may see, including root-level ones.
/// Read-only: changing a task requires Task Scheduler.
/// </summary>
public sealed class ScheduledTaskProvider : ReadOnlyStartupProvider
{
    private static readonly object CacheLock = new();
    private static List<StartupEntry>? _cache;
    private static DateTime _cacheAt;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    public override EntryLocation Location => EntryLocation.ScheduledTask;

    public override IReadOnlyList<StartupEntry> Enumerate()
    {
        lock (CacheLock)
        {
            if (_cache is not null && DateTime.UtcNow - _cacheAt < CacheTtl)
                return _cache;
        }

        var list = ReadFromSchtasks();

        lock (CacheLock)
        {
            _cache = list;
            _cacheAt = DateTime.UtcNow;
        }

        return list;
    }

    private static List<StartupEntry> ReadFromSchtasks()
    {
        var list = new List<StartupEntry>();

        string output;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/query /xml",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            using var process = Process.Start(psi);
            if (process is null) return list;

            output = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return list;
            }

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return list;
        }
        catch
        {
            return list;
        }

        return Parse(output);
    }

    /// <summary>Parse `schtasks /query /xml` output (exposed for tests).</summary>
    internal static List<StartupEntry> Parse(string output)
    {
        var list = new List<StartupEntry>();

        // schtasks emits <Tasks>, then per-task XML declarations. Strip those declarations
        // so the whole output becomes one parseable document.
        output = Regex.Replace(output, @"<\?xml[^>]*\?>", "");

        XDocument document;
        try { document = XDocument.Parse(output); }
        catch { return list; }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var task in document.Descendants().Where(e => e.Name.LocalName == "Task"))
        {
            try
            {
                var triggers = task.Descendants()
                    .Where(e => e.Name.LocalName is "LogonTrigger" or "BootTrigger")
                    .ToList();
                if (triggers.Count == 0) continue;

                // A disabled trigger means the task will not fire at logon/boot.
                var hasActiveTrigger = triggers.Any(trigger =>
                    !string.Equals(
                        trigger.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value,
                        "false", StringComparison.OrdinalIgnoreCase));
                if (!hasActiveTrigger) continue;

                var uri = task.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "URI")?.Value;
                if (string.IsNullOrWhiteSpace(uri)) continue;

                // Task Manager's "Startup" tab does not list Windows' own maintenance tasks.
                if (uri.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!seen.Add(uri)) continue;

                var settings = task.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "Settings");
                var enabledText = settings?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value;
                var enabled = !string.Equals(enabledText, "false", StringComparison.OrdinalIgnoreCase);

                var exec = task.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "Exec");
                var command = exec?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "Command")?.Value ?? "";
                var arguments = exec?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "Arguments")?.Value;
                var fullCommand = string.IsNullOrWhiteSpace(arguments)
                    ? command
                    : $"{command} {arguments}";

                if (string.IsNullOrWhiteSpace(fullCommand)) continue;

                list.Add(new StartupEntry
                {
                    Id = StartupEntry.MakeId(EntryLocation.ScheduledTask, uri),
                    Name = uri,
                    Command = fullCommand,
                    FilePath = StartupEntry.TryExtractExecutable(fullCommand),
                    Location = EntryLocation.ScheduledTask,
                    Enabled = enabled,
                    Source = "Task Scheduler",
                    Manufacturer = StartupEntry.ResolveManufacturer(fullCommand),
                });
            }
            catch
            {
                // Skip a malformed task instead of dropping the whole list.
            }
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }
}