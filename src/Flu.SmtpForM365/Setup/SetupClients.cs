using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Flu.SmtpForM365.Setup;

/// <summary>JSON-Aufrufe an Microsoft Graph und den Anmeldedienst, mit verständlichen Fehlermeldungen.</summary>
internal static class SetupHttp
{
    public static async Task<JsonNode?> SendAsync(HttpClient http, HttpMethod method, Uri url, string token, JsonNode? body,
        CancellationToken ct, bool allowNotFound = false)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        if (allowNotFound && res.StatusCode == HttpStatusCode.NotFound) return null;

        string? code = null, message = null;
        try
        {
            if (JsonNode.Parse(text)?["error"] is JsonObject err)
            {
                code = Str(err["code"]);
                message = Str(err["message"]);
            }
        }
        catch (JsonException) { }
        throw new SetupException($"{(int)res.StatusCode} {code ?? res.ReasonPhrase}: {message ?? text}", res.StatusCode, code);
    }

    /// <summary>Token-Endpunkt (Formular), z. B. Code gegen Token tauschen.</summary>
    public static async Task<JsonObject> TokenAsync(HttpClient http, Uri url, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        using var res = await http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        JsonObject? json = null;
        try { json = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        if (res.IsSuccessStatusCode && json?["access_token"] is not null) return json;

        var error = Str(json?["error"]) ?? res.StatusCode.ToString();
        var description = Str(json?["error_description"]) ?? text;
        throw new SetupException(SignInError(error, description), res.StatusCode, error);
    }

    /// <summary>Übersetzt typische Anmeldefehler in eine Handlungsanweisung.</summary>
    public static string SignInError(string error, string? description)
    {
        var d = description ?? "";
        var firstLine = d.Split('\n', 2)[0].Trim();
        if (d.Contains("AADSTS65004") || error == "access_denied")
            return "Die Zustimmung zur Einrichtungs-App wurde abgelehnt. Ohne Zustimmung kann der Assistent nichts einrichten.";
        if (d.Contains("AADSTS90094") || d.Contains("AADSTS90008") || d.Contains("AADSTS65001"))
            return "Für die Zustimmung braucht es einen Globalen Administrator. Bitte mit einem solchen Konto anmelden.";
        if (d.Contains("AADSTS700016"))
            return "Die Einrichtungs-App ist bei Microsoft nicht bekannt. Bitte die Client-ID in appsettings.json (Setup:ClientId) prüfen.";
        if (d.Contains("AADSTS50020") || d.Contains("AADSTS50194"))
            return "Bitte mit einem Geschäfts- oder Schulkonto des Mandanten anmelden, nicht mit einem privaten Microsoft-Konto.";
        if (d.Contains("AADSTS50011"))
            return "Die Weiterleitungsadresse ist bei der Einrichtungs-App nicht eingetragen (http://localhost/setup/callback).";
        return $"Anmeldung fehlgeschlagen ({error}): {firstLine}";
    }

    public static string? Str(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString(),
    };

    /// <summary>Liest die Nutzdaten eines JWT, ohne die Signatur zu prüfen (nur für Anzeigezwecke und tid).</summary>
    public static JsonObject JwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return new JsonObject();
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonNode.Parse(Convert.FromBase64String(payload)) as JsonObject ?? new JsonObject();
    }
}

/// <summary>
/// Führt Exchange-Online-Cmdlets aus, im Namen des angemeldeten Administrators. Nutzt dieselbe
/// REST-Schnittstelle wie das Modul ExchangeOnlineManagement (Version 3). Es läuft kein PowerShell auf dem Server.
/// </summary>
public sealed class ExchangeAdminClient(HttpClient http, Uri baseUrl, string tenantId, string anchorUpn, string token)
{
    public async Task<List<JsonObject>> InvokeAsync(string cmdlet, JsonObject? parameters, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["CmdletInput"] = new JsonObject
            {
                ["CmdletName"] = cmdlet,
                ["Parameters"] = parameters ?? new JsonObject(),
            },
        }.ToJsonString();

        var results = new List<JsonObject>();
        Uri? url = new(baseUrl, $"adminapi/beta/{Uri.EscapeDataString(tenantId)}/InvokeCommand");
        while (url is not null)
        {
            var json = await PostAsync(url, cmdlet, body, ct);
            switch (json?["value"])
            {
                case JsonArray arr: results.AddRange(arr.OfType<JsonObject>()); break;
                case JsonObject o: results.Add(o); break;
            }
            var next = SetupHttp.Str(json?["@odata.nextLink"]);
            url = string.IsNullOrEmpty(next) ? null : new Uri(next);
        }
        return results;
    }

    private async Task<JsonNode?> PostAsync(Uri url, string cmdlet, string body, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Add("X-AnchorMailbox", "UPN:" + anchorUpn);
            req.Headers.Add("X-CmdletName", cmdlet);
            req.Headers.Add("X-ClientApplication", "FluSmtpForM365");
            req.Headers.Add("X-SerializationLevel", "Partial");
            req.Headers.Add("Prefer", "odata.maxpagesize=1000");

            using var res = await http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);

            if ((res.StatusCode == HttpStatusCode.TooManyRequests || (int)res.StatusCode >= 500) && attempt < 4)
            {
                var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * attempt);
                await Task.Delay(wait, ct);
                continue;
            }
            throw new SetupException($"Exchange Online ({cmdlet}): {ErrorMessage(text, res)}", res.StatusCode, cmdlet);
        }
    }

    /// <summary>Exchange-Fehler sehen so aus: „|Microsoft.Exchange…Exception|Eigentliche Meldung“.</summary>
    internal static string ErrorMessage(string text, HttpResponseMessage res)
    {
        string? message = null;
        try
        {
            if (JsonNode.Parse(text)?["error"] is JsonObject err)
                message = SetupHttp.Str(err["message"]) ?? SetupHttp.Str(err["details"]?[0]?["message"]);
        }
        catch (JsonException) { }
        message ??= string.IsNullOrWhiteSpace(text) ? $"{(int)res.StatusCode} {res.ReasonPhrase}" : text;
        var cut = message.LastIndexOf('|');
        return (cut >= 0 && cut < message.Length - 1 ? message[(cut + 1)..] : message).Trim();
    }
}
