using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Companion.Protocol;
using Companion.Updater;
using Companion.Dispatch;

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
    private DistributionTests(bool sameSetup, bool serviceChanged = true, bool staged = false,
        int duration = 60, int budget = 15, string scope = DeliverySeal.Domain)
    {
        var practice = Practice.Create(Path.Combine(root, "synthetic"), serviceChanged);
        bundle = Path.Combine(practice, "inbox");
        var trust = Wire.Read<Trust>(Artifacts.Read(Path.Combine(practice, "trust.json")));
        time = DateTimeOffset.UtcNow;
        var example = Selection.Check(bundle, trust, Approval.Practice, time);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=Fictional order", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(time.AddMinutes(-1), time.AddHours(4));
        byte[] Sign(byte[] bytes)
        {
            var cms = new SignedCms(new ContentInfo(bytes));
            cms.ComputeSignature(new CmsSigner(cert) { IncludeOption = X509IncludeOption.EndCertOnly,
                DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1") }, true);
            return cms.Encode();
        }
        var evidenceRoot = Directory.CreateDirectory(Path.Combine(bundle, "receipts")).FullName;
        string[] isolated = ["sourceChecks", "publisher", "desktopLifecycle", "priorCompatibility",
            "candidateCompatibility", "recovery", "affectedWorkflows", "operatorReview"];
        example.Evidence.Receipts.Clear();
        foreach (var id in staged ? isolated : Evidence.Required)
        {
            var bytes = Wire.Write(new { id, synthetic = true });
            File.WriteAllBytes(Path.Combine(evidenceRoot, id + ".bin"), bytes);
            example.Evidence.Receipts[id] = Wire.Digest(bytes);
        }
        var report = Wire.Write(example.Evidence with { Scope = Approval.Connected,
            UpgradeRoute = staged ? "staged" : serviceChanged ? "reviewed" : "unchanged" });
        File.WriteAllBytes(Path.Combine(bundle, "evidence.json"), report);
        approval = example.Approval with { Scope = Approval.Connected, Destination = "fictional-channel",
            EvidenceSha256 = Wire.Digest(report), ApprovedUtc = time, EndUtc = time.AddMinutes(duration),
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
        seal = new(scope, approval.OperationId, Wire.Digest(signed), new string('F', 64),
            Wire.Digest(Artifacts.Read(Path.Combine(bundle, "stable.json"))), Wire.Digest(setup), setup.Length,
            Wire.Digest(Artifacts.Read(target)), Wire.Digest(Artifacts.Read(procedure)), budget, approval.EndUtc);
        File.WriteAllBytes(Path.Combine(bundle, "distribution.p7m"), Sign(Wire.Write(seal)));
    }

    [Fact]
    public void StagedWindowSignedForLongTransferStillProtectsTheFullRecoveryReserve()
    {
        using var x = new DistributionTests(false, staged: true, duration: 180, budget: 95,
            scope: "companion-distribution-staged-window-v1");
        var latest = x.time.AddMinutes(180 - 95 - 20);
        var signed = File.ReadAllBytes(Path.Combine(x.bundle, "approval.p7m"));
        Assert.Throws<InvalidDataException>(() => x.seal.Check(x.approval, signed, x.time));
        Assert.Throws<InvalidDataException>(() => x.seal.RequireCanStart(x.approval, signed, x.time));
        Assert.Throws<InvalidDataException>(() => (x.seal with { DeadlineUtc = x.approval.EndUtc.AddMinutes(-1) })
            .Check(x.approval, signed, x.time, Evidence.Staged));
        var valid = Distribution.Check(x.policy, x.target, x.procedure, x.bundle, new Clock(latest.AddTicks(-1)));
        Assert.Equal(latest, valid.LatestStartUtc);
        Assert.Equal(x.approval.EndUtc, valid.DeadlineUtc);
        Assert.False(valid.SafeToDisconnect);
        var files = Receiver.Check(x.policy, x.bundle, new Clock(latest));
        Assert.Contains("Approval only", files.LatestStartMeaning);
        Assert.True(files.LatestStartUtc > latest);
        Assert.False(files.DeploymentAuthorized);
        Assert.Throws<InvalidDataException>(() =>
            Distribution.Check(x.policy, x.target, x.procedure, x.bundle, new Clock(latest)));
    }

    [Theory]
    [InlineData(false, 180, 95, "companion-distribution-staged-window-v1")]
    [InlineData(true, 60, 15, "companion-distribution-staged-window-v1")]
    [InlineData(true, 61, 15, DeliverySeal.Domain)]
    [InlineData(true, 180, 160, "companion-distribution-staged-window-v1")]
    [InlineData(true, 1441, 95, "companion-distribution-staged-window-v1")]
    [InlineData(true, 180, int.MaxValue, "companion-distribution-staged-window-v1")]
    public void StagedWindowNeedsCorrectScopeRouteAndReserves(bool staged, int minutes, int budget, string scope)
    {
        using var x = new DistributionTests(false, staged: staged, duration: minutes, budget: budget, scope: scope);
        Assert.Throws<InvalidDataException>(() =>
            Distribution.Check(x.policy, x.target, x.procedure, x.bundle, new Clock(x.time)));
    }

    [Fact]
    public void StagedDistributionVerifiesIsolatedReceiptsOnly()
    {
        using var staged = new DistributionTests(false, staged: true);
        var checkedFiles = Receiver.Check(staged.policy, staged.bundle);
        Assert.Equal(8, checkedFiles.MatchedReceipts);
        Assert.False(checkedFiles.LiveStateVerified);
        Assert.False(checkedFiles.DeploymentAuthorized);
        var order = Distribution.Check(staged.policy, staged.target, staged.procedure, staged.bundle);
        Assert.Equal("staged", order.UpgradeRoute);
        Assert.False(order.SafeToDisconnect);
        Assert.False(order.DeploymentAuthorized);
    }

    [Theory]
    [InlineData("receipts/oldNativeSignIn.bin")]
    [InlineData("receipts/candidateCompatibility.bin")]
    [InlineData("receipts/recovery.bin")]
    [InlineData("receipts/desktopLifecycle.bin")]
    public void StagedOrderRejectsMismatchedOrExtraReceipt(string name)
    {
        using var staged = new DistributionTests(false, staged: true);
        File.WriteAllText(Path.Combine(staged.bundle, name), "Unexpected receipt");
        Assert.Throws<InvalidDataException>(() => Receiver.Check(staged.policy, staged.bundle));
        Assert.Throws<InvalidDataException>(() => Distribution.Check(staged.policy, staged.target, staged.procedure, staged.bundle));
    }

    [Fact]
    public void StagedReviewCannotImplyAnUnchangedService()
    {
        using var staged = new DistributionTests(false, serviceChanged: false, staged: true);
        Assert.Throws<InvalidDataException>(() => Receiver.Check(staged.policy, staged.bundle));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("receipts/extra.bin")]
    [InlineData("launch.cmd")]
    public async Task NeitherPreflightNorDispatchAcceptsExtraFiles(string path)
    {
        File.WriteAllText(Path.Combine(bundle, path), "unexpected");
        Assert.Throws<InvalidDataException>(() => Receiver.Check(policy, bundle));
        Assert.Throws<InvalidDataException>(() => Distribution.Check(policy, target, procedure, bundle));
        var journal = Directory.CreateDirectory(Path.Combine(root, "journal")).FullName;
        var clock = new ManualTime(time);
        var site = new Site(clock, seal.ProcedureSha256, "none", journal);
        await Assert.ThrowsAsync<InvalidDataException>(() => ReleaseDispatcher.RunAsync(
            new DispatchPaths(policy, target, procedure, bundle, journal), site, clock,
            _ => new Channel(site, clock, "none"), default));
        Assert.Empty(site.Steps);
        Assert.Empty(Directory.GetFiles(journal));
    }

    private sealed class EndClock(DateTimeOffset instant, Action last) : TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow()
        {
            if (++calls == 4) last();
            return instant;
        }
    }

    [Fact]
    public void DistributionRetainsProofsDuringTheSetupCheck()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool observed = false;
        string[] inputs = [Path.Combine(root, "retained.json"), Path.Combine(bundle, "service.zip"),
            Path.Combine(bundle, "receipts", "newNativeSignIn.bin")];
        Distribution.Check(policy, target, procedure, bundle, new EndClock(time, () =>
        {
            observed = true;
            foreach (string path in inputs)
                Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        }));
        Assert.True(observed);
        foreach (string path in inputs) File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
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
