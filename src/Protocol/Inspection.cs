namespace Companion.Protocol;

// Paths are local operator input only. Never deserialize an incoming job as this type.
public sealed record ReviewInput(string Candidate, string Baseline, ArtifactPaths Artifacts,
    string PublisherSha256, string ReviewedManifestSha256)
{
    public static ReviewInput Load(string path)
    {
        var profile = Wire.Read<ReviewInput>(Protocol.Artifacts.Read(path));
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string Resolve(string value)
        {
            var file = Path.GetFullPath(value, directory);
            Wire.Require(!file.StartsWith(@"\\", StringComparison.Ordinal)
                && !file.StartsWith("//", StringComparison.Ordinal), "Select local offline copies.");
            return file;
        }
        var a = profile.Artifacts;
        return profile with
        {
            Candidate = Resolve(profile.Candidate), Baseline = Resolve(profile.Baseline),
            Artifacts = new(Resolve(a.Installer), Resolve(a.Executable), Resolve(a.Backend))
        };
    }

    public Inspection Inspect()
    {
        var before = Protocol.Artifacts.Read(Baseline, 65536);
        var after = Protocol.Artifacts.Read(Candidate, 65536);
        var stable = Release.Read(before, PublisherSha256, "stable");
        var trial = Release.Read(after, PublisherSha256, "candidate");
        var changed = trial.ChangesService(stable);
        var count = Protocol.Artifacts.Verify(trial, Artifacts, ReviewedManifestSha256);
        return new Inspection(stable.Version, trial.Version, Wire.Digest(before), Wire.Digest(after),
            changed, count, trial);
    }
}

public sealed record Inspection(string StableVersion, string Version, string StableRecordSha256,
    string CandidateRecordSha256, bool ServiceChanged, int BackendMembers, Release Candidate)
{
    public string Scope => "Offline file verification";
    public bool DeploymentAuthorized => false;
    public string Next => ServiceChanged
        ? "Review service changes and prove upgrade, both signed desktop logins and recovery."
        : "Verify installed service identity, both signed desktops and recovery.";
}
