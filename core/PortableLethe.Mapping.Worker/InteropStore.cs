using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PortableLethe.Mapping;

// Only move complete, inventoried worker outputs. BepInEx/interop is never
// a source or destination. The caller holds the launch lock during swaps.
internal sealed class InteropStore
{
    internal const string Receipt = "portablelethe-interop.json";
    internal record Inventory(string Key, Dictionary<string, string> Files);
    record Swap(string? Old, string Next);
    readonly string slots;
    readonly string journal;
    public string Active { get; }

    public InteropStore(string root)
    {
        slots = Directory.CreateDirectory(Path.Combine(root, "slots")).FullName;
        Active = Path.Combine(root, "interop");
        journal = Path.Combine(root, "pending.json");
        Recover();
    }

    static bool Key(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
    public static string Id(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    string Slot(string key) => Key(key) ? Path.Combine(slots, key) : throw new InvalidDataException("Invalid slot key");

    static Inventory Read(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing linked interop directory");
        var info = JsonSerializer.Deserialize<Inventory>(File.ReadAllBytes(Path.Combine(path, Receipt)));
        if (info == null || !Key(info.Key) || info.Files == null ||
            !info.Files.ContainsKey("Assembly-CSharp.dll") ||
            !info.Files.ContainsKey("MethodXrefScanCache.db") || !info.Files.ContainsKey("MethodAddressToToken.db"))
            throw new InvalidDataException("Incomplete interop receipt");
        return info;
    }

    public static Dictionary<string, string> InventoryOf(string path)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFileSystemEntries(path))
        {
            var name = Path.GetFileName(file);
            if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Unexpected directory or link in interop");
            // The mutable BepInEx stamp belongs to the launch snapshot, not the
            // immutable proxy set. It can be repaired without replacing the slot.
            if (name != Receipt && name != ReadyState.ManagerStamp) files.Add(name, BuildStamp.Hash(file));
        }
        return files;
    }

    static void Verify(string path, string key)
    {
        var info = Read(path);
        var actual = InventoryOf(path);
        if (info.Key != key || actual.Count != info.Files.Count ||
            actual.Any(x => !info.Files.TryGetValue(x.Key, out var hash) || x.Value != hash))
            throw new InvalidDataException("Unexpected or modified interop. Original files retained.");
    }

    public string? Find(string key)
    {
        var path = Directory.Exists(Active) && Read(Active).Key == key ? Active : Slot(key);
        if (!Directory.Exists(path)) return null;
        Verify(path, key);
        return path;
    }

    public string Publish(string key, string output)
    {
        Audit.Save(Path.Combine(output, Receipt), new Inventory(key, InventoryOf(output)));
        Verify(output, key);
        var dest = Slot(key);
        Directory.Move(output, dest);
        return dest;
    }

    void Recover()
    {
        if (!File.Exists(journal)) return;
        var swap = JsonSerializer.Deserialize<Swap>(File.ReadAllBytes(journal)) ?? throw new InvalidDataException("Invalid journal");
        if (Directory.Exists(Active))
        {
            var key = Read(Active).Key;
            if (key != swap.Next && key != swap.Old) throw new IOException("Unrecognized active slot");
            Verify(Active, key);
        }
        else if (swap.Old != null)
        {
            Verify(Slot(swap.Old), swap.Old);
            Directory.Move(Slot(swap.Old), Active);
        }
        File.Delete(journal);
    }

    public void Activate(string key)
    {
        var next = Find(key) ?? throw new IOException("Missing validated slot");
        if (next == Active) return;
        var old = Directory.Exists(Active) ? Read(Active).Key : null;
        if (old != null) Verify(Active, old);
        var temp = journal + "." + Guid.NewGuid().ToString("N");
        using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, new Swap(old, key));
            fs.Flush(true);
        }
        File.Move(temp, journal);
        try
        {
            if (old != null) Directory.Move(Active, Slot(old));
            Directory.Move(next, Active);
            File.Delete(journal);
        }
        catch
        {
            Recover();
            throw;
        }
    }
}
