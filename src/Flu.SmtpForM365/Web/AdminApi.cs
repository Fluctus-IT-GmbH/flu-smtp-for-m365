using System.Reflection;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Logging;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using Flu.SmtpForM365.Setup;
using Flu.SmtpForM365.Smtp;
using MimeKit;

namespace Flu.SmtpForM365.Web;

public static class AdminApi
{
    public static string Version { get; } =
        typeof(AdminApi).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>App-Rollen, die nur tenant-weit vergeben werden können und per Exchange-RBAC ersetzt werden sollen.</summary>
    private static readonly string[] TenantWideMailRoles = ["Mail.Send", "Mail.ReadWrite", "Mail.Read", "Mail.ReadBasic.All", "full_access_as_app"];

    public static void MapAdminApi(this IEndpointRouteBuilder app, bool requireAuth)
    {
        var api = app.MapGroup("/api");
        if (requireAuth) api.RequireAuthorization(WebSecurity.AdminPolicy);

        // Für die Meldung „Kein Zugriff“: wer angemeldet ist und welche Gruppen zählen. Braucht nur eine Windows-Anmeldung.
        var access = app.MapGet("/api/access", (HttpContext ctx, AdminAccess admins) => new
        {
            name = ctx.User.Identity?.Name ?? "Entwicklungsmodus",
            isAdmin = !requireAuth || admins.IsRelayAdmin(ctx.User),
            unelevatedAdministrator = AdminAccess.IsUnelevatedAdministrator(ctx.User),
            groups = admins.AllGroups,
        });
        if (requireAuth) access.RequireAuthorization();

        api.MapGet("/me", (HttpContext ctx) => new { name = ctx.User.Identity?.Name ?? "Entwicklungsmodus" });

        api.MapGet("/status", (AppPaths paths, SettingsStore settings, MailQueue queue, RelayStats stats,
            SmtpHostedService smtp, QueueWorker worker, AdminAccess admins, HttpContext ctx) =>
        {
            var s = settings.Current;
            var cert = CertificateStore.Describe(s.Graph.CertificateThumbprint);
            var (pending, failed) = queue.Counts();
            return new
            {
                version = Version,
                machine = Environment.MachineName,
                user = ctx.User.Identity?.Name,
                startedAt = stats.StartedAt,
                dataDirectory = paths.DataDirectory,
                smtp = smtp.Status,
                graph = new { configured = s.Graph.IsConfigured, s.Graph.TenantId, s.Graph.ClientId },
                certificate = cert,
                queue = new { pending, failed },
                stats = new { accepted = stats.AcceptedCount, sent = stats.SentCount, failed = stats.FailedCount, rejected = stats.RejectedCount, stats.LastSentAt },
                worker = new { worker.LastError, worker.LastErrorAt },
                limits = new { direct = RelayLimits.DirectSendMaxBytes, effective = RelayLimits.EffectiveMaxMessageBytes(s.Delivery), large = s.Delivery.LargeMessagesEnabled },
                checks = SecurityChecks.Run(paths, s, cert, settings.LoadProblems, queue.UnreadableCount, admins.BroadGroups).ToList(),
            };
        });

        api.MapGet("/settings", (SettingsStore settings, HttpContext http) =>
        {
            var (current, revision) = settings.Snapshot();
            http.Response.Headers.ETag = '"' + revision + '"';
            return current;
        });

        // Gespeichert wird nur auf dem Stand, den das Formular gelesen hat (If-Match), sonst 409.
        api.MapPut("/settings", (RelaySettings body, SettingsStore settings, HttpContext http) =>
        {
            var expected = http.Request.Headers.IfMatch.ToString().Trim().Trim('"');
            if (expected.Length == 0)
                return Results.Json(new { errors = new[] { "Die Seite ist veraltet. Bitte neu laden." } }, statusCode: StatusCodes.Status428PreconditionRequired);
            // Graph-Adressen sind nur in der Datei änderbar (Tests, Sovereign Clouds), nicht über die Oberfläche.
            body = body with
            {
                Graph = body.Graph with
                {
                    GraphBaseUrl = settings.Current.Graph.GraphBaseUrl,
                    AuthorityHost = settings.Current.Graph.AuthorityHost,
                },
            };
            var errors = settings.Save(body, expected, out var conflict);
            if (conflict) return Results.Conflict(new { errors, conflict = true });
            if (errors.Count > 0) return Results.BadRequest(new { errors });
            var (saved, revision) = settings.Snapshot();
            http.Response.Headers.ETag = '"' + revision + '"';
            return Results.Ok(saved);
        });

        api.MapPost("/test/connection", async (GraphMailClient graph, SettingsStore settings, CancellationToken ct) =>
        {
            if (!settings.Current.Graph.IsConfigured)
                return Results.BadRequest(new { error = "Die Verbindung zu Microsoft 365 ist noch nicht eingerichtet." });
            try
            {
                var roles = await graph.GetTokenRolesAsync(ct);
                var wide = roles.Where(r => TenantWideMailRoles.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                return Results.Ok(new
                {
                    ok = true,
                    roles,
                    tenantWide = wide,
                    message = wide.Count == 0
                        ? "Anmeldung erfolgreich. Die Anwendung hat keine tenant-weiten Mail-Rechte – Zugriff läuft über Exchange-RBAC."
                        : $"Anmeldung erfolgreich, aber die Anwendung hat tenant-weite Rechte ({string.Join(", ", wide)}). " +
                          "Damit kann sie jedes Postfach nutzen. Bitte die Rechte in Entra ID entfernen und nur Exchange-RBAC verwenden.",
                });
            }
            catch (Exception ex)
            {
                return Results.Ok(new { ok = false, roles = Array.Empty<string>(), tenantWide = Array.Empty<string>(), message = QueueWorker.Classify(ex).Message });
            }
        });

        api.MapPost("/test/mail", async (TestMailRequest req, MailQueue queue, CancellationToken ct) =>
        {
            if (!MailboxAddress.TryParse(req.From, out var from) || !MailboxAddress.TryParse(req.To, out var to))
                return Results.BadRequest(new { error = "Bitte gültige Adressen für Absender und Empfänger angeben." });

            var msg = new MimeMessage();
            msg.From.Add(from);
            msg.To.Add(to);
            msg.Subject = "Testmail von Fluctus SMTP for Microsoft 365";
            msg.Body = Notifier.Body("Testmail", "Diese Mail wurde über die Verwaltung von Fluctus SMTP for Microsoft 365 gesendet. Wenn sie ankommt, funktioniert der Weg über Microsoft Graph.",
                [("Server", Environment.MachineName), ("Gesendet", DateTime.Now.ToString("dd.MM.yyyy, HH:mm 'Uhr'")), ("Version", Version)]).ToMessageBody();
            using var ms = new MemoryStream();
            await msg.WriteToAsync(ms, ct);
            var entry = await queue.EnqueueAsync(ms.ToArray(), new QueueEntry
            {
                ReceivedAt = DateTimeOffset.UtcNow,
                RemoteIp = "Verwaltung",
                EnvelopeFrom = from.Address,
                HeaderFrom = from.Address,
                Recipients = [to.Address],
                Subject = msg.Subject,
                Origin = "test",
            }, ct);
            return Results.Ok(new { id = entry.Id });
        });

        api.MapGet("/queue", (MailQueue queue) => queue.Snapshot().Select(e => new
        {
            e.Id, e.ReceivedAt, e.RemoteIp, from = e.HeaderFrom.Length > 0 ? e.HeaderFrom : e.EnvelopeFrom,
            e.Recipients, e.Subject, e.Size, state = e.State.ToString(), e.Attempts, e.NextAttemptAt, e.LastError, e.FailedAt, e.Origin,
        }));

        api.MapPost("/queue/{id}/retry", (string id, MailQueue queue) => QueueResult(queue.Retry(id)));

        api.MapDelete("/queue/{id}", async (string id, MailQueue queue, RelayDelivery delivery) =>
        {
            var result = queue.Delete(id, out var removed);
            if (removed is not null) await delivery.DiscardDraftAsync(removed, CancellationToken.None);
            return QueueResult(result);
        });

        api.MapGet("/log", (long? after, RelayLog log) => log.Since(after ?? 0));

        // ---------------- Einrichtungsassistent
        api.MapGet("/setup", (SetupService setup, SettingsStore settings) =>
        {
            var job = setup.Current;
            var s = settings.Current;
            return new
            {
                available = setup.Options.IsAvailable,
                redirectUri = setup.Options.RedirectUri,
                notice = setup.Notice,
                configured = s.Graph.IsConfigured,
                defaults = new { groupAddress = s.Graph.SenderGroup, allMailboxes = s.Graph.AllMailboxes, allowLargeMessages = s.Delivery.LargeMessagesEnabled, sendingMailbox = s.Delivery.SendingMailbox },
                current = !s.Graph.IsConfigured ? null : new
                {
                    s.Graph.TenantId,
                    s.Graph.ClientId,
                    s.Graph.SenderGroup,
                    s.Graph.AllMailboxes,
                    largeMessages = s.Delivery.LargeMessagesEnabled,
                    sendingMailbox = s.Delivery.SendingMailbox,
                    certificate = CertificateStore.Describe(s.Graph.CertificateThumbprint),
                },
                job = job is null ? null : new
                {
                    job.Id,
                    state = job.State.ToString(),
                    job.Message,
                    job.Tenant,
                    job.Admin,
                    job.StartedBy,
                    job.StartedAt,
                    steps = job.Steps.Select(st => new { st.Key, st.Title, state = st.State.ToString(), st.Detail }).ToList(),
                },
            };
        });

        api.MapPost("/setup/start", (SetupRequest body, SetupService setup, HttpContext ctx) =>
        {
            var errors = SetupService.Validate(body);
            if (errors.Count > 0) return Results.BadRequest(new { errors });
            try
            {
                return Results.Ok(new { authorizeUrl = setup.Start(body, ctx.User.Identity?.Name ?? "Entwicklungsmodus") });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Rückleitung von der Microsoft-Anmeldung. Liegt außerhalb von /api, weil der Browser sie direkt aufruft.
        // Schutz: state (an den gestarteten Lauf gebunden) und PKCE; Windows-Anmeldung wie die übrige Verwaltung.
        var callback = app.MapGet("/setup/callback", async (HttpContext ctx, SetupService setup, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var q = ctx.Request.Query;
            try
            {
                await setup.CompleteSignInAsync(q["state"], q["code"], q["error"], q["error_description"], ct);
            }
            catch (SetupException ex)
            {
                setup.Notice = ex.Message;
            }
            return Results.Redirect("/#m365");
        });
        if (requireAuth) callback.RequireAuthorization(WebSecurity.AdminPolicy);
    }

    private static IResult QueueResult(QueueActionResult result) => result switch
    {
        QueueActionResult.Done => Results.Ok(),
        QueueActionResult.Busy => Results.Conflict(new { error = "Die Mail wird gerade zugestellt. Bitte warten, bis der Versuch abgeschlossen ist." }),
        _ => Results.NotFound(),
    };

    public sealed record TestMailRequest(string From, string To);
}
