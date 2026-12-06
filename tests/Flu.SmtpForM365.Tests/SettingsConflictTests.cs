using Flu.SmtpForM365.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flu.SmtpForM365.Tests;

/// <summary>
/// Ein Formular, das vor dem Assistenten geladen wurde, darf dessen Verbindung beim Speichern nicht überschreiben.
/// </summary>
public class SettingsConflictTests
{
    [Fact]
    public void StaleFormDoesNotOverwriteWizardConnection()
    {
        var paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-conflict-").FullName);
        try
        {
            var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            var (form, formRevision) = store.Snapshot();   // Einstellungen geöffnet, noch nicht verbunden

            // Der Assistent trägt die Verbindung ein.
            Assert.Empty(store.Save(store.Current with
            {
                Graph = store.Current.Graph with
                {
                    TenantId = "c1b6d5ed-0000-0000-0000-000000000001",
                    ClientId = "50cede31-0000-0000-0000-000000000002",
                    CertificateThumbprint = new string('A', 40),
                },
            }));
            Assert.NotEqual(formRevision, store.Revision);

            // Das alte Formular wird gespeichert: abgelehnt, Verbindung bleibt.
            var errors = store.Save(form with { Delivery = form.Delivery with { AllowedSenders = ["@firma.de"] } }, formRevision, out var conflict);
            Assert.True(conflict);
            Assert.Equal(SettingsStore.ConflictMessage, Assert.Single(errors));
            Assert.True(store.Current.Graph.IsConfigured);
            Assert.Empty(store.Current.Delivery.AllowedSenders);

            // Mit dem neuen Stand klappt es.
            var (fresh, freshRevision) = store.Snapshot();
            Assert.Empty(store.Save(fresh with { Delivery = fresh.Delivery with { AllowedSenders = ["@firma.de"] } }, freshRevision, out conflict));
            Assert.False(conflict);
            Assert.True(store.Current.Graph.IsConfigured);
            Assert.Equal(["@firma.de"], store.Current.Delivery.AllowedSenders);

            // Nach einem Neustart passt die Kennung zum gespeicherten Stand.
            Assert.Equal(store.Revision, new SettingsStore(paths, NullLogger<SettingsStore>.Instance).Revision);
        }
        finally { Directory.Delete(paths.DataDirectory, true); }
    }
}
