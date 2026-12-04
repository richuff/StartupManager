using System.Text.Json;
using StartupManager.Core;
using StartupManager.Core.Models;

namespace StartupManager.Tests;

public class QueueConcurrencyTests
{
    [Fact]
    public void Stale_manager_does_not_overwrite_another_managers_queue()
    {
        var dir = TestPaths.NewDir("queues");
        var path = Path.Combine(dir, "queues.json");

        try
        {
            var a = new QueueManager(path);
            a.Load();

            var b = new QueueManager(path);
            b.Load();

            a.AddQueue("A");
            b.AddQueue("B");

            var fresh = new QueueManager(path);
            fresh.Load();

            Assert.Equal(2, fresh.Queues.Count);
            Assert.Contains(fresh.Queues, q => q.Name == "A");
            Assert.Contains(fresh.Queues, q => q.Name == "B");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Legacy_bare_array_store_still_loads()
    {
        var dir = TestPaths.NewDir("queues");
        var path = Path.Combine(dir, "queues.json");

        try
        {
            var legacy = new List<StartupQueue> { new() { Name = "Legacy" } };
            File.WriteAllText(path, JsonSerializer.Serialize(legacy));

            var manager = new QueueManager(path);
            manager.Load();

            var queue = Assert.Single(manager.Queues);
            Assert.Equal("Legacy", queue.Name);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}