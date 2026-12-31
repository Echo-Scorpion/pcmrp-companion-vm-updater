using Companion.Protocol;
using System.IO.Compression;

public sealed class ProtocolTests
{
    [Fact]
    public void PlainJsonIsNotASignedRelease()
    {
        var envelope = """{"version":"1.2.3","channel":"candidate"}"""u8.ToArray();
        Assert.Throws<InvalidDataException>(() => Release.Read(envelope, new string('A', 64), "candidate"));
    }

    [Fact]
    public void OfflineCheckRejectsLinkedParents()
    {
        var home = Directory.CreateTempSubdirectory("local-profile-");
        try
        {
            var target = home.CreateSubdirectory("actual");
            File.WriteAllText(Path.Combine(target.FullName, "profile.json"), "{}");
            var link = Path.Combine(home.FullName, "redirect");
            try { Directory.CreateSymbolicLink(link, target.FullName); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                // Windows without link creation rights still checks the offline path boundary directly.
                Assert.Throws<InvalidDataException>(() => Practice.RequireLocal(@"\\?\" + home.FullName));
                return;
            }
            Assert.Throws<InvalidDataException>(() => Artifacts.Read(Path.Combine(link, "profile.json")));
        }
        finally { home.Delete(true); }
    }

    [Theory]
    [InlineData("worker.dll", true)]
    [InlineData("../outside.dll", false)]
    [InlineData("worker.dll ", false)]
    [InlineData("service:run", false)]
    [InlineData("sub/CON.dll", false)]
    public void BackendVerifiesTheExactFileTableWithoutExtracting(string path, bool pass)
    {
        using var stream = new MemoryStream();
        byte[] payload = [7, 9, 33];
        var manifest = Wire.Write(new { files = new[] { new { path, bytes = 3, sha256 = Wire.Digest(payload) } } });
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            using (var s = zip.CreateEntry("payload-manifest.json").Open()) s.Write(manifest);
            using (var s = zip.CreateEntry("payload/" + path).Open()) s.Write(payload);
        }
        stream.Position = 0;
        if (pass) Assert.Equal(1, Artifacts.Members(stream, Wire.Digest(manifest)));
        else Assert.Throws<InvalidDataException>(() => Artifacts.Members(stream, Wire.Digest(manifest)));
    }
}
