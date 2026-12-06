using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Queue;
using MimeKit;

namespace Flu.SmtpForM365.Mail;

public enum DeliveryPath { Direct, Draft }

/// <summary>Stellt eine Mail aus der Warteschlange über Graph zu.</summary>
public sealed class RelayDelivery(GraphMailClient graph, SettingsStore settings, ILogger<RelayDelivery> logger)
{
    /// <param name="saveProgress">Speichert den Entwurfsstand, damit eine Wiederholung dort weitermacht.</param>
    public async Task<DeliveryPath> DeliverAsync(QueueEntry entry, Stream raw, Func<DraftProgress, Task> saveProgress, CancellationToken ct)
    {
        var delivery = settings.Current.Delivery;
        MimeMessage msg;
        try
        {
            msg = await MimeMessage.LoadAsync(MessagePreparer.Parser, raw, ct);
        }
        catch (FormatException ex)
        {
            throw new DeliveryRejectedException("Die Mail ist kein gültiges MIME-Format: " + ex.Message);
        }

        var prepared = MessagePreparer.Prepare(msg, entry.EnvelopeFrom, entry.Recipients, delivery);

        // Eine begonnene Entwurfszustellung wird immer auf diesem Weg zu Ende geführt.
        if (entry.Draft is null)
        {
            using var ms = new MemoryStream();
            await msg.WriteToAsync(FormatOptions.Default, ms, ct);
            if (ms.Length <= RelayLimits.DirectSendMaxBytes)
            {
                await graph.SendMimeAsync(prepared.Mailbox, ms.ToArray(), ct);
                logger.LogInformation("Mail {Id} über Postfach {Mailbox} gesendet ({Size} Bytes, direkt).", entry.Id, prepared.Mailbox, ms.Length);
                return DeliveryPath.Direct;
            }
            if (!delivery.LargeMessagesEnabled)
                throw new DeliveryRejectedException(
                    $"Die Mail ist nach der Aufbereitung {ms.Length / 1024 / 1024.0:0.0} MB groß. Große Mails sind nicht aktiviert (Einstellung „Große Mails“).");
        }

        await DeliverAsDraftAsync(entry, msg, prepared, saveProgress, ct);
        return DeliveryPath.Draft;
    }

    private async Task DeliverAsDraftAsync(QueueEntry entry, MimeMessage msg, PreparedMessage prepared, Func<DraftProgress, Task> saveProgress, CancellationToken ct)
    {
        var (message, attachments) = MessagePreparer.BuildDraft(msg);
        var progress = entry.Draft;

        if (progress is not null && progress.Mailbox != prepared.Mailbox)
        {
            // Zuordnung wurde inzwischen geändert: alten Entwurf aufräumen und neu beginnen.
            await graph.DeleteMessageAsync(progress.Mailbox, progress.DraftId, ct);
            progress = null;
        }

        if (progress is { SendRequested: true })
        {
            // Senden wurde schon angestoßen, das Ergebnis war aber unklar.
            if (!await graph.MessageExistsAsync(progress.Mailbox, progress.DraftId, ct))
            {
                logger.LogInformation("Mail {Id}: Entwurf ist nicht mehr vorhanden, gilt als gesendet.", entry.Id);
                return;
            }
        }

        if (progress is not null && !await graph.MessageExistsAsync(progress.Mailbox, progress.DraftId, ct))
        {
            logger.LogWarning("Mail {Id}: Entwurf {Draft} fehlt, lege ihn neu an.", entry.Id, progress.DraftId);
            progress = null;
        }

        if (progress is null)
        {
            var draftId = await graph.CreateDraftAsync(prepared.Mailbox, message, ct);
            progress = new DraftProgress { Mailbox = prepared.Mailbox, DraftId = draftId };
            await saveProgress(progress);
        }

        for (var i = 0; i < attachments.Count; i++)
        {
            if (progress.UploadedAttachments.Contains(i)) continue;
            var a = attachments[i];
            if (a.Content.Length < RelayLimits.UploadSessionThresholdBytes)
            {
                var json = new JsonObject
                {
                    ["@odata.type"] = "#microsoft.graph.fileAttachment",
                    ["name"] = a.Name,
                    ["contentType"] = a.ContentType,
                    ["contentBytes"] = Convert.ToBase64String(a.Content),
                    ["isInline"] = a.IsInline,
                };
                if (a.ContentId is not null) json["contentId"] = a.ContentId;
                await graph.AddAttachmentAsync(progress.Mailbox, progress.DraftId, json, ct);
            }
            else
            {
                var item = new JsonObject
                {
                    ["attachmentType"] = "file",
                    ["name"] = a.Name,
                    ["size"] = a.Content.Length,
                    ["contentType"] = a.ContentType,
                    ["isInline"] = a.IsInline,
                };
                if (a.ContentId is not null) item["contentId"] = a.ContentId;
                var url = await graph.CreateUploadSessionAsync(progress.Mailbox, progress.DraftId, item, ct);
                await graph.UploadAsync(url, a.Content, ct);
            }
            progress = progress with { UploadedAttachments = [.. progress.UploadedAttachments, i] };
            await saveProgress(progress);
        }

        progress = progress with { SendRequested = true };
        await saveProgress(progress);
        await graph.SendDraftAsync(progress.Mailbox, progress.DraftId, ct);
        logger.LogInformation("Mail {Id} über Postfach {Mailbox} gesendet ({Count} Anhänge, Entwurf).", entry.Id, progress.Mailbox, attachments.Count);
    }
}
