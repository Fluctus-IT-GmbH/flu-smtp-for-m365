using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using MimeKit;
using MimeKit.Utils;
using SmtpServer;
using SmtpServer.IO;
using SmtpServer.Mail;
using SmtpServer.Net;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace Flu.SmtpForM365.Smtp;

internal static class SessionExtensions
{
    public static IPAddress? RemoteAddress(this ISessionContext context) =>
        context.Properties.TryGetValue(EndpointListener.RemoteEndPointKey, out var ep) && ep is IPEndPoint ip
            ? IpAllowList.Normalize(ip.Address)
            : null;
}

/// <summary>
/// Prüft die Absender-IP direkt beim Verbindungsaufbau. Nicht freigegebene Clients bekommen
/// „554“ und werden getrennt, bevor sie überhaupt einen SMTP-Befehl senden können.
/// Freigegebene Verbindungen bekommen einen Wächter für die Größengrenze (<see cref="SizeGuardPipe"/>).
/// </summary>
internal sealed class AllowListEndpointListenerFactory(Func<IpAllowList> allowList, ILogger logger, RelayStats stats, long maxMessageBytes)
    : EndpointListenerFactory
{
    public override IEndpointListener CreateListener(IEndpointDefinition endpointDefinition) =>
        new Listener(base.CreateListener(endpointDefinition), allowList, logger, stats, maxMessageBytes);

    private sealed class Listener(IEndpointListener inner, Func<IpAllowList> allowList, ILogger logger, RelayStats stats, long maxMessageBytes)
        : IEndpointListener
    {
        private static readonly byte[] Denied = Encoding.ASCII.GetBytes("554 5.7.1 Zugriff verweigert: IP-Adresse nicht freigegeben\r\n");

        public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
        {
            while (true)
            {
                var pipe = await inner.GetPipeAsync(context, cancellationToken).ConfigureAwait(false);
                var remote = context.RemoteAddress();
                if (allowList().IsAllowed(remote)) return new SizeGuardPipe(pipe, maxMessageBytes);

                stats.Rejected();
                logger.LogWarning("Verbindung von {Ip} abgewiesen: nicht in der Freigabeliste.", remote);
                try
                {
                    await pipe.Output.WriteAsync(Denied, cancellationToken).ConfigureAwait(false);
                    await pipe.Output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch { /* Client ist schon weg */ }
                finally
                {
                    pipe.Dispose();
                    context.Properties.Remove(EndpointListener.LocalEndPointKey);
                    context.Properties.Remove(EndpointListener.RemoteEndPointKey);
                }
            }
        }

        public void Dispose() => inner.Dispose();
    }
}

/// <summary>Prüft Absender und angekündigte Größe schon bei MAIL FROM.</summary>
internal sealed class RelayMailboxFilter(SettingsStore settings, ILogger logger) : MailboxFilter
{
    public override Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox from, int size, CancellationToken cancellationToken)
    {
        var address = from.AsAddress();
        if (string.IsNullOrEmpty(address))
        {
            logger.LogWarning("Leerer Umschlag-Absender (<>) von {Ip} abgewiesen.", context.RemoteAddress());
            return Task.FromResult(false);
        }
        if (!SenderPolicy.IsAllowed(address, settings.Current.Delivery))
        {
            logger.LogWarning("Absender {From} von {Ip} ist nicht erlaubt.", address, context.RemoteAddress());
            return Task.FromResult(false);
        }
        return Task.FromResult(true);
    }

    public override Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken) =>
        Task.FromResult(!string.IsNullOrEmpty(to.AsAddress()));
}

public static class SenderPolicy
{
    public static bool IsAllowed(string address, DeliverySettings delivery)
    {
        if (delivery.AllowedSenders.Count == 0) return true;
        address = address.Trim().ToLowerInvariant();
        var at = address.LastIndexOf('@');
        var domain = at >= 0 ? address[at..] : "";
        return delivery.AllowedSenders.Any(a => a == address || (a.StartsWith('@') && a == domain));
    }
}

/// <summary>Legt jede angenommene Mail in der Warteschlange ab.</summary>
internal sealed class QueueingMessageStore(MailQueue queue, SettingsStore settings, RelayStats stats, ILogger logger) : MessageStore
{
    /// <summary>Microsoft Graph nimmt höchstens 500 Empfänger je Mail an.</summary>
    public const int MaxRecipients = 500;

    public override async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
    {
        var remote = context.RemoteAddress()?.ToString() ?? "";
        var max = RelayLimits.EffectiveMaxMessageBytes(settings.Current.Delivery);
        if (buffer.Length > max)
        {
            logger.LogWarning("Mail von {Ip} mit {Size} Bytes abgewiesen: größer als {Max} Bytes.", remote, buffer.Length, max);
            return new SmtpResponse(SmtpReplyCode.SizeLimitExceeded, $"5.3.4 Nachricht zu groß (höchstens {max / 1024 / 1024.0:0.#} MB)");
        }

        // Zu viele Empfänger erst hier abweisen, mit einer einzigen klaren Antwort. Ein 452 je RCPT würde SmtpServer
        // nach wenigen Fehlern in Folge mit dem Abbruch der Sitzung quittieren (MaxRetryCount).
        var recipients = transaction.To.Select(t => t.AsAddress()).Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (recipients > MaxRecipients)
        {
            logger.LogWarning("Mail von {Ip} mit {Count} Empfängern abgewiesen: höchstens {Max} erlaubt.", remote, recipients, MaxRecipients);
            return new SmtpResponse(SmtpReplyCode.TransactionFailed, $"5.5.3 Zu viele Empfänger ({recipients}), höchstens {MaxRecipients} je Mail");
        }

        string subject = "", headerFrom = "";
        string? rejection = null;
        var hasMessageId = false;
        try
        {
            // Den SMTP-Puffer direkt lesen statt ihn zu kopieren: Große Mails liegen sonst ein weiteres Mal im Speicher.
            await using var stream = PipeReader.Create(buffer).AsStream();
            var headers = await HeaderList.LoadAsync(Mail.MessagePreparer.Parser, stream, cancellationToken);
            subject = Truncate(headers[HeaderId.Subject] ?? "", 200);
            hasMessageId = !string.IsNullOrEmpty(MimeUtils.ParseMessageId(headers[HeaderId.MessageId] ?? ""));

            // Den Absender in der Kopfzeile genauso prüfen wie den Umschlag, damit das Gerät die Ablehnung sofort bekommt.
            // Mehrere Absender werden abgewiesen: Sonst ließe sich neben einer erlaubten Adresse eine beliebige zweite mitsenden.
            var fromHeaders = headers.Where(h => h.Id == HeaderId.From).ToList();
            var mailboxes = fromHeaders.Count == 1 && InternetAddressList.TryParse(Mail.MessagePreparer.Parser, fromHeaders[0].Value, out var list)
                ? list.Mailboxes.ToList() : [];
            if (fromHeaders.Count > 1 || mailboxes.Count > 1)
                rejection = "5.7.1 Die Mail hat mehrere Absender (From), erlaubt ist genau einer";
            else if (mailboxes.Count == 1)
            {
                headerFrom = Truncate(mailboxes[0].Address, 200);
                if (!SenderPolicy.IsAllowed(mailboxes[0].Address, settings.Current.Delivery))
                    rejection = $"5.7.1 Absender {headerFrom} ist nicht erlaubt";
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Kopfzeilen konnten nicht gelesen werden.");
        }

        if (rejection is not null)
        {
            logger.LogWarning("Mail von {Ip} abgewiesen: {Reason}.", remote, rejection[6..]);
            return new SmtpResponse(SmtpReplyCode.MailboxUnavailable, rejection);
        }

        // Fehlt die Message-ID, wird sie hier einmal vergeben und mit dem Auftrag gespeichert. So bleibt sie über alle
        // Versuche und Neustarts gleich, und Exchange kann eine doppelt angekommene Mail erkennen.
        var messageId = hasMessageId ? null : MimeUtils.GenerateMessageId();
        try
        {
            var entry = await queue.EnqueueAsync(buffer, new QueueEntry
            {
                ReceivedAt = DateTimeOffset.UtcNow,
                RemoteIp = remote,
                EnvelopeFrom = transaction.From.AsAddress() ?? "",
                Recipients = transaction.To.Select(t => t.AsAddress()).Where(a => !string.IsNullOrEmpty(a)).ToList()!,
                Subject = subject,
                HeaderFrom = headerFrom,
                MessageId = messageId,
            }, cancellationToken);
            stats.Accepted();
            logger.LogInformation("Mail {Id} angenommen von {Ip}: {From} → {Count} Empfänger, {Size} Bytes.",
                entry.Id, remote, entry.EnvelopeFrom, entry.Recipients.Count, entry.Size);
            return new SmtpResponse(SmtpReplyCode.Ok, $"2.0.0 Angenommen, Auftrag {entry.Id}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Mail von {Ip} konnte nicht gespeichert werden.", remote);
            return new SmtpResponse(SmtpReplyCode.InsufficientStorage, "4.3.1 Mail konnte nicht gespeichert werden, bitte später erneut senden");
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
