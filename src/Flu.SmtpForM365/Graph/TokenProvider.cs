using System.Security.Cryptography.X509Certificates;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Security;
using Microsoft.Identity.Client;

namespace Flu.SmtpForM365.Graph;

public interface ITokenProvider
{
    Task<string> GetTokenAsync(CancellationToken ct);
}

/// <summary>
/// Holt App-Token per Zertifikat (Client Credentials). Es gibt kein Client-Secret:
/// Der private Schlüssel bleibt im Windows-Zertifikatspeicher und ist nur für den Dienst lesbar.
/// </summary>
public sealed class CertificateTokenProvider : ITokenProvider, IDisposable
{
    private readonly SettingsStore _settings;
    private readonly ILogger<CertificateTokenProvider> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConfidentialClientApplication? _app;
    private X509Certificate2? _cert;
    private GraphSettings? _builtFor;

    public CertificateTokenProvider(SettingsStore settings, ILogger<CertificateTokenProvider> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var app = await GetAppAsync(ct);
        var scope = new Uri(new Uri(_settings.Current.Graph.GraphBaseUrl), "/.default").ToString();
        var result = await app.AcquireTokenForClient([scope]).ExecuteAsync(ct);
        return result.AccessToken;
    }

    private async Task<IConfidentialClientApplication> GetAppAsync(CancellationToken ct)
    {
        var g = _settings.Current.Graph;
        if (_app is not null && _builtFor == g) return _app;

        await _lock.WaitAsync(ct);
        try
        {
            if (_app is not null && _builtFor == g) return _app;
            if (!g.IsConfigured)
                throw new GraphConfigurationException("Die Verbindung zu Microsoft 365 ist nicht eingerichtet (Mandant, Anwendung, Zertifikat).");

            var cert = CertificateStore.FindWithPrivateKey(g.CertificateThumbprint)
                       ?? throw new GraphConfigurationException($"Anmeldezertifikat {g.CertificateThumbprint} nicht im {CertificateStore.StoreDescription} gefunden oder privater Schlüssel nicht lesbar.");

            var authority = new Uri(new Uri(g.AuthorityHost), g.TenantId).ToString();
            _app = ConfidentialClientApplicationBuilder.Create(g.ClientId)
                .WithAuthority(authority)
                .WithCertificate(cert, sendX5C: false)
                .Build();
            _cert?.Dispose();
            _cert = cert;
            _builtFor = g;
            _logger.LogInformation("Anmeldung an Microsoft 365 vorbereitet: Mandant {Tenant}, Anwendung {Client}, Zertifikat {Thumbprint}.",
                g.TenantId, g.ClientId, cert.Thumbprint);
            return _app;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose()
    {
        _cert?.Dispose();
        _lock.Dispose();
    }
}

public sealed class GraphConfigurationException(string message) : Exception(message);
