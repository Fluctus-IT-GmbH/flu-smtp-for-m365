using System.Net;
using System.Text;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flu.SmtpForM365.Tests;

/// <summary>Fehlerpfade der Warteschlange: Dateien fehlen, sind gesperrt oder lassen sich nicht schreiben.</summary>
public class QueueRobustnessTests
{
    private static readonly byte[] Raw = Encoding.ASCII.GetBytes("From: scanner@firma.de\r\nTo: anna@firma.de\r\nSubject: Test\r\n\r\nHallo");

    private static Task<QueueEntry> EnqueueAsync(MailQueue queue) =>
        queue.EnqueueAsync(Raw, new QueueEntry { ReceivedAt = DateTimeOffset.UtcNow, EnvelopeFrom = "scanner@firma.de", Recipients = ["anna@firma.de"] }, default);

    private static MailQueue Restart(AppPaths paths) => new(paths, NullLogger<MailQueue>.Instance);

    /// <summary>Ein Ordner mit dem Namen der Zwischendatei lässt das Schreiben der Begleitdatei scheitern (wie bei voller Platte).</summary>
    private static string BlockMetadata(string dir, string id) => Directory.CreateDirectory(Path.Combine(dir, id + ".json.tmp")).FullName;

    [Fact]
    public async Task MissingMailFileFailsOnceInsteadOfLooping()
    {
        await using var h = new RelayHarness();
        var entry = await EnqueueAsync(h.Queue);
        File.Delete(h.Queue.MessagePath(entry));   // z. B. Virenscanner

        await h.StartAsync();
        await RelayHarness.WaitUntil(() => h.Stats.FailedCount == 1, "Mail nicht als fehlgeschlagen erkannt");
        await Task.Delay(1000);

        Assert.Equal(1, h.Stats.FailedCount);
        Assert.Null(h.Queue.Get(entry.Id));
        Assert.Empty(Directory.GetFiles(h.Paths.QueueDirectory));
        Assert.DoesNotContain(h.Graph.Requests, r => r.Uri.AbsolutePath.EndsWith("/sendMail"));
    }

    [Fact]
    public async Task UnwritableMetadataBacksOffInsteadOfLooping()
    {
        await using var h = new RelayHarness();
        var entry = await EnqueueAsync(h.Queue);
        BlockMetadata(h.Paths.QueueDirectory, entry.Id);

        await h.StartAsync();
        await RelayHarness.WaitUntil(() => h.Worker.LastError is not null, "Fehler nicht vermerkt");
        await Task.Delay(1500);

        var e = h.Queue.Get(entry.Id)!;
        Assert.Equal(QueueState.Pending, e.State);
        Assert.Equal(1, e.Attempts);
        Assert.True(e.NextAttemptAt > DateTimeOffset.UtcNow.AddSeconds(20), "Kein Backoff");
        Assert.Contains("Zustand", h.Worker.LastError);
    }

    [Fact]
    public async Task RetryKeepsMailWhenMetadataCannotBeWritten()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-retry-").FullName);
        try
        {
            var queue = Restart(paths);
            var entry = await EnqueueAsync(queue);
            Assert.NotNull(queue.MarkFailed(entry.Id, "Test"));

            var block = BlockMetadata(paths.QueueDirectory, entry.Id);
            Assert.ThrowsAny<Exception>(() => queue.Retry(entry.Id));
            Directory.Delete(block);

            var restarted = Restart(paths);
            var e = Assert.Single(restarted.Snapshot());
            Assert.Equal(QueueState.Failed, e.State);
            Assert.True(File.Exists(restarted.MessagePath(e)));
        }
        finally { Directory.Delete(paths.DataDirectory, true); }
    }

    [Fact]
    public async Task MarkFailedKeepsMailWhenMetadataCannotBeWritten()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-markfailed-").FullName);
        try
        {
            var queue = Restart(paths);
            var entry = await EnqueueAsync(queue);

            var block = BlockMetadata(paths.FailedDirectory, entry.Id);
            Assert.ThrowsAny<Exception>(() => queue.MarkFailed(entry.Id, "Test"));
            Directory.Delete(block);

            var restarted = Restart(paths);
            var e = Assert.Single(restarted.Snapshot());
            Assert.Equal(QueueState.Pending, e.State);
            Assert.True(File.Exists(restarted.MessagePath(e)));
            Assert.Empty(Directory.GetFiles(paths.FailedDirectory));
        }
        finally { Directory.Delete(paths.DataDirectory, true); }
    }

    /// <summary>Absturz zwischen den Schritten von MarkFailed bzw. Retry: Die Mail bleibt in genau einem Zustand erhalten.</summary>
    [Theory]
    [InlineData("failed-json-written")]   // MarkFailed: neue Begleitdatei geschrieben, Mail noch nicht verschoben
    [InlineData("eml-moved")]             // MarkFailed: Mail verschoben, alte Begleitdatei noch da
    public async Task CrashDuringMarkFailedKeepsMail(string state)
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-crash-").FullName);
        try
        {
            var queue = Restart(paths);
            var entry = await EnqueueAsync(queue);
            var queueJson = Path.Combine(paths.QueueDirectory, entry.Id + ".json");
            File.Copy(queueJson, Path.Combine(paths.FailedDirectory, entry.Id + ".json"));
            if (state == "eml-moved")
                File.Move(Path.Combine(paths.QueueDirectory, entry.Id + ".eml"), Path.Combine(paths.FailedDirectory, entry.Id + ".eml"));

            var restarted = Restart(paths);
            var e = Assert.Single(restarted.Snapshot());
            Assert.Equal(state == "eml-moved" ? QueueState.Failed : QueueState.Pending, e.State);
            Assert.True(File.Exists(restarted.MessagePath(e)));
            Assert.Equal(2, Directory.GetFiles(paths.QueueDirectory).Length + Directory.GetFiles(paths.FailedDirectory).Length);
        }
        finally { Directory.Delete(paths.DataDirectory, true); }
    }

    [Fact]
    public async Task LockedMetadataAtStartKeepsMail()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-locked-").FullName);
        try
        {
            var entry = await EnqueueAsync(Restart(paths));
            var json = Path.Combine(paths.QueueDirectory, entry.Id + ".json");

            using (new FileStream(json, FileMode.Open, FileAccess.Read, FileShare.None))   // z. B. Virenscanner beim Start
            {
                var locked = Restart(paths);
                Assert.Empty(locked.Snapshot());
                Assert.Equal(1, locked.UnreadableCount);
                Assert.True(File.Exists(Path.Combine(paths.QueueDirectory, entry.Id + ".eml")));
            }

            var restarted = Restart(paths);
            Assert.Equal(entry.Id, Assert.Single(restarted.Snapshot()).Id);
            Assert.Equal(0, restarted.UnreadableCount);
        }
        finally { Directory.Delete(paths.DataDirectory, true); }
    }

    [Fact]
    public void MissingMailFileIsPermanent()
    {
        var (permanent, _, _) = QueueWorker.Classify(new FileNotFoundException("weg"));
        Assert.True(permanent);
    }
}

/// <summary>Von Hand geänderte, beschädigte oder unvollständige config.json.</summary>
public class SettingsLoadTests : IDisposable
{
    private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("relaytest-config-").FullName);

    public void Dispose() => Directory.Delete(_paths.DataDirectory, true);

    private SettingsStore Load(string json)
    {
        File.WriteAllText(_paths.ConfigFile, json);
        return new SettingsStore(_paths, NullLogger<SettingsStore>.Instance);
    }

    [Fact]
    public void InvalidValuesAreReplacedBySafeOnes()
    {
        var store = Load("""{ "smtp": { "allowList": ["0.0.0.0/0", "192.168.1.0/24"] }, "delivery": { "parallelism": 0 } }""");

        Assert.Equal(["192.168.1.0/24"], store.Current.Smtp.AllowList);
        Assert.Equal(new DeliverySettings().Parallelism, store.Current.Delivery.Parallelism);
        Assert.Equal(2, store.LoadProblems.Count);
        Assert.Contains(SecurityChecks.Run(_paths, store.Current, default!, store.LoadProblems), c => c.Title == "Konfiguration" && c.Level == CheckLevel.Error);
    }

    [Fact]
    public void AllowListNeverAcceptsPrefixZero()
    {
        Assert.False(new IpAllowList(["0.0.0.0/0"]).IsAllowed(IPAddress.Parse("203.0.113.7")));
        Assert.False(new IpAllowList(["::/0"]).IsAllowed(IPAddress.Parse("2001:db8::1")));
    }

    [Fact]
    public void DamagedFileIsKeptAsCopy()
    {
        const string damaged = """{ "smtp": { "allowList": ["192.168""";
        var store = Load(damaged);

        Assert.False(store.Current.Graph.IsConfigured);
        Assert.Contains("gesichert", Assert.Single(store.LoadProblems));
        var copy = Assert.Single(Directory.GetFiles(_paths.DataDirectory, "config.json.defekt-*"));
        Assert.Equal(damaged, File.ReadAllText(copy));

        // Eine gültige Konfiguration speichern beendet die Meldung.
        Assert.Empty(store.Save(store.Current with { Smtp = store.Current.Smtp with { AllowList = ["192.168.1.0/24"] } }));
        Assert.Empty(store.LoadProblems);
    }

    [Fact]
    public void NullListsAreTolerated()
    {
        var store = Load("""{ "smtp": { "allowList": null }, "notifications": { "recipients": null }, "delivery": { "senderMappings": [null] } }""");

        Assert.Empty(store.LoadProblems);
        Assert.Empty(store.Current.Smtp.AllowList);
        Assert.Empty(store.Current.Notifications.Recipients);
        Assert.Empty(store.Current.Delivery.SenderMappings);

        var errors = store.Save(new RelaySettings { Smtp = new SmtpSettings { AllowList = null! }, Delivery = null! });
        Assert.Empty(errors);
    }

    [Fact]
    public void SaveKeepsPreviousVersionAsBackup()
    {
        var store = new SettingsStore(_paths, NullLogger<SettingsStore>.Instance);
        Assert.Empty(store.Save(new RelaySettings { Smtp = new SmtpSettings { AllowList = ["10.0.0.1"] } }));
        Assert.Empty(store.Save(new RelaySettings { Smtp = new SmtpSettings { AllowList = ["10.0.0.2"] } }));

        Assert.Contains("10.0.0.1", File.ReadAllText(_paths.ConfigFile + ".bak"));
        Assert.Contains("10.0.0.2", File.ReadAllText(_paths.ConfigFile));
        Assert.False(File.Exists(_paths.ConfigFile + ".tmp"));
    }
}
