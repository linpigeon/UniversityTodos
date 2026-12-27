using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UniversityTodos.Services;

namespace UniversityTodos.Android;

/// <summary>
/// Android 平台钩子：Avalonia 的 WebView CookieManager 抽象在 Android 上不可用
/// （TryGetCookieManager 返回 null），改用原生 Android.Webkit.CookieManager——
/// 进程内所有 WebView 共享同一个 Cookie 存储，登录页写进的 sessionid 就在这里。
/// </summary>
internal static class AndroidPlatformHooks
{
    public static void Register()
    {
        YktLoginService.SessionReaderOverride = ReadSession;
        YktLoginService.CookieClearOverride = ClearCookies;

        // 学习通：Avalonia 的 CookieManager 抽象在 Android 不可用，走原生 CookieManager。
        ChaoxingLoginService.CookieReaderOverride = ReadChaoxingCookie;
        ChaoxingLoginService.CookieClearOverride = ClearChaoxingCookies;

        // 批改网：同上。
        PigaiLoginService.CookieReaderOverride = ReadPigaiCookie;
        PigaiLoginService.CookieClearOverride = ClearPigaiCookies;

        CredentialStore.ProtectOverride = AndroidCredentialProtection.Protect;
        CredentialStore.UnprotectOverride = AndroidCredentialProtection.Unprotect;
    }

    /// <summary>读出 pigai.org 域的整条 Cookie（含 HttpOnly；先 Flush 并合并 www / m / 根域，避免移动站漏读）。</summary>
    private static Task<string?> ReadPigaiCookie()
    {
        var cm = global::Android.Webkit.CookieManager.Instance;
        if (cm is null) return Task.FromResult<string?>(null);
        cm.Flush();

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var url in new[] { PigaiUrl, "http://www.pigai.org", "https://m.pigai.org", "https://pigai.org", "http://pigai.org" })
        {
            var raw = cm.GetCookie(url);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var name = kv[0].Trim();
                var value = kv[1].Trim();
                if (name.Length > 0 && !merged.ContainsKey(name))
                    merged[name] = value;
            }
        }

        return Task.FromResult<string?>(
            merged.Count == 0 ? null : string.Join("; ", merged.Select(kv => $"{kv.Key}={kv.Value}")));
    }

    private static string YktUrl => YktUrls.CurrentBase;
    private const string ChaoxingUrl = "https://i.chaoxing.com";
    private const string PigaiUrl = "https://www.pigai.org";

    /// <summary>
    /// 原生 CookieManager 没有按域删除：给批改网的会话 cookie 写过期值使其失效
    /// （全清会误伤同库存放的雨课堂/学习通登录态）。
    /// </summary>
    private static Task ClearPigaiCookies()
    {
        var cm = global::Android.Webkit.CookieManager.Instance;
        foreach (var url in new[] { PigaiUrl, "https://m.pigai.org", "https://pigai.org" })
        {
            foreach (var name in new[] { "_JKU", "_JUKU_USER", "PHPSESSID" })
                cm?.SetCookie(url, $"{name}=; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/");
        }
        cm?.Flush();
        return Task.CompletedTask;
    }

    private static readonly string[] ChaoxingCookieDomains =
    [
        "https://mooc1-api.chaoxing.com",
        "https://mooc1-2.chaoxing.com",
        "https://mooc1.chaoxing.com",
        "https://mobilelearn.chaoxing.com",
        "https://notice.chaoxing.com",
        "https://i.chaoxing.com",
        "https://passport2.chaoxing.com",
    ];

    /// <summary>读出 chaoxing.com 多业务域的整条 Cookie（含 HttpOnly），按业务域名优先级去重。</summary>
    private static Task<string?> ReadChaoxingCookie()
    {
        var cm = global::Android.Webkit.CookieManager.Instance;
        if (cm is null) return Task.FromResult<string?>(null);

        var collected = new List<(string Name, string Value, string Domain, DateTimeOffset? Expires)>();
        foreach (var url in ChaoxingCookieDomains)
        {
            var raw = cm.GetCookie(url);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var host = new Uri(url).Host;
            foreach (var part in raw.Split(';'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var name = kv[0].Trim();
                var value = kv[1].Trim();
                if (name.Length > 0 && value.Length > 0)
                    collected.Add((name, value, host, null));
            }
        }

        var extracted = ChaoxingCookieHelper.ExtractSession(collected);
        return Task.FromResult(extracted?.CookieHeader);
    }

    /// <summary>
    /// 原生 CookieManager 没有按域删除：给超星常见的会话 cookie 写过期值使其失效
    /// （全清会误伤同库存放的雨课堂登录态）。
    /// </summary>
    private static Task ClearChaoxingCookies()
    {
        var cm = global::Android.Webkit.CookieManager.Instance;
        foreach (var url in ChaoxingCookieDomains)
        {
            foreach (var name in new[] { "_uid", "UID", "vc3", "uf", "fid", "FID", "dsc", "ll", "lv", "_d", "JSESSIONID" })
                cm?.SetCookie(url, $"{name}=; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/");
        }
        cm?.Flush();
        return Task.CompletedTask;
    }

    /// <summary>从原生 Cookie 存储读出 sessionid / csrftoken。</summary>
    private static Task<YktSession?> ReadSession()
    {
        var raw = global::Android.Webkit.CookieManager.Instance?.GetCookie(YktUrl);
        YktSession? session = null;
        if (!string.IsNullOrEmpty(raw))
        {
            string? sessionId = null, csrf = null, loginType = null;
            int universityId = 0;
            foreach (var part in raw.Split(';'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                switch (kv[0].Trim())
                {
                    case "sessionid": sessionId = kv[1].Trim(); break;
                    case "csrftoken": csrf = kv[1].Trim(); break;
                    case "login_type": loginType = kv[1].Trim(); break;
                    case "university_id":
                    case "uv_id":
                        if (universityId <= 0
                            && int.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out var uv)
                            && uv > 0)
                            universityId = uv;
                        break;
                }
            }
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                session = new YktSession
                {
                    SessionId = sessionId,
                    CsrfToken = csrf,
                    LoginType = loginType,
                    BaseUrl = YktUrl,
                    UniversityId = universityId > 0 ? universityId : AppSettings.Current.UniversityId,
                };
            }
        }
        return Task.FromResult(session);
    }

    /// <summary>
    /// 退出雨课堂：清掉共享 WebView 存储里的雨课堂 Cookie。
    /// <para>
    /// <b>Android 的 CookieManager 没有「按域删除」</b>，只能 <c>RemoveAllCookies</c>。
    /// 而学习通/批改网的登录页与雨课堂共用一个存储——直接全清会把它们也登出
    /// （同文件另外两处特意只让自家 cookie 过期，就是为了不误伤）。
    /// 所以这里先把这两路的整条 cookie 备份下来，清空后再写回。
    /// </para>
    /// <para>
    /// 另外 <c>RemoveAllCookies</c> 是<b>异步</b>的：原先不传回调、立刻返回
    /// <c>(0,0,0,null)</c>，界面永远显示「已清除 0 个」且失败也看不出来。
    /// 现在轮询到真正读不到为止，并如实报告数量。
    /// </para>
    /// </summary>
    private static readonly string[] KnownYktCookieNames =
    [
        "sessionid",
        "csrftoken",
        "login_type",
        "university_id",
        "uv_id",
        "django_language",
        "xtbz",
    ];

    /// <summary>
    /// 精准过期雨课堂相关域的 Cookie（不再调用 <c>RemoveAllCookies</c>），
    /// 避免把教务系统、校园水电及学习通 6 个子域的持久化 WebView 会话全部误清。
    /// </summary>
    private static async Task<YktLoginService.CookieClearResult> ClearCookies()
    {
        var cm = global::Android.Webkit.CookieManager.Instance;
        if (cm is null)
            return new YktLoginService.CookieClearResult(0, 0, 0, "CookieManager 不可用");

        var baseUrl = YktUrl;
        var origins = new List<string> { baseUrl };
        if (baseUrl.Equals(YktUrls.ChangjiangBase, StringComparison.OrdinalIgnoreCase))
            origins.Add("https://changjiang-exam.yuketang.cn");

        var names = new HashSet<string>(KnownYktCookieNames, StringComparer.OrdinalIgnoreCase);
        foreach (var origin in origins)
        {
            foreach (var n in CookieNames(cm.GetCookie(origin)))
                names.Add(n);
        }

        var found = CookieNames(cm.GetCookie(baseUrl)).Count;
        string? hostDomain = null;
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && uri.Host.EndsWith(".yuketang.cn", StringComparison.OrdinalIgnoreCase))
        {
            hostDomain = ".yuketang.cn";
        }

        foreach (var origin in origins)
        {
            foreach (var name in names)
            {
                cm.SetCookie(origin, $"{name}=; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Max-Age=0; Path=/");
                if (hostDomain is not null)
                    cm.SetCookie(origin, $"{name}=; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Max-Age=0; Path=/; Domain={hostDomain}");
            }
        }
        cm.Flush();

        for (var i = 0; i < 10 && CookieNames(cm.GetCookie(baseUrl)).Count > 0; i++)
            await Task.Delay(40);

        var remaining = CookieNames(cm.GetCookie(baseUrl)).Count;
        var error = remaining > 0 ? $"仍有 {remaining} 条雨课堂 Cookie 未清除" : null;
        return new YktLoginService.CookieClearResult(found, remaining, Math.Max(0, found - remaining), error);
    }

    private static List<string> CookieNames(string? raw) =>
        (raw ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)[0].Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
