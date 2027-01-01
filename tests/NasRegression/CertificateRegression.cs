using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LanLauncher.Client;

internal static class CertificateRegression
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=LAN Launcher Regression CA", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pem = Encoding.ASCII.GetBytes(root.ExportCertificatePem());
        var hash = LauncherCertificate.FileHash(pem);
        using var verified = LauncherCertificate.Verify(pem, hash.ToLowerInvariant());
        check(verified.RawData.SequenceEqual(root.RawData) && !verified.HasPrivateKey,
            "Matching independent SHA256 accepts a valid public selfsigned CA");

        void Reject(byte[] data, string expected, string message)
        {
            try
            {
                using var unused = LauncherCertificate.Verify(data, expected);
                throw new Exception("Invalid certificate accepted: " + message);
            }
            catch (Exception ex) when (ex is InvalidDataException or CryptographicException or FormatException)
            { check(true, message); }
        }
        Reject(pem, new string('0', 64), "Mismatched fingerprint cannot install");
        Reject(pem, "", "Missing independent fingerprint cannot install");
        var combined = Encoding.ASCII.GetBytes(root.ExportCertificatePem() + "\n" + root.ExportCertificatePem());
        Reject(combined, LauncherCertificate.FileHash(combined), "Multiple PEM certificates are rejected");
        var privateKey = Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem());
        Reject(privateKey, LauncherCertificate.FileHash(privateKey), "Private keys are rejected");

        var leafRequest = new CertificateRequest("CN=Not a CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var leaf = leafRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var leafPem = Encoding.ASCII.GetBytes(leaf.ExportCertificatePem());
        Reject(leafPem, LauncherCertificate.FileHash(leafPem), "A server leaf certificate cannot become a trusted root");
        using var huge = new MemoryStream(new byte[LauncherCertificate.MaximumBytes + 1]);
        try { await LauncherCertificate.ReadLimitedAsync(huge); throw new Exception("Oversized certificate accepted"); }
        catch (InvalidDataException) { check(true, "Oversized certificate download is rejected"); }
        check(LauncherCertificate.DownloadAddress("https://lanlauncherserver.local:8443").AbsoluteUri ==
            "http://lanlauncherserver.local:8080/api/tls/ca" &&
            LauncherCertificate.DownloadAddress("http://lanlauncherserver.local:9000").Port == 9000,
            "Certificate download uses only the configured server host and separate public HTTP endpoint");
        try { LauncherCertificate.DownloadAddress("http://user:pass@nas:8080"); throw new Exception("Credential-bearing URL accepted"); }
        catch (ArgumentException) { check(true, "URL containing credentials is rejected"); }
        // Do not change the Windows trust store in a regression test.
    }
}
