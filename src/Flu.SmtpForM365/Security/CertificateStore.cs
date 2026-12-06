using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Flu.SmtpForM365.Security;

public sealed record CertificateInfo(
    string Thumbprint,
    string Subject,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    bool HasPrivateKey,
    bool? PrivateKeyExportable,
    string? Problem,
    string Store = "");

/// <summary>
/// Zugriff auf Anmeldezertifikate. Gesucht wird in LocalMachine\My (vom Installationsskript angelegt)
/// und im eigenen Speicher des Dienstkontos, CurrentUser\My (vom Einrichtungsassistenten angelegt).
/// </summary>
public static class CertificateStore
{
    private static readonly StoreLocation[] Locations = [StoreLocation.LocalMachine, StoreLocation.CurrentUser];

    public const string StoreDescription = "Zertifikatspeicher (LocalMachine\\My oder Speicher des Dienstkontos)";

    public static X509Certificate2? FindWithPrivateKey(string thumbprint) => Find(thumbprint, requirePrivateKey: true).Cert;

    public static (X509Certificate2? Cert, StoreLocation Location) Find(string thumbprint, bool requirePrivateKey)
    {
        if (string.IsNullOrWhiteSpace(thumbprint)) return (null, default);
        foreach (var location in Locations)
        {
            using var store = new X509Store(StoreName.My, location);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
            catch (CryptographicException) { continue; }
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            var cert = found.OfType<X509Certificate2>().FirstOrDefault(c => !requirePrivateKey || c.HasPrivateKey);
            foreach (var c in found.OfType<X509Certificate2>().Where(c => !ReferenceEquals(c, cert))) c.Dispose();
            if (cert is not null) return (cert, location);
        }
        return (null, default);
    }

    public static CertificateInfo Describe(string thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
            return new CertificateInfo("", "", default, default, false, null, "Kein Zertifikat konfiguriert.");
        try
        {
            var (cert, location) = Find(thumbprint, requirePrivateKey: false);
            if (cert is null)
                return new CertificateInfo(thumbprint, "", default, default, false, null, $"Zertifikat nicht im {StoreDescription} gefunden.");

            using (cert)
            {
                bool? exportable = null;
                string? problem = null;
                if (cert.HasPrivateKey)
                {
                    try
                    {
                        using var key = cert.GetRSAPrivateKey();
                        if (key is RSACng cng)
                            exportable = (cng.Key.ExportPolicy & (CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport)) != 0;
                    }
                    catch (CryptographicException ex)
                    {
                        problem = "Kein Zugriff auf den privaten Schlüssel: " + ex.Message;
                    }
                }
                else problem = "Zum Zertifikat fehlt der private Schlüssel.";

                var now = DateTimeOffset.Now;
                if (problem is null && cert.NotAfter < now) problem = "Zertifikat ist abgelaufen.";
                if (problem is null && cert.NotBefore > now) problem = "Zertifikat ist noch nicht gültig.";

                var storeName = location == StoreLocation.LocalMachine ? "LocalMachine\\My" : "Dienstkonto";
                return new CertificateInfo(cert.Thumbprint, cert.Subject, cert.NotBefore, cert.NotAfter, cert.HasPrivateKey, exportable, problem, storeName);
            }
        }
        catch (Exception ex)
        {
            return new CertificateInfo(thumbprint, "", default, default, false, null, ex.Message);
        }
    }
}

/// <summary>Erzeugt und entfernt Anmeldezertifikate für den Einrichtungsassistenten.</summary>
public interface ISetupCertificates
{
    /// <summary>Vorhandenes Zertifikat mit privatem Schlüssel, oder null.</summary>
    X509Certificate2? Find(string thumbprint);

    /// <summary>Neues selbstsigniertes Zertifikat mit nicht exportierbarem Schlüssel.</summary>
    X509Certificate2 Create(string subject, DateTimeOffset notAfter);

    /// <summary>Entfernt ein vom Assistenten angelegtes Zertifikat samt Schlüssel. False, wenn es nicht dort liegt.</summary>
    bool Remove(string thumbprint);
}

/// <summary>
/// Legt das Zertifikat im Speicher CurrentUser\My des Dienstkontos (NT SERVICE\FluSmtpForM365) ab.
/// Der Schlüssel ist ein CNG-Schlüssel ohne Exportrecht im Profil des Dienstkontos:
/// Andere Benutzer des Servers kommen nicht heran, auch nicht über die Verwaltung.
/// </summary>
public sealed class WindowsSetupCertificates : ISetupCertificates
{
    public X509Certificate2? Find(string thumbprint) => CertificateStore.FindWithPrivateKey(thumbprint);

    public X509Certificate2 Create(string subject, DateTimeOffset notAfter)
    {
        var parameters = new CngKeyCreationParameters
        {
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing,
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey,
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None));

        using var key = CngKey.Create(CngAlgorithm.Rsa, "FluSmtpForM365-" + Guid.NewGuid().ToString("N"), parameters);
        using var rsa = new RSACng(key);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10), notAfter);
        cert.FriendlyName = "Fluctus SMTP for Microsoft 365 – Anmeldezertifikat";

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(cert);

        // Aus dem Speicher neu laden, damit die Verknüpfung zum gespeicherten Schlüssel sicher besteht.
        var stored = CertificateStore.FindWithPrivateKey(cert.Thumbprint)
                     ?? throw new CryptographicException("Das neue Zertifikat wurde nicht im Speicher des Dienstkontos gefunden.");
        cert.Dispose();
        return stored;
    }

    public bool Remove(string thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint)) return false;
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        var removed = false;
        foreach (var cert in found.OfType<X509Certificate2>())
        {
            using (cert)
            {
                try
                {
                    if (cert.HasPrivateKey && cert.GetRSAPrivateKey() is RSACng { Key: { IsEphemeral: false } k }) k.Delete();
                }
                catch (CryptographicException) { /* Schlüssel schon weg */ }
                store.Remove(cert);
                removed = true;
            }
        }
        return removed;
    }
}
