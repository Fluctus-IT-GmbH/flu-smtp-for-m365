using System.Security.AccessControl;
using System.Security.Principal;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Installation;

namespace Flu.SmtpForM365.Security;

public enum CheckLevel { Ok, Warning, Error }

public sealed record SecurityCheck(string Title, CheckLevel Level, string Detail);

/// <summary>Prüft beim Abruf der Übersicht die wichtigsten Härtungsmaßnahmen.</summary>
public static class SecurityChecks
{
    private static readonly (string Sid, string Name)[] BroadPrincipals =
    [
        ("S-1-1-0", "Jeder"),
        ("S-1-5-11", "Authentifizierte Benutzer"),
        ("S-1-5-32-545", "Benutzer"),
        ("S-1-5-4", "Interaktiv"),
    ];

    public static IEnumerable<SecurityCheck> Run(AppPaths paths, RelaySettings settings, CertificateInfo graphCert,
        IReadOnlyList<string>? configProblems = null, int unreadableMails = 0, IReadOnlyList<string>? broadAdminGroups = null)
    {
        if (broadAdminGroups is { Count: > 0 })
            yield return new SecurityCheck("Verwaltung", CheckLevel.Error,
                $"Web:AdminGroups gibt die Verwaltung für „{string.Join("“, „", broadAdminGroups)}“ frei, also für praktisch alle Benutzer. " +
                "Bitte in appsettings.local.json im Datenverzeichnis eine eigene Gruppe für die Relay-Administratoren eintragen.");
        if (configProblems is { Count: > 0 })
            yield return new SecurityCheck("Konfiguration", CheckLevel.Error,
                string.Join(" ", configProblems) + " Ungültige Werte sind durch sichere ersetzt. Bitte unter „Einstellungen“ prüfen und speichern.");
        if (unreadableMails > 0)
            yield return new SecurityCheck("Warteschlange", CheckLevel.Error,
                $"{unreadableMails} Mails konnten beim Start nicht gelesen werden und werden nicht zugestellt. Sie liegen weiter im Ordner „queue“. " +
                "Nach einem Neustart des Dienstes liest das Relay sie erneut; das Protokoll nennt die betroffenen Dateien.");

        yield return CheckDataDirectory(paths.DataDirectory);

        if (!settings.Graph.IsConfigured)
            yield return new SecurityCheck("Microsoft 365", CheckLevel.Warning, "Die Verbindung zu Microsoft 365 ist noch nicht eingerichtet.");
        else if (graphCert.Problem is not null)
            yield return new SecurityCheck("Anmeldezertifikat", CheckLevel.Error, graphCert.Problem);
        else
        {
            var days = (graphCert.NotAfter - DateTimeOffset.Now).TotalDays;
            yield return days < settings.Notifications.CertificateWarningDays
                ? new SecurityCheck("Anmeldezertifikat", CheckLevel.Warning, $"Läuft in {Math.Floor(days)} Tagen ab ({graphCert.NotAfter:dd.MM.yyyy}). Bitte erneuern.")
                : new SecurityCheck("Anmeldezertifikat", CheckLevel.Ok, $"Gültig bis {graphCert.NotAfter:dd.MM.yyyy}.");
            yield return graphCert.PrivateKeyExportable switch
            {
                true => new SecurityCheck("Privater Schlüssel", CheckLevel.Warning, "Der Schlüssel ist exportierbar. Empfohlen: Zertifikat mit nicht exportierbarem Schlüssel neu erstellen."),
                false => new SecurityCheck("Privater Schlüssel", CheckLevel.Ok, "Nicht exportierbar, liegt im Windows-Zertifikatspeicher."),
                null => new SecurityCheck("Privater Schlüssel", CheckLevel.Ok, "Liegt im Windows-Zertifikatspeicher."),
            };
        }

        yield return settings.Smtp.AllowList.Count == 0
            ? new SecurityCheck("IP-Freigaben", CheckLevel.Warning, "Keine Freigaben eingetragen. Der Dienst nimmt keine Mails an.")
            : new SecurityCheck("IP-Freigaben", CheckLevel.Ok, $"{settings.Smtp.AllowList.Count} Einträge.");

        yield return (settings.Delivery.AllowedSenders.Count, settings.Graph.AllMailboxes) switch
        {
            (0, true) => new SecurityCheck("Absender", CheckLevel.Warning,
                "Exchange-RBAC gilt für alle Postfächer und es gibt keine Absenderregel: Freigegebene Geräte dürfen im Namen jedes Postfachs senden. Bitte erlaubte Absender eintragen."),
            (0, false) => new SecurityCheck("Absender", CheckLevel.Warning, "Keine Absenderregel. Freigegebene Geräte dürfen jede Adresse nutzen, die Exchange-RBAC zulässt."),
            (var n, true) => new SecurityCheck("Absender", CheckLevel.Ok, $"{n} erlaubte Absender oder Domains (Exchange-RBAC gilt für alle Postfächer)."),
            (var n, false) => new SecurityCheck("Absender", CheckLevel.Ok, $"{n} erlaubte Absender oder Domains."),
        };

        yield return new SecurityCheck("Updates", CheckLevel.Ok, "Kein automatischer Download. Updates werden als signiertes Paket manuell eingespielt.");
    }

    internal static SecurityCheck CheckDataDirectory(string dir)
    {
        try
        {
            var acl = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var owner = acl.GetOwner(typeof(SecurityIdentifier));
            if (!MachineSetup.IsTrustedOwner(owner, WindowsIdentity.GetCurrent().User))
                return new SecurityCheck("Datenverzeichnis", CheckLevel.Error,
                    $"{dir} gehört „{Describe(owner)}“. Als Besitzer kann sich dieses Konto jederzeit Zugriff auf die Mails geben. " +
                    "Bitte die Installation reparieren (Apps → Installierte Apps → Ändern); sie überträgt den Besitz auf die Administratoren.");
            var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var broad = new List<string>();
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                var sid = rule.IdentityReference.Value;
                var match = BroadPrincipals.FirstOrDefault(p => p.Sid == sid);
                if (match.Sid is null) continue;
                if ((rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.CreateFiles)) != 0)
                    broad.Add(match.Name);
            }
            return broad.Count == 0
                ? new SecurityCheck("Datenverzeichnis", CheckLevel.Ok, $"Nur Dienst und Administratoren haben Zugriff auf {dir}.")
                : new SecurityCheck("Datenverzeichnis", CheckLevel.Error,
                    $"„{string.Join("“, „", broad.Distinct())}“ hat Zugriff auf {dir}. Dort liegen Mails in der Warteschlange. " +
                    "Bitte die Installation reparieren (Apps → Installierte Apps → Ändern) oder die Rechte auf SYSTEM, Administratoren und den Dienst beschränken.");
        }
        catch (Exception ex)
        {
            return new SecurityCheck("Datenverzeichnis", CheckLevel.Warning, "Rechte konnten nicht geprüft werden: " + ex.Message);
        }
    }

    private static string Describe(IdentityReference? id)
    {
        try { return id?.Translate(typeof(NTAccount)).Value ?? "unbekannt"; }
        catch (Exception) { return id?.Value ?? "unbekannt"; }
    }
}
