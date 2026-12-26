using System.Collections;
using System.Reflection;
using AsmResolver.DotNet;
using Il2CppInterop.Common;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Contexts;
using Il2CppInterop.Generator.Extensions;
using Il2CppInterop.Generator.MetadataAccess;
using Il2CppInterop.Generator.Passes;

// One worker process per run. This adapter depends on the exact generator
// layout and must never be used for an untested binary.
internal sealed class SinglePass
{
    const string Supported = "95364BF2686F50D114784E482A0E78C472F6A649D07EA31A075328B2B756899D";
    public static bool Available => BuildStamp.Hash(typeof(GeneratorOptions).Assembly.Location) == Supported;

    readonly DraftPlan plan;
    readonly GeneratorOptions options;
    readonly Dictionary<Intent, Rename> bound = new();

    SinglePass(DraftPlan plan, GeneratorOptions options)
    {
        this.plan = plan;
        this.options = options;
    }

    void Add(Intent request, string key, string? id = null)
    {
        var row = request.Bind(key, id ?? request.Identity);
        options.RenameMap.Add(row.Key, row.Target);
        bound.Add(request, row);
    }

    void Types(RewriteGlobalContext context, AssemblyRewriteContext assembly)
    {
        var convert = typeof(Pass10CreateTypedefs).GetMethod("GetConvertedTypeName",
            BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingMethodException("GetConvertedTypeName");
        var originals = assembly.OriginalAssembly.ManifestModule!.TopLevelTypes.ToLookup(t => t.FullName);
        foreach (var request in plan.Requests.Where(x => x.Kind == RenameKind.Type))
        {
            var type = originals[request.Identity].Single();
            if (type.DeclaringType != null || !type.Name.IsObfuscated(options))
                throw new InvalidDataException("Unexpected type " + type.FullName);
            var result = ((string?, string))convert.Invoke(null, new object?[] { context, type, null })!;
            Add(request, type.Namespace + "." + result.Item2);
        }
    }

    // Restrict the field preview to the private instance fields in our
    // contract. Count all matching siblings in their original declaration order.
    void FieldsAndProperties(AssemblyRewriteContext assembly)
    {
        foreach (var pair in plan.Selected)
        {
            var type = assembly.GetTypeByName(pair.Raw);
            if (type.NewType.FullName != pair.Target) throw new InvalidDataException("Type rename failed " + pair.Raw);
            var requests = plan.Requests.Where(x => x.Owner == pair).ToArray();
            if (requests.Any(x => x.Kind == RenameKind.Field))
            {
                var counts = new Dictionary<string,int>();
                foreach (var field in type.OriginalType.Fields)
                {
                    if (!field.IsPrivate || field.IsStatic || !field.Name.IsObfuscated(options)) continue;
                    var name = assembly.RewriteTypeRef(field.Signature!.FieldType).GetUnmangledName(type.OriginalType);
                    var count = counts.GetValueOrDefault(name);
                    counts[name] = count + 1;
                    var request = requests.SingleOrDefault(x => x.Kind == RenameKind.Field && x.Identity == field.Name);
                    if (request != null) Add(request, $"field_Private_{name}_{count}");
                }
            }
            if (requests.Any(x => x.Kind == RenameKind.Property))
            {
                var counts = new Dictionary<string,int>();
                foreach (var property in type.OriginalType.Properties)
                {
                    if (!property.Name.IsObfuscated(options)) continue;
                    var name = assembly.RewriteTypeRef(property.Signature!.ReturnType).GetUnmangledName(type.OriginalType);
                    var count = counts.GetValueOrDefault(name);
                    counts[name] = count + 1;
                    if (property.GetMethod == null) continue;
                    var token = Token(property.GetMethod);
                    var request = requests.SingleOrDefault(x => x.Kind == RenameKind.Property && x.Identity == token);
                    if (request != null) Add(request, $"prop_{name}_{count}");
                }
            }
        }
    }

    static string Token(MethodDefinition method) => $"0x{method.ExtractToken():X}";
    static string Signature(MethodDefinition method) => method.Signature!.ReturnType.FullName +
        "(" + string.Join(",", method.Parameters.Select(p => p.ParameterType.FullName)) + ")";

    void Methods(AssemblyRewriteContext assembly)
    {
        var unmangle = typeof(MethodRewriteContext).GetMethod("UnmangleMethodNameWithSignature",
            BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException("UnmangleMethodNameWithSignature");
        var callers = typeof(Pass16ScanMethodRefs).GetField("MapOfCallers",
            BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary
            ?? throw new MissingFieldException("MapOfCallers");
        foreach (var request in plan.Requests.Where(x => x.Kind == RenameKind.Method))
        {
            var type = assembly.GetTypeByName(request.Owner.Raw);
            var method = type.Methods.Single(m =>
            {
                var original = m.OriginalMethod;
                if (request.Signature == null) return Token(original) == request.Identity;
                if (original.IsConstructor || original.IsStatic || Signature(original) != request.Signature) return false;
                return !request.RequireCaller || callers[m.Rva] is ICollection { Count: > 0 };
            });
            var token = Token(method.OriginalMethod);
            if (!method.OriginalNameObfuscated || token == "0x0") throw new InvalidDataException(request.Target);
            Add(request, (string)unmangle.Invoke(method, null)!, token);
        }
    }

    public static void Run(GeneratorOptions options, string root, GenerationTrace trace)
    {
        if (!Available || options.RenameMap.Count != 0 || options.GameAssemblyPath == null || options.UnityBaseLibsDir == null)
            throw new NotSupportedException("Unsupported single-pass configuration");
        var dummy = Path.Combine(root, "Assembly-CSharp.dll");
        var pairs = Path.Combine(root, "pairs.json");
        Structures.Run(new[] { "match-dummy", Path.Combine(AppContext.BaseDirectory, "seed.gz"), dummy, pairs });
        var plan = DraftPlan.Read(pairs, dummy, options.GameAssemblyPath);
        var names = new SinglePass(plan, options);
        trace.Mark("draft.identities");

        using var host = Il2CppInteropGenerator.Create(options).AddLogger(trace.Logger);
        host.Start();
        using var game = new AssemblyMetadataAccess(options.Source!);
        using var context = new RewriteGlobalContext(options, game,
            new AssemblyMetadataAccess(Directory.EnumerateFiles(options.UnityBaseLibsDir, "*.dll")));
        var assembly = context.GetAssemblyByName("Assembly-CSharp");
        trace.Mark("context");
        void Step(string label, Action<RewriteGlobalContext> run)
        {
            run(context);
            trace.Mark(label);
        }

        Step("05.rename-groups", Pass05CreateRenameGroups.DoPass);
        names.Types(context, assembly);
        trace.Mark("draft.types");
        Step("10.types", Pass10CreateTypedefs.DoPass);
        Step("11.specifics", Pass11ComputeTypeSpecifics.DoPass);
        Step("12.fill", Pass12FillTypedefs.DoPass);
        Step("13.constraints", Pass13FillGenericConstraints.DoPass);
        names.FieldsAndProperties(assembly);
        trace.Mark("draft.fields-properties");
        Step("15.members", Pass15GenerateMemberContexts.DoPass);
        Step("16.scan", c => Pass16ScanMethodRefs.DoPass(c, options));
        names.Methods(assembly);
        var rows = plan.Requests.Select(r => names.bound[r]).ToArray();
        plan.Save(Path.Combine(root, "draft"), options.GameAssemblyPath, rows);
        trace.Mark("draft.methods-save");
        Step("18.finalize", Pass18FinalizeMethodContexts.DoPass);
        Step("19.parameters", Pass19CopyMethodParameters.DoPass);
        Step("20.initializers", Pass20GenerateStaticConstructors.DoPass);
        Step("21.struct-fields", Pass21GenerateValueTypeFields.DoPass);
        Step("22.enums", Pass22GenerateEnums.DoPass);
        Step("23.pointer-ctors", Pass23GeneratePointerConstructors.DoPass);
        Step("25.struct-ctors", Pass25GenerateNonBlittableValueTypeDefaultCtors.DoPass);
        Step("30.generic-stores", Pass30GenerateGenericMethodStoreConstructors.DoPass);
        Step("40.accessors", Pass40GenerateFieldAccessors.DoPass);
        Step("50.methods", Pass50GenerateMethods.DoPass);
        Step("60.conversions", Pass60AddImplicitConversions.DoPass);
        Step("61.awaiters", Pass61ImplementAwaiters.DoPass);
        Step("70.properties", Pass70GenerateProperties.DoPass);
        Step("79.unstrip-types", Pass79UnstripTypes.DoPass);
        Step("80.unstrip-fields", Pass80UnstripFields.DoPass);
        Step("80.unstrip-methods", Pass80UnstripMethods.DoPass);
        Step("81.unstrip-bodies", Pass81FillUnstrippedMethodBodies.DoPass);
        Step("89.xrefs", c => Pass89GenerateMethodXrefCache.DoPass(c, options));
        Step("90.write", c => Pass90WriteToDisk.DoPass(c, options));
        Step("91.method-map", c => Pass91GenerateMethodPointerMap.DoPass(c, options));
    }
}
