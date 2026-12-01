using System.IO;
using System.Text.Json;
using PartitionTW.Core;

namespace PartitionTW.App.Storage;

public sealed class PendingMergeFile : IPendingMergeStore
{
    public static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionTW", "merge");
    private static string PathName => Path.Combine(DirectoryPath, "pending-merge.json");
    public PendingMerge? Load() => File.Exists(PathName) ? StorageJson.Deserialize<PendingMerge>(File.ReadAllText(PathName)) : null;
    public void Save(PendingMerge pending)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temp = PathName + ".new";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, pending, StorageJson.Options);
            stream.Flush(true);
        }
        File.Move(temp, PathName, true);
    }
    public void Clear() => File.Delete(PathName);
}
