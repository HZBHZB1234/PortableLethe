using Iced.Intel;
using Mono.Cecil;

// Narrow Windows x64 probe for the old HttpApiSchema ctor contract. Reject
// unfamiliar codegen instead of assigning the first two strings by position.
static class Schema
{
    public const string Owner = "Server.HttpApiSchema";
    public static readonly string[] Parameters = { "System.String", "System.String", "System.Int64", "DelegateEventString", "System.String", "System.Boolean" };

    public static int Hex(ICustomAttributeProvider item, string attribute, string key)
    {
        var a = item.CustomAttributes.Single(x => x.AttributeType.FullName == "Cpp2ILInjected." + attribute + "Attribute");
        return Convert.ToInt32((string)a.Fields.Single(x => x.Name == key).Argument.Value, 16);
    }

    public static Dictionary<string, string> Resolve(TypeDefinition t, string ga)
    {
        var ctor = t.Methods.Single(m => m.Name == ".ctor" && !m.IsStatic &&
            m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(Parameters));
        var fields = t.Fields.Where(f => !f.IsStatic).ToDictionary(f => Hex(f, "FieldOffset", "Offset"));
        using var input = File.OpenRead(ga);
        input.Position = Hex(ctor, "Address", "Offset");
        using var reader = new BinaryReader(input);
        var bytes = reader.ReadBytes(Math.Min(1024, Hex(ctor, "Address", "Length")));
        var result = new Dictionary<string, string>();
        foreach (var (name, offset) in Stores(bytes))
        {
            var f = fields[offset];
            if (!f.IsPrivate || f.FieldType.FullName != "System.String") throw new InvalidDataException(name);
            result.Add(name, f.Name);
        }
        var response = fields.Values.Single(f => f.IsPrivate && f.FieldType.FullName == "DelegateEventString" && f.FieldType.Scope.Name == "ProjectMoon.DelegateCollection" && ctor.Parameters[3].ParameterType.Scope.Name == f.FieldType.Scope.Name);
        result.Add("_responseEvent", response.Name);
        result.Add("_packetId", fields.Values.Single(f => f.IsPrivate && f.FieldType.FullName == "System.Int64").Name);
        result.Add("_uuid", fields.Values.Single(f => f.IsPrivate && f.FieldType.FullName == "System.String" && !result.ContainsValue(f.Name)).Name);
        return result;
    }

    public static Dictionary<string, int> Stores(byte[] bytes)
    {
        var decoder = Decoder.Create(64, bytes);
        var saved = new Dictionary<Register, Register>();
        var stores = new Dictionary<string, int>();
        var branches = new List<ulong>();
        var boundaries = new HashSet<ulong>();
        var info = new InstructionInfoFactory();
        bool prologue = true;
        while (decoder.IP < (ulong)bytes.Length)
        {
            var ins = decoder.Decode();
            boundaries.Add(ins.IP);
            if (ins.IsInvalid || ins.FlowControl is not (FlowControl.Next or FlowControl.Call or FlowControl.ConditionalBranch)) break;
            if (ins.FlowControl == FlowControl.ConditionalBranch) branches.Add(ins.NearBranchTarget);
            if (ins.FlowControl != FlowControl.Next) prologue = false;
            // Only accept direct saves of incoming this, url and requestJson
            // in non-volatile registers before any control transfer.
            foreach (var use in info.GetInfo(ins).GetUsedRegisters())
            {
                if (use.Access is OpAccess.Read or OpAccess.CondRead) continue;
                var reg = use.Register.GetFullRegister();
                if (saved.ContainsKey(reg) || (prologue && reg is Register.RCX or Register.RDX or Register.R8))
                    throw new InvalidDataException("Constructor register overwritten");
            }
            if (ins.Mnemonic != Mnemonic.Mov || ins.Op1Kind != OpKind.Register) continue;
            if (prologue && ins.Op0Kind == OpKind.Register &&
                ins.Op0Register is Register.RBX or Register.RBP or Register.RSI or Register.RDI or Register.R12 or Register.R13 or Register.R14 or Register.R15 &&
                ins.Op1Register is Register.RCX or Register.RDX or Register.R8)
                saved.Add(ins.Op0Register, ins.Op1Register);
            if (ins.Op0Kind != OpKind.Memory || ins.MemoryIndex != Register.None ||
                saved.GetValueOrDefault(ins.MemoryBase) != Register.RCX) continue;
            var arg = saved.GetValueOrDefault(ins.Op1Register);
            if (arg is not (Register.RDX or Register.R8)) break;
            stores.Add(arg == Register.RDX ? "_url" : "_requestJson", checked((int)ins.MemoryDisplacement64));
            // No conditional jump may bypass either store.
            if (branches.Any(ip => ip > ins.IP)) break;
            if (stores.Count == 2 && stores.Values.Distinct().Count() == 2 && branches.All(boundaries.Contains)) return stores;
        }
        throw new InvalidDataException("Unproven HttpApiSchema constructor stores");
    }
}
