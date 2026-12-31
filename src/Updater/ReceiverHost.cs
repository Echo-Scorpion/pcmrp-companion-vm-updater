using Companion.Protocol;

namespace Companion.Updater;

public sealed record ReceiverAnchor(string PublisherSha256, string BaselineSha256);

public sealed record ReceiverObservation(string Status, DateTimeOffset ObservedUtc,
    string? StableVersion = null, string? StableRecordSha256 = null, PreflightResult? Preflight = null)
{
    public bool DeploymentAuthorized => false;
    public bool LiveStateVerified => false;
    public bool SafeToDisconnect => false;
}

public sealed record ReceiverReceipt(Guid Attempt, int ProcessId, ReceiverObservation Observation);

public static class ReceiverHost
{
    public static ReceiverReceipt Refresh(string root)
    {
        var status = new DirectoryInfo(Path.Combine(root, "status"));
        Practice.RequireLocal(status.FullName);
        for (var dir = status; dir != null; dir = dir.Parent)
            Wire.Require(dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint), "Invalid status location.");

        var id = Guid.NewGuid();
        var target = Path.Combine(status.FullName, "latest.json");
        ReceiverReceipt Save(ReceiverObservation observation)
        {
            var receipt = new ReceiverReceipt(id, Environment.ProcessId, observation);
            var temporary = Path.Combine(status.FullName, id.ToString("N") + ".tmp");
            var owned = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    stream.Write(Wire.Write(receipt));
                    stream.Flush(true);
                }

                // A Windows reader may briefly hold the old receipt without delete sharing.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(temporary, target, overwrite: true);
                        owned = false;
                        return receipt;
                    }
                    catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 20
                        && (e is IOException or UnauthorizedAccessException)
                        && (e.HResult & 0xFFFF) is 5 or 32 or 33)
                    {
                        Thread.Sleep(100);
                    }
                }
            }
            finally { if (owned) File.Delete(temporary); }
        }

        Save(new("Checking", DateTimeOffset.UtcNow));
        ReceiverObservation result;
        try { result = Inspect(root); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A diagnostic exception can contain local paths, identities or untrusted input.
            result = new("Held", DateTimeOffset.UtcNow);
        }
        return Save(result);
    }

    public static ReceiverObservation Inspect(string root)
    {
        using var heldAnchor = Artifacts.Open(Path.Combine(root, "anchor.json"), 262144);
        using var heldBaseline = Artifacts.Open(Path.Combine(root, "baseline.json"), 65536);
        var anchor = Wire.Read<ReceiverAnchor>(Artifacts.Read(Path.Combine(root, "anchor.json")));
        var record = Artifacts.Read(Path.Combine(root, "baseline.json"), 65536);
        Wire.Require(Wire.Digest(record) == anchor.BaselineSha256, "Unexpected starting record.");
        var stable = Release.Read(record, anchor.PublisherSha256, "stable");
        var inbox = Path.Combine(root, "inbox");
        var folder = new DirectoryInfo(inbox);
        Wire.Require(folder.Exists && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint), "Missing local inbox.");
        if (!folder.EnumerateFileSystemInfos().Any())
            return new("AwaitingHandoff", DateTimeOffset.UtcNow, stable.Version, anchor.BaselineSha256);

        var policy = Path.Combine(root, "policy.json");
        using var heldPolicy = Artifacts.Open(policy, 262144);
        var selection = Wire.Read<ReceiverPolicy>(Artifacts.Read(policy));
        Wire.Require(selection.CurrentRecord == "baseline.json" && selection.PublisherSha256 == anchor.PublisherSha256,
            "The receiver requires the installed baseline and publisher.");
        var result = Receiver.Check(policy, inbox);
        Wire.Require(result.StableRecordSha256 == anchor.BaselineSha256, "Starting record changed.");
        return new(result.Status, result.CheckedUtc, stable.Version, anchor.BaselineSha256, result);
    }
}
