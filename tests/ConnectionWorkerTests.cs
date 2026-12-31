using Companion.Delivery;
using Companion.Protocol;

public sealed class ConnectionWorkerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("delivery-observation-").FullName;
    private readonly byte[] target = Wire.Write(DeliveryTests.Target);
    private string Status => Path.Combine(root, "status", "latest.json");

    public ConnectionWorkerTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "status"));
        File.WriteAllBytes(Path.Combine(root, "target.json"), target);
        File.WriteAllBytes(Path.Combine(root, "connection.json"), Wire.Write(new ConnectionProfile(Wire.Digest(target))));
    }

    [Fact]
    public async Task NewReceiptRecordsProgressAndTheExactServerReadbackOnly()
    {
        var result = await ConnectionWorker.RefreshAsync(root, (t, progress, ct) =>
        {
            progress(3);
            var current = Wire.Read<ConnectionReceipt>(Artifacts.Read(Status));
            Assert.Equal("Checking", current.State);
            Assert.Equal(3, current.BytesRead);
            return Task.FromResult(new SetupObservation(t.ExpectedETag, t.PreviousSetupBytes, t.PreviousSetupSha256,
                DateTimeOffset.UtcNow));
        }, default);
        var saved = Wire.Read<ConnectionReceipt>(Artifacts.Read(Status));
        Assert.Equal(result, saved);
        Assert.Equal("VerifiedReadOnly", saved.State);
        Assert.False(saved.Published);
        Assert.False(saved.SafeToDisconnect);
        Assert.Equal(Wire.Digest(target), saved.TargetSha256);
        Assert.Equal(DeliveryTests.Old.Length, saved.BytesRead);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "status")));
    }

    [Theory]
    [InlineData("drift")]
    [InlineData("cancel")]
    [InlineData("mismatch")]
    [InlineData("stale")]
    [InlineData("error")]
    public async Task FailedRefreshCannotLeaveAStaleSuccessOrSecrets(string fault)
    {
        var t = DeliveryTests.Target;
        var ok = new SetupObservation(t.ExpectedETag, t.PreviousSetupBytes, t.PreviousSetupSha256, DateTimeOffset.UtcNow);
        var first = await ConnectionWorker.RefreshAsync(root, (_, _, _) =>
            Task.FromResult(ok with { CheckedUtc = DateTimeOffset.UtcNow }), default);
        Assert.Equal("VerifiedReadOnly", first.State);
        if (fault == "drift") File.AppendAllText(Path.Combine(root, "target.json"), " ");
        var calls = 0;
        await ConnectionWorker.RefreshAsync(root, (_, _, _) =>
        {
            calls++;
            return fault switch
            {
                "cancel" => throw new OperationCanceledException(),
                "mismatch" => Task.FromResult(ok with { Sha256 = new string('0', 64), CheckedUtc = DateTimeOffset.UtcNow }),
                "stale" => Task.FromResult(ok with { CheckedUtc = DateTimeOffset.UnixEpoch }),
                _ => throw new HttpRequestException("confidential example")
            };
        }, default);
        var current = Wire.Read<ConnectionReceipt>(Artifacts.Read(Status));
        Assert.Equal("Held", current.State);
        Assert.Null(current.Observed);
        Assert.NotEqual(first.Attempt, current.Attempt);
        Assert.Equal(fault == "drift" ? 0 : 1, calls);
        Assert.DoesNotContain("confidential", File.ReadAllText(Status));
    }

    [Fact]
    public async Task MissingStatusRootStopsBeforeNetworkAccess()
    {
        Directory.Delete(Path.Combine(root, "status"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ConnectionWorker.RefreshAsync(root, (_, _, _) => throw new InvalidOperationException(), default));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
