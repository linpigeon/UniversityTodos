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

public sealed class WaterSessionCookie
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
    public bool Secure { get; set; }
    public bool HttpOnly { get; set; }
    public DateTime? ExpiresAt { get; set; }
}

public sealed class WaterSessionFile
{
    public int SchemaVersion { get; set; } = DataCompatibility.CurrentSchemaVersion;
    public List<WaterSessionCookie> Cookies { get; set; } = [];
    public DateTimeOffset SavedAt { get; set; }
}

public sealed class WaterSessionStore
{
    private readonly string _path;

    public WaterSessionStore(string? directory = null)
    {
        _path = Path.Combine(directory ?? AppPaths.DataDirectory, "water-session.json");
    }

    public string Location => _path;

    public async Task<WaterSessionFile?> LoadAsync(CancellationToken ct = default)
    {
        var file = await ProtectedJsonStore.LoadAsync(
            _path, AppJsonContext.Default.WaterSessionFile, allowPlaintext: false, ct: ct).ConfigureAwait(false);
        if (file is null) return null;
        DataCompatibility.Observe(file.SchemaVersion, _path);
        return file.Cookies.Count > 0 ? file : null;
    }

    public async Task SaveAsync(WaterSessionFile file, CancellationToken ct = default)
    {
        file.SavedAt = DateTimeOffset.Now;
        await ProtectedJsonStore.SaveAsync(
            _path, file, AppJsonContext.Default.WaterSessionFile, allowPlaintextFallback: false, ct: ct).ConfigureAwait(false);
    }

    public Task ClearAsync(CancellationToken ct = default) =>
        ProtectedJsonStore.ClearAsync(_path, swallowIoError: false, ct: ct);
}

public static class WaterSessionService
{
    private static readonly TimeSpan RestoredSessionLifetime = TimeSpan.FromDays(30);

    public static async Task<bool> SaveAsync(NativeWebView webView, string? currentUrl = null)
    {
        if (Uri.TryCreate(currentUrl, UriKind.Absolute, out var cur) && IsSsoLoginPageUrl(cur))
            return false;
        try
        {
            var manager = webView.TryGetCookieManager();
            if (manager is null) return false;
            var cookies = await manager.GetCookiesAsync().ConfigureAwait(true);
            var captured = (cookies ?? [])
                .Where(cookie => IsWaterDomain(cookie.Domain))
                .Select(cookie => new WaterSessionCookie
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

            var hasValidHost = captured.Any(cookie =>
                MatchesHost("mapp.zcst.edu.cn", cookie.Domain)
                || MatchesHost("my.zcst.edu.cn", cookie.Domain)
                || MatchesHost("work.zcst.edu.cn", cookie.Domain));
            if (!hasValidHost) return false;

            // 与已保存的统一认证池做增量合并：在信息门户登录时保留已有水费 Cookie，反之亦然。
            var store = new WaterSessionStore();
            var existing = await store.LoadAsync().ConfigureAwait(false);
            var merged = MergeCookies(existing?.Cookies, captured);

            await store.SaveAsync(new WaterSessionFile { Cookies = merged }).ConfigureAwait(false);
            JwCaptureService.Log($"统一认证会话已加密保存：{merged.Count} 个 Cookie（{string.Join(",", merged.Select(cookie => $"{cookie.Name}@{cookie.Domain}{cookie.Path}"))}）");
            return true;
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"统一认证会话保存失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static List<WaterSessionCookie> MergeCookies(
        IEnumerable<WaterSessionCookie>? existing,
        IEnumerable<WaterSessionCookie> incoming)
    {
        var map = new Dictionary<(string Name, string Domain, string Path), WaterSessionCookie>();
        static (string, string, string) Key(WaterSessionCookie c) => (
            c.Name.ToLowerInvariant(),
            c.Domain.TrimStart('.').ToLowerInvariant(),
            string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path);

        if (existing is not null)
        {
            foreach (var c in existing)
            {
                if (!string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Value))
                    map[Key(c)] = c;
            }
        }
        foreach (var c in incoming)
        {
            if (!string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Value))
                map[Key(c)] = c;
        }
        return [.. map.Values];
    }

    /// <summary>判断是否停留在统一身份认证登录页，避免用未认证的空 SESSION 覆盖有效 SSO 会话。</summary>
    internal static bool IsSsoLoginPageUrl(Uri? uri)
    {
        if (uri is null) return false;
        if (uri.Host.Equals("sos.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return uri.AbsolutePath.Contains("/logout", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<int> RestoreAsync(NativeWebView webView)
    {
        try
        {
            var file = await new WaterSessionStore().LoadAsync().ConfigureAwait(true);
            if (file is null)
            {
                JwCaptureService.Log("统一认证会话文件不存在、为空或无法解密");
                return 0;
            }
            var manager = webView.TryGetCookieManager();
            for (var i = 0; manager is null && i < 20; i++)
            {
                await Task.Delay(100).ConfigureAwait(true);
                manager = webView.TryGetCookieManager();
            }
            if (manager is null)
            {
                JwCaptureService.Log("统一认证 CookieManager 等待后仍不可用");
                return 0;
            }
            var expected = file.Cookies.Where(cookie => IsWaterDomain(cookie.Domain)).ToList();
            foreach (var item in expected) manager.AddOrUpdateCookie(ToCookie(item));
            var current = await manager.GetCookiesAsync().ConfigureAwait(true);
            var restored = expected.Count(item => (current ?? []).Any(cookie =>
                cookie.Name == item.Name && cookie.Value == item.Value
                && string.Equals(cookie.Domain, item.Domain, StringComparison.OrdinalIgnoreCase)
                && cookie.Path == item.Path));
            JwCaptureService.Log($"已恢复统一认证会话：{restored}/{expected.Count} 个 Cookie；当前可读出 {current?.Count ?? 0} 个");
            if (restored != expected.Count)
                JwCaptureService.Log("恢复后核对不符，目标为：" + string.Join(",", expected.Select(cookie => $"{cookie.Name}@{cookie.Domain}{cookie.Path}")));
            return restored;
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"统一认证会话恢复失败：{ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    internal static bool IsWaterDomain(string cookieDomain)
    {
        var domain = cookieDomain.TrimStart('.');
        return domain.Equals("zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.Equals("sos.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.Equals("my.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.Equals("mapp.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.Equals("work.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.Equals("mucp.zcst.edu.cn", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool MatchesHost(string host, string cookieDomain)
    {
        var domain = cookieDomain.TrimStart('.');
        return host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    internal static System.Net.Cookie ToCookie(WaterSessionCookie item)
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
