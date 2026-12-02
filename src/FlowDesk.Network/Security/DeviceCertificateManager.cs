using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FlowDesk.Network.Security;

/// <summary>
/// Manages persistent per-device ECDSA P-256 certificates protected at rest via Windows DPAPI.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DeviceCertificateManager
{
    public X509Certificate2 Certificate { get; }
    public string ThumbprintSha256 { get; }

    private DeviceCertificateManager(X509Certificate2 cert)
    {
        Certificate = cert;
        ThumbprintSha256 = Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256));
    }

    public static DeviceCertificateManager LoadOrCreate(Guid deviceId, string deviceName, string storageDirectory)
    {
        Directory.CreateDirectory(storageDirectory);
        string certPath = Path.Combine(storageDirectory, "device-identity.pfx.dpapi");

        if (File.Exists(certPath))
        {
            try
            {
                byte[] encrypted = File.ReadAllBytes(certPath);
                byte[] pfxBytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                var loaded = X509CertificateLoader.LoadPkcs12(
                    pfxBytes,
                    password: (string?)null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

                if (loaded.NotAfter > DateTime.UtcNow.AddDays(30) && loaded.HasPrivateKey)
                {
                    return new DeviceCertificateManager(loaded);
                }
                loaded.Dispose();
            }
            catch
            {
                // Fall through and regenerate if corrupt or expired
            }
        }

        var created = CreateSelfSigned(deviceId, deviceName);
        byte[] exported = created.Export(X509ContentType.Pkcs12);
        byte[] protectedBytes = ProtectedData.Protect(exported, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(certPath, protectedBytes);

        return new DeviceCertificateManager(created);
    }

    private static X509Certificate2 CreateSelfSigned(Guid deviceId, string deviceName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string safeName = string.IsNullOrWhiteSpace(deviceName) ? "FlowDesk-Peer" : deviceName;

        var dnBuilder = new X500DistinguishedNameBuilder();
        dnBuilder.AddCommonName($"{safeName} ({deviceId:N})");
        dnBuilder.AddOrganizationName("FlowDesk");

        var req = new CertificateRequest(
            dnBuilder.Build(),
            ecdsa,
            HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement,
            critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [
                new Oid("1.3.6.1.5.5.7.3.1"), // Server Authentication
                new Oid("1.3.6.1.5.5.7.3.2")  // Client Authentication
            ],
            critical: false));

        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddYears(5);
        using var cert = req.CreateSelfSigned(notBefore, notAfter);

        // Re-load as UserKeySet so SslStream on Windows can access the private key seamlessly
        byte[] pfx = cert.Export(X509ContentType.Pkcs12);
        return X509CertificateLoader.LoadPkcs12(
            pfx,
            password: (string?)null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }
}
