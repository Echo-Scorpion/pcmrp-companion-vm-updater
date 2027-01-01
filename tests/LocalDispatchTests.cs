using Companion.Dispatch;
using Companion.Protocol;

public sealed partial class DistributionTests
{
    private sealed class CustodySite(StagedSite host, CancellationTokenSource laptop, string fault,
        string journal) : IStagedReleaseSite
    {
        public string ProcedureSha256 => host.ProcedureSha256;
        public async Task<IAsyncDisposable> AcquireAsync(SiteSelection job, CancellationToken token)
        {
            Assert.False(File.Exists(Path.Combine(job.OperationDirectory, "custody.json")));
            var lease = await host.AcquireAsync(job, token);
            if (fault == "before") laptop.Cancel();
            return lease;
        }

        public Task<SiteResult> ChangeAsync(SiteStep step, SiteSelection job, Action<WorkState> gate,
            CancellationToken token) => host.ChangeAsync(step, job, gate, token);

        public Task<SiteResult> PublishAsync(SiteSelection job, Action<ServiceReading> gate, CancellationToken token) =>
            host.PublishAsync(job, gate, token);

        public Task<SiteResult> ExecuteAsync(SiteStep step, SiteSelection job, Action gate, CancellationToken token)
        {
            if (step == SiteStep.Baseline)
            {
                laptop.Cancel();
                if (fault == "lostCustody")
                    File.Delete(Path.Combine(job.OperationDirectory, "custody.json"));
            }
            if (step == SiteStep.NewClient && fault == "stop")
                File.WriteAllText(Path.Combine(journal, "stop"), "stop");
            return host.ExecuteAsync(step, job, gate, token);
        }
    }

    [Theory]
    [InlineData("before", "Held")]
    [InlineData("after", "Verified")]
    [InlineData("stop", "RecoveredForward")]
    [InlineData("lostCustody", "NeedsReview")]
    [InlineData("wrongSelection", "Rejected")]
    public async Task LocalDispatchTakesCustodyOnceUnderTheLease(string fault, string expected)
    {
        using var example = new DistributionTests(false, staged: true);
        using var laptop = new CancellationTokenSource();
        var journal = Directory.CreateDirectory(Path.Combine(example.root, "journal")).FullName;
        var clock = new ManualTime(example.time);
        var inner = new Site(clock, example.seal.ProcedureSha256, "none", journal);
        var site = new CustodySite(new StagedSite(inner, clock, "none"), laptop, fault, journal);
        var paths = new DispatchPaths(example.policy, example.target, example.procedure, example.bundle, journal);
        var order = new LocalOrder(example.approval.OperationId, example.seal.ApprovalSha256,
            Wire.Digest(Artifacts.Read(Path.Combine(example.bundle, "distribution.p7m"))));
        if (fault == "wrongSelection") order = order with { OperationId = Guid.NewGuid() };
        Task<DispatchReceipt> Run() => ReleaseDispatcher.RunAsync(paths, site, clock,
            _ => new Channel(inner, clock, "none"), laptop.Token, order);
        if (fault is "wrongSelection" or "lostCustody")
        {
            await Assert.ThrowsAsync<InvalidDataException>(Run);
            Assert.DoesNotContain("Activate", inner.Steps);
            Assert.Equal(fault == "lostCustody", File.Exists(Path.Combine(journal, "active.json")));
            Assert.False(inner.Exclusive);
            return;
        }

        var reported = await Run();
        Assert.Equal(expected, reported.Status);
        Assert.True(laptop.IsCancellationRequested);
        Assert.False(inner.Exclusive);
        Assert.Equal(expected == "Verified", inner.CommitCrossed);
        var path = Path.Combine(journal, order.OperationId.ToString("N"), "custody.json");
        if (fault == "before")
        {
            Assert.False(File.Exists(path));
            Assert.Empty(inner.Steps);
        }
        else
        {
            var receipt = Wire.Read<LocalCustody>(Artifacts.Read(path));
            Assert.Equal(order, receipt.Order);
            Assert.Equal(example.approval.Destination, receipt.Destination);
            Assert.Equal(example.seal.DeadlineUtc, receipt.DeadlineUtc);
            Assert.InRange(receipt.AcceptedUtc, example.approval.ApprovedUtc, reported.RecordedUtc);
        }
        var count = inner.Steps.Count;
        await Assert.ThrowsAsync<InvalidDataException>(() => ReleaseDispatcher.RunAsync(paths, site, clock,
            _ => new Channel(inner, clock, "none"), default, order));
        Assert.Equal(count, inner.Steps.Count);
    }
}
