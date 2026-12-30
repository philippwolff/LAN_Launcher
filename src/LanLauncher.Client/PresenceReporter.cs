using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LanLauncher.Shared;

namespace LanLauncher.Client;

// Keep the exact successful login identity, independent of edits to the login form.
internal sealed class PresenceSession(string server, string name, string clientId, string? adminKey)
{
    internal string Server { get; } = server;
    internal string Name { get; } = name;
    internal string ClientId { get; } = clientId;
    internal string? AdminKey { get; } = adminKey;
}

internal static class PresenceReporter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Known length, fresh connection: also works with the Pi's HTTP/1.0 response.
    internal static HttpRequestMessage JsonPost<T>(string endpoint, T data)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Headers.ConnectionClose = true;
        return request;
    }

    private static async Task<HttpStatusCode> SendStatusAsync(HttpClient http, PresenceSession session,
        StatusRequest status, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = JsonPost(session.Server + "/api/status", status);
                using var response = await http.SendAsync(request, token);
                return response.StatusCode;
            }
            catch (HttpRequestException ex) when (attempt == 0 && ex.StatusCode is null && !token.IsCancellationRequested)
            {
                // A heartbeat is idempotent; retry once if a connection closes prematurely.
                await Task.Delay(150, token);
            }
        }
    }

    internal static async Task<bool> ReportAsync(HttpClient http, PresenceSession session,
        string status, string? gameId, CancellationToken token)
    {
        var requestStatus = new StatusRequest(session.ClientId, status, gameId);
        var code = await SendStatusAsync(http, session, requestStatus, token);
        if (code != HttpStatusCode.NotFound)
        {
            EnsureSuccess(code, "Status");
            return false;
        }

        // A server restart can discard the in-memory player list. Rejoin once,
        // with the same identity and role; never ask for or resend the NAS password.
        if (session.AdminKey is not null)
        {
            using var check = new HttpRequestMessage(HttpMethod.Get, session.Server + "/api/admin/check");
            check.Headers.ConnectionClose = true;
            check.Headers.Add("X-Admin-Key", session.AdminKey);
            using var checkedAdmin = await http.SendAsync(check, token);
            EnsureSuccess(checkedAdmin.StatusCode, "Admin-Wiederanmeldung");
        }

        using var join = JsonPost(session.Server + "/api/join", new JoinRequest(session.Name, session.ClientId));
        if (session.AdminKey is not null) join.Headers.Add("X-Admin-Key", session.AdminKey);
        using var joined = await http.SendAsync(join, token);
        EnsureSuccess(joined.StatusCode, "Wiederanmeldung");
        var identity = await joined.Content.ReadFromJsonAsync<JoinResponse>(cancellationToken: token);
        if (identity is null || identity.ClientId != session.ClientId ||
            !string.Equals(identity.Name, session.Name, StringComparison.Ordinal))
            throw new HttpRequestException("Wiederanmeldung: Server meldet eine abweichende Client-Identität.");
        EnsureSuccess(await SendStatusAsync(http, session, requestStatus, token), "Status nach Wiederanmeldung");
        return true;
    }

    private static void EnsureSuccess(HttpStatusCode code, string operation)
    {
        if ((int)code is < 200 or >= 300)
            throw new HttpRequestException($"{operation}: HTTP {(int)code}.", null, code);
    }
}
