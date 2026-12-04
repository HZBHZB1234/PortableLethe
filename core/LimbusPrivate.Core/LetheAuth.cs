using System.Text.Json;

namespace LimbusPrivate.Core;

/// <summary>
/// Gets a login token from the local server and hands it to the Lethe plugin through
/// LETHE_TOKEN, so the browser login never opens. Lethe only starts the browser flow when
/// IgnoreLauncherToken=true (or when no token is present), so both halves are set together.
/// </summary>
public static class LetheAuth
{
    /// <summary>Fetches a token for this launch. Returns null when the server cannot provide one.</summary>
    public static string? FetchToken(int port)
    {
        var sessionId = NewSessionId();
        var url = $"{ServerRunner.BaseUrl(port)}/auth/login?session_id={sessionId}";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // Ask for JSON: the same endpoint serves the browser login page when the caller
            // prefers HTML.
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var response = Http.Client.SendAsync(request, cts.Token).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            var json = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("token", out var token) ||
                token.GetString() is not { Length: > 0 } value)
            {
                Log.Warn("服务端登录接口未返回 token，回退到浏览器登录");
                return null;
            }

            Environment.SetEnvironmentVariable("LETHE_TOKEN", value);
            Log.Info($"已注入登录令牌（{value.Length} 字符），跳过浏览器登录");
            return value;
        }
        catch (Exception ex)
        {
            Log.Warn($"获取本地登录令牌失败，回退到浏览器登录: {ex.Message}");
            return null;
        }
    }

    /// <summary>Same shape Lethe generates: 32 random bytes, base64url, 43 chars.</summary>
    private static string NewSessionId()
    {
        var bytes = new byte[32];
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            rng.GetBytes(bytes);

        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
