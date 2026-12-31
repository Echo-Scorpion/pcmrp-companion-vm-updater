using Companion.Protocol;

public sealed class PracticeTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("release-test-").FullName;
    private string Lab => Path.Combine(root, "fixture");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HandoffBindsTheActualArtifactsAndScope(bool change)
    {
        var folder = Practice.Create(Lab, change);
        var trust = Wire.Read<Trust>(File.ReadAllBytes(Path.Combine(folder, "trust.json")));
        var inbox = Path.Combine(folder, "inbox");
        var picked = Selection.Check(inbox, trust, Approval.Practice, DateTimeOffset.UtcNow);
        Assert.Equal(change, picked.After.ChangesService(picked.Before));
        Assert.Equal(1, picked.Members);
        Assert.Throws<InvalidDataException>(() => Selection.Check(inbox, trust, Approval.Connected, DateTimeOffset.UtcNow));
        File.AppendAllText(Path.Combine(inbox, "desktop.bin"), "x");
        Assert.Throws<InvalidDataException>(() => Selection.Check(inbox, trust, Approval.Practice, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("candidate.json")]
    [InlineData("baseline.json")]
    [InlineData("evidence.json")]
    [InlineData("installer.bin")]
    [InlineData("service.zip")]
    public void SubstitutionBlocksHandoff(string file)
    {
        var folder = Practice.Create(Lab, true);
        var trust = Wire.Read<Trust>(File.ReadAllBytes(Path.Combine(folder, "trust.json")));
        var inbox = Path.Combine(folder, "inbox");
        File.AppendAllText(Path.Combine(inbox, file), "x");
        Assert.Throws<InvalidDataException>(() => Selection.Check(inbox, trust, Approval.Practice, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void NeverReuseAnExistingFolder()
    {
        Assert.Throws<IOException>(() => Practice.Create(root, false));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    public void Dispose() => Directory.Delete(root, true);
}
