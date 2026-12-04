using StartupManager.Core.Storage;

namespace StartupManager.Tests;

public class AtomicJsonFileTests
{
    [Fact]
    public void Corrupt_main_file_recovers_from_backup()
    {
        var dir = TestPaths.NewDir("atomic");
        var path = Path.Combine(dir, "data.json");

        try
        {
            AtomicJsonFile.Write(path, new List<string> { "one" });
            AtomicJsonFile.Write(path, new List<string> { "one", "two" });

            Assert.True(File.Exists(path + ".bak"));

            File.WriteAllText(path, "{ this is not json");

            var result = AtomicJsonFile.Read<List<string>>(path);

            Assert.True(result.UsedBackup);
            Assert.NotNull(result.Error);
            Assert.NotNull(result.Value);
            Assert.Equal(new[] { "one" }, result.Value!);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Missing_file_reports_not_exists()
    {
        var dir = TestPaths.NewDir("atomic");
        try
        {
            var result = AtomicJsonFile.Read<List<string>>(Path.Combine(dir, "missing.json"));

            Assert.False(result.Exists);
            Assert.Null(result.Value);
            Assert.Null(result.Error);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}