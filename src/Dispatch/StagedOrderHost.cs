using System.Runtime.Versioning;
using Companion.Delivery;

namespace Companion.Dispatch;

// The private Windows supervisor constructs one instance per approved local
// selection and awaits it through shutdown. There is no inbox watcher or retry.
public sealed class StagedOrderHost(DispatchPaths paths, LocalOrder order, IStagedControls controls)
{
    private readonly TaskCompletionSource<LocalCustody?> accepted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int started;

    // Null means the host never acknowledged this order. The final result or
    // exception always comes from RunWindowsAsync, including after handoff.
    public Task<LocalCustody?> Custody => accepted.Task;

    [SupportedOSPlatform("windows")]
    public Task<DispatchReceipt> RunWindowsAsync(CancellationToken untilCustody, CancellationToken stopping)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return RunAsync(TimeProvider.System, target => new GraphChannel(target), untilCustody, stopping);
    }

    internal async Task<DispatchReceipt> RunAsync(TimeProvider time, Func<SetupTarget, IInstallerChannel> connect,
        CancellationToken untilCustody, CancellationToken stopping)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("This host has already run its single order.");
        try
        {
            ArgumentNullException.ThrowIfNull(order);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(untilCustody, stopping);
            var site = new StagedSiteAdapter(controls, time);
            return await ReleaseDispatcher.RunAsync(paths, site, time, connect, waiting.Token, order,
                receipt => accepted.SetResult(receipt), stopping);
        }
        finally { accepted.TrySetResult(null); }
    }
}

public sealed record SiteIdentity(string Destination, Guid InstanceId, string GatewaySha256, string ProcedureSha256);
public sealed record ServiceReading(string ManifestSha256, WorkState Work, string? RestoredImageSha256, bool Healthy)
{
    // A fresh physical comparison of a stopped original, never a restored image or a health claim.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? QuiescedImageSha256 { get; init; }
}
public sealed record SettledActivation(Guid OperationId, string ManifestSha256, MigrationFence Fence);
public enum ClientVisit { Prior, Candidate, Updated, RestoredPrior, RestoredCandidate }
public sealed record NativeRequest(Guid OperationId, Guid Challenge, ClientVisit Visit);
public sealed record NativeObservation(NativeRequest Request, string GatewaySha256, Guid InstanceId,
    string ExecutableSha256, string ManifestSha256, DateTimeOffset StartedUtc, string ReceiptSha256,
    string DecisionsSha256, bool EnrolledSignIn, bool AccessVerified, bool SavedWorkReopened);

// Only directly constructed, reviewed code installed on the VM may implement
// these controls. Resources and credentials are selected by local configuration.
// Measure each read afresh and stop on ambiguity. Call the gate immediately before
// each effect and complete all work under the lease before returning.
public interface IStagedControls
{
    SiteIdentity Identity { get; }
    Task<IAsyncDisposable> AcquireAsync(Guid operationId, CancellationToken token);
    Task<ServiceReading> ReadServiceAsync(CancellationToken token);
    Task<byte[]> ReadFeedAsync(CancellationToken token);
    Task<VerifiedImage> BackupAsync(Action gate, CancellationToken token);

    // Pause writes, gate on the protected work, migrate the complete verified
    // package and persist the operation's fence before reopening any writes.
    Task ActivateAsync(Stream package, VerifiedImage backup, Action<WorkState> gate, CancellationToken token);
    // Return only a durable, complete result after all activation effects settle.
    Task<SettledActivation> ReadActivationAsync(CancellationToken token);
    // Keep later writes quiescent through restore and both reopened clients.
    Task<ProtectedWrites> ProtectAsync(VerifiedImage original, Action gate, CancellationToken token);
    Task RestoreAsync(VerifiedImage selected, Action<WorkState> gate, CancellationToken token);

    // Bind the challenge to a real enrolled client visit. Retain its private
    // trace separately. Never promote a rehearsal or echo the requested identity.
    Task<NativeObservation> VisitAsync(NativeRequest request, CancellationToken token);
    // Check the old feed atomically and gate on a fresh service measurement.
    // Hold the publication and decision locks through the actual feed change.
    Task PublishAsync(string expectedFeedSha256, byte[] stable, Stream payload, Action<ServiceReading> gate,
        CancellationToken token);
    Task<Stream> DownloadAsync(CancellationToken token);
    Task ObserveAsync(TimeSpan duration, CancellationToken token);
}
