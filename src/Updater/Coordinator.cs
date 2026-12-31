using Companion.Protocol;

namespace Companion.Updater;

public enum Fault { None, Backup, Service, Login, Setup, Workstation }

public sealed record Receipt(Guid OperationId, string Scope, string ApprovalSha256, string TrustSha256,
    string Status, string Fault, DateTimeOffset ApprovedUtc, DateTimeOffset UpdatedUtc, string[] Events)
{
    public bool ProductionAuthorized => false;
    public bool SafeToDisconnect => false;
    public bool Terminal => Status is "Verified" or "Recovered" or "Partial" or "Held" or "NeedsReview";
    public bool WithinHour => Status == "Verified" && UpdatedUtc - ApprovedUtc <= TimeSpan.FromHours(1);
}

public sealed class Coordinator(string root, TimeProvider? clock = null, Action<string>? checkpoint = null)
{
    private readonly PracticeTarget target = new(root);
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public Receipt Status() => Wire.Read<Receipt>(Artifacts.Read(target.ReceiptPath));

    // Ordinary redelivery reads the previous result. Reconciliation is a separate explicit decision.
    public Receipt Run(Fault fault = Fault.None, bool reconcile = false)
    {
        using var lease = target.Acquire();
        var trustBytes = Artifacts.Read(target.TrustPath);
        var trust = Wire.Read<Trust>(trustBytes);
        Wire.Require(trust.Destination == Practice.Destination, "Only practice is enabled.");
        var approvalHash = Wire.Digest(Artifacts.Read(target.ApprovalPath));
        var trustHash = Wire.Digest(trustBytes);
        var prior = File.Exists(target.ReceiptPath) ? Status() : null;
        if (prior != null)
        {
            Wire.Require(prior.ApprovalSha256 == approvalHash && prior.TrustSha256 == trustHash
                && prior.Scope == Approval.Practice, "Operation identity changed. Refusing redelivery.");
            if (!reconcile || prior.Terminal) return prior;
            fault = Enum.Parse<Fault>(prior.Fault);
        }
        else
        {
            Wire.Require(!reconcile, "No operation to reconcile.");
        }

        Selection s;
        try
        {
            s = Selection.Check(target.Inbox, trust, Approval.Practice, Now);
        }
        catch (Exception ex) when (prior != null && ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // A lost inbox or expired decision must not hide an already visible effect.
            var disposition = prior.Status switch
            {
                "Publishing" or "FeedVisible" or "Syncing" or "Workstation" => "Partial",
                "Accepted" or "BackedUp" => "Held",
                _ => "NeedsReview"
            };
            var blocked = prior with
            {
                Status = disposition, UpdatedUtc = Now,
                Events = [.. prior.Events, $"{Now:O} | {disposition} | Restart blocked. Read back service and distribution. {ex.Message}"]
            };
            PracticeTarget.AtomicWrite(target.ReceiptPath, Wire.Write(blocked));
            return blocked;
        }
        Wire.Require(approvalHash == Wire.Digest(Artifacts.Read(target.ApprovalPath))
            && (prior == null || prior.OperationId == s.Approval.OperationId), "Approval changed during intake.");
        var current = prior ?? new Receipt(s.Approval.OperationId, Approval.Practice, approvalHash, trustHash,
            "New", fault.ToString(), s.Approval.ApprovedUtc, Now, []);

        void Save(string status, string detail)
        {
            var now = Now;
            current = current with { Status = status, UpdatedUtc = now,
                Events = [.. current.Events, $"{now:O} | {status} | {detail}"] };
            PracticeTarget.AtomicWrite(target.ReceiptPath, Wire.Write(current));
            checkpoint?.Invoke(status);
        }

        void Recheck()
        {
            Wire.Require(!target.Revoked && Now >= current.UpdatedUtc, "Revoked operation or clock moved backwards.");
            Wire.Require(approvalHash == Wire.Digest(Artifacts.Read(target.ApprovalPath))
                && trustHash == Wire.Digest(Artifacts.Read(target.TrustPath)), "Approval or trust changed.");
            var next = Selection.Check(target.Inbox, trust, Approval.Practice, Now);
            Wire.Require(next.Approval == s.Approval, "Operation changed.");
        }

        if (prior == null) Save("Accepted", "Practice handoff verified. No production authority.");
        try
        {
            if (current.Status == "Accepted")
            {
                Recheck();
                target.Backup(s);
                Wire.Require(fault != Fault.Backup, "Backup verification failed.");
                Save("BackedUp", "Read back service, feed and saved revision.");
            }
            if (current.Status == "BackedUp")
            {
                Recheck();
                target.RequireBackup(s);
                target.RequireBaseline(s);
                Save("Applying", "Record service intent before any change.");
                Recheck();
                target.Apply(s);
                checkpoint?.Invoke("ServiceWritten");
            }
            if (current.Status == "Applying")
            {
                // Observe, never replay, a service change interrupted between effect and receipt.
                if (target.CurrentService != s.After.BackendSha256)
                {
                    if (target.CurrentService == s.Before.BackendSha256)
                        Save("Held", "Service still at baseline. No automatic retry.");
                    else Save("NeedsReview", "Unexpected service. Inspect before further action.");
                    return current;
                }
                Wire.Require(fault != Fault.Service, "Service probe failed.");
                Recheck();
                Save("CheckingClients", s.After.ChangesService(s.Before) ? "Practice service changed." : "Service unchanged.");
            }
            if (current.Status == "CheckingClients")
            {
                Recheck();
                target.Probe(s);
                Wire.Require(fault != Fault.Login, "Old client probe failed after a later save.");
                Save("ClientsChecked", "Both client fixtures matched. Practice revision 4 reopened.");
            }
            if (current.Status == "ClientsChecked")
            {
                Recheck();
                target.RequirePublishable(s, trust);
                Save("Publishing", "Publication intent recorded. Distribution may become visible.");
                Recheck();
                target.Publish(s, trust, checkpoint);
                checkpoint?.Invoke("FeedWritten");
            }
            if (current.Status == "Publishing")
            {
                target.VerifyFeed(s, trust);
                Save("FeedVisible", "Stable record and installer verified. Setup still pending.");
            }
            if (current.Status == "FeedVisible")
            {
                Recheck();
                target.VerifyFeed(s, trust);
                Wire.Require(fault != Fault.Setup, "Shared setup failed.");
                Save("Syncing", "Shared setup synchronization started.");
                Recheck();
                target.VerifyFeed(s, trust);
                target.Synchronize(s);
                checkpoint?.Invoke("SetupWritten");
            }
            if (current.Status == "Syncing")
            {
                Recheck();
                target.VerifyFeed(s, trust);
                Wire.Require(target.CurrentSetup == s.After.InstallerSha256, "Unknown shared setup state.");
                Wire.Require(fault != Fault.Workstation, "No workstation receipt.");
                Save("Workstation", "Verifying first practice workstation.");
                Recheck();
                target.VerifyFeed(s, trust);
                target.Workstation(s);
                checkpoint?.Invoke("DesktopWritten");
            }
            if (current.Status == "Workstation")
            {
                Recheck();
                target.VerifyDelivery(s, trust);
                Save("Verified", "Practice feed, shared setup, client and saved work verified.");
            }
            if (current.Status == "Recovering") Recover();
            Wire.Require(current.Terminal, "Unrecognized journal state.");
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (current.Status is "Publishing" or "FeedVisible" or "Syncing" or "Workstation")
            {
                Save("Partial", "Publication may be visible. Hold distribution and reconcile recipients. " + e.Message);
            }
            else if (current.Status is "Applying" or "CheckingClients" or "ClientsChecked")
            {
                Save("Recovering", e.Message);
                Recover();
            }
            else Save(current.Status is "Accepted" or "BackedUp" ? "Held" : "NeedsReview", e.Message);
        }
        return current;

        void Recover()
        {
            try
            {
                target.Recover(s);
                Save("Recovered", "Previous service verified. Later saved work retained. Release held.");
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                Save("NeedsReview", "Cannot safely recover automatically. " + e.Message);
            }
        }
    }
}
