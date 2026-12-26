using System.Security.Cryptography;
using System.Text.Json;

namespace PortableLethe.Mapping;

public enum PlayMode { Vanilla, Modded, Private }

// EnvironmentId covers the local generator, dependencies, metadata and Unity.
public sealed record MappingScope(string GameAssembly, string EnvironmentId,
    PlayMode Mode, string Pattern, bool ScanMethodRefs);

public sealed record CachedMap(string Id, byte[] Gzip, bool Official);
public sealed record Selection(CachedMap? Active, string Reason, bool Regenerate);

// No game paths, network calls or global fallback. Publish only after validation
// in an isolated directory. The caller owns the separate, immutable seed.
public sealed class MappingCache
{
    sealed record Snapshot(MappingScope Scope, CachedMap? Current, CachedMap? Previous, string? Blocked);
    readonly MappingScope scope;
    readonly string file;
    public string StateFile => file;

    public MappingCache(string root, MappingScope scope)
    {
        if (scope.GameAssembly.Length != 64 || !scope.GameAssembly.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(scope.EnvironmentId) ||
            string.IsNullOrWhiteSpace(scope.Pattern) || !Enum.IsDefined(typeof(PlayMode), scope.Mode))
            throw new ArgumentException("Incomplete mapping scope");
        this.scope = scope with { GameAssembly = scope.GameAssembly.ToUpperInvariant() };
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this.scope)));
        file = Path.Combine(Path.GetFullPath(root), "mapping-v1", key + ".json");
    }

    public Selection Current() => Change(null, null, false, null, false);

    public Selection Temporary(string gameAssembly, byte[] map, Func<byte[], bool> validate) =>
        Change(gameAssembly, map, false, validate, false);

    // The stream is an already obtained local resource. Fetching and trust
    // verification are separate responsibilities of the caller.
    public Selection Official(Stream resource, Func<byte[], bool> validate)
    {
        if (scope.Mode == PlayMode.Vanilla) return new(null, "vanilla", false);
        NamesSection names;
        try { names = NamesSection.Read(resource); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return Current() with { Reason = "invalid-resource" };
        }
        if (names.Pattern != scope.Pattern || names.ScanMethodRefs != scope.ScanMethodRefs)
            return Current() with { Reason = "incompatible-options" };
        return Change(names.GameAssembly, names.Map, true, validate, false);
    }

    public Selection Rollback(Func<CachedMap, bool>? check = null) => Change(null, null, false, null, true, check);

    Selection Change(string? ga, byte[]? bytes, bool official, Func<byte[], bool>? validate, bool rollback, Func<CachedMap, bool>? check = null)
    {
        if (scope.Mode == PlayMode.Vanilla) return new(null, "vanilla", false);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var gate = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var state = Load();
        var active = state.Current;
        Selection Keep(string why) => new(active, why, false);
        if (rollback)
        {
            if (state.Previous == null) return Keep("no-rollback");
            if (check != null && !check(state.Previous with { Gzip = state.Previous.Gzip.ToArray() }))
                return Keep("rollback-validation-failed");
            Save(new(scope, state.Previous, null, active?.Id));
            return new(state.Previous, "rollback", true);
        }
        if (bytes == null) return Keep(active == null ? "missing" : "cached");
        if (!scope.GameAssembly.Equals(ga, StringComparison.OrdinalIgnoreCase)) return Keep("wrong-build");
        if (!official && active?.Official == true) return Keep("official-preferred");

        var copy = bytes.ToArray();
        string id;
        try { id = NamesSection.ContentId(copy); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException)
        {
            return Keep("invalid-map");
        }
        if (id == state.Blocked) return Keep("rolled-back");
        var next = new CachedMap(id, copy, official);
        if (active?.Id == id)
        {
            if (official && !active.Official)
            {
                Save(state with { Current = next });
                return new(next, "confirmed", false);
            }
            return Keep("unchanged");
        }
        if (validate == null || !validate(copy.ToArray())) return Keep("validation-failed");
        Save(new(scope, next, active, state.Blocked));
        return new(next, official ? "official" : "temporary", true);
    }

    static bool Valid(CachedMap? map)
    {
        if (map?.Gzip == null) return false;
        try { return NamesSection.ContentId(map.Gzip) == map.Id; }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException) { return false; }
    }

    Snapshot Load()
    {
        var empty = new Snapshot(scope, null, null, null);

        Snapshot? state;
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length > 16 * 1024 * 1024) return empty;
            state = JsonSerializer.Deserialize<Snapshot>(input);
        }
        catch (FileNotFoundException) { return empty; }
        catch (JsonException) { return empty; }
        if (state?.Scope != scope) return empty;
        var previous = Valid(state.Previous) ? state.Previous : null;
        return Valid(state.Current) ? state with { Previous = previous } :
            new(scope, previous, null, state.Blocked);
    }

    void Save(Snapshot state)
    {
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, state);
            output.Flush(true);
        }
        File.Move(temp, file, true);
    }
}
