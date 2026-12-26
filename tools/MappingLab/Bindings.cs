using Mono.Cecil;
using Mono.Cecil.Cil;

// Follow a proxy accessor to the pointer it actually loads and then to the
// IL2CPP lookup in the owning type initializer. Never infer identity by index.
static class Bindings
{
    public static string? Identity(MethodDefinition? method, bool field)
    {
        if (method?.HasBody != true) return null;
        var type = method.DeclaringType;
        var prefix = field ? "NativeFieldInfoPtr_" : "NativeMethodInfoPtr_";
        var body = method.Body;
        if (!field && method.HasGenericParameters)
        {
            var store = body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld).Select(i => i.Operand)
                .OfType<FieldReference>().SingleOrDefault(f => f.Name == "Pointer" &&
                    f.DeclaringType.GetElementType().Name.StartsWith("MethodInfoStoreGeneric_", StringComparison.Ordinal));
            var nested = type.NestedTypes.SingleOrDefault(t => t.FullName == store?.DeclaringType.GetElementType().FullName);
            var init = nested?.Methods.SingleOrDefault(m => m.Name == ".cctor");
            if (init?.HasBody != true || !init.Body.Instructions.Any(i => i.OpCode == OpCodes.Stsfld &&
                i.Operand is FieldReference f && f.Name == "Pointer" && f.DeclaringType.GetElementType().FullName == nested!.FullName)) return null;
            body = init.Body;
        }
        var loads = body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld)
            .Select(i => i.Operand).OfType<FieldReference>()
            .Where(f => f.DeclaringType.GetElementType().FullName == type.FullName && f.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(f => f.Name).Distinct().ToArray();
        if (loads.Length != 1) return null;
        var ctor = type.Methods.SingleOrDefault(m => m.Name == ".cctor");
        if (ctor?.HasBody != true) return null;
        var writes = ctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f &&
            f.DeclaringType.GetElementType().FullName == type.FullName && f.Name == loads[0]).ToArray();
        if (writes.Length != 1) return null;
        var call = writes[0].Previous;
        if (call?.OpCode != OpCodes.Call || call.Operand is not MethodReference api ||
            api.DeclaringType.FullName != "Il2CppInterop.Runtime.IL2CPP" ||
            api.Name != (field ? "GetIl2CppField" : "GetIl2CppMethodByToken")) return null;
        var arg = call.Previous;
        if (field && arg.OpCode == OpCodes.Ldstr) return (string)arg.Operand;
        if (!field && arg.OpCode == OpCodes.Ldc_I4 && arg.Operand is int token && token >> 24 == 6) return $"0x{token:X}";
        return null;
    }

    public static string? Field(PropertyDefinition p)
    {
        var id = Identity(p.GetMethod, true);
        return id != null && (p.SetMethod == null || Identity(p.SetMethod, true) == id) ? id : null;
    }
}
