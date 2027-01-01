using Companion.Protocol;

namespace Companion.Dispatch;

// Read the state in one consistent snapshot. Include the source identity, durable
// write history and exact replay reservations in the write head. Only verified
// append-only audit rows and a healthy advancing guard clock may be set aside.
public sealed record WorkState(Guid InstanceId, string WriteHeadSha256, string SavedWorkSha256,
    string DecisionsSha256);

public sealed record VerifiedImage(string ImageSha256, string ManifestSha256, WorkState Work, bool RestoreVerified);
public sealed record MigrationFence(string VerifiedBaselineSha256, WorkState PreviousProjection, WorkState Work);
public sealed record ProtectedWrites(VerifiedImage Image, string VerifiedBaselineSha256, bool CompleteHistory);
public sealed record RecoveryReadback(string ImageSha256, WorkState Work);
public sealed record NativeAcceptance(Guid OperationId, Guid InstanceId, string ExecutableSha256,
    string ManifestSha256, DateTimeOffset StartedUtc, string ReceiptSha256, string DecisionsSha256, bool EnrolledSignIn,
    bool AccessVerified, bool SavedWorkReopened)
{
    public NativeRequest? Request { get; init; }
    public string? GatewaySha256 { get; init; }
}
public sealed record RecoveryClients(NativeAcceptance Prior, NativeAcceptance Candidate);

// Select a matching image and reader before granting the first restoration write.
// This rule is also callable offline, without a host, a VM or a signed order.
public sealed record RecoveryPlan
{
    public VerifiedImage Target { get; }
    public WorkState ProtectedWork { get; }
    public bool Forward { get; }

    private RecoveryPlan(VerifiedImage target, WorkState current, bool forward) =>
        (Target, ProtectedWork, Forward) = (target, current, forward);

    internal static bool Digest(string? value) => value != null && Wire.Hash(value) && value.Any(c => c != '0');

    internal static bool Complete(WorkState work) => work is not null && work.InstanceId != Guid.Empty
        && Digest(work.WriteHeadSha256) && Digest(work.SavedWorkSha256) && Digest(work.DecisionsSha256);

    internal static void RequireImage(VerifiedImage image, string manifest) =>
        Wire.Require(image is { RestoreVerified: true } && Digest(manifest) && manifest == image.ManifestSha256
            && Digest(image.ImageSha256) && Complete(image.Work), "Incomplete backup or wrong service image.");

    internal static void RequireFence(VerifiedImage baseline, MigrationFence fence)
    {
        // Compare the earlier fields in the migrated database before opening writes.
        // New columns can change the full saved-work hash without creating a new save.
        Wire.Require(fence != null && fence.VerifiedBaselineSha256 == baseline.ImageSha256
            && fence.PreviousProjection == baseline.Work && Complete(fence.Work)
            && fence.Work.InstanceId == baseline.Work.InstanceId
            && fence.Work.WriteHeadSha256 == baseline.Work.WriteHeadSha256
            && fence.Work.DecisionsSha256 == baseline.Work.DecisionsSha256,
            "Migration changed existing decisions or the work history.");
    }

    public static RecoveryPlan Select(string previousManifest, string nextManifest,
        VerifiedImage baseline, MigrationFence fence, ProtectedWrites writes)
    {
        RequireImage(baseline, previousManifest);
        RequireFence(baseline, fence);
        Wire.Require(previousManifest != nextManifest && writes is { CompleteHistory: true }
            && writes.VerifiedBaselineSha256 == baseline.ImageSha256, "Work history is incomplete or unrelated.");
        RequireImage(writes.Image, nextManifest);
        var current = writes.Image.Work;
        Wire.Require(current.InstanceId == fence.Work.InstanceId
            && (current == baseline.Work || writes.Image.ImageSha256 != baseline.ImageSha256),
            "Inconsistent protected image.");
        if (current.WriteHeadSha256 != fence.Work.WriteHeadSha256)
            return new(writes.Image, current, true);
        Wire.Require(current == fence.Work, "Saved work changed without a corresponding history record.");
        return new(baseline, current, false);
    }

    public void Verify(RecoveryReadback observed) =>
        Wire.Require(observed != null && observed.ImageSha256 == Target.ImageSha256 && observed.Work == Target.Work,
            "The restored reader did not reproduce the selected work and decisions.");
}

// Connected staged execution can only use the adapter owned by StagedOrderHost.
// The public generic dispatcher cannot accept a replacement proof source.
internal interface IStagedReleaseSite : IReleaseSite
{
    // Keep writes quiescent across the read and first change. For every effect
    // supply the same protected pre-change view that is still under that fence.
    Task<SiteResult> ChangeAsync(SiteStep step, SiteSelection selection, Action<WorkState> gate,
        CancellationToken token);
    Task<SiteResult> PublishAsync(SiteSelection selection, Action<ServiceReading> gate, CancellationToken token);
}

// Only observations from this operation enter this object. Inputs in the signed
// evidence index are laptop checks and cannot be used as fresh sign-ins.
internal sealed class StagedChecks
{
    private readonly HashSet<string> receipts;
    private VerifiedImage? baseline;
    private MigrationFence? fence;
    private bool activationAdmitted;
    private bool blocked;

    internal StagedChecks(SiteSelection job)
    {
        var raw = Artifacts.Read(Path.Combine(job.Inbox, "evidence.json"));
        Wire.Require(Wire.Digest(raw) == job.Approval.EvidenceSha256, "Changed laptop evidence.");
        receipts = Wire.Read<Evidence>(raw).Receipts.Values.ToHashSet(StringComparer.Ordinal);
    }

    private VerifiedImage Backup => baseline ?? throw new InvalidDataException("No verified original image.");

    internal void BeforeChange(SiteStep step, SiteSelection job, WorkState measured, Action gate)
    {
        var expected = step == SiteStep.Activate ? Backup.Work : job.Recovery?.ProtectedWork;
        if (expected == null || measured != expected) blocked = true;
        Wire.Require(!blocked, "Work changed before the write.");
        gate();
        if (step == SiteStep.Activate) activationAdmitted = true;
    }

    internal void RequirePublication(SiteSelection job, ServiceReading? live)
    {
        Wire.Require(!blocked && fence != null && live is { Healthy: true, QuiescedImageSha256: null }
            && live.ManifestSha256 == job.After.BackendManifestSha256 && RecoveryPlan.Complete(live.Work)
            && live.Work.InstanceId == fence.Work.InstanceId
            && live.Work.DecisionsSha256 == fence.Work.DecisionsSha256,
            "Service or decisions changed after the client checks.");
    }

    internal RecoveryPlan? Confirm(SiteSelection job, SiteResult result, DateTimeOffset begin)
    {
        var before = job.Before.BackendManifestSha256;
        var after = job.After.BackendManifestSha256;
        void RequireClient(NativeAcceptance item, Release client, string manifest)
        {
            Wire.Require(item.OperationId == job.Approval.OperationId && item.InstanceId == Backup.Work.InstanceId
                && item.ExecutableSha256 == client.ExecutableSha256 && item.ManifestSha256 == manifest
                && (result.Step == SiteStep.Workstation ? RecoveryPlan.Digest(item.DecisionsSha256)
                    : item.DecisionsSha256 == (job.Recovery?.Target.Work ?? fence!.Work).DecisionsSha256)
                && item.StartedUtc.Offset == TimeSpan.Zero && item.StartedUtc >= begin
                && item.StartedUtc <= result.ObservedUtc && item.EnrolledSignIn && item.AccessVerified
                && item.SavedWorkReopened && RecoveryPlan.Digest(item.ReceiptSha256) && receipts.Add(item.ReceiptSha256),
                "A distinct, fresh observation from the enrolled desktop is required.");
        }

        Wire.Require(!blocked, "Uncertain work boundary.");
        switch (result.Step)
        {
            case SiteStep.FreshBackup:
                baseline = Wire.Read<VerifiedImage>(result.Evidence);
                RecoveryPlan.RequireImage(Backup, before);
                break;
            case SiteStep.RecheckBaseline:
                Wire.Require(Wire.Read<WorkState>(result.Evidence) == Backup.Work, "Work changed after backup.");
                break;
            case SiteStep.Activate:
            case SiteStep.SettleActivation:
                Wire.Require(activationAdmitted, "No verified start of activation.");
                var migration = Wire.Read<MigrationFence>(result.Evidence);
                RecoveryPlan.RequireFence(Backup, migration);
                Wire.Require(fence == null || fence == migration, "Activation observations disagree.");
                fence = migration;
                break;
            case SiteStep.OldClient:
            case SiteStep.NewClient:
            case SiteStep.Workstation:
                RequireClient(Wire.Read<NativeAcceptance>(result.Evidence),
                    result.Step == SiteStep.OldClient ? job.Before : job.After, after);
                break;
            case SiteStep.ProtectLaterWrites:
                return RecoveryPlan.Select(before, after, Backup,
                    fence ?? throw new InvalidDataException("Missing post-migration observation."),
                    Wire.Read<ProtectedWrites>(result.Evidence));
            case SiteStep.VerifyRecovery:
                job.Recovery!.Verify(Wire.Read<RecoveryReadback>(result.Evidence));
                break;
            case SiteStep.ReopenSavedWork:
                var clients = Wire.Read<RecoveryClients>(result.Evidence);
                var manifest = job.Recovery!.Target.ManifestSha256;
                RequireClient(clients.Prior, job.Before, manifest);
                RequireClient(clients.Candidate, job.After, manifest);
                break;
        }
        return null;
    }
}
