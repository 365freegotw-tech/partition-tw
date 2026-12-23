using System.Collections.Concurrent;
using PartitionTW.Core;

namespace PartitionTW.Tests;

// In-memory model of the NTFS behaviour the state area relies on: security descriptors in SDDL,
// reparse-point flags, the protected descriptor given to new files, and atomic replacement.
public sealed class MemoryStateFileSystem : IStateFileSystem
{
    public const string InheritedFileSddl = "O:BAG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)";
    public sealed class Node
    {
        public bool IsDirectory;
        public bool IsReparsePoint;
        public string Sddl = InheritedFileSddl;
        public byte[] Data = [];
        public uint Links = 1;
    }
    public readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);
    public readonly List<string> Operations = [];
    public bool FailRename;
    public Func<string, byte[], byte[]>? ReadFilter;

    private static string Key(string path) => Path.TrimEndingDirectorySeparator(path);

    public StateObject? Inspect(string path) => Nodes.TryGetValue(Key(path), out var n) ? Describe(n) : null;
    private static StateObject Describe(Node n) => new(n.IsDirectory, n.IsReparsePoint, n.Sddl, n.Links);

    public void CreateDirectory(string path, string sddl)
    {
        if (Nodes.ContainsKey(Key(path))) throw new IOException("exists");
        Nodes[Key(path)] = new Node { IsDirectory = true, Sddl = sddl };
        Operations.Add("mkdir " + path);
    }

    public byte[]? ReadFile(string path, Func<StateObject, string?> verify)
    {
        if (!Nodes.TryGetValue(Key(path), out var n)) return null;
        if (verify(Describe(n)) is not null) return null;
        if (n.IsDirectory) throw new UnauthorizedAccessException();
        Operations.Add("read " + path);
        return ReadFilter is null ? n.Data.ToArray() : ReadFilter(path, n.Data.ToArray());
    }

    public void WriteFileAtomic(string path, ReadOnlySpan<byte> data, string? fileSddl = null)
    {
        Nodes[Key(path)] = new Node { Sddl = fileSddl ?? StateAclPolicy.ProtectedFileSddl, Data = data.ToArray() };
        Operations.Add("write " + path);
    }

    // In-place rewrite of one file object: the node instance is kept, only its bytes change.
    public void OverwriteFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify, string fileSddl)
    {
        if (!Nodes.TryGetValue(Key(path), out var n)) Nodes[Key(path)] = n = new Node { Sddl = fileSddl };
        if (verify(Describe(n)) is not null) return;
        n.Data = data.ToArray();
        Overwrites++;
        Operations.Add("overwrite " + path);
    }

    public void ZeroAndDeleteFile(string path, Func<StateObject, string?> verify)
    {
        if (!Nodes.TryGetValue(Key(path), out var n) || n.IsDirectory) return;
        if (verify(Describe(n)) is not null) return;
        Array.Clear(n.Data);
        Zeroed.Add((path, n.Data.ToArray()));
        Nodes.Remove(Key(path));
        Operations.Add("zero-delete " + path);
    }

    public bool DeleteEmptyDirectory(string path, Func<StateObject, string?> verify)
    {
        if (!Nodes.TryGetValue(Key(path), out var n)) return false;
        if (verify(Describe(n)) is not null) return false;
        var prefix = Key(path) + Path.DirectorySeparatorChar;
        if (Nodes.Keys.Any(x => x.StartsWith(prefix, StringComparison.Ordinal))) return false;
        Nodes.Remove(Key(path));
        Operations.Add("rmdir " + path);
        return true;
    }

    public int Overwrites;
    public readonly List<(string Path, byte[] Data)> Zeroed = [];
    public Node? Find(string path) => Nodes.GetValueOrDefault(Key(path));

    public void AppendFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify, string fileSddl)
    {
        if (!Nodes.TryGetValue(Key(path), out var n)) Nodes[Key(path)] = n = new Node { Sddl = fileSddl };
        if (verify(Describe(n)) is not null) return;
        n.Data = [.. n.Data, .. data.ToArray()];
    }

    public void DeleteFile(string path, Func<StateObject, string?>? verify = null)
    {
        if (!Nodes.TryGetValue(Key(path), out var n) || n.IsDirectory) return;
        if (verify?.Invoke(Describe(n)) is not null) return;
        Nodes.Remove(Key(path));
        Operations.Add("delete " + path);
    }

    public void Rename(string from, string to)
    {
        if (FailRename) throw new IOException("in use");
        var prefix = Key(from);
        foreach (var key in Nodes.Keys.Where(x => x == prefix || x.StartsWith(prefix + Path.DirectorySeparatorChar)).ToArray())
        {
            Nodes[Key(to) + key[prefix.Length..]] = Nodes[key];
            Nodes.Remove(key);
        }
        Operations.Add($"rename {from} -> {to}");
    }

    public Node Put(string path, string sddl, byte[]? data = null, bool directory = false, bool reparse = false) =>
        Nodes[Key(path)] = new Node { IsDirectory = directory, IsReparsePoint = reparse, Sddl = sddl, Data = data ?? [] };
}

public static class TestState
{
    private static readonly ConcurrentDictionary<string, SecureStateDirectory> Areas = new();
    public static string Root() => Path.Combine(Path.GetTempPath(), "ptw-state-" + Guid.NewGuid().ToString("N"));
    public static SecureStateDirectory Area() => new(new MemoryStateFileSystem(), Root());
    public static SecureStateDirectory For(string key) => Areas.GetOrAdd(key, _ => Area());
}
