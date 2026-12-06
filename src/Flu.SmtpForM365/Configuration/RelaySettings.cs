namespace Flu.SmtpForM365.Configuration;

/// <summary>
/// Gesamte Laufzeitkonfiguration. Wird als config.json im Datenverzeichnis gespeichert.
/// Enthält bewusst keine Geheimnisse: Die Anmeldung an Microsoft 365 läuft über ein
/// Zertifikat im Windows-Zertifikatspeicher, hier steht nur dessen Fingerabdruck.
/// </summary>
public sealed record RelaySettings
{
    public SmtpSettings Smtp { get; init; } = new();
    public GraphSettings Graph { get; init; } = new();
    public DeliverySettings Delivery { get; init; } = new();
    public NotificationSettings Notifications { get; init; } = new();
    public LogSettings Logs { get; init; } = new();
}

public sealed record LogSettings
{
    /// <summary>Protokolldateien (logs\relay-JJJJMMTT.log) so viele Tage aufbewahren, ältere löscht das Relay.</summary>
    public int RetentionDays { get; init; } = 30;
}

public sealed record SmtpSettings
{
    /// <summary>IP-Adresse, auf der der SMTP-Dienst lauscht. 0.0.0.0 = alle IPv4, :: = alle IPv6.</summary>
    public string BindAddress { get; init; } = "0.0.0.0";

    public int Port { get; init; } = 25;

    /// <summary>Name, mit dem sich der Server im SMTP-Gruß meldet.</summary>
    public string ServerName { get; init; } = Environment.MachineName;

    /// <summary>Erlaubte Absender-IPs: einzelne Adressen oder Netze in CIDR-Schreibweise (192.168.10.0/24).</summary>
    public List<string> AllowList { get; init; } = [];

    /// <summary>STARTTLS anbieten. Braucht ein Serverzertifikat im Speicher LocalMachine\My.</summary>
    public bool StartTlsEnabled { get; init; }

    public string StartTlsCertificateThumbprint { get; init; } = "";
}

public sealed record GraphSettings
{
    public string TenantId { get; init; } = "";
    public string ClientId { get; init; } = "";

    /// <summary>Fingerabdruck des Anmeldezertifikats (LocalMachine\My oder Speicher des Dienstkontos).</summary>
    public string CertificateThumbprint { get; init; } = "";

    /// <summary>Nur für Tests und Sovereign Clouds änderbar.</summary>
    public string GraphBaseUrl { get; init; } = "https://graph.microsoft.com/v1.0/";

    public string AuthorityHost { get; init; } = "https://login.microsoftonline.com/";

    /// <summary>
    /// Nur zur Information: E-Mail-aktivierte Sicherheitsgruppe, auf die das Installationsskript
    /// die Exchange-RBAC-Rechte begrenzt hat.
    /// </summary>
    public string SenderGroup { get; init; } = "";

    /// <summary>
    /// Nur zur Information: Die Exchange-RBAC-Rechte gelten ohne Bereich für alle Postfächer
    /// (keine Absendergruppe). Eingrenzen lässt sich dann über Delivery.AllowedSenders.
    /// </summary>
    public bool AllMailboxes { get; init; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(TenantId) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(CertificateThumbprint);
}

public sealed record DeliverySettings
{
    /// <summary>
    /// Große Mails über Entwurf + Upload-Session versenden. Braucht zusätzlich das Recht
    /// Mail.ReadWrite (per Exchange-RBAC auf die Relay-Postfächer begrenzt).
    /// Aus: Es gilt die Grenze für den direkten MIME-Versand (ca. 3 MB).
    /// </summary>
    public bool LargeMessagesEnabled { get; init; }

    /// <summary>Höchstgröße einer Mail in MB, wenn große Mails aktiv sind (max. 150).</summary>
    public int MaxMessageSizeMb { get; init; } = 35;

    /// <summary>
    /// Erlaubte Absender (Kopfzeile From und Umschlag MAIL FROM). Einträge sind Adressen
    /// (scanner@firma.de) oder Domains (@firma.de). Leer = jeder Absender, den Exchange-RBAC zulässt.
    /// </summary>
    public List<string> AllowedSenders { get; init; } = [];

    /// <summary>Zuordnung Absenderadresse → Postfach, über das gesendet wird (z. B. Alias → Hauptadresse).</summary>
    public List<SenderMapping> SenderMappings { get; init; } = [];

    /// <summary>
    /// Postfach, über das Mails gesendet werden, deren Absender selbst nicht senden kann: Verteilerlisten,
    /// Aliase und Adressen ohne Postfach. Für Verteilerlisten braucht es dort „Senden als“
    /// (Add-RecipientPermission). Leer = kein Ausweichweg.
    /// </summary>
    public string SendingMailbox { get; init; } = "";

    /// <summary>
    /// Letzter Ausweg, wenn auch das Versandpostfach nicht im Namen des Absenders senden darf: Die Mail geht
    /// mit dem Versandpostfach als Absender hinaus, der ursprüngliche Absender steht im Anzeigenamen und als
    /// Antwortadresse. Braucht <see cref="SendingMailbox"/>.
    /// </summary>
    public bool RewriteUnknownSenders { get; init; }

    /// <summary>Wie lange eine Mail höchstens wiederholt wird, bevor sie als fehlgeschlagen gilt.</summary>
    public int MaxRetryHours { get; init; } = 48;

    /// <summary>Wie viele Mails gleichzeitig an Graph übergeben werden.</summary>
    public int Parallelism { get; init; } = 4;

    /// <summary>Fehlgeschlagene Mails so viele Tage aufbewahren.</summary>
    public int FailedRetentionDays { get; init; } = 14;
}

public sealed record SenderMapping
{
    public string From { get; init; } = "";
    public string Mailbox { get; init; } = "";
}

public sealed record NotificationSettings
{
    public bool Enabled { get; init; }

    /// <summary>Postfach, über das Benachrichtigungen gesendet werden (muss im RBAC-Bereich liegen).</summary>
    public string FromMailbox { get; init; } = "";

    public List<string> Recipients { get; init; } = [];

    /// <summary>Warnung vor Ablauf des Anmeldezertifikats, so viele Tage vorher.</summary>
    public int CertificateWarningDays { get; init; } = 30;
}

public static class RelayLimits
{
    /// <summary>
    /// Graph nimmt beim MIME-Versand höchstens 4 MB Anfragegröße an. Base64 bläht um ein Drittel auf,
    /// daher bleiben wir mit der Rohgröße unter 3 MB.
    /// </summary>
    public const int DirectSendMaxBytes = 2_900_000;

    /// <summary>Exchange Online erlaubt höchstens 150 MB pro Nachricht.</summary>
    public const int AbsoluteMaxMb = 150;

    /// <summary>Anhänge ab dieser Größe gehen über eine Upload-Session.</summary>
    public const int UploadSessionThresholdBytes = 3 * 1024 * 1024;

    /// <summary>Upload-Blöcke müssen ein Vielfaches von 320 KiB sein und unter 4 MiB bleiben.</summary>
    public const int UploadChunkBytes = 12 * 320 * 1024;

    public static int EffectiveMaxMessageBytes(DeliverySettings d) =>
        d.LargeMessagesEnabled
            ? Math.Clamp(d.MaxMessageSizeMb, 1, AbsoluteMaxMb) * 1024 * 1024
            : DirectSendMaxBytes;
}
