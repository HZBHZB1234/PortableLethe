using Mono.Cecil;

// Offline regression gate for the pinned generator. Compare definitions in
// token order, then allow reordering only within an individual ref or xref range.
static class Equivalence
{
    const int Header = 16, Record = 24;
    static IEnumerable<string> Definitions(ModuleDefinition module, SortedSet<(int Start,int End)> refs)
    {
        yield return module.Assembly.FullName;
        foreach (var t in module.GetTypes())
        {
            yield return $"{t.MetadataToken} {t.Attributes} {t.FullName} {t.BaseType} {Audit.Native(t)}";
            foreach (var f in t.Fields)
                yield return $"{f.MetadataToken} {f.Attributes} {f.FullName}";
            foreach (var p in t.Properties)
                yield return $"{p.MetadataToken} {p.FullName} {p.GetMethod?.MetadataToken} {p.SetMethod?.MetadataToken}";
            foreach (var m in t.Methods)
            {
                yield return $"{m.MetadataToken} {m.Attributes} {m.Name} {MemberChecks.MethodSignature(m)}";
                foreach (var attr in m.CustomAttributes)
                {
                    if (attr.AttributeType.Name is not ("CachedScanResultsAttribute" or "CallerCountAttribute")) continue;
                    yield return attr.AttributeType.Name + Convert.ToHexString(attr.GetBlob());
                    if (attr.AttributeType.Name != "CachedScanResultsAttribute") continue;
                    int start = (int)attr.Fields.Single(x => x.Name == "RefRangeStart").Argument.Value;
                    int end = (int)attr.Fields.Single(x => x.Name == "RefRangeEnd").Argument.Value;
                    if (end != start) refs.Add((start,end));
                    int xStart = (int)attr.Fields.Single(x => x.Name == "XrefRangeStart").Argument.Value;
                    int xEnd = (int)attr.Fields.Single(x => x.Name == "XrefRangeEnd").Argument.Value;
                    if (xEnd != xStart) refs.Add((xStart,xEnd));
                }
            }
        }
    }

    static (long,long,long)[] Read(byte[] bytes,int start,int end)
    {
        var data = new (long,long,long)[end-start];
        for (int i = start; i < end; i++)
        {
            var offset = Header + Record*i;
            data[i-start]=(BitConverter.ToInt64(bytes,offset),BitConverter.ToInt64(bytes,offset+8),BitConverter.ToInt64(bytes,offset+16));
        }
        Array.Sort(data);
        return data;
    }

    public static void Run(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("compare baseline-proxies candidate-proxies");
        static string[] Files(string path) => Directory.GetFiles(path).Select(f => Path.GetFileName(f))
            .Where(x=>x!="portablelethe-interop.json").OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        var files=Files(args[1]);
        if (!files.SequenceEqual(Files(args[2])) || !files.Contains("Assembly-CSharp.dll"))
            throw new InvalidDataException("Assembly set differs");
        var refs=new SortedSet<(int Start,int End)>();
        int rows=0;
        foreach (var file in files.Where(f=>f.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)))
        {
            using var a=ModuleDefinition.ReadModule(Path.Combine(args[1],file));
            using var b=ModuleDefinition.ReadModule(Path.Combine(args[2],file));
            using var first=Definitions(a,refs).GetEnumerator();
            using var second=Definitions(b,refs).GetEnumerator();
            while (first.MoveNext())
            {
                if (!second.MoveNext() || first.Current!=second.Current)
                    throw new InvalidDataException($"{file}: {first.Current} != {second.Current}");
                rows++;
            }
            if (second.MoveNext()) throw new InvalidDataException("Extra definition in "+file);
        }
        Console.WriteLine($"files={files.Length} definition and attribute rows={rows}");
        const string address="MethodAddressToToken.db", xref="MethodXrefScanCache.db";
        if (BuildStamp.Hash(Path.Combine(args[1],address))!=BuildStamp.Hash(Path.Combine(args[2],address)))
            throw new InvalidDataException("Method pointer map differs");
        var left=File.ReadAllBytes(Path.Combine(args[1],xref));
        var right=File.ReadAllBytes(Path.Combine(args[2],xref));
        Console.WriteLine("address map identical");
        CompareXrefs(left, right, refs);
    }

    internal static void CompareXrefs(byte[] left, byte[] right, SortedSet<(int Start, int End)> refs)
    {
        if (left.Length!=right.Length || left.Length<Header || (left.Length-Header)%Record!=0 ||
            BitConverter.ToInt32(left)!=1129860437 || BitConverter.ToInt32(left,4)!=1)
            throw new InvalidDataException("Unexpected xref database layout");
        // MethodData on x64 is two Int64s and one Int32 enum, followed by
        // four alignment bytes. Compare all fields, never the padding.
        int padding = 0;
        for (int offset = Header; offset < left.Length; offset += Record)
        {
            if (BitConverter.ToUInt32(left,offset+16)>1 || BitConverter.ToUInt32(right,offset+16)>1)
                throw new InvalidDataException("Unknown xref type");
            if (BitConverter.ToUInt32(left,offset+20)!=BitConverter.ToUInt32(right,offset+20)) padding++;
            left.AsSpan(offset+20,4).Clear();
            right.AsSpan(offset+20,4).Clear();
        }
        int cursor=Header, changed=0;
        if (!left.AsSpan(0,Header).SequenceEqual(right.AsSpan(0,Header))) throw new InvalidDataException("Xref header changed");
        foreach (var (start,end) in refs)
        {
            if (start<0 || end<=start || end>(left.Length-Header)/Record || Header+start*Record<cursor)
                throw new InvalidDataException("Invalid caller range");
            if (!left.AsSpan(cursor,Header+start*Record-cursor).SequenceEqual(right.AsSpan(cursor,Header+start*Record-cursor)))
            {
                throw new InvalidDataException($"Data differs in unindexed interval {(cursor-Header)/Record}..{start}");
            }
            var begin=Header+start*Record;
            cursor=Header+end*Record;
            if (left.AsSpan(begin,cursor-begin).SequenceEqual(right.AsSpan(begin,cursor-begin))) continue;
            if (!Read(left,start,end).SequenceEqual(Read(right,start,end)))
            {
                throw new InvalidDataException($"Xref records differ in range {start}..{end}");
            }
            changed++;
        }
        if (!left.AsSpan(cursor).SequenceEqual(right.AsSpan(cursor))) throw new InvalidDataException("Xref tail differs");
        Console.WriteLine($"xref records={(left.Length-Header)/Record}, indexed ranges={refs.Count}, reordered={changed}, different padding={padding}");
    }
}
