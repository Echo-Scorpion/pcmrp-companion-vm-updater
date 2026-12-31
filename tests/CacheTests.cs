using Companion.Protocol;
using Companion.Updater;

public sealed class CacheTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("inert-payloads-").FullName;
    private readonly string folder, policy, candidate, setup, stable;

    public CacheTests()
    {
        var practice = Practice.Create(Path.Combine(root, "example"), true);
        var incoming = Path.Combine(practice, "inbox");
        var trust = Wire.Read<Trust>(Artifacts.Read(Path.Combine(practice, "trust.json")));
        var selection = Selection.Check(incoming, trust, Approval.Practice, DateTimeOffset.UtcNow);
        folder = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
        foreach (string name in new[] { "baseline.json", "candidate.json", "stable.json", "installer.bin",
            "desktop.bin", "service.zip" })
            File.Copy(Path.Combine(incoming, name), Path.Combine(folder, name));
        File.WriteAllBytes(Path.Combine(folder, "setup.bin"), "synthetic workstation setup"u8.ToArray());
        File.Copy(Path.Combine(incoming, "baseline.json"), Path.Combine(root, "retained.json"));
        policy = Path.Combine(root, "receiver.json");
        File.WriteAllBytes(policy, Wire.Write(new ReceiverPolicy(trust.PublisherSha256, trust.OperatorSha256,
            "fictional", "retained.json", selection.After.BackendManifestSha256)));
        candidate = selection.Approval.CandidateSha256;
        stable = Wire.Digest(Artifacts.Read(Path.Combine(folder, "stable.json")));
        setup = Wire.Digest(Artifacts.Read(Path.Combine(folder, "setup.bin")));
    }

    [Fact]
    public void ReceiverAcceptsOnlyInertPinnedFilesBeforeADecision()
    {
        var result = CacheCheck.Review(policy, folder, candidate, stable, setup);
        Assert.Equal("PayloadsOnly", result.Status);
        Assert.False(result.DeploymentAuthorized);
        Assert.False(result.SafeToDisconnect);
        Assert.Equal(7, Directory.GetFiles(folder).Length);
        Assert.Equal(candidate, result.CandidateSha256);
        Assert.True(result.TotalBytes > 0);
        var target = Path.Combine(root, "target.json");
        var procedure = Path.Combine(root, "procedure.json");
        File.WriteAllBytes(target, Wire.Write(DeliveryTests.Target));
        File.WriteAllBytes(procedure, Wire.Write(new { route = "fictional" }));
        var missing = Assert.Throws<InvalidDataException>(() => Distribution.Check(policy, target, procedure, folder));
        Assert.Contains("signed approval", missing.Message);
    }

    [Fact]
    public void ACacheCannotVouchForItsOwnBaseline()
    {
        var config = Wire.Read<ReceiverPolicy>(Artifacts.Read(policy));
        File.WriteAllBytes(policy, Wire.Write(config with { CurrentRecord = Path.Combine(folder, "baseline.json") }));
        Assert.Throws<InvalidDataException>(() => CacheCheck.Review(policy, folder, candidate, stable, setup));
    }

    [Theory]
    [InlineData("candidate.json")]
    [InlineData("baseline.json")]
    [InlineData("stable.json")]
    [InlineData("setup.bin")]
    [InlineData("desktop.bin")]
    [InlineData("service.zip")]
    [InlineData("installer.bin")]
    [InlineData("approval.p7m")]
    [InlineData("launch.cmd")]
    [InlineData("retained.json")]
    public void ChangedOrExtraFilesCannotBeReportedReady(string file)
    {
        File.AppendAllText(Path.Combine(file == "retained.json" ? root : folder, file), "fictional");
        Assert.Throws<InvalidDataException>(() => CacheCheck.Review(policy, folder, candidate, stable, setup));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
