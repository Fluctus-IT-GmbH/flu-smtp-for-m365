using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Authorization;

namespace Flu.SmtpForM365.Web;

/// <summary>
/// Schutz der Verwaltungsoberfläche:
/// - nur über localhost erreichbar (Kestrel bindet nur an Loopback, zusätzlich Host-Prüfung gegen DNS-Rebinding),
/// - Windows-Anmeldung, nur lokale Administratoren oder die Gruppe „Fluctus SMTP for Microsoft 365 Admins“,
/// - ändernde Anfragen brauchen eine eigene Kopfzeile und passende Herkunft (Schutz vor CSRF).
/// </summary>
public static class WebSecurity
{
    public const string AdminPolicy = "RelayAdmin";
    public const string AdminGroupName = "Fluctus SMTP for Microsoft 365 Admins";
    public const string RequestHeader = "X-Relay-Request";
    private const string AdministratorsSid = "S-1-5-32-544";

    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]", "::1" };

    public static void AddRelayAuthorization(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, p => p.RequireAuthenticatedUser().RequireAssertion(ctx => IsRelayAdmin(ctx.User)));
    }

    public static bool IsRelayAdmin(ClaimsPrincipal user)
    {
        if (user.Identity is not WindowsIdentity wi || !wi.IsAuthenticated || wi.Groups is null) return false;
        var sids = wi.Groups.Select(g => g.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sids.Contains(AdministratorsSid)) return true;
        var group = ResolveGroupSid(AdminGroupName);
        return group is not null && sids.Contains(group);
    }

    private static string? ResolveGroupSid(string name)
    {
        try { return ((SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier))).Value; }
        catch (IdentityNotMappedException) { return null; }
        catch (SystemException) { return null; }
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
