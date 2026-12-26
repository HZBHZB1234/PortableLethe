using Doorstop;
using PortableLethe.Shim.Metadata;

static void Require(bool ok, string item)
{
    if (!ok) throw new Exception(item);
    Console.WriteLine("PASS " + item);
}

static void Reject(Action act, string item)
{
    try { act(); }
    catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException)
    {
        Console.WriteLine("PASS refused " + item);
        return;
    }
    throw new Exception("Unexpected success: " + item);
}

if (args.Length == 0)
{
    var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pl-mapping-" + Guid.NewGuid().ToString("N"))).FullName;
    var p = CachePaths.Detect(temp);
    var cfg = Path.Combine(Directory.CreateDirectory(Path.Combine(p.BepInExDir, "config")).FullName, "BepInEx.cfg");
    var flag = Path.Combine(Directory.CreateDirectory(p.ConfigDir).FullName, "mapping.enabled");
    var config = "[IL2CPP]\nUpdateInteropAssemblies = false\nScanMethodRefs = true\nUnhollowerDeobfuscationRegex =\n" +
        "GlobalMetadataPath = {BepInEx}/decrypted-metadata.dat\nIL2CPPInteropAssembliesPath = " + MappingBoot.ManagedPath;
    bool Enabled() => MappingBoot.CheckConfig(p, Array.Empty<string>());
    Require(!Enabled(), "unmanaged installation");
    Require(MappingBoot.Profile("official") == "official" && MappingBoot.Profile(null) == "private" &&
        MappingBoot.Profile("vanilla") == "vanilla", "launch profiles");
    File.WriteAllText(cfg, config);
    Reject(() => Enabled(), "managed path without marker");
    File.WriteAllText(flag, "v1");
    Require(Enabled(), "managed installation");
    Reject(() => MappingBoot.CheckConfig(p, new[] { "--unhollowed-path", "elsewhere" }), "path override");
    foreach (var bad in new[] { config + "\nScanMethodRefs=true", config.Replace("false", "true"),
        config.Replace("Regex =", "Regex = custom"), config.Replace("decrypted-", "other-"),
        config.Replace("IL2CPPInteropAssembliesPath", "il2cppinteropassembliespath"), config.Replace("[IL2CPP]", "[Other]"), config.Replace("ScanMethodRefs = true", "ScanMethodRefs = false") })
    {
        File.WriteAllText(cfg, bad);
        Reject(() => Enabled(), "custom config");
        Require(File.ReadAllText(cfg) == bad, "config unchanged");
    }
    // The fast path must neither require nor invalidate on changes to plugins.
    var state = Directory.CreateDirectory(Path.Combine(p.StateDir, "mapping")).FullName;
    var inventory = new InteropStore(state);
    string env = new string('A', 64), gaHash = new string('B', 64), mdHash = new string('C', 64);
    var mapFile = Path.Combine(Directory.CreateDirectory(Path.Combine(state, "mapping-v1")).FullName, env + ".json");
    var app = Directory.CreateDirectory(Path.Combine(p.RootDir, "mapping")).FullName;
    var runtimeDir = Directory.CreateDirectory(Path.Combine(temp, "dotnet")).FullName;
    var hostFile = Path.Combine(app, "PortableLethe.Mapping.Host.exe");
    var clrFile = Path.Combine(runtimeDir, "coreclr.dll");
    var draftDir = Directory.CreateDirectory(Path.Combine(state, "builds", env, "draft")).FullName;
    Directory.CreateDirectory(Path.Combine(p.BepInExDir, "core"));
    Directory.CreateDirectory(Path.Combine(p.BepInExDir, "unity-libs"));
    Directory.CreateDirectory(inventory.Active);
    var proxy = Path.Combine(inventory.Active, "Assembly-CSharp.dll");
    var gaFile = Path.Combine(temp, "GameAssembly.dll");
    foreach (var file in new[] { mapFile, proxy, gaFile, hostFile, clrFile, p.Artifact, Path.Combine(temp, "UnityPlayer.dll"),
        Path.Combine(app, "seed.gz"), Path.Combine(app, "worker.dll"), Path.Combine(draftDir, "candidate.csv.gz"),
        Path.Combine(inventory.Active, InteropStore.Receipt), Path.Combine(inventory.Active, "MethodXrefScanCache.db"),
        Path.Combine(inventory.Active, "MethodAddressToToken.db") })
        File.WriteAllText(file, "ok");
    void Mark() => PortableLethe.Mapping.ReadyState.Publish(temp, "private", gaHash, mdHash, env, mapFile,
        PortableLethe.Mapping.ReadyState.Inputs(temp));
    bool Hit() => PortableLethe.Mapping.ReadyState.Matches(temp, "private", gaHash, mdHash);
    Require(!Hit(), "no success record");
    var stamp = Path.Combine(inventory.Active, "assembly-hash.txt");
    Reject(Mark, "ready without manager stamp");
    BepInExStamp.Write(inventory.Active, new string('a', 32));
    Mark();
    Require(Hit(), "fast path");
    File.AppendAllText(hostFile, "updated");
    Require(!Hit(), "mapping host changed");
    Mark();
    File.AppendAllText(clrFile, "updated");
    Require(!Hit(), "CoreCLR changed");
    Mark();
    var stampTime = File.GetLastWriteTimeUtc(stamp);
    File.WriteAllText(stamp, new string('b', 32));
    File.SetLastWriteTimeUtc(stamp, stampTime);
    Require(!Hit(), "manager stamp content changed");
    File.Delete(stamp);
    Require(!Hit(), "manager stamp missing");
    var managerMap = Path.Combine(p.BepInExDir, "DeobfuscationMap.csv.gz");
    var managerLib = Path.Combine(Directory.CreateDirectory(Path.Combine(state, "unity-libs")).FullName, "测试.dll");
    var managerCore = Path.Combine(p.BepInExDir, "core");
    var self = typeof(InteropStore).Assembly;
    foreach (var dll in new[] { "Il2CppInterop.Generator.dll", "Cpp2IL.Core.dll" })
        File.Copy(self.Location, Path.Combine(managerCore, dll));
    string Expected(string input) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
        System.Text.Encoding.UTF8.GetBytes(input + self.GetName().Version + self.GetName().Version))).ToLowerInvariant();
    File.WriteAllText(Path.Combine(p.BepInExDir, "unity-libs", "unrelated.dll"), "ignored");
    Require(BepInExStamp.Compute(temp) == Expected("ok"), "manager base path and assembly versions");
    BepInExStamp.Write(inventory.Active, BepInExStamp.Compute(temp));
    Mark();
    File.WriteAllText(managerMap, "map");
    Require(!Hit(), "manager map added");
    Mark();
    File.WriteAllText(managerLib, "lib");
    Require(!Hit(), "manager library added");
    var expected = Expected("ok测试.dlllibmap");
    Require(BepInExStamp.Compute(temp) == expected, "manager UTF-8 filename, library and rename map order");
    BepInExStamp.Write(inventory.Active, expected);
    Require(File.ReadAllBytes(stamp).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(expected)), "raw lowercase stamp, no BOM or newline");
    Mark();
    File.Delete(managerMap);
    Require(!Hit(), "manager map removed");
    Mark();
    Require(!PortableLethe.Mapping.ReadyState.Matches(temp, "official", gaHash, mdHash), "mode isolation");
    Require(!PortableLethe.Mapping.ReadyState.Matches(temp, "private", mdHash, mdHash), "different build");
    File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(p.BepInExDir, "plugins")).FullName, "bad.dll"), "invalid");
    Require(Hit(), "ignore installed plugins");
    File.WriteAllText(Path.Combine(app, "official.dat"), "new");
    Require(!Hit(), "new official resource");
    Mark();
    File.SetLastWriteTimeUtc(gaFile, DateTime.UtcNow.AddMinutes(-10));
    Require(!Hit(), "GA timestamp");
    Mark();
    File.AppendAllText(proxy, "changed");
    Require(!Hit(), "modified proxy");
    Mark();
    File.WriteAllText(Path.Combine(state, "pending.json"), "{}");
    Require(!Hit(), "pending swap");
    File.Delete(Path.Combine(state, "pending.json"));
    File.AppendAllText(mapFile, "updated");
    Require(!Hit(), "selection changed");
    Mark();
    File.WriteAllText(Path.Combine(state, "ready-private.v1"), "partial");
    Require(!Hit(), "truncated success record");
    var store = new InteropStore(temp);
    string Slot(string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, name)).FullName;
        foreach (var f in new[] { "Assembly-CSharp.dll", "MethodXrefScanCache.db", "MethodAddressToToken.db" })
            File.WriteAllText(Path.Combine(dir, f), name);
        var id = InteropStore.Id(name);
        store.Publish(id, dir);
        return id;
    }
    var a = Slot("old");
    var b = Slot("next");
    store.Activate(a);
    Directory.Move(store.Active, Path.Combine(temp, "slots", a));
    File.WriteAllText(Path.Combine(temp, "pending.json"), System.Text.Json.JsonSerializer.Serialize(new { Old = a, Next = b }));
    store = new InteropStore(temp);
    Require(store.Find(a) == store.Active, "interrupted promotion recovers old slot");
    store.Activate(b);
    Require(store.Find(b) == store.Active, "new slot activated");
    store.Activate(a);
    Require(store.Find(a) == store.Active, "old slot restored");
    BepInExStamp.Write(store.Active, expected);
    Require(store.Find(a) == store.Active, "legacy slot accepts manager stamp");
    store.Activate(b);
    store.Activate(a);
    Require(File.ReadAllText(Path.Combine(store.Active, "assembly-hash.txt")) == expected, "rollback preserves stamp");
    File.WriteAllText(Path.Combine(store.Active, "custom.dll"), "user");
    Reject(() => store.Activate(b), "unowned file");
    Require(File.ReadAllText(Path.Combine(store.Active, "custom.dll")) == "user", "unowned file retained");
    return;
}

// Read-only compatibility check against the value reported by InteropManager.
if (args.Length == 3 && args[0] == "check-stamp")
{
    var actual = BepInExStamp.Compute(Path.GetFullPath(args[1]));
    Require(actual == args[2], "InteropManager hash " + actual);
    return;
}

// Integration fixtures only. The test root must be a prepared copy without a game executable.
var root = Path.GetFullPath(args[1]);
if (!File.Exists(Path.Combine(root, ".mapping-test-root")) || Directory.GetFiles(root, "*.exe").Length != 0)
    throw new Exception("Expected isolated test fixture");
var paths = CachePaths.Detect(root);
var ga = BuildStamp.Hash(paths.GameAssembly);
var md = BuildStamp.Hash(paths.Artifact);
if (args[0] == "forward-check")
{
    MappingBoot.Prepare(paths, new EnsureResult { GaSha256 = ga, ArtifactSha256 = md }, args[2], Console.WriteLine);
    Require(File.Exists(Path.Combine(paths.StateDir, "mapping", "interop", InteropStore.Receipt)), "Shim worker handoff (no BepInEx launch)");
    return;
}
if (args[0] is not ("import" or "fallback-check")) throw new ArgumentException();
int fixtureCalls = 0;
void CopyFiles(string source, string dest)
{
    Directory.CreateDirectory(dest);
    foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
}
void FromFixture(string runtime, string[] input)
{
    fixtureCalls++;
    if (input.Length == 5)
    {
        CopyFiles(Path.Combine(root, "probe", "draft"), Path.Combine(input[4], "draft"));
        return;
    }
    var source = Path.GetFullPath(args[3]);
    var stub = Path.Combine(source, "run.json");
    if (File.Exists(stub))
    {
        var run = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(stub)).RootElement;
        Require(run.GetProperty("GaSha256").GetString() == ga && run.GetProperty("ArtifactSha256").GetString() == md &&
            run.GetProperty("Stamp").GetProperty("Map").GetString() == BuildStamp.Hash(input[5]), "fixture binding");
    }
    else Require(BuildStamp.Hash(input[5]) == BuildStamp.Hash(Path.Combine(root, "probe", "draft", "candidate.csv.gz")), "local map binding");
    CopyFiles(Path.Combine(source, "proxies"), Path.Combine(input[4], "proxies"));
    File.Copy(Path.Combine(source, "Assembly-CSharp.dll"), Path.Combine(input[4], "Assembly-CSharp.dll"));
}
if (args[0] == "fallback-check")
{
    bool attempted = false;
    void Interrupted(string runtime, string[] input)
    {
        attempted = true;
        Directory.CreateDirectory(input[4]);
        File.WriteAllText(Path.Combine(input[4], "unfinished"), "must not be published");
        throw new IOException("fixture interruption");
    }
    Preparation.Run(root, args[2], ga, md, false, FromFixture, Interrupted);
    var output = Path.Combine(paths.StateDir, "mapping", "interop");
    Require(attempted && fixtureCalls == 2, "failed single pass retried using both legacy stages");
    Require(File.Exists(Path.Combine(output, InteropStore.Receipt)) && !File.Exists(Path.Combine(output, "unfinished")),
        "only validated legacy result activated");
}
else Preparation.Run(root, args[2], ga, md, false, FromFixture);
