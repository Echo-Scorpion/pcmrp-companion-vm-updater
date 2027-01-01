namespace Companion.Protocol;

public sealed record Approval(string Scope, Guid OperationId, string Destination, string RecoveryOwner,
    string BaselineSha256, string CandidateSha256, string EvidenceSha256, DateTimeOffset ApprovedUtc,
    DateTimeOffset EndUtc, int RecoveryMinutes, int ObservationMinutes)
{
    public const string Practice = "companion-practice-v1";
    public const string Connected = "companion-connected-v1";

    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset LatestStart => EndUtc.AddMinutes(-RecoveryMinutes - ObservationMinutes);

    public void Check(string scope, string destination, DateTimeOffset now)
    {
        Wire.Require(scope is Practice or Connected && Scope == scope && OperationId != Guid.Empty,
            "Wrong operation scope or identity.");
        Wire.Require(Destination == destination && ValidLabel(destination) && ValidLabel(RecoveryOwner),
            "Unknown release destination or recovery owner.");
        Wire.Require(Wire.Hash(CandidateSha256) && Wire.Hash(BaselineSha256) && Wire.Hash(EvidenceSha256)
            && CandidateSha256 != BaselineSha256, "Invalid selection.");
        Wire.Require(ApprovedUtc.Offset == TimeSpan.Zero && EndUtc.Offset == TimeSpan.Zero
            && ApprovedUtc <= now && now < EndUtc && EndUtc - ApprovedUtc <= TimeSpan.FromHours(24)
            && RecoveryMinutes is >= 1 and <= 720 && ObservationMinutes is >= 1 and <= 720
            && EndUtc - now >= TimeSpan.FromMinutes(RecoveryMinutes + ObservationMinutes),
            "Approval not yet current, expired or insufficient recovery time.");
    }

    private static bool ValidLabel(string? text) =>
        text is { Length: > 0 and <= 80 } && text.Trim().Length == text.Length && !text.Any(char.IsControl);
}

public sealed record Evidence(string Scope, string TestedRevision, string MergedRevision,
    string BaselineSha256, string CandidateSha256, string OldExecutableSha256, string NewExecutableSha256,
    string ReviewedManifestSha256, string UpgradeRoute, DateTimeOffset VerifiedUtc,
    Dictionary<string, string> Receipts)
{
    public static IReadOnlyList<string> Required { get; } = Array.AsReadOnly(new[]
    {
        "sourceChecks", "publisher", "installer", "cleanSetup", "directUpgrade", "oldNativeSignIn",
        "newNativeSignIn", "savedWork", "updater", "offline", "settings", "recovery", "laterWrites",
        "migrationRetry", "access", "affectedWorkflows", "operatorReview"
    });

    // A staged approval binds the isolated observations only. Fresh enrolled client
    // results are collected by the dispatcher after activation and before publication.
    public const string Staged = "staged";
    private static readonly IReadOnlyList<string> Bundles = Array.AsReadOnly(new[]
    {
        "sourceChecks", "publisher", "desktopLifecycle", "priorCompatibility",
        "candidateCompatibility", "recovery", "affectedWorkflows", "operatorReview"
    });

    // Use fixed names even when opening handles before validating an order.
    public static IReadOnlyList<string> RequiredFor(string route) => route == Staged ? Bundles : Required;

    public static bool DistributionRoute(string route, bool serviceChanged) =>
        serviceChanged ? route is "reviewed" or Staged : route == "unchanged";

    // The recovery host identifies the installed service by its manifest, never by ZIP metadata.
    public static bool DistinctBuilds(Release before, Release after) =>
        before.ExecutableSha256 != after.ExecutableSha256 && before.BackendManifestSha256 != after.BackendManifestSha256;

    public void Check(Approval approval, Release before, Release after)
    {
        Wire.Require(Scope == approval.Scope && BaselineSha256 == approval.BaselineSha256
            && CandidateSha256 == approval.CandidateSha256, "Evidence belongs to another selection.");
        Wire.Require(Wire.Revision(TestedRevision) && TestedRevision == MergedRevision,
            "Test the exact merged revision.");
        Wire.Require(OldExecutableSha256 == before.ExecutableSha256
            && NewExecutableSha256 == after.ExecutableSha256 && ReviewedManifestSha256 == after.BackendManifestSha256,
            "Evidence does not cover these payloads.");
        Wire.Require(VerifiedUtc.Offset == TimeSpan.Zero && VerifiedUtc <= approval.ApprovedUtc
            && VerifiedUtc > DateTimeOffset.UnixEpoch, "Invalid evidence time.");
        var changed = after.ChangesService(before);
        Wire.Require(DistributionRoute(UpgradeRoute, changed) || (changed && UpgradeRoute == "standard"),
            "Upgrade route does not match service changes.");
        var required = RequiredFor(UpgradeRoute);
        foreach (var name in required)
            Wire.Require(Receipts.TryGetValue(name, out var hash) && Wire.Hash(hash), "Missing evidence: " + name);
        Wire.Require(Receipts.Count == required.Count, "Unexpected evidence.");
        if (UpgradeRoute == Staged)
            Wire.Require(Scope == Approval.Connected && DistinctBuilds(before, after)
                && Receipts.Values.Distinct(StringComparer.Ordinal).Count() == required.Count,
                "Staged delivery needs distinct client builds, service manifests and independent proof bundles.");
        else
            Wire.Require(Receipts["oldNativeSignIn"] != Receipts["newNativeSignIn"], "Reused client proof.");
    }
}

public sealed record Trust(string PublisherSha256, string OperatorSha256, string Destination);
public sealed record Selection(Approval Approval, Evidence Evidence, Release Before, Release After, int Members)
{
    // Trust comes from the receiving operator. The incoming folder contains no trust settings.
    public static Selection Check(string inbox, Trust trust, string scope, DateTimeOffset now)
    {
        byte[] Load(string file) => Artifacts.Read(Path.Combine(inbox, file));
        Wire.Require(trust.PublisherSha256 != trust.OperatorSha256, "Separate operator and publisher required.");
        var approval = Wire.Read<Approval>(Wire.VerifiedCms(Load("approval.p7m"), trust.OperatorSha256));
        approval.Check(scope, trust.Destination, now);
        var baseline = Load("baseline.json");
        var trial = Load("candidate.json");
        var proof = Load("evidence.json");
        Wire.Require(Wire.Digest(baseline) == approval.BaselineSha256
            && Wire.Digest(trial) == approval.CandidateSha256
            && Wire.Digest(proof) == approval.EvidenceSha256, "Selection differs from approval.");
        var before = Release.Read(baseline, trust.PublisherSha256, "stable");
        var after = Release.Read(trial, trust.PublisherSha256, "candidate");
        var evidence = Wire.Read<Evidence>(proof);
        evidence.Check(approval, before, after);
        var paths = new ArtifactPaths(Path.Combine(inbox, "installer.bin"), Path.Combine(inbox, "desktop.bin"),
            Path.Combine(inbox, "service.zip"));
        var members = Artifacts.Verify(after, paths, evidence.ReviewedManifestSha256);
        return new(approval, evidence, before, after, members);
    }
}
