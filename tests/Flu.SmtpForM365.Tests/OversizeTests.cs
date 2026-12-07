using System.Text;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Smtp;

namespace Flu.SmtpForM365.Tests;

/// <summary>
/// Zu große Mails ohne SIZE-Angabe: Der Client muss immer eine Antwort bekommen, egal wie knapp er über der Grenze liegt.
/// SmtpServer 11.1 blieb stumm, wenn die Grenze im selben Lesevorgang überschritten wurde, in dem das Endezeichen ankam.
/// </summary>
public class OversizeTests
{
    /// <summary>DATA-Inhalt mit genau <paramref name="total"/> Bytes, einschließlich des abschließenden „.“.</summary>
    private static byte[] Payload(int total)
    {
        var head = "From: scanner@firma.de\r\nTo: anna@firma.de\r\nSubject: Groesse\r\n\r\n";
        const string end = "\r\n.\r\n";
        var sb = new StringBuilder(head, total);
        var body = total - head.Length - end.Length;
        while (body > 0)
        {
            var line = Math.Min(body, 998 + 2);
            if (line <= 2) { sb.Append('a', line); body = 0; break; }
            sb.Append('a', line - 2);
            body -= line - 2;
            if (body >= 2 + end.Length) { sb.Append("\r\n"); body -= 2; }
        }
        sb.Append(end);
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        Assert.Equal(total, bytes.Length);
        return bytes;
    }

    private static async Task<string> SendDataAsync(RelayHarness h, byte[] payload)
    {
        var (smtp, greeting) = await RawSmtp.ConnectAsync(h.Port);
        using (smtp)
        {
            Assert.StartsWith("220 ", greeting);
            Assert.StartsWith("250", await smtp.CommandAsync("EHLO client.test"));
            Assert.StartsWith("250 ", await smtp.CommandAsync("MAIL FROM:<scanner@firma.de>"));
            Assert.StartsWith("250 ", await smtp.CommandAsync("RCPT TO:<anna@firma.de>"));
            Assert.StartsWith("354 ", await smtp.CommandAsync("DATA"));
            var writing = Task.Run(async () =>
            {
                try { await smtp.WriteAsync(payload); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { /* Server hat schon getrennt */ }
            });
            // Ohne Antwort binnen 10 Sekunden hängt die Sitzung.
            var reply = await smtp.ReadReplyAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await writing;
            return reply;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(67)]
    [InlineData(1000)]
    [InlineData(20_000)]
    [InlineData(70_000)]
    [InlineData(300_000)]
    public async Task OversizedMailWithoutSizeAlwaysGets552(int over)
    {
        await using var h = new RelayHarness();
        await h.StartAsync();
        var max = RelayLimits.EffectiveMaxMessageBytes(h.Settings.Current.Delivery);

        var reply = await SendDataAsync(h, Payload(max + over));
        Assert.StartsWith("552 5.3.4 ", reply);
        Assert.Equal((0, 0), h.Queue.Counts());
    }

    [Fact]
    public async Task GuardAlsoCoversTheReaderAfterStartTls()
    {
        var fake = new FakeDuplexPipe();
        var guarded = new SizeGuardPipe(fake, maxBytes: 10);

        await fake.Incoming.Writer.WriteAsync(Encoding.ASCII.GetBytes("12345"));
        var ok = await guarded.Input.ReadAsync();
        Assert.Equal(5, ok.Buffer.Length);
        guarded.Input.AdvanceTo(ok.Buffer.End);

        await guarded.UpgradeAsync(null!, System.Security.Authentication.SslProtocols.Tls12);   // neuer Leser wie nach STARTTLS
        await fake.Incoming.Writer.WriteAsync(Encoding.ASCII.GetBytes("12345678901"));
        var ex = await Assert.ThrowsAsync<SmtpServer.Protocol.SmtpResponseException>(async () => await guarded.Input.ReadAsync());
        Assert.True(ex.IsQuitRequested);
        Assert.Equal(552, (int)ex.Response.ReplyCode);
        // Der nächste Leseversuch wartet nicht auf neue Daten, sondern scheitert sofort wieder.
        await Assert.ThrowsAsync<SmtpServer.Protocol.SmtpResponseException>(async () => await guarded.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private sealed class FakeDuplexPipe : SmtpServer.IO.ISecurableDuplexPipe
    {
        public System.IO.Pipelines.Pipe Incoming { get; private set; } = new();
        private readonly System.IO.Pipelines.Pipe _outgoing = new();
        public System.IO.Pipelines.PipeReader Input => Incoming.Reader;
        public System.IO.Pipelines.PipeWriter Output => _outgoing.Writer;
        public bool IsSecure { get; private set; }
        public System.Security.Authentication.SslProtocols SslProtocol => System.Security.Authentication.SslProtocols.None;

        public Task UpgradeAsync(System.Security.Cryptography.X509Certificates.X509Certificate certificate,
            System.Security.Authentication.SslProtocols protocols, CancellationToken cancellationToken = default)
        {
            Incoming = new System.IO.Pipelines.Pipe();
            IsSecure = true;
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task MailExactlyAtTheLimitIsAccepted()
    {
        await using var h = new RelayHarness();
        await h.StartAsync();
        var max = RelayLimits.EffectiveMaxMessageBytes(h.Settings.Current.Delivery);

        var reply = await SendDataAsync(h, Payload(max));
        Assert.StartsWith("250 ", reply);
    }
}
