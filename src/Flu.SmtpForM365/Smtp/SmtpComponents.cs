using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using MimeKit;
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
/// </summary>
internal sealed class AllowListEndpointListenerFactory(Func<IpAllowList> allowList, ILogger logger, RelayStats stats)
    : EndpointListenerFactory
{
    public override IEndpointListener CreateListener(IEndpointDefinition endpointDefinition) =>
        new Listener(base.CreateListener(endpointDefinition), allowList, logger, stats);

    private sealed class Listener(IEndpointListener inner, Func<IpAllowList> allowList, ILogger logger, RelayStats stats)
        : IEndpointListener
    {
        private static readonly byte[] Denied = Encoding.ASCII.GetBytes("554 5.7.1 Zugriff verweigert: IP-Adresse nicht freigegeben\r\n");

        public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
        {
            while (true)
            {
                var pipe = await inner.GetPipeAsync(context, cancellationToken).ConfigureAwait(false);
                var remote = context.RemoteAddress();
                if (allowList().IsAllowed(remote)) return pipe;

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
    public override async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
    {
        var remote = context.RemoteAddress()?.ToString() ?? "";
        var max = RelayLimits.EffectiveMaxMessageBytes(settings.Current.Delivery);
        if (buffer.Length > max)
        {
            logger.LogWarning("Mail von {Ip} mit {Size} Bytes abgewiesen: größer als {Max} Bytes.", remote, buffer.Length, max);
            return new SmtpResponse(SmtpReplyCode.SizeLimitExceeded, $"5.3.4 Nachricht zu groß (höchstens {max / 1024 / 1024.0:0.#} MB)");
        }

        var data = buffer.ToArray();
        string subject = "", headerFrom = "";
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var headers = HeaderList.Load(Mail.MessagePreparer.Parser, ms, cancellationToken);
            subject = Truncate(headers[HeaderId.Subject] ?? "", 200);
            headerFrom = Truncate(headers[HeaderId.From] is { } f && InternetAddressList.TryParse(f, out var list)
                ? list.Mailboxes.FirstOrDefault()?.Address ?? "" : "", 200);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Kopfzeilen konnten nicht gelesen werden.");
        }

        try
        {
            var entry = await queue.EnqueueAsync(data, new QueueEntry
            {
                ReceivedAt = DateTimeOffset.UtcNow,
                RemoteIp = remote,
                EnvelopeFrom = transaction.From.AsAddress() ?? "",
                Recipients = transaction.To.Select(t => t.AsAddress()).Where(a => !string.IsNullOrEmpty(a)).ToList()!,
                Subject = subject,
                HeaderFrom = headerFrom,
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
