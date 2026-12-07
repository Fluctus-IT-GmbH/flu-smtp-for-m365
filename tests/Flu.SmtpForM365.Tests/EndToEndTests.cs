using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Smtp;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace Flu.SmtpForM365.Tests;

/// <summary>Aufgezeichnete Anfrage an den simulierten Graph-Endpunkt.</summary>
public sealed record RecordedRequest(HttpMethod Method, Uri Uri, byte[] Body, string? Authorization, string? ContentRange)
{
    public string Text => Encoding.UTF8.GetString(Body);
}

/// <summary>Spielt Microsoft Graph nach: nimmt Anfragen an, zeichnet sie auf und liefert passende Antworten.</summary>
public sealed class FakeGraphHandler : HttpMessageHandler
{
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>Optional: eigene Antwort für sendMail (z. B. 429 oder 403).</summary>
    public Func<HttpResponseMessage>? SendMailResponse { get; set; }

    /// <summary>
    /// Optional: Antwort je Postfach für sendMail, Entwurf anlegen und Entwurf senden (null = normale Antwort).
    /// Parameter: Postfach aus der Adresse, letzter Pfadteil, aufgezeichnete Anfrage.
    /// </summary>
    public Func<string, string, RecordedRequest, HttpResponseMessage?>? MailboxResponse { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var range = request.Content?.Headers.ContentRange?.ToString();
        var recorded = new RecordedRequest(request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString(), range);
        Requests.Enqueue(recorded);

        var path = request.RequestUri!.AbsolutePath;
        var segments = request.RequestUri.Segments.Select(s => Uri.UnescapeDataString(s.TrimEnd('/'))).ToArray();
        var users = Array.IndexOf(segments, "users");
        if (MailboxResponse is not null && users >= 0 && users + 1 < segments.Length && request.Method == HttpMethod.Post &&
            segments[^1] is "sendMail" or "send" or "messages" &&
            MailboxResponse(segments[users + 1], segments[^1], recorded) is { } custom)
            return custom;
        if (request.RequestUri.Host == "upload.test") return Json(HttpStatusCode.OK, "{}");
        if (path.EndsWith("/sendMail")) return SendMailResponse?.Invoke() ?? new HttpResponseMessage(HttpStatusCode.Accepted);
        if (path.EndsWith("/createUploadSession")) return Json(HttpStatusCode.Created, """{"uploadUrl":"https://upload.test/session1"}""");
        if (path.EndsWith("/attachments")) return Json(HttpStatusCode.Created, """{"id":"att"}""");
        if (path.EndsWith("/send")) return new HttpResponseMessage(HttpStatusCode.Accepted);
        if (path.EndsWith("/messages") && request.Method == HttpMethod.Post) return Json(HttpStatusCode.Created, """{"id":"draft1"}""");
        if (path.EndsWith("/messages/draft1")) return Json(HttpStatusCode.OK, """{"id":"draft1","isDraft":true}""");
        return Json(HttpStatusCode.NotFound, """{"error":{"code":"ResourceNotFound","message":"unbekannt"}}""");
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class FakeTokens : ITokenProvider
{
    public Task<string> GetTokenAsync(CancellationToken ct) => Task.FromResult("test-token");
}

/// <summary>Startet SMTP-Server und Warteschlange wie im Dienst, nur mit simuliertem Graph.</summary>
public sealed class RelayHarness : IAsyncDisposable
{
    public FakeGraphHandler Graph { get; } = new();
    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public MailQueue Queue { get; }
    public RelayStats Stats { get; } = new();
    public SmtpHostedService Smtp { get; }
    public QueueWorker Worker { get; }
    public int Port { get; }

    /// <param name="logs">Optional: Protokoll des SMTP-Servers, z. B. ein <see cref="Logging.RelayLog"/>.</param>
    public RelayHarness(Func<RelaySettings, RelaySettings>? configure = null, string allow = "127.0.0.1", ILoggerFactory? logs = null)
    {
        Paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-").FullName);
        Settings = new SettingsStore(Paths, NullLogger<SettingsStore>.Instance);
        Port = FreePort();
        var s = new RelaySettings
        {
            Smtp = new SmtpSettings { BindAddress = "127.0.0.1", Port = Port, ServerName = "relay.test", AllowList = [allow] },
            Graph = new GraphSettings { GraphBaseUrl = "https://graph.test/v1.0/" },
            Delivery = new DeliverySettings { AllowedSenders = ["@firma.de"] },
        };
        var errors = Settings.Save(configure?.Invoke(s) ?? s);
        Assert.Empty(errors);

        Queue = new MailQueue(Paths, NullLogger<MailQueue>.Instance);
        var client = new GraphMailClient(new HttpClient(Graph), new FakeTokens(), Settings);
        var delivery = new RelayDelivery(client, Settings, NullLogger<RelayDelivery>.Instance);
        var notifier = new Notifier(Queue, Settings, NullLogger<Notifier>.Instance);
        Smtp = new SmtpHostedService(Settings, Queue, Stats, logs?.CreateLogger<SmtpHostedService>() ?? NullLogger<SmtpHostedService>.Instance);
        Worker = new QueueWorker(Queue, delivery, notifier, Settings, Stats, Paths, NullLogger<QueueWorker>.Instance);
    }

    public async Task StartAsync()
    {
        await Smtp.StartAsync(CancellationToken.None);
        await Worker.StartAsync(CancellationToken.None);
        await WaitUntil(() => Smtp.Status.Listening, "SMTP-Server lauscht nicht");
    }

    public async Task SendAsync(MimeMessage msg, IEnumerable<string>? envelopeRecipients = null)
    {
        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", Port, SecureSocketOptions.None);
        var request = envelopeRecipients is null
            ? new SendRequest(msg)
            : new SendRequest(msg, msg.From.Mailboxes.First(), envelopeRecipients.Select(r => new MailboxAddress("", r)));
        await client.SendAsync(FormatOptions.Default, request);
        await client.DisconnectAsync(true);
    }

    public static async Task WaitUntil(Func<bool> condition, string what, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException(what);
            await Task.Delay(50);
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        await Worker.StopAsync(CancellationToken.None);
        await Smtp.StopAsync(CancellationToken.None);
        Worker.Dispose();
        Smtp.Dispose();
        try { Directory.Delete(Paths.DataDirectory, true); } catch { /* Dateien evtl. noch offen */ }
    }
}

/// <summary>
/// Minimaler SMTP-Client auf Socket-Ebene. Zeigt die Antworten des Servers ungefiltert, ohne dass
/// MailKit vorher selbst prüft (z. B. die Größe) oder Befehle anders formuliert.
/// </summary>
public sealed class RawSmtp : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;

    private RawSmtp(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _stream.ReadTimeout = 20_000;
        _reader = new StreamReader(_stream, new UTF8Encoding(false));
    }

    public static async Task<(RawSmtp Client, string Greeting)> ConnectAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var client = new RawSmtp(tcp);
        return (client, await client.ReadReplyAsync());
    }

    /// <summary>Sendet eine Befehlszeile (CRLF wird angehängt) und liefert die vollständige Antwort.</summary>
    public async Task<string> CommandAsync(string line)
    {
        await WriteAsync(Encoding.UTF8.GetBytes(line + "\r\n"));
        return await ReadReplyAsync();
    }

    public async Task WriteAsync(byte[] data)
    {
        await _stream.WriteAsync(data);
        await _stream.FlushAsync();
    }

    /// <summary>Liest eine (auch mehrzeilige) Antwort; leer, wenn der Server die Verbindung schließt.</summary>
    public async Task<string> ReadReplyAsync()
    {
        var sb = new StringBuilder();
        while (await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) is { } line)
        {
            sb.Append(line).Append('\n');
            if (line.Length < 4 || line[3] != '-') break;
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        _reader.Dispose();
        _tcp.Dispose();
    }
}

public class EndToEndTests
{
    private static MimeMessage Mail(string subject = "Scan Größe Ü", int attachmentBytes = 0)
    {
        var msg = new MimeMessage { Subject = subject };
        msg.From.Add(new MailboxAddress("Scanner", "scanner@firma.de"));
        msg.To.Add(MailboxAddress.Parse("anna@firma.de"));
        var b = new BodyBuilder { TextBody = "Hallo", HtmlBody = "<p>Hallo</p>" };
        if (attachmentBytes > 0)
        {
            var data = new byte[attachmentBytes];
            new Random(42).NextBytes(data);
            b.Attachments.Add("scan.pdf", data, new ContentType("application", "pdf"));
        }
        msg.Body = b.ToMessageBody();
        return msg;
    }

    [Fact]
    public async Task SmallMailGoesOutAsMimeIncludingBcc()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        await h.SendAsync(Mail(), ["anna@firma.de", "geheim@firma.de"]);
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt");

        var req = Assert.Single(h.Graph.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://graph.test/v1.0/users/scanner%40firma.de/sendMail", req.Uri.AbsoluteUri);
        Assert.Equal("Bearer test-token", req.Authorization);

        var sent = MimeMessage.Load(new MemoryStream(Convert.FromBase64String(req.Text)));
        Assert.Equal("Scan Größe Ü", sent.Subject);
        Assert.Equal(["anna@firma.de"], sent.To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["geheim@firma.de"], sent.Bcc.Mailboxes.Select(m => m.Address));
        Assert.Equal((0, 0), h.Queue.Counts());
        Assert.Empty(Directory.GetFiles(h.Paths.QueueDirectory));
    }

    [Fact]
    public async Task LargeMailUsesDraftAndUploadSession()
    {
        await using var h = new RelayHarness(s => s with { Delivery = s.Delivery with { LargeMessagesEnabled = true, MaxMessageSizeMb = 10 } });
        await h.StartAsync();

        await h.SendAsync(Mail("Großer Scan", 4 * 1024 * 1024), ["anna@firma.de", "geheim@firma.de"]);
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt", 30);

        var reqs = h.Graph.Requests.ToList();
        Assert.DoesNotContain(reqs, r => r.Uri.AbsolutePath.EndsWith("/sendMail"));

        var draft = reqs.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages"));
        var json = JsonNode.Parse(draft.Text)!;
        Assert.Equal("Großer Scan", json["subject"]!.GetValue<string>());
        Assert.Equal("geheim@firma.de", json["bccRecipients"]![0]!["emailAddress"]!["address"]!.GetValue<string>());

        var session = reqs.Single(r => r.Uri.AbsolutePath.EndsWith("/createUploadSession"));
        Assert.Equal(4 * 1024 * 1024, JsonNode.Parse(session.Text)!["AttachmentItem"]!["size"]!.GetValue<int>());

        var puts = reqs.Where(r => r.Method == HttpMethod.Put).ToList();
        Assert.Equal(2, puts.Count);
        Assert.All(puts, p => Assert.Null(p.Authorization)); // vorab signierte Adresse: kein Token mitschicken
        Assert.Equal($"bytes 0-{RelayLimits.UploadChunkBytes - 1}/{4 * 1024 * 1024}", puts[0].ContentRange);
        Assert.Equal(4 * 1024 * 1024, puts.Sum(p => p.Body.Length));

        Assert.EndsWith("/messages/draft1/send", reqs.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task LargeMailIsRejectedAtSmtpWhenLargeModeIsOff()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        // MailKit kennt die Höchstgröße aus der EHLO-Antwort (SIZE) und bricht mit 552 ab.
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => h.SendAsync(Mail("Zu groß", 4 * 1024 * 1024)));
        Assert.Equal(SmtpStatusCode.ExceededStorageAllocation, ex.StatusCode);
        Assert.Empty(h.Graph.Requests);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task ServerRejectsOversizedMailWith552()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();
        var max = RelayLimits.EffectiveMaxMessageBytes(h.Settings.Current.Delivery);

        var (smtp, greeting) = await RawSmtp.ConnectAsync(h.Port);
        using (smtp)
        {
            Assert.StartsWith("220 ", greeting);
            var ehlo = await smtp.CommandAsync("EHLO client.test");
            Assert.Matches($"250[- ]SIZE {max}\n", ehlo);

            // Angekündigte Größe zu groß: Abweisung schon bei MAIL FROM.
            Assert.StartsWith("552 ", await smtp.CommandAsync($"MAIL FROM:<scanner@firma.de> SIZE={max + 1}"));

            // Ohne Ankündigung: Abweisung, sobald die Grenze überschritten ist (SizeGuardPipe; knappe Fälle: OversizeTests).
            Assert.StartsWith("250 ", await smtp.CommandAsync("MAIL FROM:<scanner@firma.de>"));
            Assert.StartsWith("250 ", await smtp.CommandAsync("RCPT TO:<anna@firma.de>"));
            Assert.StartsWith("354 ", await smtp.CommandAsync("DATA"));
            var data = new StringBuilder("From: scanner@firma.de\r\nTo: anna@firma.de\r\nSubject: Zu gross\r\n\r\n");
            while (data.Length <= max + 256 * 1024) data.Append('a', 998).Append("\r\n");
            data.Append(".\r\n");
            // Der Server darf schon antworten, bevor alles gesendet ist; deshalb parallel lesen.
            var writing = Task.Run(async () =>
            {
                try { await smtp.WriteAsync(Encoding.ASCII.GetBytes(data.ToString())); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { /* Server hat schon abgebrochen */ }
            });
            Assert.StartsWith("552 ", await smtp.ReadReplyAsync());
            await writing;
        }
        Assert.Empty(h.Graph.Requests);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task UnknownIpGets554()
    {
        await using var h = new RelayHarness(allow: "10.9.9.9");
        await h.StartAsync();

        // Der Server begrüßt nicht freigegebene Clients mit 554 statt 220; MailKit meldet das schon bei ConnectAsync.
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => h.SendAsync(Mail()));
        Assert.Equal(SmtpStatusCode.TransactionFailed, ex.StatusCode);
        Assert.Contains("5.7.1", ex.Message);
        await RelayHarness.WaitUntil(() => h.Stats.RejectedCount == 1, "Abweisung nicht gezählt");
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task ForeignSenderIsRejected()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();

        var msg = Mail();
        msg.From.Clear();
        msg.From.Add(MailboxAddress.Parse("fremd@andere.de"));
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => h.SendAsync(msg));
        Assert.Equal(SmtpErrorCode.SenderNotAccepted, ex.ErrorCode);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task ThrottledMailStaysPendingWithRetryAfter()
    {
        await using var h = new RelayHarness();
        h.Graph.SendMailResponse = () =>
        {
            var r = FakeGraphHandler.Json(HttpStatusCode.TooManyRequests, """{"error":{"code":"ApplicationThrottled","message":"zu viele"}}""");
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
            return r;
        };
        await h.StartAsync();

        await h.SendAsync(Mail());
        await RelayHarness.WaitUntil(() => h.Queue.Snapshot().Any(e => e.LastError is not null), "Fehler nicht vermerkt");

        var e = Assert.Single(h.Queue.Snapshot());
        Assert.Equal(QueueState.Pending, e.State);
        Assert.Equal(1, e.Attempts);
        Assert.Contains("ApplicationThrottled", e.LastError);
        Assert.True(e.NextAttemptAt > DateTimeOffset.UtcNow.AddMinutes(2.5), "Retry-After wurde nicht beachtet");
        Assert.Equal(0, h.Stats.SentCount);
    }

    [Fact]
    public async Task AccessDeniedFailsPermanently()
    {
        await using var h = new RelayHarness();
        h.Graph.SendMailResponse = () => FakeGraphHandler.Json(HttpStatusCode.Forbidden, """{"error":{"code":"ErrorAccessDenied","message":"Access is denied."}}""");
        await h.StartAsync();

        await h.SendAsync(Mail());
        await RelayHarness.WaitUntil(() => h.Stats.FailedCount == 1, "Mail nicht als fehlgeschlagen markiert");

        var e = Assert.Single(h.Queue.Snapshot());
        Assert.Equal(QueueState.Failed, e.State);
        Assert.Contains("RBAC", e.LastError);
        Assert.Single(Directory.GetFiles(h.Paths.FailedDirectory, "*.eml"));
        Assert.Single(h.Graph.Requests); // keine Benachrichtigung, weil abgeschaltet
    }

    private static MimeMessage MailFrom(string name, string address, int attachmentBytes = 0)
    {
        var msg = Mail("Von " + address, attachmentBytes);
        msg.From.Clear();
        msg.From.Add(new MailboxAddress(name, address));
        return msg;
    }

    private static HttpResponseMessage GraphError(HttpStatusCode status, string code) =>
        FakeGraphHandler.Json(status, $$$"""{"error":{"code":"{{{code}}}","message":"{{{code}}}"}}""");

    private static MimeMessage Sent(RecordedRequest r) => MimeMessage.Load(new MemoryStream(Convert.FromBase64String(r.Text)));

    private static RelaySettings WithSendingMailbox(RelaySettings s, bool rewrite = false, bool large = false) =>
        s with { Delivery = s.Delivery with { SendingMailbox = "versand@firma.de", RewriteUnknownSenders = rewrite, LargeMessagesEnabled = large, MaxMessageSizeMb = 10 } };

    [Fact]
    public async Task DistributionListSendsViaSendingMailboxAndRemembersTheWay()
    {
        await using var h = new RelayHarness(s => WithSendingMailbox(s));
        h.Graph.MailboxResponse = (mailbox, _, _) => mailbox == "info@firma.de" ? GraphError(HttpStatusCode.NotFound, "ErrorInvalidUser") : null;
        await h.StartAsync();

        await h.SendAsync(MailFrom("Info", "info@firma.de"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt");

        var reqs = h.Graph.Requests.ToList();
        Assert.Equal(2, reqs.Count);
        Assert.Equal("/v1.0/users/info%40firma.de/sendMail", reqs[0].Uri.AbsolutePath);
        Assert.Equal("/v1.0/users/versand%40firma.de/sendMail", reqs[1].Uri.AbsolutePath);
        Assert.Equal("info@firma.de", Sent(reqs[1]).From.Mailboxes.Single().Address); // „Senden als“: Absender bleibt

        await h.SendAsync(MailFrom("Info", "info@firma.de"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 2, "Zweite Mail nicht zugestellt");
        Assert.Equal(3, h.Graph.Requests.Count); // der funktionierende Weg wird gemerkt
        Assert.Equal("/v1.0/users/versand%40firma.de/sendMail", h.Graph.Requests.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task SenderWithoutMailboxIsRewrittenWhenSwitchedOn()
    {
        await using var h = new RelayHarness(s => WithSendingMailbox(s, rewrite: true));
        h.Graph.MailboxResponse = (mailbox, _, r) => mailbox switch
        {
            "apps@firma.de" => GraphError(HttpStatusCode.NotFound, "ErrorInvalidUser"),
            "versand@firma.de" when Sent(r).From.Mailboxes.Single().Address != "versand@firma.de" => GraphError(HttpStatusCode.Forbidden, "ErrorSendAsDenied"),
            _ => null,
        };
        await h.StartAsync();

        await h.SendAsync(MailFrom("Anwendung", "apps@firma.de"));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt");

        var reqs = h.Graph.Requests.ToList();
        Assert.Equal(3, reqs.Count);
        var sent = Sent(reqs[2]);
        var from = sent.From.Mailboxes.Single();
        Assert.Equal("versand@firma.de", from.Address);
        Assert.Equal("Anwendung (apps@firma.de)", from.Name);
        Assert.Equal("apps@firma.de", sent.ReplyTo.Mailboxes.Single().Address);
        Assert.Contains("apps@firma.de", sent.Headers["X-Original-From"]);
    }

    [Fact]
    public async Task DistributionListWithoutSendingMailboxFailsWithHint()
    {
        await using var h = new RelayHarness();
        h.Graph.MailboxResponse = (_, _, _) => GraphError(HttpStatusCode.NotFound, "ErrorInvalidUser");
        await h.StartAsync();

        await h.SendAsync(MailFrom("Info", "info@firma.de"));
        await RelayHarness.WaitUntil(() => h.Stats.FailedCount == 1, "Mail nicht als fehlgeschlagen markiert");

        var e = Assert.Single(h.Queue.Snapshot());
        Assert.Contains("Versandpostfach", e.LastError);
        Assert.Contains("Add-RecipientPermission", e.LastError);
        Assert.Single(h.Graph.Requests);
    }

    [Fact]
    public async Task SendAsDeniedForSendingMailboxNamesThePermission()
    {
        await using var h = new RelayHarness(s => WithSendingMailbox(s));
        h.Graph.MailboxResponse = (mailbox, _, _) => mailbox == "info@firma.de"
            ? GraphError(HttpStatusCode.NotFound, "ErrorInvalidUser")
            : GraphError(HttpStatusCode.Forbidden, "ErrorSendAsDenied");
        await h.StartAsync();

        await h.SendAsync(MailFrom("Info", "info@firma.de"));
        await RelayHarness.WaitUntil(() => h.Stats.FailedCount == 1, "Mail nicht als fehlgeschlagen markiert");

        var e = Assert.Single(h.Queue.Snapshot());
        Assert.Contains("-Identity info@firma.de -Trustee versand@firma.de -AccessRights SendAs", e.LastError);
    }

    [Fact]
    public async Task LargeMailFallsBackAndCleansUpTheFirstDraft()
    {
        await using var h = new RelayHarness(s => WithSendingMailbox(s, large: true));
        h.Graph.MailboxResponse = (mailbox, last, _) => mailbox == "info@firma.de" && last == "send" ? GraphError(HttpStatusCode.Forbidden, "ErrorSendAsDenied") : null;
        await h.StartAsync();

        await h.SendAsync(MailFrom("Info", "info@firma.de", 4 * 1024 * 1024));
        await RelayHarness.WaitUntil(() => h.Stats.SentCount == 1, "Mail nicht zugestellt", 30);

        var reqs = h.Graph.Requests.ToList();
        Assert.Contains(reqs, r => r.Method == HttpMethod.Delete && r.Uri.AbsolutePath == "/v1.0/users/info%40firma.de/messages/draft1");
        Assert.Contains(reqs, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1.0/users/versand%40firma.de/messages");
        Assert.Equal("/v1.0/users/versand%40firma.de/messages/draft1/send", reqs.Last().Uri.AbsolutePath);
        Assert.Equal((0, 0), h.Queue.Counts());
    }
}

public class GraphClientTests
{
    [Fact]
    public async Task ParsesErrorAndRetryAfter()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-").FullName);
        try
        {
            var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            store.Save(new RelaySettings { Graph = new GraphSettings { GraphBaseUrl = "https://graph.test/v1.0/" } });
            var handler = new FakeGraphHandler
            {
                SendMailResponse = () =>
                {
                    var r = FakeGraphHandler.Json(HttpStatusCode.TooManyRequests, """{"error":{"code":"MailboxConcurrency","message":"langsam"}}""");
                    r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                    return r;
                },
            };
            var client = new GraphMailClient(new HttpClient(handler), new FakeTokens(), store);

            var ex = await Assert.ThrowsAsync<GraphException>(() => client.SendMimeAsync("a@firma.de", [1, 2, 3], CancellationToken.None));
            Assert.Equal("MailboxConcurrency", ex.Code);
            Assert.Equal("langsam", ex.GraphMessage);
            Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
            Assert.True(ex.IsTransient);

            Assert.False(await client.MessageExistsAsync("a@firma.de", "gibtsnicht", CancellationToken.None));
            Assert.True(await client.MessageExistsAsync("a@firma.de", "draft1", CancellationToken.None));
        }
        finally { Directory.Delete(paths.DataDirectory, true); }
    }
}
