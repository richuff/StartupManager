using System.Diagnostics;

namespace StartupManager.Core;

/// <summary>
/// Rough "how soon after logon did this app start" measurement. Windows does not expose
/// Task Manager's impact score; this reports the observed delay for currently running
/// processes instead of inventing a number.
/// </summary>
public static class StartupImpact
{
    /// <returns>Seconds between logon and the process start, or null if not running/unknown.</returns>
    public static int? EstimateLogonDelaySeconds(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var processName = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(processName)) return null;

        var logonTime = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

        try
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                try
                {
                    var delay = (process.StartTime - logonTime).TotalSeconds;
                    if (delay >= 0 && delay < TimeSpan.FromDays(2).TotalSeconds)
                        return (int)Math.Round(delay);
                }
                catch
                {
                    // StartTime is unavailable for elevated/system processes.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch
        {
            // Process enumeration can fail under restricted tokens.
        }

        return null;
    }
}