using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Companion.Protocol;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
namespace Companion.Delivery;

internal sealed record SetupTarget(Guid TenantId, Guid ClientId, string CertificateSha256, string SiteHost,
    string DriveId, string FolderId, string ItemId, string ExpectedETag, string PreviousSetupSha256, long PreviousSetupBytes)
{
    public void Check()
    {
        static bool Id(string s) => s.Length is >= 1 and <= 256 &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '!');
        Wire.Require(TenantId != Guid.Empty && ClientId != Guid.Empty && TenantId != ClientId
            && Wire.Hash(CertificateSha256) && Wire.Hash(PreviousSetupSha256)
            && PreviousSetupBytes is > 0 and <= (2L << 30)
            && Id(DriveId) && Id(FolderId) && Id(ItemId) && ItemId != FolderId
            && Regex.IsMatch(SiteHost, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.sharepoint\.com\z")
            && ValidTag(ExpectedETag), "Invalid setup target or starting record.");
    }

    internal static bool ValidTag(string? value) => value is { Length: > 2 and <= 256 }
        && EntityTagHeaderValue.TryParse(value, out var tag) && !tag.IsWeak && tag.Tag == value && value != "*"
        && value.All(c => c is >= '!' and <= '~');
}

internal sealed record SetupObservation(string ETag, long Bytes, string Sha256, DateTimeOffset CheckedUtc);

// Never follow a redirect via the authenticated Graph client. Only the independently
// configured SharePoint origin may receive a short-lived transfer URL, without a bearer.
internal sealed partial class SetupClient : IDisposable
{
    private readonly SetupTarget target;
    private readonly HttpClient http;
    private readonly bool publication;
    private readonly Uri item;
    private readonly Func<CancellationToken, Task<string>> token;
    internal SetupClient(SetupTarget target, HttpClient client, Func<CancellationToken, Task<string>> acquire,
        bool publication = false)
    {
        target.Check();
        Wire.Require(client.DefaultRequestHeaders.Authorization is null, "Use a dedicated client.");
        this.target = target;
        http = client;
        this.publication = publication;
        token = acquire;
        item = new Uri("https://graph.microsoft.com/v1.0/drives/" + Uri.EscapeDataString(target.DriveId)
            + "/items/" + Uri.EscapeDataString(target.ItemId));
    }

    public void Dispose() => http.Dispose();

    internal SetupTarget Target => target;
    internal Uri Item => item;

    internal Task<HttpResponseMessage> TransferAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Transfer(request.RequestUri);
        Wire.Require(request.Method == HttpMethod.Get || (publication &&
            (request.Method == HttpMethod.Put || request.Method == HttpMethod.Post)), "Read-only transfer.");
        Wire.Require(request.Headers.Authorization == null && http.DefaultRequestHeaders.Authorization == null,
            "Authorization is forbidden on transfer requests.");
        return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    internal Uri Transfer(Uri? url)
    {
        Wire.Require(url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
            UserInfo.Length: 0, Fragment.Length: 0 } && url.Host == target.SiteHost,
            "Unexpected transfer destination.");
        return url!;
    }

    internal async Task<HttpResponseMessage> GraphAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Wire.Require(request.RequestUri is { Scheme: "https", Host: "graph.microsoft.com", IsDefaultPort: true,
            UserInfo.Length: 0, Fragment.Length: 0 }, "Invalid Graph origin.");
        Wire.Require(request.Method == HttpMethod.Get || (publication && request.Method == HttpMethod.Post
            && request.RequestUri == new Uri(item + "/createUploadSession")), "Read-only Graph request.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct));
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    internal static void Status(HttpResponseMessage response, HttpStatusCode expected, string step)
    {
        Wire.Require(response.StatusCode == expected, step + " failed (HTTP " + (int)response.StatusCode + ").");
    }

    internal static async Task<JsonDocument> SmallJson(HttpResponseMessage response, CancellationToken ct)
    {
        const int maximum = 131072;
        await using var s = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[maximum + 1];
        var n = await s.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        Wire.Require(n is > 0 and <= maximum, "Unexpected response length.");
        return JsonDocument.Parse(buffer.AsMemory(0, n),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
    }

    internal async Task<string> MetadataAsync(long length, string? expected, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            item + "?$select=id,name,size,eTag,file,webUrl,parentReference,remoteItem,deleted,folder");
        using var response = await GraphAsync(request, ct);
        Status(response, HttpStatusCode.OK, "Metadata");
        using var doc = await SmallJson(response, ct);
        return ConfirmMetadata(doc.RootElement, length, expected);
    }

    internal string ConfirmMetadata(JsonElement obj, long length, string? expected)
    {
        var parent = obj.GetProperty("parentReference");
        var tag = obj.GetProperty("eTag").GetString();
        Transfer(new Uri(obj.GetProperty("webUrl").GetString()!, UriKind.Absolute));
        Wire.Require(obj.GetProperty("id").GetString() == target.ItemId
            && obj.GetProperty("name").GetString() == "Setup.exe"
            && obj.GetProperty("file").ValueKind == JsonValueKind.Object
            && !obj.TryGetProperty("remoteItem", out _) && !obj.TryGetProperty("deleted", out _)
            && !obj.TryGetProperty("folder", out _)
            && parent.GetProperty("driveId").GetString() == target.DriveId
            && parent.GetProperty("id").GetString() == target.FolderId
            && obj.GetProperty("size").GetInt64() == length && SetupTarget.ValidTag(tag)
            && (expected == null || tag == expected), "Installer identity or version changed.");
        return tag!;
    }

    public Task<SetupObservation> CheckAsync(CancellationToken ct, Action<long>? progress = null) =>
        ReadBackAsync(target.PreviousSetupBytes, target.PreviousSetupSha256, target.ExpectedETag, ct, progress);

    internal async Task<SetupObservation> ReadBackAsync(long length, string digest, string? expected, CancellationToken ct,
        Action<long>? progress = null)
    {
        var tag = await MetadataAsync(length, expected, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, item + "/content");
        using var redirect = await GraphAsync(request, ct);
        Status(redirect, HttpStatusCode.Found, "Content redirect");
        using var download = new HttpRequestMessage(HttpMethod.Get, Transfer(redirect.Headers.Location));
        using var response = await TransferAsync(download, ct);
        Status(response, HttpStatusCode.OK, "Readback");
        Wire.Require(response.Content.Headers.ContentLength is not long n || n == length, "Unexpected installer size.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0, notifyAt = 16L << 20;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                count += read;
                Wire.Require(count <= length, "Oversize installer.");
                hash.AppendData(buffer, 0, read);
                if (count >= notifyAt)
                {
                    progress?.Invoke(count);
                    notifyAt = count + (16L << 20);
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        string actual = Convert.ToHexString(hash.GetHashAndReset());
        Wire.Require(count == length && actual == digest, "Shared installer content changed.");
        await MetadataAsync(count, tag, ct);
        return new(tag, count, actual, DateTimeOffset.UtcNow);
    }
}
