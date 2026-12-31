using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Companion.Protocol;
using Companion.Updater;

public sealed class ReceiverTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("offline-receiver-").FullName;
    private readonly string inbox;
    private readonly string policy;
    private readonly string current;
    private readonly Approval decision;
    private readonly ReceiverPolicy configuration;
    private readonly DateTimeOffset now;

    public ReceiverTests()
    {
        var fixture = Practice.Create(Path.Combine(root, "fixture"), true);
        inbox = Path.Combine(fixture, "inbox");
        var trust = Wire.Read<Trust>(Artifacts.Read(Path.Combine(fixture, "trust.json")));
        now = DateTimeOffset.UtcNow;
        var initial = Selection.Check(inbox, trust, Approval.Practice, now);
        var receipts = Path.Combine(inbox, "receipts");
        Directory.CreateDirectory(receipts);
        foreach (var name in Evidence.Required)
        {
            var bytes = Encoding.UTF8.GetBytes("Fictional Windows receipt for " + name);
            File.WriteAllBytes(Path.Combine(receipts, name + ".bin"), bytes);
            initial.Evidence.Receipts[name] = Wire.Digest(bytes);
        }
        var index = Wire.Write(initial.Evidence with { Scope = Approval.Connected });
        File.WriteAllBytes(Path.Combine(inbox, "evidence.json"), index);
        decision = initial.Approval with
        {
            Scope = Approval.Connected, Destination = "fictional-destination",
            EvidenceSha256 = Wire.Digest(index)
        };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = new CertificateRequest("CN=Offline receiver test operator", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(now.AddMinutes(-1), now.AddHours(3));
        var signature = new SignedCms(new ContentInfo(Wire.Write(decision)));
        signature.ComputeSignature(new CmsSigner(cert)
        {
            IncludeOption = X509IncludeOption.EndCertOnly,
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1")
        }, true);
        File.WriteAllBytes(Path.Combine(inbox, "approval.p7m"), signature.Encode());
        current = Path.Combine(root, "current.json");
        File.Copy(Path.Combine(inbox, "baseline.json"), current);
        policy = Path.Combine(root, "receiver.local.json");
        configuration = new(trust.PublisherSha256, Wire.Digest(cert.RawData), decision.Destination,
            "current.json", initial.After.BackendManifestSha256);
        File.WriteAllBytes(policy, Wire.Write(configuration));
    }

    [Fact]
    public void ExactApprovalAndAllReceiptsOnlyEstablishReadOnlyPreflight()
    {
        var before = Inventory();
        var result = Receiver.Check(policy, inbox);
        Assert.Equal(decision.OperationId, result.OperationId);
        Assert.Equal(decision.Destination, result.Destination);
        Assert.Equal(decision.RecoveryOwner, result.RecoveryOwner);
        Assert.Equal(decision.ApprovedUtc, result.ApprovedUtc);
        Assert.Equal(decision.LatestStart, result.LatestStartUtc);
        Assert.Equal(new string('a', 40), result.TestedRevision);
        Assert.Equal(Evidence.Required.Count, result.MatchedReceipts);
        Assert.True(result.ServiceChanged);
        Assert.False(result.DeploymentAuthorized);
        Assert.False(result.SafeToDisconnect);
        Assert.False(result.LiveStateVerified);
        Assert.Equal("PreflightOnly", result.Status);
        Assert.Equal(before, Inventory());
    }

    [Theory]
    [InlineData("oldNativeSignIn")]
    [InlineData("newNativeSignIn")]
    [InlineData("operatorReview")]
    [InlineData("laterWrites")]
    [InlineData("backup")]
    public void TamperedOrMissingEvidenceIsHeld(string name)
    {
        var missing = name == "backup";
        var file = Path.Combine(inbox, "receipts", (missing ? "recovery" : name) + ".bin");
        if (missing) File.Delete(file);
        else File.AppendAllText(file, "unexpected");
        Assert.Throws<InvalidDataException>(() => Receiver.Check(policy, inbox));
    }

    [Theory]
    [InlineData("current")]
    [InlineData("manifest")]
    [InlineData("destination")]
    [InlineData("practice")]
    [InlineData("operator")]
    [InlineData("inside")]
    public void SenderCannotSelectReceiverTrustOrSubstituteTheBaseline(string fault)
    {
        if (fault == "current") File.Copy(Path.Combine(inbox, "stable.json"), current, true);
        var changed = fault switch
        {
            "manifest" => configuration with { ReviewedManifestSha256 = new string('A', 64) },
            "destination" => configuration with { Destination = "other-site" },
            "practice" => configuration with { Destination = Practice.Destination },
            "operator" => configuration with { OperatorSha256 = configuration.PublisherSha256 },
            "inside" => configuration with { CurrentRecord = Path.Combine(inbox, "baseline.json") },
            _ => configuration
        };
        File.WriteAllBytes(policy, Wire.Write(changed));
        Assert.Throws<InvalidDataException>(() => Receiver.Check(policy, inbox));
    }

    [Fact]
    public void RefuseAPolicyInsideTheDelivery()
    {
        var path = Path.Combine(inbox, "settings.json");
        File.WriteAllBytes(path, Wire.Write(configuration with { CurrentRecord = current }));
        Assert.Throws<InvalidDataException>(() => Receiver.Check(path, inbox));
    }

    [Fact]
    public void DoNotSpendRecoveryTimeCheckingFiles()
    {
        var clock = new AdvancingClock(now, decision.LatestStart.AddSeconds(2));
        Assert.Throws<InvalidDataException>(() => Receiver.Check(policy, inbox, clock));
    }

    [Fact]
    public void WindowsKeepsReviewedBytesLockedAndReleasesAllHandlesAfterward()
    {
        var paths = new[] { policy, current, Path.Combine(inbox, "candidate.json"),
            Path.Combine(inbox, "approval.p7m"), Path.Combine(inbox, "installer.bin"),
            Path.Combine(inbox, "service.zip"), Path.Combine(inbox, "desktop.bin"),
            Path.Combine(inbox, "receipts", "oldNativeSignIn.bin") };
        var clock = new CallbackClock(now, () =>
        {
            if (OperatingSystem.IsWindows())
                foreach (var file in paths)
                    Assert.Throws<IOException>(() => File.Open(file, FileMode.Open, FileAccess.Write, FileShare.Read).Dispose());
        });
        Receiver.Check(policy, inbox, clock);
        Assert.True(clock.Called);
        foreach (var file in paths) File.Open(file, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
    }

    private sealed class CallbackClock(DateTimeOffset now, Action check) : TimeProvider
    {
        private bool started;
        public bool Called { get; private set; }
        public override DateTimeOffset GetUtcNow()
        {
            if (started)
            {
                check();
                Called = true;
            }
            started = true;
            return now;
        }
    }

    private sealed class AdvancingClock(DateTimeOffset start, DateTimeOffset end) : TimeProvider
    {
        private bool first = true;
        public override DateTimeOffset GetUtcNow()
        {
            if (!first) return end;
            first = false;
            return start;
        }
    }

    private void PrepareHost()
    {
        File.Copy(current, Path.Combine(root, "baseline.json"));
        File.WriteAllBytes(Path.Combine(root, "anchor.json"), Wire.Write(new ReceiverAnchor(
            configuration.PublisherSha256, decision.BaselineSha256)));
        Directory.Move(inbox, Path.Combine(root, "inbox"));
        File.WriteAllBytes(Path.Combine(root, "policy.json"),
            Wire.Write(configuration with { CurrentRecord = "baseline.json" }));
    }

    [Fact]
    public void ServiceChecksOnlyTheSealedDeliveryUnderItsOwnAnchor()
    {
        PrepareHost();
        var before = Inventory();
        var result = ReceiverHost.Inspect(root);
        Assert.Equal("PreflightOnly", result.Status);
        Assert.Equal(decision.OperationId, result.Preflight!.OperationId);
        Assert.False(result.DeploymentAuthorized);
        Assert.False(result.LiveStateVerified);
        Assert.False(result.SafeToDisconnect);
        Assert.Equal(before, Inventory());
    }

    [Theory]
    [InlineData("publisher")]
    [InlineData("path")]
    [InlineData("baseline")]
    [InlineData("missingPolicy")]
    [InlineData("damagedReceipt")]
    [InlineData("missingInbox")]
    public void BadServiceInputsFailClosedEvenAfterAnEarlierSuccess(string fault)
    {
        PrepareHost();
        Assert.Equal("PreflightOnly", ReceiverHost.Inspect(root).Status);
        var job = Path.Combine(root, "inbox");
        var settings = Path.Combine(root, "policy.json");
        if (fault == "publisher") File.WriteAllBytes(Path.Combine(root, "anchor.json"),
            Wire.Write(new ReceiverAnchor(configuration.OperatorSha256, decision.BaselineSha256)));
        if (fault == "path") File.WriteAllBytes(settings, Wire.Write(configuration));
        if (fault == "baseline") File.AppendAllText(Path.Combine(root, "baseline.json"), " ");
        if (fault == "missingPolicy") File.Delete(settings);
        if (fault == "damagedReceipt") File.AppendAllText(Path.Combine(job, "receipts", "operatorReview.bin"), "!");
        if (fault == "missingInbox") Directory.Move(job, job + "-held");
        Assert.ThrowsAny<InvalidDataException>(() => ReceiverHost.Inspect(root));
    }

    private string[] Inventory() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .OrderBy(path => path).Select(file => file + "|" + Wire.Digest(File.ReadAllBytes(file))
            + "|" + File.GetLastWriteTimeUtc(file).Ticks).ToArray();

    public void Dispose() => Directory.Delete(root, true);
}
