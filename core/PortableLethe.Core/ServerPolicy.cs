using System.Text.Json;

namespace PortableLethe.Core;

#if COMMUNITY
/// <summary>
/// The community build's promise, checked at every launch: the local server it just started must
/// be serving assets from the configured private mirror and must NOT be in a mode that can fall
/// back to the official CDN.
///
/// Why this has to exist at all. The server is a shared, automatically updated package, so
/// "no official fallback" cannot be a separate build - it is `AssetFetchMode=private`, a value an
/// older package does not know. That older package would treat the unknown value as `cdn` and send
/// the two patch-manifest buckets (downloadfmod / downloadcommon) straight to Project Moon; the
/// code that would do it is `AssetProxy`'s old `ResolveOrigin`, which built `https://{host}` from
/// the request path. Passing the parameter is therefore not enough, and this check is what turns
/// "we passed a flag" into "we verified the answer".
///
/// A package that predates the endpoint answers 404, which is indistinguishable from a mismatch
/// here and is treated the same way: the launch is refused with the reason and the fix.
/// </summary>
internal static class ServerPolicy
{
    private static readonly string[] OfficialSuffixes = { ".limbuscompanycdn.org", ".cloudfront.net" };

    /// <summary>Refuses the launch unless the running server reports `private` with a private upstream.</summary>
    public static void RequirePrivateAssets(int port)
    {
        var url = $"{ServerRunner.BaseUrl(port)}/portablelethe/info";

        JsonElement root;
        try
        {
            using var response = Http.Client.GetAsync(url).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                Fatal.Stop("PortableLethe 社区版：无法确认服务端不会回源官方 CDN",
                    $"服务端没有提供资源策略信息（{url} 返回 HTTP {(int)response.StatusCode}）。\n\n" +
                    "这说明本机装的 OpenLethe 服务端包太旧，不认识 private 模式。\n" +
                    "旧包会把两个补丁清单请求发给官方 CDN，社区版不允许这么做。\n\n" +
                    "怎么办：启动一次让服务端包自动更新，或手动替换 PortableLethe\\server\\ 为最新包。");
            }

            root = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())
                .RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            Fatal.Stop("PortableLethe 社区版：无法确认服务端资源策略",
                $"读取 {url} 失败：{ex.GetType().Name}: {ex.Message}\n\n" +
                "服务端可能没有完全就绪。日志：PortableLethe\\logs\\server.log");
            return;
        }

        var mode = Text(root, "assetMode");
        var upstream = Text(root, "assetUpstream");
        var officialFallback = Bool(root, "officialFallback");

        if (!string.Equals(mode, "private", StringComparison.OrdinalIgnoreCase) || officialFallback != false)
        {
            Fatal.Stop("PortableLethe 社区版：服务端资源模式不对",
                $"服务端报告的 assetMode={mode ?? "(缺)"}，officialFallback={officialFallback?.ToString() ?? "(缺)"}。\n\n" +
                "社区版要求 assetMode=private（只走私服镜像，不回退官方 CDN）。\n" +
                "检查 PortableLethe\\launcher.json 的 AssetFetchMode，以及服务端是否被别的配置覆盖。");
        }

        if (string.IsNullOrWhiteSpace(upstream) || IsOfficial(upstream))
        {
            Fatal.Stop("PortableLethe 社区版：服务端上游仍是官方 CDN",
                $"服务端报告的 assetUpstream={upstream ?? "(缺)"}。\n\n" +
                "社区版不允许把资源请求转发给 Project Moon。把 launcher.json 的 AssetCdnBase 改成私服镜像地址。");
        }

        Log.Info($"服务端资源策略已确认: mode=private upstream={upstream}");
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static bool IsOfficial(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;

        foreach (var suffix in OfficialSuffixes)
        {
            if (uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
#endif
