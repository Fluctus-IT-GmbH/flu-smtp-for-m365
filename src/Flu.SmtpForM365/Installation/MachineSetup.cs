using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Web;

namespace Flu.SmtpForM365.Installation;

/// <summary>
/// Einrichtungsschritte, die der MSI-Installer als SYSTEM aufruft (<c>--install</c> / <c>--uninstall</c>).
/// Dienst und Dateien legt der Installer selbst an; hier passiert alles, was Windows Installer nicht von Haus aus kann.
/// </summary>
public static class MachineSetup
{
    public const string ServiceName = "FluSmtpForM365";
    public const string ServiceAccount = @"NT SERVICE\" + ServiceName;
    public const string FirewallRuleName = "Fluctus SMTP for Microsoft 365 (SMTP)";
    private const string AdminGroupsArgument = "--admin-groups=";

    /// <summary>
    /// Führt den Befehl aus: <c>--install [--admin-groups=FIRMA\Gruppe;…]</c> oder <c>--uninstall</c>.
    /// Gibt bei anderen Argumenten false zurück (normaler Start).
    /// </summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        switch (args)
        {
            case ["--install"]: exitCode = Install(Console.Out, null); return true;
            case ["--install", var a] when a.StartsWith(AdminGroupsArgument, StringComparison.Ordinal):
                exitCode = Install(Console.Out, a[AdminGroupsArgument.Length..]); return true;
            case ["--uninstall"]: exitCode = Uninstall(Console.Out); return true;
            default: return false;
        }
    }

    /// <param name="adminGroups">MSI-Eigenschaft ADMINGROUPS: Gruppen durch Semikolon getrennt. Leer = unverändert lassen.</param>
    public static int Install(TextWriter log, string? adminGroups)
    {
        try
        {
            var serviceSid = (SecurityIdentifier)new NTAccount(ServiceAccount).Translate(typeof(SecurityIdentifier));
            var dataDir = AppPaths.DefaultDataDirectory;
            var parent = Path.GetDirectoryName(dataDir);
            if (parent is not null && ClaimParent(parent) is { } previousOwner)
                log.WriteLine($"Warnung: {parent} gehörte {previousOwner}. Besitz auf Administratoren übertragen, Rechte dieses Kontos entfernt.");
            var foreign = SecureDirectory(dataDir, serviceSid);
            log.WriteLine($"Datenverzeichnis {dataDir} auf SYSTEM, Administratoren und den Dienst beschränkt, Besitzer: Administratoren.");
            if (foreign.Count > 0)
                log.WriteLine($"Warnung: {foreign.Count} Einträge im Datenverzeichnis stammen nicht von einem Administrator, bitte prüfen: " +
                              string.Join(", ", foreign.Take(10)) + (foreign.Count > 10 ? ", …" : ""));

            Run(log, "sc.exe", $"config {ServiceName} start= delayed-auto");
            Run(log, "sc.exe", $"sidtype {ServiceName} unrestricted");
            Run(log, "sc.exe", $"failure {ServiceName} reset= 86400 actions= restart/60000/restart/60000/restart/300000");
            log.WriteLine("Dienst: verzögerter Start, eigene Dienst-SID, Neustart bei Absturz.");

            if (!EventLog.SourceExists(ServiceName))
            {
                EventLog.CreateEventSource(ServiceName, "Application");
                log.WriteLine("Ereignisquelle angelegt.");
            }

            var group = CreateLocalGroup(WebSecurity.AdminGroupName,
                "Darf die Verwaltung von Fluctus SMTP for Microsoft 365 öffnen (http://localhost:9025).");
            log.WriteLine(group ? "Lokale Gruppe angelegt." : "Lokale Gruppe vorhanden.");

            var groups = SplitGroups(adminGroups);
            if (groups.Count > 0)
            {
                WriteAdminGroups(Path.Combine(dataDir, "appsettings.local.json"), groups);
                log.WriteLine($"Verwaltung zusätzlich freigegeben für: {string.Join(", ", groups)}.");
            }

            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Flu.SmtpForM365.exe");
            // Regel für das Programm, nicht für einen Port: Der SMTP-Port lässt sich später in der Verwaltung ändern, und das
            // Dienstkonto darf keine Firewall-Regeln anpassen. Von außen lauscht der Dienst nur auf dem SMTP-Port, die
            // Verwaltung nur auf Loopback. Die Freigabe pro IP prüft das Relay selbst. Das Installationsskript legt dieselbe Regel an.
            Run(log, "netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"", ignoreExitCode: true);
            Run(log, "netsh.exe", $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow " +
                                  $"program=\"{exe}\" protocol=TCP profile=any enable=yes " +
                                  "description=\"Eingehende SMTP-Verbindungen der Geräte (Freigabe pro IP in der Verwaltung).\"");
            log.WriteLine("Firewall-Regel für eingehendes SMTP angelegt.");
            return 0;
        }
        catch (Exception ex)
        {
            log.WriteLine("Fehler: " + ex.Message);
            return 1;
        }
    }

    internal static List<string> SplitGroups(string? value) =>
        (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Trägt Web:AdminGroups in appsettings.local.json ein; andere Werte der Datei bleiben erhalten.</summary>
    internal static void WriteAdminGroups(string file, IReadOnlyList<string> groups)
    {
        foreach (var g in groups)
            if (!g.Contains('\\') && !g.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"ADMINGROUPS: „{g}“ bitte als DOMÄNE\\Gruppe oder als SID angeben.");

        var root = File.Exists(file)
            ? JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? new JsonObject()
            : new JsonObject();
        if (root["Web"] is not JsonObject web) root["Web"] = web = new JsonObject();
        web["AdminGroups"] = new JsonArray(groups.Select(g => (JsonNode)JsonValue.Create(g)!).ToArray());
        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Entfernt Gruppe, Ereignisquelle und Firewall-Regel. Konfiguration und Warteschlange bleiben.</summary>
    public static int Uninstall(TextWriter log)
    {
        var errors = 0;
        void Try(string what, Action action)
        {
            try { action(); log.WriteLine(what); }
            catch (Exception ex) { errors++; log.WriteLine($"{what} fehlgeschlagen: {ex.Message}"); }
        }
        Try("Firewall-Regel entfernt.", () => Run(log, "netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"", ignoreExitCode: true));
        Try("Lokale Gruppe entfernt.", () => DeleteLocalGroup(WebSecurity.AdminGroupName));
        Try("Ereignisquelle entfernt.", () => { if (EventLog.SourceExists(ServiceName)) EventLog.DeleteEventSource(ServiceName); });
        return errors == 0 ? 0 : 2;
    }

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    /// <summary>Besitzer, denen das Relay vertraut: SYSTEM, Administratoren, TrustedInstaller und das übergebene Konto.</summary>
    internal static bool IsTrustedOwner(IdentityReference? owner, SecurityIdentifier? self = null) =>
        owner is SecurityIdentifier sid && (sid == Administrators || sid == LocalSystem || sid == TrustedInstaller || sid == self);

    /// <summary>
    /// Vollzugriff für SYSTEM und Administratoren, Ändern für den Dienst, keine Vererbung von oben.
    /// Besitzer werden Administratoren: Wer den Ordner vorab angelegt hat, könnte sich als Besitzer sonst jederzeit
    /// wieder Zugriff geben. Gibt die Einträge zurück, die vorher einem anderen Konto gehörten.
    /// </summary>
    /// <param name="owner">Nur für Tests ohne erhöhte Rechte: anderer Besitzer als die Administratoren.</param>
    internal static List<string> SecureDirectory(string path, SecurityIdentifier serviceSid, SecurityIdentifier? owner = null)
    {
        owner ??= Administrators;
        var dir = Directory.CreateDirectory(path);
        var foreign = new List<string>();
        var dirOwner = OwnerOf(dir);
        if (!IsTrustedOwner(dirOwner, owner)) foreign.Add(dir.FullName);

        var security = new DirectorySecurity();
        if (dirOwner != owner) security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem,
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators,
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(serviceSid,
            FileSystemRights.Modify | FileSystemRights.Synchronize, inherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);

        // Bereits vorhandene Dateien und Ordner erben nur die neuen Rechte und gehören danach den Administratoren.
        // Dateien des Dienstes (Warteschlange, Protokolle) sind unverdächtig.
        foreach (var entry in dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var current = OwnerOf(entry);
            if (!IsTrustedOwner(current, serviceSid) && !IsTrustedOwner(current, owner)) foreign.Add(entry.FullName);
            FileSystemSecurity s = entry is DirectoryInfo ? new DirectorySecurity() : new FileSecurity();
            // Den Besitzer nur schreiben, wenn er sich ändert: Das braucht WRITE_OWNER, auch wenn er gleich bliebe.
            if (current != owner) s.SetOwner(owner);
            s.SetAccessRuleProtection(false, false);
            switch (entry)
            {
                case DirectoryInfo d: d.SetAccessControl((DirectorySecurity)s); break;
                case FileInfo f: f.SetAccessControl((FileSecurity)s); break;
            }
        }
        return foreign;
    }

    private static IdentityReference? OwnerOf(FileSystemInfo entry) => entry switch
    {
        DirectoryInfo d => d.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)),
        FileInfo f => f.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)),
        _ => null,
    };

    /// <summary>
    /// Übergeordneter Ordner (C:\ProgramData\Fluctus): Hat ihn ein normaler Benutzer angelegt, gehört er ihm, und er könnte
    /// das Datenverzeichnis umbenennen und durch ein eigenes ersetzen. Dann Besitz übernehmen und seine Rechte entfernen.
    /// Wurzeln und Systemordner wie C:\ProgramData bleiben unberührt. Gibt den bisherigen Besitzer zurück, wenn etwas geändert wurde.
    /// </summary>
    internal static string? ClaimParent(string parent, SecurityIdentifier? owner = null)
    {
        owner ??= Administrators;
        var info = new DirectoryInfo(parent);
        if (!info.Exists || info.Parent is null || IsSystemFolder(info.FullName)) return null;

        if (info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier previous
            || IsTrustedOwner(previous, owner)) return null;

        // Geerbte Regeln als eigene übernehmen, damit sich die Regel für den bisherigen Besitzer (CREATOR OWNER) entfernen lässt.
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        info.SetAccessControl(acl);
        acl = info.GetAccessControl(AccessControlSections.Access);
        acl.PurgeAccessRules(previous);
        acl.SetOwner(owner);
        info.SetAccessControl(acl);
        try { return previous.Translate(typeof(NTAccount)).Value; }
        catch (IdentityNotMappedException) { return previous.Value; }
    }

    private static bool IsSystemFolder(string path)
    {
        var p = Path.TrimEndingDirectorySeparator(path);
        var root = Path.GetPathRoot(p);
        if (root is not null && string.Equals(Path.TrimEndingDirectorySeparator(root), p, StringComparison.OrdinalIgnoreCase)) return true;
        return new[] { Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.Windows }
            .Any(f => string.Equals(Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(f)), p, StringComparison.OrdinalIgnoreCase));
    }

    private static void Run(TextWriter log, string file, string arguments, bool ignoreExitCode = false)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{file} konnte nicht gestartet werden.");
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !ignoreExitCode)
            throw new InvalidOperationException($"{file} {arguments.Split(' ')[0]} meldet {p.ExitCode}: {output.Trim()}");
    }

    // ------------------------------------------------------------------ lokale Gruppe (netapi32)

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOCALGROUP_INFO_1
    {
        public string lgrpi1_name;
        public string lgrpi1_comment;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAdd(string? server, int level, ref LOCALGROUP_INFO_1 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupDel(string? server, string groupName);

    private const int NERR_Success = 0, ERROR_ALIAS_EXISTS = 1379, NERR_GroupExists = 2223, NERR_GroupNotFound = 2220, ERROR_NO_SUCH_ALIAS = 1376;

    /// <summary>Legt die Gruppe an. Gibt false zurück, wenn es sie schon gibt.</summary>
    internal static bool CreateLocalGroup(string name, string comment)
    {
        var info = new LOCALGROUP_INFO_1 { lgrpi1_name = name, lgrpi1_comment = comment };
        var rc = NetLocalGroupAdd(null, 1, ref info, out _);
        return rc switch
        {
            NERR_Success => true,
            ERROR_ALIAS_EXISTS or NERR_GroupExists => false,
            _ => throw new InvalidOperationException($"Lokale Gruppe „{name}“ konnte nicht angelegt werden (Fehler {rc})."),
        };
    }

    internal static void DeleteLocalGroup(string name)
    {
        var rc = NetLocalGroupDel(null, name);
        if (rc is not (NERR_Success or NERR_GroupNotFound or ERROR_NO_SUCH_ALIAS))
            throw new InvalidOperationException($"Fehler {rc}");
    }
}
