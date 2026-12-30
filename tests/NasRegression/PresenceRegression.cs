using System.Net;
using System.Net.Http;
using System.Text.Json;
using LanLauncher.Client;

internal static class PresenceRegression
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var session = new PresenceSession("https://test:8443", "admin1", "same-id", "test-admin-key");
        using var recovery = new Handler([404, 200, 200, 200]);
        using var http = new HttpClient(recovery);
        check(await PresenceReporter.ReportAsync(http, session, "Im Spiel", "game", default),
            "Lost player session is rejoined once");
        check(recovery.Paths.SequenceEqual(new[] { "/api/status", "/api/admin/check", "/api/join", "/api/status" }),
            "Recovery preserves admin authentication and retries the active game status");

        using var premature = new Handler([-1, 200]);
        using var retry = new HttpClient(premature);
        check(!await PresenceReporter.ReportAsync(retry, session, "Im Spiel", "game", default) &&
            premature.Paths.SequenceEqual(new[] { "/api/status", "/api/status" }),
            "Premature response is retried once without rejoining");

        using var denied = new Handler([404, 401]);
        using var rejected = new HttpClient(denied);
        try
        {
            await PresenceReporter.ReportAsync(rejected, session, "Im Spiel", "game", default);
            throw new Exception("Rejected admin was rejoined");
        }
        catch (HttpRequestException ex)
        {
            check(ex.StatusCode == HttpStatusCode.Unauthorized && denied.Paths.Count == 2,
                "Invalid admin key prevents automatic rejoin");
        }

        using var legacy = new Handler([404, 200, 200]);
        using var legacyHttp = new HttpClient(legacy);
        check(await PresenceReporter.ReportAsync(legacyHttp,
            new PresenceSession("http://test:8080", "player", "same-id", null), "Im Spiel", "game", default) &&
            legacy.Paths.SequenceEqual(new[] { "/api/status", "/api/join", "/api/status" }),
            "Legacy non-admin server rejoin remains available without credentials");

        using var missing = new Handler([404, 200, 200, 404]);
        using var missingHttp = new HttpClient(missing);
        try
        {
            await PresenceReporter.ReportAsync(missingHttp, session, "Im Spiel", "game", default);
            throw new Exception("Missing status endpoint was accepted");
        }
        catch (HttpRequestException ex)
        {
            check(ex.StatusCode == HttpStatusCode.NotFound && missing.Paths.Count == 4,
                "A still-missing status endpoint does not cause an endless rejoin loop");
        }
    }

    private sealed class Handler(int[] responses) : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var index = Paths.Count;
            Paths.Add(path);
            if (request.Headers.ConnectionClose != true || request.Headers.Contains(ServerNasLogin.HeaderName))
                throw new Exception("Presence requires fresh connection and no NAS credential request");
            var admin = request.RequestUri.Scheme == "https";
            if (request.Headers.Contains("X-Admin-Key") != (admin && path != "/api/status"))
                throw new Exception("Admin key sent on incorrect request");
            if (path == "/api/status" || path == "/api/join")
            {
                if (request.Content?.Headers.ContentLength is not > 0 ||
                    request.Headers.TransferEncodingChunked == true)
                    throw new Exception("JSON payload must be length-delimited");
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
                if (body.RootElement.GetProperty("clientId").GetString() != "same-id")
                    throw new Exception("Client identity changed");
                if (path == "/api/status" &&
                    (body.RootElement.GetProperty("status").GetString() != "Im Spiel" ||
                     body.RootElement.GetProperty("gameId").GetString() != "game"))
                    throw new Exception("Game presence changed");
                if (path == "/api/join" && body.RootElement.GetProperty("name").GetString() != (admin ? "admin1" : "player"))
                    throw new Exception("Login name changed");
            }
            if (responses[index] == -1) throw new HttpRequestException("Response ended prematurely");
            return new HttpResponseMessage((HttpStatusCode)responses[index])
            {
                Content = new StringContent(path == "/api/join"
                    ? admin ? """{"name":"admin1","role":"Admin","clientId":"same-id"}"""
                            : """{"name":"player","role":"User","clientId":"same-id"}"""
                    : "{}")
            };
        }
    }
}
