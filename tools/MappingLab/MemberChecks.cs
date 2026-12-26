using Mono.Cecil;

record Link(string Kind, string Name, string Signature, string? Identity);

static class MemberChecks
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

    public static string MethodSignature(MethodReference m, bool native = false) =>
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
}
