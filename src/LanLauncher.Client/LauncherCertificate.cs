using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace LanLauncher.Client;

internal static class LauncherCertificate
{
    internal const int MaximumBytes = 64 * 1024;

    internal static Uri DownloadAddress(string server)
    {
        var address = server.Trim();
        if (!address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            address = "http://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Bitte oben die LAN-Launcher-Serveradresse ohne Zugangsdaten eingeben.");
        // Only the public CA file is fetched over HTTP, independently verified before import.
        // Never send an admin key, NAS password or other login data via this client.
        return new UriBuilder(uri) { Scheme = "http", Port = uri.Scheme == "https" ? 8080 : uri.Port,
            Path = "/api/tls/ca" }.Uri;
    }

    internal static async Task<byte[]> DownloadAsync(string server, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler
            { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(15) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await client.GetAsync(DownloadAddress(server),
            HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new IOException("Der Server bietet kein öffentliches LAN-Launcher-Zertifikat an. Bitte die CA-Datei vom Administrator auswählen.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBytes)
            throw new InvalidDataException("Die Zertifikatdatei ist zu groß.");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        return await ReadLimitedAsync(stream, deadline.Token);
    }

    internal static async Task<byte[]> ReadLimitedAsync(Stream stream, CancellationToken token = default)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (output.Length + count > MaximumBytes)
                throw new InvalidDataException("Die Zertifikatdatei ist zu groß.");
            output.Write(buffer, 0, count);
        }
        if (output.Length == 0) throw new InvalidDataException("Die Zertifikatdatei ist leer.");
        return output.ToArray();
    }

    internal static string FileHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static X509Certificate2 Verify(byte[] bytes, string expectedHash)
    {
        if (bytes.Length is 0 or > MaximumBytes)
            throw new InvalidDataException("Ungültige Größe der Zertifikatdatei.");
        var expected = expectedHash.Trim();
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("Bitte den 64-stelligen SHA-256-Dateihash des Administrators eingeben.");
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(expected)))
            throw new InvalidDataException("Der SHA-256-Dateihash stimmt nicht überein. Das Zertifikat wird nicht installiert.");

        // Exactly one public certificate (DER or PEM). Reject containers, keys and extra PEM blocks.
        byte[] der;
        if (bytes[0] == 0x30) der = bytes;
        else
        {
            var match = Regex.Match(Encoding.ASCII.GetString(bytes),
                @"\A\s*-----BEGIN CERTIFICATE-----\s*([A-Za-z0-9+/=\s]+)-----END CERTIFICATE-----\s*\z",
                RegexOptions.CultureInvariant);
            if (!match.Success) throw new InvalidDataException("Nur eine einzelne öffentliche CA-Zertifikatdatei ist zulässig.");
            der = Convert.FromBase64String(match.Groups[1].Value);
        }
        var certificate = X509CertificateLoader.LoadCertificate(der);
        try
        {
            if (!certificate.RawData.AsSpan().SequenceEqual(der) || certificate.HasPrivateKey ||
                !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ||
                !certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority) ||
                !certificate.Extensions.OfType<X509KeyUsageExtension>().Any(extension =>
                    extension.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign)) ||
                DateTime.Now < certificate.NotBefore || DateTime.Now > certificate.NotAfter)
                throw new InvalidDataException("Die Datei ist kein gültiges selbst ausgestelltes CA-Zertifikat mit Zertifikats-Signierrecht.");

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(certificate);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            if (!chain.Build(certificate) || chain.ChainElements.Count != 1)
                throw new InvalidDataException("Das CA-Zertifikat ist nicht als gültige selbstsignierte Vertrauenswurzel prüfbar.");
            return certificate;
        }
        catch { certificate.Dispose(); throw; }
    }

    internal static void InstallVerified(X509Certificate2 certificate)
    {
        // Called only after verification and explicit UI consent. The Windows user store
        // is used by existing HttpClients, with ordinary hostname/expiry/chain verification.
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        var hash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (!store.Certificates.Cast<X509Certificate2>().Any(candidate =>
                candidate.GetCertHashString(HashAlgorithmName.SHA256) == hash))
            store.Add(certificate);
        if (!store.Certificates.Cast<X509Certificate2>().Any(candidate =>
                candidate.GetCertHashString(HashAlgorithmName.SHA256) == hash))
            throw new IOException("Windows hat das Zertifikat nicht übernommen.");
    }
}
