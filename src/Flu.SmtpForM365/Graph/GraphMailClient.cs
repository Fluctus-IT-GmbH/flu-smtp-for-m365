using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flu.SmtpForM365.Configuration;

namespace Flu.SmtpForM365.Graph;

/// <summary>Fehlerantwort von Microsoft Graph.</summary>
public sealed class GraphException(HttpStatusCode status, string code, string message, TimeSpan? retryAfter)
    : Exception($"Graph {(int)status} {code}: {message}")
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public string GraphMessage { get; } = message;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>Vorübergehende Fehler werden später wiederholt, alle anderen sind endgültig.</summary>
    public bool IsTransient => Status switch
    {
        HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.Unauthorized => true,
        >= HttpStatusCode.InternalServerError => true,
        _ => Code is "ApplicationThrottled" or "MailboxConcurrency" or "ErrorServerBusy" or "ErrorTimeoutExpired",
    };
}

/// <summary>Schlanker Graph-Client nur für die Mail-Endpunkte, die das Relay braucht.</summary>
public sealed class GraphMailClient(HttpClient http, ITokenProvider tokens, SettingsStore settings)
{
    private Uri Base => new(settings.Current.Graph.GraphBaseUrl);

    private static string U(string mailbox) => "users/" + Uri.EscapeDataString(mailbox);

    /// <summary>Sendet eine fertige MIME-Nachricht (bis ca. 4 MB Anfragegröße). Braucht Mail.Send.</summary>
    public async Task SendMimeAsync(string mailbox, byte[] mime, CancellationToken ct)
    {
        var content = new StringContent(Convert.ToBase64String(mime), Encoding.ASCII);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Base, $"{U(mailbox)}/sendMail")) { Content = content };
        using var res = await SendAsync(req, ct);
    }

    public async Task<string> CreateDraftAsync(string mailbox, JsonObject message, CancellationToken ct)
    {
        using var req = JsonRequest(HttpMethod.Post, $"{U(mailbox)}/messages", message);
        using var res = await SendAsync(req, ct);
        var json = await ReadJsonAsync(res, ct);
        return json["id"]?.GetValue<string>() ?? throw new InvalidOperationException("Graph hat keine Entwurfs-ID geliefert.");
    }

    public async Task AddAttachmentAsync(string mailbox, string draftId, JsonObject attachment, CancellationToken ct)
    {
        using var req = JsonRequest(HttpMethod.Post, $"{U(mailbox)}/messages/{Uri.EscapeDataString(draftId)}/attachments", attachment);
        using var res = await SendAsync(req, ct);
    }

    public async Task<Uri> CreateUploadSessionAsync(string mailbox, string draftId, JsonObject attachmentItem, CancellationToken ct)
    {
        var body = new JsonObject { ["AttachmentItem"] = attachmentItem };
        using var req = JsonRequest(HttpMethod.Post, $"{U(mailbox)}/messages/{Uri.EscapeDataString(draftId)}/attachments/createUploadSession", body);
        using var res = await SendAsync(req, ct);
        var json = await ReadJsonAsync(res, ct);
        var url = json["uploadUrl"]?.GetValue<string>() ?? throw new InvalidOperationException("Graph hat keine Upload-Adresse geliefert.");
        return new Uri(url);
    }

    /// <summary>
    /// Lädt einen Anhang blockweise hoch. Die Upload-Adresse ist vorab signiert und
    /// bekommt bewusst kein Zugriffstoken mitgeschickt.
    /// </summary>
    public async Task UploadAsync(Uri uploadUrl, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var total = content.Length;
        var offset = 0;
        while (offset < total)
        {
            var len = Math.Min(RelayLimits.UploadChunkBytes, total - offset);
            using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = new ReadOnlyMemoryContent(content.Slice(offset, len)),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            req.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + len - 1, total);
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw await ToExceptionAsync(res, ct);
            offset += len;
        }
    }

    public async Task SendDraftAsync(string mailbox, string draftId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Base, $"{U(mailbox)}/messages/{Uri.EscapeDataString(draftId)}/send"));
        using var res = await SendAsync(req, ct);
    }

    public async Task<bool> MessageExistsAsync(string mailbox, string messageId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(Base, $"{U(mailbox)}/messages/{Uri.EscapeDataString(messageId)}?$select=id,isDraft"));
        try
        {
            using var res = await SendAsync(req, ct);
            var json = await ReadJsonAsync(res, ct);
            return json["isDraft"]?.GetValue<bool>() ?? true;
        }
        catch (GraphException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task DeleteMessageAsync(string mailbox, string messageId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, new Uri(Base, $"{U(mailbox)}/messages/{Uri.EscapeDataString(messageId)}"));
        try { using var res = await SendAsync(req, ct); }
        catch (GraphException ex) when (ex.Status == HttpStatusCode.NotFound) { }
    }

    /// <summary>Liest die App-Rollen aus einem frischen Token (für die Rechteprüfung in der Oberfläche).</summary>
    public async Task<IReadOnlyList<string>> GetTokenRolesAsync(CancellationToken ct)
    {
        var token = await tokens.GetTokenAsync(ct);
        var parts = token.Split('.');
        if (parts.Length < 2) return [];
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        return doc.RootElement.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array
            ? roles.EnumerateArray().Select(r => r.GetString() ?? "").Where(r => r.Length > 0).ToList()
            : [];
    }

    private HttpRequestMessage JsonRequest(HttpMethod method, string path, JsonNode body) => new(method, new Uri(Base, path))
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(ct));
        var res = await http.SendAsync(req, ct);
        if (res.IsSuccessStatusCode) return res;
        using (res) throw await ToExceptionAsync(res, ct);
    }

    private static async Task<JsonNode> ReadJsonAsync(HttpResponseMessage res, CancellationToken ct) =>
        JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) ?? new JsonObject();

    private static async Task<GraphException> ToExceptionAsync(HttpResponseMessage res, CancellationToken ct)
    {
        string code = res.StatusCode.ToString(), message = res.ReasonPhrase ?? "";
        try
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(body) && JsonNode.Parse(body)?["error"] is JsonObject err)
            {
                code = err["code"]?.GetValue<string>() ?? code;
                message = err["message"]?.GetValue<string>() ?? message;
            }
        }
        catch (JsonException) { }

        TimeSpan? retry = res.Headers.RetryAfter switch
        {
            { Delta: { } d } => d,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => null,
        };
        return new GraphException(res.StatusCode, code, message, retry);
    }
}
