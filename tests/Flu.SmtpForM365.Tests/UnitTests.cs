using System.Net;
using System.Text;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using MimeKit;

namespace Flu.SmtpForM365.Tests;

public class IpAllowListTests
{
    [Theory]
    [InlineData("192.168.10.25", "192.168.10.25", true)]
    [InlineData("192.168.10.25", "192.168.10.26", false)]
    [InlineData("192.168.20.0/24", "192.168.20.200", true)]
    [InlineData("192.168.20.0/24", "192.168.21.1", false)]
    [InlineData("10.0.0.0/8", "10.200.3.4", true)]
    [InlineData("fd00::/8", "fd12::1", true)]
    [InlineData("fd00::/8", "fe80::1", false)]
    [InlineData("127.0.0.1", "::ffff:127.0.0.1", true)]
    public void Matches(string entry, string ip, bool expected) =>
        Assert.Equal(expected, new IpAllowList([entry]).IsAllowed(IPAddress.Parse(ip)));

    [Fact]
    public void EmptyListAllowsNobody() => Assert.False(new IpAllowList([]).IsAllowed(IPAddress.Loopback));

    [Fact]
    public void IPv4EntryDoesNotMatchIPv6() => Assert.False(new IpAllowList(["0.0.0.0/1"]).IsAllowed(IPAddress.Parse("::1")));

    [Theory]
    [InlineData("192.168.1.0/33")]
    [InlineData("kein-ip")]
    [InlineData("192.168.1.5/24")] // Host-Bits gesetzt
    public void RejectsInvalid(string entry) => Assert.False(IpAllowList.TryParseEntry(entry, out _, out _));
}

public class SettingsValidationTests
{
    [Fact]
    public void DefaultsAreValid() => Assert.Empty(SettingsStore.Validate(new RelaySettings()));

    [Fact]
    public void RejectsAllowAllNetwork()
    {
        var s = new RelaySettings { Smtp = new SmtpSettings { AllowList = ["0.0.0.0/0"] } };
        Assert.Contains(SettingsStore.Validate(s), e => e.Contains("jede Adresse"));
    }

    [Fact]
    public void RejectsBadGuidAndThumbprint()
    {
        var s = new RelaySettings { Graph = new GraphSettings { TenantId = "x", ClientId = "y", CertificateThumbprint = "abc" } };
        Assert.Equal(3, SettingsStore.Validate(s).Count);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(3650, true)]
    [InlineData(3651, false)]
    public void LogRetentionIsChecked(int days, bool valid)
    {
        var errors = SettingsStore.Validate(new RelaySettings { Logs = new LogSettings { RetentionDays = days } });
        Assert.Equal(valid, errors.Count == 0);
    }

    [Theory]
    [InlineData("", false, true)]
    [InlineData("versand@firma.de", false, true)]
    [InlineData("versand@firma.de", true, true)]
    [InlineData("versand", false, false)]
    [InlineData("a@b@firma.de", false, false)]
    [InlineData("", true, false)]
    public void SendingMailboxIsChecked(string mailbox, bool rewrite, bool valid)
    {
        var errors = SettingsStore.Validate(new RelaySettings { Delivery = new DeliverySettings { SendingMailbox = mailbox, RewriteUnknownSenders = rewrite } });
        Assert.Equal(valid, errors.Count == 0);
    }

    [Fact]
    public void OldConfigWithoutLogsKeepsThirtyDays()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<RelaySettings>("""{ "delivery": { "failedRetentionDays": 7 } }""", SettingsStore.JsonOptions)!;
        Assert.Equal(30, SettingsStore.Normalize(s).Logs.RetentionDays);
        var nulled = System.Text.Json.JsonSerializer.Deserialize<RelaySettings>("""{ "logs": null }""", SettingsStore.JsonOptions)!;
        Assert.Equal(30, SettingsStore.Normalize(nulled).Logs.RetentionDays);
    }

    [Fact]
    public void LimitsDependOnLargeMessages()
    {
        Assert.Equal(RelayLimits.DirectSendMaxBytes, RelayLimits.EffectiveMaxMessageBytes(new DeliverySettings()));
        Assert.Equal(50 * 1024 * 1024, RelayLimits.EffectiveMaxMessageBytes(new DeliverySettings { LargeMessagesEnabled = true, MaxMessageSizeMb = 50 }));
    }
}

public class MessagePreparerTests
{
    private static MimeMessage Parse(string raw) =>
        MimeMessage.Load(MessagePreparer.Parser, new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n"))));

    private const string Raw = """
        From: Scanner <scanner@firma.de>
        To: anna@firma.de, nicht-im-umschlag@firma.de
        Cc: ben@firma.de
        Subject: Scan Größe Ü
        Content-Type: text/plain; charset=utf-8

        Hallo
        """;

    [Fact]
    public void EnvelopeIsAuthoritative()
    {
        var msg = Parse(Raw);
        var p = MessagePreparer.Prepare(msg, "scanner@firma.de", ["anna@firma.de", "ben@firma.de", "geheim@firma.de"], new DeliverySettings());

        Assert.Equal("scanner@firma.de", p.Mailbox);
        Assert.Equal(["anna@firma.de"], msg.To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["ben@firma.de"], msg.Cc.Mailboxes.Select(m => m.Address));
        Assert.Equal(["geheim@firma.de"], msg.Bcc.Mailboxes.Select(m => m.Address));
        Assert.False(string.IsNullOrEmpty(msg.MessageId));
    }

    [Fact]
    public void RawUtf8HeadersAreDecoded() => Assert.Equal("Scan Größe Ü", Parse(Raw).Subject);

    [Fact]
    public void SenderPolicyIsEnforced()
    {
        var d = new DeliverySettings { AllowedSenders = ["@andere.de"] };
        Assert.Throws<DeliveryRejectedException>(() => MessagePreparer.Prepare(Parse(Raw), "scanner@firma.de", ["anna@firma.de"], d));
    }

    [Fact]
    public void MappingSelectsMailbox()
    {
        var d = new DeliverySettings { SenderMappings = [new SenderMapping { From = "scanner@firma.de", Mailbox = "relay@firma.de" }] };
        Assert.Equal("relay@firma.de", MessagePreparer.Prepare(Parse(Raw), "", ["anna@firma.de"], d).Mailbox);
    }

    [Fact]
    public void MissingFromUsesEnvelope()
    {
        var msg = Parse("To: a@firma.de\nSubject: x\n\nText");
        var p = MessagePreparer.Prepare(msg, "drucker@firma.de", ["a@firma.de"], new DeliverySettings());
        Assert.Equal("drucker@firma.de", p.Sender);
        Assert.Equal("drucker@firma.de", msg.From.Mailboxes.Single().Address);
    }

    [Fact]
    public void DraftKeepsHtmlInlineImagesAndAttachments()
    {
        var b = new BodyBuilder { HtmlBody = "<p>Logo <img src=\"cid:logo1\"></p>", TextBody = "Logo" };
        var img = b.LinkedResources.Add("logo.png", new byte[] { 1, 2, 3 }, new ContentType("image", "png"));
        img.ContentId = "logo1";
        b.Attachments.Add("bericht.pdf", new byte[] { 4, 5, 6, 7 }, new ContentType("application", "pdf"));
        b.Attachments.Add(new MessagePart { Message = new MimeMessage { Subject = "Weitergeleitet", Body = new TextPart("plain") { Text = "x" } } });
        var msg = new MimeMessage { Subject = "Test", Body = b.ToMessageBody() };
        msg.From.Add(MailboxAddress.Parse("a@firma.de"));
        msg.To.Add(MailboxAddress.Parse("b@firma.de"));

        var (json, atts) = MessagePreparer.BuildDraft(msg);

        Assert.Equal("HTML", json["body"]!["contentType"]!.GetValue<string>());
        Assert.Contains("cid:logo1", json["body"]!["content"]!.GetValue<string>());
        Assert.Equal(3, atts.Count);
        var logo = atts.Single(a => a.Name == "logo.png");
        Assert.True(logo.IsInline);
        Assert.Equal("logo1", logo.ContentId);
        Assert.False(atts.Single(a => a.Name == "bericht.pdf").IsInline);
        Assert.Equal([4, 5, 6, 7], atts.Single(a => a.Name == "bericht.pdf").Content);
        Assert.Contains(atts, a => a.ContentType == "message/rfc822" && a.Name == "Weitergeleitet.eml");
    }

    [Fact]
    public void CalendarOnlyMessageBecomesIcsAttachment()
    {
        var msg = new MimeMessage { Subject = "Termin", Body = new TextPart("calendar") { Text = "BEGIN:VCALENDAR\r\nEND:VCALENDAR" } };
        var (_, atts) = MessagePreparer.BuildDraft(msg);
        Assert.Equal("calendar.ics", Assert.Single(atts).Name);
    }
}

public class ClassificationTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "ApplicationThrottled", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable", false)]
    [InlineData(HttpStatusCode.Forbidden, "ErrorAccessDenied", true)]
    [InlineData(HttpStatusCode.NotFound, "ErrorInvalidUser", true)]
    [InlineData(HttpStatusCode.BadRequest, "ErrorInvalidRecipients", true)]
    public void GraphErrors(HttpStatusCode status, string code, bool permanent) =>
        Assert.Equal(permanent, QueueWorker.Classify(new GraphException(status, code, "x", null)).Permanent);

    [Fact]
    public void AccessDeniedExplainsRbac() =>
        Assert.Contains("RBAC", QueueWorker.Classify(new GraphException(HttpStatusCode.Forbidden, "ErrorAccessDenied", "x", null)).Message);

    [Fact]
    public void NetworkErrorsAreTransient() =>
        Assert.False(QueueWorker.Classify(new HttpRequestException("weg")).Permanent);
}

public class SecurityCheckTests
{
    [Fact]
    public void FlagsDirectoryReadableByUsers()
    {
        var dir = Directory.CreateTempSubdirectory("relaytest-acl-").FullName;
        try
        {
            var di = new DirectoryInfo(dir);
            var acl = di.GetAccessControl();
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"),
                System.Security.AccessControl.FileSystemRights.ReadData,
                System.Security.AccessControl.AccessControlType.Allow));
            di.SetAccessControl(acl);
            Assert.Equal(CheckLevel.Error, SecurityChecks.CheckDataDirectory(dir).Level);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class LogFilesTests
{
    [Fact]
    public void PurgeDeletesOnlyOldRelayLogs()
    {
        var dir = Directory.CreateTempSubdirectory("relaytest-logs-").FullName;
        try
        {
            string Make(string name, int daysOld)
            {
                var f = Path.Combine(dir, name);
                File.WriteAllText(f, "x");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-daysOld));
                return f;
            }
            var old = Make("relay-20261001.log", 40);
            var recent = Make("relay-20261120.log", 10);
            var foreign = Make("anderes.log", 400);

            Assert.Equal(1, LogFiles.Purge(dir, TimeSpan.FromDays(30)));
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
            Assert.True(File.Exists(foreign));

            Assert.Equal(1, LogFiles.Purge(dir, TimeSpan.FromDays(5)));
            Assert.False(File.Exists(recent));
        }
        finally { Directory.Delete(dir, true); }
    }
}
