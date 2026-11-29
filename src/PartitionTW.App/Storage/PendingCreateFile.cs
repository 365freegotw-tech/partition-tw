using System.IO;
using System.Text.Json;
using PartitionTW.Core;

namespace PartitionTW.App.Storage;

public sealed class PendingCreateFile : IPendingCreateStore
{
    private readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PartitionTW", "pending-create.json");
    public PendingCreate? Load() => File.Exists(path) ? StorageJson.Deserialize<PendingCreate>(File.ReadAllText(path)) : null;
    public void Save(PendingCreate pending)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(pending, StorageJson.Options));
        File.Move(temporary, path, true);
    }
    public void Clear() { if (File.Exists(path)) File.Delete(path); }
}
