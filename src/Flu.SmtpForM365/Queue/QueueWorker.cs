using System.Collections.Concurrent;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Security;
using Flu.SmtpForM365.Smtp;
using Microsoft.Identity.Client;

namespace Flu.SmtpForM365.Queue;

/// <summary>Arbeitet die Warteschlange ab: zustellen, bei vorübergehenden Fehlern später erneut versuchen.</summary>
public sealed class QueueWorker(
    MailQueue queue,
    RelayDelivery delivery,
    Notifier notifier,
    SettingsStore settings,
    RelayStats stats,
    AppPaths paths,
    ILogger<QueueWorker> logger) : BackgroundService
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1),
    ];

    private DateTimeOffset _lastHousekeeping = DateTimeOffset.MinValue;

    public string? LastError { get; private set; }
    public DateTimeOffset? LastErrorAt { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Kürzere Aufbewahrung gilt sofort, nicht erst bei der nächsten Wartung.
        settings.Changed += OnSettingsChanged;
        var running = new List<Task>();
        Task? large = null;
        Task? waitTask = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            running.RemoveAll(t => t.IsCompleted);
            if (large is { IsCompleted: true }) large = null;
            var slots = settings.Current.Delivery.Parallelism - running.Count;
            if (slots > 0)
            {
                // Große Mails liegen beim Versand mehrfach im Speicher, daher immer nur eine gleichzeitig.
                foreach (var entry in queue.ClaimDue(DateTimeOffset.UtcNow, slots, allowLarge: large is null))
                {
                    var task = Task.Run(() => ProcessAsync(entry, stoppingToken), CancellationToken.None);
                    running.Add(task);
                    if (MailQueue.IsLarge(entry)) large = task;
                }
            }

            if (DateTimeOffset.UtcNow - _lastHousekeeping > TimeSpan.FromHours(6))
            {
                _lastHousekeeping = DateTimeOffset.UtcNow;
                await HousekeepingAsync(stoppingToken);
            }

            // Aufwachen bei neuer Mail, wenn eine Zustellung fertig ist, spätestens nach 5 Sekunden.
            // Ein noch offener Warter wird weiterverwendet: Ein verwaister Warter würde sonst den nächsten Weckruf verbrauchen.
            if (waitTask is null || waitTask.IsCompleted)
                waitTask = queue.WaitForWorkAsync(TimeSpan.FromSeconds(5), stoppingToken);
            if (running.Count > 0) await Task.WhenAny(waitTask, Task.WhenAny(running));
            else await waitTask;
        }
        try { await Task.WhenAll(running); } catch { /* Abbruch beim Stoppen */ }
        settings.Changed -= OnSettingsChanged;
    }

    private void OnSettingsChanged(RelaySettings old, RelaySettings now)
    {
        if (now.Logs.RetentionDays >= old.Logs.RetentionDays && now.Delivery.FailedRetentionDays >= old.Delivery.FailedRetentionDays) return;
        try { Purge(now); }
        catch (Exception ex) { logger.LogError(ex, "Fehler beim Löschen alter Dateien."); }
    }

    /// <summary>Alte fehlgeschlagene Mails und Protokolldateien löschen.</summary>
    private void Purge(RelaySettings s)
    {
        var purged = queue.PurgeFailedOlderThan(TimeSpan.FromDays(s.Delivery.FailedRetentionDays));
        if (purged > 0) logger.LogInformation("{Count} alte fehlgeschlagene Mails gelöscht.", purged);
        var logs = LogFiles.Purge(paths.LogDirectory, TimeSpan.FromDays(s.Logs.RetentionDays));
        if (logs > 0) logger.LogInformation("{Count} Protokolldateien älter als {Days} Tage gelöscht.", logs, s.Logs.RetentionDays);
    }

    private async Task ProcessAsync(QueueEntry entry, CancellationToken ct)
    {
        try
        {
            entry = entry with { Attempts = entry.Attempts + 1 };
            queue.Update(entry);

            var current = entry;
            await using (var raw = new FileStream(queue.MessagePath(entry), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous))
            {
                await delivery.DeliverAsync(entry, raw, progress =>
                {
                    current = current with { Draft = progress };
                    queue.Update(current);
                    return Task.CompletedTask;
                }, ct);
            }

            // Erst nach dem Schließen löschen, sonst bleibt die .eml-Datei liegen.
            queue.Complete(entry.Id);
            stats.Sent();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Dienst wird gestoppt: Mail bleibt in der Warteschlange.
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(queue.Get(entry.Id) ?? entry, ex);
        }
        finally
        {
            queue.EndDelivery(entry.Id);
        }
    }

    private async Task HandleFailureAsync(QueueEntry entry, Exception ex)
    {
        try
        {
            await RecordFailureAsync(entry, ex);
        }
        catch (Exception inner)
        {
            // Der Zustand ließ sich nicht speichern (Platte voll, Datei gesperrt). Ohne diese Bremse
            // holt Due() die Mail sofort wieder und der Worker dreht ohne Pause im Kreis.
            var delay = DelayFor(entry.Attempts, null);
            queue.Defer(entry.Id, DateTimeOffset.UtcNow + delay);
            LastError = "Zustand einer Mail konnte nicht gespeichert werden: " + inner.Message;
            LastErrorAt = DateTimeOffset.UtcNow;
            logger.LogError(inner, "Mail {Id}: Zustand konnte nicht gespeichert werden, neuer Versuch in {Delay}. Ursprünglicher Fehler: {Error}",
                entry.Id, delay, ex.Message);
        }
    }

    private static TimeSpan DelayFor(int attempts, TimeSpan? retryAfter)
    {
        // „Erneut senden“ während einer Zustellung setzt den Zähler auf 0, daher nach unten begrenzen.
        var delay = Backoff[Math.Clamp(attempts - 1, 0, Backoff.Length - 1)];
        return retryAfter is { } ra && ra > delay ? ra : delay;
    }

    private async Task RecordFailureAsync(QueueEntry entry, Exception ex)
    {
        var (permanent, message, retryAfter) = Classify(ex);
        LastError = message;
        LastErrorAt = DateTimeOffset.UtcNow;

        var age = DateTimeOffset.UtcNow - entry.ReceivedAt;
        var maxAge = TimeSpan.FromHours(settings.Current.Delivery.MaxRetryHours);
        if (!permanent && age < maxAge)
        {
            var delay = DelayFor(entry.Attempts, retryAfter);
            queue.Update(entry with { LastError = message, NextAttemptAt = DateTimeOffset.UtcNow + delay });
            logger.LogWarning("Mail {Id}: Versuch {Attempt} fehlgeschlagen, neuer Versuch in {Delay}. {Error}",
                entry.Id, entry.Attempts, delay, message);
            return;
        }

        var reason = permanent ? message : $"Nach {entry.Attempts} Versuchen über {age.TotalHours:0.#} Stunden aufgegeben. Letzter Fehler: {message}";
        var failed = queue.MarkFailed(entry.Id, reason);
        if (failed is null) return;
        await delivery.DiscardDraftAsync(entry, CancellationToken.None);
        stats.Failed();
        logger.LogError("Mail {Id} ({From} → {Recipients}) endgültig fehlgeschlagen: {Error}",
            entry.Id, entry.HeaderFrom.Length > 0 ? entry.HeaderFrom : entry.EnvelopeFrom, string.Join(", ", entry.Recipients), reason);

        if (entry.Origin != QueueEntry.NotificationOrigin)
            await notifier.NotifyFailureAsync(failed, queue.MessagePath(failed), CancellationToken.None);
    }

    internal static (bool Permanent, string Message, TimeSpan? RetryAfter) Classify(Exception ex) => ex switch
    {
        DeliveryRejectedException d => (true, d.Message, null),
        // Nicht lesbare Adressen o. Ä. in der Mail: Ein weiterer Versuch ändert daran nichts.
        MimeKit.ParseException p => (true, "Die Mail ist nicht verarbeitbar: " + p.Message, null),
        GraphException g when g.IsTransient => (false, Describe(g), g.RetryAfter),
        GraphException g => (true, Describe(g), null),
        GraphConfigurationException c => (false, c.Message, null),
        MsalServiceException m => (false, "Anmeldung an Microsoft 365 fehlgeschlagen: " + m.Message, null),
        MsalException m => (false, "Anmeldung an Microsoft 365 fehlgeschlagen: " + m.Message, null),
        HttpRequestException h => (false, "Netzwerkfehler: " + h.Message, null),
        TaskCanceledException => (false, "Zeitüberschreitung bei der Verbindung zu Microsoft 365.", null),
        // Fehlt die Mail-Datei, hilft kein weiterer Versuch (z. B. von einem Virenscanner entfernt).
        FileNotFoundException or DirectoryNotFoundException => (true, "Die Mail-Datei fehlt, vermutlich von einem Virenscanner oder von Hand entfernt.", null),
        IOException io => (false, "Dateifehler: " + io.Message, null),
        _ => (false, ex.GetType().Name + ": " + ex.Message, null),
    };

    private static string Describe(GraphException g) => g.Code switch
    {
        "ErrorAccessDenied" or "Authorization_RequestDenied" or "AccessDenied" =>
            $"Zugriff verweigert ({g.Code}). Das Postfach liegt vermutlich nicht im Exchange-RBAC-Bereich der Anwendung oder das Recht fehlt.",
        "ErrorInvalidUser" or "MailboxNotEnabledForRESTAPI" or "ResourceNotFound" =>
            $"Postfach nicht gefunden ({g.Code}). Absenderadresse prüfen; für Verteilerlisten und Adressen ohne Postfach unter Einstellungen ein Versandpostfach eintragen.",
        "ErrorMessageSizeExceeded" => "Die Mail überschreitet die Größengrenze des Postfachs.",
        "ErrorSendAsDenied" => "Das Postfach darf nicht im Namen dieses Absenders senden. Recht in Exchange Online erteilen: Add-RecipientPermission -Identity <Absender> -Trustee <Postfach> -AccessRights SendAs.",
        _ => $"Graph {(int)g.Status} {g.Code}: {g.GraphMessage}",
    };

    private async Task HousekeepingAsync(CancellationToken ct)
    {
        try
        {
            var s = settings.Current;
            Purge(s);

            if (s.Graph.IsConfigured)
            {
                var cert = CertificateStore.Describe(s.Graph.CertificateThumbprint);
                if (cert.Problem is null && cert.NotAfter - DateTimeOffset.Now < TimeSpan.FromDays(s.Notifications.CertificateWarningDays))
                {
                    logger.LogWarning("Das Anmeldezertifikat läuft am {Date:dd.MM.yyyy} ab.", cert.NotAfter);
                    await notifier.NotifyCertificateExpiryAsync(cert, ct);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Fehler bei der Wartung.");
        }
    }
}

internal static class LogFiles
{
    /// <summary>Löscht Protokolldateien, die länger als <paramref name="age"/> nicht mehr beschrieben wurden. Gibt die Anzahl zurück.</summary>
    public static int Purge(string dir, TimeSpan age)
    {
        var cutoff = DateTime.UtcNow - age;
        var count = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "relay-*.log"))
            try
            {
                if (File.GetLastWriteTimeUtc(f) >= cutoff) continue;
                File.Delete(f);
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return count;
    }
}
