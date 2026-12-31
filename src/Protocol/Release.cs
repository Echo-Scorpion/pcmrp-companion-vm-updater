using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Companion.Protocol;

public static class Wire
{
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 24,
        WriteIndented = false
    };

    public static byte[] Write<T>(T data) => JsonSerializer.SerializeToUtf8Bytes(data, Format);

    public static T Read<T>(byte[] data, int limit = 262144)
    {
        Require(data.Length > 0 && data.Length <= limit, "Record size outside limits.");
        try
        {
            return JsonSerializer.Deserialize<T>(data, Format) ?? throw new InvalidDataException("Empty record.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid " + typeof(T).Name + " record.", ex); }
    }

    public static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidDataException(reason);
    }

    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string Digest(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    public static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
    public static bool Revision(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigitLower)
        && value.Any(c => c != '0');
    public static bool VersionString(string? value) => value is { Length: <= 14 }
        && Regex.IsMatch(value, @"\A(0|[1-9][0-9]{0,3})(\.(0|[1-9][0-9]{0,3})){2}\z");

    public static byte[] VerifiedCms(byte[] raw, string pin)
    {
        Require(Hash(pin) && raw.Length is > 0 and <= 131072, "Missing publisher or invalid signature size.");
        try
        {
            var cms = new SignedCms();
            cms.Decode(raw);
            Require(cms.SignerInfos.Count == 1 && !cms.Detached, "Expected one attached signature.");
            var signer = cms.SignerInfos[0];
            var cert = signer.Certificate ?? throw new InvalidDataException("Missing signing certificate.");
            Require(signer.DigestAlgorithm.Value == "2.16.840.1.101.3.4.2.1"
                && cert.GetCertHashString(HashAlgorithmName.SHA256) == pin, "Unrecognized signer or digest.");
            cms.CheckSignature(verifySignatureOnly: true);
            var now = DateTime.UtcNow;
            Require(now >= cert.NotBefore.ToUniversalTime() && now <= cert.NotAfter.ToUniversalTime(),
                "Signing certificate is outside its validity period.");
            return cms.ContentInfo.Content;
        }
        catch (CryptographicException ex) { throw new InvalidDataException("CMS signature failed.", ex); }
    }
}

public sealed record Release(string Schema, string Channel, string Version, long InstallerBytes,
    string InstallerSha256, string ExecutableSha256, string BackendSha256, string BackendManifestSha256)
{
    public const string Product = "pcmrp-companion-windows-x64-1";
    public const long InstallerLimit = 1L << 30;
    private sealed record SignedEnvelope(byte[] SignedRelease);

    public static Release Read(byte[] envelope, string publisher, string channel)
    {
        var signed = Wire.Read<SignedEnvelope>(envelope, 65536);
        var r = Wire.Read<Release>(Wire.VerifiedCms(signed.SignedRelease, publisher));
        Wire.Require(r.Schema == Product && channel is "stable" or "candidate" && r.Channel == channel,
            "Unexpected release product or channel.");
        Wire.Require(Wire.VersionString(r.Version) && r.InstallerBytes is > 0 and <= InstallerLimit
            && Wire.Hash(r.InstallerSha256) && Wire.Hash(r.ExecutableSha256)
            && Wire.Hash(r.BackendSha256) && Wire.Hash(r.BackendManifestSha256),
            "Invalid release version, length or fingerprint.");
        return r;
    }

    public void RequirePromotion(Release stable)
    {
        Wire.Require(Channel == "candidate" && stable == this with { Channel = "stable" },
            "Stable and trial payloads differ.");
    }

    public bool ChangesService(Release previous)
    {
        Wire.Require(previous.Channel == "stable" && Channel == "candidate"
            && System.Version.Parse(Version) > System.Version.Parse(previous.Version),
            "The candidate must advance the stable version.");
        return previous.BackendSha256 != BackendSha256 || previous.BackendManifestSha256 != BackendManifestSha256;
    }
}
