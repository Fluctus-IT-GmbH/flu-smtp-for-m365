using System.Net;
using System.Text;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace Flu.SmtpForM365.Tests;

/// <summary>Absender in der Kopfzeile: wird schon beim SMTP-Empfang geprüft.</summary>
public class HeaderFromTests
{
    private static MimeMessage Mail(params string[] from)
    {
        var msg = new MimeMessage { Subject = "Test" };
        foreach (var f in from) msg.From.Add(MailboxAddress.Parse(f));
        msg.To.Add(MailboxAddress.Parse("anna@firma.de"));
        msg.Body = new TextPart("plain") { Text = "Hallo" };
        return msg;
    }

    private static async Task SendWithEnvelopeAsync(RelayHarness h, MimeMessage msg)
    {
        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", h.Port, MailKit.Security.SecureSocketOptions.None);
        await client.SendAsync(FormatOptions.Default,
            new MailKit.SendRequest(msg, MailboxAddress.Parse("scanner@firma.de"), [MailboxAddress.Parse("anna@firma.de")]));
        await client.DisconnectAsync(true);
    }

    [Fact]
    public async Task ForeignHeaderFromIsRejectedAtSmtp()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => SendWithEnvelopeAsync(h, Mail("fremd@andere.de")));
        Assert.Equal(550, (int)ex.StatusCode);
        Assert.Contains("fremd@andere.de", ex.Message);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task SecondSenderIsRejectedAtSmtp()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => SendWithEnvelopeAsync(h, Mail("scanner@firma.de", "fremd@andere.de")));
        Assert.Equal(550, (int)ex.StatusCode);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task SecondFromHeaderIsRejectedAtSmtp()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        var msg = Mail("scanner@firma.de");
        msg.Headers.Add(HeaderId.From, "fremd@andere.de");
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => SendWithEnvelopeAsync(h, msg));
        Assert.Equal(550, (int)ex.StatusCode);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task AllowedHeaderFromIsAccepted()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        await SendWithEnvelopeAsync(h, Mail("Scanner <scanner@firma.de>"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt");
    }

    [Fact]
    public void PreparerRejectsSecondSender()
    {
        // Schutz auch für Mails, die vor dem Update in die Warteschlange kamen.
        var msg = Mail("scanner@firma.de", "fremd@andere.de");
        var delivery = new DeliverySettings { AllowedSenders = ["@firma.de"] };
        Assert.Throws<DeliveryRejectedException>(() => MessagePreparer.Prepare(msg, "scanner@firma.de", ["anna@firma.de"], delivery));
    }
}

/// <summary>Löschen und Erneut senden, während eine Mail gerade zugestellt wird.</summary>
public class QueueDeliveryLockTests : IDisposable
{
    private static readonly byte[] Raw = Encoding.ASCII.GetBytes("From: scanner@firma.de\r\nTo: anna@firma.de\r\nSubject: Test\r\n\r\nHallo");
    private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("relaytest-lock-").FullName);

    public void Dispose() => Directory.Delete(_paths.DataDirectory, true);

    private Task<QueueEntry> EnqueueAsync(MailQueue queue) =>
        queue.EnqueueAsync(Raw, new QueueEntry { ReceivedAt = DateTimeOffset.UtcNow, EnvelopeFrom = "scanner@firma.de", Recipients = ["anna@firma.de"] }, default);

    [Fact]
    public async Task MailInDeliveryCannotBeDeletedOrRetried()
    {
        var queue = new MailQueue(_paths, NullLogger<MailQueue>.Instance);
        var entry = await EnqueueAsync(queue);

        var claimed = Assert.Single(queue.ClaimDue(DateTimeOffset.UtcNow.AddSeconds(1), 5));
        Assert.Equal(entry.Id, claimed.Id);
        Assert.Empty(queue.ClaimDue(DateTimeOffset.UtcNow.AddSeconds(1), 5));   // kein zweiter Worker

        Assert.Equal(QueueActionResult.Busy, queue.Delete(entry.Id, out var removed));
        Assert.Null(removed);
        Assert.Equal(QueueActionResult.Busy, queue.Retry(entry.Id));
        Assert.True(File.Exists(queue.MessagePath(entry)));

        queue.EndDelivery(entry.Id);
        Assert.Equal(QueueActionResult.Done, queue.Delete(entry.Id, out removed));
        Assert.Equal(entry.Id, removed?.Id);
        Assert.Equal(QueueActionResult.NotFound, queue.Delete(entry.Id, out _));
        Assert.Empty(Directory.GetFiles(_paths.QueueDirectory));
    }

    [Fact]
    public async Task FailedMailForgetsItsDraft()
    {
        var queue = new MailQueue(_paths, NullLogger<MailQueue>.Instance);
        var entry = await EnqueueAsync(queue);
        queue.Update(entry with { Draft = new DraftProgress { Mailbox = "scanner@firma.de", DraftId = "draft1" } });

        var failed = queue.MarkFailed(entry.Id, "kaputt");
        Assert.Null(failed?.Draft);

        // Auch nach einem Neustart: „Erneut senden“ beginnt ohne den (gelöschten) Entwurf.
        var reloaded = new MailQueue(_paths, NullLogger<MailQueue>.Instance);
        Assert.Null(Assert.Single(reloaded.Snapshot()).Draft);
    }
}

/// <summary>Anmelde- und Graph-Adresse: nur Microsoft, damit Anmeldung und Token nicht an fremde Server gehen.</summary>
public class EndpointValidationTests : IDisposable
{
    private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("relaytest-endpoint-").FullName);

    public void Dispose() => Directory.Delete(_paths.DataDirectory, true);

    [Theory]
    [InlineData("https://login.microsoftonline.com/", true)]
    [InlineData("https://login.microsoftonline.us/", true)]
    [InlineData("https://LOGIN.microsoftonline.com", true)]
    [InlineData("https://login.test/", true)]
    [InlineData("http://localhost:5000/", true)]
    [InlineData("http://login.microsoftonline.com/", false)]
    [InlineData("https://login.microsoftonline.com.evil.example/", false)]
    [InlineData("https://evil.example/", false)]
    [InlineData("https://user@login.microsoftonline.com/", false)]
    [InlineData("", false)]
    public void AuthorityHostMustBeMicrosoft(string url, bool ok) =>
        Assert.Equal(ok, SettingsStore.IsMicrosoftEndpoint(url, SettingsStore.AuthorityHosts));

    [Fact]
    public void ForeignAuthorityHostIsRejectedOnSaveAndReplacedOnLoad()
    {
        var store = new SettingsStore(_paths, NullLogger<SettingsStore>.Instance);
        var errors = store.Save(new RelaySettings { Graph = new GraphSettings { AuthorityHost = "https://evil.example/" } });
        Assert.Contains(errors, e => e.Contains("Anmeldeadresse"));

        File.WriteAllText(_paths.ConfigFile, """{ "graph": { "authorityHost": "https://evil.example/", "graphBaseUrl": "https://evil.example/v1.0/" } }""");
        var loaded = new SettingsStore(_paths, NullLogger<SettingsStore>.Instance);
        Assert.Equal("https://login.microsoftonline.com/", loaded.Current.Graph.AuthorityHost);
        Assert.Equal("https://graph.microsoft.com/v1.0/", loaded.Current.Graph.GraphBaseUrl);
        Assert.NotEmpty(loaded.LoadProblems);
    }

    [Theory]
    [InlineData("S-1-1-0", true)]
    [InlineData("S-1-5-11", true)]
    [InlineData("S-1-5-32-545", true)]
    [InlineData("S-1-5-21-1111-2222-3333-513", true)]
    [InlineData("S-1-5-21-1111-2222-3333-515", true)]
    [InlineData("S-1-5-21-1111-2222-3333-512", false)]
    [InlineData("S-1-5-21-1111-2222-3333-4513", false)]
    [InlineData("S-1-5-32-544", false)]
    public void BroadAdminGroupsAreRecognized(string sid, bool broad) => Assert.Equal(broad, Flu.SmtpForM365.Web.AdminAccess.IsBroad(sid));

    [Fact]
    public void BroadAdminGroupShowsUpAsError()
    {
        var access = new Flu.SmtpForM365.Web.AdminAccess([@"FIRMA\Domänen-Benutzer", "S-1-5-21-1-2-3-1105"],
            NullLogger<Flu.SmtpForM365.Web.AdminAccess>.Instance, _ => "S-1-5-21-1-2-3-513");
        Assert.Equal([@"FIRMA\Domänen-Benutzer"], access.BroadGroups);

        var checks = Flu.SmtpForM365.Security.SecurityChecks.Run(_paths, new RelaySettings(), default!, broadAdminGroups: access.BroadGroups);
        Assert.Contains(checks, c => c.Title == "Verwaltung" && c.Level == Flu.SmtpForM365.Security.CheckLevel.Error);
    }
}

/// <summary>Benachrichtigungen laufen über die Warteschlange und nehmen dieselben Wege wie andere Mails.</summary>
public class NotificationRoutingTests
{
    [Fact]
    public async Task NotificationUsesSendingMailboxAndSkipsSenderList()
    {
        // relay@intern.de steht nicht unter „Erlaubte Absender“ und hat kein sendefähiges Postfach.
        await using var h = new RelayHarness(s => s with
        {
            Delivery = s.Delivery with { SendingMailbox = "versand@firma.de" },
            Notifications = new NotificationSettings { Enabled = true, FromMailbox = "relay@intern.de", Recipients = ["admin@firma.de"] },
        });
        h.Graph.MailboxResponse = (mailbox, _, _) => mailbox switch
        {
            "scanner@firma.de" => FakeGraphHandler.Json(HttpStatusCode.BadRequest, """{"error":{"code":"ErrorInvalidRecipients","message":"kaputt"}}"""),
            "relay@intern.de" => FakeGraphHandler.Json(HttpStatusCode.NotFound, """{"error":{"code":"ErrorInvalidUser","message":"weg"}}"""),
            _ => null,
        };
        await h.StartAsync();

        var msg = new MimeMessage { Subject = "Scan" };
        msg.From.Add(MailboxAddress.Parse("scanner@firma.de"));
        msg.To.Add(MailboxAddress.Parse("anna@firma.de"));
        msg.Body = new TextPart("plain") { Text = "Hallo" };
        await h.SendAsync(msg);

        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Benachrichtigung nicht zugestellt");
        var last = h.Graph.Requests.Last();
        Assert.Equal("/v1.0/users/versand%40firma.de/sendMail", last.Uri.AbsolutePath);
        var sent = MimeMessage.Load(new MemoryStream(Convert.FromBase64String(last.Text)));
        Assert.StartsWith("Relay: Zustellung fehlgeschlagen", sent.Subject);
        Assert.Equal(["admin@firma.de"], sent.To.Mailboxes.Select(m => m.Address));
        Assert.Equal((0, 1), h.Queue.Counts());
    }
}

/// <summary>Begonnene Entwürfe werden aufgeräumt, wenn die Mail aufgegeben oder gelöscht wird.</summary>
public class DraftCleanupTests
{
    private static MimeMessage LargeMail()
    {
        var msg = new MimeMessage { Subject = "Großer Scan" };
        msg.From.Add(MailboxAddress.Parse("scanner@firma.de"));
        msg.To.Add(MailboxAddress.Parse("anna@firma.de"));
        var data = new byte[4 * 1024 * 1024];
        new Random(42).NextBytes(data);
        var b = new BodyBuilder { TextBody = "Hallo" };
        b.Attachments.Add("scan.pdf", data, new ContentType("application", "pdf"));
        msg.Body = b.ToMessageBody();
        return msg;
    }

    [Fact]
    public async Task PermanentFailureDeletesTheDraft()
    {
        await using var h = new RelayHarness(s => s with { Delivery = s.Delivery with { LargeMessagesEnabled = true, MaxMessageSizeMb = 10 } });
        h.Graph.MailboxResponse = (_, last, _) => last == "send"
            ? FakeGraphHandler.Json(HttpStatusCode.BadRequest, """{"error":{"code":"ErrorInvalidRecipients","message":"kaputt"}}""")
            : null;
        await h.StartAsync();

        await h.SendAsync(LargeMail());
        await RelayHarness.WaitUntil(() => h.Stats.FailedCount == 1, "Mail nicht als fehlgeschlagen markiert", 30);
        await RelayHarness.WaitUntil(() => h.Graph.Requests.Any(r => r.Method == HttpMethod.Delete), "Entwurf nicht gelöscht");

        var delete = h.Graph.Requests.Single(r => r.Method == HttpMethod.Delete);
        Assert.Equal("/v1.0/users/scanner%40firma.de/messages/draft1", delete.Uri.AbsolutePath);
        Assert.Null(Assert.Single(h.Queue.Snapshot()).Draft);
    }
}
