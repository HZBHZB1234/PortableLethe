using System.IO.Compression;
using System.Text.RegularExpressions;
using Mono.Cecil;

record Rename(string Key, string Target, string Identity, string Evidence);

static class Draft
{
    const string Data = "LimbusCompany.StaticDataLibs.";
    const string List = "System.Collections.Generic.List`1";
    static readonly Regex Mask = new(Generation.Mask);
    static string Signature(MethodDefinition m) => m.ReturnType.FullName + "(" + string.Join(",", m.Parameters.Select(p => p.ParameterType.FullName)) + ")";

    // Small fixed contracts from the clean baseline, restricted to plugin dependencies.
    static IEnumerable<Pair> Extra(ModuleDefinition m)
    {
        var pool = m.Types.Where(t => t.IsPublic && Mask.IsMatch(t.Name)).ToArray();
        var state = pool.Single(t => t.IsEnum && t.Fields.Count == 5 && t.Fields[0].FieldType.FullName == "System.Int32" &&
            t.Fields.Skip(1).Select(f => $"{f.Name}={f.Constant}").SequenceEqual(new[] { "NOTCLEAR=0", "CLEAR=1", "EXCLEAR=2", "NOTEXIST=3" }));
        yield return new(state.FullName, "Server.CLEARNODE_STATE", 4);
        var contract = pool.Single(t => t.IsInterface && t.Methods.Select(Signature).OrderBy(s => s, StringComparer.Ordinal)
            .SequenceEqual(new[] { "System.Int32()", "System.String()", "System.String(System.Int32)" }));
        yield return new(contract.FullName, Data + "IStaticDataJson", 0);
        foreach (var (name, item) in new[] { ("StringStaticDataJson", "System.String"), ("LegacyStaticDataJson", "SimpleJSON.JSONNode") })
        {
            var impl = pool.Single(t => t.Interfaces.Any(i => i.InterfaceType.FullName == contract.FullName) &&
                t.Methods.Any(x => x.Name == ".ctor" && Signature(x) == "System.Void(System.String)") &&
                t.Fields.Where(f => !f.IsStatic).Select(f => f.FieldType.FullName).SequenceEqual(new[] { "System.String", $"{List}<{item}>" }));
            yield return new(impl.FullName, Data + name, 0);
        }
    }

    public static void Run(string[] args)
    {
        if (args.Length != 6) throw new ArgumentException("draft pairs.json dummy.dll placeholders.dll GameAssembly.dll freshDir");
        using var dummy = ModuleDefinition.ReadModule(args[2]);
        using var placeholders = ModuleDefinition.ReadModule(args[3]);
        var byRaw = placeholders.Types.ToLookup(Audit.Native);
        var candidates = Audit.Load(args[1]);
        var selected = Audit.Critical.Concat(new[] { "Server.SaveDataForEach", "Server.AccountInfoFormat", "Server.ServerUserAuth", "Server.AbnormalityUnlockInformationFormat" })
            .Select(name => candidates.Single(p => p.Target == name)).Concat(Extra(dummy)).ToArray();
        var rows = new List<Rename>();
        foreach (var p in selected)
        {
            var proxy = byRaw[p.Raw].Single();
            var current = dummy.GetType(p.Raw);
            if (current == null || !Mask.IsMatch(current.Name) || dummy.GetType(p.Target) != null || proxy.IsNested)
                throw new InvalidDataException("Type collision or missing native type " + p.Target);
            if (p.Target == "Server.SaveDataForEach")
            {
                var create = dummy.GetType("BattleObjectManager").Methods.Single(m => m.Name == "CreateEnemyUnit" &&
                    m.Parameters.Count == 9 && m.ReturnType.FullName == "BattleUnitModel");
                if (create.Parameters[5].ParameterType.FullName != p.Raw) throw new InvalidDataException("SaveDataForEach anchor");
            }
            rows.Add(new(current.Namespace + "." + proxy.Name, p.Target, p.Raw, "type"));
            void Field(string target, string id, string reason)
            {
                var prop = proxy.Properties.Single(x => Bindings.Field(x) == id);
                rows.Add(new(p.Target + "::" + prop.Name, target, id, reason));
            }
            void Method(string target, MethodDefinition method, string reason)
            {
                var token = Bindings.Identity(method, false) ?? throw new InvalidDataException(method.FullName);
                rows.Add(new(p.Target + "::" + method.Name, target, token, reason));
            }
            if (p.Target == Schema.Owner)
            {
                var ids = Schema.Resolve(current, args[4]);
                using var stream = File.OpenRead(args[4]);
                using var reader = new BinaryReader(stream);
                foreach (var (target, property) in new[]{("_url","URL"),("_requestJson","RequestJson"),("_responseEvent","ResponseEvent"),
                    ("_packetId","PacketId"),("_uuid","UUID")})
                {
                    var f = current.Fields.Single(x => x.Name == ids[target]);
                    Field(target, f.Name, property switch
                    {
                        "URL" or "RequestJson" => "ctor argument store",
                        "UUID" => "remaining string",
                        _ => "unique field type"
                    });
                    var offset = Schema.Hex(f, "FieldOffset", "Offset");
                    var getter = current.Properties.Select(x => x.GetMethod).Single(g =>
                    {
                        if (g == null || g.IsStatic || g.HasParameters || g.ReturnType.FullName != f.FieldType.FullName ||
                            Schema.Hex(g, "Address", "Length") != 5 || offset is < 0 or > 127) return false;
                        stream.Position = Schema.Hex(g, "Address", "Offset");
                        // mov rax,[rcx+disp8] / ret
                        return reader.ReadBytes(5).SequenceEqual(new byte[] { 0x48, 0x8b, 0x41, (byte)offset, 0xc3 });
                    });
                    var id = $"0x{Schema.Hex(getter, "Token", "Token"):X}";
                    var prop = proxy.Properties.Single(x => Bindings.Identity(x.GetMethod, false) == id);
                    rows.Add(new(p.Target + "::" + prop.Name, property, id, "getter reads " + target));
                    Method("get_" + property, prop.GetMethod, "getter reads " + target);
                }
            }
            if (p.Target == Data + "IStaticDataJson")
            {
                foreach (var (name, sig) in new[] { ("GetDataClass", "System.String()"), ("GetCount", "System.Int32()"), ("GetDataByIndex", "System.String(System.Int32)") })
                    Method(name, proxy.Methods.Single(m => !m.IsStatic && Signature(m) == sig), "unique interface signature");
            }
            if (p.Target == Data + "StringStaticDataJson" || p.Target == Data + "LegacyStaticDataJson")
            {
                bool text = p.Target == Data + "StringStaticDataJson";
                Field(text ? "_textList" : "_nodeList", current.Fields.Single(f => !f.IsStatic && f.FieldType is GenericInstanceType).Name, "unique list field");
                if (text)
                    Method("AddData", proxy.Methods.Single(m => !m.IsConstructor && !m.IsStatic && Signature(m) == "System.Void(System.String)" &&
                        m.CustomAttributes.Any(a => a.AttributeType.Name == "CallerCountAttribute" && Convert.ToInt32(a.ConstructorArguments[0].Value) > 0)),
                        "unique called overload");
            }
        }
        if (rows.Select(x => x.Key).Distinct().Count() != rows.Count || selected.Select(p => p.Raw).Distinct().Count() != selected.Length)
            throw new InvalidDataException("Duplicate mapping");
        var dir = args[5];
        if (Directory.Exists(dir)) throw new IOException("Use a new directory");
        Directory.CreateDirectory(dir);
        Audit.Save(Path.Combine(dir, "types.json"), selected);
        Audit.Save(Path.Combine(dir, "evidence.json"), rows);
        var map = Path.Combine(dir, "candidate.csv.gz");
        using (var file = File.Open(map, FileMode.CreateNew, FileAccess.Write))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        using (var writer = new StreamWriter(gzip))
            foreach (var row in rows) writer.WriteLine($"{row.Key};{row.Target}");
        Audit.Save(map + ".json", BuildStamp.Create(args[4], map));
        Console.WriteLine($"experimental types={selected.Length} members={rows.Count - selected.Length}");
    }
}
