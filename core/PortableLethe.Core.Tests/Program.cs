// Offline checks for the route chooser: the parts that must not need the network.
//
//   dotnet run --project core\PortableLethe.Core.Tests -c Release
//
// Exit code 0 = all checks passed. Covers the embedded CN table, the egress-body classifier
// (which is what makes "one usable answer is enough" safe to implement) and the candidate
// ordering/wrapping rules that every download path depends on.

using System.Text;
using PortableLethe.Core;

Console.OutputEncoding = Encoding.UTF8;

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

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
