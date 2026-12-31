using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Companion.Protocol;
using Companion.Updater;

public sealed partial class DistributionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sealed-handoff-").FullName;
    private readonly string policy, bundle, target, procedure;
    private readonly DateTimeOffset time;
    private readonly Approval approval;
    private readonly DeliverySeal seal;

    private sealed class Clock(DateTimeOffset at) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => at;
    }

    public DistributionTests() : this(false) { }
    private DistributionTests(bool sameSetup, bool serviceChanged = true)
    {
        var practice = Practice.Create(Path.Combine(root, "synthetic"), serviceChanged);
        bundle = Path.Combine(practice, "inbox");
        var trust = Wire.Read<Trust>(Artifacts.Read(Path.Combine(practice, "trust.json")));
        time = DateTimeOffset.UtcNow;
        var example = Selection.Check(bundle, trust, Approval.Practice, time);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=Fictional order", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(time.AddMinutes(-1), time.AddHours(2));
        byte[] Sign(byte[] bytes)
        {
            var cms = new SignedCms(new ContentInfo(bytes));
            cms.ComputeSignature(new CmsSigner(cert) { IncludeOption = X509IncludeOption.EndCertOnly,
                DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1") }, true);
            return cms.Encode();
        }
        var evidenceRoot = Directory.CreateDirectory(Path.Combine(bundle, "receipts")).FullName;
        foreach (var id in Evidence.Required)
        {
            var bytes = Wire.Write(new { id, synthetic = true });
            File.WriteAllBytes(Path.Combine(evidenceRoot, id + ".bin"), bytes);
            example.Evidence.Receipts[id] = Wire.Digest(bytes);
        }
        var report = Wire.Write(example.Evidence with { Scope = Approval.Connected, UpgradeRoute = serviceChanged ? "reviewed" : "unchanged" });
        File.WriteAllBytes(Path.Combine(bundle, "evidence.json"), report);
        approval = example.Approval with { Scope = Approval.Connected, Destination = "fictional-channel",
            EvidenceSha256 = Wire.Digest(report), ApprovedUtc = time, EndUtc = time.AddHours(1),
            ObservationMinutes = 10, RecoveryMinutes = 10 };
        var signed = Sign(Wire.Write(approval));
        File.WriteAllBytes(Path.Combine(bundle, "approval.p7m"), signed);
        var config = new ReceiverPolicy(trust.PublisherSha256, Wire.Digest(cert.RawData), approval.Destination,
            "retained.json", example.After.BackendManifestSha256);
        File.Copy(Path.Combine(bundle, "baseline.json"), Path.Combine(root, "retained.json"));
        policy = Path.Combine(root, "policy.json");
        File.WriteAllBytes(policy, Wire.Write(config));
        target = Path.Combine(root, "target.json");
        procedure = Path.Combine(root, "procedure.json");
        var setup = "fictional setup"u8.ToArray();
        var remote = sameSetup ? DeliveryTests.Target with
        {
            PreviousSetupSha256 = Wire.Digest(setup), PreviousSetupBytes = setup.Length
        } : DeliveryTests.Target;
        File.WriteAllBytes(target, Wire.Write(remote));
        File.WriteAllBytes(procedure, Wire.Write(new { example = "procedure" }));
        File.WriteAllBytes(Path.Combine(bundle, "setup.bin"), setup);
        seal = new(DeliverySeal.Domain, approval.OperationId, Wire.Digest(signed), new string('F', 64),
            Wire.Digest(Artifacts.Read(Path.Combine(bundle, "stable.json"))), Wire.Digest(setup), setup.Length,
            Wire.Digest(Artifacts.Read(target)), Wire.Digest(Artifacts.Read(procedure)), 15, approval.EndUtc);
        File.WriteAllBytes(Path.Combine(bundle, "distribution.p7m"), Sign(Wire.Write(seal)));
    }

    [Fact]
    public void PreflightCoversTheFinalEnvelopeAndRemoteTargetWithoutStarting()
    {
        var check = Distribution.Check(policy, target, procedure, bundle);
        Assert.Equal(approval.OperationId, check.OperationId);
        Assert.Equal(seal.LastStart(approval), check.LatestStartUtc);
        Assert.Equal(seal.SetupSha256, check.SetupSha256);
        Assert.False(check.SafeToDisconnect);
        Assert.False(check.DeploymentAuthorized);
    }

    [Theory]
    [InlineData("target")]
    [InlineData("procedure")]
    [InlineData("approval.p7m")]
    [InlineData("distribution.p7m")]
    [InlineData("stable.json")]
    [InlineData("setup.bin")]
    [InlineData("receipts/oldNativeSignIn.bin")]
    public void ChangedInputFails(string name)
    {
        var path = name switch { "target" => target, "procedure" => procedure, _ => Path.Combine(bundle, name) };
        var bytes = File.ReadAllBytes(path);
        bytes[0] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => Distribution.Check(policy, target, procedure, bundle));
    }

    [Fact]
    public void InsufficientTimeForForwardWorkBlocksEvenWhenRecoveryFits()
    {
        var late = new Clock(seal.LastStart(approval));
        Assert.False(Receiver.Check(policy, bundle, late).SafeToDisconnect);
        Assert.Throws<InvalidDataException>(() => Distribution.Check(policy, target, procedure, bundle, late));
    }
    public void Dispose() => Directory.Delete(root, recursive: true);
}
