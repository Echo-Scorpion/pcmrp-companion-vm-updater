using System.Text;
using Companion.Protocol;
using Companion.Updater;

public sealed class CoordinatorTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("vm-proof-").FullName;
    private string Root => Path.Combine(temp, "practice");
    private string Target(string file) => Path.Combine(Root, "target", file);
    private string Inbox(string file) => Path.Combine(Root, "inbox", file);
    private static string Hash(string file) => Wire.Digest(File.ReadAllBytes(file));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PromotesTheSelectedPairOnlyOnce(bool changes)
    {
        Practice.Create(Root, changes);
        var before = File.GetLastWriteTimeUtc(Target("service.zip"));
        var r = new Coordinator(Root).Run();
        Assert.Equal("Verified", r.Status);
        Assert.Equal(Hash(Inbox("installer.bin")), Hash(Target("setup.bin")));
        Assert.Equal(Hash(Inbox("installer.bin")), Hash(Target("installer.bin")));
        Assert.Equal(Hash(Inbox("service.zip")), Hash(Target("service.zip")));
        Assert.Equal(Hash(Inbox("stable.json")), Hash(Target("current.json")));
        if (!changes) Assert.Equal(before, File.GetLastWriteTimeUtc(Target("service.zip")));
        var repeat = new Coordinator(Root).Run();
        Assert.Equal(r.OperationId, repeat.OperationId);
        Assert.Equal(r.Events, repeat.Events);
    }

    [Theory]
    [InlineData(Fault.Backup, "Held", false)]
    [InlineData(Fault.Service, "Recovered", false)]
    [InlineData(Fault.Login, "Recovered", false)]
    [InlineData(Fault.Setup, "Partial", true)]
    [InlineData(Fault.Workstation, "Partial", true)]
    public void FaultBoundaries(Fault fault, string expected, bool visible)
    {
        Practice.Create(Root, true);
        string old = Hash(Target("service.zip"));
        var r = new Coordinator(Root).Run(fault);
        Assert.Equal(expected, r.Status);
        Assert.Equal(Hash(Inbox(visible ? "stable.json" : "baseline.json")), Hash(Target("current.json")));
        Assert.Equal(visible ? Hash(Inbox("service.zip")) : old, Hash(Target("service.zip")));
        if (fault == Fault.Login) Assert.Equal(Practice.NewWork, File.ReadAllText(Target("work.txt")));
        Assert.Equal(r.Events, new Coordinator(Root).Run().Events);
    }

    [Fact]
    public void DriftDoesNotOverwriteTheNewerState()
    {
        Practice.Create(Root, true);
        File.AppendAllText(Target("service.zip"), "later work");
        string actual = Hash(Target("service.zip"));
        Assert.Equal("Held", new Coordinator(Root).Run().Status);
        Assert.Equal(actual, Hash(Target("service.zip")));
    }

    [Fact]
    public void TamperedCandidateDoesNotReachTheTarget()
    {
        Practice.Create(Root, true);
        File.WriteAllText(Inbox("service.zip"), "different release");
        Assert.Throws<InvalidDataException>(() => new Coordinator(Root).Run());
        Assert.False(File.Exists(Path.Combine(Root, "receipt.json")));
    }

    [Theory]
    [InlineData("Applying", "Held")]
    [InlineData("ServiceWritten", "Verified")]
    [InlineData("Publishing", "Partial")]
    [InlineData("InstallerWritten", "Partial")]
    [InlineData("FeedWritten", "Verified")]
    [InlineData("SetupWritten", "Verified")]
    [InlineData("DesktopWritten", "Verified")]
    public void InterruptedEffectsAreReconciledNotReplayed(string point, string status)
    {
        Practice.Create(Root, true);
        var interrupted = new Coordinator(Root, checkpoint: name =>
        {
            if (name == point) throw new OperationCanceledException(point);
        });
        Assert.Throws<OperationCanceledException>(() => interrupted.Run());
        var before = interrupted.Status();
        var resumed = new Coordinator(Root);
        Assert.Equal(before.Events, resumed.Run().Events);
        var next = resumed.Run(reconcile: true);
        Assert.Equal(status, next.Status);
        Assert.Equal(before.OperationId, next.OperationId);
        Assert.Equal(1, next.Events.Count(x => x.Contains("| Applying |")));
        Assert.False(next.SafeToDisconnect);
        Assert.False(next.ProductionAuthorized);
    }

    [Fact]
    public void RecoveryNeverOverwritesUnknownWork()
    {
        Practice.Create(Root, true);
        var op = new Coordinator(Root, checkpoint: stage =>
        {
            if (stage == "Recovering") File.WriteAllText(Target("work.txt"), "another writer");
        });
        Assert.Equal("NeedsReview", op.Run(Fault.Login).Status);
        Assert.Equal("another writer", File.ReadAllText(Target("work.txt")));
    }

    [Fact]
    public void RevocationAfterBackupLeavesTargetAlone()
    {
        Practice.Create(Root, true);
        var before = Hash(Target("service.zip"));
        var op = new Coordinator(Root, checkpoint: stage =>
        {
            if (stage == "BackedUp") File.WriteAllText(Path.Combine(Root, "revoked"), "hold");
        });
        Assert.Equal("Held", op.Run().Status);
        Assert.Equal(before, Hash(Target("service.zip")));
    }

    [Fact]
    public void ChangedApprovalCannotClaimAnExistingReceipt()
    {
        Practice.Create(Root, false);
        new Coordinator(Root).Run();
        var other = Practice.Create(Path.Combine(temp, "other"), false);
        File.Copy(Path.Combine(other, "inbox", "approval.p7m"), Inbox("approval.p7m"), true);
        Assert.Throws<InvalidDataException>(() => new Coordinator(Root).Run());
    }

    [Fact]
    public void ExclusiveOwnershipPreventsTwoWriters()
    {
        Practice.Create(Root, true);
        var observed = false;
        var op = new Coordinator(Root, checkpoint: stage =>
        {
            if (stage != "Accepted") return;
            Assert.Throws<IOException>(() => new Coordinator(Root).Run());
            observed = true;
        });
        Assert.Equal("Verified", op.Run().Status);
        Assert.True(observed);
    }

    [Fact]
    public void SubstitutedStableRecordBlocksPublication()
    {
        Practice.Create(Root, true);
        var service = Hash(Target("service.zip"));
        var installer = Hash(Target("installer.bin"));
        File.Copy(Inbox("baseline.json"), Inbox("stable.json"), true);
        var result = new Coordinator(Root).Run();
        Assert.Equal("Recovered", result.Status);
        Assert.Equal(service, Hash(Target("service.zip")));
        Assert.Equal(installer, Hash(Target("installer.bin")));
        Assert.Equal(Practice.NewWork, File.ReadAllText(Target("work.txt")));
        Assert.Equal(Hash(Inbox("baseline.json")), Hash(Target("current.json")));
    }

    private sealed class FutureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddHours(3);
    }

    [Theory]
    [InlineData("ServiceWritten", "NeedsReview")]
    [InlineData("FeedWritten", "Partial")]
    public void ExpiredWindowDuringInterruptionRequiresActionableStatus(string stop, string expected)
    {
        Practice.Create(Root, true);
        Assert.Throws<OperationCanceledException>(() => new Coordinator(Root, checkpoint: stage =>
        {
            if (stage == stop) throw new OperationCanceledException();
        }).Run());
        var actual = new Coordinator(Root, new FutureClock()).Run(reconcile: true);
        Assert.Equal(expected, actual.Status);
        Assert.Equal(expected, new Coordinator(Root).Status().Status);
    }

    [Theory]
    [InlineData("Syncing", "service.zip", "setup.bin")]
    [InlineData("Workstation", "current.json", "desktop.bin")]
    public void DriftInThePreviousStagePreventsDownstreamMutation(string stage, string changed, string next)
    {
        Practice.Create(Root, true);
        var original = Hash(Target(next));
        var receipt = new Coordinator(Root, checkpoint: name =>
        {
            if (name == stage) File.WriteAllText(Target(changed), "different");
        }).Run();
        Assert.Equal("Partial", receipt.Status);
        Assert.Equal(original, Hash(Target(next)));
    }

    public void Dispose() => Directory.Delete(temp, true);
}
