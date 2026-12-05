// Offline checks for the route chooser, plus an opt-in live check against the real network.
//
//   dotnet run --project core\PortableLethe.Core.Tests -c Release            # offline only
//   dotnet run --project core\PortableLethe.Core.Tests -c Release -- --live  # resolve + probe
//
// Exit code 0 = everything passed. The offline part covers the embedded CN table, the
// egress-body classifier (what makes "a single usable answer is enough" safe), and the
// candidate wrapping/ordering rules every download path depends on.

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

var failures = RunOfflineChecks();
return failures == 0 ? 0 : 1;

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

    Console.WriteLine("== RoutePlan.Urls (order + dedupe + fallback kept) ==");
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

    Console.WriteLine("== DiscordCdn transport (offline) ==");
    var signed = new Uri("https://cdn.discordapp.com/attachments/1/2/Lethe.dll?ex=6790&is=6790&hm=abc123");
    var plain = DiscordCdn.PlainUri(signed);
    Check("signed URL keeps the host", plain.Host == "cdn.discordapp.com", plain.Host);
    Check("signed URL becomes plain http (our empty-SNI TLS runs underneath)",
          plain.Scheme == Uri.UriSchemeHttp && plain.IsDefaultPort, plain.ToString());
    Check("path and query survive verbatim",
          plain.AbsolutePath == signed.AbsolutePath && plain.Query == signed.Query,
          plain.PathAndQuery);
    Check("the channel is still gated by host name",
          DiscordCdn.Accepts(signed.ToString()) && !DiscordCdn.Accepts("https://example.com/x"));

    Check("small objects download in one lane", DiscordCdn.LaneCount(200 * 1024) == 1,
          DiscordCdn.LaneCount(200 * 1024).ToString());
    Check("lanes grow with size and cap at six",
          DiscordCdn.LaneCount(512 * 1024) == 2 && DiscordCdn.LaneCount(6L * 1024 * 1024) == 6,
          $"{DiscordCdn.LaneCount(512 * 1024)} / {DiscordCdn.LaneCount(6L * 1024 * 1024)}");
    foreach (var total in new long[] { 1, 1023, 300 * 1024, 1024 * 1024 + 7, 6L * 1024 * 1024, 300L * 1024 * 1024 + 12345 })
    {
        var lanes = DiscordCdn.LaneCount(total);
        long covered = 0;
        var ok = true;
        for (var i = 0; i < lanes; i++)
        {
            var (from, to) = DiscordCdn.LaneBounds(total, lanes, i);
            if (from != covered || from > to) { ok = false; break; }
            covered = to + 1;
        }

        Check($"lanes tile {total} bytes exactly once", ok && covered == total, $"covered {covered}");
    }

    Console.WriteLine();
    Console.WriteLine($"{passed} passed, {failed} failed");
    return failed;
}

// Opt-in: the real thing. Resolves the route from this machine and proves each candidate
// against a real release asset, exactly as the launcher does at boot.
static async Task<int> LiveAsync(string? assetUrl, bool useCache)
{
    assetUrl ??= "https://github.com/HZBHZB1234/OpenLethe/releases/download/v0.1.5/openlethe-server-0.1.5-win-x64.zip";

    var root = Path.Combine(Path.GetTempPath(), "portablelethe-livecheck");
    Paths.Initialize(root);
    Log.Initialize(Path.Combine(Paths.LogsDir, "livecheck.log"));
    Log.Sink = (_, line) => Console.WriteLine($"  [log] {line}");

    // measure, don't inherit yesterday's answer (pass --cached to exercise the cache instead)
    if (!useCache) Router.InvalidateCaches();

    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var cfg = new LauncherConfig();

    Console.WriteLine($"asset: {assetUrl}");
    var plan = await Router.ResolveAsync(cfg, cts.Token);
    Console.WriteLine($"通道: {plan.Label}");
    Console.WriteLine($"依据: {plan.Reason}");
    Console.WriteLine($"候选: {string.Join(" > ", plan.Candidates.Select(c => c.Label))}");

    var ranked = await Router.RankForAsync(plan, cfg, assetUrl, cts.Token);
    Console.WriteLine($"探测后: {string.Join(" > ", ranked.Candidates.Select(c => c.Label))}");
    Console.WriteLine($"首个可用 URL: {ranked.Urls(assetUrl).FirstOrDefault()}");
    return 0;
}

// Opt-in: proves the resumed download path against a real server — download, throw away all
// but the first 20 KB, download again and compare hashes. This is the path that makes a
// truncated GitHub transfer cost the remainder instead of everything.
static async Task<int> ResumeAsync(string url)
{
    var root = Path.Combine(Path.GetTempPath(), "portablelethe-resumecheck");
    Paths.Initialize(root);
    Log.Initialize(Path.Combine(Paths.LogsDir, "resume.log"));
    Log.Sink = (_, line) => Console.WriteLine($"  [log] {line}");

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
