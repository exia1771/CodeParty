using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HarnessHub.Service;

internal static class WorkerTransport
{
    public const string CertificateEnvironment = "HARNESSHUB_WORKER_CERTIFICATE";

    public static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HarnessHub private tenant worker", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
    }

    public static X509Certificate2 TakeFromEnvironment()
    {
        var encoded = Environment.GetEnvironmentVariable(CertificateEnvironment);
        Environment.SetEnvironmentVariable(CertificateEnvironment, null);
        if (encoded is null || encoded.Length > 16384)
            throw new InvalidOperationException("The private worker certificate is missing or invalid.");
        // Schannel on supported Windows builds cannot serve TLS with EphemeralKeySet.
        // UserKeySet without PersistKeySet lets the OS manage a temporary key container;
        // disposing the certificate removes it. Linux keeps the key entirely ephemeral.
        var storage = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
        var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(encoded), null, storage);
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException("The worker certificate has no private key.");
        }
        return certificate;
    }

    public static HttpClient CreatePinnedClient(byte[] expectedCertificateHash)
    {
        var fingerprint = expectedCertificateHash.ToArray();
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && CryptographicOperations.FixedTimeEquals(
                        SHA256.HashData(certificate.GetRawCertData()), fingerprint)
            }
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
