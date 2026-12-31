using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Companion.Delivery;
using Companion.Protocol;

namespace Companion.Dispatch;

internal sealed class PublicationUncertainException()
    : IOException("Possible publication. Inspect the exact existing item without retrying.");

// Called inside a single admitted publication, never by the Windows connection reader.
// The server-issued upload URL is a temporary credential. It stays in memory only.
internal sealed class InstallerTransfer(SetupClient client, TimeProvider clock)
{
    private const int Chunk = 32 * 320 * 1024;

    internal async Task<SetupObservation> ReplaceAsync(Stream setup, string digest, long bytes,
        Action gate, Action beforeFinalPut, CancellationToken ct)
    {
        bool uncertain = false;
        try
        {
            return await UploadAsync(setup, digest, bytes, gate, () =>
            {
                beforeFinalPut();
                uncertain = true;
            }, ct);
        }
        catch (Exception ex) when (uncertain && ex is not OutOfMemoryException)
        {
            throw new PublicationUncertainException();
        }
        catch (OperationCanceledException) { throw new OperationCanceledException(ct); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Network and JSON exceptions can contain session URLs, query strings and bodies.
            throw new InvalidDataException("Publication uncertain. Inspect the existing item before any further action.");
        }
    }

    private async Task<SetupObservation> UploadAsync(Stream setup, string digest, long bytes,
        Action gate, Action beforeFinalPut, CancellationToken ct)
    {
        var previous = client.Target;
        ct.ThrowIfCancellationRequested();
        Wire.Require(bytes is > 0 and <= DeliverySeal.SetupLimit && setup.CanSeek && setup.Length == bytes
            && setup.Position == 0 && Wire.Hash(digest) && digest != previous.PreviousSetupSha256
            && Convert.ToHexString(await SHA256.HashDataAsync(setup, ct)) == digest, "Changed local setup.");
        setup.Position = 0;
        gate();
        await client.MetadataAsync(previous.PreviousSetupBytes, previous.ExpectedETag, ct);
        using var start = new HttpRequestMessage(HttpMethod.Post, client.Item + "/createUploadSession");
        start.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(previous.ExpectedETag));
        start.Content = new ByteArrayContent(Wire.Write(new { deferCommit = true }));
        start.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        gate();
        using var created = await client.GraphAsync(start, ct);
        SetupClient.Status(created, HttpStatusCode.OK, "Session");
        using var session = await SetupClient.SmallJson(created, ct);
        var expires = Expiry(session.RootElement);
        Wire.Require(Uri.TryCreate(session.RootElement.GetProperty("uploadUrl").GetString(), UriKind.Absolute,
            out var location), "Bad session response.");
        var url = client.Transfer(location);
        var buffer = new byte[Math.Min((long)Chunk, bytes)];
        using var sent = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long offset = 0;
        while (offset < bytes)
        {
            int count = (int)Math.Min(Chunk, bytes - offset);
            await setup.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
            sent.AppendData(buffer, 0, count);
            using var part = new HttpRequestMessage(HttpMethod.Put, url);
            part.Content = new ByteArrayContent(buffer, 0, count);
            part.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, bytes);
            part.Content.Headers.ContentLength = count;
            gate();
            Wire.Require(clock.GetUtcNow() < expires, "Expired upload.");
            if (offset + count == bytes) beforeFinalPut();
            gate();
            using var response = await client.TransferAsync(part, ct);
            gate();
            SetupClient.Status(response, HttpStatusCode.Accepted, "Deferred upload");
            using var receipt = await SetupClient.SmallJson(response, ct);
            expires = Expiry(receipt.RootElement);
            offset += count;
            var ranges = receipt.RootElement.GetProperty("nextExpectedRanges");
            var next = offset.ToString(CultureInfo.InvariantCulture) + "-";
            Wire.Require(offset == bytes ? ranges.GetArrayLength() == 0 :
                ranges.GetArrayLength() == 1 && ranges[0].GetString() == next, "Nonsequential upload.");
        }

        Wire.Require(setup.Length == bytes && Convert.ToHexString(sent.GetHashAndReset()) == digest,
            "Changed setup during upload.");
        await client.MetadataAsync(previous.PreviousSetupBytes, previous.ExpectedETag, ct);
        using var commit = new HttpRequestMessage(HttpMethod.Post, url);
        commit.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(previous.ExpectedETag));
        commit.Content = new ByteArrayContent([]);
        gate();
        Wire.Require(clock.GetUtcNow() < expires, "Expired upload.");
        using var finished = await client.TransferAsync(commit, ct);
        Wire.Require(finished.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, "Commit not confirmed.");
        using var result = await SetupClient.SmallJson(finished, ct);
        var tag = client.ConfirmMetadata(result.RootElement, bytes, null);
        Wire.Require(tag != previous.ExpectedETag, "No new version.");
        gate();
        var verified = await client.ReadBackAsync(bytes, digest, tag, ct);
        ct.ThrowIfCancellationRequested();
        gate();
        return verified;
    }

    private DateTimeOffset Expiry(JsonElement obj)
    {
        var expires = obj.GetProperty("expirationDateTime").GetDateTimeOffset();
        Wire.Require(expires.Offset == TimeSpan.Zero && expires > clock.GetUtcNow(), "Session unavailable.");
        return expires;
    }
}
