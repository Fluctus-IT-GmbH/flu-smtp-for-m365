using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Installation;
using Flu.SmtpForM365.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flu.SmtpForM365.Tests;

public class AdminAccessTests
{
    private const string AuthenticatedUsers = "S-1-5-11"; // steht im Token jedes angemeldeten Benutzers

    private static AdminAccess Create(string[] groups, Func<string, string?>? resolve = null) =>
        new(groups, NullLogger<AdminAccess>.Instance, resolve ?? (_ => null));

    [Fact]
    public void ConfiguredGroupGrantsAccess()
    {
        var access = Create(["FIRMA\\Relay-Admins"], name => name == "FIRMA\\Relay-Admins" ? AuthenticatedUsers : null);
        Assert.True(access.IsRelayAdmin(new WindowsPrincipal(WindowsIdentity.GetCurrent())));
    }

    [Fact]
    public void SidEntriesNeedNoLookup()
    {
        var access = Create([AuthenticatedUsers], name => name.StartsWith("S-1-") ? throw new InvalidOperationException("keine Namensauflösung für SIDs") : null);
        Assert.True(access.IsRelayAdmin(new WindowsPrincipal(WindowsIdentity.GetCurrent())));
    }

    [Fact]
    public void NamesWithoutDomainAreIgnored()
    {
        var access = Create(["Relay-Admins", "FIRMA\\Relay-Admins", "S-1-5-21-1-2-3-1001", "S-1-kaputt"]);
        Assert.Equal(["FIRMA\\Relay-Admins", "S-1-5-21-1-2-3-1001"], access.ConfiguredGroups);
        Assert.Equal(AdminAccess.LocalGroup, access.AllGroups[0]);
    }

    [Fact]
    public void ResolvedNamesAreCachedAndKeptWhenDomainIsUnreachable()
    {
        var calls = 0;
        string? answer = "S-1-5-21-1-2-3-1001";
        var access = Create(["FIRMA\\Relay-Admins"], _ => { calls++; return answer; });

        Assert.Equal("S-1-5-21-1-2-3-1001", access.Sid("FIRMA\\Relay-Admins"));
        Assert.Equal("S-1-5-21-1-2-3-1001", access.Sid("FIRMA\\Relay-Admins"));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void UnknownUserHasNoAccess()
    {
        var access = Create(["FIRMA\\Relay-Admins"]);
        Assert.False(access.IsRelayAdmin(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [Fact]
    public void DetectsUnelevatedAdministrator()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.DenyOnlySid, "S-1-5-32-544")], "Negotiate"));
        Assert.True(AdminAccess.IsUnelevatedAdministrator(user));
        Assert.False(AdminAccess.IsUnelevatedAdministrator(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [Fact]
    public void MsiPropertyIsSplitBySemicolon() =>
        Assert.Equal(["FIRMA\\A", "FIRMA\\B"], MachineSetup.SplitGroups(" FIRMA\\A ; ;FIRMA\\B;firma\\a"));

    [Fact]
    public void WriteAdminGroupsKeepsOtherLocalSettings()
    {
        var file = Path.Combine(Path.GetTempPath(), "flu-local-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, """
            {
              // eigener Port
              "Web": { "Port": 9026, "AdminGroups": [ "ALT\\Gruppe" ] },
              "Setup": { "ClientId": "abc" },
            }
            """);
        try
        {
            MachineSetup.WriteAdminGroups(file, ["FIRMA\\Relay-Admins", "S-1-5-21-1-2-3-1001"]);
            var json = JsonNode.Parse(File.ReadAllText(file))!;
            Assert.Equal(9026, json["Web"]!["Port"]!.GetValue<int>());
            Assert.Equal("abc", json["Setup"]!["ClientId"]!.GetValue<string>());
            Assert.Equal(["FIRMA\\Relay-Admins", "S-1-5-21-1-2-3-1001"], json["Web"]!["AdminGroups"]!.AsArray().Select(x => x!.GetValue<string>()));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void WriteAdminGroupsRejectsNamesWithoutDomain()
    {
        var file = Path.Combine(Path.GetTempPath(), "flu-local-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Throws<ArgumentException>(() => MachineSetup.WriteAdminGroups(file, ["Relay-Admins"]));
        Assert.False(File.Exists(file));
    }
}
