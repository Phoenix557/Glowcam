using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Glowcam.Server;

/// <summary>
/// Self-signed TLS certificate for the phone page. Phones only allow camera
/// access on https, so one is required; the phone accepts the warning once.
/// Stored in %LOCALAPPDATA%\Glowcam\glowcam.pfx and reused for 2 years.
/// </summary>
public static class Certificates
{
    public static X509Certificate2 LoadOrCreate()
    {
        Directory.CreateDirectory(AppConfig.DataDirectory);
        var path = Path.Combine(AppConfig.DataDirectory, "glowcam.pfx");

        if (File.Exists(path))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(path, password: null, X509KeyStorageFlags.Exportable);
                if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddDays(7)) return existing;
                existing.Dispose();
            }
            catch (CryptographicException)
            {
                // Corrupt or unreadable: fall through and make a new one.
            }
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Glowcam", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in Network.LanAddresses()) san.AddIpAddress(IPAddress.Parse(ip));
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], critical: false)); // server authentication

        using var created = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(2));
        // Round-trip through PFX: SslStream on Windows can't use the ephemeral
        // key CreateSelfSigned returns.
        var pfx = created.Export(X509ContentType.Pfx);
        File.WriteAllBytes(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.Exportable);
    }
}
