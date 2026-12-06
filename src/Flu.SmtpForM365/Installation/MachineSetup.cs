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
            SecureDirectory(dataDir, serviceSid);
            log.WriteLine($"Datenverzeichnis {dataDir} auf SYSTEM, Administratoren und den Dienst beschränkt.");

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

    /// <summary>Vollzugriff für SYSTEM und Administratoren, Ändern für den Dienst, keine Vererbung von oben.</summary>
    internal static void SecureDirectory(string path, SecurityIdentifier serviceSid)
    {
        var dir = Directory.CreateDirectory(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(serviceSid,
            FileSystemRights.Modify | FileSystemRights.Synchronize, inherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);

        // Bereits vorhandene Dateien und Ordner erben nur die neuen Rechte.
        foreach (var entry in dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if (entry is DirectoryInfo d)
            {
                var s = new DirectorySecurity();
                s.SetAccessRuleProtection(false, false);
                d.SetAccessControl(s);
            }
            else if (entry is FileInfo f)
            {
                var s = new FileSecurity();
                s.SetAccessRuleProtection(false, false);
                f.SetAccessControl(s);
            }
        }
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
