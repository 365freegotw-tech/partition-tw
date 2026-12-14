using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using PartitionTW.Core;

namespace PartitionTW.Windows.Tests;

// Runs against real NTFS under %ProgramData%. Requires an elevated (administrator) process,
// which is also how the application runs.
[SupportedOSPlatform("windows")]
public sealed class NtfsStateTests : IDisposable
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private readonly string parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionTW-NtfsTest-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(parent, "state");

    public NtfsStateTests()
    {
        Assert.True(OperatingSystem.IsWindows(), "These tests require Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        Assert.True(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "Run these tests from an elevated prompt.");
        Directory.CreateDirectory(parent);
    }

    public void Dispose()
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(entry);
        try { Directory.Delete(parent, true); } catch (IOException) { }
    }

    private SecureStateDirectory Area(List<string>? notices = null) => new(new WindowsStateFileSystem(), Root, notices is null ? null : notices.Add);

    private static void AssertAdminOnly(FileSystemSecurity security, bool directory)
    {
        Assert.Contains(security.GetOwner(typeof(SecurityIdentifier)), new IdentityReference[] { Administrators, LocalSystem });
        // Directories and the files created inside them both carry a protected DACL (D:P).
        Assert.True(security.AreAccessRulesProtected, directory ? "Inheritance must be disabled." : "File DACL must be protected.");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Assert.NotEmpty(rules);
        Assert.All(rules, rule => Assert.True(rule.AccessControlType == AccessControlType.Deny ||
            rule.IdentityReference.Equals(Administrators) || rule.IdentityReference.Equals(LocalSystem), rule.IdentityReference.Value));
    }

    [Fact] public void StateDirectoryAndFilesGrantOnlyAdministratorsAndSystem()
    {
        var area = Area();
        area.Write("pending-merge.json", "{}"u8);
        area.Child("move-0").Write("move-stage.bin", new byte[4096]);
        area.Append("operations.log", "line"u8);
        AssertAdminOnly(new DirectoryInfo(Root).GetAccessControl(), true);
        AssertAdminOnly(new DirectoryInfo(Path.Combine(Root, "move-0")).GetAccessControl(), true);
        foreach (var file in new[] { "pending-merge.json", Path.Combine("move-0", "move-stage.bin"), "operations.log" })
            AssertAdminOnly(new FileInfo(Path.Combine(Root, file)).GetAccessControl(), false);
        Assert.False(File.Exists(Path.Combine(Root, "pending-merge.json.new")));
        Assert.Equal("{}"u8.ToArray(), area.Read("pending-merge.json"));
        Assert.Null(StateAclPolicy.Check(new WindowsStateFileSystem().Inspect(Root)!, true));
        // Regression for the BY_HANDLE_FILE_INFORMATION layout: a fresh file has exactly one link,
        // and a second overwrite of the same file must succeed.
        var inspected = new WindowsStateFileSystem().Inspect(Path.Combine(Root, "pending-merge.json"))!;
        Assert.Equal(1u, inspected.LinkCount);
        Assert.StartsWith("O:BAG:SYD:P", inspected.Sddl, StringComparison.Ordinal);
        Assert.Null(StateAclPolicy.Check(inspected, false));
        area.Write("pending-merge.json", "{\"second\":true}"u8);
        Assert.Equal("{\"second\":true}"u8.ToArray(), area.Read("pending-merge.json"));
        area.Append("operations.log", "line2"u8);
        Assert.Equal(1u, new WindowsStateFileSystem().Inspect(Path.Combine(Root, "operations.log"))!.LinkCount);
    }

    [Fact] public void StateOverwriteAndDeleteRecoverWhenNtfsStopsDenyingDeleteSharing()
    {
        const string name = "move-journal.json";
        var path = Path.Combine(Root, name);
        var delays = new List<int>();
        FileStream? blocker = null;
        var fs = new WindowsStateFileSystem(delay =>
        {
            delays.Add(delay);
            Thread.Sleep(50);
            blocker?.Dispose();
        });
        var area = new SecureStateDirectory(fs, Root);
        area.Write(name, "{}"u8);

        // Omit FileShare.Delete so the first atomic replacement really fails on NTFS.
        using (blocker = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            area.Write(name, "{\"step\":1}"u8);
        Assert.Equal([10], delays);
        Assert.Equal("{\"step\":1}"u8.ToArray(), area.Read(name));
        Assert.False(File.Exists(path + ".new"));
        var inspected = fs.Inspect(path)!;
        Assert.Equal(1u, inspected.LinkCount);
        Assert.Null(StateAclPolicy.Check(inspected, false));
        AssertAdminOnly(new FileInfo(path).GetAccessControl(), false);

        delays.Clear();
        using (blocker = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            area.Delete(name);
        Assert.Equal([10], delays);
        Assert.Null(area.Read(name));
    }

    [Fact] public void DirectoryPreCreatedWithUserAccessIsMovedAsideAndRecreated()
    {
        Directory.CreateDirectory(Root);
        var security = new DirectoryInfo(Root).GetAccessControl();
        security.AddAccessRule(new(Users, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Root).SetAccessControl(security);
        File.WriteAllText(Path.Combine(Root, "pending-merge.json"), "{\"planted\":true}");
        var notices = new List<string>();
        Assert.Null(Area(notices).Read("pending-merge.json"));
        Assert.Single(notices);
        Assert.Single(Directory.GetDirectories(parent, "state.untrusted-*"));
        AssertAdminOnly(new DirectoryInfo(Root).GetAccessControl(), true);
    }

    [Fact] public void SymbolicLinkAndJunctionRootsAreNeverFollowed()
    {
        var target = Path.Combine(parent, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "pending-merge.json"), "{\"planted\":true}");
        Directory.CreateSymbolicLink(Root, target);
        Assert.Null(Area([]).Read("pending-merge.json"));
        Assert.False(new DirectoryInfo(Root).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.True(File.Exists(Path.Combine(target, "pending-merge.json")));

        var second = Path.Combine(parent, "junction-state");
        Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", "mklink", "/J", second, target);
        Assert.True(new DirectoryInfo(second).Attributes.HasFlag(FileAttributes.ReparsePoint));
        var area = new SecureStateDirectory(new WindowsStateFileSystem(), second, _ => { });
        Assert.Null(area.Read("pending-merge.json"));
        Assert.False(new DirectoryInfo(second).Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    [Fact] public void FileSymbolicLinksAndHardLinksInsideTheStateAreaAreRejected()
    {
        var area = Area();
        area.EnsureReady();
        var outside = Path.Combine(parent, "outside.json");
        File.WriteAllText(outside, "{}");
        File.CreateSymbolicLink(Path.Combine(Root, "pending-create.json"), outside);
        Assert.Throws<StateSecurityException>(() => area.Read("pending-create.json"));
        Assert.Throws<StateSecurityException>(() => area.Write("pending-create.json", "{}"u8));
        Assert.True(CreateHardLinkW(Path.Combine(Root, "pending-recovery.json"), outside, IntPtr.Zero));
        Assert.Throws<StateSecurityException>(() => area.Read("pending-recovery.json"));
    }

    [Fact] public void InterruptedMoveResumesFromProtectedStage()
    {
        var area = Area().Child("move-0");
        var image = Path.Combine(parent, "disk.bin");
        var original = new byte[6 * (int)PartitionRules.MiB];
        Random.Shared.NextBytes(original);
        File.WriteAllBytes(image, original);
        var engine = new MoveEngine(area);
        using (var disk = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<OperationCanceledException>(() => engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 3 * PartitionRules.MiB, (int)PartitionRules.MiB,
                (done, _) => { if (done >= PartitionRules.MiB) throw new OperationCanceledException(); }));
        AssertAdminOnly(new FileInfo(Path.Combine(Root, "move-0", "move-journal.json")).GetAccessControl(), false);
        using (var disk = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            engine.CopyRight(disk, "disk-1", PartitionRules.MiB, 2 * PartitionRules.MiB, 3 * PartitionRules.MiB, (int)PartitionRules.MiB);
        engine.Clear();
        Assert.Equal(original.AsSpan((int)PartitionRules.MiB, 3 * (int)PartitionRules.MiB).ToArray(), File.ReadAllBytes(image).AsSpan(2 * (int)PartitionRules.MiB, 3 * (int)PartitionRules.MiB).ToArray());
        Assert.Empty(Directory.GetFiles(Path.Combine(Root, "move-0")));
    }

    [Fact] public void PowerShellResolvesFromTheRealSystemDirectory()
    {
        Assert.True(File.Exists(SystemTools.PowerShell(Environment.SystemDirectory)));
        Assert.True(Directory.Exists(SystemTools.PowerShellModules(Environment.SystemDirectory)));
        Assert.True(Directory.Exists(Path.Combine(SystemTools.PowerShellModules(Environment.SystemDirectory), "Storage")));
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
