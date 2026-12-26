using Mono.Cecil;
using System.Text.Json;

record MemberRow(string Owner, string Key, string Name);
record Comparison(string Status, Pair Candidate, string? ExpectedRaw, string? ExpectedTarget);
record ReferenceData(Dictionary<string, string> Types, List<MemberRow> Members);

static class Audit
{
    public static readonly string[] Critical = { "Server.HttpApiSchema", "Server.UserAuthFormat",
        "Server.AnnouncerFormat", "Server.AnnouncerPresetFormat" };

    public static string? Native(TypeDefinition t) => t.CustomAttributes.SingleOrDefault(a =>
        a.AttributeType.FullName == "Il2CppInterop.Common.Attributes.ObfuscatedNameAttribute")
        ?.ConstructorArguments[0].Value as string;

    public static string Normalize(string s) => s.Replace('/', '.').Replace('+', '.');
    public static ILookup<string, TypeDefinition> Index(ModuleDefinition module) =>
        module.GetTypes().ToLookup(t => Normalize(t.FullName));

    public static ReferenceData Read(string csv, ILookup<string, TypeDefinition> index)
    {
        var members = new List<MemberRow>();
        var types = new Dictionary<string, string>();
        var keys = new HashSet<string>();
        foreach (string line in File.ReadLines(csv).Where(l => l.Length > 0))
        {
            var cols = line.Split(';');
            if (cols.Length != 2 || cols.Any(string.IsNullOrWhiteSpace) || !keys.Add(cols[0]))
                throw new InvalidDataException("Bad or duplicate reference key " + line);
            var (key, value) = (cols[0], cols[1]);
            int sep = key.IndexOf("::", StringComparison.Ordinal);
            if (sep >= 0)
            {
                var row = new MemberRow(key[..sep], key[(sep + 2)..], value);
                if (sep == 0 || !new[] { "field_", "prop_", "Method_" }.Any(p => row.Key.StartsWith(p, StringComparison.Ordinal)))
                    throw new InvalidDataException(line);
                members.Add(row);
                continue;
            }
            var target = value.Contains('.') ? value : key[..(key.LastIndexOf('.') + 1)] + value;
            var t = index[target].SingleOrDefault();
            if (t == null || string.IsNullOrWhiteSpace(Native(t)))
                throw new InvalidDataException("Unresolved reference " + target);
            types.Add(target, Normalize(Native(t)!));
        }
        if (types.Count == 0) throw new InvalidDataException("No reference types");
        return new(types, members);
    }

    public static Comparison[] Compare(Pair[] pairs, Dictionary<string, string> truth)
    {
        var reverse = truth.ToDictionary(x => x.Value, x => x.Key);
        var raw = pairs.ToLookup(p => p.Raw);
        var targets = pairs.ToLookup(p => p.Target);
        return pairs.Select(p =>
        {
            string? r = truth.GetValueOrDefault(p.Target), t = reverse.GetValueOrDefault(p.Raw);
            string status = raw[p.Raw].Count() != 1 || targets[p.Target].Count() != 1 ? "duplicate"
                : r == p.Raw && t == p.Target ? "agree"
                : r != null && t != null ? "both-conflict"
                : r != null ? "target-conflict" : t != null ? "raw-conflict" : "outside";
            return new Comparison(status, p, r, t);
        }).ToArray();
    }

    public static Pair[] Load(string file)
    {
        var data = JsonSerializer.Deserialize<Pair[]>(File.ReadAllBytes(file));
        if (data == null || data.Length == 0 || data.Any(p => p == null || string.IsNullOrWhiteSpace(p.Raw) || string.IsNullOrWhiteSpace(p.Target)))
            throw new InvalidDataException("Invalid or empty candidates");
        return data.Select(p => p with { Raw = Normalize(p.Raw), Target = Normalize(p.Target) }).ToArray();
    }

    public static void Save(string path, object report)
    {
        using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(output, report, new JsonSerializerOptions { WriteIndented = true });
    }

    public static int Run(string[] args)
    {
        if (args.Length is not (4 or 5 or 6)) throw new ArgumentException("audit pairs.json verified.dll reference.csv [report.json [rejections.json]]");
        var pairs = Load(args[1]);
        using var asm = AssemblyDefinition.ReadAssembly(args[2]);
        var index = Index(asm.MainModule);
        var reference = Read(args[3], index);
        var rows = Compare(pairs, reference.Types);
        var agreed = rows.Where(x => x.Status == "agree").Select(x => x.Candidate.Target).ToHashSet();
        var conflicts = rows.Where(x => x.Status is not ("agree" or "outside")).ToArray();
        var rejected = args.Length == 6 ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(args[5]))! : new();
        var missing = reference.Types.Where(x => !agreed.Contains(x.Key)).Select(x => new
        {
            Target = x.Key,
            Raw = x.Value,
            Reason = rejected.GetValueOrDefault(x.Value, "unclassified"),
            TargetSeen = pairs.Any(p => p.Target == x.Key),
            RawSeen = pairs.Any(p => p.Raw == x.Value)
        }).ToArray();
        Console.WriteLine($"official={reference.Types.Count} candidates={pairs.Length} target overlap={rows.Count(x => x.ExpectedRaw != null)} raw overlap={rows.Count(x => x.ExpectedTarget != null)}");
        Console.WriteLine($"agreed={agreed.Count} conflicts/duplicates={conflicts.Length} outside={rows.Count(x => x.Status == "outside")} uncovered={missing.Length} untouched={missing.Count(x => !x.TargetSeen && !x.RawSeen)}");
        foreach (var x in conflicts.Take(10)) Console.WriteLine(x);
        foreach (var n in Critical) Console.WriteLine($"{n} agreed={agreed.Contains(n)} native={reference.Types.GetValueOrDefault(n)}");
        var absent = reference.Members.Where(row =>
        {
            var t = index[row.Owner].SingleOrDefault();
            if (t == null) return true;
            return row.Key.StartsWith("field_", StringComparison.Ordinal)
                ? !t.Fields.Any(f => f.Name == row.Name || (f.Name == "NativeFieldInfoPtr_" + row.Name && t.Properties.Any(p => p.Name == row.Name)))
                : row.Key.StartsWith("prop_", StringComparison.Ordinal) ? !t.Properties.Any(p => p.Name == row.Name)
                : !t.Methods.Any(m => m.Name == row.Name);
        }).ToArray();
        Console.WriteLine($"official member names only={reference.Members.Count - absent.Length}/{reference.Members.Count}");
        foreach (var group in missing.GroupBy(x => x.Reason)) Console.WriteLine($"uncovered {group.Key}={group.Count()}");
        if (args.Length >= 5) Save(args[4], new { rows, missing, absent });
        return conflicts.Length > 0 || absent.Length > 0 ? 2 : Critical.All(agreed.Contains) ? 0 : 3;
    }
}
