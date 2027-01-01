using System.Security.Cryptography;
using Companion.Protocol;

namespace Companion.Dispatch;

// Single-operation adapter. It selects the inputs, verifies independent live
// readings and constructs the journal evidence. The site cannot supply a step
// name, a generic result, a path or a command.
internal sealed class StagedSiteAdapter(IStagedControls controls, TimeProvider time) : IStagedReleaseSite
{
    private readonly SiteIdentity pin = controls.Identity;
    private VerifiedImage? original;
    private bool conflictingActivation;
    private VerifiedImage Backup => original ?? throw new InvalidDataException("No verified service backup.");

    public string ProcedureSha256
    {
        get
        {
            Wire.Require(pin == controls.Identity && pin.InstanceId != Guid.Empty
                && RecoveryPlan.Digest(pin.GatewaySha256) && RecoveryPlan.Digest(pin.ProcedureSha256),
                "Invalid or changed installed site binding.");
            return pin.ProcedureSha256;
        }
    }

    internal void CheckSelection(SiteSelection job) =>
        Wire.Require(job.Order.UpgradeRoute == Evidence.Staged && job.Order.Destination == pin.Destination,
            "Select a staged order for the installed destination.");

    public Task<IAsyncDisposable> AcquireAsync(SiteSelection job, CancellationToken token)
    {
        CheckSelection(job);
        return controls.AcquireAsync(job.Order.OperationId, token);
    }

    private async Task<ServiceReading> Service(string manifest, CancellationToken token, bool healthy = true)
    {
        var value = await controls.ReadServiceAsync(token);
        Wire.Require(value.ManifestSha256 == manifest && RecoveryPlan.Complete(value.Work)
            && value.Work.InstanceId == pin.InstanceId && value.QuiescedImageSha256 is null
            && (!healthy || value.Healthy),
            "Unexpected service, store or health observation.");
        return value;
    }

    private async Task<WorkState> RecheckOriginal(CancellationToken token)
    {
        var current = await controls.ReadServiceAsync(token);
        Wire.Require(current.ManifestSha256 == Backup.ManifestSha256 && current.Work == Backup.Work
            && current.RestoredImageSha256 is null
            && (current.Healthy ? current.QuiescedImageSha256 is null
                : current.QuiescedImageSha256 == Backup.ImageSha256),
            "Expected the unchanged online original or the verified stopped backup.");
        return current.Work;
    }

    private async Task<string> Feed(string expected, CancellationToken token)
    {
        var bytes = await controls.ReadFeedAsync(token);
        Wire.Require(bytes.Length is > 0 and <= 65536, "Unexpected stable feed size.");
        var hash = Wire.Digest(bytes);
        Wire.Require(hash == expected, "Live stable feed differs from the selection.");
        return hash;
    }

    private SiteResult Result<T>(SiteSelection job, SiteStep step, string digest, T reading) =>
        new(job.Order.OperationId, step, time.GetUtcNow(), digest, Wire.Write(reading));

    private async Task<SiteResult> Settlement(SiteSelection job, SiteStep step, CancellationToken token)
    {
        Wire.Require(!conflictingActivation, "Activation observation already conflicted.");
        var settled = await controls.ReadActivationAsync(token);
        // Once a durable answer arrives, a conflicting answer is never a lost reply.
        conflictingActivation = true;
        Wire.Require(settled.OperationId == job.Order.OperationId
            && settled.ManifestSha256 == job.After.BackendManifestSha256, "Unrelated service activation.");
        RecoveryPlan.RequireFence(Backup, settled.Fence);
        conflictingActivation = false;
        return Result(job, step, settled.ManifestSha256, settled.Fence);
    }

    public async Task<SiteResult> ChangeAsync(SiteStep step, SiteSelection job, Action<WorkState> gate,
        CancellationToken token)
    {
        if (step == SiteStep.Activate)
        {
            using var package = Artifacts.Open(Path.Combine(job.Inbox, "service.zip"), PayloadCache.Limits["service.zip"]);
            await controls.ActivateAsync(package, Backup, gate, token);
            return await Settlement(job, step, token);
        }
        if (step == SiteStep.Recover && job.Recovery is { } recovery)
        {
            await controls.RestoreAsync(recovery.Target, gate, token);
            return Result(job, step, recovery.Target.ManifestSha256, recovery.Target);
        }
        throw new InvalidDataException("Missing a selected change or recovery pair.");
    }

    public async Task<SiteResult> PublishAsync(SiteSelection job, Action<ServiceReading> gate, CancellationToken token)
    {
        var baseline = job.Approval.BaselineSha256;
        var envelope = Artifacts.Read(Path.Combine(job.Inbox, "stable.json"), 65536);
        var digest = Wire.Digest(envelope);
        Wire.Require(digest == job.Order.StableSha256, "Stable feed changed.");
        using var installer = Artifacts.Open(Path.Combine(job.Inbox, "installer.bin"), Release.InstallerLimit);
        await controls.PublishAsync(baseline, envelope, installer, gate, token);
        return Result(job, SiteStep.PublishFeed, digest, new { replaced = baseline, published = digest });
    }

    private async Task<NativeAcceptance> Visit(SiteSelection job, ClientVisit visit, CancellationToken token)
    {
        var request = new NativeRequest(job.Order.OperationId, Guid.NewGuid(), visit);
        var begin = time.GetUtcNow();
        var observed = await controls.VisitAsync(request, token);
        Wire.Require(observed.Request == request && observed.GatewaySha256 == pin.GatewaySha256
            && observed.StartedUtc >= begin && observed.StartedUtc <= time.GetUtcNow(),
            "Missing a fresh observation through the enrolled gateway.");
        return new(observed.Request.OperationId, observed.InstanceId, observed.ExecutableSha256,
            observed.ManifestSha256, observed.StartedUtc, observed.ReceiptSha256, observed.DecisionsSha256,
            observed.EnrolledSignIn, observed.AccessVerified, observed.SavedWorkReopened)
        {
            Request = observed.Request, GatewaySha256 = observed.GatewaySha256
        };
    }

    public async Task<SiteResult> ExecuteAsync(SiteStep step, SiteSelection job, Action gate, CancellationToken token)
    {
        var baseline = job.Approval.BaselineSha256;
        var prior = job.Before.BackendManifestSha256;
        var next = job.After.BackendManifestSha256;
        var stable = job.Order.StableSha256;
        switch (step)
        {
            case SiteStep.Baseline:
                var old = await Service(prior, token);
                return Result(job, step, await Feed(baseline, token), old);
            case SiteStep.FreshBackup:
                original = await controls.BackupAsync(gate, token);
                RecoveryPlan.RequireImage(Backup, prior);
                Wire.Require(Backup.Work.InstanceId == pin.InstanceId, "Backup belongs to another store.");
                return Result(job, step, baseline, Backup);
            case SiteStep.RecheckBaseline:
                var current = await RecheckOriginal(token);
                return Result(job, step, await Feed(baseline, token), current);
            case SiteStep.SettleActivation:
                return await Settlement(job, step, token);
            case SiteStep.Health:
                var active = await Service(next, token);
                return Result(job, step, active.ManifestSha256, active);
            case SiteStep.OldClient:
            case SiteStep.NewClient:
            case SiteStep.Workstation:
                var visit = step == SiteStep.OldClient ? ClientVisit.Prior
                    : step == SiteStep.NewClient ? ClientVisit.Candidate : ClientVisit.Updated;
                var observed = await Visit(job, visit, token);
                if (step == SiteStep.Workstation)
                    Wire.Require(observed.DecisionsSha256 == (await Service(next, token)).Work.DecisionsSha256,
                        "The updated desktop did not reopen current decisions.");
                return Result(job, step, observed.ExecutableSha256, observed);
            case SiteStep.VerifyFeed:
                var actual = await Feed(stable, token);
                return Result(job, step, actual, new { actual });
            case SiteStep.DownloadInstaller:
                var downloaded = await VerifyDownload(job.After.InstallerBytes, token);
                return Result(job, step, downloaded, new { downloaded, job.After.InstallerBytes });
            case SiteStep.Observe:
                await controls.ObserveAsync(TimeSpan.FromMinutes(job.Approval.ObservationMinutes), token);
                var last = await Service(next, token);
                return Result(job, step, await Feed(stable, token), last);
            case SiteStep.ProtectLaterWrites:
                await Feed(baseline, token);
                var protectedWrites = await controls.ProtectAsync(Backup, gate, token);
                var measured = await Service(next, token, healthy: false);
                Wire.Require(protectedWrites.Image.Work == measured.Work, "Protected image differs from current work.");
                return Result(job, step, baseline, protectedWrites);
            case SiteStep.VerifyRecovery:
                var restored = await Service(job.Recovery!.Target.ManifestSha256, token);
                await Feed(baseline, token);
                return Result(job, step, restored.ManifestSha256,
                    new RecoveryReadback(restored.RestoredImageSha256 ?? "", restored.Work));
            case SiteStep.ReopenSavedWork:
                var previous = await Visit(job, ClientVisit.RestoredPrior, token);
                var candidate = await Visit(job, ClientVisit.RestoredCandidate, token);
                return Result(job, step, previous.ExecutableSha256, new RecoveryClients(previous, candidate));
            default:
                throw new InvalidDataException("Unsupported site action.");
        }
    }

    private async Task<string> VerifyDownload(long expected, CancellationToken token)
    {
        await using var file = await controls.DownloadAsync(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        while (expected > 0)
        {
            var chunk = buffer.AsMemory(0, (int)Math.Min(expected, buffer.Length));
            await file.ReadExactlyAsync(chunk, token);
            hash.AppendData(chunk.Span);
            expected -= chunk.Length;
        }
        Wire.Require(await file.ReadAsync(buffer.AsMemory(0, 1), token) == 0, "Extra installer content.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
