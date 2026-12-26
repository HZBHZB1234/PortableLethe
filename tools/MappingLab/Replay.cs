using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mono.Cecil;
using PortableLethe.Mapping;

// Offline comparison of two completed, isolated cold runs. The temporary
// evidence has already passed MappingLab verify. Never read installed proxies.
static class Replay
{
    sealed record RunInfo(string GaSha256, string ArtifactSha256, string Unity, BuildStamp Stamp, string Mask);
    static RunInfo Info(string path) => JsonSerializer.Deserialize<RunInfo>(
        File.ReadAllBytes(Path.Combine(path, "run.json"))) ?? throw new InvalidDataException(path);
    static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static int Run(string[] args)
    {
        if (args.Length < 8)
            throw new ArgumentException("replay cacheRoot GameAssembly.dll draftDir mappedRun resources.dat officialRun plugin.dll ...");
        var draft = args[3];
        var map = Path.Combine(draft, "candidate.csv.gz");
        var local = Info(args[4]);
        var official = Info(args[6]);
        var stamp = BuildStamp.Require(args[2], map);
        if (local.Stamp != stamp || local.GaSha256 != stamp.GameAssembly || local.Mask != stamp.Pattern ||
            official.GaSha256 != local.GaSha256 || official.Mask != local.Mask ||
            official.ArtifactSha256 != local.ArtifactSha256 || official.Unity != local.Unity ||
            official.Stamp == null || official.Stamp with { Map = stamp.Map } != stamp)
            throw new InvalidDataException("Different builds or generator settings");

        var plugins = args.Skip(7).ToArray();
        var pluginId = Digest(string.Join("\n", plugins.Select(BuildStamp.Hash).OrderBy(x => x, StringComparer.Ordinal)));
        var env = Digest(string.Join("\n", local.ArtifactSha256, local.Unity, stamp.Generator));
        var scope = new MappingScope(stamp.GameAssembly, Digest(env + ":" + pluginId), PlayMode.Modded, local.Mask, true);
        var cache = new MappingCache(args[1], scope);
        var evidence = JsonSerializer.Deserialize<Rename[]>(File.ReadAllBytes(Path.Combine(draft, "evidence.json")))!;

        if (!Audit.Critical.All(name => evidence.Any(r => !r.Key.Contains("::") && r.Target == name)))
            throw new InvalidDataException("Incomplete local evidence");

        bool Validate(byte[] bytes, string path, BuildStamp expected)
        {
            if (Convert.ToHexString(SHA256.HashData(bytes)) != expected.Map) return false;
            using var module = ModuleDefinition.ReadModule(Path.Combine(path, "proxies", "Assembly-CSharp.dll"));
            foreach (var item in evidence.Where(x => !x.Key.Contains("::")))
            {
                if (module.GetType(item.Target) is not { } type || Audit.Native(type) != item.Identity) return false;
            }
            var schema = module.GetType(Schema.Owner);
            foreach (var name in new[] { "_url", "_requestJson", "_responseEvent" })
            {
                var id = evidence.Single(r => r.Target == name && r.Key.StartsWith(Schema.Owner + "::field_", StringComparison.Ordinal)).Identity;
                var prop = schema.Properties.SingleOrDefault(p => p.Name == name);
                var signature = name == "_responseEvent" ? "[ProjectMoon.DelegateCollection]DelegateEventString" : "[core]System.String";
                if (prop?.GetMethod == null || prop.GetMethod.IsStatic || prop.GetMethod.HasParameters ||
                    MemberChecks.TypeSignature(prop.GetMethod.ReturnType) != signature || MemberChecks.TypeSignature(prop.PropertyType) != signature ||
                    Bindings.Field(prop) != id) return false;
            }
            var refs = plugins.SelectMany(p => Verify.Plugin(p, module).References).ToArray();
            return refs.Length > 0 && refs.All(x => x.Status == "ok");
        }

        var first = cache.Temporary(stamp.GameAssembly, File.ReadAllBytes(map), data => Validate(data, args[4], stamp));
        if (first.Active == null) throw new InvalidDataException("Temporary replay failed: " + first.Reason);
        using var stream = File.OpenRead(args[5]);
        var decision = cache.Official(stream, data => Validate(data, args[6], official.Stamp));
        var restarted = new MappingCache(args[1], scope).Current();
        if (decision.Active == null || restarted.Active?.Id != decision.Active.Id ||
            restarted.Active.Official != decision.Active.Official) throw new InvalidDataException("Cache restart failed");
        Console.WriteLine($"initial={first.Reason} decision={decision.Reason} regenerate={decision.Regenerate} offlineOfficial={restarted.Active.Official} id={restarted.Active.Id}");
        return decision.Active.Official && decision.Reason is "official" or "unchanged" or "confirmed" ? 0 : 3;
    }
}
