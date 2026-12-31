using System.Text;
using Companion.Protocol;

namespace Companion.Updater;

// This adapter owns a single isolated exercise. It never starts the files it reads.
internal sealed class PracticeTarget
{
    private readonly string root;
    private readonly string target;
    private readonly string backup;
    internal string Inbox { get; }
    internal string ReceiptPath => Path.Combine(root, "receipt.json");
    internal string TrustPath => Path.Combine(root, "trust.json");
    internal string ApprovalPath => Path.Combine(Inbox, "approval.p7m");
    internal bool Revoked => File.Exists(Path.Combine(root, "revoked"));

    internal PracticeTarget(string folder)
    {
        root = Path.GetFullPath(folder);
        target = Path.Combine(root, "target");
        backup = Path.Combine(root, "backup");
        Inbox = Path.Combine(root, "inbox");
        foreach (var dir in new[] { root, target, backup, Inbox }) Practice.RequireLocal(dir);
        Wire.Require(Directory.Exists(target) && Directory.Exists(Inbox)
            && Encoding.UTF8.GetString(Artifacts.Read(Path.Combine(root, ".practice"), 64)) == Practice.Marker,
            "Only an isolated practice folder is supported.");
    }

    internal FileStream Acquire()
    {
        var path = Path.Combine(root, ".lock");
        if (File.Exists(path))
            Wire.Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "Linked lock refused.");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static void AtomicWrite(string path, byte[] data)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Practice.RequireLocal(folder);
        var pending = Path.Combine(folder, ".pending-" + Guid.NewGuid().ToString("N"));
        using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(data);
            output.Flush(true);
        }
        File.Move(pending, path, true);
    }

    private static byte[] Read(string dir, string name) => Artifacts.Read(Path.Combine(dir, name), 4 << 20);
    private static string Hash(string dir, string name) => Wire.Digest(Read(dir, name));
    private static void Copy(string from, string to, string name, string expected, string? output = null)
    {
        var bytes = Read(from, name);
        Wire.Require(Wire.Digest(bytes) == expected, "Source changed: " + name);
        AtomicWrite(Path.Combine(to, output ?? name), bytes);
        Wire.Require(Hash(to, output ?? name) == expected, "Readback failed: " + name);
    }

    private static readonly string OldWork = Wire.Digest(Encoding.UTF8.GetBytes(Practice.OldWork));
    private static readonly string NewWork = Wire.Digest(Encoding.UTF8.GetBytes(Practice.NewWork));
    internal string CurrentFeed => Hash(target, "current.json");
    internal string CurrentService => Hash(target, "service.zip");
    internal string CurrentSetup => Hash(target, "setup.bin");
    internal string CurrentInstaller => Hash(target, "installer.bin");

    internal void RequirePriorFeed(Selection s)
    {
        Wire.Require(CurrentFeed == s.Approval.BaselineSha256 && CurrentSetup == s.Before.InstallerSha256
            && CurrentInstaller == s.Before.InstallerSha256 && Hash(target, "desktop.bin") == s.Before.ExecutableSha256,
            "Workstation baseline changed.");
    }

    internal void RequireBaseline(Selection s)
    {
        RequirePriorFeed(s);
        Wire.Require(CurrentService == s.Before.BackendSha256 && Hash(target, "work.txt") == OldWork,
            "Practice service or saved work differs from baseline.");
    }

    internal void Backup(Selection s)
    {
        RequireBaseline(s);
        Wire.Require(!Directory.Exists(backup), "Unexpected prior backup.");
        Directory.CreateDirectory(backup);
        Copy(target, backup, "service.zip", s.Before.BackendSha256);
        Copy(target, backup, "work.txt", OldWork);
        Copy(target, backup, "current.json", s.Approval.BaselineSha256);
        RequireBackup(s);
    }

    internal void RequireBackup(Selection s)
    {
        Wire.Require(Hash(backup, "service.zip") == s.Before.BackendSha256
            && Hash(backup, "work.txt") == OldWork && Hash(backup, "current.json") == s.Approval.BaselineSha256,
            "Recovery copy failed verification.");
    }

    internal void Apply(Selection s)
    {
        RequireBackup(s);
        RequireBaseline(s);
        if (s.After.ChangesService(s.Before)) Copy(Inbox, target, "service.zip", s.After.BackendSha256);
    }

    internal void Probe(Selection s)
    {
        RequirePriorFeed(s);
        RequireBackup(s);
        Wire.Require(CurrentService == s.After.BackendSha256
            && Hash(Inbox, "desktop.bin") == s.After.ExecutableSha256, "Practice client or service differs.");
        // Represent a later save. A real service adapter must prove actual sign-in and reopen.
        var work = Hash(target, "work.txt");
        Wire.Require(work == OldWork || work == NewWork, "Unrecognized saved revision.");
        if (work == OldWork) AtomicWrite(Path.Combine(target, "work.txt"), Encoding.UTF8.GetBytes(Practice.NewWork));
        Wire.Require(Hash(target, "work.txt") == NewWork, "Practice save did not reopen.");
    }

    internal void Recover(Selection s)
    {
        RequirePriorFeed(s);
        RequireBackup(s);
        var work = Hash(target, "work.txt");
        Wire.Require(work == OldWork || work == NewWork, "New work needs operator reconciliation.");
        var current = CurrentService;
        Wire.Require(current == s.After.BackendSha256 || current == s.Before.BackendSha256,
            "Unknown service state. Do not overwrite.");
        if (current != s.Before.BackendSha256) Copy(backup, target, "service.zip", s.Before.BackendSha256);
        Wire.Require(CurrentService == s.Before.BackendSha256 && Hash(target, "work.txt") == work,
            "Recovery not confirmed.");
    }

    internal byte[] RequirePublishable(Selection s, Trust trust)
    {
        RequirePriorFeed(s);
        RequireBackup(s);
        Wire.Require(CurrentService == s.After.BackendSha256 && Hash(target, "work.txt") == NewWork,
            "Service drift before publication.");
        var stable = Read(Inbox, "stable.json");
        s.After.RequirePromotion(Release.Read(stable, trust.PublisherSha256, "stable"));
        return stable;
    }

    internal void Publish(Selection s, Trust trust, Action<string>? checkpoint)
    {
        var stable = RequirePublishable(s, trust);
        Copy(Inbox, target, "installer.bin", s.After.InstallerSha256);
        checkpoint?.Invoke("InstallerWritten");
        Wire.Require(CurrentFeed == s.Approval.BaselineSha256 && CurrentService == s.After.BackendSha256
            && CurrentInstaller == s.After.InstallerSha256 && !Revoked, "Target drift while publishing.");
        AtomicWrite(Path.Combine(target, "current.json"), stable);
    }

    internal void VerifyFeed(Selection s, Trust trust)
    {
        var stable = Read(target, "current.json");
        s.After.RequirePromotion(Release.Read(stable, trust.PublisherSha256, "stable"));
        Wire.Require(CurrentInstaller == s.After.InstallerSha256 && CurrentService == s.After.BackendSha256,
            "Feed, download or service readback failed.");
    }

    internal void Synchronize(Selection s)
    {
        Wire.Require(CurrentSetup == s.Before.InstallerSha256, "Shared setup changed unexpectedly.");
        Copy(target, target, "installer.bin", s.After.InstallerSha256, "setup.bin");
    }

    internal void Workstation(Selection s)
    {
        Wire.Require(CurrentSetup == s.After.InstallerSha256
            && Hash(target, "desktop.bin") == s.Before.ExecutableSha256, "Workstation baseline differs.");
        Copy(Inbox, target, "desktop.bin", s.After.ExecutableSha256);
    }

    internal void VerifyDelivery(Selection s, Trust trust)
    {
        VerifyFeed(s, trust);
        Wire.Require(CurrentSetup == s.After.InstallerSha256
            && Hash(target, "desktop.bin") == s.After.ExecutableSha256 && Hash(target, "work.txt") == NewWork,
            "Workstation or saved-work readback failed.");
    }
}
