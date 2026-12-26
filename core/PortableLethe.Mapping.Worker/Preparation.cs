using System.Diagnostics;
using System.Text.Json;
using Mono.Cecil;
using PortableLethe.Mapping;

internal static class Preparation
{
    static string DigestFiles(IEnumerable<string> files) => InteropStore.Id(string.Join("\n",
        files.OrderBy(x => x, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + BuildStamp.Hash(f))));

    static void StartGenerator(string host, string[] args, string command)
    {
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = GenerationTrace.Progress,
            RedirectStandardError = GenerationTrace.Progress
        };
        if (GenerationTrace.Progress)
            start.StandardOutputEncoding = start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        start.ArgumentList.Add(command);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("Cannot start interop generator");
        static async Task Forward(StreamReader reader, TextWriter destination)
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                destination.WriteLine(line);
        }
        var streams = GenerationTrace.Progress
            ? Task.WhenAll(Forward(child.StandardOutput, Console.Out), Forward(child.StandardError, Console.Error))
            : Task.CompletedTask;
        child.WaitForExit();
        streams.GetAwaiter().GetResult();
        if (child.ExitCode != 0) throw new IOException("Generator failed: " + child.ExitCode);
    }

    public static void Run(string root, string mode, string gaHash, string mdHash, bool rollback,
        Action<string, string[]>? generate = null, Action<string, string[]>? generateSingle = null)
    {
        if (generate == null && SinglePass.Available && Environment.GetEnvironmentVariable("PL_MAPPING_LEGACY") != "1")
            generateSingle = (exe, inputs) => StartGenerator(exe, inputs, "generate-single");
        generate ??= (exe, inputs) => StartGenerator(exe, inputs, "generate");
        var profile = mode switch
        {
            "official" => PlayMode.Modded,
            "private" => PlayMode.Private,
            _ => throw new ArgumentException("Unexpected mode")
        };
        var bep = Path.Combine(root, "BepInEx");
        var pl = Path.Combine(root, "PortableLethe");
        var home = Path.Combine(pl, "mapping");
        var state = Directory.CreateDirectory(Path.Combine(pl, "state", "mapping")).FullName;
        using var gate = File.Open(Path.Combine(state, "worker.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        ReadyState.Invalidate(root, mode);
        var store = new InteropStore(state);
        var original = ReadyState.Inputs(root);
        var host = Path.Combine(home, ReadyState.WorkerHost);
        var ga = Path.Combine(root, "GameAssembly.dll");
        var metadata = Path.Combine(bep, "decrypted-metadata.dat");
        var libs = Path.Combine(bep, "unity-libs");
        var core = Path.Combine(bep, "core");
        var unity = FileVersionInfo.GetVersionInfo(Path.Combine(root, "UnityPlayer.dll")).ProductVersion?.Split(' ')[0]
            ?? throw new InvalidDataException("Missing Unity version");
        var inputs = new[] { ga, metadata, libs, unity };
        string EnvironmentId()
        {
            if (BuildStamp.Hash(ga) != gaHash || BuildStamp.Hash(metadata) != mdHash)
                throw new InvalidDataException("Shim metadata or GameAssembly fingerprint differs");
            var dependencies = new[] { core, libs, home }.SelectMany(d => Directory.GetFiles(d, "*.dll"))
                .Append(Path.Combine(home, "seed.gz")).Append(Path.Combine(root, "UnityPlayer.dll"))
                .Append(host).Append(Path.Combine(root, "dotnet", "coreclr.dll"));
            return InteropStore.Id(string.Join("|", gaHash, mdHash, unity, Generation.Mask, DigestFiles(dependencies)));
        }
        var env = EnvironmentId();
        var scope = new MappingScope(gaHash, env, profile, Generation.Mask, true);
        var cache = new MappingCache(state, scope);
        var work = Directory.CreateDirectory(Path.Combine(state, "builds", env)).FullName;
        var draft = Path.Combine(work, "draft");
        var proofDir = Path.Combine(work, "official-proof");
        string Temporary(string dir) => Path.Combine(dir, "candidate.csv.gz");
        string Fresh() => Path.Combine(work, Guid.NewGuid().ToString("N"));
        string Key(string id) => InteropStore.Id(env + ":" + id);
        string? validated = null;

        void CheckBuild()
        {
            if (original != ReadyState.Inputs(root) || env != EnvironmentId())
                throw new IOException("Inputs changed during generation");
        }

        // Publish no ready marker until the cache and active directory agree.
        // A failed experimental attempt is confined to its own fresh directory.
        void EnsureDraft()
        {
            if (Directory.Exists(draft)) return;
            if (generateSingle != null)
            {
                var output = Fresh();
                try
                {
                    Console.WriteLine("Generating temporary mapping and final proxies in one pass");
                    generateSingle(host, inputs.Append(output).ToArray());
                    GenerationTrace.Report("verify", 90);
                    var fresh = Path.Combine(output, "draft");
                    var rows = ReadDraft(fresh, gaHash);
                    var path = Path.Combine(output, "proxies");
                    if (!ValidateLocal(path, rows)) throw new InvalidDataException("Single-pass binding mismatch");
                    CheckBuild();
                    var key = Key(NamesSection.ContentId(File.ReadAllBytes(Temporary(fresh))));
                    if (store.Find(key) == null) store.Publish(key, path);
                    Directory.Move(fresh, draft);
                    return;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or BadImageFormatException or InvalidOperationException or JsonException)
                {
                    Console.Error.WriteLine("Single-pass unavailable: " + error.Message);
                    CheckBuild();
                }
            }
            var probe = Fresh();
            Console.WriteLine("Generating native identities and placeholders");
            generate(host, inputs.Append(probe).ToArray());
            var legacy = Path.Combine(probe, "draft");
            ReadDraft(legacy, gaHash);
            CheckBuild();
            Directory.Move(legacy, draft);
        }

        bool Check(byte[] bytes, bool official)
        {
            var key = Key(NamesSection.ContentId(bytes));
            var path = store.Find(key);
            string? output = null;
            if (path == null)
            {
                output = Fresh();
                var gzip = output + ".csv.gz";
                using (var file = File.Open(gzip, FileMode.CreateNew, FileAccess.Write)) file.Write(bytes);
                Console.WriteLine($"Generating proxies official={official} key={key}");
                generate(host, inputs.Concat(new[] { output, gzip }).ToArray());
                path = Path.Combine(output, "proxies");
            }
            GenerationTrace.Report("verify", 94);
            Proof? newProof = null;
            if (official)
            {
                // An official first install needs independent identity evidence,
                // but never needs the unrenamed proxy set or a local candidate.
                Proof proof;
                if (Directory.Exists(draft)) proof = Proof.FromRows(ReadDraft(draft, gaHash));
                else if (Directory.Exists(proofDir))
                    proof = JsonSerializer.Deserialize<Proof>(File.ReadAllBytes(Path.Combine(proofDir, "identities.json")))
                        ?? throw new InvalidDataException("Missing official proof");
                else if (output != null)
                    proof = newProof = Proof.FromDummy(output, ga);
                else return false;
                if (!proof.Validate(path)) return false;
            }
            else
            {
                if (!ValidateLocal(path, ReadDraft(draft, gaHash))) return false;
            }
            if (output != null)
            {
                CheckBuild();
                if (newProof != null)
                {
                    var staging = Directory.CreateDirectory(Fresh()).FullName;
                    Audit.Save(Path.Combine(staging, "identities.json"), newProof);
                    Directory.Move(staging, proofDir);
                }
                store.Publish(key, path);
            }
            validated = key;
            return true;
        }
        var decision = cache.Current();
        if (rollback)
        {
            decision = cache.Rollback(old => Check(old.Gzip, old.Official));
            if (decision.Reason != "rollback") throw new IOException(decision.Reason);
        }
        else
        {
            // Optional trusted local resource. No fetch and no use of installed game maps.
            var resource = Path.Combine(home, "official.dat");
            if (File.Exists(resource))
            {
                try
                {
                    using var stream = File.OpenRead(resource);
                    decision = cache.Official(stream, data => Check(data, true));
                    Console.WriteLine("Official: " + decision.Reason);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException or InvalidOperationException or JsonException)
                {
                    Console.Error.WriteLine("Official preparation failed: " + ex.Message);
                    decision = cache.Current();
                }
            }
            if (decision.Active == null)
            {
                EnsureDraft();
                decision = cache.Temporary(gaHash, File.ReadAllBytes(Temporary(draft)), data => Check(data, false));
            }
        }
        var active = decision.Active ?? throw new InvalidDataException("No usable mapping: " + decision.Reason);
        if (validated != Key(active.Id) && !Check(active.Gzip, active.Official))
            throw new InvalidDataException("Cached interop validation failed");
        var managerStamp = BepInExStamp.Compute(root);
        if (original != ReadyState.Inputs(root))
            throw new IOException("Inputs changed before activation");
        GenerationTrace.Report("activate", 97);
        store.Activate(Key(active.Id));
        BepInExStamp.Write(store.Active, managerStamp);
        if (original != ReadyState.Inputs(root))
            throw new IOException("Inputs changed during activation");
        ReadyState.Publish(root, mode, gaHash, mdHash, env, cache.StateFile, original);
        Console.WriteLine($"Ready: {mode} {decision.Reason} official={active.Official} id={active.Id}");
    }

    static Rename[] ReadDraft(string draft, string gaHash)
    {
        BuildStamp.RequireHash(gaHash, Path.Combine(draft, "candidate.csv.gz"));
        return JsonSerializer.Deserialize<Rename[]>(File.ReadAllBytes(Path.Combine(draft, "evidence.json")))
            ?? throw new InvalidDataException("Missing draft evidence");
    }

    sealed record Proof(Dictionary<string, string> Types, Dictionary<string, string> Fields)
    {
        public static Proof FromRows(Rename[] rows) => new(
            rows.Where(x => !x.Key.Contains("::")).ToDictionary(x => x.Target, x => x.Identity),
            rows.Where(x => x.Key.StartsWith(Schema.Owner + "::field_", StringComparison.Ordinal))
                .ToDictionary(x => x.Target, x => x.Identity));

        public static Proof FromDummy(string output, string ga)
        {
            var dummy = Path.Combine(output, "Assembly-CSharp.dll");
            var pairs = Path.Combine(output, "pairs.json");
            Structures.Run(new[] { "match-dummy", Path.Combine(AppContext.BaseDirectory, "seed.gz"), dummy, pairs });
            var plan = DraftPlan.Read(pairs, dummy, ga);
            return new(plan.Selected.ToDictionary(t => t.Target, t => t.Raw),
                plan.Requests.Where(r => r.Owner.Target == Schema.Owner && r.Kind == RenameKind.Field)
                    .ToDictionary(r => r.Target, r => r.Identity));
        }

        public bool Validate(string path)
        {
            using var module = ModuleDefinition.ReadModule(Path.Combine(path, "Assembly-CSharp.dll"));
            return Validate(module);
        }

        public bool Validate(ModuleDefinition module)
        {
            if (!Audit.Critical.All(Types.ContainsKey)) return false;
            foreach (var (name, raw) in Types)
                if (module.GetType(name) is not { } type || Audit.Native(type) != raw) return false;
            var schema = module.GetType(Schema.Owner);
            foreach (var name in new[] { "_url", "_requestJson", "_responseEvent" })
            {
                var prop = schema.Properties.SingleOrDefault(p => p.Name == name);
                var type = name == "_responseEvent" ? "[ProjectMoon.DelegateCollection]DelegateEventString" : "[core]System.String";
                if (prop?.GetMethod == null || prop.GetMethod.IsStatic || prop.GetMethod.HasParameters ||
                    !Fields.TryGetValue(name, out var id) || Bindings.Field(prop) != id ||
                    MemberChecks.TypeSignature(prop.PropertyType) != type || MemberChecks.TypeSignature(prop.GetMethod.ReturnType) != type)
                    return false;
            }
            return true;
        }
    }

    internal static bool ValidateLocal(string path, Rename[] evidence)
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(path, "Assembly-CSharp.dll"));
        if (!Proof.FromRows(evidence).Validate(module)) return false;
        foreach (var row in evidence.Where(r => r.Key.Contains("::")))
        {
            var parts = row.Key.Split("::");
            var owner = module.GetType(parts[0]);
            if (owner == null || MemberChecks.Links(owner, MemberChecks.Kind(parts[1])).Count(l => l.Name == row.Target && l.Identity == row.Identity) != 1)
                return false;
        }
        return true;
    }
}
