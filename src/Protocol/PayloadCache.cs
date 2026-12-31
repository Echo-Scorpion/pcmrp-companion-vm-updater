namespace Companion.Protocol;

public sealed record CacheReport(string Version, string BaselineSha256, string CandidateSha256, string StableSha256,
    string SetupSha256, long TotalBytes, int ServiceMembers)
{
    public string Status => "PayloadsOnly";
    public bool DeploymentAuthorized => false;
    public bool SafeToDisconnect => false;
}

public static class PayloadCache
{
    public static IReadOnlyDictionary<string, long> Limits { get; } =
        new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["baseline.json"] = 65536, ["candidate.json"] = 65536, ["stable.json"] = 65536,
            ["installer.bin"] = Release.InstallerLimit, ["desktop.bin"] = Release.InstallerLimit,
            ["service.zip"] = 4L << 30, ["setup.bin"] = DeliverySeal.SetupLimit
        }.AsReadOnly();

    public static IEnumerable<(string Name, string Source, long Limit)> Sources(
        ReviewInput input, string stable, string setup)
    {
        foreach (var (name, limit) in Limits)
        {
            var path = name switch
            {
                "baseline.json" => input.Baseline,
                "candidate.json" => input.Candidate,
                "stable.json" => stable,
                "installer.bin" => input.Artifacts.Installer,
                "desktop.bin" => input.Artifacts.Executable,
                "service.zip" => input.Artifacts.Backend,
                "setup.bin" => setup,
                _ => throw new InvalidDataException("Unknown payload.")
            };
            yield return (name, path, limit);
        }
    }

    // The cache never includes an order, authorization, instruction file or recipient-controlled paths.
    public static CacheReport Verify(string directory, string publisher, string manifest, string baselineHash,
        string candidateHash, string stableHash, string setupHash)
    {
        var root = Path.GetFullPath(directory);
        Practice.RequireLocal(root);
        var expected = Limits;
        void CheckList()
        {
            var actual = Directory.EnumerateFileSystemEntries(root).Take(expected.Count + 1)
                .Select(Path.GetFileName).ToArray();
            Wire.Require(actual.Length == expected.Count && actual.All(n => n != null && expected.ContainsKey(n)),
                "Expected the seven payload files only.");
        }
        string FileAt(string file) => Path.Combine(root, file);
        CheckList();
        var files = new Dictionary<string, FileStream>();
        try
        {
            foreach (var entry in expected) files.Add(entry.Key, Artifacts.Open(FileAt(entry.Key), entry.Value));
            Release Record(string file, string pin, string channel)
            {
                var bytes = Artifacts.Read(FileAt(file), 65536);
                Wire.Require(Wire.Digest(bytes) == pin, "A selected release record changed.");
                return Release.Read(bytes, publisher, channel);
            }
            var before = Record("baseline.json", baselineHash, "stable");
            var trial = Record("candidate.json", candidateHash, "candidate");
            trial.ChangesService(before);
            trial.RequirePromotion(Record("stable.json", stableHash, "stable"));
            var members = Artifacts.Verify(trial, new ArtifactPaths(FileAt("installer.bin"),
                FileAt("desktop.bin"), FileAt("service.zip")), manifest);
            Wire.Require(Wire.Digest(files["setup.bin"]) == setupHash, "Unexpected shared setup.");
            CheckList();
            return new(trial.Version, baselineHash, candidateHash, stableHash, setupHash,
                files.Values.Sum(file => file.Length), members);
        }
        finally { foreach (var file in files.Values) file.Dispose(); }
    }
}
