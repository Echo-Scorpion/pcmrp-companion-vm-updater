using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Companion.Protocol;

// Creates an isolated exercise with inert bytes. It has no option to load a real identity.
public static class Practice
{
    public const string Destination = "isolated-practice";
    public const string Marker = "Companion practice folder v1";
    public const string OldWork = "Saved BOM | revision 3";
    public const string NewWork = "Saved BOM | revision 4";

    public static string Create(string root, bool change)
    {
        root = Path.GetFullPath(root);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("Choose a new practice folder.");
        RequireLocal(root);
        Directory.CreateDirectory(root);
        Save(root, ".practice", Encoding.UTF8.GetBytes(Marker));
        var inbox = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        var now = DateTimeOffset.UtcNow;
        using var publisherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var operatorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var publisher = LabCertificate(publisherKey, "Fixture publisher", now);
        using var reviewer = LabCertificate(operatorKey, "Fixture operator", now);
        var trust = new Trust(Wire.Digest(publisher.RawData), Wire.Digest(reviewer.RawData), Destination);
        Save(root, "trust.json", Wire.Write(trust));

        var service = Package("service A"u8.ToArray());
        var next = change ? Package("service B"u8.ToArray()) : service;
        var oldSetup = "inert setup A"u8.ToArray();
        var setup = "inert setup B"u8.ToArray();
        var oldExe = "old client fixture"u8.ToArray();
        var exe = "new client fixture"u8.ToArray();

        var old = new Release(Release.Product, "stable", "1.0.0", oldSetup.Length,
            Wire.Digest(oldSetup), Wire.Digest(oldExe), Wire.Digest(service.Archive), service.Manifest);
        var trial = new Release(Release.Product, "candidate", "1.0.1", setup.Length,
            Wire.Digest(setup), Wire.Digest(exe), Wire.Digest(next.Archive), next.Manifest);
        byte[] Envelope(Release value) => Wire.Write(new { signedRelease = Sign(Wire.Write(value), publisher) });
        var before = Envelope(old);
        var candidate = Envelope(trial);
        Save(target, "current.json", before);
        Save(target, "setup.bin", oldSetup);
        Save(target, "installer.bin", oldSetup);
        Save(target, "desktop.bin", oldExe);
        Save(target, "service.zip", service.Archive);
        Save(target, "work.txt", Encoding.UTF8.GetBytes(OldWork));
        Save(inbox, "baseline.json", before);
        Save(inbox, "candidate.json", candidate);
        Save(inbox, "installer.bin", setup);
        Save(inbox, "desktop.bin", exe);
        Save(inbox, "service.zip", next.Archive);
        // Test-only channel envelope. The execution path still checks client results before publication.
        Save(inbox, "stable.json", Envelope(trial with { Channel = "stable" }));

        var operation = Guid.NewGuid();
        var receipts = Evidence.Required.ToDictionary(n => n, n =>
            Wire.Digest(Encoding.UTF8.GetBytes($"SIMULATED {operation:D} {n}")));
        string revision = new('a', 40);
        var evidence = Wire.Write(new Evidence(Approval.Practice, revision, revision, Wire.Digest(before),
            Wire.Digest(candidate), old.ExecutableSha256, trial.ExecutableSha256, next.Manifest,
            change ? "reviewed" : "unchanged", now, receipts));
        Save(inbox, "evidence.json", evidence);
        var request = new Approval(Approval.Practice, operation, Destination, "Practice operator",
            Wire.Digest(before), Wire.Digest(candidate), Wire.Digest(evidence), now, now.AddHours(2), 30, 30);
        // The approval is the last file. Partial transfers must remain ineligible.
        Save(inbox, "approval.p7m", Sign(Wire.Write(request), reviewer));
        return root;
    }

    public static void RequireLocal(string root)
    {
        var full = Path.GetFullPath(root);
        Wire.Require(!full.StartsWith(@"\\", StringComparison.Ordinal) && !full.StartsWith("//", StringComparison.Ordinal),
            "Practice requires a local folder.");
        if (OperatingSystem.IsWindows())
            Wire.Require(new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Fixed,
                "Use a fixed local drive.");
        for (var d = new DirectoryInfo(full); d != null; d = d.Parent)
            Wire.Require(!d.Exists || !d.Attributes.HasFlag(FileAttributes.ReparsePoint), "Unexpected linked folder.");
    }

    private static void Save(string folder, string name, byte[] bytes)
    {
        using var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write);
        file.Write(bytes);
        file.Flush(true);
    }

    private static (byte[] Archive, string Manifest) Package(byte[] payload)
    {
        using var buffer = new MemoryStream();
        var file = new { path = "worker.bin", bytes = payload.Length, sha256 = Wire.Digest(payload) };
        var manifest = Wire.Write(new { files = new[] { file } });
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var item = zip.CreateEntry("payload-manifest.json").Open()) item.Write(manifest);
            using (var item = zip.CreateEntry("payload/worker.bin").Open()) item.Write(payload);
        }
        return (buffer.ToArray(), Wire.Digest(manifest));
    }

    private static X509Certificate2 LabCertificate(ECDsa key, string name, DateTimeOffset now) =>
        new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(now.AddMinutes(-2), now.AddHours(3));

    private static byte[] Sign(byte[] bytes, X509Certificate2 cert)
    {
        var signed = new SignedCms(new ContentInfo(bytes));
        signed.ComputeSignature(new CmsSigner(cert)
        {
            IncludeOption = X509IncludeOption.EndCertOnly,
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1")
        }, silent: true);
        return signed.Encode();
    }
}
