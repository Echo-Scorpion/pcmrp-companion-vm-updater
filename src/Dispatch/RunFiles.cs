using Companion.Delivery;
using Companion.Protocol;
using Companion.Updater;

namespace Companion.Dispatch;

// The private host must protect the inbox and administration files against all other writers.
// Keep Windows read handles on all approved bytes through the last effect.
internal sealed class RunFiles : IDisposable
{
    private readonly List<FileStream> locks = [];
    internal FileStream Hold(string file, long limit)
    {
        var stream = Artifacts.Open(file, limit);
        locks.Add(stream);
        return stream;
    }

    public void Dispose()
    {
        foreach (var stream in locks) stream.Dispose();
    }

    internal (SiteSelection Selection, SetupTarget Target, FileStream Setup) Check(
        DispatchPaths paths, string expectedProcedure, TimeProvider time)
    {
        string delivery = Path.GetFullPath(paths.Inbox);
        string Here(string name) => Path.Combine(delivery, name);
        Hold(paths.Policy, 262144);
        Hold(paths.Target, 16384);
        Hold(paths.Procedure, 262144);
        var policy = Wire.Read<ReceiverPolicy>(Artifacts.Read(paths.Policy));
        Hold(Path.GetFullPath(policy.CurrentRecord, Path.GetDirectoryName(Path.GetFullPath(paths.Policy))!), 65536);
        foreach (var name in new[] { "approval.p7m", "distribution.p7m", "evidence.json" }) Hold(Here(name), 262144);
        var payloads = PayloadCache.Limits.ToDictionary(p => p.Key, p => Hold(Here(p.Key), p.Value));
        var setup = payloads["setup.bin"];
        var evidence = Artifacts.Read(Here("evidence.json"));
        var route = Wire.Read<Evidence>(evidence).UpgradeRoute;
        foreach (var name in Evidence.RequiredFor(route)) Hold(Here(Path.Combine("receipts", name + ".bin")), 16L << 20);
        var order = Distribution.Check(paths.Policy, paths.Target, paths.Procedure, delivery, time);
        var signed = Artifacts.Read(Here("approval.p7m"));
        var approval = Wire.Read<Approval>(Wire.VerifiedCms(signed, policy.OperatorSha256));
        var old = Artifacts.Read(Here("baseline.json"));
        var next = Artifacts.Read(Here("candidate.json"));
        var raw = Artifacts.Read(paths.Target, 16384);
        var target = Wire.Read<SetupTarget>(raw);
        target.Check();
        Wire.Require(target.PreviousSetupSha256 != order.SetupSha256, "The proposed setup is already installed.");
        Wire.Require(order.UpgradeRoute == route && Wire.Digest(evidence) == approval.EvidenceSha256
            && order.ProcedureSha256 == expectedProcedure && order.TargetSha256 == Wire.Digest(raw)
            && Wire.Digest(signed) == order.ApprovalSha256 && Wire.Digest(old) == approval.BaselineSha256
            && Wire.Digest(next) == approval.CandidateSha256 && order.OperationId == approval.OperationId,
            "The installed route, setup or selection changed.");
        var before = Release.Read(old, policy.PublisherSha256, "stable");
        var after = Release.Read(next, policy.PublisherSha256, "candidate");
        var op = Path.Combine(Path.GetFullPath(paths.Journal), approval.OperationId.ToString("N"));
        return (new(approval, before, after, order, delivery, op), target, setup);
    }
}

internal sealed class RunJournal
{
    private readonly string root;
    private readonly string active;
    private readonly string operation;
    private readonly byte[] claim;
    private byte[]? custody;
    private JournalProgress cursor;
    private readonly string checkpoint;

    internal RunJournal(DispatchPaths paths, SiteSelection selected)
    {
        root = Path.GetFullPath(paths.Journal);
        Practice.RequireLocal(root);
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
            Wire.Require(d.Exists && !d.Attributes.HasFlag(FileAttributes.ReparsePoint), "Invalid journal root.");
        static bool Outside(string parent, string child)
        {
            var r = Path.GetRelativePath(parent, child);
            return Path.IsPathRooted(r) || r.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        Wire.Require(Outside(selected.Inbox, root) && Outside(root, selected.Inbox),
            "Journal and release must be separate.");
        operation = selected.OperationDirectory;
        active = Path.Combine(root, "active.json");
        claim = Wire.Write(new { selected.Approval.OperationId, selected.Order.ApprovalSha256,
            selected.Order.DistributionSha256, selected.Order.Destination, selected.Order.DeadlineUtc });
        RequireClear();
        // Serialize the replay check with durable claim creation. A delayed duplicate
        // must not recreate active.json after the original claim has been closed.
        using var guard = File.Open(Path.Combine(root, "claim.guard"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        RequireClear();
        // An unfinished claim remains in place across restarts or a failed journal write.
        Wire.Require(!Directory.Exists(operation) && !File.Exists(operation), "This order was already claimed.");
        Write(active, claim);
        Directory.CreateDirectory(operation);
        Wire.Require(!File.GetAttributes(operation).HasFlag(FileAttributes.ReparsePoint), "Invalid operation root.");
        Write(Path.Combine(operation, "claim.json"), claim);
        cursor = JournalProgress.Start(claim);
        checkpoint = Path.Combine(operation, "progress.json");
        Write(checkpoint, Wire.Write(cursor));
    }

    internal void RequireClear()
    {
        // Enumerate to distinguish absence from an inaccessible marker.
        Wire.Require(!Directory.EnumerateFileSystemEntries(root).Any(f =>
            string.Equals(Path.GetFileName(f), "stop", StringComparison.OrdinalIgnoreCase)), "Publication stopped.");
    }

    internal void VerifyClaim()
    {
        Wire.Require(Artifacts.Read(active).SequenceEqual(claim)
            && !File.GetAttributes(operation).HasFlag(FileAttributes.ReparsePoint)
            && Artifacts.Read(Path.Combine(operation, "claim.json")).SequenceEqual(claim)
            && (custody == null || Artifacts.Read(Path.Combine(operation, "custody.json"), 8192).SequenceEqual(custody))
            && Wire.Read<JournalProgress>(Artifacts.Read(checkpoint, 8192)) == cursor, "Lost release claim.");
    }

    // Check the bounded local journal and its referenced proofs. This does not
    // revisit the service package or trust the presence of a checkpoint alone.
    internal void VerifyHistory(DistributionCheck order, string action, string state)
    {
        VerifyClaim();
        var observed = Incident.Inspect(root);
        Wire.Require(observed.OperationId == order.OperationId && observed.ApprovalSha256 == order.ApprovalSha256
            && observed.DeadlineUtc == order.DeadlineUtc && observed.Entries == cursor.Entries
            && observed.LastAction == action && observed.LastState == state, "Unexpected operation history.");
        VerifyClaim();
    }

    internal void Accept(LocalCustody receipt)
    {
        VerifyClaim();
        RequireClear();
        Wire.Require(custody == null, "Custody already recorded.");
        var pending = Path.Combine(operation, "custody.next");
        var bytes = Wire.Write(receipt);
        Write(pending, bytes);
        Wire.Require(Artifacts.Read(pending, 8192).SequenceEqual(bytes), "Incomplete local custody.");
        File.Move(pending, Path.Combine(operation, "custody.json"));
        custody = bytes;
        VerifyClaim();
    }

    internal void Record(string action, string state, DateTimeOffset utc, byte[]? evidence = null)
    {
        VerifyClaim();
        var key = (cursor.Entries + 1).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
        if (evidence != null) Write(Path.Combine(operation, key + ".bin"), evidence);
        var value = Wire.Write(new { action, state, utc, proof = evidence == null ? null : Wire.Digest(evidence) });
        Write(Path.Combine(operation, key + ".json"), value);
        Advance(cursor.Append(value));
    }

    private void Advance(JournalProgress next)
    {
        var pending = Path.Combine(operation, "progress.next");
        Write(pending, Wire.Write(next));
        File.Move(pending, checkpoint, overwrite: true);
        cursor = next;
    }

    internal DispatchReceipt Finish(DispatchReceipt result)
    {
        VerifyClaim();
        var bytes = Wire.Write(result);
        Write(Path.Combine(operation, "result.json"), bytes);
        Advance(cursor with { ResultSha256 = Wire.Digest(bytes) });
        if (result.Status is "Held" or "Recovered" or "RecoveredForward" or "Verified")
            File.Move(active, Path.Combine(operation, "closed.json"));
        return result;
    }

    private static void Write(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            16384, FileOptions.WriteThrough);
        file.Write(bytes);
        file.Flush(true);
    }
}
