using System.Security.AccessControl;
using System.Security.Principal;
using Flu.SmtpForM365.Installation;
using Flu.SmtpForM365.Security;

namespace Flu.SmtpForM365.Tests;

public class MachineSetupTests
{
    [Fact]
    public void SecureDirectory_LimitsAccessToSystemAdminsAndService()
    {
        // Der aktuelle Benutzer spielt das Dienstkonto, damit der Test den Ordner danach noch lesen und löschen kann.
        var me = WindowsIdentity.GetCurrent().User!;
        var dir = Path.Combine(Path.GetTempPath(), "flu-acl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "queue"));
        File.WriteAllText(Path.Combine(dir, "queue", "a.eml"), "x");
        try
        {
            // Besitzer Administratoren geht nur mit erhöhten Rechten; der Test setzt sich selbst als Besitzer ein.
            var foreign = MachineSetup.SecureDirectory(dir, me, owner: me);
            Assert.Empty(foreign);

            var acl = new DirectoryInfo(dir).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            Assert.Equal(me, acl.GetOwner(typeof(SecurityIdentifier)));
            Assert.Equal(me, new FileInfo(Path.Combine(dir, "queue", "a.eml")).GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            Assert.Equal(
                new[] { "S-1-5-18", "S-1-5-32-544", me.Value }.Order(),
                rules.Select(r => r.IdentityReference.Value).Order());
            Assert.All(rules, r => Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, r.InheritanceFlags));

            // Vorhandene Dateien erben nur noch die neuen Rechte.
            var fileRules = new FileInfo(Path.Combine(dir, "queue", "a.eml")).GetAccessControl()
                .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            Assert.All(fileRules, r => Assert.True(r.IsInherited));
            Assert.DoesNotContain(fileRules, r => r.IdentityReference.Value is "S-1-5-32-545" or "S-1-5-11" or "S-1-1-0");

            Assert.Equal(CheckLevel.Ok, SecurityChecks.CheckDataDirectory(dir).Level);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OnlyAdministratorsSystemAndOwnAccountAreTrustedOwners()
    {
        Assert.True(MachineSetup.IsTrustedOwner(new SecurityIdentifier("S-1-5-32-544")));
        Assert.True(MachineSetup.IsTrustedOwner(new SecurityIdentifier("S-1-5-18")));
        Assert.False(MachineSetup.IsTrustedOwner(new SecurityIdentifier("S-1-5-21-1-2-3-1001")));
        Assert.True(MachineSetup.IsTrustedOwner(new SecurityIdentifier("S-1-5-21-1-2-3-1001"), new SecurityIdentifier("S-1-5-21-1-2-3-1001")));
        Assert.False(MachineSetup.IsTrustedOwner(null));
    }

    [Fact]
    public void ClaimParentLeavesSystemFoldersAlone()
    {
        Assert.Null(MachineSetup.ClaimParent(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));
        Assert.Null(MachineSetup.ClaimParent(Path.GetPathRoot(Environment.SystemDirectory)!));
    }

    [Theory]
    [InlineData("--install x")]
    [InlineData("--urls http://localhost")]
    [InlineData("")]
    public void TryRun_IgnoresNormalStartArguments(string commandLine)
    {
        var args = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.False(MachineSetup.TryRun(args, out _));
    }
}
