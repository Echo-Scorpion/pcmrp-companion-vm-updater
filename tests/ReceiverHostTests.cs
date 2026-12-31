using Companion.Protocol;
using Companion.Updater;

public sealed class ReceiverHostTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("receiver-host-").FullName;

    [Fact]
    public void AVerifiedBaselineStartsIdleWithoutAnOperatorOrJob()
    {
        var fixture = Practice.Create(Path.Combine(root, "fixture"), true);
        var publisher = Wire.Read<Trust>(Artifacts.Read(Path.Combine(fixture, "trust.json"))).PublisherSha256;
        var record = File.ReadAllBytes(Path.Combine(fixture, "inbox", "baseline.json"));
        Directory.CreateDirectory(Path.Combine(root, "inbox"));
        File.WriteAllBytes(Path.Combine(root, "baseline.json"), record);
        File.WriteAllBytes(Path.Combine(root, "anchor.json"),
            Wire.Write(new { publisherSha256 = publisher, baselineSha256 = Wire.Digest(record) }));

        var result = ReceiverHost.Inspect(root);
        Assert.Equal("AwaitingHandoff", result.Status);
        Assert.Equal(Release.Read(record, publisher, "stable").Version, result.StableVersion);
        Assert.Equal(Wire.Digest(record), result.StableRecordSha256);
        Assert.False(result.DeploymentAuthorized);
        Assert.False(result.LiveStateVerified);
        Assert.False(result.SafeToDisconnect);
        Assert.Null(result.Preflight);
    }

    [Fact]
    public void AFailedReadReplacesALegacyReportWithoutLeakingSiteDetails()
    {
        var status = Directory.CreateDirectory(Path.Combine(root, "status")).FullName;
        var file = Path.Combine(status, "latest.json");
        File.WriteAllText(file, "previous success");
        var result = ReceiverHost.Refresh(root);
        Assert.Equal("Held", result.Observation.Status);
        Assert.Equal(Environment.ProcessId, result.ProcessId);
        Assert.NotEqual(Guid.Empty, result.Attempt);
        Assert.Equal(result, Wire.Read<ReceiverReceipt>(Artifacts.Read(file)));
        Assert.DoesNotContain(root, File.ReadAllText(file));
        Assert.NotEqual(result.Attempt, ReceiverHost.Refresh(root).Attempt);
        Assert.Single(Directory.GetFiles(status));
    }

    [Fact]
    public async Task WindowsStatusReaderCanFinishDuringARefresh()
    {
        if (!OperatingSystem.IsWindows()) return;
        var status = Directory.CreateDirectory(Path.Combine(root, "status")).FullName;
        var file = Path.Combine(status, "latest.json");
        File.WriteAllText(file, "earlier receipt");
        var reader = File.OpenRead(file);
        var check = Task.Run(() => ReceiverHost.Refresh(root));
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!check.IsCompleted && !Directory.EnumerateFiles(status, "*.tmp").Any()
                   && DateTime.UtcNow < deadline) await Task.Delay(10);
            await Task.Delay(100);
        }
        finally { reader.Dispose(); }

        Assert.Equal("Held", (await check).Observation.Status);
        Assert.Single(Directory.GetFiles(status));
    }

    public void Dispose() => Directory.Delete(root, true);
}
