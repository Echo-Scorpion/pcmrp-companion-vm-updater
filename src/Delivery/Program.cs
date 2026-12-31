using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Identity;
using Companion.Protocol;

namespace Companion.Delivery;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--service"] && OperatingSystem.IsWindows())
            return DeliveryService.Host();

        if (args is not ["check-folder", var path] || !OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Usage on Windows: Companion.Delivery check-folder TARGET.json | --service");
            return 2;
        }
        try
        {
            var target = Wire.Read<SetupTarget>(Artifacts.Read(path, 16384));
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var observed = await CheckAsync(target, _ => { }, stop.Token);
            Console.OpenStandardOutput().Write(Wire.Write(new { status = "VerifiedReadOnly",
                observed, target.CertificateSha256, target.ClientId, published = false, deploymentStarted = false }));
            return 0;
        }
        catch (Exception ex)
        {
            // Never expose transfer URLs, token material or response bodies.
            Console.Error.WriteLine("Check held (" + ex.GetType().Name + ").");
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static Task<SetupObservation> CheckAsync(SetupTarget target, Action<long> progress,
        CancellationToken token) => WithClientAsync(target, client => client.CheckAsync(token, progress));

    [SupportedOSPlatform("windows")]
    internal static async Task<T> WithClientAsync<T>(SetupTarget target, Func<SetupClient, Task<T>> use,
        bool publication = false)
    {
        target.Check();
        using var cert = MachineIdentity(target.CertificateSha256);
        var credential = new ClientCertificateCredential(target.TenantId.ToString("D"),
            target.ClientId.ToString("D"), cert, new ClientCertificateCredentialOptions
            {
                AuthorityHost = AzureAuthorityHosts.AzurePublicCloud,
                SendCertificateChain = false,
                Retry = { MaxRetries = 2, NetworkTimeout = TimeSpan.FromSeconds(30) }
            });
        using var client = new SetupClient(target,
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false,
                UseDefaultCredentials = false }) { Timeout = TimeSpan.FromMinutes(2) },
            async ct =>
            {
                var result = await credential.GetTokenAsync(new TokenRequestContext(
                    ["https://graph.microsoft.com/.default"]), ct);
                return result.Token;
            }, publication);
        return await use(client);
    }

    [SupportedOSPlatform("windows")]
    private static X509Certificate2 MachineIdentity(string pin)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var cert = store.Certificates.Single(c => c.GetCertHashString(HashAlgorithmName.SHA256) == pin);
        try
        {
            var now = DateTime.UtcNow;
            Wire.Require(cert.NotBefore.ToUniversalTime() <= now && now < cert.NotAfter.ToUniversalTime()
                && cert.HasPrivateKey
                && cert.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages == X509KeyUsageFlags.DigitalSignature
                && cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>()
                    .Single().Value == "1.3.6.1.5.5.7.3.2"
                && !cert.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority,
                "Unexpected machine identity.");
            using var key = cert.GetRSAPrivateKey();
            Wire.Require(key is RSACng rsa && rsa.KeySize >= 3072 && rsa.Key.IsMachineKey
                && rsa.Key.ExportPolicy == CngExportPolicies.None && rsa.Key.KeyUsage == CngKeyUsages.Signing,
                "Machine key policy changed.");
            return cert;
        }
        catch { cert.Dispose(); throw; }
    }
}
