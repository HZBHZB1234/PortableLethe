using Mono.Cecil;
using Mono.Cecil.Cil;

static class Fixtures
{
    public static void Run()
    {
        int passed = 0;
        void Expect(bool condition, string name)
        {
            if (!condition) throw new Exception("Failed: " + name);
            passed++;
        }
        var truth = new Dictionary<string, string> { { "A", "R" }, { "B", "S" } };
        foreach (var (raw, target, status) in new[]{("R","A","agree"),("R","X","raw-conflict"),
            ("Z","A","target-conflict"),("S","A","both-conflict"),("Z","X","outside")})
            Expect(Audit.Compare(new[] { new Pair(raw, target, 0) }, truth).Single().Status == status, status);
        foreach (var other in new[] { new Pair("R", "X", 0), new Pair("Y", "A", 0), new Pair("R", "A", 0) })
            Expect(Audit.Compare(new[] { new Pair("R", "A", 0), other }, truth).All(x => x.Status == "duplicate"), "duplicate");
        Expect(Audit.Normalize("N.Parent/Nested") == "N.Parent.Nested", "nested owner");
        var stores = Schema.Stores(Convert.FromHexString("488BD9488BFA498BF048897B1848897310C3"));
        Expect(stores["_url"] == 24 && stores["_requestJson"] == 16, "swapped string stores");
        foreach (var bytes in new[] { "488BD9488BFA498BF048897B1048897310C3", "488BD9488BFA498BF0740448897B1048897318C3", "C3" })
        {
            try { Schema.Stores(Convert.FromHexString(bytes)); throw new Exception("ambiguous constructor accepted"); }
            catch (InvalidDataException) { passed++; }
        }

        using var module = ModuleDefinition.CreateModule("Fixture", ModuleKind.Dll);
        TypeDefinition Owner(string name)
        {
            var t = new TypeDefinition("N", name, TypeAttributes.Public, module.TypeSystem.Object);
            module.Types.Add(t);
            var ctor = new MethodDefinition(".cctor", MethodAttributes.Static, module.TypeSystem.Void);
            t.Methods.Add(ctor);
            var api = new TypeReference("Il2CppInterop.Runtime", "IL2CPP", module, module);
            var lookup = new MethodReference("GetIl2CppField", module.TypeSystem.IntPtr, api);
            lookup.Parameters.Add(new(module.TypeSystem.IntPtr));
            lookup.Parameters.Add(new(module.TypeSystem.String));
            foreach (var (label, id) in new[] { ("_url", "one"), ("_requestJson", "two") })
            {
                var field = new FieldDefinition("NativeFieldInfoPtr_" + label, FieldAttributes.Static, module.TypeSystem.IntPtr);
                t.Fields.Add(field);
                var il = ctor.Body.GetILProcessor();
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Ldstr, id);
                il.Emit(OpCodes.Call, lookup);
                il.Emit(OpCodes.Stsfld, field);
                var get = new MethodDefinition("get_" + label, MethodAttributes.Public, module.TypeSystem.String);
                t.Methods.Add(get);
                var body = get.Body.GetILProcessor();
                body.Emit(OpCodes.Ldsfld, field);
                body.Emit(OpCodes.Pop);
                body.Emit(OpCodes.Ldnull);
                body.Emit(OpCodes.Ret);
                t.Properties.Add(new PropertyDefinition(label, PropertyAttributes.None, module.TypeSystem.String) { GetMethod = get });
            }
            ctor.Body.GetILProcessor().Emit(OpCodes.Ret);
            return t;
        }
        var a = Owner("Proxy");
        var b = Owner("Other");
        var getter = a.Properties[0].GetMethod;
        Expect(Bindings.Field(a.Properties[0]) == "one", "field lookup");
        getter.Body.Instructions[0].Operand = a.Fields[1];
        Expect(Bindings.Field(a.Properties[0]) == "two", "same signature different field");
        getter.Body.Instructions[0].Operand = b.Fields[0];
        Expect(Bindings.Field(a.Properties[0]) == null, "wrong owner");
        getter.Body.Instructions[0].Operand = a.Fields[0];
        var before = MemberChecks.Links(a, "field").First();
        getter.ReturnType = module.TypeSystem.Int64;
        Expect(MemberChecks.Links(a, "field").First().Signature != before.Signature, "getter signature");
        static byte[] Database(params long[] addresses)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            writer.Write(1129860437);
            writer.Write(1);
            writer.Write(0L);
            foreach (var value in addresses)
            {
                writer.Write(value);
                writer.Write(12L);
                writer.Write(1);
                writer.Write(0);
            }
            return buffer.ToArray();
        }
        var ranges = new SortedSet<(int, int)> { (0, 2), (2, 4) };
        var baseline = Database(1, 2, 3, 4);
        var reordered = Database(2, 1, 4, 3);
        reordered[36] = 9;
        Equivalence.CompareXrefs(baseline, reordered, ranges);
        passed++;
        foreach (var bad in new[] { Database(1, 3, 2, 4), Database(1, 1, 3, 4), baseline[..^1] })
        {
            try { Equivalence.CompareXrefs(baseline, bad, ranges); throw new Exception("bad xref accepted"); }
            catch (InvalidDataException) { passed++; }
        }
        Console.WriteLine($"passed={passed}");
    }
}
