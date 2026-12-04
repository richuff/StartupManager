using StartupManager.Core;
using StartupManager.Core.Models;
using StartupManager.Core.Security;
using StartupManager.Core.Storage;

namespace StartupManager.Tests;

public class ProductFeatureTests
{
    [Fact]
    public void Pre_cancelled_queue_does_not_launch_anything()
    {
        var queue = new StartupQueue { Name = "cancel-test" };
        queue.Items.Add(new QueueItem
        {
            Name = "notepad",
            Command = "notepad.exe",
            Enabled = true,
            DelaySeconds = 0,
            Order = 0,
        });

        var events = new List<QueueManager.QueueRunProgress>();
        var progress = new InlineProgress<QueueManager.QueueRunProgress>(events.Add);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        QueueManager.StartQueue(queue, progress, cts.Token);

        Assert.Contains(events, e =>
            e.State == QueueManager.QueueRunState.Finished &&
            e.Message is not null && e.Message.Contains("已取消"));
        Assert.DoesNotContain(events, e => e.State == QueueManager.QueueRunState.Launched);
    }

    [Fact]
    public void Snapshot_document_round_trips_through_atomic_store()
    {
        var dir = TestPaths.NewDir("snapshot");
        var path = Path.Combine(dir, "snapshot.json");

        try
        {
            var document = new SnapshotDocument
            {
                Entries =
                {
                    new SnapshotEntry
                    {
                        Id = "CurrentUserRun|demo",
                        Name = "demo",
                        Location = EntryLocation.CurrentUserRun,
                        Command = @"C:\demo.exe",
                        Enabled = false,
                        DelaySeconds = 0,
                    },
                },
            };

            AtomicJsonFile.Write(path, document);
            var loaded = AtomicJsonFile.Read<SnapshotDocument>(path);

            Assert.NotNull(loaded.Value);
            var entry = Assert.Single(loaded.Value!.Entries);
            Assert.Equal("CurrentUserRun|demo", entry.Id);
            Assert.False(entry.Enabled);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Signature_check_does_not_throw_for_system_binary()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");

        if (!File.Exists(path))
            Assert.Skip("notepad.exe not present");

        var info = SignatureVerifier.Verify(path);

        Assert.NotEqual(SignatureStatus.Unavailable, info.Status);
    }

    [Fact]
    public void Scheduled_task_parser_keeps_logon_and_boot_tasks()
    {
        const string xml = """
            <Tasks>
            <!-- \RootTask -->
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\RootTask</URI></RegistrationInfo>
              <Triggers><LogonTrigger /></Triggers>
              <Settings><Enabled>false</Enabled></Settings>
              <Actions Context="Author">
                <Exec><Command>C:\Tools\app.exe</Command><Arguments>--start</Arguments></Exec>
              </Actions>
            </Task>
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\Microsoft\BootTask</URI></RegistrationInfo>
              <Triggers><BootTrigger /></Triggers>
              <Settings><Enabled>true</Enabled></Settings>
              <Actions Context="Author"><Exec><Command>C:\Tools\boot.exe</Command></Exec></Actions>
            </Task>
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\DailyTask</URI></RegistrationInfo>
              <Triggers><TimeTrigger /></Triggers>
              <Settings><Enabled>true</Enabled></Settings>
              <Actions Context="Author"><Exec><Command>C:\Tools\daily.exe</Command></Exec></Actions>
            </Task>
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\DisabledTriggerTask</URI></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>false</Enabled></LogonTrigger></Triggers>
              <Settings><Enabled>true</Enabled></Settings>
              <Actions Context="Author"><Exec><Command>C:\Tools\never.exe</Command></Exec></Actions>
            </Task>
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><URI>\Microsoft\Windows\Defrag\ScheduledDefrag</URI></RegistrationInfo>
              <Triggers><BootTrigger /></Triggers>
              <Settings><Enabled>true</Enabled></Settings>
              <Actions Context="Author"><Exec><Command>C:\Windows\defrag.exe</Command></Exec></Actions>
            </Task>
            </Tasks>
            """;

        var entries = StartupManager.Core.Providers.ScheduledTaskProvider.Parse(xml);

        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Name == @"\RootTask" && !e.Enabled &&
                                      e.Command == @"C:\Tools\app.exe --start");
        Assert.Contains(entries, e => e.Name == @"\Microsoft\BootTask" && e.Enabled);
        Assert.DoesNotContain(entries, e => e.Name == @"\DailyTask");
        Assert.DoesNotContain(entries, e => e.Name == @"\DisabledTriggerTask");
        Assert.DoesNotContain(entries, e => e.Name.Contains(@"\Microsoft\Windows\"));
    }

    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}