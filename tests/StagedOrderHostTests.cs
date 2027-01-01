using Companion.Delivery;
using Companion.Dispatch;
using Companion.Protocol;

public sealed partial class DistributionTests
{
    // All sites, file bytes, enrolled desktops, gateway visits and elapsed minutes
    // are fictional. This fixture cannot connect to Windows or a delivery service.
    private sealed class FictionalHost : IStagedControls, IInstallerChannel, IAsyncDisposable
    {
        private static string Hash(string text) => Wire.Digest(Wire.Write(text));
        private readonly ManualTime time;
        private readonly string fault;
        private readonly Release old, next;
        private readonly WorkState start;
        private readonly Guid operation;
        private readonly CancellationTokenSource shutdown;
        private WorkState work;
        private byte[] feed, installer = [];
        private string manifest;
        private MigrationFence? durable;
        private string? restored;
        private bool leased;
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<NativeRequest> Visits { get; } = [];
        internal List<string> Changes { get; } = [];
        internal bool Leased => leased;
        internal SiteIdentity Pin { get; }
        public SiteIdentity Identity => Pin;

        internal FictionalHost(DistributionTests example, ManualTime time, CancellationTokenSource shutdown, string fault)
        {
            this.time = time;
            this.fault = fault;
            this.shutdown = shutdown;
            var trust = Wire.Read<Trust>(Artifacts.Read(Path.Combine(example.root, "synthetic", "trust.json")));
            feed = Artifacts.Read(Path.Combine(example.bundle, "baseline.json"));
            old = Release.Read(feed, trust.PublisherSha256, "stable");
            next = Release.Read(Artifacts.Read(Path.Combine(example.bundle, "candidate.json")),
                trust.PublisherSha256, "candidate");
            Pin = new(fault == "otherDestination" ? "another-site" : example.approval.Destination,
                Guid.NewGuid(), Hash("enrolled gateway"),
                example.seal.ProcedureSha256);
            operation = example.approval.OperationId;
            manifest = fault == "wrongService" ? next.BackendManifestSha256 : old.BackendManifestSha256;
            if (fault == "wrongFeed") feed = "another stable feed"u8.ToArray();
            work = start = new(Pin.InstanceId, Hash("head"), Hash("saved work"), Hash("decision"));
        }

        public Task<IAsyncDisposable> AcquireAsync(Guid operationId, CancellationToken token)
        {
            Assert.Equal(operation, operationId);
            Assert.False(leased);
            leased = true;
            return Task.FromResult<IAsyncDisposable>(this);
        }

        public ValueTask DisposeAsync()
        {
            leased = false;
            return ValueTask.CompletedTask;
        }

        public async Task<ServiceReading> ReadServiceAsync(CancellationToken token)
        {
            await Resume.Task.WaitAsync(token);
            Assert.True(leased);
            if (Changes.Count == 0 && fault == "initialStopped")
                return new(manifest, work, null, false) { QuiescedImageSha256 = Hash("original") };
            if (Changes.Count == 1 && fault.StartsWith("stopped", StringComparison.Ordinal))
                return new(manifest, fault == "stoppedDrift" ? work with { SavedWorkSha256 = Hash("other") } : work,
                    fault == "stoppedRestored" ? Hash("other") : null, fault == "stoppedRunning")
                {
                    QuiescedImageSha256 = fault switch
                    {
                        "stoppedMissing" => null,
                        "stoppedWrong" => Hash("other"),
                        _ => Hash("original")
                    }
                };
            return new(manifest, work, restored, true);
        }

        public Task<byte[]> ReadFeedAsync(CancellationToken token) => Task.FromResult(feed.ToArray());

        public Task<VerifiedImage> BackupAsync(Action gate, CancellationToken token)
        {
            gate();
            Changes.Add("Backup");
            return Task.FromResult(new VerifiedImage(Hash("original"), manifest,
                fault == "alienBackup" ? work with { InstanceId = Guid.NewGuid() } : work, true));
        }

        public Task ActivateAsync(Stream package, VerifiedImage backup, Action<WorkState> gate,
            CancellationToken token)
        {
            Assert.Equal(next.BackendSha256, Wire.Digest(package));
            gate(work);
            Changes.Add("Activate");
            work = work with { SavedWorkSha256 = Hash("migrated shape") };
            durable = new(backup.ImageSha256, start, work);
            manifest = next.BackendManifestSha256;
            if (fault is "lateActivation" or "atReserve")
                time.Now = time.Now.AddMinutes(fault == "lateActivation" ? 41 : 50);
            if (fault is "lostActivation" or "missingSettlement") throw new IOException("activation reply lost");
            return Task.CompletedTask;
        }

        private int readings;
        public Task<SettledActivation> ReadActivationAsync(CancellationToken token)
        {
            bool unrelated = fault == "missingSettlement" || (fault == "mixedSettlement" && readings++ == 0);
            return Task.FromResult(new SettledActivation(unrelated ? Guid.NewGuid() : operation, manifest, durable!));
        }

        public Task<ProtectedWrites> ProtectAsync(VerifiedImage original, Action gate, CancellationToken token)
        {
            gate();
            Changes.Add("Protect");
            return Task.FromResult(new ProtectedWrites(new(Hash("protected"), manifest, work, true),
                original.ImageSha256, true));
        }

        public Task RestoreAsync(VerifiedImage selected, Action<WorkState> gate, CancellationToken token)
        {
            gate(work);
            Changes.Add(selected.ManifestSha256 == old.BackendManifestSha256 ? "Rollback" : "Forward");
            manifest = selected.ManifestSha256;
            restored = selected.ImageSha256;
            work = selected.Work;
            return Task.CompletedTask;
        }

        public Task<NativeObservation> VisitAsync(NativeRequest request, CancellationToken token)
        {
            Visits.Add(request);
            var prior = request.Visit is ClientVisit.Prior or ClientVisit.RestoredPrior;
            var client = prior ? old : next;
            var result = new NativeObservation(request, Pin.GatewaySha256, work.InstanceId,
                client.ExecutableSha256, manifest, time.Now, Hash(request.Challenge.ToString()),
                work.DecisionsSha256, true, true, true);
            if (request.Visit == ClientVisit.Candidate)
            {
                if (fault == "shutdown") shutdown.Cancel();
                if (fault is "later" or "staleCandidate")
                {
                    work = work with { WriteHeadSha256 = Hash("decline"), DecisionsSha256 = Hash("closed") };
                    if (fault == "later") throw new IOException("later work");
                }
                result = fault switch
                {
                    "staleChallenge" => result with { Request = request with { Challenge = Visits[0].Challenge } },
                    "otherGateway" => result with { GatewaySha256 = Hash("test gateway") },
                    "repeatedTrace" => result with { ReceiptSha256 = Hash(Visits[0].Challenge.ToString()) },
                    "wrongClient" => result with { ExecutableSha256 = old.ExecutableSha256 },
                    _ => result
                };
            }
            if (request.Visit == ClientVisit.Updated && fault == "staleUpdate")
                result = result with { DecisionsSha256 = Hash("stale") };
            return Task.FromResult(result);
        }

        public async Task PublishAsync(string expectedFeedSha256, byte[] stable, Stream payload, Action<ServiceReading> gate,
            CancellationToken token)
        {
            Assert.Equal([ClientVisit.Prior, ClientVisit.Candidate], Visits.Select(v => v.Visit));
            Assert.Equal(expectedFeedSha256, Wire.Digest(feed));
            using var copy = new MemoryStream();
            await payload.CopyToAsync(copy, token);
            if (fault == "lateDecision")
                work = work with { WriteHeadSha256 = Hash("another decline"), DecisionsSha256 = Hash("closed") };
            var live = await ReadServiceAsync(token);
            gate(fault == "stoppedPublish" ? live with { QuiescedImageSha256 = Hash("original") } : live);
            Changes.Add("Feed");
            installer = copy.ToArray();
            if (fault == "badDownload") installer[^1] ^= 1;
            if (fault == "extraBytes") installer = [.. installer, 0];
            if (fault != "unpublished") feed = stable;
        }

        public Task<Stream> DownloadAsync(CancellationToken token) =>
            Task.FromResult<Stream>(new MemoryStream(installer, writable: false));

        public Task ObserveAsync(TimeSpan duration, CancellationToken token)
        {
            if (fault != "shortWatch") time.Now += duration;
            if (fault == "serviceDrift") manifest = old.BackendManifestSha256;
            return Task.CompletedTask;
        }

        public Task<SetupObservation> BaselineAsync(CancellationToken ct)
        {
            var target = DeliveryTests.Target;
            return Task.FromResult(new SetupObservation(target.ExpectedETag, target.PreviousSetupBytes,
                target.PreviousSetupSha256, time.Now));
        }

        public Task VerifyTagAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<SetupObservation> PublishAsync(Stream file, string digest, long length, Action gate,
            Action beforeFinalPut, CancellationToken ct)
        {
            gate();
            beforeFinalPut();
            Changes.Add("Setup");
            return Task.FromResult(new SetupObservation("\"after\"", file.Length, Wire.Digest(file), time.Now));
        }

        public Task<SetupObservation> InspectAsync(long bytes, string digest, CancellationToken ct) =>
            throw new InvalidOperationException("unexpected installer readback");
    }

    [Theory]
    [InlineData("ok", "Verified", "Backup Activate Feed Setup")]
    [InlineData("wrongService", "Held", "")]
    [InlineData("wrongFeed", "Held", "")]
    [InlineData("alienBackup", "Held", "Backup")]
    [InlineData("stopped", "Verified", "Backup Activate Feed Setup")]
    [InlineData("initialStopped", "Held", "")]
    [InlineData("stoppedWrong", "Held", "Backup")]
    [InlineData("stoppedDrift", "Held", "Backup")]
    [InlineData("stoppedMissing", "Held", "Backup")]
    [InlineData("stoppedRestored", "Held", "Backup")]
    [InlineData("stoppedRunning", "Held", "Backup")]
    [InlineData("stoppedPublish", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("staleChallenge", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("otherGateway", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("wrongClient", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("repeatedTrace", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("lostActivation", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("missingSettlement", "NeedsReview", "Backup Activate")]
    [InlineData("mixedSettlement", "NeedsReview", "Backup Activate")]
    [InlineData("lateActivation", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("atReserve", "NeedsReview", "Backup Activate")]
    [InlineData("shutdown", "Recovered", "Backup Activate Protect Rollback")]
    [InlineData("later", "RecoveredForward", "Backup Activate Protect Forward")]
    [InlineData("staleCandidate", "RecoveredForward", "Backup Activate Protect Forward")]
    [InlineData("lateDecision", "RecoveredForward", "Backup Activate Protect Forward")]
    [InlineData("unpublished", "Partial", "Backup Activate Feed")]
    [InlineData("badDownload", "Partial", "Backup Activate Feed")]
    [InlineData("extraBytes", "Partial", "Backup Activate Feed")]
    [InlineData("shortWatch", "Partial", "Backup Activate Feed Setup")]
    [InlineData("serviceDrift", "Partial", "Backup Activate Feed Setup")]
    [InlineData("staleUpdate", "Partial", "Backup Activate Feed Setup")]
    public async Task IndependentStagedHostSupervisesOneLocalOrder(string fault, string expected, string changes)
    {
        using var example = new DistributionTests(false, staged: true);
        using var request = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var clock = new ManualTime(example.time);
        var journal = Directory.CreateDirectory(Path.Combine(example.root, "journal")).FullName;
        var paths = new DispatchPaths(example.policy, example.target, example.procedure, example.bundle, journal);
        var order = new LocalOrder(example.approval.OperationId, example.seal.ApprovalSha256,
            Wire.Digest(Artifacts.Read(Path.Combine(example.bundle, "distribution.p7m"))));
        var controls = new FictionalHost(example, clock, stopping, fault);
        var host = new StagedOrderHost(paths, order, controls);
        Task<DispatchReceipt> Run() => host.RunAsync(clock, _ => controls, request.Token, stopping.Token);
        var completion = Run();
        var custody = await host.Custody.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(order, custody?.Order);
        Assert.True(controls.Leased);
        Assert.False(completion.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(Run);
        request.Cancel();
        controls.Resume.SetResult();
        var result = await completion;
        Assert.Equal(expected, result.Status);
        Assert.Equal(changes, string.Join(' ', controls.Changes));
        Assert.False(controls.Leased);
        Assert.Equal(expected is "Partial" or "NeedsReview", File.Exists(Path.Combine(journal, "active.json")));
        Assert.All(controls.Visits, v => Assert.Equal(order.OperationId, v.OperationId));
        Assert.Equal(controls.Visits.Count, controls.Visits.Select(v => v.Challenge).Distinct().Count());
        if (expected == "Verified")
            Assert.Equal([ClientVisit.Prior, ClientVisit.Candidate, ClientVisit.Updated],
                controls.Visits.Select(v => v.Visit));
        if (expected is "Recovered" or "RecoveredForward")
            Assert.Equal([ClientVisit.RestoredPrior, ClientVisit.RestoredCandidate],
                controls.Visits.TakeLast(2).Select(v => v.Visit));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("otherDestination")]
    [InlineData("requestCancelled")]
    [InlineData("stopping")]
    public async Task IndependentStagedHostRejectsBeforeClaimOrCustody(string fault)
    {
        using var example = new DistributionTests(false, staged: fault != "legacy");
        using var request = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        if (fault == "requestCancelled") request.Cancel();
        if (fault == "stopping") stopping.Cancel();
        var clock = new ManualTime(example.time);
        var journal = Directory.CreateDirectory(Path.Combine(example.root, "journal")).FullName;
        var paths = new DispatchPaths(example.policy, example.target, example.procedure, example.bundle, journal);
        var order = new LocalOrder(example.approval.OperationId, example.seal.ApprovalSha256,
            Wire.Digest(Artifacts.Read(Path.Combine(example.bundle, "distribution.p7m"))));
        var controls = new FictionalHost(example, clock, stopping, fault);
        var host = new StagedOrderHost(paths, order, controls);
        Task<DispatchReceipt> Run() => host.RunAsync(clock, _ => controls, request.Token, stopping.Token);
        if (fault is "requestCancelled" or "stopping")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.Null(await host.Custody);
        Assert.Empty(Directory.GetFileSystemEntries(journal));
        Assert.False(controls.Leased);
        Assert.Empty(controls.Changes);
    }
}
