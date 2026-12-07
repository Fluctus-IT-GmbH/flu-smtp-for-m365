using System.Net;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using MimeKit;

namespace Flu.SmtpForM365.Mail;

/// <summary>Benachrichtigt Administratoren über fehlgeschlagene Mails und ablaufende Zertifikate.</summary>
public sealed class Notifier(MailQueue queue, SettingsStore settings, ILogger<Notifier> logger)
{
    private readonly Queue<DateTimeOffset> _sent = new();
    private DateOnly _lastCertificateWarning;
    private readonly Lock _lock = new();

    public async Task NotifyFailureAsync(QueueEntry entry, string emlPath, CancellationToken ct)
    {
        var n = settings.Current.Notifications;
        if (!n.Enabled || !TakeSlot()) return;

        var lines = new[]
        {
            ("Auftrag", entry.Id),
            ("Empfangen", entry.ReceivedAt.ToLocalTime().ToString("dd.MM.yyyy, HH:mm 'Uhr'")),
            ("Von Gerät", entry.RemoteIp),
            ("Absender", entry.HeaderFrom.Length > 0 ? entry.HeaderFrom : entry.EnvelopeFrom),
            ("Empfänger", string.Join(", ", entry.Recipients)),
            ("Betreff", entry.Subject),
            ("Versuche", entry.Attempts.ToString()),
            ("Fehler", entry.LastError ?? ""),
        };

        var builder = Body("Eine Mail konnte nicht zugestellt werden",
            "Fluctus SMTP for Microsoft 365 hat eine Mail endgültig aufgegeben. Sie liegt im Bereich „Warteschlange → Fehlgeschlagen“ " +
            "und kann dort nach Behebung der Ursache erneut gesendet werden.", lines);

        try
        {
            var info = new FileInfo(emlPath);
            if (info.Exists && info.Length <= 1_500_000)
                await builder.Attachments.AddAsync(emlPath, new ContentType("message", "rfc822"), ct);
        }
        catch (IOException) { }

        await SendAsync($"Relay: Zustellung fehlgeschlagen – {Short(entry.Subject)}", builder, ct);
    }

    public async Task NotifyCertificateExpiryAsync(CertificateInfo cert, CancellationToken ct)
    {
        var n = settings.Current.Notifications;
        var today = DateOnly.FromDateTime(DateTime.Today);
        lock (_lock)
        {
            if (!n.Enabled || _lastCertificateWarning == today) return;
            _lastCertificateWarning = today;
        }
        var builder = Body("Anmeldezertifikat läuft bald ab",
            "Das Zertifikat, mit dem sich das Relay bei Microsoft 365 anmeldet, muss erneuert werden. " +
            "Danach können keine Mails mehr gesendet werden. Zum Erneuern das Installationsskript mit dem Schalter -RenewCertificate ausführen.",
            [("Server", Environment.MachineName), ("Fingerabdruck", cert.Thumbprint), ("Gültig bis", cert.NotAfter.ToLocalTime().ToString("dd.MM.yyyy"))]);
        await SendAsync("Relay: Anmeldezertifikat läuft bald ab", builder, ct);
    }

    /// <summary>
    /// Legt die Benachrichtigung in die Warteschlange. So nimmt sie dieselben Wege wie jede andere Mail
    /// (Postfach-Zuordnung, Versandpostfach, Absender umschreiben) und wird bei Störungen wiederholt.
    /// </summary>
    private async Task SendAsync(string subject, BodyBuilder builder, CancellationToken ct)
    {
        var n = settings.Current.Notifications;
        var recipients = n.Recipients.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        try
        {
            if (string.IsNullOrWhiteSpace(n.FromMailbox) || recipients.Count == 0)
                throw new InvalidOperationException("Absender oder Empfänger der Benachrichtigungen fehlen.");
            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress("Fluctus SMTP for Microsoft 365", n.FromMailbox));
            foreach (var r in recipients) msg.To.Add(MailboxAddress.Parse(r));
            msg.Subject = subject;
            msg.Date = DateTimeOffset.Now;
            msg.Body = builder.ToMessageBody();
            using var ms = new MemoryStream();
            await msg.WriteToAsync(ms, ct);
            var entry = await queue.EnqueueAsync(ms.ToArray(), new QueueEntry
            {
                ReceivedAt = DateTimeOffset.UtcNow,
                RemoteIp = "Relay",
                EnvelopeFrom = n.FromMailbox,
                HeaderFrom = n.FromMailbox,
                Recipients = recipients,
                Subject = subject,
                Origin = QueueEntry.NotificationOrigin,
            }, ct);
            logger.LogInformation("Benachrichtigung „{Subject}“ an {Recipients} in die Warteschlange gelegt ({Id}).", subject, string.Join(", ", recipients), entry.Id);
        }
        catch (Exception ex)
        {
            logger.LogError("Benachrichtigung „{Subject}“ konnte nicht erstellt werden: {Error}", subject, ex.Message);
        }
    }

    private bool TakeSlot()
    {
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            while (_sent.Count > 0 && now - _sent.Peek() > TimeSpan.FromHours(1)) _sent.Dequeue();
            if (_sent.Count >= 30)
            {
                logger.LogWarning("Mehr als 30 Fehlerbenachrichtigungen pro Stunde, weitere werden unterdrückt.");
                return false;
            }
            _sent.Enqueue(now);
            return true;
        }
    }

    private static string Short(string s) => string.IsNullOrWhiteSpace(s) ? "(ohne Betreff)" : s.Length > 60 ? s[..60] + "…" : s;

    internal static BodyBuilder Body(string title, string intro, IEnumerable<(string Label, string Value)> rows)
    {
        var list = rows.ToList();
        var text = $"{title}\n\n{intro}\n\n" + string.Join("\n", list.Select(r => $"{r.Label}: {r.Value}")) +
                   "\n\n– Fluctus SMTP for Microsoft 365 auf " + Environment.MachineName;
        var tableRows = string.Concat(list.Select(r =>
            $"<tr><td style=\"padding:6px 16px 6px 0;color:#536177;vertical-align:top;white-space:nowrap\">{WebUtility.HtmlEncode(r.Label)}</td>" +
            $"<td style=\"padding:6px 0;color:#001B40\">{WebUtility.HtmlEncode(r.Value)}</td></tr>"));
        var html = $"""
            <!DOCTYPE html><html><body style="margin:0;background:#F5F8FD;font-family:Arial,sans-serif;color:#42506A">
            <table width="100%" cellpadding="0" cellspacing="0"><tr><td align="center" style="padding:32px 16px">
            <table width="600" cellpadding="0" cellspacing="0" style="background:#FFFFFF;border:1px solid #E2E8F2;border-radius:12px">
            <tr><td style="padding:28px 32px 8px 32px">
              <div style="font-size:12px;font-weight:bold;letter-spacing:.12em;color:#0A56C7">FLUCTUS SMTP FOR MICROSOFT 365</div>
              <h1 style="margin:8px 0 12px 0;font-size:22px;color:#001B40">{WebUtility.HtmlEncode(title)}</h1>
              <p style="margin:0 0 16px 0;font-size:15px;line-height:1.6">{WebUtility.HtmlEncode(intro)}</p>
              <table cellpadding="0" cellspacing="0" style="font-size:14px">{tableRows}</table>
            </td></tr>
            <tr><td style="padding:16px 32px 28px 32px;font-size:12px;color:#536177">Server {WebUtility.HtmlEncode(Environment.MachineName)}</td></tr>
            </table></td></tr></table></body></html>
            """;
        return new BodyBuilder { TextBody = text, HtmlBody = html };
    }
}
