using Companion.Delivery;
using Companion.Dispatch;
using Companion.Protocol;

public sealed partial class DistributionTests
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        internal DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class Site(ManualTime time, string reviewed, string fault, string journal) : IReleaseSite
    {
        public string ProcedureSha256 => reviewed;
        public List<string> Steps { get; } = [];
        private sealed class Lease(Action release) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
        }
        public bool Exclusive { get; private set; }
        public bool CommitCrossed { get; private set; }
        public Task<IAsyncDisposable> AcquireAsync(SiteSelection selection, CancellationToken token)
        {
            Assert.False(Exclusive);
            Exclusive = true;
            return Task.FromResult<IAsyncDisposable>(new Lease(() => Exclusive = false));
        }
        public Task<SiteResult> ExecuteAsync(SiteStep step, SiteSelection selection, Action gate, CancellationToken token)
        {
            Assert.True(Exclusive);
            string action = step.ToString();
            Steps.Add(action);
            Assert.True(File.Exists(Path.Combine(journal, "active.json")));
            if (fault == "stopBeforeCommit" && step == SiteStep.PublishFeed)
                File.WriteAllText(Path.Combine(journal, "stop"), "stop");
            if (fault == "unknownActivation" && step is SiteStep.Activate or SiteStep.SettleActivation)
                throw new IOException("unknown");
            gate();
            if (step == SiteStep.PublishFeed) CommitCrossed = true;
            if (fault == action || (fault == "failedRecovery" && step is SiteStep.NewClient or SiteStep.ProtectLaterWrites))
                throw new IOException("fictional fault - should stay private");
            if (fault == "lateProtection" && step == SiteStep.NewClient) throw new IOException("stop");
            if (fault == "lateProtection" && step == SiteStep.ProtectLaterWrites) time.Now = time.Now.AddMinutes(51);
            if (step == SiteStep.Observe && fault != "shortObservation")
                time.Now = time.Now.AddMinutes(selection.Approval.ObservationMinutes);
            if (step == SiteStep.OldClient)
            {
                if (fault == "late") time.Now = time.Now.AddMinutes(42);
                if (fault == "revoked") File.WriteAllText(Path.Combine(journal, "stop"), "stop");
                if (fault == "regression") time.Now = time.Now.AddMinutes(-1);
                if (fault == "spent") time.Now = time.Now.AddMinutes(70);
            }
            var sha = selection.RequiredDigest(step);
            if (fault == "wrongIdentity" && step == SiteStep.NewClient) sha = selection.Before.ExecutableSha256;
            var id = selection.Approval.OperationId;
            if (fault == "foreign" && step == SiteStep.FreshBackup) id = Guid.NewGuid();
            return Task.FromResult(new SiteResult(id, step, time.Now, sha, Wire.Write(new { action, id })));
        }
    }

    private sealed class Channel(Site site, ManualTime clock, string fault) : IInstallerChannel
    {
        public Task<SetupObservation> BaselineAsync(CancellationToken ct)
        {
            site.Steps.Add("ReadOldSetup");
            var t = DeliveryTests.Target;
            return Task.FromResult(new SetupObservation(t.ExpectedETag, t.PreviousSetupBytes,
                fault == "oldSetup" ? new string('0', 64) : t.PreviousSetupSha256, clock.Now));
        }

        public Task VerifyTagAsync(CancellationToken ct)
        {
            if (fault == "changedBeforeFeed") throw new InvalidDataException("changed");
            return Task.CompletedTask;
        }

        public Task<SetupObservation> PublishAsync(Stream file, string digest, long length, Action gate,
            Action beforeFinalPut, CancellationToken ct)
        {
            site.Steps.Add("Setup");
            Assert.Equal(digest, Wire.Digest(file));
            Assert.Equal(file.Length, length);
            gate();
            beforeFinalPut();
            Assert.True(site.Exclusive);
            if (fault == "uncertain") throw new PublicationUncertainException();
            return Task.FromResult(new SetupObservation("\"new\"", length,
                fault == "badReadback" ? new string('0', 64) : digest, clock.Now));
        }

        public Task<SetupObservation> InspectAsync(long bytes, string digest, CancellationToken ct)
        {
            site.Steps.Add("ReadAfterUncertain");
            return Task.FromResult(new SetupObservation("\"new\"", bytes, digest, clock.Now));
        }
    }

    [Theory]
    [InlineData("none", "Verified")]
    [InlineData("oldSetup", "Held")]
    [InlineData("foreign", "Held")]
    [InlineData("FreshBackup", "Held")]
    [InlineData("Activate", "Recovered")]
    [InlineData("NewClient", "Recovered")]
    [InlineData("wrongIdentity", "Recovered")]
    [InlineData("late", "Recovered")]
    [InlineData("lateProtection", "NeedsReview")]
    [InlineData("stopBeforeCommit", "Partial")]
    [InlineData("unknownActivation", "NeedsReview")]
    [InlineData("changedBeforeFeed", "Recovered")]
    [InlineData("RecheckBaseline", "Held")]
    [InlineData("spent", "NeedsReview")]
    [InlineData("regression", "NeedsReview")]
    [InlineData("revoked", "Recovered")]
    [InlineData("failedRecovery", "NeedsReview")]
    [InlineData("PublishFeed", "Partial")]
    [InlineData("VerifyFeed", "Partial")]
    [InlineData("DownloadInstaller", "Partial")]
    [InlineData("uncertain", "Partial")]
    [InlineData("badReadback", "Partial")]
    [InlineData("Workstation", "Partial")]
    [InlineData("shortObservation", "Partial")]
    public async Task OneAttemptPreservesRecoveryAndRefusesASecondRun(string fault, string expected)
    {
        var journal = Directory.CreateDirectory(Path.Combine(root, "journal")).FullName;
        var clock = new ManualTime(time);
        var site = new Site(clock, seal.ProcedureSha256, fault, journal);
        var job = new DispatchPaths(policy, target, procedure, bundle, journal);
        Task<DispatchReceipt> Run() => ReleaseDispatcher.RunAsync(job, site, clock,
            _ => new Channel(site, clock, fault), default);
        var receipt = await Run();
        Assert.Equal(expected, receipt.Status);
        Assert.Equal(approval.OperationId, receipt.OperationId);
        Assert.Equal(expected is "Partial" or "NeedsReview", File.Exists(Path.Combine(journal, "active.json")));
        if (expected is "Partial" or "NeedsReview")
        {
            var report = Companion.Updater.Incident.Inspect(journal);
            Assert.Equal(approval.OperationId, report.OperationId);
            Assert.Equal(expected == "Partial" ? "PublicationUncertain" : "ServiceUncertain", report.Status);
        }
        if (expected == "Verified")
            Assert.Equal(["Baseline", "ReadOldSetup", "FreshBackup", "RecheckBaseline", "Activate", "Health", "OldClient", "NewClient",
                "PublishFeed", "VerifyFeed", "DownloadInstaller", "Setup", "Workstation", "Observe"], site.Steps);
        if (expected == "Recovered")
            Assert.Equal(["ProtectLaterWrites", "Recover", "VerifyRecovery", "ReopenSavedWork"], site.Steps.TakeLast(4));
        if (expected == "Partial") Assert.DoesNotContain("Recover", site.Steps);
        if (expected != "Partial" && expected != "Verified") Assert.DoesNotContain("PublishFeed", site.Steps);
        Assert.False(site.Exclusive);
        if (fault == "stopBeforeCommit") Assert.False(site.CommitCrossed);
        if (fault is "unknownActivation" or "lateProtection") Assert.DoesNotContain("Recover", site.Steps);
        if (fault == "uncertain") Assert.Equal("ReadAfterUncertain", site.Steps[^1]);
        if (fault is "Workstation" or "shortObservation") Assert.Contains("Workstation", site.Steps);
        if (fault == "shortObservation") Assert.Contains("Observe", site.Steps);
        int actions = site.Steps.Count;
        clock.Now = time;
        await Assert.ThrowsAnyAsync<Exception>(Run);
        Assert.Equal(actions, site.Steps.Count);
        foreach (var file in Directory.GetFiles(journal, "*.json", SearchOption.AllDirectories))
            Assert.DoesNotContain("should stay private", File.ReadAllText(file));
    }

    [Fact]
    public async Task NoStaleSetupCanReachTheSiteEvenIfTheOrderIsSigned()
    {
        using var same = new DistributionTests(true);
        var journal = Directory.CreateDirectory(Path.Combine(same.root, "journal")).FullName;
        var clock = new ManualTime(same.time);
        var site = new Site(clock, same.seal.ProcedureSha256, "none", journal);
        await Assert.ThrowsAsync<InvalidDataException>(() => ReleaseDispatcher.RunAsync(
            new DispatchPaths(same.policy, same.target, same.procedure, same.bundle, journal),
            site, clock, _ => new Channel(site, clock, "none"), default));
        Assert.Empty(site.Steps);
        Assert.Empty(Directory.GetFiles(journal));
    }

    [Fact]
    public async Task UnchangedServiceStaysInPlace()
    {
        using var same = new DistributionTests(false, false);
        var journal = Directory.CreateDirectory(Path.Combine(same.root, "journal")).FullName;
        var clock = new ManualTime(same.time);
        var site = new Site(clock, same.seal.ProcedureSha256, "none", journal);
        var receipt = await ReleaseDispatcher.RunAsync(
            new DispatchPaths(same.policy, same.target, same.procedure, same.bundle, journal),
            site, clock, _ => new Channel(site, clock, "none"), default);
        Assert.True(receipt.WithinHour);
        Assert.DoesNotContain("Activate", site.Steps);
        Assert.Contains("OldClient", site.Steps);
        Assert.Contains("NewClient", site.Steps);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("active.json")]
    [InlineData("changedTarget")]
    [InlineData("changedProcedure")]
    [InlineData("journalInBundle")]
    public async Task AnInterruptedOrUnreviewedOperationCannotReachTheSite(string fault)
    {
        var journal = Directory.CreateDirectory(Path.Combine(root, "journal")).FullName;
        var clock = new ManualTime(time);
        var site = new Site(clock, fault == "changedProcedure" ? new string('B',64) : seal.ProcedureSha256, fault, journal);
        if (fault is "stop" or "active.json") File.WriteAllText(Path.Combine(journal, fault), "blocked");
        if (fault == "changedTarget") File.AppendAllText(target, " ");
        if (fault == "journalInBundle") journal = bundle;
        await Assert.ThrowsAnyAsync<Exception>(() => ReleaseDispatcher.RunAsync(
            new DispatchPaths(policy, target, procedure, bundle, journal), site, clock,
            _ => new Channel(site, clock, fault), default));
        Assert.Empty(site.Steps);
    }
}
