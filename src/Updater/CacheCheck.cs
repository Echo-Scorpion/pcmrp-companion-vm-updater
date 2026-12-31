using Companion.Protocol;

namespace Companion.Updater;

public static class CacheCheck
{
    public static CacheReport Review(string policyPath, string cache, string candidateSha256, string stableSha256,
        string setupSha256)
    {
        var folder = Path.GetFullPath(cache);
        Receiver.OutsideDelivery(folder, Path.GetFullPath(policyPath));
        using var policyHold = Artifacts.Open(policyPath, 262144);
        var raw = Artifacts.Read(policyPath);
        var policy = Wire.Read<ReceiverPolicy>(raw);
        Wire.Require(policy.PublisherSha256 != policy.OperatorSha256 && Wire.Hash(policy.OperatorSha256)
            && policy.Destination != Practice.Destination && !string.IsNullOrWhiteSpace(policy.Destination),
            "Use the receiving host policy.");
        var retained = Path.GetFullPath(policy.CurrentRecord, Path.GetDirectoryName(Path.GetFullPath(policyPath))!);
        Receiver.OutsideDelivery(folder, retained);
        using var baseline = Artifacts.Open(retained, 65536);
        var pin = Wire.Digest(baseline);
        var result = PayloadCache.Verify(cache, policy.PublisherSha256, policy.ReviewedManifestSha256, pin,
            candidateSha256, stableSha256, setupSha256);
        Wire.Require(Artifacts.Read(policyPath).SequenceEqual(raw)
            && Wire.Digest(Artifacts.Read(retained, 65536)) == pin, "Receiver inputs changed.");
        return result;
    }
}
