using StartupManager.Core.Models;
using StartupManager.Core.Storage;

namespace StartupManager.Core;

public sealed class SnapshotEntry
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public EntryLocation Location { get; init; }
    public string Command { get; init; } = "";
    public bool Enabled { get; init; }
    public int DelaySeconds { get; init; }
}

public sealed class SnapshotDocument
{
    public int SchemaVersion { get; init; } = 1;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public List<SnapshotEntry> Entries { get; init; } = new();
}

public sealed class SnapshotRestoreResult
{
    public int Total { get; init; }
    public int Changed { get; init; }
    public int Unchanged { get; init; }
    public int Missing { get; init; }
    public int Failed { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Capture enable/disable state (and delayed seconds) so a bad cleanup can be undone.
/// Restore never recreates deleted entries; it only flips the state of entries that
/// still exist, which keeps rollback predictable and safe.
/// </summary>
public sealed class SnapshotService
{
    private readonly StartupService _service;

    public SnapshotService(StartupService service) => _service = service;

    public SnapshotDocument Capture()
        => new()
        {
            Entries = _service.GetAllEntries()
                .Select(e => new SnapshotEntry
                {
                    Id = e.Id,
                    Name = e.Name,
                    Location = e.Location,
                    Command = e.Command,
                    Enabled = e.Enabled,
                    DelaySeconds = e.DelaySeconds,
                })
                .ToList(),
        };

    public void Save(string path, SnapshotDocument? document = null)
        => AtomicJsonFile.Write(path, document ?? Capture());

    public SnapshotDocument Load(string path)
    {
        var result = AtomicJsonFile.Read<SnapshotDocument>(path);
        if (result.Value is null)
            throw new StartupManagerException($"无法读取快照：{result.Error ?? "文件不存在"}");
        return result.Value;
    }

    public SnapshotRestoreResult Restore(SnapshotDocument document)
    {
        var current = _service.GetAllEntries().ToDictionary(e => e.Id, StringComparer.Ordinal);
        var changed = 0;
        var unchanged = 0;
        var missing = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var saved in document.Entries)
        {
            if (!current.TryGetValue(saved.Id, out var entry))
            {
                missing++;
                continue;
            }

            var isChanged = entry.Enabled != saved.Enabled;
            var delayChanged = entry.Location == EntryLocation.Delayed &&
                               entry.DelaySeconds != saved.DelaySeconds;

            if (!isChanged && !delayChanged)
            {
                unchanged++;
                continue;
            }

            try
            {
                if (isChanged)
                    _service.SetEnabled(entry, saved.Enabled);
                if (delayChanged)
                    _service.SetDelay(entry, saved.DelaySeconds);
                changed++;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{saved.Name}: {ex.Message}");
            }
        }

        return new SnapshotRestoreResult
        {
            Total = document.Entries.Count,
            Changed = changed,
            Unchanged = unchanged,
            Missing = missing,
            Failed = failed,
            Errors = errors,
        };
    }
}