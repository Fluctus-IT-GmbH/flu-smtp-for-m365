using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Flu.SmtpForM365.Configuration;
using Flu.SmtpForM365.Graph;
using Flu.SmtpForM365.Security;
using Flu.SmtpForM365.Setup;
using Microsoft.Extensions.Logging.Abstractions;

namespace Flu.SmtpForM365.Tests;

/// <summary>Spielt Entra-Anmeldung, Microsoft Graph und die Exchange-Verwaltung nach.</summary>
public sealed class FakeMicrosoft365 : HttpMessageHandler
{
    public const string Tenant = "7c1b2f4e-0000-4000-8000-00000000aaaa";
    public const string Admin = "admin@firma.de";
    public const string SetupClientId = "5e7a1c2d-0000-4000-8000-00000000bbbb";

    public sealed record Call(HttpMethod Method, string Url, string Body, string? Authorization, string? Anchor);

    public ConcurrentQueue<Call> Calls { get; } = new();
    public string? ExpectedChallenge { get; set; }

    // Zustand in Entra ID
    public JsonObject? App { get; set; }
    public JsonObject? ServicePrincipal { get; set; }
    public bool SetupAppDeleted { get; private set; }

    /// <summary>So oft antwortet „Anwendung anlegen“ mit 403, wie direkt nach einer neuen Zustimmung.</summary>
    public int ForbiddenApplicationCalls { get; set; }

    /// <summary>„Anwendung anlegen“ antwortet mit 403, solange das erste Token nach der Zustimmung benutzt wird.</summary>
    public bool ForbiddenUntilTokenRefresh { get; set; }

    // Zustand in Exchange Online
    public Dictionary<string, JsonObject> Groups { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<JsonObject> ExoServicePrincipals { get; } = [];
    public List<JsonObject> Scopes { get; } = [];
    public List<JsonObject> Assignments { get; } = [];
    public List<string> Cmdlets { get; } = [];

    /// <summary>Weitere Empfänger (Postfächer, Verteilerlisten) für Get-Recipient.</summary>
    public Dictionary<string, JsonObject> Recipients { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Vergebene „Senden als“-Rechte: (Empfänger, Berechtigter).</summary>
    public List<(string Identity, string Trustee)> SendAs { get; } = [];

    public static JsonObject Recipient(string address, string type) => new()
    {
        ["PrimarySmtpAddress"] = address,
        ["RecipientTypeDetails"] = type,
        ["DisplayName"] = address,
    };
    private int _assignmentCounter;

    public IEnumerable<JsonObject> CmdletCalls(string name) =>
        Calls.Where(c => c.Url.Contains("InvokeCommand"))
            .Select(c => JsonNode.Parse(c.Body)!["CmdletInput"]!.AsObject())
            .Where(c => c["CmdletName"]!.GetValue<string>() == name)
            .Select(c => c["Parameters"]!.AsObject());

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var url = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
        request.Headers.TryGetValues("X-AnchorMailbox", out var anchors);
        Calls.Enqueue(new Call(request.Method, url, body, request.Headers.Authorization?.ToString(), anchors?.FirstOrDefault()));

        return request.RequestUri.Host switch
        {
            "login.test" => Login(url, body),
            "graph.test" => Graph(request.Method, url, body, request.Headers.Authorization?.Parameter),
            "exo.test" => Exchange(body),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    public static string Jwt(object payload)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return B64("{\"alg\":\"none\"}") + "." + B64(System.Text.Json.JsonSerializer.Serialize(payload)) + ".sig";
    }

    private HttpResponseMessage Login(string url, string body)
    {
        var form = HttpUtility.ParseQueryString(body);
        if (url.EndsWith("/organizations/oauth2/v2.0/token") && form["grant_type"] == "authorization_code")
        {
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? "")))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (challenge != ExpectedChallenge || form["code"] != "code-1")
                return Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"AADSTS50148: PKCE stimmt nicht."}""");
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["access_token"] = Jwt(new { tid = Tenant, upn = Admin, scp = "User.Read" }),
                ["id_token"] = Jwt(new { tid = Tenant, preferred_username = Admin }),
                ["refresh_token"] = "rt-1",
            }.ToJsonString());
        }
        if (url.EndsWith($"/{Tenant}/oauth2/v2.0/token") && form["grant_type"] == "refresh_token" && form["refresh_token"] is "rt-1" or "rt-2")
        {
            if (form["scope"]!.Contains("graph.test"))
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["access_token"] = Jwt(new { tid = Tenant, upn = Admin, scp = "Application.ReadWrite.All User.Read", refreshed = true }),
                    ["refresh_token"] = "rt-2",
                }.ToJsonString());
            return Json(HttpStatusCode.OK, """{"access_token":"exo-token","refresh_token":"rt-2"}""");
        }
        return Json(HttpStatusCode.BadRequest, """{"error":"invalid_request","error_description":"unbekannt"}""");
    }

    private HttpResponseMessage Graph(HttpMethod method, string url, string body, string? token)
    {
        var path = url["https://graph.test/v1.0/".Length..];
        if (method == HttpMethod.Post && path == "applications" && ForbiddenUntilTokenRefresh &&
            SetupHttp.JwtPayload(token ?? "")["refreshed"] is null)
            return Json(HttpStatusCode.Forbidden, """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges to complete the operation."}}""");
        if (method == HttpMethod.Get && path.StartsWith("applications(appId="))
            return App is not null && path.Contains(App["appId"]!.GetValue<string>()) ? Json(HttpStatusCode.OK, App.ToJsonString()) : NotFound();
        if (method == HttpMethod.Get && path.StartsWith("applications?$filter="))
            return Json(HttpStatusCode.OK, new JsonObject { ["value"] = App is null ? new JsonArray() : new JsonArray(JsonNode.Parse(App.ToJsonString())) }.ToJsonString());
        if (method == HttpMethod.Post && path == "applications" && ForbiddenApplicationCalls > 0)
        {
            ForbiddenApplicationCalls--;
            return Json(HttpStatusCode.Forbidden, """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges to complete the operation."}}""");
        }
        if (method == HttpMethod.Post && path == "applications")
        {
            var req = JsonNode.Parse(body)!.AsObject();
            App = new JsonObject
            {
                ["id"] = "app-object-1",
                ["appId"] = "9d0c0000-0000-4000-8000-00000000cccc",
                ["displayName"] = req["displayName"]!.GetValue<string>(),
                ["keyCredentials"] = WithKeyIds(req["keyCredentials"]!.AsArray()),
                ["requiredResourceAccess"] = new JsonArray(),
            };
            return Json(HttpStatusCode.Created, App.ToJsonString());
        }
        if (method == HttpMethod.Patch && path == "applications/app-object-1")
        {
            App!["keyCredentials"] = WithKeyIds(JsonNode.Parse(body)!["keyCredentials"]!.AsArray());
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (method == HttpMethod.Get && path.StartsWith("servicePrincipals(appId="))
            return ServicePrincipal is not null ? Json(HttpStatusCode.OK, ServicePrincipal.ToJsonString()) : NotFound();
        if (method == HttpMethod.Post && path == "servicePrincipals")
        {
            ServicePrincipal = new JsonObject { ["id"] = "sp-object-1", ["appId"] = JsonNode.Parse(body)!["appId"]!.GetValue<string>() };
            return Json(HttpStatusCode.Created, ServicePrincipal.ToJsonString());
        }
        if (method == HttpMethod.Delete && path == $"servicePrincipals(appId='{SetupClientId}')")
        {
            SetupAppDeleted = true;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        return NotFound();
    }

    /// <summary>Graph legt customKeyIdentifier aus dem SHA-1-Fingerabdruck des Zertifikats an.</summary>
    private static JsonArray WithKeyIds(JsonArray keys) => new(keys.Select(k =>
    {
        var der = Convert.FromBase64String(k!["key"]!.GetValue<string>());
        return (JsonNode)new JsonObject { ["customKeyIdentifier"] = Convert.ToBase64String(SHA1.HashData(der)), ["type"] = "AsymmetricX509Cert" };
    }).ToArray());

    private HttpResponseMessage Exchange(string body)
    {
        var input = JsonNode.Parse(body)!["CmdletInput"]!;
        var name = input["CmdletName"]!.GetValue<string>();
        var p = input["Parameters"]!.AsObject();
        Cmdlets.Add(name);
        JsonArray result = [];
        switch (name)
        {
            case "Get-DistributionGroup":
            {
                var address = p["Filter"]!.GetValue<string>().Split('\'')[1];
                if (Groups.TryGetValue(address, out var g)) result.Add(JsonNode.Parse(g.ToJsonString()));
                break;
            }
            case "New-DistributionGroup":
            {
                var address = p["PrimarySmtpAddress"]!.GetValue<string>();
                var g = Group(address, p["Name"]!.GetValue<string>());
                g["Members"] = JsonNode.Parse(p["Members"]!.ToJsonString());
                Groups[address] = g;
                result.Add(JsonNode.Parse(g.ToJsonString()));
                break;
            }
            case "Get-DistributionGroupMember":
            {
                var g = Groups[p["Identity"]!.GetValue<string>()];
                foreach (var m in g["Members"]?.AsArray() ?? [])
                    result.Add(new JsonObject { ["PrimarySmtpAddress"] = m!.GetValue<string>() });
                break;
            }
            case "Add-DistributionGroupMember":
            {
                var g = Groups[p["Identity"]!.GetValue<string>()];
                var members = g["Members"]?.AsArray() ?? [];
                members.Add(p["Member"]!.GetValue<string>());
                g["Members"] = JsonNode.Parse(members.ToJsonString());
                break;
            }
            case "Get-Recipient":
            {
                var address = p["Filter"]!.GetValue<string>().Split('\'')[1]["smtp:".Length..];
                if (Recipients.TryGetValue(address, out var r) || Groups.TryGetValue(address, out r)) result.Add(JsonNode.Parse(r.ToJsonString()));
                break;
            }
            case "Get-RecipientPermission":
            {
                var identity = p["Identity"]!.GetValue<string>();
                var trustee = p["Trustee"]!.GetValue<string>();
                if (SendAs.Contains((identity, trustee)))
                    result.Add(new JsonObject { ["Identity"] = identity, ["Trustee"] = trustee, ["AccessRights"] = new JsonArray("SendAs") });
                break;
            }
            case "Add-RecipientPermission":
                SendAs.Add((p["Identity"]!.GetValue<string>(), p["Trustee"]!.GetValue<string>()));
                break;
            case "Get-ServicePrincipal":
                foreach (var sp in ExoServicePrincipals) result.Add(JsonNode.Parse(sp.ToJsonString()));
                break;
            case "New-ServicePrincipal":
            {
                var sp = new JsonObject { ["AppId"] = p["AppId"]!.GetValue<string>(), ["ObjectId"] = p["ObjectId"]!.GetValue<string>(), ["Identity"] = p["ObjectId"]!.GetValue<string>() };
                ExoServicePrincipals.Add(sp);
                result.Add(JsonNode.Parse(sp.ToJsonString()));
                break;
            }
            case "Get-ManagementScope":
                foreach (var s in Scopes) result.Add(JsonNode.Parse(s.ToJsonString()));
                break;
            case "New-ManagementScope":
                Scopes.Add(new JsonObject { ["Name"] = p["Name"]!.GetValue<string>(), ["RecipientFilter"] = p["RecipientRestrictionFilter"]!.GetValue<string>() });
                break;
            case "Get-ManagementRoleAssignment":
                foreach (var a in Assignments.Where(a => a["RoleAssignee"]!.GetValue<string>() == p["RoleAssignee"]!.GetValue<string>()))
                    result.Add(JsonNode.Parse(a.ToJsonString()));
                break;
            case "New-ManagementRoleAssignment":
                Assignments.Add(new JsonObject
                {
                    ["Name"] = $"assignment-{++_assignmentCounter}",
                    ["RoleAssignee"] = p["App"]!.GetValue<string>(),
                    ["Role"] = p["Role"]!.GetValue<string>(),
                    ["CustomResourceScope"] = p["CustomResourceScope"]?.GetValue<string>(),
                });
                break;
            case "Remove-ManagementRoleAssignment":
                Assignments.RemoveAll(a => a["Name"]!.GetValue<string>() == p["Identity"]!.GetValue<string>());
                break;
            default:
                return Json(HttpStatusCode.BadRequest, new JsonObject
                {
                    ["error"] = new JsonObject { ["code"] = "BadRequest", ["message"] = "|Microsoft.Exchange.Fake|Unbekanntes Cmdlet " + name },
                }.ToJsonString());
        }
        return Json(HttpStatusCode.OK, new JsonObject { ["value"] = result }.ToJsonString());
    }

    public static JsonObject Group(string address, string name, string type = "MailUniversalSecurityGroup") => new()
    {
        ["DisplayName"] = name,
        ["PrimarySmtpAddress"] = address,
        ["RecipientTypeDetails"] = type,
        ["DistinguishedName"] = $"CN={name},OU=firma.onmicrosoft.com,DC=EURPR01,DC=PROD",
    };

    private static HttpResponseMessage NotFound() =>
        Json(HttpStatusCode.NotFound, """{"error":{"code":"Request_ResourceNotFound","message":"nicht gefunden"}}""");

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>Zertifikate nur im Arbeitsspeicher.</summary>
public sealed class FakeCertificates : ISetupCertificates
{
    public Dictionary<string, byte[]> Store { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Removed { get; } = [];

    public X509Certificate2? Find(string thumbprint) =>
        !string.IsNullOrEmpty(thumbprint) && Store.TryGetValue(thumbprint, out var pfx) ? Load(pfx) : null;

    public X509Certificate2 Create(string subject, DateTimeOffset notAfter)
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), notAfter);
        Store[cert.Thumbprint] = cert.Export(X509ContentType.Pkcs12);
        return Load(Store[cert.Thumbprint]);
    }

    public bool Remove(string thumbprint)
    {
        Removed.Add(thumbprint);
        return Store.Remove(thumbprint);
    }

    private static X509Certificate2 Load(byte[] pfx) => X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
}

public sealed class FakeRelayTokens : ITokenProvider
{
    public int Calls { get; private set; }
    public Task<string> GetTokenAsync(CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(FakeMicrosoft365.Jwt(new { roles = Array.Empty<string>() }));
    }
}

public sealed class SetupHarness : IDisposable
{
    public FakeMicrosoft365 M365 { get; } = new();
    public FakeCertificates Certificates { get; } = new();
    public FakeRelayTokens RelayTokens { get; } = new();
    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public SetupService Setup { get; }

    public SetupHarness()
    {
        Paths = new AppPaths(Directory.CreateTempSubdirectory("relaytest-setup-").FullName);
        Settings = new SettingsStore(Paths, NullLogger<SettingsStore>.Instance);
        Assert.Empty(Settings.Save(new RelaySettings
        {
            Graph = new GraphSettings { GraphBaseUrl = "https://graph.test/v1.0/", AuthorityHost = "https://login.test/" },
        }));
        Setup = new SetupService(
            new SetupOptions
            {
                ClientId = FakeMicrosoft365.SetupClientId,
                ExchangeBaseUrl = "https://exo.test/",
                RedirectUri = "http://localhost:9025/setup/callback",
                PropagationTimeout = TimeSpan.FromSeconds(2),
                PropagationDelay = TimeSpan.FromMilliseconds(10),
            },
            Settings, Certificates, RelayTokens, new HttpClient(M365), NullLogger<SetupService>.Instance);
    }

    /// <summary>Startet den Assistenten, „meldet sich an“ und wartet, bis der Lauf fertig ist.</summary>
    public async Task<SetupJob> RunAsync(SetupRequest request)
    {
        var url = new Uri(Setup.Start(request, @"SERVER\admin"));
        var q = HttpUtility.ParseQueryString(url.Query);
        M365.ExpectedChallenge = q["code_challenge"];
        await Setup.CompleteSignInAsync(q["state"], "code-1", null, null, CancellationToken.None);
        await Setup.RunTask;
        return Setup.Current!;
    }

    public void Dispose()
    {
        Setup.Dispose();
        try { Directory.Delete(Paths.DataDirectory, true); } catch { /* egal */ }
    }
}

public class SetupTests
{
    private static readonly SetupRequest NewGroup = new()
    {
        GroupAddress = "relay-absender@firma.de",
        CreateGroup = true,
        GroupName = "Fluctus SMTP Absender",
        Members = ["scanner@firma.de", "buchhaltung@firma.de"],
        AllowLargeMessages = true,
    };

    [Fact]
    public void AuthorizeUrlUsesPkceAndLoopbackRedirect()
    {
        using var h = new SetupHarness();
        var url = new Uri(h.Setup.Start(NewGroup, "x"));
        var q = HttpUtility.ParseQueryString(url.Query);

        Assert.Equal("https://login.test/organizations/oauth2/v2.0/authorize", url.GetLeftPart(UriPartial.Path));
        Assert.Equal(FakeMicrosoft365.SetupClientId, q["client_id"]);
        Assert.Equal("code", q["response_type"]);
        Assert.Equal("http://localhost:9025/setup/callback", q["redirect_uri"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal(43, q["code_challenge"]!.Length);
        Assert.True(q["state"]!.Length >= 40);
        Assert.Equal("openid profile offline_access https://graph.test/.default", q["scope"]);
        Assert.Equal(JobState.WaitingForSignIn, h.Setup.Current!.State);
    }

    [Fact]
    public async Task FullSetupCreatesEverythingScopedToTheGroup()
    {
        using var h = new SetupHarness();
        var job = await h.RunAsync(NewGroup);

        Assert.True(job.State == JobState.Succeeded, string.Join("\n", job.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        Assert.All(job.Steps.Where(s => s.Key != "sendas"), s => Assert.Equal(StepState.Done, s.State));
        Assert.Equal(StepState.Skipped, job.Step("sendas").State);
        Assert.Equal(FakeMicrosoft365.Admin, job.Admin);

        // Anwendung ohne API-Berechtigungen, nur mit Zertifikat
        var createApp = JsonNode.Parse(h.M365.Calls.Single(c => c.Method == HttpMethod.Post && c.Url.EndsWith("/v1.0/applications")).Body)!;
        Assert.Null(createApp["requiredResourceAccess"]);
        Assert.Null(createApp["passwordCredentials"]);
        Assert.Equal("AzureADMyOrg", createApp["signInAudience"]!.GetValue<string>());
        Assert.Single(createApp["keyCredentials"]!.AsArray());

        // Gruppe als Sicherheitsgruppe mit den Postfächern
        var newGroup = h.M365.CmdletCalls("New-DistributionGroup").Single();
        Assert.Equal("Security", newGroup["Type"]!.GetValue<string>());
        Assert.Equal(["scanner@firma.de", "buchhaltung@firma.de"], newGroup["Members"]!.AsArray().Select(m => m!.GetValue<string>()));

        // Exchange-RBAC nur für die Gruppe
        var newSp = h.M365.CmdletCalls("New-ServicePrincipal").Single();
        Assert.Equal("sp-object-1", newSp["ObjectId"]!.GetValue<string>());
        var scope = Assert.Single(h.M365.Scopes);
        Assert.Equal($"Fluctus SMTP for Microsoft 365 {Environment.MachineName}", scope["Name"]!.GetValue<string>());
        Assert.Equal("MemberOfGroup -eq 'CN=Fluctus SMTP Absender,OU=firma.onmicrosoft.com,DC=EURPR01,DC=PROD'", scope["RecipientFilter"]!.GetValue<string>());
        Assert.Equal(["Application Mail.Send", "Application Mail.ReadWrite"], h.M365.Assignments.Select(a => a["Role"]!.GetValue<string>()));
        Assert.All(h.M365.Assignments, a => Assert.Equal(scope["Name"]!.GetValue<string>(), a["CustomResourceScope"]!.GetValue<string>()));

        // Exchange mit eigenem Token und Anker auf den Administrator
        var exoCalls = h.M365.Calls.Where(c => c.Url.Contains("exo.test")).ToList();
        Assert.All(exoCalls, c => Assert.Equal("Bearer exo-token", c.Authorization));
        Assert.All(exoCalls, c => Assert.Equal("UPN:" + FakeMicrosoft365.Admin, c.Anchor));
        Assert.All(exoCalls, c => Assert.Contains($"/adminapi/beta/{FakeMicrosoft365.Tenant}/InvokeCommand", c.Url));

        // Konfiguration
        var g = h.Settings.Current.Graph;
        Assert.Equal(FakeMicrosoft365.Tenant, g.TenantId);
        Assert.Equal("9d0c0000-0000-4000-8000-00000000cccc", g.ClientId);
        Assert.Equal(h.Certificates.Store.Keys.Single(), g.CertificateThumbprint, ignoreCase: true);
        Assert.Equal("relay-absender@firma.de", g.SenderGroup);
        Assert.True(h.Settings.Current.Delivery.LargeMessagesEnabled);

        // Aufräumen und Prüfung
        Assert.True(h.M365.SetupAppDeleted);
        Assert.Equal(1, h.RelayTokens.Calls);
    }

    [Fact]
    public async Task SendingMailboxJoinsTheGroupAndGetsSendAsForDistributionLists()
    {
        using var h = new SetupHarness();
        h.M365.Recipients["versand@firma.de"] = FakeMicrosoft365.Recipient("versand@firma.de", "SharedMailbox");
        h.M365.Recipients["info@firma.de"] = FakeMicrosoft365.Recipient("info@firma.de", "MailUniversalDistributionGroup");
        var request = NewGroup with { SendingMailbox = "versand@firma.de", SendAsAddresses = ["info@firma.de", "fehlt@firma.de"] };

        var job = await h.RunAsync(request);

        Assert.True(job.State == JobState.Succeeded, string.Join("\n", job.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        Assert.Contains("versand@firma.de", h.M365.CmdletCalls("New-DistributionGroup").Single()["Members"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal([("info@firma.de", "versand@firma.de")], h.M365.SendAs);
        var step = job.Step("sendas");
        Assert.Equal(StepState.Warning, step.State);
        Assert.Contains("fehlt@firma.de", step.Detail);
        Assert.Contains("Absender umschreiben", step.Detail);
        Assert.Equal("versand@firma.de", h.Settings.Current.Delivery.SendingMailbox);

        // Zweiter Lauf mit vorhandener Gruppe: nichts doppelt
        var again = await h.RunAsync(request with { CreateGroup = false, Members = [], SendAsAddresses = ["info@firma.de"] });
        Assert.True(again.State == JobState.Succeeded, string.Join("\n", again.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        Assert.Single(h.M365.SendAs);
        Assert.Empty(h.M365.CmdletCalls("Add-DistributionGroupMember"));
        Assert.Contains("Bereits vorhanden für: info@firma.de", again.Step("sendas").Detail);
    }

    [Fact]
    public async Task MissingSendingMailboxStopsWithAdvice()
    {
        using var h = new SetupHarness();
        var job = await h.RunAsync(new SetupRequest { AllMailboxes = true, SendingMailbox = "versand@firma.de", SendAsAddresses = ["info@firma.de"] });

        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal(StepState.Error, job.Step("sendas").State);
        Assert.Contains("freigegebenes Postfach", job.Step("sendas").Detail);
        Assert.Equal("", h.Settings.Current.Delivery.SendingMailbox);
    }

    [Fact]
    public void SendAsNeedsASendingMailbox()
    {
        var errors = SetupService.Validate(new SetupRequest { AllMailboxes = true, SendAsAddresses = ["info@firma.de"] });
        Assert.Contains(errors, e => e.Contains("Versandpostfach"));
        Assert.NotEmpty(SetupService.Validate(new SetupRequest { AllMailboxes = true, SendingMailbox = "kein postfach" }));
        Assert.Empty(SetupService.Validate(new SetupRequest { AllMailboxes = true, SendingMailbox = "versand@firma.de", SendAsAddresses = ["info@firma.de"] }));
    }

    [Fact]
    public async Task AllMailboxesAssignsRolesWithoutScopeAndNoGroup()
    {
        using var h = new SetupHarness();
        var job = await h.RunAsync(new SetupRequest { AllMailboxes = true });

        Assert.True(job.State == JobState.Succeeded, string.Join("\n", job.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        Assert.Equal(StepState.Skipped, job.Step("group").State);
        Assert.Equal(StepState.Done, job.Step("rbac").State);
        Assert.Empty(h.M365.CmdletCalls("Get-DistributionGroup"));
        Assert.Empty(h.M365.Scopes);
        var a = Assert.Single(h.M365.Assignments);
        Assert.Equal("Application Mail.Send", a["Role"]!.GetValue<string>());
        Assert.Null(a["CustomResourceScope"]);
        Assert.Null(h.M365.CmdletCalls("New-ManagementRoleAssignment").Single()["CustomResourceScope"]);

        var g = h.Settings.Current.Graph;
        Assert.True(g.AllMailboxes);
        Assert.Equal("", g.SenderGroup);
    }

    [Fact]
    public async Task AllMailboxesWithLargeMessagesWarns()
    {
        using var h = new SetupHarness();
        var job = await h.RunAsync(new SetupRequest { AllMailboxes = true, AllowLargeMessages = true });

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(StepState.Warning, job.Step("rbac").State);
        Assert.Contains("alle Postfächer lesen und ändern", job.Step("rbac").Detail);
        Assert.Equal(2, h.M365.Assignments.Count);
        Assert.All(h.M365.Assignments, a => Assert.Null(a["CustomResourceScope"]));
    }

    [Fact]
    public async Task SwitchingBetweenGroupAndAllMailboxesRemovesOldAssignments()
    {
        using var h = new SetupHarness();
        Assert.Equal(JobState.Succeeded, (await h.RunAsync(NewGroup)).State);
        var scopeName = h.M365.Scopes.Single()["Name"]!.GetValue<string>();

        // Gruppe → alle Postfächer: die begrenzten Rechte fallen weg
        Assert.Equal(JobState.Succeeded, (await h.RunAsync(new SetupRequest { AllMailboxes = true, AllowLargeMessages = true })).State);
        Assert.Equal(2, h.M365.Assignments.Count);
        Assert.All(h.M365.Assignments, a => Assert.Null(a["CustomResourceScope"]));
        Assert.False(h.Settings.Current.Graph.SenderGroup.Length > 0);

        // Alle Postfächer → Gruppe: die unbegrenzten Rechte müssen weg, sonst gälten sie weiter
        var back = await h.RunAsync(NewGroup with { CreateGroup = false, Members = [] });
        Assert.Equal(JobState.Succeeded, back.State);
        Assert.Contains("Entfernt:", back.Step("rbac").Detail);
        Assert.Equal(2, h.M365.Assignments.Count);
        Assert.All(h.M365.Assignments, a => Assert.Equal(scopeName, a["CustomResourceScope"]!.GetValue<string>()));
        Assert.False(h.Settings.Current.Graph.AllMailboxes);
        Assert.Equal("relay-absender@firma.de", h.Settings.Current.Graph.SenderGroup);
    }

    [Fact]
    public async Task SecondRunChangesNothing()
    {
        using var h = new SetupHarness();
        Assert.Equal(JobState.Succeeded, (await h.RunAsync(NewGroup)).State);
        var thumbprint = h.Settings.Current.Graph.CertificateThumbprint;
        var calls = h.M365.Calls.Count;

        var job = await h.RunAsync(new SetupRequest { GroupAddress = "relay-absender@firma.de", RemoveSetupApp = false });

        Assert.True(job.State == JobState.Succeeded, string.Join("\n", job.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        var second = h.M365.Calls.Skip(calls).ToList();
        Assert.DoesNotContain(second, c => c.Method != HttpMethod.Get && c.Url.Contains("graph.test"));
        Assert.DoesNotContain(h.M365.Cmdlets.Skip(9), c => c.StartsWith("New-") || c.StartsWith("Set-") || c.StartsWith("Add-"));
        Assert.Equal(thumbprint, h.Settings.Current.Graph.CertificateThumbprint);
        Assert.Single(h.Certificates.Store);
        Assert.Equal(StepState.Skipped, job.Step("cleanup").State);
    }

    [Fact]
    public async Task RenewReplacesKeyAndRemovesOldCertificate()
    {
        using var h = new SetupHarness();
        await h.RunAsync(NewGroup);
        var old = h.Settings.Current.Graph.CertificateThumbprint;

        var job = await h.RunAsync(new SetupRequest { GroupAddress = "relay-absender@firma.de", RenewCertificate = true });

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.NotEqual(old, h.Settings.Current.Graph.CertificateThumbprint);
        Assert.Contains(h.M365.Calls, c => c.Method == HttpMethod.Patch && c.Url.EndsWith("applications/app-object-1"));
        Assert.Equal([old], h.Certificates.Removed);
    }

    [Fact]
    public async Task UnknownOrReplayedStateIsRejected()
    {
        using var h = new SetupHarness();
        var url = new Uri(h.Setup.Start(NewGroup, "x"));
        var q = HttpUtility.ParseQueryString(url.Query);
        h.M365.ExpectedChallenge = q["code_challenge"];

        await Assert.ThrowsAsync<SetupException>(() => h.Setup.CompleteSignInAsync("falsch", "code-1", null, null, CancellationToken.None));
        Assert.Equal(JobState.WaitingForSignIn, h.Setup.Current!.State);

        await h.Setup.CompleteSignInAsync(q["state"], "code-1", null, null, CancellationToken.None);
        await h.Setup.RunTask;
        await Assert.ThrowsAsync<SetupException>(() => h.Setup.CompleteSignInAsync(q["state"], "code-1", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task DeclinedConsentFailsWithClearMessage()
    {
        using var h = new SetupHarness();
        var q = HttpUtility.ParseQueryString(new Uri(h.Setup.Start(NewGroup, "x")).Query);

        await h.Setup.CompleteSignInAsync(q["state"], null, "access_denied", "AADSTS65004: User declined to consent.", CancellationToken.None);

        var job = h.Setup.Current!;
        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal(StepState.Error, job.Step("signin").State);
        Assert.Contains("Zustimmung", job.Step("signin").Detail);
        Assert.Empty(h.M365.Calls);
    }

    [Fact]
    public async Task MissingGroupStopsBeforeRbacAndConfig()
    {
        using var h = new SetupHarness();
        var job = await h.RunAsync(new SetupRequest { GroupAddress = "gibtsnicht@firma.de" });

        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal(StepState.Error, job.Step("group").State);
        Assert.Contains("gibtsnicht@firma.de", job.Step("group").Detail);
        Assert.Equal(StepState.Pending, job.Step("rbac").State);
        Assert.Empty(h.M365.Assignments);
        Assert.Equal("", h.Settings.Current.Graph.ClientId);

        // Das Zertifikat dieses Laufs wird nicht gebraucht und wieder gelöscht.
        Assert.Single(h.Certificates.Removed);
        Assert.Empty(h.Certificates.Store);
        Assert.Contains("wieder gelöscht", job.Message);
    }

    [Fact]
    public async Task ForbiddenRightAfterConsentIsRetried()
    {
        using var h = new SetupHarness();
        h.M365.ForbiddenApplicationCalls = 2;
        var job = await h.RunAsync(NewGroup);

        Assert.True(job.State == JobState.Succeeded, string.Join("\n", job.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        Assert.Equal(3, h.M365.Calls.Count(c => c.Method == HttpMethod.Post && c.Url.EndsWith("/v1.0/applications")));
    }

    [Fact]
    public async Task ForbiddenWithFirstTokenGetsFreshToken()
    {
        using var h = new SetupHarness();
        h.M365.ForbiddenUntilTokenRefresh = true;
        var job = await h.RunAsync(NewGroup);

        Assert.True(job.State == JobState.Succeeded, string.Join("\n", job.Steps.Select(s => $"{s.Key}: {s.State} {s.Detail}")));
        Assert.Contains(h.M365.Calls, c => c.Url.EndsWith($"/{FakeMicrosoft365.Tenant}/oauth2/v2.0/token") && c.Body.Contains("graph.test"));
        Assert.Equal(2, h.M365.Calls.Count(c => c.Method == HttpMethod.Post && c.Url.EndsWith("/v1.0/applications")));
    }

    [Fact]
    public async Task PersistentForbiddenFailsWithClearMessageAndCleansUp()
    {
        using var h = new SetupHarness();
        h.M365.ForbiddenApplicationCalls = int.MaxValue;
        var job = await h.RunAsync(NewGroup);

        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("Globalen Administrator oder Anwendungsadministrator", job.Step("application").Detail);
        Assert.Empty(h.Certificates.Store);
    }

    [Fact]
    public async Task TurningOffLargeMessagesRemovesMailReadWrite()
    {
        using var h = new SetupHarness();
        Assert.Equal(JobState.Succeeded, (await h.RunAsync(NewGroup)).State);
        Assert.Equal(2, h.M365.Assignments.Count);

        var job = await h.RunAsync(NewGroup with { CreateGroup = false, Members = [], AllowLargeMessages = false });

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(StepState.Done, job.Step("rbac").State);
        Assert.Contains("Entfernt: Application Mail.ReadWrite", job.Step("rbac").Detail);
        Assert.Equal(["Application Mail.Send"], h.M365.Assignments.Select(a => a["Role"]!.GetValue<string>()));
        Assert.False(h.Settings.Current.Delivery.LargeMessagesEnabled);
    }

    [Fact]
    public async Task DistributionListWorksButWarns()
    {
        using var h = new SetupHarness();
        h.M365.Groups["verteiler@firma.de"] = FakeMicrosoft365.Group("verteiler@firma.de", "Verteiler", "MailUniversalDistributionGroup");

        var job = await h.RunAsync(new SetupRequest { GroupAddress = "verteiler@firma.de" });

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(StepState.Warning, job.Step("group").State);
        Assert.Equal(["Application Mail.Send"], h.M365.Assignments.Select(a => a["Role"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("", false, "", "E-Mail-Adresse")]
    [InlineData("gruppe@firma.de", true, "", "Namen")]
    [InlineData("gruppe@firma.de'; Remove-Mailbox", false, "", "E-Mail-Adresse")]
    [InlineData("gruppe@firma.de", true, "Fluctus's Gruppe", "Hochkomma")]
    public void ValidatesRequest(string address, bool create, string name, string expected)
    {
        var errors = SetupService.Validate(new SetupRequest { GroupAddress = address, CreateGroup = create, GroupName = name, Members = create ? ["a@firma.de"] : [] });
        Assert.Contains(errors, e => e.Contains(expected));
    }

    [Fact]
    public void AllMailboxesNeedsNoGroup() =>
        Assert.Empty(SetupService.Validate(new SetupRequest { AllMailboxes = true }));

    [Fact]
    public void SignInErrorsAreTranslated()
    {
        Assert.Contains("Globalen Administrator", SetupHttp.SignInError("invalid_grant", "AADSTS90094: admin consent required"));
        Assert.Contains("Client-ID", SetupHttp.SignInError("unauthorized_client", "AADSTS700016: Application not found"));
        Assert.Contains("Weiterleitungsadresse", SetupHttp.SignInError("invalid_request", "AADSTS50011: redirect mismatch"));
    }

    [Fact]
    public void ExchangeErrorMessageIsCleanedUp()
    {
        using var res = new HttpResponseMessage(HttpStatusCode.BadRequest);
        var text = """{"error":{"code":"BadRequest","message":"|Microsoft.Exchange.Management.Tasks.ManagementObjectNotFoundException|Das Objekt wurde nicht gefunden."}}""";
        Assert.Equal("Das Objekt wurde nicht gefunden.", ExchangeAdminClient.ErrorMessage(text, res));
    }
}

/// <summary>Prüft die echte Zertifikatsablage im Speicher des aktuellen Benutzers und räumt danach auf.</summary>
public class WindowsSetupCertificatesTests
{
    [Fact]
    public void CreatesNonExportableKeyThatCanSignAndRemovesIt()
    {
        var certs = new WindowsSetupCertificates();
        using var cert = certs.Create("CN=Fluctus SMTP for Microsoft 365 Test " + Guid.NewGuid().ToString("N")[..8], DateTimeOffset.UtcNow.AddDays(2));
        try
        {
            Assert.True(cert.HasPrivateKey);
            using var found = certs.Find(cert.Thumbprint);
            Assert.NotNull(found);

            var info = CertificateStore.Describe(cert.Thumbprint);
            Assert.Null(info.Problem);
            Assert.False(info.PrivateKeyExportable);
            Assert.Equal("Dienstkonto", info.Store);

            using var rsa = found!.GetRSAPrivateKey()!;
            byte[] data = [1, 2, 3];
            var signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var pub = cert.GetRSAPublicKey()!;
            Assert.True(pub.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            Assert.ThrowsAny<CryptographicException>(() => cert.Export(X509ContentType.Pkcs12));
        }
        finally
        {
            Assert.True(certs.Remove(cert.Thumbprint));
        }
        Assert.Null(certs.Find(cert.Thumbprint));
    }
}
