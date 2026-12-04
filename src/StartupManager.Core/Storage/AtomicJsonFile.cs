using System.Text;
using System.Text.Json;

namespace StartupManager.Core.Storage;

/// <summary>Result of reading a JSON file that keeps its own rolling backup.</summary>
public sealed class JsonReadResult<T>
{
    public T? Value { get; init; }
    public bool Exists { get; init; }
    public bool UsedBackup { get; init; }
    public string? Error { get; init; }

    /// <summary>True when the main file exists but could not be read or parsed.</summary>
    public bool IsCorrupt => Exists && Value is null && Error is not null;
}

/// <summary>
/// Small crash-safe JSON store:
/// - writes to a temporary file in the same directory, then atomically replaces the target;
/// - keeps the previous version as "&lt;path&gt;.bak";
/// - reads the backup automatically when the main file is missing or corrupt,
///   so a truncated write never looks like "no data".
/// </summary>
public static class AtomicJsonFile
{
    public static JsonReadResult<T> Read<T>(string path, JsonSerializerOptions? options = null)
    {
        var backupPath = path + ".bak";

        if (File.Exists(path))
        {
            try
            {
                return new JsonReadResult<T> { Value = ReadFile<T>(path, options), Exists = true };
            }
            catch (Exception ex)
            {
                var backup = TryReadFile<T>(backupPath, options);
                return new JsonReadResult<T>
                {
                    Value = backup,
                    Exists = true,
                    UsedBackup = backup is not null,
                    Error = ex.Message,
                };
            }
        }

        var recovered = TryReadFile<T>(backupPath, options);
        if (recovered is not null)
            return new JsonReadResult<T> { Value = recovered, Exists = false, UsedBackup = true };

        return new JsonReadResult<T> { Exists = false };
    }

    public static void Write<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(
            value, options ?? new JsonSerializerOptions { WriteIndented = true });

        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
                File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else
                File.Move(tmp, path);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static T ReadFile<T>(string path, JsonSerializerOptions? options)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        var json = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("文件为空");

        var value = JsonSerializer.Deserialize<T>(json, options);
        if (value is null)
            throw new InvalidDataException("反序列化结果为空");
        return value;
    }

    private static T? TryReadFile<T>(string path, JsonSerializerOptions? options)
    {
        try
        {
            return File.Exists(path) ? ReadFile<T>(path, options) : default;
        }
        catch
        {
            return default;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}