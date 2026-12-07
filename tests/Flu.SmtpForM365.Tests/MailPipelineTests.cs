using System.Diagnostics;
using System.Net;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace Flu.SmtpForM365.Tests;

/// <summary>Weckrufe, Message-ID, Empfängergrenze, Absender und Entwurfsweg.</summary>
public class MailPipelineTests
{
    private static MimeMessage Mail(string subject = "Test")
    {
        var msg = new MimeMessage { Subject = subject };
        msg.From.Add(new MailboxAddress("Scanner", "scanner@firma.de"));
        msg.To.Add(MailboxAddress.Parse("anna@firma.de"));
        msg.Body = new TextPart("plain") { Text = "Hallo" };
        return msg;
    }

    private static bool IsSendMail(RecordedRequest r) => r.Uri.AbsolutePath.EndsWith("/sendMail");

    private static MimeMessage Sent(RecordedRequest r) => MimeMessage.Load(new MemoryStream(Convert.FromBase64String(r.Text)));

    // N4
    [Fact]
    public async Task SecondMailAfterADeliveryIsPickedUpQuickly()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        await h.SendAsync(Mail("Erste"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Erste Mail nicht zugestellt");

        // Früher verbrauchte ein verwaister Warter den Weckruf: Die zweite Mail wartete bis zu 5 Sekunden.
        var sw = Stopwatch.StartNew();
        await h.SendAsync(Mail("Zweite"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 2, "Zweite Mail nicht zugestellt");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2.5), $"Zweite Mail erst nach {sw.Elapsed.TotalSeconds:0.0} s zugestellt.");
    }

    // N2
    [Fact]
    public async Task MissingMessageIdIsFixedAtReceiptAndKeptAcrossAttempts()
    {
        await using var h = new RelayHarness();
        var calls = 0;
        h.Graph.SendMailResponse = () => Interlocked.Increment(ref calls) == 1
            ? FakeGraphHandler.Json(HttpStatusCode.ServiceUnavailable, """{"error":{"code":"ServiceUnavailable","message":"kurz weg"}}""")
            : new HttpResponseMessage(HttpStatusCode.Accepted);
        await h.StartAsync();

        var msg = Mail();
        msg.Headers.Remove(HeaderId.MessageId);
        await h.SendAsync(msg);

        await RelayHarness.WaitUntil(() => h.Queue.Snapshot() is [{ LastError: not null } e] && !h.Queue.IsDelivering(e.Id), "Erster Versuch nicht gescheitert");
        var entry = Assert.Single(h.Queue.Snapshot());
        Assert.False(string.IsNullOrEmpty(entry.MessageId));

        // Steht in der Begleitdatei und übersteht damit einen Neustart.
        Assert.Equal(entry.MessageId, new MailQueue(h.Paths, NullLogger<MailQueue>.Instance).Get(entry.Id)?.MessageId);

        Assert.Equal(QueueActionResult.Done, h.Queue.Retry(entry.Id));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Zweiter Versuch nicht zugestellt");

        var ids = h.Graph.Requests.Where(IsSendMail).Select(r => Sent(r).MessageId).ToList();
        Assert.Equal(2, ids.Count);
        Assert.All(ids, id => Assert.Equal(entry.MessageId, id));
    }

    [Fact]
    public async Task ExistingMessageIdIsKeptAndNothingIsStored()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        var msg = Mail();
        msg.MessageId = "eigene-id@firma.de";
        await h.SendAsync(msg);
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt");

        Assert.Equal("eigene-id@firma.de", Sent(Assert.Single(h.Graph.Requests)).MessageId);
    }

    [Fact]
    public void PrepareUsesTheStoredMessageIdOnlyWhenTheMailHasNone()
    {
        var without = Mail();
        without.Headers.Remove(HeaderId.MessageId);
        MessagePreparer.Prepare(without, "scanner@firma.de", ["anna@firma.de"], new DeliverySettings(), messageId: "fest@relay.test");
        Assert.Equal("fest@relay.test", without.MessageId);

        var with = Mail();
        with.MessageId = "eigene@firma.de";
        MessagePreparer.Prepare(with, "scanner@firma.de", ["anna@firma.de"], new DeliverySettings(), messageId: "fest@relay.test");
        Assert.Equal("eigene@firma.de", with.MessageId);
    }

    // N10a
    [Fact]
    public async Task MoreThan500RecipientsAreRejectedAtSmtp()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        await h.SendAsync(Mail("500"), Enumerable.Range(1, 500).Select(i => $"r{i}@firma.de"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail mit 500 Empfängern nicht zugestellt");

        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => h.SendAsync(Mail("501"), Enumerable.Range(1, 501).Select(i => $"r{i}@firma.de")));
        Assert.Equal(554, (int)ex.StatusCode);
        Assert.Contains("500", ex.Message);
        Assert.Equal((0, 0), h.Queue.Counts());
        Assert.Single(h.Graph.Requests);
    }

    // N10b
    [Fact]
    public void UnparseableEnvelopeSenderWithoutFromHeaderIsPermanent()
    {
        const string bad = "kaputt@@firma.de";
        var parse = Assert.ThrowsAny<ParseException>(() => MailboxAddress.Parse(bad));
        Assert.True(QueueWorker.Classify(parse).Permanent);

        var msg = Mail();
        msg.From.Clear();
        msg.Headers.Remove(HeaderId.From);
        var ex = Assert.Throws<DeliveryRejectedException>(() => MessagePreparer.Prepare(msg, bad, ["anna@firma.de"], new DeliverySettings()));
        Assert.Contains(bad, ex.Message);
        Assert.True(QueueWorker.Classify(ex).Permanent);
    }

    // N3a
    private sealed class DraftHarness : IDisposable
    {
        private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("relaytest-").FullName);
        public FakeGraphHandler Graph { get; } = new();
        public RelayDelivery Delivery { get; }
        public List<DraftProgress?> Saved { get; } = [];

        public DraftHarness(Func<DeliverySettings, DeliverySettings> configure)
        {
            var settings = new SettingsStore(_paths, NullLogger<SettingsStore>.Instance);
            var s = new RelaySettings
            {
                Graph = new GraphSettings { GraphBaseUrl = "https://graph.test/v1.0/" },
                Delivery = configure(new DeliverySettings { AllowedSenders = ["@firma.de"] }),
            };
            Assert.Empty(settings.Save(s));
            Delivery = new RelayDelivery(new GraphMailClient(new HttpClient(Graph), new FakeTokens(), settings), settings, NullLogger<RelayDelivery>.Instance);
        }

        public Task<DeliveryPath> DeliverAsync(QueueEntry entry)
        {
            var raw = new MemoryStream();
            Mail().WriteTo(raw);
            raw.Position = 0;
            return Delivery.DeliverAsync(entry, raw, p => { Saved.Add(p); return Task.CompletedTask; }, CancellationToken.None);
        }

        public void Dispose()
        {
            try { Directory.Delete(_paths.DataDirectory, true); } catch { /* egal */ }
        }
    }

    private static QueueEntry RequestedDraft(string draftId) => new()
    {
        Id = "test",
        EnvelopeFrom = "scanner@firma.de",
        Recipients = ["anna@firma.de"],
        Draft = new DraftProgress { Mailbox = "scanner@firma.de", DraftId = draftId, UploadedAttachments = [0], SendRequested = true },
    };

    private static DeliverySettings MappedElsewhere(DeliverySettings d) =>
        d with { LargeMessagesEnabled = true, SenderMappings = [new SenderMapping { From = "scanner@firma.de", Mailbox = "neu@firma.de" }] };

    [Fact]
    public async Task RequestedDraftThatIsGoneCountsAsSentEvenAfterTheMappingChanged()
    {
        using var d = new DraftHarness(MappedElsewhere);

        Assert.Equal(DeliveryPath.Draft, await d.DeliverAsync(RequestedDraft("schon-gesendet")));

        var req = Assert.Single(d.Graph.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Contains("/users/scanner%40firma.de/messages/schon-gesendet", req.Uri.AbsoluteUri);
    }

    [Fact]
    public async Task RequestedDraftThatStillExistsIsSentFromItsOwnMailbox()
    {
        using var d = new DraftHarness(MappedElsewhere);

        Assert.Equal(DeliveryPath.Draft, await d.DeliverAsync(RequestedDraft("draft1")));

        var reqs = d.Graph.Requests.ToList();
        Assert.DoesNotContain(reqs, r => r.Uri.AbsoluteUri.Contains("neu%40firma.de"));
        Assert.DoesNotContain(reqs, r => r.Method == HttpMethod.Delete);
        Assert.EndsWith("/users/scanner%40firma.de/messages/draft1/send", reqs.Last().Uri.AbsoluteUri);
        Assert.Equal(2, reqs.Count);
    }

    // N11
    [Fact]
    public async Task OnlyOneLargeMailIsClaimedAtATime()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-").FullName);
        try
        {
            var queue = new MailQueue(paths, NullLogger<MailQueue>.Instance);
            var large = new byte[RelayLimits.DirectSendMaxBytes + 1];
            var entry = new QueueEntry { ReceivedAt = DateTimeOffset.UtcNow, EnvelopeFrom = "scanner@firma.de", Recipients = ["anna@firma.de"] };
            await queue.EnqueueAsync(large, entry, default);
            await queue.EnqueueAsync(large, entry, default);
            await queue.EnqueueAsync(new byte[100], entry, default);

            var now = DateTimeOffset.UtcNow.AddSeconds(1);
            var first = queue.ClaimDue(now, 5);
            Assert.Equal(2, first.Count);
            Assert.Single(first, MailQueue.IsLarge);

            Assert.Empty(queue.ClaimDue(now, 5, allowLarge: false));
            Assert.Single(queue.ClaimDue(now, 5));
        }
        finally
        {
            try { Directory.Delete(paths.DataDirectory, true); } catch { /* egal */ }
        }
    }
}
