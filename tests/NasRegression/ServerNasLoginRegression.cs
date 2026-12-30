using System.Net;
using System.Net.Http;
using System.Text.Json;
using LanLauncher.Client;

static class ServerNasLoginRegression
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string share = @"\\nas\Daten\LAN";
        const string password = "Synthetic demo password ";
        using var join = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            name = "player",
            nasLogin = new { mode = "automatic", username = "launcher_admin", share, password }
        }));
        var login = ServerNasLogin.Parse(join.RootElement, true)!;
        check(login.PasswordForShare(share) == password && login.PasswordForShare(share.ToUpperInvariant()) == password,
            "HTTPS login provides the shared password without normalizing its contents");
        check(!login.ToString().Contains(password), "Server NAS credentials are redacted from ToString");
        void Reject(ServerNasLogin? candidate, string requestedShare, string message)
        {
            try
            {
                candidate!.PasswordForShare(requestedShare);
                throw new Exception(message + ": unexpected password or manual fallback");
            }
            catch (IOException) { check(true, message); }
        }
        Reject(login, @"\\another\Daten", "A different NAS target cannot receive the password");
        Reject(ServerNasLogin.Parse(join.RootElement, false), share, "HTTP response cannot supply automatic NAS credentials");
        using var old = JsonDocument.Parse("""{"name":"old"}""");
        check(ServerNasLogin.Parse(old.RootElement, false) is null, "Legacy server remains compatible");
        using var manual = JsonDocument.Parse("""{"nasLogin":{"mode":"manual"}}""");
        check(ServerNasLogin.Parse(manual.RootElement, true)!.PasswordForShare(share) is null,
            "Unconfigured server retains manual login");
        using var unavailable = JsonDocument.Parse("""{"nasLogin":{"mode":"unavailable"}}""");
        Reject(ServerNasLogin.Parse(unavailable.RootElement, true), share, "Unavailable automatic login does not ask for password");
        using var foreign = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            nasLogin = new { mode = "automatic", username = "other", share, password }
        }));
        Reject(ServerNasLogin.Parse(foreign.RootElement, true), share, "Server cannot select a different SMB account");

        using var modern = new HttpClient(new HealthHandler(true));
        using var legacy = new HttpClient(new HealthHandler(false));
        check(await ServerNasLogin.DiscoverHttpsAsync(modern, "http://nas-server:8080") == "https://nas-server:8443",
            "HTTP port discovery upgrades same host before login");
        check(await ServerNasLogin.DiscoverHttpsAsync(legacy, "http://nas-server:8080") == "http://nas-server:8080",
            "HTTP-only server address remains unchanged");
        check(await ServerNasLogin.DiscoverHttpsAsync(legacy, "https://nas-server:8443") == "https://nas-server:8443",
            "Explicit HTTPS never falls back to HTTP");
    }

    private sealed class HealthHandler(bool secure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath != "/api/health" || request.Headers.Contains("X-Admin-Key"))
                throw new Exception("Discovery must not send admin credentials");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(secure
                    ? """{"status":"ok","service":"LAN Launcher Pi","httpsPort":8443}"""
                    : """{"status":"ok"}""")
            });
        }
    }
}
