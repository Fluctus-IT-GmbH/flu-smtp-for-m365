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
    private readonly List<string> _loadProblems = [];

    // Ereignisse in Speicherreihenfolge ausliefern: Jeder Stand bekommt eine laufende Nummer.
    // Ein älterer Stand, der erst nach einem neueren an die Reihe kommt, wird nicht mehr gemeldet.
    private readonly Lock _dispatchLock = new();
    private long _sequence;
    private long _dispatchedSequence;
    private RelaySettings _dispatched;

    public SettingsStore(AppPaths paths, ILogger<SettingsStore> logger)
    {
        _paths = paths;
        _logger = logger;
        _current = Load();
        _revision = RevisionOf(_current);
        _dispatched = _current;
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

    /// <summary>
    /// Wird nach jeder gespeicherten Änderung ausgelöst (alt, neu). Die Aufrufe kommen nacheinander und in
    /// Speicherreihenfolge; „alt“ ist der zuletzt gemeldete Stand. Speichern zwei gleichzeitig, kann der
    /// ältere Stand entfallen, der neueste wird immer zuletzt gemeldet.
    /// </summary>
    public event Action<RelaySettings, RelaySettings>? Changed;

    public IReadOnlyList<string> Save(RelaySettings settings) => Save(settings, null, out _);

    /// <summary>
    /// Speichert nur, wenn die Konfiguration noch dem Stand <paramref name="expectedRevision"/> entspricht.
    /// So überschreibt ein länger offenes Formular nicht, was inzwischen z. B. der Assistent eingetragen hat.
    /// </summary>
    public IReadOnlyList<string> Save(RelaySettings settings, string? expectedRevision, out bool conflict)
    {
        conflict = false;
        settings = FillNulls(settings);
        var errors = Validate(settings);
        if (errors.Count > 0) return errors;

        settings = Normalize(settings);
        long sequence;
        lock (_lock)
        {
            if (expectedRevision is not null && expectedRevision != _revision)
            {
                conflict = true;
                return [ConflictMessage];
            }
            // Auf die Platte schreiben, bevor die alte Datei ersetzt wird; der vorige Stand bleibt als config.json.bak.
            var tmp = _paths.ConfigFile + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, settings, JsonOptions);
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(_paths.ConfigFile)) File.Replace(tmp, _paths.ConfigFile, _paths.ConfigFile + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, _paths.ConfigFile);
            _current = settings;
            _revision = RevisionOf(settings);
            _loadProblems.Clear();
            sequence = ++_sequence;
        }
        _logger.LogInformation("Konfiguration gespeichert.");
        RaiseChanged(sequence, settings);
        return [];
    }

    /// <summary>
    /// Meldet einen gespeicherten Stand außerhalb von <see cref="_lock"/>, damit Empfänger <see cref="Current"/>
    /// lesen dürfen. Die eigene Sperre hält die Reihenfolge ein; veraltete Stände werden übersprungen.
    /// </summary>
    private void RaiseChanged(long sequence, RelaySettings now)
    {
        lock (_dispatchLock)
        {
            if (sequence <= _dispatchedSequence) return;
            var old = _dispatched;
            _dispatched = now;
            _dispatchedSequence = sequence;
            Changed?.Invoke(old, now);
        }
    }

    /// <summary>Probleme beim Laden der config.json. Bleiben sichtbar, bis eine gültige Konfiguration gespeichert ist.</summary>
    public IReadOnlyList<string> LoadProblems
    {
        get { lock (_lock) return _loadProblems.ToList(); }
    }

    private RelaySettings Load()
    {
        if (!File.Exists(_paths.ConfigFile))
        {
            _logger.LogWarning("Keine Konfiguration gefunden, starte mit Standardwerten: {File}", _paths.ConfigFile);
            return new RelaySettings();
        }

        RelaySettings raw;
        try
        {
            raw = FillNulls(JsonSerializer.Deserialize<RelaySettings>(File.ReadAllText(_paths.ConfigFile), JsonOptions) ?? new RelaySettings());
        }
        catch (Exception ex)
        {
            // Die Datei sichern, bevor jemand in der Verwaltung speichert und sie damit überschreibt.
            var copy = KeepDamagedCopy();
            _logger.LogError(ex, "Konfiguration konnte nicht gelesen werden, starte mit Standardwerten. Sicherung: {Copy}", copy ?? "keine");
            _loadProblems.Add($"config.json konnte nicht gelesen werden ({ex.Message}). Es gelten die Standardwerte, das Relay nimmt keine Mails an." +
                              (copy is null ? "" : $" Die Datei ist als {Path.GetFileName(copy)} gesichert."));
            return new RelaySettings();
        }

        var errors = Validate(raw);
        if (errors.Count == 0) return Normalize(raw);

        // Ungültige Werte nicht übernehmen: Ein /0 in der Freigabeliste wäre ein offenes Relay, Parallelität 0 ein Stillstand.
        // Fehlertexte enthalten Werte aus der Datei: einzeilig machen, damit kein Wert einen eigenen Logeintrag vortäuscht.
        foreach (var e in errors) _logger.LogError("Konfigurationsfehler: {Error}", OneLine(e));
        _loadProblems.AddRange(errors.Select(e => "config.json: " + e));
        return Normalize(MakeSafe(raw));
    }

    internal static string OneLine(string s) =>
        s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\u0085", "\\u0085").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");

    private string? KeepDamagedCopy()
    {
        try
        {
            var copy = $"{_paths.ConfigFile}.defekt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(_paths.ConfigFile, copy, overwrite: false);
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Ersetzt fehlende Abschnitte, Listen und Texte (null in der JSON-Datei oder im Formular) durch Standardwerte.</summary>
    internal static RelaySettings FillNulls(RelaySettings s)
    {
        var d = new RelaySettings();
        var smtp = s.Smtp ?? d.Smtp;
        var graph = s.Graph ?? d.Graph;
        var delivery = s.Delivery ?? d.Delivery;
        var notify = s.Notifications ?? d.Notifications;
        return s with
        {
            Smtp = smtp with
            {
                BindAddress = smtp.BindAddress ?? d.Smtp.BindAddress,
                ServerName = smtp.ServerName ?? d.Smtp.ServerName,
                AllowList = (smtp.AllowList ?? []).Where(x => x is not null).ToList(),
                StartTlsCertificateThumbprint = smtp.StartTlsCertificateThumbprint ?? "",
            },
            Graph = graph with
            {
                TenantId = graph.TenantId ?? "",
                ClientId = graph.ClientId ?? "",
                CertificateThumbprint = graph.CertificateThumbprint ?? "",
                GraphBaseUrl = graph.GraphBaseUrl ?? d.Graph.GraphBaseUrl,
                AuthorityHost = graph.AuthorityHost ?? d.Graph.AuthorityHost,
                SenderGroup = graph.SenderGroup ?? "",
            },
            Delivery = delivery with
            {
                AllowedSenders = (delivery.AllowedSenders ?? []).Where(x => x is not null).ToList(),
                SenderMappings = (delivery.SenderMappings ?? []).Where(m => m is not null)
                    .Select(m => m with { From = m.From ?? "", Mailbox = m.Mailbox ?? "" }).ToList(),
                SendingMailbox = delivery.SendingMailbox ?? "",
            },
            Notifications = notify with
            {
                FromMailbox = notify.FromMailbox ?? "",
                Recipients = (notify.Recipients ?? []).Where(x => x is not null).ToList(),
            },
            Logs = s.Logs ?? d.Logs,
        };
    }

    /// <summary>Anmeldedienste von Microsoft Entra ID: weltweit, US Government, China (21Vianet).</summary>
    internal static readonly string[] AuthorityHosts = ["login.microsoftonline.com", "login.microsoftonline.us", "login.chinacloudapi.cn", "login.partner.microsoftonline.cn"];

    /// <summary>Microsoft-Graph-Endpunkte: weltweit, US Government (L4, L5/DoD), China (21Vianet).</summary>
    internal static readonly string[] GraphHosts = ["graph.microsoft.com", "graph.microsoft.us", "dod-graph.microsoft.us", "microsoftgraph.chinacloudapi.cn"];

    /// <summary>
    /// Nur bekannte Microsoft-Hosts über https. Sonst ließe sich der Global Admin im Assistenten auf eine fremde
    /// Anmeldeseite lenken oder das Zugriffstoken an einen fremden Server schicken. Für Tests zusätzlich
    /// Hosts unter der reservierten Endung .test und die eigene Maschine.
    /// </summary>
    internal static bool IsMicrosoftEndpoint(string? url, string[] hosts) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && string.IsNullOrEmpty(u.UserInfo) &&
        (u.Scheme == Uri.UriSchemeHttps && (hosts.Contains(u.IdnHost, StringComparer.OrdinalIgnoreCase) || u.IdnHost.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
         || u.IsLoopback && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));

    /// <summary>Ersetzt ungültige Werte aus einer von Hand geänderten config.json durch sichere.</summary>
    internal static RelaySettings MakeSafe(RelaySettings s)
    {
        var d = new RelaySettings();
        static int InRange(int value, int min, int max, int fallback) => value >= min && value <= max ? value : fallback;
        return s with
        {
            Smtp = s.Smtp with
            {
                AllowList = s.Smtp.AllowList.Where(e => IpAllowList.TryParseEntry(e.Trim(), out var net, out _) && net.PrefixLength > 0).ToList(),
                Port = InRange(s.Smtp.Port, 1, 65535, d.Smtp.Port),
            },
            Delivery = s.Delivery with
            {
                MaxMessageSizeMb = InRange(s.Delivery.MaxMessageSizeMb, 1, RelayLimits.AbsoluteMaxMb, d.Delivery.MaxMessageSizeMb),
                MaxRetryHours = InRange(s.Delivery.MaxRetryHours, 1, 168, d.Delivery.MaxRetryHours),
                Parallelism = InRange(s.Delivery.Parallelism, 1, 16, d.Delivery.Parallelism),
                FailedRetentionDays = InRange(s.Delivery.FailedRetentionDays, 1, 365, d.Delivery.FailedRetentionDays),
            },
            Logs = s.Logs with { RetentionDays = InRange(s.Logs.RetentionDays, 1, 3650, d.Logs.RetentionDays) },
            Graph = s.Graph with
            {
                GraphBaseUrl = IsMicrosoftEndpoint(s.Graph.GraphBaseUrl, GraphHosts) ? s.Graph.GraphBaseUrl : d.Graph.GraphBaseUrl,
                AuthorityHost = IsMicrosoftEndpoint(s.Graph.AuthorityHost, AuthorityHosts) ? s.Graph.AuthorityHost : d.Graph.AuthorityHost,
            },
        };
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
        if (!IsMicrosoftEndpoint(s.Graph.GraphBaseUrl, GraphHosts))
            errors.Add($"Graph-Adresse „{s.Graph.GraphBaseUrl}“ ist kein Microsoft-Graph-Endpunkt ({string.Join(", ", GraphHosts)}).");
        if (!IsMicrosoftEndpoint(s.Graph.AuthorityHost, AuthorityHosts))
            errors.Add($"Anmeldeadresse „{s.Graph.AuthorityHost}“ ist kein Anmeldedienst von Microsoft ({string.Join(", ", AuthorityHosts)}).");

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
