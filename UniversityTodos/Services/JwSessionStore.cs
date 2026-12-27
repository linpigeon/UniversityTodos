using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace UniversityTodos.Services;

public static class JwSessionService
{
    private static readonly TimeSpan RestoredSessionLifetime = TimeSpan.FromDays(30);

    public static Task<bool> SaveAsync(JwWebViewHandle webView, string loginUrl, Uri? currentUri = null) =>
        webView.Dialog is not null
            ? SaveAsync(webView.Dialog, loginUrl, currentUri)
            : webView.View is not null
                ? SaveAsync(webView.View, loginUrl, currentUri?.AbsoluteUri)
                : Task.FromResult(false);

    public static async Task<bool> SaveAsync(NativeWebDialog dialog, string loginUrl, Uri? currentUri = null)
    {
        if (IsLoginPageUrl(currentUri)) return false;
        try
        {
            if (!Uri.TryCreate(loginUrl, UriKind.Absolute, out var baseUri)) return false;
            var manager = dialog.TryGetCookieManager();
            if (manager is null) return false;
            return await SaveFromManagerAsync(manager, baseUri).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"教务会话保存失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public static async Task<bool> SaveAsync(NativeWebView webView, string loginUrl, string? currentUrl = null)
    {
        if (Uri.TryCreate(currentUrl, UriKind.Absolute, out var cur) && IsLoginPageUrl(cur))
            return false;
        try
        {
            if (!Uri.TryCreate(loginUrl, UriKind.Absolute, out var baseUri)) return false;
            var manager = webView.TryGetCookieManager();
            if (manager is null) return false;
            return await SaveFromManagerAsync(manager, baseUri).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"教务会话保存失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> SaveFromManagerAsync(NativeWebViewCookieManager manager, Uri baseUri)
    {
        var cookies = await manager.GetCookiesAsync().ConfigureAwait(true);
        var items = (cookies ?? [])
            .Where(cookie => IsSessionCookie(cookie.Name) && MatchesHost(baseUri.Host, cookie.Domain))
            .Select(cookie => new JwSessionCookie
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
                Secure = cookie.Secure,
                HttpOnly = cookie.HttpOnly,
                ExpiresAt = cookie.Expires == DateTime.MinValue ? null : cookie.Expires.ToUniversalTime(),
            })
            .GroupBy(cookie => (cookie.Name, cookie.Domain, cookie.Path))
            .Select(group => group.Last())
            .ToList();
        if (!items.Any(cookie => cookie.Name == "JSESSIONID")) return false;
        await new JwSessionStore().SaveAsync(new JwSessionFile { Cookies = items }).ConfigureAwait(false);
        JwCaptureService.Log($"教务会话已加密保存：{items.Count} 个 Cookie");
        return true;
    }

    public static Task<int> RestoreAsync(JwWebViewHandle webView, string loginUrl) =>
        webView.Dialog is not null
            ? RestoreAsync(webView.Dialog, loginUrl)
            : webView.View is not null
                ? RestoreAsync(webView.View, loginUrl)
                : Task.FromResult(0);

    public static async Task<int> RestoreAsync(NativeWebDialog dialog, string loginUrl)
    {
        try
        {
            if (!Uri.TryCreate(loginUrl, UriKind.Absolute, out var baseUri)) return 0;
            var manager = dialog.TryGetCookieManager();
            if (manager is null) return 0;
            return await RestoreToManagerAsync(manager, baseUri).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"教务会话恢复失败：{ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    public static async Task<int> RestoreAsync(NativeWebView webView, string loginUrl)
    {
        // Android 端 TryGetCookieManager 恒为 null（会话已由原生 Android.Webkit.CookieManager 持久化），
        // 避免空等 2 秒拖慢教务页面首次导航。
        if (OperatingSystem.IsAndroid()) return 0;
        try
        {
            if (!Uri.TryCreate(loginUrl, UriKind.Absolute, out var baseUri)) return 0;
            var manager = webView.TryGetCookieManager();
            for (var i = 0; manager is null && i < 20; i++)
            {
                await Task.Delay(100).ConfigureAwait(true);
                manager = webView.TryGetCookieManager();
            }
            if (manager is null) return 0;
            return await RestoreToManagerAsync(manager, baseUri).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"教务会话恢复失败：{ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    private static async Task<int> RestoreToManagerAsync(NativeWebViewCookieManager manager, Uri baseUri)
    {
        var file = await new JwSessionStore().LoadAsync().ConfigureAwait(true);
        if (file is null) return 0;
        var restored = 0;
        foreach (var item in file.Cookies.Where(cookie =>
                     IsSessionCookie(cookie.Name) && MatchesHost(baseUri.Host, cookie.Domain)))
        {
            manager.AddOrUpdateCookie(ToCookie(item));
            restored++;
        }
        if (restored > 0) JwCaptureService.Log($"已恢复教务会话：{restored} 个 Cookie");
        return restored;
    }

    /// <summary>判断是否仍停留在教务登录/登出或高校统一身份认证（CAS/SSO）页，避免用未认证的空 JSESSIONID 覆盖已登录会话。</summary>
    internal static bool IsLoginPageUrl(Uri? uri)
    {
        if (uri is null) return false;
        var path = uri.AbsolutePath;
        if (path.Contains("login_slogin", StringComparison.OrdinalIgnoreCase)
            || path.Contains("login_logout", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/login", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/cas/login", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/authserver/login", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/idp/authcenter", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/sso/login", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var host = uri.Host;
        return host.Equals("sos.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("sso.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("cas.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("authserver.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("ids.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("uia.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("pass.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("login.", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSessionCookie(string name) =>
        name.Equals("JSESSIONID", StringComparison.OrdinalIgnoreCase)
        || name.Equals("route", StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesHost(string host, string cookieDomain)
    {
        var domain = cookieDomain.TrimStart('.');
        return host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    internal static System.Net.Cookie ToCookie(JwSessionCookie item)
    {
        var expires = item.ExpiresAt is { } value && value > DateTime.UtcNow
            ? value
            : DateTime.UtcNow.Add(RestoredSessionLifetime);
        return new System.Net.Cookie(item.Name, item.Value, item.Path, item.Domain)
        {
            Secure = item.Secure,
            HttpOnly = item.HttpOnly,
            Expires = expires,
        };
    }
}
