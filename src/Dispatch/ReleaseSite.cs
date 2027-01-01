using System.Runtime.Versioning;
using Companion.Delivery;
using Companion.Protocol;
using Companion.Updater;

namespace Companion.Dispatch;

// These paths come from an administrator-owned installation outside the delivery.
public sealed record DispatchPaths(string Policy, string Target, string Procedure, string Inbox, string Journal);
public sealed record LocalOrder(Guid OperationId, string ApprovalSha256, string DistributionSha256);
public sealed record LocalCustody(LocalOrder Order, string Destination, DateTimeOffset AcceptedUtc,
    DateTimeOffset DeadlineUtc);

public enum SiteStep
{
    Baseline, FreshBackup, RecheckBaseline, Activate, SettleActivation, Health, OldClient, NewClient, PublishFeed, VerifyFeed,
    DownloadInstaller, Workstation, Observe, ProtectLaterWrites, Recover, VerifyRecovery, ReopenSavedWork
}

public sealed record SiteSelection(Approval Approval, Release Before, Release After, DistributionCheck Order,
    string Inbox, string OperationDirectory)
{
    // Set by the dispatcher only after the site has preserved and proved current work.
    public RecoveryPlan? Recovery { get; internal init; }

    public string RequiredDigest(SiteStep step) => step switch
    {
        SiteStep.Baseline or SiteStep.FreshBackup or SiteStep.RecheckBaseline or SiteStep.ProtectLaterWrites => Approval.BaselineSha256,
        SiteStep.Activate or SiteStep.SettleActivation or SiteStep.Health => After.BackendManifestSha256,
        SiteStep.OldClient or SiteStep.ReopenSavedWork => Before.ExecutableSha256,
        SiteStep.NewClient or SiteStep.Workstation => After.ExecutableSha256,
        SiteStep.PublishFeed or SiteStep.VerifyFeed or SiteStep.Observe => Order.StableSha256,
        SiteStep.DownloadInstaller => After.InstallerSha256,
        SiteStep.Recover or SiteStep.VerifyRecovery => Recovery?.Target.ManifestSha256 ?? Before.BackendManifestSha256,
        _ => throw new InvalidDataException("Unrecognized site action.")
    };
}

// A site implementation is trusted installed code. It must measure the result independently,
// persist any recovery data before reporting success, honor deadlines and throw on uncertainty.
// Never load a script, path, executable or adapter from a delivery.
public interface IReleaseSite
{
    string ProcedureSha256 { get; }
    // This is an exclusive maintenance lease, independent from the journal. Acquiring and
    // releasing it cannot interrupt customer access. Read-only steps must leave service intact.
    Task<IAsyncDisposable> AcquireAsync(SiteSelection selection, CancellationToken token);
    // Call gate immediately before any externally observable change. Activation failures must
    // settle before recovery. SettleActivation proves quiescence and the observed target build.
    Task<SiteResult> ExecuteAsync(SiteStep step, SiteSelection selection, Action gate, CancellationToken token);
}

public sealed record SiteResult(Guid OperationId, SiteStep Step, DateTimeOffset ObservedUtc, string ObservedSha256,
    byte[] Evidence);

public sealed record DispatchReceipt(Guid OperationId, string ApprovalSha256, string Status, string LastAction,
    DateTimeOffset ApprovedUtc, DateTimeOffset RecordedUtc, DateTimeOffset DeadlineUtc, string SharedSetupState)
{
    public bool WithinHour => Status == "Verified" && RecordedUtc >= ApprovedUtc && RecordedUtc <= DeadlineUtc
        && RecordedUtc - ApprovedUtc <= TimeSpan.FromHours(1);
}

internal interface IInstallerChannel
{
    Task<SetupObservation> BaselineAsync(CancellationToken ct);
    Task VerifyTagAsync(CancellationToken ct);
    Task<SetupObservation> PublishAsync(Stream file, string digest, long length, Action gate, Action beforeFinalPut,
        CancellationToken ct);
    Task<SetupObservation> InspectAsync(long bytes, string digest, CancellationToken ct);
}

[SupportedOSPlatform("windows")]
internal sealed class GraphChannel(SetupTarget target) : IInstallerChannel
{
    public Task<SetupObservation> BaselineAsync(CancellationToken ct) =>
        Delivery.Program.WithClientAsync(target, c => c.CheckAsync(ct));

    public Task VerifyTagAsync(CancellationToken ct) =>
        Delivery.Program.WithClientAsync(target, c => c.MetadataAsync(target.PreviousSetupBytes, target.ExpectedETag, ct));

    public Task<SetupObservation> PublishAsync(Stream file, string digest, long length, Action gate,
        Action beforeFinalPut, CancellationToken ct) =>
        Delivery.Program.WithClientAsync(target, c => new InstallerTransfer(c, TimeProvider.System)
            .ReplaceAsync(file, digest, length, gate, beforeFinalPut, ct), publication: true);

    public Task<SetupObservation> InspectAsync(long bytes, string digest, CancellationToken ct) =>
        Delivery.Program.WithClientAsync(target, c => c.ReadBackAsync(bytes, digest, null, ct));
}
