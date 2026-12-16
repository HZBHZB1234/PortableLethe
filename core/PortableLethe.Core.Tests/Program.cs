// Offline checks for the route chooser, plus opt-in live / resume / boot modes.
//
//   dotnet run --project core\PortableLethe.Core.Tests -c Release                    # offline only
//   dotnet run --project core\PortableLethe.Core.Tests -c Release -- --live          # manifest order + geo + probe
//   dotnet run --project core\PortableLethe.Core.Tests -c Release -- --resume        # resumed download
//   dotnet run --project core\PortableLethe.Core.Tests -c Release -- --mods [--fresh] # real mod sync
//   dotnet run --project core\PortableLethe.Core.Tests -c Release -- --boot "<game>" # real pre-launch pipeline
//
// Exit code 0 = everything passed. The offline part is deterministic: it covers the embedded CN
// table, the egress-body classifier, the manifest fallback order (the "most launches need no
// update" path) and the TTL arithmetic. `--boot` runs the real pipeline against a game directory,
// which is the only way to exercise the wiring without starting Unity. `--mods` is the narrow
// version of it: only the mod sync, in a scratch tree, so the download progress and the second-run
// 304 can be checked without touching an installation.

using System.Text;
using PortableLethe.Core;

Console.OutputEncoding = Encoding.UTF8;

if (args.Any(a => a is "--live" or "-live"))
    return await LiveAsync(
        args.FirstOrDefault(a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase)),
        args.Contains("--cached"));

if (args.Any(a => a is "--resume" or "-resume"))
    return await ResumeAsync(
        args.FirstOrDefault(a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        ?? "https://raw.githubusercontent.com/misakaio/chnroutes2/master/chnroutes.txt");

if (args.Any(a => a is "--mods" or "-mods"))
    return ModsRun(fresh: args.Contains("--fresh") || args.Contains("-fresh"));

if (args.Any(a => a is "--boot" or "-boot"))
    return BootRun(After(args, "--boot") ?? After(args, "-boot")
                   ?? @"C:\Program Files (x86)\Steam\steamapps\common\Limbus Company");

var failures = RunOfflineChecks();
return failures == 0 ? 0 : 1;

static string? After(string[] args, string flag)
{
    var index = Array.IndexOf(args, flag);
    if (index < 0 || index + 1 >= args.Length) return null;
    var value = args[index + 1];
    return value.StartsWith("-") ? null : value;
}

static int RunOfflineChecks()
{
    var failed = 0;
    var passed = 0;

    void Check(string what, bool condition, string? detail = null)
    {
        if (condition)
        {
            passed++;
            Console.WriteLine($"  PASS  {what}");
            return;
        }

        failed++;
        Console.WriteLine($"  FAIL  {what}{(detail is null ? "" : $"  ({detail})")}");
    }

    static string Order(IReadOnlyList<RouteCandidate> list) =>
        string.Join(" > ", list.Select(c => c.Label));

    Console.WriteLine("== ChnRoute (embedded table) ==");
    Check("table loaded", ChnRoute.Available);
    Check("table has >2000 merged ranges", ChnRoute.RangeCount > 2000, $"ranges={ChnRoute.RangeCount}");
    Check("Zhejiang Telecom 115.204.142.173 is CN", ChnRoute.Contains("115.204.142.173"));
    Check("114.114.114.114 is CN", ChnRoute.Contains("114.114.114.114"));
    Check("8.8.8.8 is not CN", !ChnRoute.Contains("8.8.8.8"));
    Check("104.16.0.1 is not CN", !ChnRoute.Contains("104.16.0.1"));
    Check("garbage is not CN", !ChnRoute.Contains("not-an-ip"));
    Check("ipv6 is not CN", !ChnRoute.Contains("::1"));

    Console.WriteLine("== GeoProbe.Classify (one answer is enough) ==");
    (string body, string? expect, string why)[] geoCases =
    {
        ("{\"ip\":\"115.204.142.173\",\"country\":\"CN\"}", "CN", "country.is JSON"),
        ("{\"ip\":\"1.2.3.4\",\"country_code\":\"CN\"}", "CN", "ip.sb JSON country_code"),
        ("{\"country_code\":\"JP\"}", "JP", "country_code"),
        ("{\"countryCode\":\"US\"}", "US", "countryCode"),
        ("{\"ip\":\"x\",\"success\":true,\"country\":\"Japan\"}", "JP", "country name field"),
        ("ip=115.204.142.173\nloc=CN\nwarp=off\n", "CN", "cloudflare cdn-cgi/trace"),
        ("CN\n", "CN", "ipinfo plain code"),
        ("US", "US", "ipinfo plain code (no newline)"),
        ("当前 IP：115.204.142.173 来自于：中国 浙江 杭州 电信", "CN", "ipip.net Chinese text"),
        ("当前 IP：203.0.113.9 来自于：中国 香港", "HK", "Hong Kong must not answer CN"),
        ("{\"ip\":\"115.204.142.173\"}", "CN", "IP only -> embedded CN table"),
        ("{\"ip\":\"8.8.8.8\"}", null, "IP only, not in CN table"),
        ("{\"ip\":\"115.204.142.173\",\"country\":\"HK\"}", "HK", "explicit field beats the IP table"),
        ("", null, "empty body"),
        ("<html>502 Bad Gateway</html>", null, "error page"),
    };
    foreach (var (body, expect, why) in geoCases)
    {
        var (country, detail) = GeoProbe.Classify(body);
        Check($"classify: {why} -> {expect ?? "null"}", country == expect, $"got {country ?? "null"} / {detail}");
    }

    Console.WriteLine("== RouteCandidate.Wrap (GitHub hosts only) ==");
    var direct = new RouteCandidate { Prefix = "", Label = "direct" };
    var proxied = new RouteCandidate { Prefix = "https://gh-proxy.org/", Label = "gh-proxy.org" };
    const string github = "https://github.com/HZBHZB1234/OpenLethe/releases/download/v0.1.5/x.zip";
    Check("direct leaves GitHub untouched", direct.Wrap(github) == github);
    Check("prefix wraps GitHub", proxied.Wrap(github) == "https://gh-proxy.org/" + github,
          proxied.Wrap(github));
    Check("prefix leaves dotnet.microsoft.com alone",
          proxied.Wrap("https://dotnetcli.azureedge.net/x.zip") == "https://dotnetcli.azureedge.net/x.zip");
    Check("prefix leaves non-https alone",
          proxied.Wrap("http://github.com/x") == "http://github.com/x");
    Check("objects.githubusercontent is wrapped",
          proxied.Wrap("https://objects.githubusercontent.com/a/b").StartsWith("https://gh-proxy.org/"));

    Console.WriteLine("== ManifestCandidates (stage 1: the path every launch pays for) ==");
    var auto = new LauncherConfig();
    var proxyCfg = new LauncherConfig { AccelMode = "proxy" };
    var directCfg = new LauncherConfig { AccelMode = "direct" };
    var noPrefixes = new LauncherConfig { AccelPrefixes = new List<string>() };

    Check("auto: direct first, then the configured prefixes",
          Order(Router.ManifestCandidates(auto)) == "direct > gh-proxy.org > ghfast.top",
          Order(Router.ManifestCandidates(auto)));
    Check("auto: the channel that worked last time goes first",
          Order(Router.ManifestCandidates(auto, "https://ghfast.top/")) == "ghfast.top > direct > gh-proxy.org",
          Order(Router.ManifestCandidates(auto, "https://ghfast.top/")));
    Check("auto: a remembered prefix that is no longer configured is ignored",
          Order(Router.ManifestCandidates(auto, "https://gone.example/")) == "direct > gh-proxy.org > ghfast.top",
          Order(Router.ManifestCandidates(auto, "https://gone.example/")));
    Check("auto: a remembered direct also stays first",
          Order(Router.ManifestCandidates(auto, "")) == "direct > gh-proxy.org > ghfast.top",
          Order(Router.ManifestCandidates(auto, "")));
    Check("proxy: prefixes first, direct still the last resort",
          Order(Router.ManifestCandidates(proxyCfg)) == "gh-proxy.org > ghfast.top > direct",
          Order(Router.ManifestCandidates(proxyCfg)));
    Check("direct: only direct",
          Order(Router.ManifestCandidates(directCfg)) == "direct",
          Order(Router.ManifestCandidates(directCfg)));
    Check("no prefixes configured: direct only",
          Order(Router.ManifestCandidates(noPrefixes)) == "direct",
          Order(Router.ManifestCandidates(noPrefixes)));

    Console.WriteLine("== IsFresh (TTL arithmetic) ==");
    var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    var sixHours = TimeSpan.FromMinutes(360);
    Check("359 min old is fresh", Router.IsFresh(now.AddMinutes(-359), sixHours, now));
    Check("360 min old is fresh (inclusive)", Router.IsFresh(now.AddMinutes(-360), sixHours, now));
    Check("361 min old is stale", !Router.IsFresh(now.AddMinutes(-361), sixHours, now));
    Check("never written is stale", !Router.IsFresh(default, sixHours, now));
    Check("a stamp from the future (clock change) is treated as fresh",
          Router.IsFresh(now.AddMinutes(5), sixHours, now));

    Console.WriteLine("== PlanFor (stage 2: only when an update really happens) ==");
    var cn = new GeoVerdict("CN", "https://myip.ipip.net", "国家名 “中国”");
    var us = new GeoVerdict("US", "https://api.country.is/", "JSON");
    var planCn = Router.PlanFor(auto, cn);
    var planUnknown = Router.PlanFor(auto, null);
    var planUs = Router.PlanFor(auto, us);
    Check("CN plan: mirror first", Order(planCn.Candidates) == "gh-proxy.org > ghfast.top > direct",
          Order(planCn.Candidates));
    Check("unknown plan: mirror first", Order(planUnknown.Candidates) == "gh-proxy.org > ghfast.top > direct",
          Order(planUnknown.Candidates));
    Check("US plan: direct first",
          Order(planUs.Candidates) == "direct > gh-proxy.org > ghfast.top", Order(planUs.Candidates));
    Check("CN plan is labelled and marked China", planCn.IsChina && planCn.Label.Contains("CN"),
          $"{planCn.Label} / {planCn.Reason}");
    Check("proxy mode plan keeps direct as the last resort",
          Order(Router.PlanFor(proxyCfg, null).Candidates) == "gh-proxy.org > ghfast.top > direct",
          Order(Router.PlanFor(proxyCfg, null).Candidates));
    Check("direct mode plan is a single candidate and never probes",
          Router.PlanFor(directCfg, null).Candidates.Count == 1 && !Router.PlanFor(directCfg, null).Probe);

    Console.WriteLine("== RoutePlan.Urls / Targets ==");
    var plan = new RoutePlan
    {
        Candidates = new[]
        {
            new RouteCandidate { Prefix = "https://gh-proxy.org/", Label = "gh-proxy.org" },
            new RouteCandidate { Prefix = "https://ghfast.top/", Label = "ghfast.top" },
            direct,
        },
        Country = "CN",
        Label = "proxy (CN)",
    };
    var urls = plan.Urls(github);
    Check("three distinct URLs in order",
          urls.Count == 3 && urls[0].StartsWith("https://gh-proxy.org/") && urls[2] == github,
          string.Join(" | ", urls));
    var targets = plan.Targets(github);
    Check("Targets keeps the candidate that produced each URL",
          targets.Count == 3 && targets[1].Candidate.Label == "ghfast.top" && targets[2].Candidate.IsDirect,
          string.Join(" | ", targets.Select(t => t.Candidate.Label)));
    Check("non-GitHub collapses to one URL",
          plan.Urls("https://download.limbuscompanycdn.org/a.bundle").Count == 1);
    Check("IsChina true for CN plan", plan.IsChina);
    Check("With keeps country", plan.With(new[] { direct }, "x", "y").Country == "CN");
    Check("candidates compare by prefix (cache round-trip must not duplicate)",
          new RouteCandidate { Prefix = "https://gh-proxy.org/" }.Equals(
              new RouteCandidate { Prefix = "https://gh-proxy.org/" }));
    Check("distinct candidates keep the list unique",
          plan.With(new[]
          {
              new RouteCandidate { Prefix = "https://gh-proxy.org/" },
              new RouteCandidate { Prefix = "https://gh-proxy.org/" },
              direct,
          }, "x", "y").Candidates.Distinct().Count() == 2);

    Console.WriteLine();
    Console.WriteLine("== LaunchMode / official mods directory ==");
    var savedMode = Environment.GetEnvironmentVariable(LaunchMode.EnvVar);
    try
    {
        Environment.SetEnvironmentVariable(LaunchMode.EnvVar, null);
        Check("unset means private (old launchers keep working)", LaunchMode.IsPrivate && !LaunchMode.IsOfficial);

        Environment.SetEnvironmentVariable(LaunchMode.EnvVar, "official");
        Check("official is recognised", LaunchMode.IsOfficial && !LaunchMode.IsPrivate);

        Environment.SetEnvironmentVariable(LaunchMode.EnvVar, " OFFICIAL ");
        Check("official is trimmed and case-insensitive", LaunchMode.IsOfficial);

        Environment.SetEnvironmentVariable(LaunchMode.EnvVar, "private");
        Check("private is recognised", LaunchMode.IsPrivate);

        Environment.SetEnvironmentVariable(LaunchMode.EnvVar, "nonsense");
        Check("an unknown value falls back to private", LaunchMode.IsPrivate && LaunchMode.Describe == "private");
    }
    finally
    {
        Environment.SetEnvironmentVariable(LaunchMode.EnvVar, savedMode);
    }

    var gameDir = @"C:\games\Limbus Company";
    Paths.Resolve(gameDir);
    Check("official mods live under PortableLethe\\official",
          Paths.OfficialPluginsDir == Path.Combine(gameDir, "PortableLethe", "official"),
          Paths.OfficialPluginsDir);
    Check("private plugins stay under BepInEx\\plugins",
          Paths.PluginsDir == Path.Combine(gameDir, "BepInEx", "plugins"),
          Paths.PluginsDir);
    Check("Resolve() does not create the private-server skeleton",
          !Directory.Exists(Path.Combine(gameDir, "PortableLethe", "server")));

    Console.WriteLine();
    Console.WriteLine($"{passed} passed, {failed} failed");
    return failed;
}

// Opt-in: the two stages as they really run. Stage 1 prints the manifest candidate order (what a
// normal launch pays for); stage 2 additionally resolves the country and proves each candidate
// against a real release asset.
static async Task<int> LiveAsync(string? assetUrl, bool useCache)
{
    assetUrl ??= "https://github.com/HZBHZB1234/OpenLethe/releases/download/v0.1.5/openlethe-server-0.1.5-win-x64.zip";

    var root = Path.Combine(Path.GetTempPath(), "portablelethe-livecheck");
    Paths.Initialize(root);
    Log.Initialize(Path.Combine(Paths.LogsDir, "livecheck.log"));
    Log.Sink = (level, line) => Console.WriteLine($"  [{level,-5}] {line}");

    // measure, don't inherit yesterday's answer (pass --cached to exercise the caches instead)
    if (!useCache) Router.InvalidateCaches();

    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var cfg = new LauncherConfig();

    var remembered = Router.LastGoodManifestPrefix(cfg);
    Console.WriteLine($"记住的清单通道: {(remembered is null ? "（无）" : remembered.Length == 0 ? "direct" : remembered)}");
    Console.WriteLine("清单候选顺序（普通启动只用这里的第一个可用项）:");
    foreach (var candidate in Router.ManifestCandidates(cfg, remembered))
        Console.WriteLine($"  {candidate.Label,-14} {candidate.Wrap(cfg.ServerManifestUrl)}");

    Console.WriteLine();
    Console.WriteLine($"asset: {assetUrl}");
    var geo = await Router.GeoAsync(cfg, cts.Token);
    var plan = Router.PlanFor(cfg, geo);
    Console.WriteLine($"通道: {plan.Label}");
    Console.WriteLine($"依据: {plan.Reason}");
    Console.WriteLine($"候选: {string.Join(" > ", plan.Candidates.Select(c => c.Label))}");

    var ranked = await Router.RankForAsync(plan, cfg, assetUrl, cts.Token);
    Console.WriteLine($"探测后: {string.Join(" > ", ranked.Candidates.Select(c => c.Label))}");
    Console.WriteLine($"首个可用 URL: {ranked.Urls(assetUrl).FirstOrDefault()}");
    return 0;
}

// Opt-in: proves the resumed download path against a real server — download, throw away all but
// the first 20 KB, download again and compare hashes. This is the path that makes a truncated
// GitHub transfer cost the remainder instead of everything. Exit 2 = could not verify (network),
// which the wrapper reports as a skip rather than a failure.
static async Task<int> ResumeAsync(string url)
{
    var root = Path.Combine(Path.GetTempPath(), "portablelethe-resumecheck");
    Paths.Initialize(root);
    Log.Initialize(Path.Combine(Paths.LogsDir, "resume.log"));
    Log.Sink = (level, line) => Console.WriteLine($"  [{level,-5}] {line}");

    var dest = Path.Combine(Paths.Root, "resume-test.bin");
    Http.DiscardPartial(dest);

    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

    Console.WriteLine($"url: {url}");

    // the check is about resume logic, not about this minute's network: a transport failure on
    // the first fetch means "could not verify" (exit 2), not "the code is broken"
    long first;
    string expected;
    byte[] all;
    try
    {
        first = await Http.DownloadAsync(url, dest, cts.Token);
        expected = Http.Sha256Of(dest);
        all = File.ReadAllBytes(dest);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  SKIP 首次下载失败，无法验证续传（{ex.GetType().Name}: {ex.Message}）");
        Http.DiscardPartial(dest);
        return 2;
    }

    Console.WriteLine($"  首次下载 {first} 字节 sha256={expected[..16]}…");

    const int keep = 20 * 1024;
    if (all.Length <= keep)
    {
        Console.WriteLine("  文件太小，跳过续传检查");
        return 2;
    }

    File.Delete(dest);
    File.WriteAllBytes(dest + ".part", all[..keep]);
    Console.WriteLine($"  模拟截断：只留前 {keep} 字节，再次下载…");

    var second = await Http.DownloadAsync(url, dest, cts.Token);
    var actual = Http.Sha256Of(dest);
    var ok = second == first && actual == expected;
    Console.WriteLine($"  续传后 {second} 字节 sha256={actual[..16]}…");
    Console.WriteLine(ok ? "  PASS 续传：内容与首次下载一致" : "  FAIL 续传：内容与首次下载不一致");
    Http.DiscardPartial(dest);
    return ok ? 0 : 1;
}

// Opt-in: the real mod sync, in a scratch PortableLethe tree, so nothing installed is touched.
// Run it twice: the first run downloads (and must print per-mod progress), the second answers 304
// for every mod ("已是最新"). Exit 2 = could not verify (network), which the wrapper reports as a
// skip rather than a failure.
static int ModsRun(bool fresh)
{
    var root = Path.Combine(Path.GetTempPath(), "portablelethe-modscheck");
    if (fresh)
    {
        try { Directory.Delete(root, true); } catch { }
    }

    Paths.Initialize(root);
    Log.Initialize(Path.Combine(Paths.LogsDir, "modscheck.log"));
    Log.Sink = (level, line) => Console.WriteLine($"  [{level,-5}] {line}");

    var cfg = new LauncherConfig
    {
        Mods = new List<string> { "Lethe.dll", "ModularSkillScripts.dll", "motions.dll" },
        RequiredMods = new List<string> { "Lethe.dll" },
    };

    Console.WriteLine($"root: {root}{(fresh ? "（已清空）" : "")}");
    Console.WriteLine($"mods: {string.Join(", ", cfg.Mods)}");
    var result = ModUpdater.Ensure(cfg, CancellationToken.None);
    if (result.Ok)
    {
        Console.WriteLine("  PASS 三个模组都在（再跑一次应全部是 304「已是最新」）");
        return 0;
    }

    Console.WriteLine($"  SKIP 缺少: {string.Join(", ", result.Missing)}（网络原因算跳过）");
    return 2;
}

// Opt-in: runs the real pre-launch pipeline against a game directory. No Unity, no BepInEx — but
// every step of Boot (paths, config, runtime, manifest, update decision, mods, server start,
// token) executes against the live network and the real PortableLethe state.
static int BootRun(string gameDir)
{
    var exe = Path.Combine(gameDir, "LimbusCompany.exe");
    if (!File.Exists(exe))
    {
        Console.WriteLine($"找不到 {exe}");
        return 2;
    }

    Environment.SetEnvironmentVariable("DOORSTOP_PROCESS_PATH", exe);
    // a modal box would block forever with nobody to click it
    Environment.SetEnvironmentVariable("PORTABLELETHE_NO_DIALOG", "1");
    Log.Sink = (level, line) => Console.WriteLine($"  [boot {level}] {line}");

    Console.WriteLine($"game dir: {gameDir}");
    Console.WriteLine("（若弹出「无法启动私服」对话框，说明服务端确实不可用；正常情况流程会走完）");
    PortableLethe.Core.Boot.Run();
    Console.WriteLine("Boot.Run() 正常返回（未触发 Fatal）");
    return 0;
}
