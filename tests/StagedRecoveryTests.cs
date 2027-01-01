using Companion.Dispatch;
using Companion.Protocol;

public sealed class StagedRecoveryTests
{
    private static string Hash(string value) => Wire.Digest(Wire.Write(value));
    private static readonly string Before = Hash("previous service"), After = Hash("candidate service");
    private static readonly WorkState Original = new(Guid.NewGuid(), Hash("save #1"), Hash("draft 1"), Hash("1 active"));
    private static readonly WorkState Migrated = Original with { SavedWorkSha256 = Hash("draft 1, extra columns") };
    private static readonly VerifiedImage Backup = new(Hash("old data"), Before, Original, true);
    private static readonly MigrationFence Fence = new(Backup.ImageSha256, Original, Migrated);
    private static readonly WorkState Declined = new(Original.InstanceId, Hash("save #1, save #2, decline #2"),
        Hash("drafts 1 and 2, history"), Hash("no active draft"));
    private static ProtectedWrites Protect(WorkState work) => new(
        new VerifiedImage(Hash("restored new data"), After, work, true), Backup.ImageSha256, true);

    [Fact]
    public void SchemaOnlyChangeCanReturnOnlyToTheMatchingOlderPair()
    {
        var plan = RecoveryPlan.Select(Before, After, Backup, Fence, Protect(Migrated));
        Assert.False(plan.Forward);
        Assert.Equal(Backup, plan.Target);
        Assert.Equal(Migrated, plan.ProtectedWork);
        plan.Verify(new(Backup.ImageSha256, Original));
    }

    [Fact]
    public void SameRowsAndImageCannotHideAnOlderReaderReopeningADeclinedBom()
    {
        var writes = Protect(Declined);
        var plan = RecoveryPlan.Select(Before, After, Backup, Fence, writes);
        Assert.True(plan.Forward);
        Assert.Equal(writes.Image, plan.Target);
        Assert.NotEqual(Before, plan.Target.ManifestSha256);
        var wrong = Declined with { DecisionsSha256 = Hash("2 active") };
        Assert.Throws<InvalidDataException>(() => plan.Verify(new(writes.Image.ImageSha256, wrong)));
        Assert.Throws<InvalidDataException>(() => plan.Verify(new(Backup.ImageSha256, Declined)));
        plan.Verify(new(writes.Image.ImageSha256, Declined));
    }

    [Fact]
    public void SavingAndUndoingStillLeavesLaterHistory()
    {
        var reverted = Migrated with { WriteHeadSha256 = Hash("save #1, save #2, undo #2") };
        var writes = Protect(reverted);
        var plan = RecoveryPlan.Select(Before, After, Backup, Fence, writes);
        Assert.True(plan.Forward);
        Assert.Equal(writes.Image, plan.Target);
    }

    [Fact]
    public void AChangedReservationRequiresTheCompatibleReaderEvenWhenEveryDecisionMatches()
    {
        var head = Wire.Digest(Wire.Write(new { source = "assembly-dataset", events = "save #1", assertions = 1 }));
        var original = Original with { WriteHeadSha256 = head };
        var migrated = Migrated with { WriteHeadSha256 = head };
        var baseline = Backup with { Work = original };
        var fence = Fence with { PreviousProjection = original, Work = migrated };
        WorkState State(string source, int assertions) => migrated with
        {
            WriteHeadSha256 = Wire.Digest(Wire.Write(new { source, events = "save #1", assertions }))
        };
        var later = Protect(State("assembly-dataset", 2));
        var plan = RecoveryPlan.Select(Before, After, baseline, fence, later);
        Assert.True(plan.Forward);
        Assert.Equal(later.Image, plan.Target);

        // A different source cannot establish that the original history is retained.
        var other = Protect(State("unrelated", 1)) with { CompleteHistory = false };
        Assert.Throws<InvalidDataException>(() => RecoveryPlan.Select(Before, After, baseline, fence, other));
    }

    [Fact]
    public void MissingOrAmbiguousEvidenceCannotSelectAnyRestore()
    {
        var later = Protect(Declined);
        ProtectedWrites Using(VerifiedImage image) => later with { Image = image };
        foreach (var invalid in new[]
        {
            later with { CompleteHistory = false },
            later with { VerifiedBaselineSha256 = Hash("different image") },
            Using(later.Image with { ManifestSha256 = Before }),
            Using(later.Image with { RestoreVerified = false }),
            Using(later.Image with { ImageSha256 = Backup.ImageSha256 }),
            Protect(Declined with { InstanceId = Guid.NewGuid() }),
            Protect(Declined with { WriteHeadSha256 = "" }),
            Protect(Declined with { SavedWorkSha256 = new string('0', 64) }),
            Protect(Declined with { DecisionsSha256 = "?" }),
            Protect(Migrated with { DecisionsSha256 = Declined.DecisionsSha256 }),
            Protect(Migrated with { SavedWorkSha256 = Declined.SavedWorkSha256 })
        })
            Assert.Throws<InvalidDataException>(() => RecoveryPlan.Select(Before, After, Backup, Fence, invalid));
        foreach (var invalid in new[]
        {
            Fence with { VerifiedBaselineSha256 = Hash("wrong") },
            Fence with { PreviousProjection = Declined },
            Fence with { Work = Migrated with { WriteHeadSha256 = Declined.WriteHeadSha256 } },
            Fence with { Work = Migrated with { DecisionsSha256 = Hash("lost decision") } },
            Fence with { Work = Migrated with { InstanceId = Guid.NewGuid() } }
        })
            Assert.Throws<InvalidDataException>(() => RecoveryPlan.Select(Before, After, Backup, invalid, later));
        Assert.Throws<InvalidDataException>(() => RecoveryPlan.Select(Before, After,
            Backup with { RestoreVerified = false }, Fence, later));
    }
}
