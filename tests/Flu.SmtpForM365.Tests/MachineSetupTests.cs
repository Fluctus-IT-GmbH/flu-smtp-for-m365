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
            MachineSetup.SecureDirectory(dir, me);

            var acl = new DirectoryInfo(dir).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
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
