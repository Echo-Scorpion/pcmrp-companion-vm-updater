using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Companion.Protocol;

public sealed record ArtifactPaths(string Installer, string Executable, string Backend);

public static class Artifacts
{
    public static FileStream Open(string path, long maximum)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        Practice.RequireLocal(file.DirectoryName ?? throw new InvalidDataException("Select a local file."));
        Wire.Require(file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint),
            "Expected a regular local file.");
        for (var parent = file.Directory; parent != null; parent = parent.Parent)
            Wire.Require(!parent.Attributes.HasFlag(FileAttributes.ReparsePoint), "Linked folders are not supported.");
        var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 131072);
        if (stream.Length > 0 && stream.Length <= maximum) return stream;
        stream.Dispose();
        throw new InvalidDataException("File size outside limits.");
    }

    public static byte[] Read(string path, int maximum = 262144)
    {
        using var data = Open(path, maximum);
        var bytes = new byte[data.Length];
        data.ReadExactly(bytes);
        return bytes;
    }

    public static int Verify(Release release, ArtifactPaths paths, string reviewedManifest) =>
        VerifyPair(release, paths, reviewedManifest).Files.Count;

    internal static ServiceInventory VerifyPair(Release release, ArtifactPaths paths, string reviewedManifest)
    {
        using var setup = Open(paths.Installer, Release.InstallerLimit);
        using var exe = Open(paths.Executable, Release.InstallerLimit);
        Wire.Require(setup.Length == release.InstallerBytes && Wire.Digest(setup) == release.InstallerSha256,
            "Installer differs from the signed release.");
        Wire.Require(Wire.Digest(exe) == release.ExecutableSha256, "Desktop executable differs.");
        return VerifyArchive(release, paths.Backend, reviewedManifest);
    }

    internal static ServiceInventory VerifyArchive(Release release, string path, string reviewedManifest)
    {
        Wire.Require(Wire.Hash(reviewedManifest) && release.BackendManifestSha256 == reviewedManifest,
            "Release differs from the independently reviewed manifest.");
        using var backend = Open(path, 4L << 30);
        Wire.Require(Wire.Digest(backend) == release.BackendSha256, "Backend archive differs.");
        backend.Position = 0;
        return Inventory(backend, reviewedManifest);
    }

    private static bool Allowed(string? name) =>
        name is { Length: > 0 and <= 1024 } &&
        !name.Any(c => char.IsControl(c) || "\\:*?\"<>|".Contains(c)) &&
        name.Split('/').All(p => p.Length is > 0 and <= 255 && !p.EndsWith('.') && !p.EndsWith(' ')
            && !Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    public static int Members(Stream stream, string expected) => Inventory(stream, expected).Files.Count;

    private static ServiceInventory Inventory(Stream stream, string expected)
    {
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            Wire.Require(zip.Entries.Count is >= 2 and <= 25001, "Unexpected archive member count.");
            var index = zip.GetEntry("payload-manifest.json") ?? throw new InvalidDataException("Manifest missing.");
            Wire.Require(index.Length is > 0 and <= 16777216, "Manifest size outside limits.");
            using var content = index.Open();
            var bytes = new byte[index.Length];
            content.ReadExactly(bytes);
            Wire.Require(content.ReadByte() == -1 && Wire.Digest(bytes) == expected, "Manifest changed.");
            var start = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(start),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
            var files = document.RootElement.GetProperty("files");
            Wire.Require(zip.Entries.Count == files.GetArrayLength() + 1, "Unexpected archive membership.");
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long remaining = 8L << 30;
            foreach (var file in files.EnumerateArray())
            {
                var name = file.GetProperty("path").GetString();
                var hash = file.GetProperty("sha256").GetString();
                var size = file.GetProperty("bytes").GetInt64();
                Wire.Require(Allowed(name) && names.Add(name!) && Wire.Hash(hash), "Invalid or duplicate backend member.");
                var part = zip.GetEntry("payload/" + name) ?? throw new InvalidDataException("Backend member missing.");
                Wire.Require(size >= 0 && size <= remaining && part.Length == size
                    && ((part.ExternalAttributes >> 16) & 0xF000) != 0xA000, "Invalid backend member.");
                remaining -= size;
                using var entry = part.Open();
                Wire.Require(Wire.Digest(entry) == hash, "Backend member hash differs.");
                hashes.Add(name!, hash!);
            }
            string? Pin(string key) =>
                document.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                    && Wire.Hash(v.GetString()) ? v.GetString() : null;
            return new ServiceInventory(hashes, Pin("runtimeLockSha256"), Pin("buildLockSha256"));
        }
        catch (Exception e) when (e is KeyNotFoundException or JsonException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid backend manifest.", e);
        }
    }
}
