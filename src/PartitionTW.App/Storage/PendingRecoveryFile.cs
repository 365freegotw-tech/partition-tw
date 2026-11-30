using System.IO;
using System.Text.Json;
using PartitionTW.Core;

namespace PartitionTW.App.Storage;

public sealed class PendingRecoveryFile : IPendingRecoveryStore
{
    private readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PartitionTW", "pending-recovery.json");
    public PendingRecovery? Load() => File.Exists(path) ? StorageJson.Deserialize<PendingRecovery>(File.ReadAllText(path)) : null;
    public void Save(PendingRecovery pending)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(pending, StorageJson.Options));
        File.Move(temporary, path, true);
    }
    public void Clear() { if (File.Exists(path)) File.Delete(path); }
}
