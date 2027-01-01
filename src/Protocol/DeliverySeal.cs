namespace Companion.Protocol;

// The receiver v1 approval supports offline preflight. This separate, linked signature
// also covers the site-bound setup, target policy, recovery procedure and timing.
public sealed record DeliverySeal(string Scope, Guid OperationId, string ApprovalSha256, string DecisionSha256,
    string StableSha256, string SetupSha256, long SetupBytes, string TargetSha256, string ProcedureSha256,
    int ExpectedMinutes, DateTimeOffset DeadlineUtc)
{
    public const string Domain = "companion-distribution-v1";
    public const string StagedWindowDomain = "companion-distribution-staged-window-v1";
    public const long SetupLimit = 2L << 30;

    // The longer scope needs the signed, reviewed staged route on both ends.
    // A v1 seal retains its original limit even with a longer outer approval.
    public void Check(Approval approval, byte[] signature, DateTimeOffset now) =>
        Check(approval, signature, now, null);

    public void Check(Approval approval, byte[] signature, DateTimeOffset now, string? reviewedRoute)
    {
        approval.Check(Approval.Connected, approval.Destination, now);
        var duration = DeadlineUtc - approval.ApprovedUtc;
        var extended = Scope == StagedWindowDomain && reviewedRoute == Evidence.Staged
            && duration > TimeSpan.FromHours(1) && DeadlineUtc == approval.EndUtc;
        Wire.Require((extended || Scope == Domain && duration <= TimeSpan.FromHours(1))
            && OperationId == approval.OperationId
            && ApprovalSha256 == Wire.Digest(signature)
            && Wire.Hash(DecisionSha256) && Wire.Hash(StableSha256) && Wire.Hash(SetupSha256)
            && Wire.Hash(TargetSha256) && Wire.Hash(ProcedureSha256) && TargetSha256 != ProcedureSha256
            && SetupBytes is > 0 and <= SetupLimit, "Distribution records differ from the signed selection.");
        Wire.Require(DeadlineUtc.Offset == TimeSpan.Zero && DeadlineUtc > now
            && DeadlineUtc <= approval.EndUtc && ExpectedMinutes > 0 && ExpectedMinutes < (extended ? 1440 : 60)
            && duration >= TimeSpan.FromMinutes(
                ExpectedMinutes + approval.RecoveryMinutes + approval.ObservationMinutes),
            "Distribution deadline does not protect recovery and observation.");
    }

    public void RequireCanStart(Approval approval, byte[] signature, DateTimeOffset now) =>
        RequireCanStart(approval, signature, now, null);

    public void RequireCanStart(Approval approval, byte[] signature, DateTimeOffset now, string? reviewedRoute)
    {
        Check(approval, signature, now, reviewedRoute);
        Wire.Require(now < LastStart(approval), "Insufficient time to start and protect recovery.");
    }

    public DateTimeOffset LastStart(Approval approval) =>
        DeadlineUtc.AddMinutes(-approval.RecoveryMinutes - approval.ObservationMinutes - ExpectedMinutes);
}
