using Companion.Protocol;

namespace Companion.Updater;

// Receiver-controlled input. Never infer this policy or the starting state from the delivery.
public sealed record ReceiverPolicy(string PublisherSha256, string OperatorSha256,
    string Destination, string CurrentRecord, string ReviewedManifestSha256);

public sealed record PreflightResult(Guid OperationId, string Destination, string RecoveryOwner,
    string TestedRevision, DateTimeOffset ApprovedUtc, string StableVersion, string Version,
    string StableRecordSha256, string CandidateRecordSha256, bool ServiceChanged, int Members,
    int MatchedReceipts, DateTimeOffset CheckedUtc, DateTimeOffset LatestStartUtc, DateTimeOffset WindowEndUtc)
{
    public string Status => "PreflightOnly";
    public string LatestStartMeaning =>
        "Approval only. Check distribution for the earlier start cutoff including transfer and service work.";
    public bool DeploymentAuthorized => false;
    public bool LiveStateVerified => false;
    public bool SafeToDisconnect => false;
}

public static class Receiver
{
    internal sealed class ReadSet : IDisposable
    {
        private readonly List<FileStream> streams = [];

        public FileStream Hold(string path, long maximum)
        {
            var file = Artifacts.Open(path, maximum);
            streams.Add(file);
            return file;
        }

        public void Dispose()
        {
            foreach (var stream in streams) stream.Dispose();
        }
    }

    public static PreflightResult Check(string policyPath, string inbox, TimeProvider? clock = null)
    {
        using var files = new ReadSet();
        return CheckHeld(policyPath, inbox, clock ?? TimeProvider.System, files);
    }

    internal static void CheckNames(string root, bool distribution, string route)
    {
        Practice.RequireLocal(root);
        static void Match(string folder, HashSet<string> allowed)
        {
            var actual = Directory.EnumerateFileSystemEntries(folder).Take(allowed.Count + 1)
                .Select(Path.GetFileName).ToArray();
            Wire.Require(actual.Length == allowed.Count && actual.All(n => n != null && allowed.Contains(n)),
                "Missing or unexpected delivery entry.");
        }
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "baseline.json", "candidate.json", "desktop.bin", "installer.bin", "service.zip",
            "evidence.json", "approval.p7m", "receipts"
        };
        string At(string name) => Path.Combine(root, name);
        if (distribution || File.Exists(At("distribution.p7m")) || File.Exists(At("setup.bin")))
            expected.UnionWith(["stable.json", "setup.bin", "distribution.p7m"]);
        else if (File.Exists(At("stable.json"))) expected.Add("stable.json");
        Match(root, expected);
        var receipts = At("receipts");
        Wire.Require(Directory.Exists(receipts) && !File.GetAttributes(receipts).HasFlag(FileAttributes.ReparsePoint),
            "Expected a regular receipts folder.");
        Match(receipts, Evidence.RequiredFor(route).Select(x => x + ".bin").ToHashSet(StringComparer.Ordinal));
    }

    internal static PreflightResult CheckHeld(string policyPath, string inbox, TimeProvider time, ReadSet files)
    {
        var started = time.GetUtcNow();
        var delivery = Path.GetFullPath(inbox);
        Practice.RequireLocal(delivery);
        var local = Path.GetFullPath(policyPath);
        OutsideDelivery(delivery, local);
        files.Hold(local, 262144);
        var original = Artifacts.Read(local);
        var policy = Wire.Read<ReceiverPolicy>(original);
        Wire.Require(policy.Destination != Practice.Destination && Wire.Hash(policy.ReviewedManifestSha256),
            "Select an independently reviewed destination and manifest.");
        var baseline = Path.GetFullPath(policy.CurrentRecord, Path.GetDirectoryName(local)!);
        OutsideDelivery(delivery, baseline);
        files.Hold(baseline, 65536);
        var accepted = Artifacts.Read(baseline, 65536);
        var trust = new Trust(policy.PublisherSha256, policy.OperatorSha256, policy.Destination);
        var stable = Release.Read(accepted, trust.PublisherSha256, "stable");

        var authorization = Path.Combine(delivery, "approval.p7m");
        files.Hold(authorization, 131072);
        files.Hold(Path.Combine(delivery, "baseline.json"), 65536);
        files.Hold(Path.Combine(delivery, "candidate.json"), 65536);
        files.Hold(Path.Combine(delivery, "evidence.json"), 262144);
        files.Hold(Path.Combine(delivery, "installer.bin"), Release.InstallerLimit);
        files.Hold(Path.Combine(delivery, "desktop.bin"), Release.InstallerLimit);
        files.Hold(Path.Combine(delivery, "service.zip"), 4L << 30);
        var initial = Artifacts.Read(authorization);
        var selected = Selection.Check(delivery, trust, Approval.Connected, started);
        var route = selected.Evidence.UpgradeRoute;
        CheckNames(delivery, false, route);
        var approval = selected.Approval;
        Wire.Require(approval.BaselineSha256 == Wire.Digest(accepted) && stable == selected.Before,
            "The receiver's retained stable record differs from the approved baseline.");
        Wire.Require(policy.ReviewedManifestSha256 == selected.After.BackendManifestSha256,
            "The service manifest differs from the receiver's reviewed selection.");

        // Each hash was bound by the operator's signature over the evidence index.
        // Treat receipt bytes as opaque. Do not run, unpack or interpret the evidence here.
        foreach (var check in Evidence.RequiredFor(route))
        {
            var receipt = files.Hold(Path.Combine(delivery, "receipts", check + ".bin"), 16L << 20);
            Wire.Require(Wire.Digest(receipt) == selected.Evidence.Receipts[check],
                "Supporting receipt changed: " + check);
        }
        Wire.Require(Artifacts.Read(local).SequenceEqual(original)
            && Artifacts.Read(baseline, 65536).SequenceEqual(accepted)
            && Artifacts.Read(authorization).SequenceEqual(initial), "Receiver policy, baseline or approval changed.");
        foreach (var (name, hash) in new[] { ("baseline.json", approval.BaselineSha256),
            ("candidate.json", approval.CandidateSha256), ("evidence.json", approval.EvidenceSha256) })
            Wire.Require(Wire.Digest(Artifacts.Read(Path.Combine(delivery, name))) == hash,
                "Selection changed during preflight.");

        CheckNames(delivery, false, route);
        var finished = time.GetUtcNow();
        Wire.Require(finished >= started && finished < approval.LatestStart, "No time remains before recovery and observation.");
        approval.Check(Approval.Connected, policy.Destination, finished);
        return new(approval.OperationId, approval.Destination, approval.RecoveryOwner, selected.Evidence.TestedRevision,
            approval.ApprovedUtc, stable.Version, selected.After.Version,
            approval.BaselineSha256, approval.CandidateSha256, selected.After.ChangesService(stable),
            selected.Members, selected.Evidence.Receipts.Count, finished, approval.LatestStart, approval.EndUtc);
    }

    internal static void OutsideDelivery(string delivery, string file)
    {
        Practice.RequireLocal(Path.GetDirectoryName(file) ?? throw new InvalidDataException("Local file required."));
        var path = Path.GetRelativePath(delivery, file);
        Wire.Require(Path.IsPathRooted(path) || path.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            "Receiver policy and baseline must be stored outside the delivery.");
    }
}
