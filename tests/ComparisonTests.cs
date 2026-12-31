using Companion.Protocol;

public sealed class ComparisonTests : IDisposable
{
    private readonly string home = Directory.CreateTempSubdirectory("pair-comparison-").FullName;

    private ReviewInput Pair(bool change)
    {
        var exercise = Practice.Create(Path.Combine(home, "exercise"), change);
        var trust = Wire.Read<Trust>(Artifacts.Read(Path.Combine(exercise, "trust.json")));
        var inbox = Path.Combine(exercise, "inbox");
        var selection = Selection.Check(inbox, trust, Approval.Practice, DateTimeOffset.UtcNow);
        var file = Path.Combine(exercise, "review.local.json");
        var data = new
        {
            candidate = "inbox/candidate.json", baseline = "inbox/baseline.json",
            artifacts = new ArtifactPaths("inbox/installer.bin", "inbox/desktop.bin", "inbox/service.zip"),
            trust.PublisherSha256, reviewedManifestSha256 = selection.After.BackendManifestSha256,
            previousService = new { archive = "target/service.zip", reviewedManifestSha256 = selection.Before.BackendManifestSha256 }
        };
        File.WriteAllBytes(file, Wire.Write(data));
        return ReviewInput.Load(file);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ServiceFilesMatchTheirSeparateSignedRecords(bool change)
    {
        var review = Pair(change);
        var result = review.Inspect();
        var comparison = Assert.IsType<ServiceComparison>(result.Comparison);
        Assert.Equal(1, comparison.PreviousMembers);
        Assert.Equal(change ? 0 : 1, comparison.Retained);
        Assert.Equal(change ? 1 : 0, comparison.Replaced);
        Assert.Equal(0, comparison.Removed);
        Assert.Equal(0, comparison.Added);
        Assert.Equal("Unknown", comparison.RuntimeLock);
        Assert.Equal("Unknown", comparison.BuildLock);
        Assert.False(result.DeploymentAuthorized);
    }

    [Fact]
    public void RetainedArchiveAndReviewedManifestAreBothRequired()
    {
        var profile = Pair(true);
        var saved = profile.PreviousService!;
        var bad = profile with { PreviousService = saved with { ReviewedManifestSha256 = new string('0', 64) } };
        Assert.Throws<InvalidDataException>(() => bad.Inspect());
        File.AppendAllText(saved.Archive, "drift");
        Assert.Throws<InvalidDataException>(() => profile.Inspect());
    }

    [Fact]
    public void FilesAndDependenciesAreComparedIndependently()
    {
        var a = new string('A', 64);
        var b = new string('B', 64);
        var old = new ServiceInventory(new Dictionary<string, string>
            { ["held.bin"] = a, ["changed.bin"] = a, ["old.bin"] = b }, a, b);
        var next = new ServiceInventory(new Dictionary<string, string>
            { ["held.bin"] = a, ["changed.bin"] = b, ["new.bin"] = b }, b, b);
        var delta = ServiceComparison.Compare(old, next);
        Assert.Equal(new ServiceComparison(3, 1, 1, 1, 1, "Changed", "Matches"), delta);
        Assert.True(delta.NeedsDependencyReview);
        Assert.False(ServiceComparison.Compare(old, old).NeedsDependencyReview);
    }

    [Fact]
    public void ZeroPlaceholdersNeverProveMatchingDependencies()
    {
        var zero = new string('0', 64);
        var empty = new ServiceInventory(new Dictionary<string, string>(), zero, zero);
        var result = ServiceComparison.Compare(empty, empty);
        Assert.Equal("Unknown", result.BuildLock);
        Assert.Equal("Unknown", result.RuntimeLock);
        Assert.True(result.NeedsDependencyReview);
    }

    [Fact]
    public void RecheckRequiresTheDisplayedSelection()
    {
        var inspection = Pair(true).Inspect();
        var path = Path.Combine(home, "exercise", "review.local.json");
        var different = new string('A', 64);
        Assert.Equal(inspection, ReviewInput.InspectProfile(path, inspection));
        Assert.Throws<InvalidDataException>(() => ReviewInput.InspectProfile(path,
            inspection with { CandidateRecordSha256 = different }));
        Assert.Throws<InvalidDataException>(() => ReviewInput.InspectProfile(path,
            inspection with { StableRecordSha256 = different }));
    }

    public void Dispose() => Directory.Delete(home, true);
}
