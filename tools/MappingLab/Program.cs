using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mono.Cecil;

try
{
    if (args.FirstOrDefault() == "replay") { Environment.ExitCode = Replay.Run(args); return; }
    if (args.Length == 2 && args[0] == "cache-test") { CacheFixtures.Run(args[1]); return; }
    if (args.Length == 4 && args[0] == "official")
    {
        using var resource = File.OpenRead(args[1]);
        var names = PortableLethe.Mapping.NamesSection.Read(resource);
        if (names.Pattern != Cold.Mask || !names.ScanMethodRefs || names.GameAssembly != BuildStamp.Hash(args[2]))
            throw new InvalidDataException("Incompatible official map");
        if (Directory.Exists(args[3])) throw new IOException("Use a new directory");
        Directory.CreateDirectory(args[3]);
        var map = Path.Combine(args[3], "official.csv.gz");
        using (var file = File.Open(map, FileMode.CreateNew, FileAccess.Write)) file.Write(names.Map);
        Audit.Save(map + ".json", BuildStamp.Create(args[2], map));
        Console.WriteLine($"Extracted for offline validation only. Cpp2IL={names.Cpp2Il} generator={names.Interop}");
        return;
    }
    if (args.Length == 1 && args[0] == "selftest") { Fixtures.Run(); return; }
    if (args.FirstOrDefault() == "reference") { Environment.ExitCode = Verify.Reference(args); return; }
    if (args.FirstOrDefault() == "verify") { Environment.ExitCode = Verify.Run(args); return; }
    if (args.FirstOrDefault() == "plugins" && args.Length >= 3)
    {
        using var module = ModuleDefinition.ReadModule(args[1]);
        foreach (var plugin in args.Skip(2))
            if (Verify.Plugin(plugin, module).References.Any(x => x.Status != "ok")) Environment.ExitCode = 3;
        return;
    }
    if (args.FirstOrDefault() == "draft") { Draft.Run(args); return; }
    if (args.FirstOrDefault() == "audit") { Environment.ExitCode = Audit.Run(args); return; }
    if (args.Length < 3) throw new ArgumentException("Commands: seed, match, match-dummy, cold, draft, audit, reference, plugins, verify, official, replay, cache-test, selftest. See README.md.");
    var mask = new Regex(Cold.Mask, RegexOptions.CultureInvariant);
    const string prefix = "NativeFieldInfoPtr_";
    string TypeKey(TypeReference t)
    {
        if (t is ArrayType a) return TypeKey(a.ElementType) + "[" + a.Rank + "]";
        if (t is GenericInstanceType g) return TypeKey(g.ElementType) + "<" + string.Join(',', g.GenericArguments.Select(TypeKey)) + ">";
        if (t is GenericParameter) return "!";
        // Game-local names may disappear; preserve container and external symbols.
        if (t.Scope?.Name is "Assembly-CSharp.dll" or "Assembly-CSharp") return "@";
        return t.FullName.Replace("Il2CppSystem.", "System.");
    }
    IEnumerable<string> Links(TypeReference t)
    {
        if (t is GenericInstanceType g) { foreach (var a in g.GenericArguments) foreach (var n in Links(a)) yield return n; }
        else if (t is TypeSpecification s) { foreach (var n in Links(s.ElementType)) yield return n; }
        else if (TypeKey(t) == "@") yield return t.FullName;
    }
    Slot Field(string name, TypeReference t) => new(name, TypeKey(t), Links(t).ToArray());
    IEnumerable<Shape> Shapes(string file, bool proxy, Dictionary<string, string>? rejected = null)
    {
        using var asm = AssemblyDefinition.ReadAssembly(file);
        foreach (var t in asm.MainModule.GetTypes())
        {
            if (rejected != null && !mask.IsMatch(t.Name)) continue;
            var skip = t.IsNested ? "nested" : !t.IsPublic ? "non-public" : t.IsEnum ? "enum" :
                t.IsInterface ? "interface" : t.HasGenericParameters ? "generic" : t.Name.StartsWith('<') ? "generated" : null;
            if (skip != null)
            {
                rejected?.TryAdd(Audit.Normalize(t.FullName), skip);
                continue;
            }
            var fields = new List<Slot>();
            if (proxy)
            {

                foreach (var f in t.Fields.Where(f => f.Name.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    string name = f.Name[prefix.Length..];
                    var p = t.Properties.FirstOrDefault(x => x.Name == name);
                    if (p == null) { rejected?.TryAdd(t.FullName, "missing-proxy"); fields.Clear(); break; }
                    fields.Add(Field(name, p.PropertyType));
                }
            }
            else foreach (var f in t.Fields.Where(f => !f.IsLiteral)) fields.Add(Field(f.Name, f.FieldType));
            if (fields.Count > 0) yield return new(t.FullName, fields.ToArray());
            else rejected?.TryAdd(t.FullName, "no-fields");
        }
    }
    static string Key(Shape s) => string.Join('|', s.Fields.Select(x => x.Type));
    if (args[0] == "cold") { Cold.Run(args); return; }
    switch (args[0])
    {
        case "seed" when args.Length == 3:
            {
                var seed = Shapes(args[1], false).ToArray();
                using var fs = File.Open(args[2], FileMode.CreateNew, FileAccess.Write);
                using var gzip = new GZipStream(fs, CompressionLevel.Optimal);
                JsonSerializer.Serialize(gzip, seed);
                Console.WriteLine($"baseline shapes={seed.Length}"); break;
            }
        case "match-dummy" when args.Length is 4 or 5:
        case "match" when args.Length is 4 or 5:
            {
                using var file = File.OpenRead(args[1]); using var gz = new GZipStream(file, CompressionMode.Decompress);
                var old = JsonSerializer.Deserialize<Shape[]>(gz)!.ToLookup(Key);
                var rejected = new Dictionary<string, string>();
                var raw = Shapes(args[2], args[0] == "match", rejected).ToDictionary(s => s.Name);
                var total = raw.Count;
                var choices = new Dictionary<string, Shape[]>();
                var counts = new Dictionary<string, int>();
                foreach (var s in raw.Values)
                {
                    var names = s.Fields.Select((f, i) => (f.Name, i)).Where(x => !mask.IsMatch(x.Name)).ToArray();
                    counts[s.Name] = names.Length;
                    choices[s.Name] = old[Key(s)].Where(o => names.All(x => o.Fields[x.i].Name == x.Name)).ToArray();
                }
                // Only a singleton with an unchanged field name may vote; no recursive propagation.
                var votes = new Dictionary<string, HashSet<string>>();
                foreach (var (name, c) in choices.Where(x => x.Value.Length == 1 && counts[x.Key] > 0))
                    foreach (var (src, dst) in raw[name].Fields.Zip(c[0].Fields))
                    {
                        if (src.Name != dst.Name || mask.IsMatch(src.Name) || src.Links.Length != dst.Links.Length) continue;
                        foreach (var (a, b) in src.Links.Zip(dst.Links))
                        {
                            if (!votes.ContainsKey(a)) votes[a] = new();
                            votes[a].Add(b);
                        }
                    }
                var rows = new List<Pair>();
                foreach (var (name, c) in choices)
                {
                    if (votes.TryGetValue(name, out var v))
                    {
                        if (v.Count == 1 && c.Any(x => v.Contains(x.Name))) rows.Add(new(name, v.Single(), counts[name]));
                        else rejected[name] = "rejected-vote";
                        continue;
                    }
                    if (c.Length > 1) rejected[name] = "ambiguous";
                    else if (c.Length == 0) rejected[name] = "no-match";
                    else if (counts[name] == 0 && raw[name].Fields.Length < 4) rejected[name] = "weak";
                    if (c.Length == 1 && (counts[name] > 0 || raw[name].Fields.Length >= 4)) rows.Add(new(name, c[0].Name, counts[name]));
                }
                var unique = rows.GroupBy(x => x.Target).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
                foreach (var p in rows.Except(unique)) rejected[p.Raw] = "duplicate-target";
                if (args.Length == 5) Audit.Save(args[4], rejected);
                using var output = File.Open(args[3], FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(output, unique);
                Console.WriteLine($"eligible shapes={total} candidates={unique.Length}");
                foreach (var g in rejected.Values.GroupBy(x => x)) Console.WriteLine($"{g.Key}={g.Count()}");
                break;
            }
        default: throw new ArgumentException("Invalid command or argument count");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}

record Slot(string Name, string Type, string[] Links);
record Shape(string Name, Slot[] Fields);
record Pair(string Raw, string Target, int PreservedNames);
