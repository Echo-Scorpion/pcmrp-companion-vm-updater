using Companion.Protocol;

namespace Companion.Updater;

public sealed record DistributionCheck(Guid OperationId, string Destination, string Version,
    string DecisionSha256, string ApprovalSha256, string DistributionSha256, string SetupSha256,
    string StableSha256, string ProcedureSha256, string TargetSha256, DateTimeOffset CheckedUtc,
    DateTimeOffset LatestStartUtc, DateTimeOffset DeadlineUtc, string UpgradeRoute)
{
    public string Status => "DistributionPreflightOnly";
    public bool SafeToDisconnect => false;
    public bool DeploymentAuthorized => false;
}

public static class Distribution
{
    // All three administrative inputs must come from the receiving host. The local
    // procedure is an opaque reviewed descriptor. Nothing supplied by a job runs.
    public static DistributionCheck Check(string policyPath, string targetPath, string procedurePath, string inbox,
        TimeProvider? clock = null)
    {
        var time = clock ?? TimeProvider.System;
        var started = time.GetUtcNow();
        var root = Path.GetFullPath(inbox);
        string Incoming(string leaf) => Path.Combine(root, leaf);
        FileStream AdminFile(string path)
        {
            var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
            Wire.Require(Path.IsPathRooted(relative)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                "Trusted local input must be outside the release.");
            return Artifacts.Open(path, 262144);
        }

        using var local = AdminFile(policyPath);
        using var target = AdminFile(targetPath);
        using var procedure = AdminFile(procedurePath);
        var policy = Wire.Read<ReceiverPolicy>(Read(local));
        Wire.Require(File.Exists(Incoming("approval.p7m")), "Missing signed approval. A cache alone is inert.");
        using var approvalFile = Artifacts.Open(Incoming("approval.p7m"), 131072);
        using var sealFile = Artifacts.Open(Incoming("distribution.p7m"), 131072);
        using var stableFile = Artifacts.Open(Incoming("stable.json"), 65536);
        using var setupFile = Artifacts.Open(Incoming("setup.bin"), DeliverySeal.SetupLimit);
        using var candidateFile = Artifacts.Open(Incoming("candidate.json"), 65536);
        using var evidenceFile = Artifacts.Open(Incoming("evidence.json"), 262144);
        var approvalBytes = Read(approvalFile);
        var signedSeal = Read(sealFile);
        var approval = Wire.Read<Approval>(Wire.VerifiedCms(approvalBytes, policy.OperatorSha256));
        approval.Check(Approval.Connected, policy.Destination, started);
        var seal = Wire.Read<DeliverySeal>(Wire.VerifiedCms(signedSeal, policy.OperatorSha256));
        Wire.Require(seal.TargetSha256 == Wire.Digest(target) && seal.ProcedureSha256 == Wire.Digest(procedure)
            && seal.TargetSha256 != seal.ProcedureSha256, "The local target or procedure differs from approval.");
        var evidence = Read(evidenceFile);
        Wire.Require(Wire.Digest(evidence) == approval.EvidenceSha256, "Evidence differs from approval.");
        var route = Wire.Read<Evidence>(evidence).UpgradeRoute;
        seal.RequireCanStart(approval, approvalBytes, started, route);
        Receiver.CheckNames(root, true, route);
        using var inputs = new Receiver.ReadSet();
        var selected = Receiver.CheckHeld(policyPath, root, time, inputs);
        var candidate = Read(candidateFile);
        var stable = Read(stableFile);
        Wire.Require(selected.OperationId == approval.OperationId && selected.Destination == approval.Destination
            && Wire.Digest(candidate) == approval.CandidateSha256
            && Wire.Digest(stable) == seal.StableSha256, "Distribution differs from receiver selection.");
        Wire.Require(Evidence.DistributionRoute(route, selected.ServiceChanged),
            "Use an independently reviewed service route.");
        Release.Read(candidate, policy.PublisherSha256, "candidate")
            .RequirePromotion(Release.Read(stable, policy.PublisherSha256, "stable"));
        Wire.Require(setupFile.Length == seal.SetupBytes && Wire.Digest(setupFile) == seal.SetupSha256,
            "Shared Setup differs from the reviewed distribution.");
        Receiver.CheckNames(root, true, route);
        var finished = time.GetUtcNow();
        Wire.Require(started <= selected.CheckedUtc && selected.CheckedUtc <= finished, "Clock moved backwards.");
        seal.RequireCanStart(approval, approvalBytes, finished, route);
        return new(approval.OperationId, approval.Destination, selected.Version, seal.DecisionSha256,
            seal.ApprovalSha256, Wire.Digest(signedSeal), seal.SetupSha256, seal.StableSha256, seal.ProcedureSha256,
            seal.TargetSha256, finished, seal.LastStart(approval), seal.DeadlineUtc, route);
    }

    private static byte[] Read(FileStream stream)
    {
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
