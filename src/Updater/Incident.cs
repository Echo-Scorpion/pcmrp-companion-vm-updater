using Companion.Protocol;

namespace Companion.Updater;

public sealed record IncidentReport(Guid OperationId, string ApprovalSha256, DateTimeOffset DeadlineUtc,
    string Status, string LastAction, string LastState, int Entries)
{
    public bool AutomaticRetry => false;
    public bool SafeToDisconnect => false;
    public bool LiveStateVerified => false;
}

// Local recovery diagnostics have no execution authority. An expired or damaged delivery
// must not prevent the operator from finding the last known intent.
public static class Incident
{
    private sealed record Claim(Guid OperationId, string ApprovalSha256, string DistributionSha256,
        string Destination, DateTimeOffset DeadlineUtc);
    private sealed record Event(string Action, string State, DateTimeOffset Utc, string? Proof);

    public static IncidentReport Inspect(string root)
    {
        var dir = Path.GetFullPath(root);
        Practice.RequireLocal(dir);
        var path = Path.Combine(dir, "active.json");
        using var hold = Artifacts.Open(path, 8192);
        var raw = Artifacts.Read(path, 8192);
        var claim = Wire.Read<Claim>(raw);
        Wire.Require(claim.OperationId != Guid.Empty && Wire.Hash(claim.ApprovalSha256)
            && Wire.Hash(claim.DistributionSha256) && claim.DeadlineUtc.Offset == TimeSpan.Zero,
            "Unknown claim. Treat service and publication as uncertain.");
        var op = Path.Combine(dir, claim.OperationId.ToString("N"));
        Wire.Require(Artifacts.Read(Path.Combine(op, "claim.json"), 8192).SequenceEqual(raw), "Claim mismatch.");
        static string[] Files(string op) => Directory.GetFiles(op, "???.json").Order(StringComparer.Ordinal).ToArray();
        var files = Files(op);
        Wire.Require(files.Length <= 128, "Unexpected history.");
        bool service = false, publish = false;
        string last = "Claim", state = "Active";
        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];
            Wire.Require(Path.GetFileNameWithoutExtension(file) == (i + 1).ToString("D3",
                System.Globalization.CultureInfo.InvariantCulture), "Missing history. Treat publication as uncertain.");
            var entry = Wire.Read<Event>(Artifacts.Read(file, 8192));
            last = entry.Action;
            state = entry.State;
            Wire.Require(last is "Baseline" or "FreshBackup" or "RecheckBaseline" or "ReadOldSetup" or "Activate"
                or "SettleActivation" or "Health" or "OldClient" or "NewClient" or "PublishFeed" or "VerifyFeed"
                or "DownloadInstaller" or "PublishSetup" or "InspectSetup" or "Workstation" or "Observe"
                or "ProtectLaterWrites" or "Recover" or "VerifyRecovery" or "ReopenSavedWork", "Unknown intent.");
            Wire.Require(entry.Utc.Offset == TimeSpan.Zero &&
                (state is "Intent" or "PossiblyVisible" ? entry.Proof == null :
                    state is "Confirmed" or "VisibleAfterInterruption" && Wire.Hash(entry.Proof)), "Unknown journal state.");
            if (entry.Proof != null)
            {
                using var proof = Artifacts.Open(Path.ChangeExtension(file, ".bin"), 24 << 20);
                Wire.Require(Wire.Digest(proof) == entry.Proof, "Supporting proof changed.");
            }
            service |= last is "Activate" or "SettleActivation" or "ProtectLaterWrites" or "Recover"
                or "VerifyRecovery" or "ReopenSavedWork";
            publish |= last is "PublishFeed" or "VerifyFeed" or "DownloadInstaller" or "PublishSetup"
                or "InspectSetup" or "Workstation" or "Observe";
        }
        Wire.Require(Files(op).SequenceEqual(files) && Artifacts.Read(path, 8192).SequenceEqual(raw),
            "Active history changed while reading.");
        string status = publish ? "PublicationUncertain" : service ? "ServiceUncertain" : "HeldForInspection";
        return new(claim.OperationId, claim.ApprovalSha256, claim.DeadlineUtc, status, last, state, files.Length);
    }
}
