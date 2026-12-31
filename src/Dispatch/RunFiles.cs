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
        foreach (var name in new[] { "baseline.json", "candidate.json", "stable.json", "approval.p7m",
            "distribution.p7m", "evidence.json" }) Hold(Here(name), 262144);
        Hold(Here("installer.bin"), Release.InstallerLimit);
        Hold(Here("desktop.bin"), Release.InstallerLimit);
        Hold(Here("service.zip"), 4L << 30);
        var setup = Hold(Here("setup.bin"), DeliverySeal.SetupLimit);
        foreach (var name in Evidence.Required) Hold(Here(Path.Combine("receipts", name + ".bin")), 16L << 20);
        var order = Distribution.Check(paths.Policy, paths.Target, paths.Procedure, delivery, time);
        var signed = Artifacts.Read(Here("approval.p7m"));
        var approval = Wire.Read<Approval>(Wire.VerifiedCms(signed, policy.OperatorSha256));
        var old = Artifacts.Read(Here("baseline.json"));
        var next = Artifacts.Read(Here("candidate.json"));
        var raw = Artifacts.Read(paths.Target, 16384);
        var target = Wire.Read<SetupTarget>(raw);
        target.Check();
        Wire.Require(target.PreviousSetupSha256 != order.SetupSha256, "The proposed setup is already installed.");
        Wire.Require(order.ProcedureSha256 == expectedProcedure && order.TargetSha256 == Wire.Digest(raw)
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
    private int index;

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
        // An unfinished claim remains in place across restarts or a failed journal write.
        Wire.Require(!Directory.Exists(operation) && !File.Exists(operation), "This order was already claimed.");
        Write(active, claim);
        Directory.CreateDirectory(operation);
        Wire.Require(!File.GetAttributes(operation).HasFlag(FileAttributes.ReparsePoint), "Invalid operation root.");
        Write(Path.Combine(operation, "claim.json"), claim);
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
            && !File.GetAttributes(operation).HasFlag(FileAttributes.ReparsePoint), "Lost release claim.");
    }

    internal void Record(string action, string state, DateTimeOffset utc, byte[]? evidence = null)
    {
        VerifyClaim();
        var key = (++index).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
        if (evidence != null) Write(Path.Combine(operation, key + ".bin"), evidence);
        var value = Wire.Write(new { action, state, utc, proof = evidence == null ? null : Wire.Digest(evidence) });
        Write(Path.Combine(operation, key + ".json"), value);
    }

    internal DispatchReceipt Finish(DispatchReceipt result)
    {
        VerifyClaim();
        Write(Path.Combine(operation, "result.json"), Wire.Write(result));
        if (result.Status is "Held" or "Recovered" or "Verified")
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
