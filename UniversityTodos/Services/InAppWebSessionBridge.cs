using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace UniversityTodos.Services;

/// <summary>应用内 WebView 支持免登共享的平台类型。</summary>
public enum InAppWebPlatform
{
    None,
    Yuketang,
    Chaoxing,
    Pigai,
    Jw,
    CampusPortal,
}

/// <summary>
/// 应用内 WebView 与三源会话之间的 Cookie 双向桥接：
/// <list type="bullet">
/// <item><b>打开前注入</b>：把 App 当前已验证的三源 Cookie（无论来自扫码、静默账密直登还是粘贴）写入 WebView2，保证首次打开即免登录直达作业/课程页；</item>
/// <item><b>浏览后回写</b>：用户在应用内浏览或续登后，反读 WebView2 里最新刷新过的 Cookie 回写到本地加密会话文件，给雨课堂等短效会话做保活续期。</item>
/// </list>
/// </summary>
public static class InAppWebSessionBridge
{
    private static readonly TimeSpan DefaultCookieLifetime = TimeSpan.FromDays(30);

    public static InAppWebPlatform DetectPlatform(string? url, string? jwLoginUrl = null)
    {
        if (!PlatformUrlValidator.TryGetSafeWebUri(url, out var uri))
            return InAppWebPlatform.None;

        var host = uri.Host;
        if (MatchesSuffix(host, "yuketang.cn")) return InAppWebPlatform.Yuketang;
        if (MatchesSuffix(host, "chaoxing.com")) return InAppWebPlatform.Chaoxing;
        if (MatchesSuffix(host, "pigai.org")) return InAppWebPlatform.Pigai;
        if (!string.IsNullOrWhiteSpace(jwLoginUrl)
            && PlatformUrlValidator.TryGetSafeWebUri(jwLoginUrl, out var jwUri)
            && host.Equals(jwUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return InAppWebPlatform.Jw;
        }
        if (WaterSessionService.IsWaterDomain(host))
        {
            return InAppWebPlatform.CampusPortal;
        }
        return InAppWebPlatform.None;
    }

    public static bool IsSupportedPlatformUrl(string? url, string? jwLoginUrl = null) =>
        DetectPlatform(url, jwLoginUrl) != InAppWebPlatform.None;

    private static bool MatchesSuffix(string host, string suffix) =>
        host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>把雨课堂当前会话构造成要写入 WebView 的 Cookie 集合（按会话目标域名注入，支持长江/荷塘/黄河及自定义校域）。</summary>
    internal static IReadOnlyList<Cookie> BuildYktCookies(YktSession session, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var expires = session.ExpiresAt is { } exp && exp.UtcDateTime > now
            ? exp.UtcDateTime
            : now.Add(DefaultCookieLifetime);
        var yktHost = YktUrls.GetHost(session.BaseUrl);

        var list = new List<Cookie>
        {
            new("sessionid", session.SessionId, "/", yktHost)
            {
                Secure = true,
                HttpOnly = true,
                Expires = expires,
            },
            new("django_language", "zh-cn", "/", yktHost)
            {
                Secure = true,
                Expires = expires,
            },
        };
        if (!string.IsNullOrWhiteSpace(session.CsrfToken))
        {
            list.Add(new Cookie("csrftoken", session.CsrfToken, "/", yktHost)
            {
                Secure = true,
                Expires = expires,
            });
        }
        if (!string.IsNullOrWhiteSpace(session.LoginType))
        {
            list.Add(new Cookie("login_type", session.LoginType, "/", yktHost)
            {
                Secure = true,
                Expires = expires,
            });
        }
        if (session.UniversityId > 0)
        {
            list.Add(new Cookie("university_id", session.UniversityId.ToString(System.Globalization.CultureInfo.InvariantCulture), "/", yktHost)
            {
                Secure = true,
                Expires = expires,
            });
        }
        return list;
    }

    /// <summary>把整条 <c>Cookie</c> 请求头拆解并构造成目标域的 Cookie 集合。</summary>
    internal static IReadOnlyList<Cookie> BuildCookiesFromHeader(
        string cookieHeader, string domain, bool secure = true, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader)) return [];
        var expires = (utcNow ?? DateTime.UtcNow).Add(DefaultCookieLifetime);
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in cookieHeader.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;
            var name = part[..idx].Trim();
            var value = part[(idx + 1)..].Trim();
            if (name.Length == 0) continue;
            seen[name] = value;
        }

        return seen.Select(kv => new Cookie(kv.Key, kv.Value, "/", domain)
        {
            Secure = secure,
            Expires = expires,
        }).ToList();
    }

    /// <summary>为目标 URL 对应平台把 App 现有会话 Cookie 同步写入 WebView2。</summary>
    public static async Task<int> InjectForUrlAsync(
        NativeWebView webView,
        string url,
        YktSession? yktSession,
        string? chaoxingCookie,
        string? pigaiCookie,
        string? jwLoginUrl = null)
    {
        var platform = DetectPlatform(url, jwLoginUrl);
        if (platform == InAppWebPlatform.None) return 0;

        if (platform == InAppWebPlatform.Jw && !string.IsNullOrWhiteSpace(jwLoginUrl))
            return await JwSessionService.RestoreAsync(webView, jwLoginUrl).ConfigureAwait(true);
        if (platform == InAppWebPlatform.CampusPortal)
            return await WaterSessionService.RestoreAsync(webView).ConfigureAwait(true);

        IReadOnlyList<Cookie> cookies = platform switch
        {
            InAppWebPlatform.Yuketang when yktSession is not null => BuildYktCookies(yktSession),
            InAppWebPlatform.Chaoxing when !string.IsNullOrWhiteSpace(chaoxingCookie) =>
                BuildCookiesFromHeader(chaoxingCookie, ".chaoxing.com", secure: false),
            InAppWebPlatform.Pigai when !string.IsNullOrWhiteSpace(pigaiCookie) =>
                BuildCookiesFromHeader(pigaiCookie, "www.pigai.org", secure: true),
            _ => [],
        };
        if (cookies.Count == 0) return 0;

        try
        {
            var manager = webView.TryGetCookieManager();
            for (var i = 0; manager is null && i < 20; i++)
            {
                await Task.Delay(100).ConfigureAwait(true);
                manager = webView.TryGetCookieManager();
            }
            if (manager is null) return 0;

            var written = 0;
            foreach (var c in cookies)
            {
                try
                {
                    manager.AddOrUpdateCookie(c);
                    written++;
                }
                catch (Exception)
                {
                    // 单条 Cookie 写入失败不阻断其余会话项。
                }
            }
            return written;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>判断从 WebView 读回的雨课堂会话是否比现有会话更新（需回写持久化）。</summary>
    internal static bool ShouldUpdateYktSession(YktSession? current, YktSession candidate)
    {
        if (current is null) return true;
        if (!string.Equals(current.SessionId, candidate.SessionId, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrWhiteSpace(candidate.CsrfToken)
            && !string.Equals(current.CsrfToken, candidate.CsrfToken, StringComparison.Ordinal))
            return true;
        if (candidate.ExpiresAt is { } candExp
            && (current.ExpiresAt is null || candExp - current.ExpiresAt.Value >= TimeSpan.FromMinutes(5)))
            return true;
        return false;
    }
}
