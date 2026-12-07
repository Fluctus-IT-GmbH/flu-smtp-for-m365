using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Queue;
using MimeKit;
using MimeKit.IO;

namespace Flu.SmtpForM365.Mail;

public enum DeliveryPath { Direct, Draft }

/// <summary>
/// Stellt eine Mail aus der Warteschlange über Graph zu. Kann der Absender selbst nicht senden
/// (Verteilerliste, Alias, Adresse ohne Postfach), geht die Mail über das Versandpostfach hinaus:
/// erst im Namen des Absenders („Senden als“), auf Wunsch zuletzt mit umgeschriebenem Absender.
/// </summary>
public sealed class RelayDelivery(GraphMailClient graph, SettingsStore settings, ILogger<RelayDelivery> logger)
{
    /// <summary>Graph-Fehler, bei denen der Absender bzw. das Postfach nicht senden kann: Dann kommt der nächste Weg dran.</summary>
    private static readonly HashSet<string> SenderCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ErrorInvalidUser", "MailboxNotEnabledForRESTAPI", "ResourceNotFound", "ErrorSendAsDenied", "ErrorAccessDenied", "AccessDenied",
    };

    /// <summary>So lange merkt sich das Relay, welcher Weg für einen Absender funktioniert hat.</summary>
    private static readonly TimeSpan RememberRoute = TimeSpan.FromHours(1);

    private sealed record Route(string Mailbox, bool Rewrite);

    private readonly ConcurrentDictionary<string, (Route Route, DateTimeOffset Until)> _known = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="saveProgress">Speichert den Entwurfsstand (null = kein Entwurf), damit eine Wiederholung dort weitermacht.</param>
    public async Task<DeliveryPath> DeliverAsync(QueueEntry entry, Stream raw, Func<DraftProgress?, Task> saveProgress, CancellationToken ct)
    {
        var draft = new DraftState(entry.Draft, saveProgress);

        // Senden war schon angestoßen: zuerst auf dem eigenen Postfach klären, ob der Entwurf weg ist. Das gilt auch dann,
        // wenn Zuordnung oder Versandpostfach inzwischen geändert wurden, sonst ginge die Mail ein zweites Mal hinaus.
        if (entry.Draft is { SendRequested: true, DraftId.Length: > 0 } requested && await FinishRequestedDraftAsync(entry, requested, draft, ct))
            return DeliveryPath.Draft;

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

        var prepared = MessagePreparer.Prepare(msg, entry.EnvelopeFrom, entry.Recipients, delivery,
            checkSender: entry.Origin != QueueEntry.NotificationOrigin, messageId: entry.MessageId);
        var routes = Routes(prepared, delivery);
        var normal = routes[0];
        var key = $"{prepared.Sender}|{prepared.Mailbox}|{delivery.SendingMailbox}|{delivery.RewriteUnknownSenders}";

        // Ein begonnener Entwurf wird auf seinem Weg zu Ende geführt; sonst zuerst der Weg, der zuletzt funktioniert hat.
        if (draft.Progress is { } begun) Prefer(routes, r => Same(r.Mailbox, begun.Mailbox) && r.Rewrite == begun.Rewritten);
        else if (_known.TryGetValue(key, out var known) && known.Until > DateTimeOffset.UtcNow) Prefer(routes, r => r == known.Route);

        var failures = new List<(Route Route, GraphException Error)>();
        foreach (var route in routes)
        {
            var outgoing = route.Rewrite ? await RewrittenCopyAsync(msg, prepared.Sender, route.Mailbox, ct) : msg;
            try
            {
                var path = await DeliverOnRouteAsync(entry, outgoing, route, delivery, draft, ct);
                if (route == normal) _known.TryRemove(key, out _);
                else
                {
                    _known[key] = (route, DateTimeOffset.UtcNow + RememberRoute);
                    logger.LogInformation(route.Rewrite
                            ? "Mail {Id}: {Sender} kann nicht senden, Absender auf Versandpostfach {Mailbox} umgeschrieben (Antworten gehen an den ursprünglichen Absender)."
                            : "Mail {Id}: {Sender} hat kein sendefähiges Postfach, gesendet über Versandpostfach {Mailbox} („Senden als“).",
                        entry.Id, prepared.Sender, route.Mailbox);
                }
                return path;
            }
            catch (GraphException ex) when (!ex.IsTransient && SenderCodes.Contains(ex.Code))
            {
                failures.Add((route, ex));
                if (draft.Progress is { } p)
                {
                    // Der Entwurf gehört zu diesem Weg und ist nicht gesendet: aufräumen, der nächste Weg beginnt neu.
                    try { await graph.DeleteMessageAsync(p.Mailbox, p.DraftId, ct); }
                    catch (GraphException) { /* bleibt im Entwurfsordner liegen, schadet nicht */ }
                    await draft.SetAsync(null);
                }
                if (failures.Count < routes.Count)
                    logger.LogInformation("Mail {Id}: Postfach {Mailbox} kann nicht als {Sender} senden ({Code}), versuche den nächsten Weg.",
                        entry.Id, route.Mailbox, prepared.Sender, ex.Code);
            }
        }

        throw NoRouteError(prepared, delivery, failures);
    }

    /// <summary>
    /// Führt einen Entwurf zu Ende, dessen Senden schon angestoßen war. true: erledigt (gesendet oder schon weg).
    /// false: Das Postfach kann nicht mehr senden, der Entwurf ist entfernt, die normalen Wege kommen dran.
    /// </summary>
    private async Task<bool> FinishRequestedDraftAsync(QueueEntry entry, DraftProgress p, DraftState draft, CancellationToken ct)
    {
        if (!await graph.MessageExistsAsync(p.Mailbox, p.DraftId, ct))
        {
            logger.LogInformation("Mail {Id}: Entwurf ist nicht mehr vorhanden, gilt als gesendet.", entry.Id);
            return true;
        }
        try
        {
            // Alle Anhänge sind schon hochgeladen, SendRequested wird erst danach gesetzt: nur noch senden.
            await graph.SendDraftAsync(p.Mailbox, p.DraftId, ct);
            logger.LogInformation("Mail {Id} über Postfach {Mailbox} gesendet (Entwurf, erneuter Versuch).", entry.Id, p.Mailbox);
            return true;
        }
        catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            // Eben war der Entwurf noch da, jetzt nicht mehr: Er wurde inzwischen gesendet.
            logger.LogInformation("Mail {Id}: Entwurf ist nicht mehr vorhanden, gilt als gesendet.", entry.Id);
            return true;
        }
        catch (GraphException ex) when (!ex.IsTransient && SenderCodes.Contains(ex.Code))
        {
            logger.LogInformation("Mail {Id}: Postfach {Mailbox} kann den Entwurf nicht senden ({Code}), beginne neu.", entry.Id, p.Mailbox, ex.Code);
            try { await graph.DeleteMessageAsync(p.Mailbox, p.DraftId, ct); }
            catch (GraphException) { /* bleibt im Entwurfsordner liegen, schadet nicht */ }
            await draft.SetAsync(null);
            return false;
        }
    }

    /// <summary>Wege in der Reihenfolge, in der sie versucht werden.</summary>
    private static List<Route> Routes(PreparedMessage p, DeliverySettings d)
    {
        var routes = new List<Route> { new(p.Mailbox, false) };
        var sending = d.SendingMailbox.Trim();
        if (sending.Length == 0) return routes;
        if (!Same(sending, p.Mailbox)) routes.Add(new Route(sending, false));
        if (d.RewriteUnknownSenders && !Same(sending, p.Sender)) routes.Add(new Route(sending, true));
        return routes;
    }

    /// <summary>Umgeschrieben wird eine Kopie, damit ein danach versuchter Weg die Mail unverändert bekommt.</summary>
    private static async Task<MimeMessage> RewrittenCopyAsync(MimeMessage msg, string sender, string mailbox, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await msg.WriteToAsync(FormatOptions.Default, ms, ct);
        ms.Position = 0;
        var copy = await MimeMessage.LoadAsync(MessagePreparer.Parser, ms, ct);
        MessagePreparer.RewriteSender(copy, sender, mailbox);
        return copy;
    }

    private static void Prefer(List<Route> routes, Func<Route, bool> match)
    {
        var i = routes.FindIndex(r => match(r));
        if (i <= 0) return;
        var r = routes[i];
        routes.RemoveAt(i);
        routes.Insert(0, r);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsAccessDenied(GraphException g) => g.Code is "ErrorAccessDenied" or "AccessDenied";

    /// <summary>Kein Weg hat funktioniert: Fehlermeldung mit dem, was der Administrator tun kann.</summary>
    private static Exception NoRouteError(PreparedMessage p, DeliverySettings d, List<(Route Route, GraphException Error)> failures)
    {
        var last = failures[^1].Error;
        // Nur ein Weg und der scheitert an den Rechten der Anwendung: Hinweis auf Exchange-RBAC (QueueWorker.Describe).
        if (failures.Count == 1 && IsAccessDenied(last)) return last;

        var sending = d.SendingMailbox.Trim();
        var codes = string.Join(", ", failures.Select(f => $"{f.Route.Mailbox}{(f.Route.Rewrite ? " mit umgeschriebenem Absender" : "")}: {f.Error.Code}"));
        string hint;
        if (sending.Length == 0 && !Same(p.Mailbox, p.Sender))
            hint = $"Das Postfach {p.Mailbox} darf nicht als {p.Sender} senden. Ist {p.Sender} ein Alias von {p.Mailbox}, in Exchange Online " +
                   "Set-OrganizationConfig -SendFromAliasEnabled $true setzen; sonst „Senden als“ erteilen: " +
                   $"Add-RecipientPermission -Identity {p.Sender} -Trustee {p.Mailbox} -AccessRights SendAs.";
        else if (sending.Length == 0)
            hint = $"Ist {p.Sender} eine Verteilerliste, ein Alias oder eine Adresse ohne Postfach, unter Einstellungen › Zustellung ein Versandpostfach eintragen. " +
                   $"Für eine Verteilerliste braucht es dort „Senden als“: Add-RecipientPermission -Identity {p.Sender} -Trustee <Versandpostfach> -AccessRights SendAs. " +
                   "Für ein Alias genügt eine Postfach-Zuordnung. Für eine Adresse ohne Postfach ein freigegebenes Postfach anlegen oder „Absender umschreiben“ einschalten.";
        else if (failures.Any(f => f.Route.Rewrite) || failures.All(f => Same(f.Route.Mailbox, sending)))
            hint = $"Auch das Versandpostfach {sending} selbst konnte nicht senden. Prüfen, ob es ein Postfach ist und im Exchange-Bereich der Anwendung liegt " +
                   "(bei einer Absendergruppe: Mitglied der Gruppe).";
        else
            hint = $"Das Versandpostfach {sending} darf nicht im Namen von {p.Sender} senden. Für eine Verteilerliste „Senden als“ erteilen: " +
                   $"Add-RecipientPermission -Identity {p.Sender} -Trustee {sending} -AccessRights SendAs (wirkt nach bis zu einer Stunde). " +
                   $"Gibt es {p.Sender} gar nicht, ein freigegebenes Postfach anlegen oder „Absender umschreiben“ einschalten.";
        return new DeliveryRejectedException($"{p.Sender} kann nicht senden ({codes}). {hint}");
    }

    private async Task<DeliveryPath> DeliverOnRouteAsync(QueueEntry entry, MimeMessage msg, Route route, DeliverySettings delivery, DraftState draft, CancellationToken ct)
    {
        // Eine begonnene Entwurfszustellung wird immer auf diesem Weg zu Ende geführt.
        if (draft.Progress is null)
        {
            // Erst nur messen: Eine große Mail soll nicht noch einmal komplett in den Speicher geschrieben werden.
            long size;
            using (var measure = new MeasuringStream())
            {
                await msg.WriteToAsync(FormatOptions.Default, measure, ct);
                size = measure.Length;
            }
            if (size <= RelayLimits.DirectSendMaxBytes)
            {
                using var ms = new MemoryStream((int)size);
                await msg.WriteToAsync(FormatOptions.Default, ms, ct);
                await graph.SendMimeAsync(route.Mailbox, ms.ToArray(), ct);
                logger.LogInformation("Mail {Id} über Postfach {Mailbox} gesendet ({Size} Bytes, direkt).", entry.Id, route.Mailbox, ms.Length);
                return DeliveryPath.Direct;
            }
            if (!delivery.LargeMessagesEnabled)
                throw new DeliveryRejectedException(
                    $"Die Mail ist nach der Aufbereitung {size / 1024 / 1024.0:0.0} MB groß. Große Mails sind nicht aktiviert (Einstellung „Große Mails“).");
        }

        await DeliverAsDraftAsync(entry, msg, route, draft, ct);
        return DeliveryPath.Draft;
    }

    private async Task DeliverAsDraftAsync(QueueEntry entry, MimeMessage msg, Route route, DraftState draft, CancellationToken ct)
    {
        var (message, attachments) = MessagePreparer.BuildDraft(msg);
        var progress = draft.Progress;

        if (progress is not null && (!Same(progress.Mailbox, route.Mailbox) || progress.Rewritten != route.Rewrite))
        {
            // Zuordnung oder Weg wurde inzwischen geändert: alten Entwurf aufräumen und neu beginnen.
            // Ein schon angestoßenes Senden kommt hier nicht an, das klärt FinishRequestedDraftAsync vorher.
            await graph.DeleteMessageAsync(progress.Mailbox, progress.DraftId, ct);
            progress = null;
        }

        if (progress is not null && !await graph.MessageExistsAsync(progress.Mailbox, progress.DraftId, ct))
        {
            logger.LogWarning("Mail {Id}: Entwurf {Draft} fehlt, lege ihn neu an.", entry.Id, progress.DraftId);
            progress = null;
        }

        if (progress is null)
        {
            var draftId = await graph.CreateDraftAsync(route.Mailbox, message, ct);
            progress = new DraftProgress { Mailbox = route.Mailbox, DraftId = draftId, Rewritten = route.Rewrite };
            await draft.SetAsync(progress);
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
            // Scheitert hier das Schreiben der Begleitdatei, gilt der Stand im Speicher weiter. Erst nach einem Neustart
            // wird der Anhang erneut hochgeladen und steht dann doppelt im Entwurf. Bewusst hingenommen (mindestens einmal).
            progress = progress with { UploadedAttachments = [.. progress.UploadedAttachments, i] };
            await draft.SetAsync(progress);
        }

        progress = progress with { SendRequested = true };
        await draft.SetAsync(progress);
        await graph.SendDraftAsync(progress.Mailbox, progress.DraftId, ct);
        logger.LogInformation("Mail {Id} über Postfach {Mailbox} gesendet ({Count} Anhänge, Entwurf).", entry.Id, progress.Mailbox, attachments.Count);
    }

    /// <summary>
    /// Einen begonnenen, nicht gesendeten Entwurf entfernen, wenn die Mail aufgegeben oder gelöscht wird.
    /// Sonst bleibt er im Entwurfsordner des Postfachs liegen, samt Inhalt und Anhängen.
    /// </summary>
    public async Task DiscardDraftAsync(QueueEntry entry, CancellationToken ct)
    {
        if (entry.Draft is not { DraftId.Length: > 0 } p) return;
        try
        {
            await graph.DeleteMessageAsync(p.Mailbox, p.DraftId, ct);
            logger.LogInformation("Mail {Id}: Entwurf im Postfach {Mailbox} entfernt.", entry.Id, p.Mailbox);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Mail {Id}: Entwurf im Postfach {Mailbox} konnte nicht entfernt werden, bitte dort im Ordner Entwürfe löschen. {Error}",
                entry.Id, p.Mailbox, ex.Message);
        }
    }

    /// <summary>Aktueller Entwurfsstand dieser Zustellung, jede Änderung wird sofort gespeichert.</summary>
    private sealed class DraftState(DraftProgress? progress, Func<DraftProgress?, Task> save)
    {
        public DraftProgress? Progress { get; private set; } = progress;

        public Task SetAsync(DraftProgress? p)
        {
            Progress = p;
            return save(p);
        }
    }
}
