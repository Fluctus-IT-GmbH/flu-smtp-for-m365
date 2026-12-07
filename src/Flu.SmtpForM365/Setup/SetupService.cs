using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Security;
using MimeKit;

namespace Flu.SmtpForM365.Setup;

/// <summary>
/// Einrichtungsassistent: Der Administrator meldet sich im Browser bei Microsoft 365 an
/// (Autorisierungscode mit PKCE, die Einrichtungs-App hat kein Geheimnis). Danach richtet der Dienst ein:
/// Zertifikat, Anwendung in Entra ID ohne API-Rechte, Absendergruppe, Exchange-RBAC und Konfiguration.
/// Die Token des Administrators liegen nur im Arbeitsspeicher und werden nach dem Lauf verworfen.
/// </summary>
public sealed class SetupService : IDisposable
{
    private const string MailSendRole = "Application Mail.Send";
    private const string MailReadWriteRole = "Application Mail.ReadWrite";
    private static readonly string[] TenantWideMailRoles = ["Mail.Send", "Mail.ReadWrite", "Mail.Read", "full_access_as_app"];

    private readonly SetupOptions _options;
    private readonly SettingsStore _settings;
    private readonly ISetupCertificates _certificates;
    private readonly ITokenProvider _relayTokens;
    private readonly HttpClient _http;
    private readonly ILogger<SetupService> _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _lock = new();

    private SetupJob? _job;
    private PendingSignIn? _pending;
    // Lauf, dessen Anmeldecode gerade gegen Token getauscht wird. Solange gilt er schon als gestartet.
    private SetupJob? _signingIn;

    public SetupService(SetupOptions options, SettingsStore settings, ISetupCertificates certificates, ITokenProvider relayTokens,
        HttpClient http, ILogger<SetupService> logger)
    {
        _options = options;
        _settings = settings;
        _certificates = certificates;
        _relayTokens = relayTokens;
        _http = http;
        _logger = logger;
    }

    public SetupOptions Options => _options;

    public SetupJob? Current
    {
        get { lock (_lock) return _job; }
    }

    /// <summary>Hinweis für die Oberfläche, z. B. wenn eine Rückleitung zu keinem Lauf passt.</summary>
    public string? Notice { get; set; }

    /// <summary>Für Tests: der laufende Einrichtungslauf.</summary>
    internal Task RunTask { get; private set; } = Task.CompletedTask;

    private sealed record PendingSignIn(string State, string Verifier, DateTimeOffset Expires, SetupJob Job);

    private sealed class Session
    {
        public required string TenantId { get; init; }
        public required string Upn { get; init; }
        public required string GraphToken { get; set; }
        public required string RefreshToken { get; set; }
    }

    // ------------------------------------------------------------------ Start und Anmeldung

    public static List<string> Validate(SetupRequest r)
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(r.SendingMailbox) && !IsPlainAddress(r.SendingMailbox))
            errors.Add($"„{r.SendingMailbox}“ ist keine gültige Adresse für das Versandpostfach.");
        if (r.SendAsAddresses.Count > 0 && string.IsNullOrWhiteSpace(r.SendingMailbox))
            errors.Add("Für „Senden als“ wird ein Versandpostfach gebraucht.");
        foreach (var a in r.SendAsAddresses.Where(a => !IsPlainAddress(a)))
            errors.Add($"„{a}“ ist keine gültige Adresse für „Senden als“.");
        if (r.AllMailboxes) return errors;
        if (!IsPlainAddress(r.GroupAddress))
            errors.Add("Bitte die E-Mail-Adresse der Absendergruppe angeben.");
        if (r.CreateGroup && string.IsNullOrWhiteSpace(r.GroupName))
            errors.Add("Bitte einen Namen für die neue Gruppe angeben.");
        if (r.CreateGroup && r.Members.Count == 0)
            errors.Add("Bitte mindestens ein Postfach für die neue Gruppe angeben.");
        foreach (var m in r.Members.Where(m => !IsPlainAddress(m)))
            errors.Add($"„{m}“ ist keine gültige Postfachadresse.");
        if (r.GroupName.Contains('\'') || r.GroupName.Length > 64)
            errors.Add("Der Gruppenname darf kein Hochkomma enthalten und höchstens 64 Zeichen lang sein.");
        return errors;
    }

    private static bool IsPlainAddress(string s) =>
        !string.IsNullOrWhiteSpace(s) && !s.Contains('\'') && !s.Contains(' ') &&
        MailboxAddress.TryParse(s, out var m) && m.Address == s.Trim() && s.Contains('@');

    /// <summary>Bereitet die Anmeldung vor und liefert die Adresse, zu der der Browser geht.</summary>
    public string Start(SetupRequest request, string startedBy)
    {
        if (!_options.IsAvailable)
            throw new InvalidOperationException("Für den Assistenten fehlt die Client-ID der Einrichtungs-App (appsettings.json, Setup:ClientId).");

        request = request with
        {
            GroupAddress = request.GroupAddress.Trim(),
            GroupName = request.GroupName.Trim(),
            Members = request.Members.Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            SendingMailbox = request.SendingMailbox?.Trim(),
            SendAsAddresses = request.SendAsAddresses.Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        lock (_lock)
        {
            // Ein Lauf, der noch auf die Rückkehr aus dem Browser wartet, wird ersetzt (sein state gilt dann nicht mehr).
            // Ist die Anmeldung schon zurück oder läuft die Einrichtung, bleibt es bei diesem einen Lauf.
            if (_job is { State: JobState.Running } || _signingIn is not null)
                throw new InvalidOperationException("Es läuft bereits eine Einrichtung. Bitte warten, bis sie fertig ist.");
            var job = new SetupJob { Id = Guid.NewGuid().ToString("N"), Request = request, StartedBy = startedBy };
            job.Step("signin").State = StepState.Running;
            job.Step("signin").Detail = "Warte auf die Anmeldung im Browser …";
            _job = job;
            _pending = new PendingSignIn(state, verifier, DateTimeOffset.UtcNow.AddMinutes(15), job);
            Notice = null;
        }

        var query = new Dictionary<string, string>
        {
            ["client_id"] = _options.ClientId,
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["redirect_uri"] = _options.RedirectUri,
            ["scope"] = SignInScope,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account",
        };
        _logger.LogInformation("Einrichtungsassistent gestartet von {User}.", startedBy);
        return AuthorityEndpoint("organizations", "authorize") + "?" +
               string.Join("&", query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <summary>Rückkehr aus der Anmeldung: Code gegen Token tauschen und die Einrichtung im Hintergrund starten.</summary>
    public async Task CompleteSignInAsync(string? state, string? code, string? error, string? errorDescription, CancellationToken ct)
    {
        PendingSignIn pending;
        lock (_lock)
        {
            if (_pending is null || string.IsNullOrEmpty(state) ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(state), Encoding.ASCII.GetBytes(_pending.State)))
                throw new SetupException("Diese Anmeldung gehört zu keinem gestarteten Einrichtungslauf. Bitte den Assistenten neu starten.");
            pending = _pending;
            _pending = null;
            _signingIn = pending.Job;
        }

        var job = pending.Job;
        try
        {
            if (pending.Expires < DateTimeOffset.UtcNow)
                throw new SetupException("Die Anmeldung hat zu lange gedauert. Bitte den Assistenten neu starten.");
            if (!string.IsNullOrEmpty(error))
                throw new SetupException(SetupHttp.SignInError(error, errorDescription));
            if (string.IsNullOrEmpty(code))
                throw new SetupException("Microsoft hat keinen Anmeldecode geliefert.");

            var tokens = await SetupHttp.TokenAsync(_http, new Uri(AuthorityEndpoint("organizations", "token")),
            [
                new("client_id", _options.ClientId),
                new("grant_type", "authorization_code"),
                new("code", code),
                new("redirect_uri", _options.RedirectUri),
                new("code_verifier", pending.Verifier),
                new("scope", SignInScope),
            ], ct);

            var idClaims = SetupHttp.JwtPayload(SetupHttp.Str(tokens["id_token"]) ?? "");
            var accessClaims = SetupHttp.JwtPayload(SetupHttp.Str(tokens["access_token"])!);
            var session = new Session
            {
                TenantId = SetupHttp.Str(idClaims["tid"]) ?? SetupHttp.Str(accessClaims["tid"]) ?? throw new SetupException("Das Token enthält keinen Mandanten."),
                Upn = SetupHttp.Str(idClaims["preferred_username"]) ?? SetupHttp.Str(accessClaims["upn"]) ?? "",
                GraphToken = SetupHttp.Str(tokens["access_token"])!,
                RefreshToken = SetupHttp.Str(tokens["refresh_token"]) ?? throw new SetupException("Microsoft hat kein Aktualisierungstoken geliefert (offline_access)."),
            };

            lock (_lock)
            {
                job.State = JobState.Running;
                job.Tenant = session.TenantId;
                job.Admin = session.Upn;
                _signingIn = null;
            }
            _logger.LogInformation("Rechte im Anmeldetoken: {Scopes}", SetupHttp.Str(accessClaims["scp"]) ?? "(keine)");
            Done(job, "signin", $"Angemeldet als {session.Upn} im Mandanten {session.TenantId}.");
            RunTask = Task.Run(() => RunAsync(job, session, _shutdown.Token), CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Browser hat die Rückleitung abgebrochen: Lauf beenden, damit ein neuer Start möglich ist.
            Fail(job, "signin", new SetupException("Die Anmeldung wurde abgebrochen. Bitte den Assistenten neu starten."));
            throw;
        }
        catch (Exception ex)
        {
            Fail(job, "signin", ex);
        }
        finally
        {
            lock (_lock)
                if (_signingIn == job) _signingIn = null;
        }
    }

    // ------------------------------------------------------------------ Einrichtungslauf

    private async Task RunAsync(SetupJob job, Session s, CancellationToken ct)
    {
        var current = "certificate";
        X509Certificate2? cert = null;
        string? createdThumbprint = null;
        var configSaved = false;
        try
        {
            var r = job.Request;
            var before = _settings.Current;
            var machine = Environment.MachineName;
            var appName = $"Fluctus SMTP for Microsoft 365 ({machine})";
            var scopeName = $"Fluctus SMTP for Microsoft 365 {machine}";
            var sameTenant = string.Equals(before.Graph.TenantId, s.TenantId, StringComparison.OrdinalIgnoreCase);

            // 1. Zertifikat
            Running(job, current);
            string? replacedThumbprint = null;
            cert = r.RenewCertificate || !sameTenant ? null : _certificates.Find(before.Graph.CertificateThumbprint);
            if (cert is not null && cert.NotAfter < DateTime.Now.AddDays(60))
            {
                cert.Dispose();
                cert = null;
            }
            if (cert is null)
            {
                cert = _certificates.Create($"CN=Fluctus SMTP for Microsoft 365 {machine}", DateTimeOffset.UtcNow.AddYears(2));
                createdThumbprint = cert.Thumbprint;
                if (!string.IsNullOrEmpty(before.Graph.CertificateThumbprint) && before.Graph.CertificateThumbprint != cert.Thumbprint)
                    replacedThumbprint = before.Graph.CertificateThumbprint;
                Done(job, current, $"Neues Zertifikat {cert.Thumbprint}, gültig bis {cert.NotAfter:dd.MM.yyyy}. Der Schlüssel ist nicht exportierbar und nur für den Dienst lesbar.");
            }
            else Done(job, current, $"Vorhandenes Zertifikat {cert.Thumbprint} wird weiter genutzt (gültig bis {cert.NotAfter:dd.MM.yyyy}).");

            // 2. Anwendung
            current = "application";
            Running(job, current);
            JsonNode? app = null;
            const string select = "$select=id,appId,displayName,keyCredentials,requiredResourceAccess";
            if (sameTenant && Guid.TryParse(before.Graph.ClientId, out _))
                app = await GraphAfterConsent(job, current, s, HttpMethod.Get, $"applications(appId='{before.Graph.ClientId}')?{select}", null, ct, allowNotFound: true);
            if (app is null)
            {
                var filter = Uri.EscapeDataString($"displayName eq '{appName}'");
                app = (await GraphAfterConsent(job, current, s, HttpMethod.Get, $"applications?$filter={filter}&{select}", null, ct))?["value"]?.AsArray().FirstOrDefault();
            }

            var keyCredential = new JsonObject
            {
                ["type"] = "AsymmetricX509Cert",
                ["usage"] = "Verify",
                ["key"] = Convert.ToBase64String(cert.RawData),
                ["displayName"] = cert.Subject,
                ["endDateTime"] = cert.NotAfter.ToUniversalTime().ToString("o"),
            };
            string detail;
            if (app is null)
            {
                app = await GraphAfterConsent(job, current, s, HttpMethod.Post, "applications", new JsonObject
                {
                    ["displayName"] = appName,
                    ["signInAudience"] = "AzureADMyOrg",
                    ["notes"] = "Fluctus SMTP for Microsoft 365. Rechte ausschließlich über Exchange-RBAC für Anwendungen (keine API-Berechtigungen in Entra ID).",
                    ["keyCredentials"] = new JsonArray(keyCredential),
                }, ct) ?? throw new SetupException("Graph hat die neue Anwendung nicht zurückgegeben.");
                detail = $"„{appName}“ angelegt, ohne API-Berechtigungen.";
            }
            else
            {
                var hash = Convert.ToBase64String(cert.GetCertHash());
                var hasKey = app["keyCredentials"]?.AsArray().Any(k => SetupHttp.Str(k?["customKeyIdentifier"]) == hash) == true;
                if (!hasKey)
                {
                    await GraphAfterConsent(job, current, s, HttpMethod.Patch, $"applications/{SetupHttp.Str(app["id"])}", new JsonObject { ["keyCredentials"] = new JsonArray(keyCredential) }, ct);
                    detail = $"„{SetupHttp.Str(app["displayName"])}“ vorhanden, neues Zertifikat hinterlegt (alte entfernt).";
                }
                else detail = $"„{SetupHttp.Str(app["displayName"])}“ ist bereits eingerichtet.";
            }
            var appId = SetupHttp.Str(app["appId"]) ?? throw new SetupException("Die Anwendung hat keine App-ID.");
            if (app["requiredResourceAccess"] is JsonArray { Count: > 0 })
                Warn(job, current, detail + " Achtung: Die Anwendung hat API-Berechtigungen in Entra ID. Das Relay braucht keine. Bitte entfernen, sonst gelten sie für alle Postfächer.");
            else Done(job, current, detail + $" App-ID {appId}.");

            // 3. Dienstprinzipal
            current = "serviceprincipal";
            Running(job, current);
            var sp = await Graph(s, HttpMethod.Get, $"servicePrincipals(appId='{appId}')?$select=id,appId", null, ct, allowNotFound: true);
            if (sp is null)
            {
                sp = await Propagation(job, current, () => Graph(s, HttpMethod.Post, "servicePrincipals", new JsonObject { ["appId"] = appId }, ct),
                    ex => ex is SetupException { Status: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.NotFound }, ct);
                Done(job, current, "Angelegt.");
            }
            else Done(job, current, "Vorhanden.");
            var spId = SetupHttp.Str(sp!["id"]) ?? throw new SetupException("Der Dienstprinzipal hat keine Objekt-ID.");

            // Ab hier Exchange Online, mit eigenem Token für den Exchange-Dienst.
            var exoTokens = await SetupHttp.TokenAsync(_http, new Uri(AuthorityEndpoint(s.TenantId, "token")),
            [
                new("client_id", _options.ClientId),
                new("grant_type", "refresh_token"),
                new("refresh_token", s.RefreshToken),
                new("scope", ExchangeScope + " offline_access"),
            ], ct);
            var exo = new ExchangeAdminClient(_http, new Uri(_options.ExchangeBaseUrl), s.TenantId, s.Upn, SetupHttp.Str(exoTokens["access_token"])!);

            // 4. Gruppe
            current = "group";
            string? groupDn = null;
            var sendingMailbox = r.SendingMailbox ?? before.Delivery.SendingMailbox;
            if (r.AllMailboxes)
                Skip(job, current, "Keine Begrenzung gewählt: Das Relay darf über alle Postfächer senden.");
            else
            {
                // Das Versandpostfach sendet selbst über Graph und muss deshalb im Bereich der Anwendung liegen.
                var groupRequest = sendingMailbox.Length > 0 && !r.Members.Contains(sendingMailbox, StringComparer.OrdinalIgnoreCase)
                    ? r with { Members = [.. r.Members, sendingMailbox] }
                    : r;
                groupDn = await EnsureGroupAsync(job, exo, groupRequest, ct);
            }

            // 5. Exchange-RBAC
            current = "rbac";
            Running(job, current);
            var exoSp = (await exo.InvokeAsync("Get-ServicePrincipal", null, ct))
                .FirstOrDefault(p => string.Equals(SetupHttp.Str(p["AppId"]), appId, StringComparison.OrdinalIgnoreCase));
            exoSp ??= (await Propagation(job, current, () => exo.InvokeAsync("New-ServicePrincipal", new JsonObject
            {
                ["AppId"] = appId,
                ["ObjectId"] = spId,
                ["DisplayName"] = appName,
            }, ct), ex => ex is SetupException, ct)).FirstOrDefault();
            var spIdentity = SetupHttp.Str(exoSp?["Identity"]) ?? SetupHttp.Str(exoSp?["ObjectId"]) ?? spId;

            // Bereich: nur Mitglieder der Gruppe, oder keiner (alle Postfächer).
            string? targetScope = null;
            if (groupDn is not null)
            {
                // Der DN kommt aus Exchange und kann Hochkommas enthalten (z. B. „O'Neil“): als OPATH-Zeichenkette maskieren.
                var recipientFilter = $"MemberOfGroup -eq {OpathString(groupDn)}";
                var scope = (await exo.InvokeAsync("Get-ManagementScope", null, ct))
                    .FirstOrDefault(x => string.Equals(SetupHttp.Str(x["Name"]), scopeName, StringComparison.OrdinalIgnoreCase));
                if (scope is null)
                    await exo.InvokeAsync("New-ManagementScope", new JsonObject { ["Name"] = scopeName, ["RecipientRestrictionFilter"] = recipientFilter }, ct);
                else if (SetupHttp.Str(scope["RecipientFilter"]) != recipientFilter)
                    await exo.InvokeAsync("Set-ManagementScope", new JsonObject { ["Identity"] = scopeName, ["RecipientRestrictionFilter"] = recipientFilter }, ct);
                targetScope = scopeName;
            }

            var large = r.AllowLargeMessages;
            var roles = large ? new[] { MailSendRole, MailReadWriteRole } : [MailSendRole];
            var assigned = await exo.InvokeAsync("Get-ManagementRoleAssignment", new JsonObject { ["RoleAssignee"] = spIdentity }, ct);
            var granted = new List<string>();
            foreach (var role in roles)
            {
                if (assigned.Any(a => SetupHttp.Str(a["Role"]) == role && SameScope(a, targetScope))) continue;
                var assignment = new JsonObject { ["App"] = spIdentity, ["Role"] = role };
                if (targetScope is not null) assignment["CustomResourceScope"] = targetScope;
                await exo.InvokeAsync("New-ManagementRoleAssignment", assignment, ct);
                granted.Add(role);
            }

            // Eigene Rollen entfernen, die nicht mehr passen: anderer Bereich (Wechsel zwischen Gruppe und allen Postfächern)
            // oder nicht mehr gebraucht (Mail.ReadWrite, wenn große Mails aus sind). Sonst gälten sie weiter.
            var removedAssignments = new List<JsonNode>();
            foreach (var a in assigned.Where(a => SetupHttp.Str(a["Role"]) is MailSendRole or MailReadWriteRole &&
                                                  (!SameScope(a, targetScope) || !roles.Contains(SetupHttp.Str(a["Role"])))))
            {
                var identity = SetupHttp.Str(a["Name"]) ?? SetupHttp.Str(a["Identity"]);
                if (identity is null) continue;
                await exo.InvokeAsync("Remove-ManagementRoleAssignment", new JsonObject { ["Identity"] = identity, ["Confirm"] = false }, ct);
                removedAssignments.Add(a);
            }

            var extras = assigned.Where(a => !removedAssignments.Contains(a) && !roles.Contains(SetupHttp.Str(a["Role"])))
                .Select(a => $"{SetupHttp.Str(a["Role"])} ({ScopeText(SetupHttp.Str(a["CustomResourceScope"]))})").ToList();
            var rbacText = (targetScope is null
                               ? "Ohne Bereich: Das Relay darf über alle Postfächer senden" + (large ? " und alle Postfächer lesen und ändern (für große Mails)" : "") + "."
                               : $"Verwaltungsbereich „{scopeName}“: nur Mitglieder der Gruppe.") +
                           $" Rollen: {string.Join(", ", roles)}" +
                           (granted.Count > 0 ? $" (neu: {string.Join(", ", granted)})." : " (bereits vergeben).") +
                           (removedAssignments.Count > 0 ? $" Entfernt: {string.Join(", ", removedAssignments.Select(a => $"{SetupHttp.Str(a["Role"])} ({ScopeText(SetupHttp.Str(a["CustomResourceScope"]))})"))}." : "") +
                           (targetScope is null ? " Tipp: Unter „Einstellungen“ erlaubte Absender eintragen (z. B. @firma.de)." : "");
            if (extras.Count > 0) Warn(job, current, rbacText + $" Weitere Rollen gefunden: {string.Join(", ", extras)}. Bitte prüfen, ob sie nötig sind.");
            else if (targetScope is null && large) Warn(job, current, rbacText);
            else Done(job, current, rbacText);

            // 6. Versandpostfach und „Senden als“
            current = "sendas";
            if (sendingMailbox.Length == 0)
                Skip(job, current, "Kein Versandpostfach gewählt. Verteilerlisten und Adressen ohne Postfach können dann nicht senden.");
            else await EnsureSendAsAsync(job, exo, sendingMailbox, r.SendAsAddresses, ct);

            // 7. Konfiguration
            current = "config";
            Running(job, current);
            var latest = _settings.Current;
            var errors = _settings.Save(latest with
            {
                Graph = latest.Graph with
                {
                    TenantId = s.TenantId,
                    ClientId = appId,
                    CertificateThumbprint = cert.Thumbprint,
                    SenderGroup = r.AllMailboxes ? "" : r.GroupAddress,
                    AllMailboxes = r.AllMailboxes,
                },
                Delivery = latest.Delivery with
                {
                    LargeMessagesEnabled = r.AllowLargeMessages,
                    SendingMailbox = sendingMailbox,
                    RewriteUnknownSenders = sendingMailbox.Length > 0 && latest.Delivery.RewriteUnknownSenders,
                },
            });
            if (errors.Count > 0) throw new SetupException("Konfiguration ungültig: " + string.Join(" ", errors));
            configSaved = true;
            var configText = "Mandant, Anwendung und Zertifikat eingetragen." + (r.AllowLargeMessages ? " Große Mails eingeschaltet." : " Große Mails aus.") +
                             (sendingMailbox.Length > 0 ? $" Versandpostfach: {sendingMailbox}." : "");
            if (replacedThumbprint is not null)
            {
                bool removed;
                try { removed = _certificates.Remove(replacedThumbprint); }
                catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException) { removed = false; }
                configText += removed
                    ? $" Altes Zertifikat {replacedThumbprint} gelöscht."
                    : $" Das alte Zertifikat {replacedThumbprint} wird nicht mehr gebraucht und kann aus LocalMachine\\My gelöscht werden.";
            }
            Done(job, current, configText);

            // 7. Einrichtungs-App entfernen
            current = "cleanup";
            if (r.RemoveSetupApp)
            {
                Running(job, current);
                try
                {
                    await Graph(s, HttpMethod.Delete, $"servicePrincipals(appId='{_options.ClientId}')", null, ct, allowNotFound: true);
                    Done(job, current, "Die Einrichtungs-App ist aus dem Mandanten entfernt, ihre Zustimmung ist erloschen.");
                }
                catch (SetupException ex)
                {
                    Warn(job, current, "Konnte nicht entfernt werden: " + ex.Message +
                                       " Bitte in Entra ID unter Unternehmensanwendungen „Fluctus SMTP – Einrichtung“ löschen.");
                }
            }
            else Skip(job, current, "Bleibt bestehen. Sie hat nur delegierte Rechte und kann nichts ohne Anmeldung eines Administrators.");

            // 8. Prüfen, ob sich das Relay mit dem Zertifikat anmelden kann
            current = "verify";
            Running(job, current);
            string? token = null;
            var until = DateTimeOffset.UtcNow + _options.PropagationTimeout;
            Exception? last = null;
            while (token is null && DateTimeOffset.UtcNow < until)
            {
                try { token = await _relayTokens.GetTokenAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    last = ex;
                    SetDetail(job, current, "Entra ID übernimmt die neue Anwendung, das dauert meist ein bis zwei Minuten …");
                    await Task.Delay(_options.PropagationDelay, ct);
                }
            }
            const string rbacDelay = " Exchange übernimmt die RBAC-Rechte mit Verzögerung, meist in 30 Minuten, spätestens nach 2 Stunden. Danach unter „Übersicht“ eine Testmail senden.";
            if (token is null)
                Warn(job, current, "Noch keine Anmeldung möglich (" + (last?.Message ?? "Zeitüberschreitung") + "). Bitte in einigen Minuten „Verbindung testen“." + rbacDelay);
            else
            {
                var roleClaims = SetupHttp.JwtPayload(token)["roles"]?.AsArray().Select(SetupHttp.Str).OfType<string>().ToList() ?? [];
                var wide = roleClaims.Where(x => TenantWideMailRoles.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();
                if (wide.Count > 0) Warn(job, current, $"Anmeldung klappt, aber die Anwendung hat API-Berechtigungen in Entra ID ({string.Join(", ", wide)}). Bitte entfernen.");
                else Done(job, current, "Das Relay meldet sich mit dem Zertifikat an. In Entra ID hat die Anwendung keine Berechtigungen, ihre Rechte kommen nur über Exchange-RBAC" +
                                        (r.AllMailboxes ? " und gelten für alle Postfächer." : " und gelten nur für die Postfächer der Gruppe.") + rbacDelay);
            }

            lock (_lock)
            {
                job.State = JobState.Succeeded;
                job.Message = "Die Verbindung zu Microsoft 365 ist eingerichtet.";
            }
            _logger.LogInformation("Einrichtung abgeschlossen: Mandant {Tenant}, Anwendung {App}, Absender {Group}.", s.TenantId, appId, r.AllMailboxes ? "alle Postfächer" : r.GroupAddress);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Fail(job, current, new SetupException("Der Dienst wurde beendet, bevor die Einrichtung fertig war."));
        }
        catch (Exception ex)
        {
            Fail(job, current, ex);
        }
        finally
        {
            cert?.Dispose();
            if (createdThumbprint is not null && !configSaved) RemoveUnusedCertificate(job, createdThumbprint);
        }
    }

    /// <summary>Ein abgebrochener Lauf löscht das Zertifikat wieder, das er erzeugt hat; der nächste Lauf erzeugt ein neues.</summary>
    private void RemoveUnusedCertificate(SetupJob job, string thumbprint)
    {
        bool removed;
        try { removed = _certificates.Remove(thumbprint); }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException) { removed = false; }
        lock (_lock)
            job.Message = (job.Message ?? "") + (removed
                ? " Das in diesem Lauf erzeugte Zertifikat wurde wieder gelöscht."
                : $" Das in diesem Lauf erzeugte Zertifikat {thumbprint} wird nicht gebraucht und kann gelöscht werden.");
        _logger.LogInformation("Nicht verwendetes Zertifikat {Thumbprint} {Result}.", thumbprint, removed ? "gelöscht" : "konnte nicht gelöscht werden");
    }

    // ------------------------------------------------------------------ Hilfen

    /// <summary>Absendergruppe prüfen oder anlegen, Postfächer ergänzen. Liefert den DistinguishedName für den RBAC-Bereich.</summary>
    private async Task<string> EnsureGroupAsync(SetupJob job, ExchangeAdminClient exo, SetupRequest r, CancellationToken ct)
    {
        const string current = "group";
        Running(job, current);
        var groupFilter = new JsonObject { ["Filter"] = $"PrimarySmtpAddress -eq {OpathString(r.GroupAddress)}" };
        var group = (await exo.InvokeAsync("Get-DistributionGroup", groupFilter, ct)).FirstOrDefault();
        var groupWarning = "";
        if (group is null)
        {
            if (!r.CreateGroup)
                throw new SetupException($"Die Gruppe {r.GroupAddress} gibt es in Exchange Online nicht. Bitte „Neue Gruppe anlegen“ wählen oder die Adresse prüfen.");
            group = (await exo.InvokeAsync("New-DistributionGroup", new JsonObject
            {
                ["Name"] = r.GroupName,
                ["DisplayName"] = r.GroupName,
                ["PrimarySmtpAddress"] = r.GroupAddress,
                ["Type"] = "Security",
                ["Members"] = new JsonArray(r.Members.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()),
                ["Notes"] = "Postfächer, über die Fluctus SMTP for Microsoft 365 senden darf (Exchange-RBAC).",
            }, ct)).FirstOrDefault() ?? throw new SetupException("Exchange hat die neue Gruppe nicht zurückgegeben.");
            Done(job, current, $"Sicherheitsgruppe „{r.GroupName}“ ({r.GroupAddress}) mit {r.Members.Count} Postfächern angelegt.");
        }
        else
        {
            var added = 0;
            if (r.Members.Count > 0)
            {
                var existing = (await exo.InvokeAsync("Get-DistributionGroupMember", new JsonObject { ["Identity"] = r.GroupAddress, ["ResultSize"] = "Unlimited" }, ct))
                    .Select(m => SetupHttp.Str(m["PrimarySmtpAddress"]) ?? "")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var member in r.Members.Where(m => !existing.Contains(m)))
                {
                    await exo.InvokeAsync("Add-DistributionGroupMember", new JsonObject
                    {
                        ["Identity"] = r.GroupAddress,
                        ["Member"] = member,
                        ["BypassSecurityGroupManagerCheck"] = true,
                    }, ct);
                    added++;
                }
            }
            if (SetupHttp.Str(group["RecipientTypeDetails"]) is { } type && type != "MailUniversalSecurityGroup")
                groupWarning = $" Hinweis: Das ist keine E-Mail-aktivierte Sicherheitsgruppe ({type}). Empfohlen ist eine Sicherheitsgruppe, weil Verteilerlisten oft von Benutzern selbst gepflegt werden.";
            var text = $"„{SetupHttp.Str(group["DisplayName"])}“ ({r.GroupAddress}) wird verwendet." + (added > 0 ? $" {added} Postfächer hinzugefügt." : "") + groupWarning;
            if (groupWarning.Length > 0) Warn(job, current, text); else Done(job, current, text);
        }
        return SetupHttp.Str(group["DistinguishedName"]) ?? throw new SetupException("Exchange hat keinen DistinguishedName für die Gruppe geliefert.");
    }

    /// <summary>
    /// Prüft das Versandpostfach und gibt ihm „Senden als“ für die gewünschten Adressen (meist Verteilerlisten).
    /// Vorhandene Rechte bleiben, es wird nichts entzogen.
    /// </summary>
    private async Task EnsureSendAsAsync(SetupJob job, ExchangeAdminClient exo, string mailbox, List<string> addresses, CancellationToken ct)
    {
        const string current = "sendas";
        Running(job, current);
        var box = await FindRecipientAsync(exo, mailbox, ct)
                  ?? throw new SetupException($"Das Versandpostfach {mailbox} gibt es in Exchange Online nicht. Bitte ein freigegebenes Postfach anlegen (es braucht keine Lizenz) oder die Adresse prüfen.");
        var boxType = SetupHttp.Str(box["RecipientTypeDetails"]) ?? "";
        if (boxType is not ("UserMailbox" or "SharedMailbox"))
            throw new SetupException($"{mailbox} ist kein Postfach ({boxType}). Als Versandpostfach eignet sich ein freigegebenes Postfach.");
        var trustee = SetupHttp.Str(box["PrimarySmtpAddress"]) ?? mailbox;

        var granted = new List<string>();
        var present = new List<string>();
        var missing = new List<string>();
        foreach (var address in addresses)
        {
            var target = await FindRecipientAsync(exo, address, ct);
            if (target is null) { missing.Add(address); continue; }
            var identity = SetupHttp.Str(target["PrimarySmtpAddress"]) ?? address;
            var permissions = await exo.InvokeAsync("Get-RecipientPermission", new JsonObject { ["Identity"] = identity, ["Trustee"] = trustee }, ct);
            if (permissions.Any(x => x["AccessRights"]?.ToJsonString().Contains("SendAs", StringComparison.OrdinalIgnoreCase) == true))
            {
                present.Add(address);
                continue;
            }
            await exo.InvokeAsync("Add-RecipientPermission", new JsonObject
            {
                ["Identity"] = identity,
                ["Trustee"] = trustee,
                ["AccessRights"] = new JsonArray("SendAs"),
                ["Confirm"] = false,
            }, ct);
            granted.Add(address);
        }

        var text = $"Versandpostfach {trustee} ({(boxType == "SharedMailbox" ? "freigegebenes Postfach" : "Benutzerpostfach")})." +
                   (granted.Count > 0 ? $" „Senden als“ neu für: {string.Join(", ", granted)} (wirkt nach bis zu einer Stunde)." : "") +
                   (present.Count > 0 ? $" Bereits vorhanden für: {string.Join(", ", present)}." : "") +
                   (addresses.Count == 0 ? " Keine Adressen für „Senden als“ angegeben." : "");
        if (missing.Count > 0)
            Warn(job, current, text + $" Nicht gefunden: {string.Join(", ", missing)}. Für eine Adresse ohne Postfach ein freigegebenes Postfach anlegen " +
                               "oder unter Einstellungen „Absender umschreiben“ einschalten.");
        else Done(job, current, text);
    }

    /// <summary>Empfänger zu einer Adresse, auch über zusätzliche Adressen (Aliase). null, wenn es keinen gibt.</summary>
    private static async Task<JsonObject?> FindRecipientAsync(ExchangeAdminClient exo, string address, CancellationToken ct) =>
        (await exo.InvokeAsync("Get-Recipient", new JsonObject { ["Filter"] = $"EmailAddresses -eq {OpathString("smtp:" + address)}" }, ct)).FirstOrDefault();

    /// <summary>
    /// Wert als Zeichenkette für einen OPATH-Filter von Exchange. Exchange liest Filter nach den Regeln von PowerShell:
    /// In '…' steht ein Hochkomma (auch ein typografisches) verdoppelt. Sonst könnte ein Gruppenname den Filter
    /// abbrechen oder um weitere Bedingungen erweitern.
    /// </summary>
    internal static string OpathString(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
        {
            sb.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    private static bool SameScope(JsonNode a, string? targetScope)
    {
        var scope = SetupHttp.Str(a["CustomResourceScope"]);
        return string.IsNullOrEmpty(targetScope) ? string.IsNullOrEmpty(scope) : string.Equals(scope, targetScope, StringComparison.OrdinalIgnoreCase);
    }

    private static string ScopeText(string? scope) => string.IsNullOrEmpty(scope) ? "alle Postfächer" : scope;


    private string SignInScope => "openid profile offline_access " + new Uri(new Uri(_settings.Current.Graph.GraphBaseUrl), "/.default");

    private string ExchangeScope => new Uri(new Uri(_options.ExchangeBaseUrl), "/.default").ToString();

    private string AuthorityEndpoint(string tenant, string endpoint) =>
        new Uri(new Uri(_settings.Current.Graph.AuthorityHost), $"{tenant}/oauth2/v2.0/{endpoint}").ToString();

    private Task<JsonNode?> Graph(Session s, HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool allowNotFound = false) =>
        SetupHttp.SendAsync(_http, method, new Uri(new Uri(_settings.Current.Graph.GraphBaseUrl), path), s.GraphToken, body, ct, allowNotFound);

    /// <summary>
    /// Direkt nach der ersten Zustimmung kennt Graph die Rechte der Einrichtungs-App oft noch nicht überall und antwortet
    /// mit 403. Dann kurz warten und wiederholen; bleibt es dabei, fehlen dem Konto die Rechte.
    /// </summary>
    private async Task<JsonNode?> GraphAfterConsent(SetupJob job, string step, Session s, HttpMethod method, string path, JsonNode? body,
        CancellationToken ct, bool allowNotFound = false)
    {
        var until = DateTimeOffset.UtcNow + (_options.PropagationTimeout < TimeSpan.FromSeconds(90) ? _options.PropagationTimeout : TimeSpan.FromSeconds(90));
        var first = true;
        string? scopes = null;
        while (true)
        {
            try { return await Graph(s, method, path, body, ct, allowNotFound); }
            catch (SetupException ex) when (ex.Status == System.Net.HttpStatusCode.Forbidden)
            {
                if (DateTimeOffset.UtcNow >= until)
                    throw new SetupException("Keine Berechtigung, Anwendungen in Entra ID anzulegen (" + ex.Message + ")." +
                                             (scopes is not null && !scopes.Contains("Application.ReadWrite.All", StringComparison.OrdinalIgnoreCase)
                                                 ? $" Das Zugriffstoken enthält nur: {scopes}." : "") +
                                             " Bitte mit einem Globalen Administrator oder Anwendungsadministrator anmelden.", ex.Status, ex.Code);
                SetDetail(job, step, "Microsoft übernimmt gerade die Zustimmung, das dauert meist einige Sekunden …");
                // Das erste Token nach einer frischen Zustimmung enthält die neuen Rechte oft noch nicht: Warten mit
                // demselben Token hilft dann nicht, ein neues Token schon.
                if (!first) await Task.Delay(_options.PropagationDelay, ct);
                first = false;
                try { scopes = await RefreshGraphTokenAsync(s, ct); }
                catch (SetupException refresh) { _logger.LogWarning("Neues Graph-Token nicht erhalten: {Error}", refresh.Message); }
            }
        }
    }

    /// <summary>Holt mit dem Aktualisierungstoken ein neues Graph-Token und liefert dessen Rechte (scp).</summary>
    private async Task<string> RefreshGraphTokenAsync(Session s, CancellationToken ct)
    {
        var tokens = await SetupHttp.TokenAsync(_http, new Uri(AuthorityEndpoint(s.TenantId, "token")),
        [
            new("client_id", _options.ClientId),
            new("grant_type", "refresh_token"),
            new("refresh_token", s.RefreshToken),
            new("scope", SignInScope),
        ], ct);
        s.GraphToken = SetupHttp.Str(tokens["access_token"]) ?? throw new SetupException("Microsoft hat kein Zugriffstoken geliefert.");
        if (SetupHttp.Str(tokens["refresh_token"]) is { Length: > 0 } rt) s.RefreshToken = rt;
        var scopes = SetupHttp.Str(SetupHttp.JwtPayload(s.GraphToken)["scp"]) ?? "(keine)";
        _logger.LogInformation("Neues Graph-Token nach 403, Rechte: {Scopes}", scopes);
        return scopes;
    }

    /// <summary>Neue Objekte in Entra ID sind nicht sofort überall sichtbar: einige Male wiederholen.</summary>
    private async Task<T> Propagation<T>(SetupJob job, string step, Func<Task<T>> action, Func<Exception, bool> retry, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + _options.PropagationTimeout;
        while (true)
        {
            try { return await action(); }
            catch (Exception ex) when (retry(ex) && DateTimeOffset.UtcNow < until)
            {
                SetDetail(job, step, "Warte, bis Microsoft 365 das neue Objekt überall kennt …");
                await Task.Delay(_options.PropagationDelay, ct);
            }
        }
    }

    private void Running(SetupJob job, string key) { lock (_lock) { var st = job.Step(key); st.State = StepState.Running; st.Detail = ""; } }
    private void SetDetail(SetupJob job, string key, string detail) { lock (_lock) job.Step(key).Detail = detail; }
    private void Done(SetupJob job, string key, string detail) => Finish(job, key, StepState.Done, detail);
    private void Warn(SetupJob job, string key, string detail) => Finish(job, key, StepState.Warning, detail);
    private void Skip(SetupJob job, string key, string detail) => Finish(job, key, StepState.Skipped, detail);

    private void Finish(SetupJob job, string key, StepState state, string detail)
    {
        lock (_lock)
        {
            var st = job.Step(key);
            st.State = state;
            st.Detail = detail;
        }
        if (state == StepState.Warning) _logger.LogWarning("Einrichtung, {Step}: {Detail}", job.Step(key).Title, detail);
        else _logger.LogInformation("Einrichtung, {Step}: {Detail}", job.Step(key).Title, detail);
    }

    private void Fail(SetupJob job, string key, Exception ex)
    {
        var message = ex is SetupException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        lock (_lock)
        {
            var st = job.Step(key);
            st.State = StepState.Error;
            st.Detail = message;
            job.State = JobState.Failed;
            job.Message = "Die Einrichtung ist nicht fertig geworden. Bereits angelegte Teile bleiben bestehen; ein neuer Lauf setzt dort auf.";
        }
        _logger.LogError("Einrichtung fehlgeschlagen bei „{Step}“: {Message}", job.Step(key).Title, message);
    }

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
