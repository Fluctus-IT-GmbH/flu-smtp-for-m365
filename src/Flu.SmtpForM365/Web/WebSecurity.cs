using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Authorization;

namespace Flu.SmtpForM365.Web;

/// <summary>
/// Schutz der Verwaltungsoberfläche:
/// - nur über localhost erreichbar (Kestrel bindet nur an Loopback, zusätzlich Host-Prüfung gegen DNS-Rebinding),
/// - Windows-Anmeldung, nur lokale Administratoren (erhöht), die lokale Gruppe „Fluctus SMTP for Microsoft 365 Admins“
///   oder Gruppen, die ein Administrator in appsettings.local.json unter Web:AdminGroups freigegeben hat (siehe <see cref="AdminAccess"/>),
/// - ändernde Anfragen brauchen eine eigene Kopfzeile und passende Herkunft (Schutz vor CSRF).
/// </summary>
public static class WebSecurity
{
    public const string AdminPolicy = "RelayAdmin";
    public const string AdminGroupName = "Fluctus SMTP for Microsoft 365 Admins";
    public const string RequestHeader = "X-Relay-Request";
    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]", "::1" };

    public static void AddRelayAuthorization(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, p => p.RequireAuthenticatedUser().RequireAssertion(ctx =>
                ctx.Resource is HttpContext http && http.RequestServices.GetRequiredService<AdminAccess>().IsRelayAdmin(ctx.User)));
    }

    public static IApplicationBuilder UseRelayRequestGuards(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var host = ctx.Request.Host.Host;
        if (!LoopbackHosts.Contains(host))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("Die Verwaltung ist nur über localhost erreichbar.");
            return;
        }

        var h = ctx.Response.Headers;
        h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        h["Cross-Origin-Resource-Policy"] = "same-origin";

        if (ctx.Request.Path.StartsWithSegments("/api"))
        {
            h.CacheControl = "no-store";
            var method = ctx.Request.Method;
            if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                var expected = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
                if (ctx.Request.Headers[RequestHeader] != "1" || (origin.Length > 0 && !string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase)))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Anfrage abgewiesen (Herkunft nicht geprüft)." });
                    return;
                }
            }
        }
        await next();
    });
}

/// <summary>
/// Wer die Verwaltung öffnen darf:
/// <list type="bullet">
/// <item>lokale Administratoren, aber nur mit erhöhtem Token (die Benutzerkontensteuerung wird bewusst nicht umgangen),</item>
/// <item>Mitglieder der lokalen Gruppe „Fluctus SMTP for Microsoft 365 Admins“ (legt der Installer an),</item>
/// <item>Mitglieder der Gruppen unter Web:AdminGroups in appsettings.local.json, z. B. eine AD-Gruppe.</item>
/// </list>
/// Web:AdminGroups ist bewusst nicht über die Oberfläche änderbar: Die Datei liegt im geschützten Datenverzeichnis,
/// nur Administratoren können sie ändern. Einträge sind „DOMÄNE\Gruppe“ oder eine SID. Namen ohne Domäne werden
/// abgelehnt, damit nicht versehentlich eine gleichnamige lokale Gruppe oder Gruppe einer anderen Domäne greift.
/// </summary>
public sealed class AdminAccess
{
    private const string AdministratorsSid = "S-1-5-32-544";
    private static readonly TimeSpan ResolvedFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly Func<string, string?> _resolve;
    private readonly ILogger<AdminAccess> _logger;
    private readonly ConcurrentDictionary<string, (string? Sid, DateTimeOffset At)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.OrdinalIgnoreCase);

    public AdminAccess(IConfiguration configuration, ILogger<AdminAccess> logger)
        : this(configuration.GetSection("Web:AdminGroups").Get<string[]>() ?? [], logger, ResolveAccount) { }

    internal AdminAccess(IEnumerable<string> configuredGroups, ILogger<AdminAccess> logger, Func<string, string?> resolve)
    {
        _logger = logger;
        _resolve = resolve;
        var valid = new List<string>();
        foreach (var entry in configuredGroups.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsSid(entry) || entry.Contains('\\')) valid.Add(entry);
            else _logger.LogWarning("Web:AdminGroups: „{Entry}“ wird ignoriert. Bitte als DOMÄNE\\Gruppe oder als SID angeben.", entry);
        }
        ConfiguredGroups = valid;
    }

    public static string LocalGroup => $@"{Environment.MachineName}\{WebSecurity.AdminGroupName}";

    /// <summary>Freigegebene Gruppen aus Web:AdminGroups (gültige Einträge).</summary>
    public IReadOnlyList<string> ConfiguredGroups { get; }

    /// <summary>Alle Gruppen mit Zugriff, wie sie die Oberfläche anzeigt.</summary>
    public IReadOnlyList<string> AllGroups => [LocalGroup, .. ConfiguredGroups];

    public bool IsRelayAdmin(ClaimsPrincipal user)
    {
        if (user.Identity is not WindowsIdentity wi || !wi.IsAuthenticated || wi.Groups is null) return false;
        // Groups enthält nur aktive Gruppen, keine „nur zum Ablehnen“ (also keine Administratoren ohne Erhöhung).
        return IsRelayAdmin(wi.Groups.Select(g => g.Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Entscheidung anhand der aktiven Gruppen-SIDs eines Benutzers. Eigene Methode, damit Tests sie unabhängig davon prüfen
    /// können, unter welchem Konto (und ob erhöht) sie laufen.
    /// </summary>
    internal bool IsRelayAdmin(IReadOnlySet<string> activeGroupSids)
    {
        if (activeGroupSids.Contains(AdministratorsSid)) return true;
        return AllGroups.Select(Sid).Any(sid => sid is not null && activeGroupSids.Contains(sid));
    }

    /// <summary>Ist der Benutzer Administrator, aber ohne Erhöhung (Benutzerkontensteuerung)? Für einen verständlichen Hinweis.</summary>
    public static bool IsUnelevatedAdministrator(ClaimsPrincipal user) =>
        user.Claims.Any(c => c.Type == ClaimTypes.DenyOnlySid && c.Value == AdministratorsSid);

    /// <summary>Schreibt beim Start ins Protokoll, welche Gruppen gelten.</summary>
    public void LogConfiguration()
    {
        foreach (var g in ConfiguredGroups)
        {
            var sid = Sid(g);
            if (sid is null) continue;
            if (IsBroad(sid))
                _logger.LogWarning("Verwaltung freigegeben für {Group} ({Sid}). Das sind praktisch alle Benutzer, bitte eine eigene Gruppe verwenden.", g, sid);
            else
                _logger.LogInformation("Verwaltung freigegeben für {Group} ({Sid}).", g, sid);
        }
    }

    /// <summary>Einträge unter Web:AdminGroups, die praktisch jeden Benutzer umfassen (Jeder, Domänen-Benutzer …).</summary>
    public IReadOnlyList<string> BroadGroups => ConfiguredGroups.Where(g => Sid(g) is { } sid && IsBroad(sid)).ToList();

    internal static bool IsBroad(string sid) =>
        sid is "S-1-1-0" or "S-1-5-7" or "S-1-5-11" or "S-1-5-4" or "S-1-5-32-545" or "S-1-5-32-546"
        || sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) && (sid.EndsWith("-513") || sid.EndsWith("-514") || sid.EndsWith("-515"));

    internal string? Sid(string entry)
    {
        if (IsSid(entry)) return new SecurityIdentifier(entry).Value;
        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(entry, out var c) && now - c.At < (c.Sid is null ? RetryAfter : ResolvedFor)) return c.Sid;
        var sid = _resolve(entry);
        if (sid is null && c.Sid is not null) sid = c.Sid; // Domäne gerade nicht erreichbar: letzten bekannten Wert behalten
        _cache[entry] = (sid, now);
        if (sid is null && entry != LocalGroup && _warned.TryAdd(entry, 0))
            _logger.LogWarning("Web:AdminGroups: Die Gruppe „{Group}“ ist nicht auffindbar. Bitte den Namen prüfen.", entry);
        return sid;
    }

    private static bool IsSid(string entry)
    {
        if (!entry.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return false;
        try { _ = new SecurityIdentifier(entry); return true; }
        catch (ArgumentException) { return false; }
    }

    private static string? ResolveAccount(string name)
    {
        try { return ((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value; }
        catch (IdentityNotMappedException) { return null; }
        catch (SystemException) { return null; }
    }
}
