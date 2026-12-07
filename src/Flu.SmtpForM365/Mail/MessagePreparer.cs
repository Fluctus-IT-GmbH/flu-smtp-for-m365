using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Smtp;
using MimeKit;
using MimeKit.Utils;

namespace Flu.SmtpForM365.Mail;

/// <summary>Endgültige Ablehnung: Die Mail wird nicht wiederholt.</summary>
public sealed class DeliveryRejectedException(string message) : Exception(message);

public sealed record PreparedMessage(string Mailbox, string Sender);

public sealed record AttachmentData(string Name, string ContentType, byte[] Content, bool IsInline, string? ContentId);

public static class MessagePreparer
{
    /// <summary>Geräte senden Kopfzeilen oft ungekennzeichnet in UTF-8 (SMTPUTF8/8BITMIME). Darauf stellen wir den Parser ein.</summary>
    public static readonly ParserOptions Parser = CreateParser();

    private static ParserOptions CreateParser()
    {
        var o = ParserOptions.Default.Clone();
        o.CharsetEncoding = System.Text.Encoding.UTF8;
        return o;
    }

    /// <summary>
    /// Bringt die Mail in Versandform: Absender bestimmen und prüfen, Empfänger nach dem
    /// SMTP-Umschlag ausrichten (der Umschlag ist maßgeblich, Bcc kommt nur dort vor),
    /// fehlende Pflicht-Kopfzeilen ergänzen.
    /// </summary>
    /// <param name="checkSender">
    /// false nur für Benachrichtigungen des Relays selbst: Deren Absender legt der Administrator fest,
    /// er muss nicht zusätzlich unter „Erlaubte Absender“ stehen.
    /// </param>
    /// <param name="messageId">Beim Empfang festgelegte Message-ID für Mails ohne eigene (bleibt über alle Versuche gleich).</param>
    public static PreparedMessage Prepare(MimeMessage msg, string envelopeFrom, IReadOnlyCollection<string> envelopeRecipients, DeliverySettings delivery,
        bool checkSender = true, string? messageId = null)
    {
        // Schon bei SMTP abgewiesen; hier für Mails, die vorher angenommen wurden.
        if (msg.Headers.Count(h => h.Id == HeaderId.From) > 1 || msg.From.Mailboxes.Count() > 1)
            throw new DeliveryRejectedException("Die Mail hat mehrere Absender (From). Erlaubt ist genau einer.");

        var sender = msg.From.Mailboxes.FirstOrDefault()?.Address;
        if (string.IsNullOrWhiteSpace(sender))
        {
            if (string.IsNullOrWhiteSpace(envelopeFrom))
                throw new DeliveryRejectedException("Die Mail hat keinen Absender.");
            // Ein nicht lesbarer Umschlag-Absender wird beim nächsten Versuch nicht besser: endgültig ablehnen.
            if (!MailboxAddress.TryParse(Parser, envelopeFrom, out var envelopeMailbox))
                throw new DeliveryRejectedException($"Die Mail hat keinen From-Kopf und der Umschlag-Absender {envelopeFrom} ist keine gültige Adresse.");
            sender = envelopeFrom;
            msg.From.Clear();
            msg.From.Add(envelopeMailbox);
        }
        if (checkSender && !SenderPolicy.IsAllowed(sender, delivery))
            throw new DeliveryRejectedException($"Absender {sender} ist laut Konfiguration nicht erlaubt.");

        var mapping = delivery.SenderMappings.FirstOrDefault(m => string.Equals(m.From, sender, StringComparison.OrdinalIgnoreCase));
        var mailbox = mapping?.Mailbox ?? sender;

        if (envelopeRecipients.Count > 0)
        {
            var envelope = new HashSet<string>(envelopeRecipients, StringComparer.OrdinalIgnoreCase);
            var to = msg.To.Mailboxes.Where(m => envelope.Contains(m.Address)).ToList();
            var cc = msg.Cc.Mailboxes.Where(m => envelope.Contains(m.Address) && !to.Any(t => Same(t, m))).ToList();
            var covered = new HashSet<string>(to.Concat(cc).Select(m => m.Address), StringComparer.OrdinalIgnoreCase);
            var bcc = envelopeRecipients.Where(r => !covered.Contains(r)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(r => new MailboxAddress("", r)).ToList();

            msg.To.Clear(); msg.To.AddRange(to);
            msg.Cc.Clear(); msg.Cc.AddRange(cc);
            msg.Bcc.Clear(); msg.Bcc.AddRange(bcc);
        }

        if (!msg.To.Mailboxes.Any() && !msg.Cc.Mailboxes.Any() && !msg.Bcc.Mailboxes.Any())
            throw new DeliveryRejectedException("Die Mail hat keine Empfänger.");

        if (msg.Date == default) msg.Date = DateTimeOffset.Now;
        if (string.IsNullOrEmpty(msg.MessageId)) msg.MessageId = string.IsNullOrEmpty(messageId) ? MimeUtils.GenerateMessageId() : messageId;

        return new PreparedMessage(mailbox, sender);
    }

    /// <summary>
    /// Setzt das Versandpostfach als Absender, weil der eigentliche Absender kein Postfach hat und das
    /// Versandpostfach nicht in seinem Namen senden darf. Empfänger sehen den ursprünglichen Absender im
    /// Anzeigenamen, Antworten gehen an ihn (Reply-To), X-Original-From hält ihn fest.
    /// </summary>
    public static void RewriteSender(MimeMessage msg, string sender, string sendingMailbox)
    {
        var original = msg.From.Mailboxes.FirstOrDefault() ?? new MailboxAddress("", sender);
        var name = string.IsNullOrWhiteSpace(original.Name) ? sender : $"{original.Name} ({sender})";
        msg.Headers.Remove("X-Original-From");
        msg.Headers.Add("X-Original-From", original.ToString());
        if (!msg.ReplyTo.Mailboxes.Any()) msg.ReplyTo.Add(new MailboxAddress(original.Name, original.Address));
        msg.From.Clear();
        msg.From.Add(new MailboxAddress(name, sendingMailbox));
        msg.Sender = null;
    }

    private static bool Same(MailboxAddress a, MailboxAddress b) =>
        string.Equals(a.Address, b.Address, StringComparison.OrdinalIgnoreCase);

    /// <summary>Wandelt die MIME-Nachricht in einen Graph-Entwurf plus Anhangsliste um (für große Mails).</summary>
    public static (JsonObject Message, List<AttachmentData> Attachments) BuildDraft(MimeMessage msg)
    {
        TextPart? html = null, text = null;
        foreach (var part in msg.BodyParts.OfType<TextPart>())
        {
            if (part.IsAttachment) continue;
            if (html is null && part.IsHtml) html = part;
            else if (text is null && part.IsPlain) text = part;
        }
        var bodyPart = html ?? text;

        var message = new JsonObject
        {
            ["subject"] = msg.Subject ?? "",
            ["body"] = new JsonObject
            {
                ["contentType"] = html is not null ? "HTML" : "Text",
                ["content"] = bodyPart?.Text ?? "",
            },
            ["toRecipients"] = Recipients(msg.To),
            ["ccRecipients"] = Recipients(msg.Cc),
            ["bccRecipients"] = Recipients(msg.Bcc),
            ["replyTo"] = Recipients(msg.ReplyTo),
            ["importance"] = Importance(msg),
        };
        if (msg.From.Mailboxes.FirstOrDefault() is { } from)
            message["from"] = Address(from);

        var attachments = new List<AttachmentData>();
        var htmlText = html?.Text ?? "";
        var n = 0;
        foreach (var entity in msg.BodyParts)
        {
            if (ReferenceEquals(entity, html) || ReferenceEquals(entity, text)) continue;
            n++;
            switch (entity)
            {
                case MessagePart { Message: { } inner } mp:
                {
                    using var ms = new MemoryStream();
                    inner.WriteTo(ms);
                    var name = mp.ContentDisposition?.FileName ?? (string.IsNullOrWhiteSpace(inner.Subject) ? $"Nachricht{n}" : inner.Subject) + ".eml";
                    attachments.Add(new AttachmentData(SafeName(name), "message/rfc822", ms.ToArray(), false, null));
                    break;
                }
                case MimePart p when p.Content is not null:
                {
                    using var ms = new MemoryStream();
                    p.Content.DecodeTo(ms);
                    var contentId = string.IsNullOrEmpty(p.ContentId) ? null : p.ContentId.Trim('<', '>');
                    var inline = contentId is not null && htmlText.Contains("cid:" + contentId, StringComparison.OrdinalIgnoreCase);
                    attachments.Add(new AttachmentData(SafeName(p.FileName ?? DefaultName(p, n)), p.ContentType.MimeType, ms.ToArray(), inline, contentId));
                    break;
                }
            }
        }

        // Reine Kalendernachrichten ohne Text: Inhalt als calendar.ics anhängen (wird oben bereits erfasst).
        return (message, attachments);
    }

    private static string DefaultName(MimePart p, int n)
    {
        if (p.ContentType.IsMimeType("text", "calendar")) return "calendar.ics";
        return MimeTypes.TryGetExtension(p.ContentType.MimeType, out var ext) ? $"Anhang{n}{ext}" : $"Anhang{n}.bin";
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "Anhang" : clean.Length > 200 ? clean[..200] : clean;
    }

    private static JsonArray Recipients(InternetAddressList list) =>
        new(list.Mailboxes.Select(m => (JsonNode)Address(m)).ToArray());

    private static JsonObject Address(MailboxAddress m) => new()
    {
        ["emailAddress"] = new JsonObject { ["address"] = m.Address, ["name"] = string.IsNullOrEmpty(m.Name) ? m.Address : m.Name },
    };

    private static string Importance(MimeMessage msg) =>
        msg.Importance switch
        {
            MessageImportance.High => "high",
            MessageImportance.Low => "low",
            _ => msg.XPriority switch
            {
                XMessagePriority.Highest or XMessagePriority.High => "high",
                XMessagePriority.Lowest or XMessagePriority.Low => "low",
                _ => "normal",
            },
        };
}
