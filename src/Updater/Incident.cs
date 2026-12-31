using Companion.Protocol;

namespace Companion.Updater;

// This checkpoint lives separately from the numbered history. Even a contiguous prefix
// is incomplete if a later intent was made durable, or a final result was lost.
public sealed record JournalProgress(int Entries, string HistorySha256, string? ResultSha256)
{
    public static JournalProgress Start(byte[] claim) => new(0, Wire.Digest(claim), null);
    public JournalProgress Append(byte[] entry) =>
        new(Entries + 1, Wire.Digest(Wire.Write(new { HistorySha256, entry = Wire.Digest(entry) })), null);
}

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

    private sealed record Result(Guid OperationId, string ApprovalSha256, string Status, string LastAction,
        DateTimeOffset ApprovedUtc, DateTimeOffset RecordedUtc, DateTimeOffset DeadlineUtc,
        string SharedSetupState, bool WithinHour);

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
        var checkpoint = Path.Combine(op, "progress.json");
        var cursor = Wire.Read<JournalProgress>(Artifacts.Read(checkpoint, 8192));
        var actual = JournalProgress.Start(raw);
        static string[] Files(string op, string pattern) => Directory.EnumerateFileSystemEntries(op, pattern)
            .Take(129).Order(StringComparer.Ordinal).ToArray();
        var files = Files(op, "???.json");
        var proofs = new List<string>();
        Wire.Require(files.Length <= 128 && files.Length == cursor.Entries, "Missing or unexpected history.");
        bool service = false, publish = false;
        string last = "Claim", state = "Active";
        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];
            Wire.Require(Path.GetFileNameWithoutExtension(file) == (i + 1).ToString("D3",
                System.Globalization.CultureInfo.InvariantCulture), "Missing history. Treat publication as uncertain.");
            var bytes = Artifacts.Read(file, 8192);
            actual = actual.Append(bytes);
            var entry = Wire.Read<Event>(bytes);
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
                proofs.Add(Path.ChangeExtension(file, ".bin"));
                using var proof = Artifacts.Open(proofs[^1], 24 << 20);
                Wire.Require(Wire.Digest(proof) == entry.Proof, "Supporting proof changed.");
            }
            service |= last is "Activate" or "SettleActivation" or "ProtectLaterWrites" or "Recover"
                or "VerifyRecovery" or "ReopenSavedWork";
            publish |= last is "PublishFeed" or "VerifyFeed" or "DownloadInstaller" or "PublishSetup"
                or "InspectSetup" or "Workstation" or "Observe";
        }
        var resultPath = Path.Combine(op, "result.json");
        if (cursor.ResultSha256 != null || File.Exists(resultPath))
        {
            var bytes = Artifacts.Read(resultPath, 8192);
            var result = Wire.Read<Result>(bytes);
            Wire.Require(result.OperationId == claim.OperationId && result.ApprovalSha256 == claim.ApprovalSha256
                && result.DeadlineUtc == claim.DeadlineUtc && result.Status is "Partial" or "NeedsReview"
                && (result.Status == "Partial" ? publish : service), "Inconsistent active result.");
            actual = actual with { ResultSha256 = Wire.Digest(bytes) };
        }
        Wire.Require(actual == cursor && !File.Exists(Path.Combine(op, "progress.next"))
            && Files(op, "???.json").SequenceEqual(files) && Files(op, "???.bin").SequenceEqual(proofs)
            && Wire.Read<JournalProgress>(Artifacts.Read(checkpoint, 8192)) == cursor
            && Artifacts.Read(path, 8192).SequenceEqual(raw), "Incomplete or changing history. All effects are uncertain.");
        string status = publish ? "PublicationUncertain" : service ? "ServiceUncertain" : "HeldForInspection";
        return new(claim.OperationId, claim.ApprovalSha256, claim.DeadlineUtc, status, last, state, files.Length);
    }
}
