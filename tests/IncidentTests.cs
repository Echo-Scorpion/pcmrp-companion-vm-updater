using Companion.Protocol;
using Companion.Updater;

public sealed class IncidentTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("stopped-dispatch-").FullName;
    private readonly Guid id = Guid.NewGuid();
    private readonly string op;
    public IncidentTests()
    {
        op = Directory.CreateDirectory(Path.Combine(root, id.ToString("N"))).FullName;
        var claim = Wire.Write(new { operationId = id, approvalSha256 = new string('A', 64),
            distributionSha256 = new string('B', 64), destination = "fictional-site",
            deadlineUtc = DateTimeOffset.UtcNow.AddMinutes(-5) });
        File.WriteAllBytes(Path.Combine(root, "active.json"), claim);
        File.WriteAllBytes(Path.Combine(op, "claim.json"), claim);
    }

    private void Record(int index, string action, string state, byte[]? bytes = null)
    {
        var path = Path.Combine(op, index.ToString("D3"));
        if (bytes != null) File.WriteAllBytes(path + ".bin", bytes);
        var record = Wire.Write(new { action, state, utc = DateTimeOffset.UtcNow,
            proof = bytes == null ? null : Wire.Digest(bytes) });
        File.WriteAllBytes(path + ".json", record);
        var progress = Path.Combine(op, "progress.json");
        var cursor = index == 1 ? JournalProgress.Start(File.ReadAllBytes(Path.Combine(op, "claim.json")))
            : Wire.Read<JournalProgress>(File.ReadAllBytes(progress));
        File.WriteAllBytes(progress, Wire.Write(cursor.Append(record)));
    }

    [Theory]
    [InlineData("FreshBackup", "HeldForInspection")]
    [InlineData("Activate", "ServiceUncertain")]
    [InlineData("PublishFeed", "PublicationUncertain")]
    [InlineData("PublishSetup", "PublicationUncertain")]
    public void ExistingClaimIsReadOnlyEvenAfterExpiryOrLossOfInbox(string action, string status)
    {
        Record(1, "Baseline", "Intent");
        Record(2, "Baseline", "Confirmed", [12, 23]);
        Record(3, action, "Intent");
        File.WriteAllText(Path.Combine(op, "fictional-target"), "effect observed outside the journal");
        var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p)
            .Select(p => Wire.Digest(File.ReadAllBytes(p))).ToArray();
        var report = Incident.Inspect(root);
        Assert.Equal(action, report.LastAction);
        Assert.Equal(id, report.OperationId);
        Assert.Equal(status, report.Status);
        Assert.False(report.AutomaticRetry);
        Assert.False(report.SafeToDisconnect);
        Assert.Equal(before, Directory.GetFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p)
            .Select(p => Wire.Digest(File.ReadAllBytes(p))).ToArray());
    }

    [Theory]
    [InlineData("lostReceipt")]
    [InlineData("truncatedTail")]
    [InlineData("lostProgress")]
    [InlineData("orphanProof")]
    [InlineData("badResult")]
    [InlineData("changedAction")]
    [InlineData("interruptedCheckpoint")]
    [InlineData("badProof")]
    [InlineData("wrongClaim")]
    [InlineData("partialWrite")]
    public void CorruptOrIncompleteHistoryNeverEstablishesSafety(string fault)
    {
        Record(1, "Baseline", "Intent");
        Record(2, "Baseline", "Confirmed", [5, 6]);
        Record(3, "PublishFeed", "Intent");
        switch (fault)
        {
            case "truncatedTail": File.Delete(Path.Combine(op, "003.json")); break;
            case "lostProgress": File.Delete(Path.Combine(op, "progress.json")); break;
            case "orphanProof": File.WriteAllBytes(Path.Combine(op, "004.bin"), [1]); break;
            case "changedAction":
                var last = Path.Combine(op, "003.json");
                File.WriteAllText(last, File.ReadAllText(last).Replace("PublishFeed", "Health"));
                break;
            case "interruptedCheckpoint": File.WriteAllText(Path.Combine(op, "progress.next"), "{}"); break;
            case "badResult": File.WriteAllText(Path.Combine(op, "result.json"), "{}"); break;
            case "lostReceipt": File.Delete(Path.Combine(op, "001.json")); break;
            case "badProof": File.WriteAllBytes(Path.Combine(op, "002.bin"), [8]); break;
            case "wrongClaim": File.WriteAllText(Path.Combine(op, "claim.json"), "{}"); break;
            case "partialWrite": File.WriteAllText(Path.Combine(op, "003.json"), "{"); break;
        }
        Assert.Throws<InvalidDataException>(() => Incident.Inspect(root));
        Assert.True(File.Exists(Path.Combine(root, "active.json")));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
