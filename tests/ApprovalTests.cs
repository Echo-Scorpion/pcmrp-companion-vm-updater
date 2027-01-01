using Companion.Protocol;

public sealed class ApprovalTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly Approval Request = new(Approval.Practice, Guid.NewGuid(), "local-lab", "lab-operator",
        new string('A',64), new string('B',64), new string('C',64), Now, Now.AddHours(2), 30, 30);

    [Fact]
    public void AcceptsOneExactDestinationAndEnoughTime()
    {
        Request.Check(Approval.Practice, "local-lab", Now);
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Practice, "other-lab", Now));
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Practice, "local-lab", Now.AddMinutes(61)));
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Practice, "local-lab", Now.AddMinutes(-2)));
    }

    [Fact]
    public void PracticeEvidenceCannotAuthorizeAConnectedChange()
    {
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Connected, "local-lab", Now));
    }

    [Fact]
    public void StagedEvidenceRequiresTheExactSetAndDistinctClients()
    {
        var approval = Request with { Scope = Approval.Connected };
        var before = new Release(Release.Product, "stable", "1.0.0", 25, new string('A', 64),
            new string('B', 64), new string('C', 64), new string('D', 64));
        var after = before with { Channel = "candidate", Version = "1.1.0", ExecutableSha256 = new string('E', 64),
            BackendSha256 = new string('F', 64), BackendManifestSha256 = new string('0', 64) };
        var checks = Evidence.RequiredFor(Evidence.Staged).ToDictionary(id => id, id =>
            Wire.Digest(System.Text.Encoding.UTF8.GetBytes("Independent result for " + id)));
        string revision = new('b', 40);
        var proof = new Evidence(Approval.Connected, revision, revision, approval.BaselineSha256,
            approval.CandidateSha256, before.ExecutableSha256, after.ExecutableSha256,
            after.BackendManifestSha256, Evidence.Staged, Now, checks);
        proof.Check(approval, before, after);

        // Repackaging the archive changes its digest but leaves the recovery identity unchanged.
        var repack = after with { BackendManifestSha256 = before.BackendManifestSha256 };
        var repackProof = proof with { ReviewedManifestSha256 = repack.BackendManifestSha256 };
        Assert.True(repack.ChangesService(before));
        Assert.Throws<InvalidDataException>(() => repackProof.Check(approval, before, repack));
        var legacy = Evidence.Required.ToDictionary(id => id, id =>
            Wire.Digest(System.Text.Encoding.UTF8.GetBytes("Legacy result for " + id)));
        (repackProof with { UpgradeRoute = "reviewed", Receipts = legacy }).Check(approval, before, repack);

        void Rejected(Evidence copy) => Assert.Throws<InvalidDataException>(() => copy.Check(approval, before, after));
        foreach (var id in checks.Keys)
        {
            var missing = new Dictionary<string, string>(checks);
            missing.Remove(id);
            Rejected(proof with { Receipts = missing });
        }
        Rejected(proof with { Receipts = new(checks) { ["candidateCompatibility"] = checks["priorCompatibility"] } });
        Rejected(proof with { Receipts = new(checks) { ["oldNativeSignIn"] = checks["priorCompatibility"] } });
        Rejected(proof with { UpgradeRoute = "reviewed" });
        Rejected(proof with { UpgradeRoute = "Staged" });
        Rejected(proof with { MergedRevision = new string('c', 40) });
        Assert.Throws<InvalidDataException>(() => (proof with { Scope = Approval.Practice }).Check(Request, before, after));
        Assert.Throws<InvalidDataException>(() => (proof with { NewExecutableSha256 = before.ExecutableSha256 })
            .Check(approval, before, after with { ExecutableSha256 = before.ExecutableSha256 }));
    }
}
