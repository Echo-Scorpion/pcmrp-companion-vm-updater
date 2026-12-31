namespace Companion.Protocol;

public sealed record PreviousService(string Archive, string ReviewedManifestSha256);

public sealed record ServiceInventory(IReadOnlyDictionary<string, string> Files,
    string? RuntimeLockSha256, string? BuildLockSha256);

public sealed record ServiceComparison(int PreviousMembers, int Retained, int Added, int Replaced,
    int Removed, string RuntimeLock, string BuildLock)
{
    public bool NeedsDependencyReview => RuntimeLock != "Matches" || BuildLock != "Matches";

    private static string LockState(string? prior, string? next) =>
        !Wire.Hash(prior) || !Wire.Hash(next) || prior!.All(c => c == '0') || next!.All(c => c == '0')
            ? "Unknown" : prior == next ? "Matches" : "Changed";

    public static ServiceComparison Compare(ServiceInventory before, ServiceInventory after)
    {
        int retained = 0, added = 0, replaced = 0;
        foreach (var (path, hash) in after.Files)
        {
            if (!before.Files.TryGetValue(path, out var oldHash)) added++;
            else if (hash != oldHash) replaced++;
            else retained++;
        }
        return new(before.Files.Count, retained, added, replaced, before.Files.Count - retained - replaced,
            LockState(before.RuntimeLockSha256, after.RuntimeLockSha256),
            LockState(before.BuildLockSha256, after.BuildLockSha256));
    }
}
