using StartupManager.Core.Providers;
using StartupManager.Core.Storage;

namespace StartupManager.Tests;

public class DelayedManifestTests
{
    [Fact]
    public void Corrupt_manifest_recovers_previous_version_instead_of_empty_list()
    {
        var dir = TestPaths.NewDir("delayed");
        var manifest = Path.Combine(dir, "manifest.json");
        var exe = Path.Combine(dir, "app.exe");
        File.WriteAllText(exe, "");

        DelayedStartupProvider.UseManifestPathForTests(manifest);
        try
        {
            var first = new[]
            {
                new { Name = "A", Command = exe, Enabled = true, DelaySeconds = 0, Order = 0 },
            };
            var second = new[]
            {
                new { Name = "A", Command = exe, Enabled = true, DelaySeconds = 0, Order = 0 },
                new { Name = "B", Command = exe, Enabled = true, DelaySeconds = 10, Order = 1 },
            };

            AtomicJsonFile.Write(manifest, first);
            AtomicJsonFile.Write(manifest, second); // .bak now holds the first version

            File.WriteAllText(manifest, "not json at all");

            var entries = new DelayedStartupProvider().Enumerate();

            var only = Assert.Single(entries);
            Assert.Equal("A", only.Name);
        }
        finally
        {
            DelayedStartupProvider.UseManifestPathForTests(null);
            Directory.Delete(dir, recursive: true);
        }
    }
}