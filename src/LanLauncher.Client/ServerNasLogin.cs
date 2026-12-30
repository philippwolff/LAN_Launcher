using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace LanLauncher.Client;

/// <summary>NAS credentials returned only by a successful, certificate-validated HTTPS join.</summary>
internal sealed class ServerNasLogin
{
    internal const string HeaderName = "X-LANLauncher-NAS-Auth";
    private readonly string mode;
    private readonly string? share;
    private readonly string? password;

    private ServerNasLogin(string mode, string? share = null, string? password = null)
    {
        this.mode = mode;
        this.share = share;
        this.password = password;
    }

    /// <summary>Return the secret only for the exact NAS advertised at login.</summary>
    internal string? PasswordForShare(string target)
    {
        if (mode == "manual") return null;
        if (mode == "httpsRequired")
            throw new IOException("Die automatische NAS-Anmeldung benötigt HTTPS. Bitte Server und HTTPS-Zertifikat prüfen und erneut verbinden.");
        if (mode != "automatic" || password is null)
            throw new IOException("Das NAS-Passwort für Clients ist auf dem Server nicht verfügbar. Bitte den Administrator informieren und erneut verbinden.");
        if (!string.Equals(share, target, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Das NAS-Ziel hat sich seit der Anmeldung geändert. Bitte erneut beim Server anmelden.");
        return password;
    }

    public override string ToString() => "Server-NAS-Anmeldung";

    internal static async Task<string> DiscoverHttpsAsync(HttpClient client, string address)
    {
        var uri = new Uri(address, UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new IOException("Bitte eine HTTP- oder HTTPS-Serveradresse eingeben.");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new IOException("Die Serveradresse darf keine Zugangsdaten, Abfrageparameter oder Fragmente enthalten.");
        if (uri.Scheme == Uri.UriSchemeHttps) return address;
        // Discover the optional native TLS listener before sending any login/admin key.
        // Keep the host from the entered address, and use normal system certificate validation.
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var response = await client.GetAsync(address.TrimEnd('/') + "/api/health",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return address;
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            var data = json.RootElement;
            if (data.ValueKind == JsonValueKind.Object &&
                ReadString(data, "service") == "LAN Launcher Pi" &&
                data.TryGetProperty("httpsPort", out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var port) && port is >= 1 and <= 65535)
                return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = port }.Uri.AbsoluteUri.TrimEnd('/');
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // HTTP-only or older Windows servers retain their previous login behavior.
            // A discovered HTTPS address is never retried via HTTP after a TLS failure.
        }
        return address;
    }

    internal static async Task<ServerNasLogin?> ReadAsync(HttpResponseMessage response, bool secureTransport)
    {
        try
        {
            using var body = await response.Content.ReadAsStreamAsync();
            using var json = await JsonDocument.ParseAsync(body);
            return Parse(json.RootElement, secureTransport);
        }
        catch (JsonException)
        {
            // Older servers may return an empty or non-JSON success response.
            // Never include potentially sensitive response content in an error or log.
            return secureTransport ? new("unavailable") : null;
        }
    }

    internal static ServerNasLogin? Parse(JsonElement body, bool secureTransport)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("nasLogin", out var login))
            return null;
        if (login.ValueKind != JsonValueKind.Object) return new("unavailable");
        var mode = ReadString(login, "mode");
        if (mode == "manual" || mode == "httpsRequired") return new(mode);
        if (mode != "automatic") return new("unavailable");
        // Even a forged or malformed HTTP response cannot supply an SMB password.
        if (!secureTransport) return new("httpsRequired");
        var account = ReadString(login, "username");
        var share = ReadString(login, "share");
        var password = ReadString(login, "password");
        if (account != NasShareConnection.AccountName || string.IsNullOrWhiteSpace(share) ||
            !share.StartsWith(@"\\", StringComparison.Ordinal) || string.IsNullOrEmpty(password) ||
            password.Length > 1024 || password.Any(c => c < 32 || c == 127))
            return new("unavailable");
        return new("automatic", share, password);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
