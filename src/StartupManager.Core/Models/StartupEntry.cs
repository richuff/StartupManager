using System.Diagnostics;

namespace StartupManager.Core.Models;

/// <summary>
/// A single auto-start entry, normalized across registry keys and
/// the Startup folders so the UI/CLI can treat them uniformly.
/// </summary>
public class StartupEntry
{
    /// <summary>Stable id = location + "|" + name.</summary>
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary>Full command line as stored.</summary>
    public string Command { get; init; } = "";

    /// <summary>Best-effort parsed executable path (may be null).</summary>
    public string? FilePath { get; init; }

    public EntryLocation Location { get; init; }

    public bool Enabled { get; init; }

    /// <summary>For Delayed entries: seconds to wait after logon.</summary>
    public int DelaySeconds { get; init; }

    /// <summary>Original source, e.g. registry subkey path or folder path.</summary>
    public string? Source { get; init; }

    public string? Manufacturer { get; init; }

    /// <summary>Human-readable (Chinese) description of the entry's location.</summary>
    public string LocationText => Location.Describe();

    /// <summary>Scheduled tasks and services are shown for completeness but cannot be changed here.</summary>
    public bool IsReadOnly => Location is EntryLocation.ScheduledTask or EntryLocation.Service;

    public static string MakeId(EntryLocation location, string name) => $"{location}|{name}";

    /// <summary>Attempt to resolve the company name from the target file.</summary>
    public static string? ResolveManufacturer(string? command)
    {
        var path = TryExtractExecutable(command);
        if (path is null) return null;
        try
        {
            if (!File.Exists(path)) return null;
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.CompanyName) ? null : info.CompanyName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Split a command line into the executable and its arguments.
    ///
    /// Quoted executables are unambiguous. For unquoted commands we first trust the
    /// first token; when that is not an existing file we look for the longest prefix
    /// that is, so "C:\Program Files\App\app.exe -x" is not truncated to "C:\Program".
    /// </summary>
    public static (string? Exe, string? Args) SplitCommandLine(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return (null, null);
        var trimmed = command.Trim();

        if (trimmed.StartsWith("\"", StringComparison.Ordinal))
        {
            var close = trimmed.IndexOf('"', 1);
            if (close < 0)
                return (ExpandExecutable(trimmed[1..]), null);

            var quotedExe = trimmed[1..close];
            var quotedArgs = trimmed[(close + 1)..].Trim();
            return (ExpandExecutable(quotedExe), quotedArgs.Length == 0 ? null : quotedArgs);
        }

        var split = FindExecutableSplit(trimmed);
        var exe = trimmed[..split].Trim();
        var args = trimmed[split..].Trim();
        return (ExpandExecutable(exe), args.Length == 0 ? null : args);
    }

    /// <summary>Return the executable portion of a command line (never includes arguments).</summary>
    public static string? TryExtractExecutable(string? command)
        => SplitCommandLine(command).Exe;

    private static string? ExpandExecutable(string exe)
    {
        var expanded = Environment.ExpandEnvironmentVariables(exe.Trim());
        return expanded.Length == 0 ? null : expanded;
    }

    /// <summary>Index where the executable token ends and the arguments begin.</summary>
    private static int FindExecutableSplit(string trimmed)
    {
        var firstSpace = trimmed.IndexOf(' ');
        if (firstSpace < 0) return trimmed.Length;

        var firstToken = trimmed[..firstSpace];
        if (LooksLikeExistingFile(firstToken)) return firstSpace;

        // Unquoted path containing spaces: try progressively longer prefixes.
        for (var i = firstSpace + 1; i < trimmed.Length; i++)
        {
            if (trimmed[i] != ' ') continue;
            if (LooksLikeExistingFile(trimmed[..i])) return i;
        }

        return firstSpace; // bare command resolved via PATH: keep the first token
    }

    private static bool LooksLikeExistingFile(string candidate)
    {
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(candidate.Trim());
            return expanded.Length > 0 && File.Exists(expanded);
        }
        catch
        {
            return false;
        }
    }
}
