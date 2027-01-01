using Companion.Dispatch;
using Companion.Protocol;
using Companion.Updater;

public sealed partial class DistributionTests
{
    // The site and Windows observations here are fictional. No installed program,
    // account, database, certificate store or network destination participates.
    private sealed class StagedSite(Site inner, ManualTime clock, string fault) : IStagedReleaseSite
    {
        private static string Hash(string value) => Wire.Digest(Wire.Write(value));
        public string ProcedureSha256 => inner.ProcedureSha256;
        private readonly WorkState original = new(Guid.NewGuid(), Hash("events"), Hash("old rows"), Hash("open"));
        private WorkState Migrated => original with { SavedWorkSha256 = Hash("rows and new columns") };
        private WorkState Later => Migrated with
        {
            WriteHeadSha256 = Hash("events, save and decline"),
            SavedWorkSha256 = Hash("two drafts and a decline"),
            DecisionsSha256 = Hash("closed through 2")
        };
        private WorkState Protected => fault is "schemaOnly" or "prewriteDrift" or "interruption" or "stopDuringChange"
            ? Migrated : Later;
        public RecoveryPlan? Chosen { get; private set; }
        public List<SiteStep> Changes { get; } = [];
        public Task<IAsyncDisposable> AcquireAsync(SiteSelection selection, CancellationToken token) =>
            inner.AcquireAsync(selection, token);

        public Task<SiteResult> PublishAsync(SiteSelection job, Action<ServiceReading> gate, CancellationToken token) =>
            inner.ExecuteAsync(SiteStep.PublishFeed, job,
                () => gate(new(job.After.BackendManifestSha256, Migrated, null, true)), token);

        public async Task<SiteResult> ChangeAsync(SiteStep step, SiteSelection job, Action<WorkState> gate,
            CancellationToken token)
        {
            Assert.True(step is SiteStep.Activate or SiteStep.Recover);
            if (step == SiteStep.Recover && fault == "lateForward") clock.Now = clock.Now.AddMinutes(50);
            var state = step == SiteStep.Activate ? original : Protected;
            if ((step == SiteStep.Activate && fault == "activationDrift")
                || (step == SiteStep.Recover && fault == "prewriteDrift")) state = Later;
            if (step == SiteStep.Recover && fault == "driftAfterProtect") state = Migrated;
            var result = await inner.ExecuteAsync(step, job, () => gate(state), token);
            Changes.Add(step);
            if (step == SiteStep.Activate)
            {
                if (fault == "interruption") throw new IOException("lost reply after activation");
                if (fault == "stopDuringChange")
                    File.WriteAllText(Path.Combine(job.OperationDirectory, "..", "stop"), "stop");
                if (fault == "mixedReply")
                    return result with { Evidence = Wire.Write(Fence with { PreviousProjection = Later }) };
                return result with { Evidence = Wire.Write(Fence) };
            }
            Chosen = job.Recovery;
            return result;
        }

        private MigrationFence Fence => new(Hash("backup"), original,
            fault == "missingFence" ? Later : Migrated);

        public async Task<SiteResult> ExecuteAsync(SiteStep step, SiteSelection job, Action gate, CancellationToken token)
        {
            Assert.False(step is SiteStep.Activate or SiteStep.Recover);
            var result = await inner.ExecuteAsync(step, job, gate, token);
            var before = job.Before.BackendManifestSha256;
            var after = job.After.BackendManifestSha256;
            var manifest = job.Recovery?.Target.ManifestSha256 ?? after;
            NativeAcceptance Fresh(string exe, string tag) => new(job.Approval.OperationId, original.InstanceId,
                exe, manifest, clock.Now, Hash(tag), job.Recovery?.Target.Work.DecisionsSha256 ?? Migrated.DecisionsSha256,
                true, true, true);
            var oldClient = Fresh(job.Before.ExecutableSha256, "prior");
            var newClient = Fresh(job.After.ExecutableSha256, "candidate");
            switch (step)
            {
                case SiteStep.FreshBackup:
                    return result with { Evidence = Wire.Write(new VerifiedImage(Hash("backup"), before, original,
                        fault != "unverifiedBackup")) };
                case SiteStep.RecheckBaseline:
                    return result with { Evidence = Wire.Write(fault == "baselineDrift" ? Later : original) };
                case SiteStep.SettleActivation:
                    return result with { Evidence = Wire.Write(Fence) };
                case SiteStep.OldClient:
                    return fault == "opaque" ? result : result with { Evidence = Wire.Write(oldClient) };
                case SiteStep.Workstation:
                    return result with { Evidence = Wire.Write(Fresh(job.After.ExecutableSha256, "updated")) };
                case SiteStep.NewClient:
                    if (fault == "lostReceipt")
                    {
                        var previous = Directory.GetFiles(job.OperationDirectory, "???.bin").Order().Last();
                        Assert.Equal(SiteStep.OldClient, Wire.Read<SiteResult>(Artifacts.Read(previous)).Step);
                        File.Delete(previous);
                    }
                    newClient = fault switch
                    {
                        "none" or "visible" or "lostReceipt" => newClient,
                        "replay" => newClient with { ReceiptSha256 = oldClient.ReceiptSha256 },
                        "unauthenticated" => newClient with { EnrolledSignIn = false },
                        "noAccess" => newClient with { AccessVerified = false },
                        "noWork" => newClient with { SavedWorkReopened = false },
                        "stale" => newClient with { StartedUtc = clock.Now.AddMinutes(-1) },
                        "unrelated" => newClient with { OperationId = Guid.NewGuid() },
                        "wrongManifest" => newClient with { ManifestSha256 = before },
                        "wrongExe" => newClient with { ExecutableSha256 = job.Before.ExecutableSha256 },
                        "wrongInstance" => newClient with { InstanceId = Guid.NewGuid() },
                        "disagree" => newClient with { DecisionsSha256 = Hash("incorrect active draft") },
                        "laptopProof" => newClient with { ReceiptSha256 = Wire.Digest(Artifacts.Read(
                            Path.Combine(job.Inbox, "receipts", "priorCompatibility.bin"))) },
                        _ => throw new IOException("fail before publication")
                    };
                    return result with { Evidence = Wire.Write(newClient) };
                case SiteStep.ProtectLaterWrites:
                    var current = new VerifiedImage(Hash("later backup"), after, Protected, true);
                    return result with { Evidence = Wire.Write(new ProtectedWrites(current, Hash("backup"), fault != "unknown")) };
                case SiteStep.VerifyRecovery:
                    var image = job.Recovery!.Target;
                    var work = fault == "reopenedDecline" ? image.Work with { DecisionsSha256 = Hash("open") } : image.Work;
                    return result with { Evidence = Wire.Write(new RecoveryReadback(image.ImageSha256, work)) };
                case SiteStep.ReopenSavedWork:
                    var restored = Fresh(job.Before.ExecutableSha256, "prior restored");
                    if (fault == "declineOnClient") restored = restored with { DecisionsSha256 = Hash("2 active") };
                    return result with { Evidence = Wire.Write(new RecoveryClients(
                        restored,
                        Fresh(job.After.ExecutableSha256, fault == "reused" ? "prior" : "candidate restored"))) };
                default:
                    return result;
            }
        }
    }

    [Theory]
    [InlineData("none", "Verified")]
    [InlineData("visible", "Partial")]
    [InlineData("unverifiedBackup", "Held")]
    [InlineData("baselineDrift", "Held")]
    [InlineData("activationDrift", "NeedsReview")]
    [InlineData("missingFence", "NeedsReview")]
    [InlineData("mixedReply", "NeedsReview")]
    [InlineData("lostReceipt", "NeedsReview")]
    [InlineData("unknown", "NeedsReview")]
    [InlineData("schemaOnly", "Recovered")]
    [InlineData("interruption", "Recovered")]
    [InlineData("stopDuringChange", "Recovered")]
    [InlineData("prewriteDrift", "NeedsReview")]
    [InlineData("driftAfterProtect", "NeedsReview")]
    [InlineData("lateForward", "NeedsReview")]
    [InlineData("reopenedDecline", "NeedsReview")]
    [InlineData("declineOnClient", "NeedsReview")]
    [InlineData("reused", "NeedsReview")]
    [InlineData("declined", "RecoveredForward")]
    [InlineData("opaque", "RecoveredForward")]
    [InlineData("replay", "RecoveredForward")]
    [InlineData("unauthenticated", "RecoveredForward")]
    [InlineData("noAccess", "RecoveredForward")]
    [InlineData("noWork", "RecoveredForward")]
    [InlineData("stale", "RecoveredForward")]
    [InlineData("unrelated", "RecoveredForward")]
    [InlineData("wrongManifest", "RecoveredForward")]
    [InlineData("wrongExe", "RecoveredForward")]
    [InlineData("wrongInstance", "RecoveredForward")]
    [InlineData("disagree", "RecoveredForward")]
    [InlineData("laptopProof", "RecoveredForward")]
    public async Task StagedOrderChecksWorkAndEnrolledClientsBeforePublishing(string fault, string expected)
    {
        using var example = new DistributionTests(false, staged: true);
        var journal = Directory.CreateDirectory(Path.Combine(example.root, "journal")).FullName;
        var clock = new ManualTime(example.time);
        var inner = new Site(clock, example.seal.ProcedureSha256, fault == "visible" ? "VerifyFeed" : "none", journal);
        var site = new StagedSite(inner, clock, fault);
        var paths = new DispatchPaths(example.policy, example.target, example.procedure, example.bundle, journal);
        var result = await ReleaseDispatcher.RunAsync(paths, site, clock, _ => new Channel(inner, clock, "none"), default);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected is "Verified" or "Partial", inner.CommitCrossed);
        if (inner.CommitCrossed)
        {
            Assert.Single(inner.Steps, step => step == "OldClient");
            Assert.Single(inner.Steps, step => step == "NewClient");
            Assert.True(inner.Steps.IndexOf("OldClient") < inner.Steps.IndexOf("NewClient"));
            Assert.True(inner.Steps.IndexOf("NewClient") < inner.Steps.IndexOf("PublishFeed"));
        }
        if (expected == "RecoveredForward") Assert.True(site.Chosen?.Forward);
        if (expected == "Recovered") Assert.False(site.Chosen?.Forward);
        if (expected is ("Held" or "NeedsReview" or "Verified" or "Partial")
            && fault is not ("reused" or "reopenedDecline" or "declineOnClient"))
            Assert.DoesNotContain(SiteStep.Recover, site.Changes);
        if (fault == "lostReceipt")
        {
            Assert.True(File.Exists(Path.Combine(journal, "active.json")));
            Assert.Throws<InvalidDataException>(() => Incident.Inspect(journal));
        }
        else if (expected == "NeedsReview") Assert.Equal("ServiceUncertain", Incident.Inspect(journal).Status);
        if (expected == "Held" || fault == "activationDrift") Assert.Empty(site.Changes);
        Assert.False(inner.Exclusive);
    }

    [Fact]
    public async Task StagedOrderRefusesALegacyHostBeforeAnySiteEffect()
    {
        using var example = new DistributionTests(false, staged: true);
        var journal = Directory.CreateDirectory(Path.Combine(example.root, "journal")).FullName;
        var clock = new ManualTime(example.time);
        var site = new Site(clock, example.seal.ProcedureSha256, "none", journal);
        var paths = new DispatchPaths(example.policy, example.target, example.procedure, example.bundle, journal);
        await Assert.ThrowsAsync<InvalidDataException>(() => ReleaseDispatcher.RunAsync(paths,
            site, clock, _ => new Channel(site, clock, "none"), default));
        Assert.Empty(site.Steps);
        Assert.Empty(Directory.GetFiles(journal));
    }
}
