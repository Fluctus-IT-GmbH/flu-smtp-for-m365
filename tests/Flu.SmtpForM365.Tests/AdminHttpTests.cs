using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Logging;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using Flu.SmtpForM365.Setup;
using Flu.SmtpForM365.Smtp;
using Flu.SmtpForM365.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Flu.SmtpForM365.Tests;

/// <summary>Gruppenlogik der Verwaltung, unabhängig davon, unter welchem Konto die Tests laufen.</summary>
public class AdminGroupDecisionTests
{
    private const string RelayAdmins = "S-1-5-21-1-2-3-1105";
    private const string LocalGroupSid = "S-1-5-21-9-9-9-1001";

    private static AdminAccess Create(params string[] groups) =>
        new(groups, NullLogger<AdminAccess>.Instance, name => name == @"FIRMA\Relay-Admins" ? RelayAdmins : name == AdminAccess.LocalGroup ? LocalGroupSid : null);

    private static HashSet<string> Token(params string[] sids) => new(sids, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ElevatedAdministratorHasAccess() =>
        Assert.True(Create().IsRelayAdmin(Token("S-1-5-11", "S-1-5-32-544")));

    [Fact]
    public void MemberOfConfiguredGroupHasAccess() =>
        Assert.True(Create(@"FIRMA\Relay-Admins").IsRelayAdmin(Token("S-1-5-11", RelayAdmins)));

    [Fact]
    public void MemberOfLocalGroupHasAccess() =>
        Assert.True(Create().IsRelayAdmin(Token("S-1-5-11", LocalGroupSid)));

    [Fact]
    public void OrdinaryUserHasNoAccess() =>
        Assert.False(Create(@"FIRMA\Relay-Admins").IsRelayAdmin(Token("S-1-5-11", "S-1-5-32-545", "S-1-5-21-1-2-3-513")));

    [Fact]
    public void UnresolvableGroupGrantsNothing() =>
        Assert.False(Create(@"FIRMA\Gibts-nicht").IsRelayAdmin(Token("S-1-5-11")));
}

/// <summary>
/// Die Verwaltung über HTTP: Host-Prüfung, Schutz ändernder Anfragen, Anmeldung und Rechte, Statuscodes.
/// Startet die echte Pipeline (Wächter, Richtlinie, Endpunkte) auf einem freien Loopback-Port; nur die
/// Windows-Anmeldung ist durch eine Test-Anmeldung ersetzt.
/// </summary>
public sealed class AdminHttpTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private AppPaths _paths = null!;
    private HttpClient _client = null!;
    private MailQueue Queue => _app.Services.GetRequiredService<MailQueue>();

    public async Task InitializeAsync()
    {
        _paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-http-").FullName);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));

        builder.Services.AddAuthentication(TestAuth.Scheme).AddScheme<AuthenticationSchemeOptions, TestAuth>(TestAuth.Scheme, null);
        builder.Services.AddRelayAuthorization();

        var graph = new FakeGraphHandler();
        builder.Services.AddSingleton(_paths);
        // S-1-5-11 steht im Token jedes angemeldeten Windows-Benutzers: Die Test-Anmeldung „admin“ ist damit Relay-Admin.
        builder.Services.AddSingleton(new AdminAccess(["S-1-5-11"], NullLogger<AdminAccess>.Instance, _ => null));
        builder.Services.AddSingleton(new RelayLog(_paths.LogDirectory));
        builder.Services.AddSingleton<SettingsStore>();
        builder.Services.AddSingleton<MailQueue>();
        builder.Services.AddSingleton<RelayStats>();
        builder.Services.AddSingleton<ITokenProvider, FakeTokens>();
        builder.Services.AddSingleton(sp => new GraphMailClient(new HttpClient(graph), sp.GetRequiredService<ITokenProvider>(), sp.GetRequiredService<SettingsStore>()));
        builder.Services.AddSingleton<RelayDelivery>();
        builder.Services.AddSingleton<Notifier>();
        builder.Services.AddSingleton<SmtpHostedService>();
        builder.Services.AddSingleton(new SetupOptions { ClientId = FakeMicrosoft365.SetupClientId, ExchangeBaseUrl = "https://exo.test/", RedirectUri = "http://localhost:9025/setup/callback" });
        builder.Services.AddSingleton<ISetupCertificates, FakeCertificates>();
        builder.Services.AddSingleton(sp => new SetupService(sp.GetRequiredService<SetupOptions>(), sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<ISetupCertificates>(), sp.GetRequiredService<ITokenProvider>(), new HttpClient(new FakeMicrosoft365()), NullLogger<SetupService>.Instance));
        builder.Services.AddSingleton<QueueWorker>();   // nicht gestartet: Mails bleiben in der Warteschlange

        _app = builder.Build();
        _app.UseRelayRequestGuards();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapAdminApi(requireAuth: true);
        await _app.StartAsync();

        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        // 127.0.0.1 statt localhost: Sonst versucht Windows zuerst IPv6 und wartet jedes Mal rund 2 Sekunden.
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_paths.DataDirectory, true); } catch { /* egal */ }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? user = "admin", bool guard = true)
    {
        var req = new HttpRequestMessage(method, path);
        if (user is not null) req.Headers.Add(TestAuth.Header, user);
        if (guard && method != HttpMethod.Get) req.Headers.Add(WebSecurity.RequestHeader, "1");
        return req;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? user = "admin", bool guard = true) =>
        _client.SendAsync(Request(method, path, user, guard));

    private Task<QueueEntry> EnqueueAsync() => Queue.EnqueueAsync(
        Encoding.ASCII.GetBytes("From: scanner@firma.de\r\nTo: anna@firma.de\r\nSubject: Test\r\n\r\nHallo"),
        new QueueEntry { ReceivedAt = DateTimeOffset.UtcNow, EnvelopeFrom = "scanner@firma.de", Recipients = ["anna@firma.de"] }, default);

    [Fact]
    public async Task ForeignHostIsRejected()
    {
        var req = Request(HttpMethod.Get, "/api/status");
        req.Headers.Host = "relay.example";
        var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("/api/status")]
    [InlineData("/api/settings")]
    [InlineData("/api/queue")]
    [InlineData("/api/access")]
    [InlineData("/setup/callback?state=x&code=y")]
    public async Task WithoutSignInEverythingIsClosed(string path) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, path, user: null)).StatusCode);

    [Theory]
    [InlineData("/api/status")]
    [InlineData("/api/settings")]
    [InlineData("/api/queue")]
    [InlineData("/setup/callback?state=x&code=y")]
    public async Task SignedInNonAdminIsForbidden(string path) =>
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, path, user: "user")).StatusCode);

    [Fact]
    public async Task NonAdminMayAskWhyAccessIsDenied()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/access", user: "user");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        Assert.False(json["isAdmin"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AdminSeesStatus()
    {
        var res = await SendAsync(HttpMethod.Get, "/api/status");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        Assert.NotEmpty(json["checks"]!.AsArray());
    }

    [Fact]
    public async Task ChangingRequestsNeedTheRelayHeader()
    {
        var entry = await EnqueueAsync();
        var res = await SendAsync(HttpMethod.Delete, $"/api/queue/{entry.Id}", guard: false);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Single(Queue.Snapshot());
    }

    [Fact]
    public async Task ChangingRequestsFromForeignOriginAreRejected()
    {
        var entry = await EnqueueAsync();
        var req = Request(HttpMethod.Delete, $"/api/queue/{entry.Id}");
        req.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(req)).StatusCode);
        Assert.Single(Queue.Snapshot());
    }

    [Fact]
    public async Task QueueActionsReportNotFoundBusyAndDone()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/api/queue/gibtsnicht/retry")).StatusCode);

        var entry = await EnqueueAsync();
        Assert.Single(Queue.ClaimDue(DateTimeOffset.UtcNow.AddSeconds(1), 1));
        var busy = await SendAsync(HttpMethod.Delete, $"/api/queue/{entry.Id}");
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Contains("gerade zugestellt", await busy.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/queue/{entry.Id}/retry")).StatusCode);

        Queue.EndDelivery(entry.Id);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Delete, $"/api/queue/{entry.Id}")).StatusCode);
        Assert.Empty(Queue.Snapshot());
    }

    [Fact]
    public async Task SettingsNeedTheRevisionTheFormRead()
    {
        var get = await SendAsync(HttpMethod.Get, "/api/settings");
        var etag = get.Headers.ETag!.Tag;
        var body = await get.Content.ReadAsStringAsync();

        var withoutRevision = Request(HttpMethod.Put, "/api/settings");
        withoutRevision.Content = new StringContent(body, Encoding.UTF8, "application/json");
        Assert.Equal((HttpStatusCode)428, (await _client.SendAsync(withoutRevision)).StatusCode);

        var stale = Request(HttpMethod.Put, "/api/settings");
        stale.Headers.TryAddWithoutValidation("If-Match", "\"alt\"");
        stale.Content = new StringContent(body, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Conflict, (await _client.SendAsync(stale)).StatusCode);

        var current = Request(HttpMethod.Put, "/api/settings");
        current.Headers.TryAddWithoutValidation("If-Match", etag);
        current.Content = new StringContent(body, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(current)).StatusCode);
    }

    /// <summary>
    /// Test-Anmeldung: „admin“ ist das Windows-Konto, unter dem der Test läuft (über S-1-5-11 freigegeben),
    /// „user“ ein angemeldeter Benutzer ohne Windows-Gruppen. Ohne Kopfzeile: nicht angemeldet.
    /// </summary>
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public new const string Scheme = "Test";
        public const string Header = "X-Test-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            ClaimsPrincipal? principal = Request.Headers[Header].ToString() switch
            {
                "admin" => new WindowsPrincipal(WindowsIdentity.GetCurrent()),
                "user" => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, @"FIRMA\benutzer")], Scheme)),
                _ => null,
            };
            return Task.FromResult(principal is null ? AuthenticateResult.NoResult() : AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme)));
        }
    }
}
