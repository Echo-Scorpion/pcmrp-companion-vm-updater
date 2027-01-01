namespace Companion.Protocol;

// Paths are local operator input only. Never deserialize an incoming job as this type.
public sealed record ReviewInput(string Candidate, string Baseline, ArtifactPaths Artifacts,
    string PublisherSha256, string ReviewedManifestSha256, PreviousService? PreviousService = null)
{
    public static ReviewInput Load(string path) => Parse(path, Protocol.Artifacts.Read(path));

    public static Inspection InspectProfile(string path, Inspection? expected = null)
    {
        var initial = Protocol.Artifacts.Read(path);
        var selected = Parse(path, initial).Inspect();
        Wire.Require(Protocol.Artifacts.Read(path).SequenceEqual(initial), "Review profile changed during inspection.");
        Wire.Require(expected == null || (expected.CandidateRecordSha256 == selected.CandidateRecordSha256
            && expected.StableRecordSha256 == selected.StableRecordSha256),
            "Signed selection changed. Open the new profile explicitly.");
        return selected;
    }

    private static ReviewInput Parse(string path, byte[] input)
    {
        var profile = Wire.Read<ReviewInput>(input);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string Resolve(string value)
        {
            var file = Path.GetFullPath(value, directory);
            Practice.RequireLocal(Path.GetDirectoryName(file) ?? throw new InvalidDataException("Select a local file."));
            return file;
        }
        var a = profile.Artifacts;
        return profile with
        {
            Candidate = Resolve(profile.Candidate), Baseline = Resolve(profile.Baseline),
            Artifacts = new(Resolve(a.Installer), Resolve(a.Executable), Resolve(a.Backend)),
            PreviousService = profile.PreviousService is { } previous
                ? previous with { Archive = Resolve(previous.Archive) } : null
        };
    }

    public Inspection Inspect()
    {
        var before = Protocol.Artifacts.Read(Baseline, 65536);
        var after = Protocol.Artifacts.Read(Candidate, 65536);
        var stable = Release.Read(before, PublisherSha256, "stable");
        var trial = Release.Read(after, PublisherSha256, "candidate");
        var changed = trial.ChangesService(stable);
        var current = Protocol.Artifacts.VerifyPair(trial, Artifacts, ReviewedManifestSha256);
        var comparison = PreviousService is { } old
            ? ServiceComparison.Compare(Protocol.Artifacts.VerifyArchive(stable, old.Archive, old.ReviewedManifestSha256), current)
            : null;
        Wire.Require(Protocol.Artifacts.Read(Baseline, 65536).SequenceEqual(before)
            && Protocol.Artifacts.Read(Candidate, 65536).SequenceEqual(after),
            "Signed records changed during inspection.");
        return new Inspection(stable.Version, trial.Version, Wire.Digest(before), Wire.Digest(after),
            changed, current.Files.Count, trial, comparison) { DistinctBuilds = Evidence.DistinctBuilds(stable, trial) };
    }
}

public sealed record Inspection(string StableVersion, string Version, string StableRecordSha256,
    string CandidateRecordSha256, bool ServiceChanged, int BackendMembers, Release Candidate,
    ServiceComparison? Comparison = null)
{
    public string Scope => "Offline file verification";
    public bool DistinctBuilds { get; init; }
    public bool DeploymentAuthorized => false;
    public string Next => Comparison?.NeedsDependencyReview == true
        ? "Review dependency locks and prove a supported upgrade and recovery procedure."
        : ServiceChanged
            ? "Review service changes and prove upgrade, both signed desktop logins and recovery."
            : "Verify installed service identity, both signed desktops and recovery.";
}
