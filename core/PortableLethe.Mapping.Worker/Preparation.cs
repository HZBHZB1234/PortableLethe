using System.Diagnostics;
using System.Text.Json;
using Mono.Cecil;
using PortableLethe.Mapping;

internal static class Preparation
{
    static string DigestFiles(IEnumerable<string> files) => InteropStore.Id(string.Join("\n",
        files.OrderBy(x => x, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + BuildStamp.Hash(f))));

    static void Generate(string runtime, string[] args)
    {
        var start = new ProcessStartInfo(runtime)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var arg in new[] { "--roll-forward", "Major", typeof(Preparation).Assembly.Location, "generate" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("Cannot start interop generator");
        child.WaitForExit();
        if (child.ExitCode != 0) throw new IOException("Generator failed: " + child.ExitCode);
    }

    public static void Run(string root, string mode, string gaHash, string mdHash, bool rollback,
        Action<string, string[]>? generate = null)
    {
        generate ??= Generate;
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
        var runtime = Path.Combine(pl, "runtime", "dotnet.exe");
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
                .Append(Path.Combine(home, "seed.gz")).Append(Path.Combine(root, "UnityPlayer.dll"));
            return InteropStore.Id(string.Join("|", gaHash, mdHash, unity, Generation.Mask, DigestFiles(dependencies)));
        }
        var env = EnvironmentId();
        var scope = new MappingScope(gaHash, env, profile, Generation.Mask, true);
        var cache = new MappingCache(state, scope);
        var work = Directory.CreateDirectory(Path.Combine(state, "builds", env)).FullName;
        var draft = Path.Combine(work, "draft");
        string Fresh() => Path.Combine(work, Guid.NewGuid().ToString("N"));
        if (!Directory.Exists(draft))
        {
            var probe = Fresh();
            Console.WriteLine("Generating native identities and placeholders");
            generate(runtime, inputs.Append(probe).ToArray());
            var fresh = Path.Combine(probe, "draft");
            BuildStamp.RequireHash(gaHash, Path.Combine(fresh, "candidate.csv.gz"));
            if (env != EnvironmentId()) throw new IOException("Inputs changed while probing");
            Directory.Move(fresh, draft);
        }
        var temporary = Path.Combine(draft, "candidate.csv.gz");
        BuildStamp.RequireHash(gaHash, temporary);
        var evidence = JsonSerializer.Deserialize<Rename[]>(File.ReadAllBytes(Path.Combine(draft, "evidence.json")))!;
        if (!Audit.Critical.All(n => evidence.Any(r => !r.Key.Contains("::") && r.Target == n)))
            throw new InvalidDataException("Incomplete draft");
        string Key(string id) => InteropStore.Id(env + ":" + id);
        string? validated = null;

        bool Check(byte[] bytes, bool official)
        {
            var key = Key(NamesSection.ContentId(bytes));
            var path = store.Find(key);
            bool fresh = path == null;
            if (fresh)
            {
                var output = Fresh();
                var gzip = output + ".csv.gz";
                using (var file = File.Open(gzip, FileMode.CreateNew, FileAccess.Write)) file.Write(bytes);
                Console.WriteLine($"Generating proxies official={official} key={key}");
                generate(runtime, inputs.Concat(new[] { output, gzip }).ToArray());
                path = Path.Combine(output, "proxies");
            }
            if (!Validate(path!, evidence, official)) return false;
            if (fresh)
            {
                if (env != EnvironmentId()) throw new IOException("Inputs changed during generation");
                path = store.Publish(key, path!);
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
                catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("Official preparation failed: " + ex.Message);
                    decision = cache.Current();
                }
            }
            if (decision.Active == null)
                decision = cache.Temporary(gaHash, File.ReadAllBytes(temporary), data => Check(data, false));
        }
        var active = decision.Active ?? throw new InvalidDataException("No usable mapping: " + decision.Reason);
        if (validated != Key(active.Id) && !Check(active.Gzip, active.Official))
            throw new InvalidDataException("Cached interop validation failed");
        if (original != ReadyState.Inputs(root))
            throw new IOException("Inputs changed before activation");
        store.Activate(Key(active.Id));
        ReadyState.Publish(root, mode, gaHash, mdHash, env, cache.StateFile, original);
        Console.WriteLine($"Ready: {mode} {decision.Reason} official={active.Official} id={active.Id}");
    }

    static bool Validate(string path, Rename[] evidence, bool official)
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(path, "Assembly-CSharp.dll"));
        foreach (var item in evidence.Where(x => !x.Key.Contains("::")))
            if (module.GetType(item.Target) is not { } type || Audit.Native(type) != item.Identity) return false;
        foreach (var row in evidence.Where(r => r.Key.Contains("::")))
        {
            if (official && !(row.Target is "_url" or "_requestJson" or "_responseEvent")) continue;
            var parts = row.Key.Split("::");
            var owner = module.GetType(parts[0]);
            if (owner == null || MemberChecks.Links(owner, MemberChecks.Kind(parts[1])).Count(l => l.Name == row.Target && l.Identity == row.Identity) != 1)
                return false;
        }
        var schema = module.GetType(Schema.Owner);
        foreach (var name in new[] { "_url", "_requestJson", "_responseEvent" })
        {
            if (!evidence.Any(r => r.Target == name && r.Key.StartsWith(Schema.Owner + "::field_", StringComparison.Ordinal))) return false;
            var prop = schema.Properties.SingleOrDefault(p => p.Name == name);
            var type = name == "_responseEvent" ? "[ProjectMoon.DelegateCollection]DelegateEventString" : "[core]System.String";
            if (prop?.GetMethod == null || prop.GetMethod.IsStatic || prop.GetMethod.HasParameters ||
                MemberChecks.TypeSignature(prop.PropertyType) != type || MemberChecks.TypeSignature(prop.GetMethod.ReturnType) != type) return false;
        }
        return true;
    }
}
