using System.Net;

namespace Flu.SmtpForM365.Setup;

/// <summary>
/// Einstellungen des Einrichtungsassistenten (appsettings.json, Abschnitt „Setup“).
/// ClientId ist die mandantenfähige Einrichtungs-App der Fluctus IT GmbH: ein öffentlicher Client
/// ohne Geheimnis, nur mit delegierten Rechten. Sie handelt immer im Namen des angemeldeten Administrators.
/// </summary>
public sealed record SetupOptions
{
    public string ClientId { get; init; } = "";

    /// <summary>Exchange Online (Exchange-Verwaltung über die REST-Schnittstelle des ExchangeOnlineManagement-Moduls).</summary>
    public string ExchangeBaseUrl { get; init; } = "https://outlook.office365.com/";

    /// <summary>Wird aus dem Port der Verwaltung gebildet: http://localhost:9025/setup/callback.</summary>
    public string RedirectUri { get; init; } = "http://localhost:9025/setup/callback";

    public TimeSpan PropagationTimeout { get; init; } = TimeSpan.FromMinutes(4);

    public TimeSpan PropagationDelay { get; init; } = TimeSpan.FromSeconds(10);

    public bool IsAvailable => Guid.TryParse(ClientId, out _);
}

/// <summary>Was der Administrator im Assistenten auswählt.</summary>
public sealed record SetupRequest
{
    /// <summary>
    /// Keine Absendergruppe: Exchange-RBAC ohne Bereich, das Relay darf über jedes Postfach senden.
    /// Die Gruppenangaben werden dann ignoriert. Eingrenzen lässt sich weiter über „erlaubte Absender“.
    /// </summary>
    public bool AllMailboxes { get; init; }

    /// <summary>Adresse einer vorhandenen Gruppe oder der neuen Gruppe.</summary>
    public string GroupAddress { get; init; } = "";

    /// <summary>Gruppe neu anlegen (E-Mail-aktivierte Sicherheitsgruppe).</summary>
    public bool CreateGroup { get; init; }

    public string GroupName { get; init; } = "";

    /// <summary>Postfächer, die in die Gruppe sollen.</summary>
    public List<string> Members { get; init; } = [];

    public bool AllowLargeMessages { get; init; }

    /// <summary>
    /// Versandpostfach für Absender ohne eigenes Postfach (Verteilerlisten, Adressen von Anwendungen).
    /// null = bisherige Einstellung behalten, leer = keins.
    /// </summary>
    public string? SendingMailbox { get; init; }

    /// <summary>Adressen (meist Verteilerlisten), für die das Versandpostfach „Senden als“ bekommt.</summary>
    public List<string> SendAsAddresses { get; init; } = [];

    public bool RenewCertificate { get; init; }

    /// <summary>Einrichtungs-App am Ende wieder aus dem Mandanten entfernen (Zustimmung erlischt).</summary>
    public bool RemoveSetupApp { get; init; } = true;
}

public enum StepState { Pending, Running, Done, Warning, Error, Skipped }

public sealed class SetupStep(string key, string title)
{
    public string Key { get; } = key;
    public string Title { get; } = title;
    public StepState State { get; set; } = StepState.Pending;
    public string Detail { get; set; } = "";
}

public enum JobState { WaitingForSignIn, Running, Succeeded, Failed }

/// <summary>Fortschritt eines Einrichtungslaufs, wie ihn die Oberfläche anzeigt.</summary>
public sealed class SetupJob
{
    public required string Id { get; init; }
    public required SetupRequest Request { get; init; }
    public required string StartedBy { get; init; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public JobState State { get; set; } = JobState.WaitingForSignIn;
    public string? Message { get; set; }
    public string? Tenant { get; set; }
    public string? Admin { get; set; }

    public List<SetupStep> Steps { get; } =
    [
        new("signin", "Anmeldung bei Microsoft 365"),
        new("certificate", "Anmeldezertifikat"),
        new("application", "Anwendung in Entra ID"),
        new("serviceprincipal", "Unternehmensanwendung"),
        new("group", "Absendergruppe"),
        new("rbac", "Rechte über Exchange-RBAC"),
        new("sendas", "Versandpostfach und „Senden als“"),
        new("config", "Konfiguration speichern"),
        new("cleanup", "Einrichtungs-App entfernen"),
        new("verify", "Anmeldung des Relays prüfen"),
    ];

    public SetupStep Step(string key) => Steps.First(s => s.Key == key);
}

/// <summary>Fehler einer Verwaltungsschnittstelle (Entra, Graph, Exchange) mit verständlicher Meldung.</summary>
public sealed class SetupException(string message, HttpStatusCode? status = null, string? code = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
    public string? Code { get; } = code;
}
