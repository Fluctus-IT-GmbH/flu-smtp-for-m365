using System.Net;
using System.Security.Cryptography.X509Certificates;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using SmtpServer;

namespace Flu.SmtpForM365.Smtp;

/// <summary>Zähler seit dem Start des Dienstes.</summary>
public sealed class RelayStats
{
    private long _accepted, _sent, _failed, _rejected;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSentAt { get; private set; }
    public long AcceptedCount => Interlocked.Read(ref _accepted);
    public long SentCount => Interlocked.Read(ref _sent);
    public long FailedCount => Interlocked.Read(ref _failed);
    public long RejectedCount => Interlocked.Read(ref _rejected);
    public void Accepted() => Interlocked.Increment(ref _accepted);
    public void Sent() { Interlocked.Increment(ref _sent); LastSentAt = DateTimeOffset.UtcNow; }
    public void Failed() => Interlocked.Increment(ref _failed);
    public void Rejected() => Interlocked.Increment(ref _rejected);
}

public sealed record SmtpStatus(bool Listening, string Endpoint, string? Error, bool StartTls);

/// <summary>Betreibt den SMTP-Server und startet ihn bei Konfigurationsänderungen neu.</summary>
public sealed class SmtpHostedService : BackgroundService
{
    private readonly SettingsStore _settings;
    private readonly MailQueue _queue;
    private readonly RelayStats _stats;
    private readonly ILogger<SmtpHostedService> _logger;
    private readonly SemaphoreSlim _restart = new(0);
    private volatile IpAllowList _allowList;

    public SmtpHostedService(SettingsStore settings, MailQueue queue, RelayStats stats, ILogger<SmtpHostedService> logger)
    {
        _settings = settings;
        _queue = queue;
        _stats = stats;
        _logger = logger;
        _allowList = new IpAllowList(settings.Current.Smtp.AllowList);
        settings.Changed += OnSettingsChanged;
    }

    public SmtpStatus Status { get; private set; } = new(false, "", "Noch nicht gestartet.", false);

    private void OnSettingsChanged(RelaySettings old, RelaySettings now)
    {
        // Freigabeliste und Absenderregeln greifen sofort, ohne Neustart.
        _allowList = new IpAllowList(now.Smtp.AllowList);
        var needsRestart = old.Smtp with { AllowList = [] } != now.Smtp with { AllowList = [] }
                           || old.Delivery.LargeMessagesEnabled != now.Delivery.LargeMessagesEnabled
                           || old.Delivery.MaxMessageSizeMb != now.Delivery.MaxMessageSizeMb;
        if (needsRestart) _restart.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Task<bool>? restartTask = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task serverTask;
            try
            {
                serverTask = await StartServerAsync(runCts.Token);
            }
            catch (Exception ex)
            {
                Status = Status with { Listening = false, Error = ex.Message };
                _logger.LogError(ex, "SMTP-Server konnte nicht gestartet werden.");
                serverTask = Task.FromException(ex);
            }

            if (restartTask is null || restartTask.IsCompleted)
                restartTask = _restart.WaitAsync(Timeout.Infinite, stoppingToken);

            var finished = await Task.WhenAny(serverTask, restartTask);

            if (finished == serverTask && !stoppingToken.IsCancellationRequested)
            {
                // Server ist von selbst beendet (z. B. Port belegt): nach Pause oder Änderung neu versuchen.
                if (serverTask.IsFaulted)
                {
                    var msg = serverTask.Exception?.GetBaseException().Message ?? "Unbekannter Fehler";
                    Status = Status with { Listening = false, Error = msg };
                    _logger.LogError("SMTP-Server läuft nicht: {Message}. Neuer Versuch in 30 Sekunden.", msg);
                }
                try { await Task.WhenAny(restartTask, Task.Delay(TimeSpan.FromSeconds(30), stoppingToken)); }
                catch (OperationCanceledException) { }
                continue;
            }

            await runCts.CancelAsync();
            try { await serverTask; } catch { /* beim Stoppen erwartet */ }
            Status = Status with { Listening = false };
            if (!stoppingToken.IsCancellationRequested)
                _logger.LogInformation("SMTP-Server wird mit neuer Konfiguration neu gestartet.");
        }
    }

    private async Task<Task> StartServerAsync(CancellationToken ct)
    {
        var s = _settings.Current;
        var max = RelayLimits.EffectiveMaxMessageBytes(s.Delivery);
        var endpoint = new IPEndPoint(IPAddress.Parse(s.Smtp.BindAddress), s.Smtp.Port);

        X509Certificate2? tlsCert = null;
        if (s.Smtp.StartTlsEnabled)
        {
            tlsCert = CertificateStore.FindWithPrivateKey(s.Smtp.StartTlsCertificateThumbprint)
                      ?? throw new InvalidOperationException("STARTTLS-Zertifikat nicht im Speicher LocalMachine\\My gefunden oder ohne privaten Schlüssel.");
        }

        var options = new SmtpServerOptionsBuilder()
            .ServerName(s.Smtp.ServerName)
            .MaxMessageSize(max, MaxMessageSizeHandling.Strict)
            .CommandWaitTimeout(TimeSpan.FromMinutes(2))
            .Endpoint(b =>
            {
                b.Endpoint(endpoint).SessionTimeout(TimeSpan.FromMinutes(10));
                if (tlsCert is not null)
                    b.Certificate(tlsCert).SupportedSslProtocols(System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13);
            })
            .Build();

        var provider = new SmtpServer.ComponentModel.ServiceProvider();
        provider.Add(new AllowListEndpointListenerFactory(() => _allowList, _logger, _stats, max));
        provider.Add(new RelayMailboxFilter(_settings, _logger));
        provider.Add(new QueueingMessageStore(_queue, _settings, _stats, _logger));

        var server = new SmtpServer.SmtpServer(options, provider);
        server.SessionFaulted += (_, e) => _logger.LogDebug(e.Exception, "SMTP-Sitzung mit Fehler beendet.");

        var task = server.StartAsync(ct);
        // Fehler beim Binden (Port belegt, Adresse fehlt) zeigen sich sofort.
        await Task.WhenAny(task, Task.Delay(300, CancellationToken.None));
        if (task.IsFaulted) return task;

        Status = new SmtpStatus(true, endpoint.ToString(), null, tlsCert is not null);
        _logger.LogInformation("SMTP-Server lauscht auf {Endpoint} (STARTTLS: {Tls}, Höchstgröße {Max} Bytes, {Count} Freigaben).",
            endpoint, tlsCert is not null ? "an" : "aus", max, _allowList.Count);
        if (_allowList.Count == 0)
            _logger.LogWarning("Die IP-Freigabeliste ist leer. Es werden keine Mails angenommen.");
        return task;
    }
}
