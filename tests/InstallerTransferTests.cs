using System.Net;
using System.Text.Json;
using Companion.Dispatch;
using Companion.Protocol;
using static DeliveryTests;

public sealed class InstallerTransferTests
{
    private const int Chunk = 32 * 320 * 1024;
    private const string Session = "https://example.sharepoint.com/transfer?opaque=test-only";
    private readonly byte[] setup = "updated installer for the lab"u8.ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheRetainedItemCanBeReplacedAndBothMetadataReadsBindTheActualDownload(bool multipart)
    {
        byte[] contents = multipart ? new byte[Chunk + 77] : setup;
        contents[^1] = 121;
        using var input = new MemoryStream(contents, false);
        var sent = 0;
        int commits = 0, created = 0, metadata = 0, downloaded = 0, gates = 0, boundaries = 0;
        using var client = Client(req =>
        {
            var uri = req.RequestUri!;
            if (req.Method == HttpMethod.Get)
            {
                if (uri.AbsolutePath == "/download")
                {
                    downloaded++;
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(contents) };
                }
                if (uri.AbsolutePath.EndsWith("/content")) return Redirect();
                metadata++;
                return commits == 0 ? Metadata() : Metadata("\"new\"", length: contents.Length);
            }
            if (uri.Host == "graph.microsoft.com")
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                Assert.EndsWith("/items/item/createUploadSession", uri.AbsolutePath);
                Assert.Equal(Target.ExpectedETag, req.Headers.IfMatch.Single().Tag);
                using var j = JsonDocument.Parse(req.Content!.ReadAsStream());
                Assert.True(j.RootElement.GetProperty("deferCommit").GetBoolean());
                Assert.False(j.RootElement.TryGetProperty("name", out _));
                Assert.Equal(0, commits);
                created++;
                return SessionInfo();
            }
            Assert.Equal(Session, uri.AbsoluteUri);
            Assert.Null(req.Headers.Authorization);
            if (req.Method == HttpMethod.Put)
            {
                var range = req.Content!.Headers.ContentRange!;
                Assert.Equal(contents.Length, range.Length);
                Assert.Equal(sent, range.From);
                int count = Math.Min(contents.Length - sent, Chunk);
                Assert.Equal(sent + count - 1, range.To);
                byte[] data = new byte[count];
                req.Content.ReadAsStream().ReadExactly(data);
                Assert.True(contents.AsSpan(sent, count).SequenceEqual(data));
                sent += count;
                Assert.Equal(sent == contents.Length ? 1 : 0, boundaries);
                return Accepted(sent == contents.Length ? [] : [sent + "-"]);
            }
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal(Target.ExpectedETag, req.Headers.IfMatch.Single().Tag);
            Assert.Equal(0, req.Content!.Headers.ContentLength);
            Assert.Equal(contents.Length, sent);
            Assert.Equal(2, metadata);
            commits++;
            return Metadata("\"new\"", length: contents.Length);
        }, publication: true);
        var written = await new InstallerTransfer(client, TimeProvider.System).ReplaceAsync(
            input, Wire.Digest(contents), contents.Length, () => gates++, () => boundaries++, default);
        Assert.Equal(Wire.Digest(contents), written.Sha256);
        Assert.Equal("\"new\"", written.ETag);
        Assert.Equal(1, boundaries);
        Assert.Equal(1, created);
        Assert.Equal(1, commits);
        Assert.Equal(4, metadata);
        Assert.Equal(1, downloaded);
        Assert.True(gates >= (multipart ? 5 : 4));
    }

    [Theory]
    [InlineData("local", 0)]
    [InlineData("oldTag", 0)]
    [InlineData("rejected", 0)]
    [InlineData("origin", 0)]
    [InlineData("expired", 0)]
    [InlineData("offset", 0)]
    [InlineData("premature", 0)]
    [InlineData("drift", 0)]
    [InlineData("canceled", 0)]
    [InlineData("finalPutCanceled", 0)]
    [InlineData("commitCanceled", 1)]
    [InlineData("downloadCanceled", 1)]
    [InlineData("canceledAfterCommit", 1)]
    [InlineData("lateReadback", 1)]
    [InlineData("commitUncertain", 1)]
    [InlineData("unmoved", 1)]
    [InlineData("renamed", 1)]
    [InlineData("wrongBytes", 1)]
    public async Task NoRetryRenameOrFallbackWritesOnAmbiguity(string fault, int expectedCommits)
    {
        using var input = new MemoryStream(setup, false);
        int commits = 0, creates = 0, calls = 0, meta = 0, puts = 0, boundaries = 0;
        bool late = false;
        using var client = Client(req =>
        {
            calls++;
            var url = req.RequestUri!;
            if (req.Method == HttpMethod.Get)
            {
                if (url.AbsolutePath == "/download")
                {
                    if (fault == "downloadCanceled") throw new OperationCanceledException();
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(
                        fault == "wrongBytes" ? new byte[setup.Length] : setup) };
                }
                if (url.AbsolutePath.EndsWith("/content")) return Redirect();
                meta++;
                if (fault == "lateReadback" && meta == 4) late = true;
                if (commits != 0) return Metadata("\"new\"", length: setup.Length);
                return fault == "oldTag" || (fault == "drift" && meta == 2) ? Metadata("\"other\"") : Metadata();
            }
            if (url.Host == "graph.microsoft.com")
            {
                creates++;
                return fault switch
                {
                    "rejected" => new(HttpStatusCode.PreconditionFailed),
                    "origin" => SessionInfo("https://wrong.example.org/transfer?opaque=test-only"),
                    "expired" => SessionInfo(expired: true),
                    _ => SessionInfo()
                };
            }
            Assert.Equal(Session, url.AbsoluteUri);
            if (req.Method == HttpMethod.Put)
            {
                puts++;
                if (fault == "finalPutCanceled") throw new OperationCanceledException();
                return fault switch
                {
                    "premature" => new(HttpStatusCode.Created),
                    "offset" => Accepted(["1-"]),
                    _ => Accepted([])
                };
            }
            Assert.Equal(HttpMethod.Post, req.Method);
            commits++;
            if (fault == "commitCanceled") throw new OperationCanceledException();
            return fault switch
            {
                "commitUncertain" => new(HttpStatusCode.GatewayTimeout),
                "unmoved" => Metadata(length: setup.Length),
                "renamed" => Metadata("\"new\"", name: "Setup 2.exe", length: setup.Length),
                _ => Metadata("\"new\"", length: setup.Length)
            };
        }, publication: true);
        var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
            new InstallerTransfer(client, TimeProvider.System).ReplaceAsync(input,
                fault == "local" ? Wire.Digest(Old) : Wire.Digest(setup), setup.Length,
                () =>
                {
                    if ((fault == "canceled" && puts != 0) || (fault == "canceledAfterCommit" && commits > 0) || late)
                        throw new OperationCanceledException();
                }, () => boundaries++, default));
        Assert.True(failure is InvalidDataException or OperationCanceledException or PublicationUncertainException);
        Assert.Equal(puts, boundaries);
        Assert.Equal(boundaries > 0, failure is PublicationUncertainException);
        Assert.Equal(fault switch
        {
            "local" => 0,
            "oldTag" => 1,
            "origin" or "expired" or "rejected" => 2,
            "premature" or "offset" or "finalPutCanceled" or "canceled" => 3,
            "drift" => 4,
            "wrongBytes" or "downloadCanceled" => 8,
            "lateReadback" => 9,
            _ => 5
        }, calls);
        Assert.DoesNotContain("opaque", failure.ToString());
        Assert.Equal(expectedCommits, commits);
        Assert.InRange(creates, 0, 1);
        Assert.InRange(puts, 0, 1);
        if (fault == "local") Assert.Equal(0, calls);
        if (fault == "oldTag") Assert.Equal(0, creates);
        if (fault is "origin" or "expired" or "rejected") Assert.Equal(0, puts);
    }

    internal static HttpResponseMessage SessionInfo(string url = Session, bool expired = false) =>
        Json(new { uploadUrl = url, expirationDateTime = DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 30) });

    internal static HttpResponseMessage Accepted(string[] ranges) =>
        Json(new { expirationDateTime = DateTimeOffset.UtcNow.AddMinutes(30),
            nextExpectedRanges = ranges }, HttpStatusCode.Accepted);
}
