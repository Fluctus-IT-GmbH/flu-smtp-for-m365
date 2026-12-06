using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flu.SmtpForM365.Security;

namespace Flu.SmtpForM365.Configuration;

public sealed class AppPaths
{
    public AppPaths(string dataDirectory)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(QueueDirectory);
        Directory.CreateDirectory(FailedDirectory);
        Directory.CreateDirectory(LogDirectory);
    }

    public string DataDirectory { get; }
    public string ConfigFile => Path.Combine(DataDirectory, "config.json");
    public string QueueDirectory => Path.Combine(DataDirectory, "queue");
    public string FailedDirectory => Path.Combine(DataDirectory, "failed");
    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Fluctus", "SmtpForM365");
}

/// <summary>Lädt, prüft und speichert die Konfiguration und meldet Änderungen.</summary>
public sealed class SettingsStore
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly AppPaths _paths;
    private readonly ILogger<SettingsStore> _logger;
    private readonly Lock _lock = new();
    private RelaySettings _current;
    private string _revision;

    public SettingsStore(AppPaths paths, ILogger<SettingsStore> logger)
    {
        _paths = paths;
        _logger = logger;
        _current = Load();
        _revision = RevisionOf(_current);
    }

    public RelaySettings Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Kennung des aktuellen Stands. Ändert sich mit jeder gespeicherten Änderung.</summary>
    public string Revision
    {
        get { lock (_lock) return _revision; }
    }

    /// <summary>Stand und Kennung zusammen, damit beide sicher zueinander passen.</summary>
    public (RelaySettings Settings, string Revision) Snapshot()
    {
        lock (_lock) return (_current, _revision);
    }

    internal static string RevisionOf(RelaySettings s) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(s, JsonOptions)))[..16];

    /// <summary>Wird nach jeder gespeicherten Änderung ausgelöst (alt, neu).</summary>
    public event Action<RelaySettings, RelaySettings>? Changed;

    public IReadOnlyList<string> Save(RelaySettings settings) => Save(settings, null, out _);

    /// <summary>
    /// Speichert nur, wenn die Konfiguration noch dem Stand <paramref name="expectedRevision"/> entspricht.
    /// So überschreibt ein länger offenes Formular nicht, was inzwischen z. B. der Assistent eingetragen hat.
    /// </summary>
    public IReadOnlyList<string> Save(RelaySettings settings, string? expectedRevision, out bool conflict)
    {
        conflict = false;
        var errors = Validate(settings);
        if (errors.Count > 0) return errors;

        settings = Normalize(settings);
        RelaySettings old;
        lock (_lock)
        {
            if (expectedRevision is not null && expectedRevision != _revision)
            {
                conflict = true;
                return [ConflictMessage];
            }
            var tmp = _paths.ConfigFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tmp, _paths.ConfigFile, overwrite: true);
            old = _current;
            _current = settings;
            _revision = RevisionOf(settings);
        }
        _logger.LogInformation("Konfiguration gespeichert.");
        Changed?.Invoke(old, settings);
        return [];
    }

    private RelaySettings Load()
    {
        if (!File.Exists(_paths.ConfigFile))
        {
            _logger.LogWarning("Keine Konfiguration gefunden, starte mit Standardwerten: {File}", _paths.ConfigFile);
            return new RelaySettings();
        }
        try
        {
            var s = JsonSerializer.Deserialize<RelaySettings>(File.ReadAllText(_paths.ConfigFile), JsonOptions) ?? new RelaySettings();
            var errors = Validate(s);
            foreach (var e in errors) _logger.LogError("Konfigurationsfehler: {Error}", e);
            return Normalize(s);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Konfiguration konnte nicht gelesen werden, starte mit Standardwerten.");
            return new RelaySettings();
        }
    }

    public const string ConflictMessage =
        "Die Konfiguration wurde inzwischen geändert, z. B. vom Assistenten unter „Microsoft 365“. Ihre Eingaben sind nicht gespeichert. " +
        "Bitte „Neu laden“ wählen und die Änderung danach noch einmal eintragen.";

    internal static RelaySettings Normalize(RelaySettings s) => s with
    {
        Logs = s.Logs ?? new LogSettings(),
        Smtp = s.Smtp with
        {
            AllowList = s.Smtp.AllowList.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList(),
            StartTlsCertificateThumbprint = CleanThumbprint(s.Smtp.StartTlsCertificateThumbprint),
        },
        Graph = s.Graph with
        {
            TenantId = s.Graph.TenantId.Trim(),
            ClientId = s.Graph.ClientId.Trim(),
            CertificateThumbprint = CleanThumbprint(s.Graph.CertificateThumbprint),
            GraphBaseUrl = s.Graph.GraphBaseUrl.EndsWith('/') ? s.Graph.GraphBaseUrl : s.Graph.GraphBaseUrl + "/",
        },
        Delivery = s.Delivery with
        {
            AllowedSenders = s.Delivery.AllowedSenders.Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).Distinct().ToList(),
            SenderMappings = s.Delivery.SenderMappings
                .Where(m => !string.IsNullOrWhiteSpace(m.From) && !string.IsNullOrWhiteSpace(m.Mailbox))
                .Select(m => new SenderMapping { From = m.From.Trim().ToLowerInvariant(), Mailbox = m.Mailbox.Trim() })
                .ToList(),
            SendingMailbox = (s.Delivery.SendingMailbox ?? "").Trim(),
        },
        Notifications = s.Notifications with
        {
            Recipients = s.Notifications.Recipients.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList(),
        },
    };

    private static string CleanThumbprint(string t) =>
        new string((t ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    public static List<string> Validate(RelaySettings s)
    {
        var errors = new List<string>();

        if (!IPAddress.TryParse(s.Smtp.BindAddress, out _))
            errors.Add($"Bindungsadresse „{s.Smtp.BindAddress}“ ist keine gültige IP-Adresse.");
        if (s.Smtp.Port is < 1 or > 65535)
            errors.Add("SMTP-Port muss zwischen 1 und 65535 liegen.");
        if (string.IsNullOrWhiteSpace(s.Smtp.ServerName))
            errors.Add("Servername darf nicht leer sein.");
        foreach (var entry in s.Smtp.AllowList.Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            if (!IpAllowList.TryParseEntry(entry.Trim(), out var net, out var error))
                errors.Add($"Freigabe „{entry}“: {error}");
            else if (net.PrefixLength == 0)
                errors.Add($"Freigabe „{entry}“ würde jede Adresse erlauben. Bitte das Netz eingrenzen.");
        }
        if (s.Smtp.StartTlsEnabled && CleanThumbprint(s.Smtp.StartTlsCertificateThumbprint).Length != 40)
            errors.Add("Für STARTTLS wird der Fingerabdruck (40 Hex-Zeichen) eines Serverzertifikats benötigt.");

        if (!string.IsNullOrWhiteSpace(s.Graph.TenantId) && !Guid.TryParse(s.Graph.TenantId.Trim(), out _))
            errors.Add("Mandanten-ID (Tenant) muss eine GUID sein.");
        if (!string.IsNullOrWhiteSpace(s.Graph.ClientId) && !Guid.TryParse(s.Graph.ClientId.Trim(), out _))
            errors.Add("Anwendungs-ID (Client) muss eine GUID sein.");
        var tp = CleanThumbprint(s.Graph.CertificateThumbprint);
        if (tp.Length is not 0 and not 40)
            errors.Add("Zertifikat-Fingerabdruck muss 40 Hex-Zeichen lang sein.");
        if (!Uri.TryCreate(s.Graph.GraphBaseUrl, UriKind.Absolute, out var g) || g.Scheme != Uri.UriSchemeHttps && !g.IsLoopback)
            errors.Add("Graph-Adresse muss eine https-URL sein.");

        if (s.Delivery.MaxMessageSizeMb is < 1 or > RelayLimits.AbsoluteMaxMb)
            errors.Add($"Höchstgröße muss zwischen 1 und {RelayLimits.AbsoluteMaxMb} MB liegen.");
        if (s.Delivery.MaxRetryHours is < 1 or > 168)
            errors.Add("Wiederholungszeitraum muss zwischen 1 und 168 Stunden liegen.");
        if (s.Delivery.Parallelism is < 1 or > 16)
            errors.Add("Parallele Zustellungen müssen zwischen 1 und 16 liegen.");
        if (s.Delivery.FailedRetentionDays is < 1 or > 365)
            errors.Add("Aufbewahrung fehlgeschlagener Mails muss zwischen 1 und 365 Tagen liegen.");
        if (s.Logs is null || s.Logs.RetentionDays is < 1 or > 3650)
            errors.Add("Aufbewahrung der Protokolle muss zwischen 1 und 3650 Tagen liegen.");
        foreach (var a in s.Delivery.AllowedSenders.Where(a => !string.IsNullOrWhiteSpace(a)))
            if (!a.Trim().Contains('@'))
                errors.Add($"Erlaubter Absender „{a}“: bitte Adresse (name@firma.de) oder Domain (@firma.de) angeben.");
        foreach (var m in s.Delivery.SenderMappings)
            if (!m.Mailbox.Contains('@') || !m.From.Contains('@'))
                errors.Add($"Postfach-Zuordnung „{m.From} → {m.Mailbox}“ ist unvollständig.");
        var sending = (s.Delivery.SendingMailbox ?? "").Trim();
        if (sending.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(sending, @"^[^@\s<>]+@[^@\s<>]+\.[^@\s<>]+$"))
            errors.Add($"Versandpostfach „{sending}“ ist keine gültige Adresse (name@firma.de).");
        if (s.Delivery.RewriteUnknownSenders && sending.Length == 0)
            errors.Add("„Absender umschreiben“ braucht ein Versandpostfach.");

        if (s.Notifications.Enabled)
        {
            if (!s.Notifications.FromMailbox.Contains('@'))
                errors.Add("Für Benachrichtigungen fehlt das Absenderpostfach.");
            if (!s.Notifications.Recipients.Any(r => r.Contains('@')))
                errors.Add("Für Benachrichtigungen fehlt mindestens ein Empfänger.");
        }
        return errors;
    }
}
