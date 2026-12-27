using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace UniversityTodos.Services;

/// <summary>
/// 学习通（超星）的 WebView 登录：加载统一登录页，登录成功后从 Cookie 捕获会话。
/// 与 <see cref="YktLoginService"/> 同款结构：桌面走 Avalonia 的 CookieManager 抽象，
/// Android 走平台注入的原生读取（Avalonia 的抽象在 Android 上不可用）。
/// </summary>
public static class ChaoxingLoginService
{
    /// <summary>超星统一登录页（新版，含扫码与账号密码两种入口；refer 使用 HTTPS 避免移动端明文跳转报错）。</summary>
    public const string LoginUrl = ChaoxingUrls.LoginPage;

    /// <summary>Android 注入的原生 Cookie 读取（返回 chaoxing.com 域按优先级去重后的 Cookie）。</summary>
    public static Func<Task<string?>>? CookieReaderOverride { get; set; }

    /// <summary>Android 注入的原生 Cookie 清理。</summary>
    public static Func<Task>? CookieClearOverride { get; set; }

    /// <summary>
    /// 尝试从 WebView 捕获学习通会话：chaoxing.com 域里有有效 <c>_uid</c> cookie 即视为已登录。
    /// 桌面端按业务域名优先级去重并跳过过期 Cookie，防止 <c>passport2</c> 同名 Cookie 覆盖业务域。
    /// </summary>
    public static async Task<ChaoxingSessionFile?> CaptureAsync(NativeWebView webView)
    {
        if (CookieReaderOverride is not null)
        {
            var raw = await CookieReaderOverride().ConfigureAwait(true);
            var parsed = ChaoxingCookieHelper.ParsePastedCookieHeader(raw);
            return parsed is not { } p
                ? null
                : new ChaoxingSessionFile
                {
                    CookieHeader = p.CookieHeader,
                    Uid = p.Uid,
                    SavedAt = DateTimeOffset.Now,
                };
        }

        var manager = webView.TryGetCookieManager();
        if (manager is null) return null;

        var cookies = await manager.GetCookiesAsync().ConfigureAwait(true);
        if (cookies is null) return null;

        var extracted = ChaoxingCookieHelper.ExtractSession(
            cookies.Cast<Cookie>().Select(c => (
                c.Name,
                c.Value,
                c.Domain,
                YktSession.TryNormalizeCookieExpiry(c.Expires))));

        return extracted is not { } session
            ? null
            : new ChaoxingSessionFile
            {
                CookieHeader = session.CookieHeader,
                Uid = session.Uid,
                SavedAt = DateTimeOffset.Now,
            };
    }

    /// <summary>清掉 WebView 里 chaoxing.com 域的 Cookie（退出登录；Android 走全局 CookieManager 不依赖存活的 WebView）。</summary>
    public static async Task ClearCookiesAsync(NativeWebView? webView)
    {
        if (CookieClearOverride is not null)
        {
            await CookieClearOverride().ConfigureAwait(true);
            return;
        }

        if (webView is null) return;

        try
        {
            var manager = webView.TryGetCookieManager();
            if (manager is null) return;
            var cookies = await manager.GetCookiesAsync().ConfigureAwait(true);
            if (cookies is null) return;
            foreach (var c in cookies.Cast<Cookie>()
                         .Where(c => ChaoxingCookieHelper.IsChaoxingDomain(c.Domain))
                         .ToList())
            {
                try { manager.DeleteCookie(c); }
                catch (Exception) { /* 单个删除失败继续删其它的 */ }
            }
        }
        catch (Exception)
        {
            // 清理失败不影响本地会话文件的清除。
        }
    }
}
