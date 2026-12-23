using System.Text;
using PartitionTW.Core;

namespace PartitionTW.Tests;

// 825-r4: operations-summary.log in the status folder was created with the administrator-only descriptor,
// so the standard-user app could not read it and verify-security.ps1 -CheckAcl failed.
public class StatusSummaryAclTests
{
    private const string AdminOnlyFile = "O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)";
    private const string UsersReadFile = "O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;BU)";

    private static (MemoryStateFileSystem Fs, SecureStateDirectory State, SecureStateDirectory Status) Areas()
    {
        var fs = new MemoryStateFileSystem();
        return (fs, new SecureStateDirectory(fs, TestState.Root()), new SecureStateDirectory(fs, TestState.Root(), policy: StatePolicy.Status));
    }

    [Fact] public void DescriptorConstantsAreExactlyTheExpectedSddl()
    {
        Assert.Equal(AdminOnlyFile, StateAclPolicy.ProtectedFileSddl);
        Assert.Equal(UsersReadFile, StatusAcl.FileSddl);
        Assert.Equal(AdminOnlyFile, StatePolicy.Protected.FileSddl);
        Assert.Equal(UsersReadFile, StatePolicy.Status.FileSddl);
        Assert.True(StatePolicy.Status.UsersRead);
        Assert.False(StatePolicy.Protected.UsersRead);
    }

    [Fact] public void StatusSummaryLogIsCreatedWithUsersReadAndStateLogStaysAdminOnly()
    {
        var (fs, state, status) = Areas();
        status.Append(StatusBeacon.SummaryFileName, "Execute: done\n"u8);
        state.Append("operations.log", "MERGE start\n"u8);
        Assert.Equal(UsersReadFile, fs.Inspect(status.PathOf(StatusBeacon.SummaryFileName))!.Sddl);
        Assert.Equal(AdminOnlyFile, fs.Inspect(state.PathOf("operations.log"))!.Sddl);

        // Appending again keeps the same descriptor and content order.
        status.Append(StatusBeacon.SummaryFileName, "Resume: done\n"u8);
        state.Append("operations.log", "MERGE done\n"u8);
        Assert.Equal(UsersReadFile, fs.Inspect(status.PathOf(StatusBeacon.SummaryFileName))!.Sddl);
        Assert.Equal(AdminOnlyFile, fs.Inspect(state.PathOf("operations.log"))!.Sddl);
        Assert.Equal("Execute: done\nResume: done\n", Encoding.UTF8.GetString(status.Read(StatusBeacon.SummaryFileName)!));
        Assert.Equal("MERGE start\nMERGE done\n", Encoding.UTF8.GetString(state.Read("operations.log")!));
        Assert.Null(StateAclPolicy.CheckStatus(fs.Inspect(status.PathOf(StatusBeacon.SummaryFileName))!, false));
        Assert.Null(StateAclPolicy.Check(fs.Inspect(state.PathOf("operations.log"))!, false));
        // The protected state rule must never accept the status descriptor.
        Assert.NotNull(StateAclPolicy.Check(fs.Inspect(status.PathOf(StatusBeacon.SummaryFileName))!, false));
    }

    [Fact] public void AppendPassesTheAreaFileDescriptorToTheFileSystem()
    {
        var recorder = new RecordingFileSystem();
        new SecureStateDirectory(recorder, TestState.Root(), policy: StatePolicy.Status).Append(StatusBeacon.SummaryFileName, "x"u8);
        new SecureStateDirectory(recorder, TestState.Root()).Append("operations.log", "y"u8);
        Assert.Equal([UsersReadFile, AdminOnlyFile], recorder.AppendDescriptors);
    }

    [Fact] public void AdminOnlySummaryLogFromAnEarlierBuildIsReplacedOnceWithUsersRead()
    {
        var (fs, _, status) = Areas();
        status.EnsureReady();
        var path = status.PathOf(StatusBeacon.SummaryFileName);
        fs.Put(path, AdminOnlyFile, "old line\n"u8.ToArray());
        status.Append(StatusBeacon.SummaryFileName, "new line\n"u8);
        Assert.Equal(UsersReadFile, fs.Inspect(path)!.Sddl);
        Assert.Equal("old line\nnew line\n", Encoding.UTF8.GetString(status.Read(StatusBeacon.SummaryFileName)!));
        Assert.Contains("write " + path, fs.Operations);
        // Later appends use the normal in-place path.
        var writes = fs.Operations.Count(x => x == "write " + path);
        status.Append(StatusBeacon.SummaryFileName, "third\n"u8);
        Assert.Equal(writes, fs.Operations.Count(x => x == "write " + path));
        Assert.Equal("old line\nnew line\nthird\n", Encoding.UTF8.GetString(status.Read(StatusBeacon.SummaryFileName)!));
    }

    [Fact] public void AdminOnlyStateLogIsNeverWidened()
    {
        var (fs, state, _) = Areas();
        state.EnsureReady();
        var path = state.PathOf("operations.log");
        fs.Put(path, AdminOnlyFile, "old\n"u8.ToArray());
        state.Append("operations.log", "new\n"u8);
        Assert.Equal(AdminOnlyFile, fs.Inspect(path)!.Sddl);
        Assert.DoesNotContain("write " + path, fs.Operations);
    }

    [Theory]
    [InlineData("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FW;;;BU)")]          // Users can write
    [InlineData("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;WD)")]          // Everyone
    [InlineData("O:S-1-5-21-1-2-3-1001G:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)")]      // user-owned
    public void UnsafeExistingSummaryLogIsRejectedNotRewritten(string sddl)
    {
        var (fs, _, status) = Areas();
        status.EnsureReady();
        var path = status.PathOf(StatusBeacon.SummaryFileName);
        fs.Put(path, sddl, "planted"u8.ToArray());
        Assert.Throws<StateSecurityException>(() => status.Append(StatusBeacon.SummaryFileName, "x"u8));
        Assert.Equal(sddl, fs.Inspect(path)!.Sddl);
        Assert.Equal("planted", Encoding.UTF8.GetString(fs.Find(path)!.Data));
    }

    [Fact] public void UsersReadDetection()
    {
        Assert.True(StateAclPolicy.GrantsUsersRead(UsersReadFile));
        Assert.True(StateAclPolicy.GrantsUsersRead("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;S-1-5-32-545)"));
        Assert.False(StateAclPolicy.GrantsUsersRead(AdminOnlyFile));
        Assert.False(StateAclPolicy.GrantsUsersRead("O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)(D;;FR;;;BU)"));
        Assert.False(StateAclPolicy.GrantsUsersRead(""));
    }

    private sealed class RecordingFileSystem : IStateFileSystem
    {
        private readonly MemoryStateFileSystem inner = new();
        public readonly List<string> AppendDescriptors = [];
        public StateObject? Inspect(string path) => inner.Inspect(path);
        public void CreateDirectory(string path, string sddl) => inner.CreateDirectory(path, sddl);
        public byte[]? ReadFile(string path, Func<StateObject, string?> verify) => inner.ReadFile(path, verify);
        public void WriteFileAtomic(string path, ReadOnlySpan<byte> data, string? fileSddl = null) => inner.WriteFileAtomic(path, data, fileSddl);
        public void AppendFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify, string fileSddl)
        {
            AppendDescriptors.Add(fileSddl);
            inner.AppendFile(path, data, verify, fileSddl);
        }
        public void DeleteFile(string path, Func<StateObject, string?>? verify = null) => inner.DeleteFile(path, verify);
        public void Rename(string from, string to) => inner.Rename(from, to);
        public void OverwriteFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify, string fileSddl) => inner.OverwriteFile(path, data, verify, fileSddl);
        public void ZeroAndDeleteFile(string path, Func<StateObject, string?> verify) => inner.ZeroAndDeleteFile(path, verify);
        public bool DeleteEmptyDirectory(string path, Func<StateObject, string?> verify) => inner.DeleteEmptyDirectory(path, verify);
    }
}
