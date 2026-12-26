using System.IO.Compression;
using System.Text.Json;
using Mono.Cecil;

record Link(string Kind, string Name, string Signature, string? Identity);
record Check(string Owner, string Key, string Target, string Status, Link? Actual, Link? Reference);
record Dependency(string Kind, string Name, string Status);
record PluginReport(string File, Dependency[] References);

static class Verify
{
    public static string Kind(string key) => key.StartsWith("field_", StringComparison.Ordinal) ? "field" :
        key.StartsWith("Method_", StringComparison.Ordinal) ? "method" :
        key.StartsWith("prop_", StringComparison.Ordinal) ? "property" : throw new InvalidDataException(key);

    // Generic parameter names in definitions (T) are not their MemberRef
    // spelling (!0). Metadata position and type/method scope define identity.
    public static string TypeSignature(TypeReference t, bool native = false) => t switch
    {
        GenericParameter g => (g.Type == GenericParameterType.Method ? "!!" : "!") + g.Position,
        GenericInstanceType g => TypeSignature(g.ElementType, native) + "<" + string.Join(",", g.GenericArguments.Select(a => TypeSignature(a, native))) + ">",
        ArrayType a => TypeSignature(a.ElementType, native) + (a.IsVector ? "[]" : "[" + new string(',', a.Rank - 1) + "*]"),
        ByReferenceType b => TypeSignature(b.ElementType, native) + "&",
        PointerType p => TypeSignature(p.ElementType, native) + "*",
        TypeDefinition def when native => Scope(def) + (Audit.Native(def) ?? def.FullName),
        _ => Scope(t) + t.FullName
    };

    static string Scope(TypeReference t)
    {
        var assembly = t.Scope is ModuleDefinition m ? m.Assembly.Name.Name : t.Scope?.Name;
        // CoreCLR primitive signatures can be imported via different facades.
        if (t.Namespace == "System" && assembly is "netstandard" or "mscorlib" or "System.Runtime" or "System.Private.CoreLib")
            return "[core]";
        return "[" + assembly + "]";
    }

    static string MethodSignature(MethodReference m, bool native = false) =>
        $"{m.HasThis}/{m.ExplicitThis}/{m.CallingConvention}/{m.GenericParameters.Count} {TypeSignature(m.ReturnType, native)}({string.Join(",", m.Parameters.Select(p => TypeSignature(p.ParameterType, native)))})";

    public static IEnumerable<Link> Links(TypeDefinition type, string kind, bool native = false)
    {
        if (kind == "method")
        {
            foreach (var method in type.Methods)
                yield return new(kind, method.Name, MethodSignature(method, native), Bindings.Identity(method, false));
            yield break;
        }
        foreach (var prop in type.Properties)
        {
            if (prop.GetMethod == null) continue;
            var signature = TypeSignature(prop.PropertyType, native) + " get=" + MethodSignature(prop.GetMethod, native) +
                " set=" + (prop.SetMethod == null ? "-" : MethodSignature(prop.SetMethod, native));
            var id = kind == "field" ? Bindings.Field(prop) : Bindings.Identity(prop.GetMethod, false);
            yield return new(kind, prop.Name, signature, id);
        }
    }

    public static int Reference(string[] args)
    {
        if (args.Length != 5) throw new ArgumentException("reference placeholders.dll verified.dll reference.csv report.json");
        using var probe = ModuleDefinition.ReadModule(args[1]);
        using var verified = ModuleDefinition.ReadModule(args[2]);
        var native = probe.GetTypes().ToLookup(t => Audit.Normalize(Audit.Native(t) ?? t.FullName));
        var index = Audit.Index(verified);
        var reference = Audit.Read(args[3], index);
        var checks = new List<Check>();
        foreach (var row in reference.Members)
        {
            var owner = index[row.Owner].Single();
            var raw = Audit.Normalize(Audit.Native(owner) ?? owner.FullName);
            var source = native[raw].SingleOrDefault();
            var kind = Kind(row.Key);
            var renamed = Links(owner, kind, true).Where(x => x.Name == row.Name && x.Identity != null).ToArray();
            var original = source == null ? Array.Empty<Link>() : Links(source, kind, true).Where(x => x.Identity != null).ToArray();
            // Keys embedding a renamed type may change between passes. Only
            // fall back to identity if the literal key no longer exists.
            var exact = original.Where(x => x.Name == row.Key).ToArray();
            var matches = (from a in (exact.Length > 0 ? exact : original)
                           from b in renamed
                           where a.Identity == b.Identity && a.Signature == b.Signature
                           select (a, b)).ToArray();
            var status = source == null ? "missing-owner" : matches.Length != 1 ? "unresolved" :
                exact.Length > 0 ? "key+identity" : "identity-only";
            checks.Add(new(row.Owner, row.Key, row.Name, status,
                matches.Length == 1 ? matches[0].a : exact.FirstOrDefault(),
                matches.Length == 1 ? matches[0].b : renamed.FirstOrDefault()));
        }
        Audit.Save(args[4], checks);
        foreach (var g in checks.GroupBy(c => (Kind(c.Key), c.Status))) Console.WriteLine($"{g.Key}={g.Count()}");
        var bad = checks.Where(c => c.Status is not ("key+identity" or "identity-only")).ToArray();
        foreach (var c in bad.Take(6)) Console.WriteLine(c);
        return bad.Length != 0 || checks.Count == 0 ? 2 : 0;
    }

    static Check CheckMember(Rename row, TypeDefinition actual, TypeDefinition reference, List<MemberRow> official)
    {
        var key = row.Key.Split("::")[1];
        var kind = Kind(key);
        var a = Links(actual, kind).SingleOrDefault(x => x.Name == row.Target);
        var links = Links(reference, kind).Where(x => x.Identity != null).ToArray();
        var b = links.SingleOrDefault(x => x.Identity == row.Identity);
        var known = official.Where(x => x.Owner == reference.FullName && Kind(x.Key) == kind).ToArray();
        var status = a == null ? "missing" : a.Identity != row.Identity ? "binding-conflict" :
            b == null ? "unknown-identity" : a.Signature != b.Signature ? "signature-conflict" :
            known.Any(x => x.Name == row.Target || x.Key == key)
            ? (known.Any(x => x.Name == row.Target && x.Key == key) && b.Name == row.Target ? "agree" : "name-conflict")
            : known.Any(x => x.Name == b.Name) ? "reverse-conflict" : "identity-only";
        return new(actual.FullName, key, row.Target, status, a, b);
    }

    // Resolve direct Assembly-CSharp TypeRef and MemberRef rows without loading
    // plugins, executing patches or using the installed interop as a resolver.
    public static PluginReport Plugin(string file, ModuleDefinition target)
    {
        using var plugin = ModuleDefinition.ReadModule(file);
        var deps = new List<Dependency>();
        bool Local(TypeReference t) => t.GetElementType().Scope?.Name == "Assembly-CSharp";
        foreach (var t in plugin.GetTypeReferences().Where(Local))
            deps.Add(new("type", t.FullName, target.GetType(t.FullName) == null ? "missing" : "ok"));
        foreach (var r in plugin.GetMemberReferences().Where(r => Local(r.DeclaringType)))
        {
            var type = target.GetType(r.DeclaringType.GetElementType().FullName);
            string status = "missing-owner";
            if (type != null)
            {
                var named = r is MethodReference ? type.Methods.Cast<MemberReference>() : type.Fields.Cast<MemberReference>();
                var hits = named.Where(m => m.Name == r.Name).ToArray();
                bool Exact(MemberReference m) => (r, m) switch
                {
                    (MethodReference a, MethodDefinition b) => b.IsPublic && MethodSignature(a) == MethodSignature(b),
                    (FieldReference a, FieldDefinition b) => b.IsPublic && TypeSignature(a.FieldType) == TypeSignature(b.FieldType),
                    _ => false
                };
                status = hits.Length == 0 ? "missing-name" : hits.Count(Exact) == 1 ? "ok" : "signature/access";
            }
            deps.Add(new(r is MethodReference ? "method" : "field", r.FullName, status));
        }
        var ok = deps.Count(x => x.Status == "ok");
        Console.WriteLine($"{Path.GetFileName(file)} direct refs={ok}/{deps.Count} types={deps.Count(x => x.Kind == "type")} members={deps.Count(x => x.Kind != "type")}");
        foreach (var x in deps.Where(x => x.Status != "ok").Take(12)) Console.WriteLine($"{x.Status} {x.Name}");
        return new(Path.GetFileName(file), deps.ToArray());
    }

    public static int Run(string[] args)
    {
        if (args.Length < 7) throw new ArgumentException("verify draftDir mapped.dll verified.dll reference.csv report.json plugin.dll ...");
        using var actual = ModuleDefinition.ReadModule(args[2]);
        using var reference = ModuleDefinition.ReadModule(args[3]);
        var index = Audit.Index(reference);
        var truth = Audit.Read(args[4], index);
        var selected = Audit.Load(Path.Combine(args[1], "types.json"));
        var rows = JsonSerializer.Deserialize<Rename[]>(File.ReadAllBytes(Path.Combine(args[1], "evidence.json")))!;
        using var input = File.OpenRead(Path.Combine(args[1], "candidate.csv.gz"));
        using var reader = new StreamReader(new GZipStream(input, CompressionMode.Decompress));
        foreach (var r in rows)
            if (reader.ReadLine() != $"{r.Key};{r.Target}") throw new InvalidDataException("Map and evidence differ");
        if (reader.ReadLine() != null || rows.Select(x => x.Key).Distinct().Count() != rows.Length)
            throw new InvalidDataException("Unexpected or duplicate row");
        var typeRows = rows.Where(r => !r.Key.Contains("::")).ToArray();
        if (typeRows.Length != selected.Length || rows.Select(r => r.Key.Split("::")[0] + "::" + r.Target).Distinct().Count() != rows.Length)
            throw new InvalidDataException("Unexpected or duplicate destination");
        var types = Audit.Compare(selected, truth.Types);
        var badTypes = types.Where(x => x.Status != "agree" ||
            actual.GetType(x.Candidate.Target) is not { } t || Audit.Native(t) != x.Candidate.Raw ||
            !rows.Any(r => !r.Key.Contains("::") && r.Target == x.Candidate.Target && r.Identity == x.Candidate.Raw)).ToArray();
        var checks = new List<Check>();
        foreach (var row in rows.Where(r => r.Key.Contains("::")))
        {
            var owner = row.Key.Split("::")[0];
            var a = actual.GetType(owner);
            var b = reference.GetType(owner);
            if (a == null || b == null || !selected.Any(p => p.Target == owner) || Audit.Native(a) != Audit.Native(b))
                checks.Add(new(owner, row.Key, row.Target, "owner-conflict", null, null));
            else checks.Add(CheckMember(row, a, b, truth.Members));
        }
        Console.WriteLine($"mapped types={types.Length - badTypes.Length}/{types.Length}");
        foreach (var g in checks.GroupBy(c => c.Status)) Console.WriteLine($"members {g.Key}={g.Count()}");
        var failed = checks.Where(c => c.Status is not ("agree" or "identity-only")).ToArray();
        foreach (var c in failed) Console.WriteLine(c);
        var plugins = args.Skip(6).Select(path => Plugin(path, actual)).ToArray();
        Audit.Save(args[5], new { types, badTypes, checks, plugins });
        if (badTypes.Length > 0 || failed.Length > 0) return 2;
        if (!Audit.Critical.All(n => selected.Any(p => p.Target == n)) ||
            !new[] { "_url", "_requestJson", "_responseEvent" }.All(n => checks.Any(c => c.Owner == Schema.Owner && c.Target == n && c.Status == "agree")) ||
            plugins.All(p => p.References.Length == 0) || plugins.Any(p => p.References.Any(r => r.Status != "ok"))) return 3;
        return 0;
    }
}
