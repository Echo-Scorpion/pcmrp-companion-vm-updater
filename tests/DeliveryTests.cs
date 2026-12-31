using System.Net;
using Companion.Delivery;
using Companion.Protocol;

public sealed class DeliveryTests
{
    internal static readonly byte[] Old = "original installer"u8.ToArray();
    internal static readonly SetupTarget Target = new(Guid.NewGuid(), Guid.NewGuid(), new string('C', 64),
        "example.sharepoint.com", "b!Example", "folder", "item", "\"old\"", Wire.Digest(Old), Old.Length);
    private sealed class Service(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(request.RequestUri!.Host == "graph.microsoft.com" ? "fictional" : null,
                request.Headers.Authorization?.Parameter);
            return Task.FromResult(respond(request));
        }
    }

    internal static SetupClient Client(Func<HttpRequestMessage, HttpResponseMessage> send, SetupTarget? target = null,
        bool publication = false) =>
        new(target ?? Target, new HttpClient(new Service(send)), _ => Task.FromResult("fictional"), publication);

    internal static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new ByteArrayContent(Wire.Write(value)) };

    internal static HttpResponseMessage Metadata(string tag = "\"old\"", string folder = "folder",
        string name = "Setup.exe", long? length = null, string host = "example.sharepoint.com") =>
        Json(new { id = "item", name, size = length ?? Old.Length, eTag = tag, file = new { },
            parentReference = new { id = folder, driveId = "b!Example" },
            webUrl = "https://" + host + "/Documents/Setup.exe" });

    internal static HttpResponseMessage Redirect(string host = "example.sharepoint.com") =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://" + host + "/download") } };

    [Fact]
    public async Task ReaderRefusesUploadMethodsBeforeSending()
    {
        int count = 0;
        using var c = Client(_ => { count++; return new(HttpStatusCode.OK); });
        using var graph = new HttpRequestMessage(HttpMethod.Post, c.Item + "/createUploadSession");
        using var transfer = new HttpRequestMessage(HttpMethod.Put, "https://example.sharepoint.com/transfer");
        await Assert.ThrowsAsync<InvalidDataException>(() => c.GraphAsync(graph, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => c.TransferAsync(transfer, default));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ReadbackChecksIdFolderVersionBytesAndHashWithoutForwardingBearer()
    {
        int calls = 0;
        using var client = Client(r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            calls++;
            return calls switch
            {
                1 or 4 => Metadata(),
                2 => Redirect(),
                3 => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Old) },
                _ => throw new InvalidOperationException()
            };
        });
        var receipt = await client.CheckAsync(default);
        Assert.Equal(4, calls);
        Assert.Equal(Target.PreviousSetupSha256, receipt.Sha256);
        Assert.Equal(Target.ExpectedETag, receipt.ETag);
        Assert.Equal(Old.Length, receipt.Bytes);
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("tag")]
    [InlineData("wrongName")]
    [InlineData("host")]
    [InlineData("redirect")]
    [InlineData("corrupt")]
    [InlineData("short")]
    [InlineData("concurrent")]
    public async Task UntrustedOrChangedDistributionFailsClosed(string fault)
    {
        int calls = 0;
        using var client = Client(r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            return ++calls switch
            {
                1 => fault switch {
                    "moved" => Metadata(folder: "other"), "tag" => Metadata("\"new\""),
                    "wrongName" => Metadata(name: "Other.exe"), "host" => Metadata(host: "other.sharepoint.com"),
                    _ => Metadata() },
                2 => fault == "redirect" ? Redirect("outside.example") : Redirect(),
                3 => new(HttpStatusCode.OK) { Content = new ByteArrayContent(fault switch
                    { "short" => Old[1..], "corrupt" => new byte[Old.Length], _ => Old }) },
                _ => Metadata("\"changed\"")
            };
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckAsync(default));
        if (fault == "redirect") Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task RefusalNeverChangesPermissionsOrDisclosesTheResponse(HttpStatusCode status)
    {
        int calls = 0;
        using var client = Client(r =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, r.Method);
            return Json(new { error = "private response" }, status);
        });
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckAsync(default));
        Assert.Equal(1, calls);
        Assert.DoesNotContain("private response", e.Message);
        Assert.Contains(((int)status).ToString(), e.Message);
    }

    [Fact]
    public void BadPolicyFailsBeforeAnyAuthentication()
    {
        foreach (var target in new[] {
            Target with { TenantId = Guid.Empty }, Target with { ClientId = Guid.Empty },
            Target with { ExpectedETag = "*" }, Target with { ItemId = ".." }, Target with { DriveId = "x/../y" },
            Target with { SiteHost = "example.sharepoint.com.evil.org" }, Target with { FolderId = Target.ItemId },
            Target with { ExpectedETag = "\"unsafe\r\nx: 1\"" }, Target with { PreviousSetupBytes = 0 },
            Target with { SiteHost = "user@other.sharepoint.com" }, Target with { ItemId = "item?path=1" }
        }) Assert.Throws<InvalidDataException>(target.Check);
    }
}
