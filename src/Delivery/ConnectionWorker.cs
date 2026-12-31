using Companion.Protocol;

namespace Companion.Delivery;

internal sealed record ConnectionProfile(string TargetSha256);

internal sealed record ConnectionReceipt(Guid Attempt, int ProcessId, string State, string? TargetSha256,
    DateTimeOffset StartedUtc, DateTimeOffset ObservedUtc, long BytesRead, SetupObservation? Observed,
    string? Reason, bool Published = false, bool SafeToDisconnect = false);

internal static class ConnectionWorker
{
    internal static async Task<ConnectionReceipt> RefreshAsync(string root,
        Func<SetupTarget, Action<long>, CancellationToken, Task<SetupObservation>> read, CancellationToken ct)
    {
        var status = new DirectoryInfo(Path.Combine(root, "status"));
        Practice.RequireLocal(status.FullName);
        for (var d = status; d != null; d = d.Parent)
            Wire.Require(d.Exists && !d.Attributes.HasFlag(FileAttributes.ReparsePoint), "Invalid status directory.");
        var started = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        string? pin = null;
        long count = 0;
        ConnectionReceipt Save(string state, SetupObservation? result = null, string? reason = null)
        {
            var time = DateTimeOffset.UtcNow;
            var receipt = new ConnectionReceipt(id, Environment.ProcessId, state, pin,
                started, time, count, result, reason);
            string temp = Path.Combine(status.FullName, Guid.NewGuid().ToString("N") + ".tmp");
            var created = false;
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    file.Write(Wire.Write(receipt));
                    file.Flush(true);
                }
                for (int attempt = 0;; attempt++)
                {
                    try
                    {
                        File.Move(temp, Path.Combine(status.FullName, "latest.json"), true);
                        created = false;
                        return receipt;
                    }
                    catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 20
                        && e is IOException or UnauthorizedAccessException && (e.HResult & 65535) is 5 or 32 or 33)
                    {
                        Thread.Sleep(75);
                    }
                }
            }
            finally { if (created) File.Delete(temp); }
        }

        Save("Checking");
        try
        {
            ct.ThrowIfCancellationRequested();
            var config = Path.Combine(root, "connection.json");
            var file = Path.Combine(root, "target.json");
            using var holdProfile = Artifacts.Open(config, 8192);
            using var holdTarget = Artifacts.Open(file, 16384);
            var bytes = Artifacts.Read(file, 16384);
            var profile = Artifacts.Read(config, 8192);
            pin = Wire.Digest(bytes);
            Wire.Require(Wire.Read<ConnectionProfile>(profile).TargetSha256 == pin, "Wrong destination.");
            var target = Wire.Read<SetupTarget>(bytes);
            target.Check();
            void Progress(long total)
            {
                Wire.Require(total >= count && total <= target.PreviousSetupBytes, "Unexpected transfer length.");
                ct.ThrowIfCancellationRequested();
                count = total;
                Save("Checking");
            }
            var obs = await read(target, Progress, ct);
            ct.ThrowIfCancellationRequested();
            Wire.Require(Artifacts.Read(file, 16384).SequenceEqual(bytes) && Artifacts.Read(config, 8192).SequenceEqual(profile)
                && obs.CheckedUtc.Offset == TimeSpan.Zero && obs.CheckedUtc >= started && obs.CheckedUtc <= DateTimeOffset.UtcNow
                && obs.Sha256 == target.PreviousSetupSha256 && obs.ETag == target.ExpectedETag
                && obs.Bytes == target.PreviousSetupBytes, "Unexpected observation.");
            count = obs.Bytes;
            return Save("VerifiedReadOnly", obs);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Save("Held", reason: ex switch
            {
                OperationCanceledException => "CancelledOrTimedOut",
                Azure.Identity.AuthenticationFailedException => "Identity",
                System.Security.Cryptography.CryptographicException => "Certificate",
                HttpRequestException => "Transport",
                InvalidDataException => "Verification",
                _ => "Unavailable"
            });
        }
    }
}
