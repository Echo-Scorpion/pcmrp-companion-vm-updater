using System.Runtime.Versioning;
using Companion.Delivery;
using Companion.Protocol;

namespace Companion.Dispatch;

// Library entry point for a separately installed site host. Neither the file receiver nor
// the read-only Windows service executes orders. There is no script or plugin discovery.
public static class ReleaseDispatcher
{
    [SupportedOSPlatform("windows")]
    public static Task<DispatchReceipt> RunWindowsAsync(DispatchPaths paths, IReleaseSite site, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return RunAsync(paths, site, TimeProvider.System, target => new GraphChannel(target), ct);
    }

    internal static async Task<DispatchReceipt> RunAsync(DispatchPaths paths, IReleaseSite site, TimeProvider time,
        Func<SetupTarget, IInstallerChannel> connect, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var files = new RunFiles();
        var (job, target, setup) = files.Check(paths, site.ProcedureSha256, time);
        var order = job.Order;
        var approval = job.Approval;
        var changed = job.After.ChangesService(job.Before);
        var started = time.GetUtcNow();
        Wire.Require(started >= order.CheckedUtc && started < order.LatestStartUtc, "Not enough time to start.");
        var watch = time.GetTimestamp();
        var last = started;
        var observation = TimeSpan.FromMinutes(approval.ObservationMinutes);
        var recovery = TimeSpan.FromMinutes(approval.RecoveryMinutes);
        var forwardEnd = order.DeadlineUtc - observation - recovery;
        var channel = connect(target);
        ct.ThrowIfCancellationRequested();
        var journal = new RunJournal(paths, job);
        string action = "Claim", setupState = "Untouched";
        IAsyncDisposable? lease = null;
        bool activationConfirmed = false;
        bool activationAttempted = false, mayBeVisible = false, untrustedTime = false;

        DateTimeOffset Now()
        {
            var utc = time.GetUtcNow();
            if (utc < last || utc < started || time.GetElapsedTime(watch) > utc - started + TimeSpan.FromSeconds(3))
                untrustedTime = true;
            last = utc;
            return utc;
        }

        DateTimeOffset Gate(DateTimeOffset until, bool recovering = false)
        {
            var now = Now();
            Wire.Require(!untrustedTime && now < until && site.ProcedureSha256 == order.ProcedureSha256,
                "Clock, procedure or approved window changed.");
            journal.VerifyClaim();
            if (!recovering)
            {
                ct.ThrowIfCancellationRequested();
                journal.RequireClear();
            }
            return now;
        }

        CancellationTokenSource Deadline(DateTimeOffset until, bool recovering = false)
        {
            var left = until - Gate(until, recovering);
            var limit = recovering ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(left);
            return limit;
        }

        async Task Step(SiteStep step, bool recovering = false)
        {
            var until = recovering ? order.DeadlineUtc : step == SiteStep.Observe
                ? order.DeadlineUtc - recovery : forwardEnd;
            action = step.ToString();
            var begin = Gate(until, recovering);
            journal.Record(action, "Intent", begin);
            using var stop = Deadline(until, recovering);
            if (step == SiteStep.Activate) activationAttempted = true;
            bool admitted = false;
            Exception? denied = null;
            void BeforeEffect()
            {
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    // The first restore write needs the full reserve. Later recovery steps spend it.
                    Gate(step == SiteStep.Recover && !admitted ? order.DeadlineUtc - recovery : until, recovering);
                }
                catch (Exception failure) when (step == SiteStep.PublishFeed && !admitted)
                {
                    denied = failure;
                    throw;
                }
                admitted = true;
            }
            var mark = time.GetTimestamp();
            // Only a refusal from the gate itself establishes that an attempted publication
            // stopped before its first write. An adapter error can mean a lost acknowledgement.
            if (step == SiteStep.PublishFeed) mayBeVisible = true;
            SiteResult result;
            try { result = await site.ExecuteAsync(step, job, BeforeEffect, stop.Token); }
            catch (Exception failure) when (!admitted && ReferenceEquals(failure, denied))
            {
                mayBeVisible = false;
                throw;
            }
            if (!admitted && step is SiteStep.Activate or SiteStep.PublishFeed or SiteStep.Recover)
            {
                // A reported write without the required check cannot be trusted or retried.
                throw new InvalidDataException("Site did not confirm the pre-write check.");
            }
            var end = Gate(until, recovering);
            stop.Token.ThrowIfCancellationRequested();
            Wire.Require(result.OperationId == approval.OperationId && result.Step == step
                && result.ObservedUtc.Offset == TimeSpan.Zero && result.ObservedUtc >= begin && result.ObservedUtc <= end
                && result.ObservedSha256 == job.RequiredDigest(step) && result.Evidence.Length is > 0 and <= (16 << 20),
                "Site evidence missing or unrelated.");
            if (step == SiteStep.Observe)
                Wire.Require(result.ObservedUtc - begin >= observation && time.GetElapsedTime(mark) >= observation,
                    "Observation incomplete.");
            journal.Record(action, "Confirmed", end, Wire.Write(result));
            if (step == SiteStep.Activate) activationConfirmed = true;
        }

        async Task Shared(bool replace)
        {
            action = replace ? "PublishSetup" : "ReadOldSetup";
            var begin = Gate(forwardEnd);
            journal.Record(action, "Intent", begin);
            using var stop = Deadline(forwardEnd);
            void CheckTime()
            {
                stop.Token.ThrowIfCancellationRequested();
                Gate(forwardEnd);
            }
            void BeforeFinalPut()
            {
                Wire.Require(setupState == "Baseline", "Repeated final upload.");
                journal.Record(action, "PossiblyVisible", Gate(forwardEnd));
                setupState = "Unknown";
            }
            var result = replace
                ? await channel.PublishAsync(setup, order.SetupSha256, setup.Length, CheckTime, BeforeFinalPut, stop.Token)
                : await channel.BaselineAsync(stop.Token);
            CheckTime();
            var end = Gate(forwardEnd);
            Wire.Require(result.CheckedUtc.Offset == TimeSpan.Zero && result.CheckedUtc >= begin && result.CheckedUtc <= end
                && SetupTarget.ValidTag(result.ETag) && (replace
                    ? setupState == "Unknown" && result.Sha256 == order.SetupSha256 && result.Bytes == setup.Length
                        && result.ETag != target.ExpectedETag
                    : result.Sha256 == target.PreviousSetupSha256 && result.Bytes == target.PreviousSetupBytes
                        && result.ETag == target.ExpectedETag), "Installer readback changed.");
            setupState = replace ? "Verified" : "Baseline";
            journal.Record(action, "Confirmed", end, Wire.Write(result));
        }

        async Task InspectOnly()
        {
            // A commit may have succeeded. This operation is a bounded GET, never another write.
            try
            {
                var until = order.DeadlineUtc - recovery;
                var begin = Gate(until, recovering: true);
                using var stop = Deadline(until, recovering: true);
                var observed = await channel.InspectAsync(setup.Length, order.SetupSha256, stop.Token);
                var end = Gate(until, recovering: true);
                stop.Token.ThrowIfCancellationRequested();
                Wire.Require(observed.Sha256 == order.SetupSha256 && observed.Bytes == setup.Length
                    && observed.ETag != target.ExpectedETag && SetupTarget.ValidTag(observed.ETag)
                    && observed.CheckedUtc.Offset == TimeSpan.Zero && observed.CheckedUtc >= begin
                    && observed.CheckedUtc <= end, "Setup still uncertain.");
                journal.Record("InspectSetup", "VisibleAfterInterruption", end, Wire.Write(observed));
                setupState = "VisibleAfterInterruption";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { setupState = "Unknown"; }
        }

        string status;
        try
        {
            using (var stop = Deadline(order.LatestStartUtc))
                lease = await site.AcquireAsync(job, stop.Token);
            Wire.Require(lease != null, "Site maintenance lease missing.");
            Gate(order.LatestStartUtc);
            await Step(SiteStep.Baseline);
            await Shared(false);
            await Step(SiteStep.FreshBackup);
            await Step(SiteStep.RecheckBaseline);
            if (changed) await Step(SiteStep.Activate);
            await Step(SiteStep.Health);
            await Step(SiteStep.OldClient);
            await Step(SiteStep.NewClient);
            action = "VerifySetupTag";
            using (var stop = Deadline(forwardEnd)) await channel.VerifyTagAsync(stop.Token);
            await Step(SiteStep.PublishFeed);
            await Step(SiteStep.VerifyFeed);
            await Step(SiteStep.DownloadInstaller);
            await Shared(true);
            await Step(SiteStep.Workstation);
            await Step(SiteStep.Observe);
            Gate(order.DeadlineUtc - recovery);
            status = "Verified";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (mayBeVisible)
            {
                if (setupState == "Unknown") await InspectOnly();
                status = "Partial";
            }
            else if (!activationAttempted) status = "Held";
            else
            {
                status = "NeedsReview";
                try
                {
                    // Revocation and loss of the desktop do not cancel a required safety action.
                    // Never start a destructive restoration when the measured recovery no longer fits.
                    Gate(order.DeadlineUtc - recovery, recovering: true);
                    if (!activationConfirmed) await Step(SiteStep.SettleActivation, true);
                    await Step(SiteStep.ProtectLaterWrites, true);
                    Gate(order.DeadlineUtc - recovery, recovering: true);
                    await Step(SiteStep.Recover, true);
                    await Step(SiteStep.VerifyRecovery, true);
                    await Step(SiteStep.ReopenSavedWork, true);
                    status = "Recovered";
                }
                catch (Exception failure) when (failure is not OutOfMemoryException) { status = "NeedsReview"; }
            }
        }
        finally
        {
            // A failed lease release leaves the active claim for investigation.
            if (lease != null) await lease.DisposeAsync();
        }
        var finish = Now();
        if (status == "Verified" && (untrustedTime || finish >= order.DeadlineUtc - recovery)) status = "Partial";
        if (status == "Recovered" && (untrustedTime || finish >= order.DeadlineUtc)) status = "NeedsReview";
        return journal.Finish(new(approval.OperationId, order.ApprovalSha256, status, action, approval.ApprovedUtc,
            finish, order.DeadlineUtc, setupState));
    }
}
