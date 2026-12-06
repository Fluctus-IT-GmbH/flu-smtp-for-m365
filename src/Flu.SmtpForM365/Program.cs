using System.Net;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Installation;
using Flu.SmtpForM365.Logging;
using Flu.SmtpForM365.Mail;
using Flu.SmtpForM365.Queue;
using Flu.SmtpForM365.Security;
using Flu.SmtpForM365.Setup;
using Flu.SmtpForM365.Smtp;
using Flu.SmtpForM365.Web;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.Extensions.Hosting.WindowsServices;

// Vom MSI-Installer aufgerufen: Datenverzeichnis absichern, Gruppe, Ereignisquelle, Firewall-Regel.
if (MachineSetup.TryRun(args, out var setupExitCode))
{
    Environment.ExitCode = setupExitCode;
    return;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// Eigene Startparameter (Web-Port, Client-ID der Einrichtungs-App) überstehen so jedes Update.
builder.Configuration.AddJsonFile(Path.Combine(AppPaths.DefaultDataDirectory, "appsettings.local.json"), optional: true, reloadOnChange: false);

builder.Host.UseWindowsService(o => o.ServiceName = "FluSmtpForM365");

var dataDir = builder.Configuration["DataDirectory"] is { Length: > 0 } d
    ? Environment.ExpandEnvironmentVariables(d)
    : AppPaths.DefaultDataDirectory;
var paths = new AppPaths(dataDir);
var relayLog = new RelayLog(paths.LogDirectory);

builder.Logging.ClearProviders();
builder.Logging.AddProvider(relayLog);
if (WindowsServiceHelpers.IsWindowsService())
    builder.Logging.AddEventLog(o => { o.SourceName = "FluSmtpForM365"; o.LogName = "Application"; })
        .AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(level => level >= LogLevel.Warning);
else
    builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

// Verwaltung nur über Loopback erreichbar.
var webPort = builder.Configuration.GetValue("Web:Port", 9025);
builder.WebHost.ConfigureKestrel(k =>
{
    k.Listen(IPAddress.Loopback, webPort);
    k.Listen(IPAddress.IPv6Loopback, webPort);
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 1024 * 1024;
});

// Anmeldung abschalten geht nur in einem Debug-Build: Ein ausgeliefertes Paket ignoriert die Einstellung.
var disableAuth = false;
#if DEBUG
disableAuth = builder.Environment.IsDevelopment() && builder.Configuration.GetValue("Web:DisableAuthentication", false);
#endif
if (!disableAuth)
{
    builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
    builder.Services.AddRelayAuthorization();
}

builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<AdminAccess>();
builder.Services.AddSingleton(relayLog);
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<MailQueue>();
builder.Services.AddSingleton<RelayStats>();
builder.Services.AddSingleton<ITokenProvider, CertificateTokenProvider>();
builder.Services.AddSingleton(sp => new GraphMailClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromMinutes(10) },
    sp.GetRequiredService<ITokenProvider>(),
    sp.GetRequiredService<SettingsStore>()));
builder.Services.AddSingleton<RelayDelivery>();
builder.Services.AddSingleton<Notifier>();
builder.Services.AddSingleton<SmtpHostedService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SmtpHostedService>());
builder.Services.AddSingleton(new SetupOptions
{
    ClientId = builder.Configuration["Setup:ClientId"] ?? "",
    ExchangeBaseUrl = builder.Configuration["Setup:ExchangeBaseUrl"] is { Length: > 0 } exo ? exo : "https://outlook.office365.com/",
    RedirectUri = $"http://localhost:{webPort}/setup/callback",
});
builder.Services.AddSingleton<ISetupCertificates, WindowsSetupCertificates>();
builder.Services.AddSingleton(sp => new SetupService(
    sp.GetRequiredService<SetupOptions>(),
    sp.GetRequiredService<SettingsStore>(),
    sp.GetRequiredService<ISetupCertificates>(),
    sp.GetRequiredService<ITokenProvider>(),
    new HttpClient { Timeout = TimeSpan.FromMinutes(2) },
    sp.GetRequiredService<ILogger<SetupService>>()));
builder.Services.AddSingleton<QueueWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<QueueWorker>());

var app = builder.Build();

app.UseRelayRequestGuards();
app.UseDefaultFiles();
// Nach einem Update sofort die neue Oberfläche laden: Der Browser fragt jedes Mal nach (ETag), statt alte Dateien zu nutzen.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache" });
if (!disableAuth)
{
    app.UseAuthentication();
    app.UseAuthorization();
}
else
{
    app.Logger.LogWarning("Entwicklungsmodus: Die Anmeldung an der Verwaltung ist abgeschaltet.");
}
app.MapAdminApi(requireAuth: !disableAuth);
app.Services.GetRequiredService<AdminAccess>().LogConfiguration();

app.Logger.LogInformation("Fluctus SMTP for Microsoft 365 {Version} startet. Daten: {Dir}. Verwaltung: http://localhost:{Port}/",
    AdminApi.Version, paths.DataDirectory, webPort);

app.Run();

public partial class Program;
