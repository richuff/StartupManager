using StartupManager.Core.Models;

namespace StartupManager.Core.Providers;

/// <summary>
/// Base for sources we can enumerate but intentionally do not modify (services,
/// scheduled tasks). Mutations fail with a pointer to the Windows management tool.
/// </summary>
public abstract class ReadOnlyStartupProvider : IStartupProvider
{
    public abstract EntryLocation Location { get; }

    public bool CanWrite => false;

    public abstract IReadOnlyList<StartupEntry> Enumerate();

    public void SetEnabled(StartupEntry entry, bool enabled)
        => throw new StartupManagerException(
            $"{Location.Describe()} 为只读视图，请使用 Windows 自带工具修改。");

    public void Remove(StartupEntry entry)
        => throw new StartupManagerException(
            $"{Location.Describe()} 为只读视图，请使用 Windows 自带工具修改。");

    public StartupEntry Add(string name, string command, bool enabled)
        => throw new StartupManagerException(
            $"{Location.Describe()} 为只读视图，请使用 Windows 自带工具修改。");
}