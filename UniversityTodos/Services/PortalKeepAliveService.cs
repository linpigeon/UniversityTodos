using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

public enum PortalKeepAliveOutcome
{
    NoSession,
    Alive,
    Expired,
    TransientError,
}

public sealed record PortalKeepAliveProbeResult(
    PortalKeepAliveOutcome Outcome,
    string Message,
    bool ReauthenticatedViaSso = false,
    bool CookiesUpdated = false);

/// <summary>
/// 珠海科技学院信息门户（my.zcst.edu.cn）与统一身份认证（sos.zcst.edu.cn）双层保活服务：
/// <list type="number">
/// <item><b>轻量滑动心跳</b>：每 10 分钟携带加密保存的 Cookie 访问门户只读鉴权端点
/// <c>/_web/fusionportal/checkUser.jsp</c>（<c>AllowAutoRedirect=false</c>），返回 200 即重置空闲计时器；</item>
/// <item><b>CAS SSO 无感换票</b>：若门户返回 302 指向 <c>sos.zcst.edu.cn/login?service=...</c>，
/// 携带统一认证 Cookie 跟进一次（最多 6 跳，只走已有有效票据的重定向链，不碰登录表单与验证码）。
/// 只要统一认证仍有效即可自动换回全新门户 <c>JSESSIONID</c> 并持久化；</item>
/// <item><b>失效即熔断</b>：若统一认证返回 200 登录页，说明整体 SSO 已过期，立即停止心跳循环防止风控。</item>
/// </list>
/// </summary>
public sealed class PortalKeepAliveService : IDisposable
{
    public const string DefaultCheckUserUrl =
        "https://my.zcst.edu.cn/_web/fusionportal/checkUser.jsp?_p=YXM9MSZwPTEmbT1OJg__";

    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(10);
    private const int MaxRedirectHops = 6;
    private const int MaxConsecutiveTransientErrors = 5;

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly WaterSessionStore _store;
    private readonly HttpClient _http;
    private readonly TimeSpan _interval;
    private readonly Uri _checkUri;
    private readonly object _gate = new();

    private CancellationTokenSource? _loopCts;
    private bool _disposed;

    public event Action<PortalKeepAliveProbeResult>? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _loopCts is { IsCancellationRequested: false };
        }
    }

    public PortalKeepAliveService(
        WaterSessionStore? store = null,
        HttpMessageHandler? handler = null,
        TimeSpan? interval = null,
        string? checkUserUrl = null)
    {
        _store = store ?? new WaterSessionStore();
        _interval = interval ?? DefaultInterval;
        _checkUri = Uri.TryCreate(checkUserUrl, UriKind.Absolute, out var custom)
            ? custom
            : new Uri(DefaultCheckUserUrl);

        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        }
        else
        {
            _http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            {
                Timeout = TimeSpan.FromSeconds(15),
            };
        }
    }

    /// <summary>启动或重置 10 分钟保活循环。</summary>
    public void Start(bool probeImmediately = false)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return;
            previous = _loopCts;
            cts = _loopCts = new CancellationTokenSource();
        }

        if (previous is not null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            try { previous.Dispose(); } catch (ObjectDisposedException) { }
        }

        _ = RunLoopAsync(probeImmediately, cts);
    }

    /// <summary>停止保活循环。</summary>
    public void Stop()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _loopCts;
            _loopCts = null;
        }

        if (previous is null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        try { previous.Dispose(); } catch (ObjectDisposedException) { }
    }

    private async Task RunLoopAsync(bool probeImmediately, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var consecutiveErrors = 0;
        try
        {
            if (probeImmediately)
            {
                var first = await ProbeOnceAsync(ct).ConfigureAwait(false);
                if (!HandleLoopResult(first, ref consecutiveErrors)) return;
            }

            using var timer = new PeriodicTimer(_interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var result = await ProbeOnceAsync(ct).ConfigureAwait(false);
                if (!HandleLoopResult(result, ref consecutiveErrors)) return;
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止或被新会话重启取代。
        }
        catch (Exception ex)
        {
            JwLog.Log($"portal-keepalive: 循环异常 {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_loopCts, cts))
                {
                    _loopCts = null;
                    try { cts.Dispose(); } catch (ObjectDisposedException) { }
                }
            }
        }
    }

    private bool HandleLoopResult(PortalKeepAliveProbeResult result, ref int consecutiveErrors)
    {
        StatusChanged?.Invoke(result);
        switch (result.Outcome)
        {
            case PortalKeepAliveOutcome.Alive:
                consecutiveErrors = 0;
                return true;

            case PortalKeepAliveOutcome.Expired:
            case PortalKeepAliveOutcome.NoSession:
                return false;

            case PortalKeepAliveOutcome.TransientError:
                consecutiveErrors++;
                if (consecutiveErrors >= MaxConsecutiveTransientErrors)
                {
                    StatusChanged?.Invoke(new PortalKeepAliveProbeResult(
                        PortalKeepAliveOutcome.TransientError,
                        "信息门户：连续多次心跳异常，已暂停保活（重新登录后自动恢复）"));
                    return false;
                }
                return true;

            default:
                return false;
        }
    }

    /// <summary>执行一次门户心跳（门户 302 时自动尝试经由统一认证无感换票）。</summary>
    public async Task<PortalKeepAliveProbeResult> ProbeOnceAsync(CancellationToken ct = default)
    {
        WaterSessionFile? session;
        try
        {
            session = await _store.LoadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            JwLog.Log($"portal-keepalive: 读取统一认证会话失败 {ex.GetType().Name}: {ex.Message}");
            return new PortalKeepAliveProbeResult(PortalKeepAliveOutcome.NoSession, "信息门户：未保存登录状态");
        }

        if (session is null || session.Cookies.Count == 0)
            return new PortalKeepAliveProbeResult(PortalKeepAliveOutcome.NoSession, "信息门户：未保存登录状态");

        var hasRelevantCookie = session.Cookies.Any(c =>
            !string.IsNullOrWhiteSpace(c.Value)
            && (WaterSessionService.MatchesHost(_checkUri.Host, c.Domain)
                || WaterSessionService.MatchesHost("sos.zcst.edu.cn", c.Domain)));
        if (!hasRelevantCookie)
            return new PortalKeepAliveProbeResult(PortalKeepAliveOutcome.NoSession, "信息门户：未保存登录状态");

        var workingCookies = session.Cookies
            .Select(c => new WaterSessionCookie
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain,
                Path = c.Path,
                Secure = c.Secure,
                HttpOnly = c.HttpOnly,
                ExpiresAt = c.ExpiresAt,
            })
            .ToList();

        var currentUri = _checkUri;
        var visitedSso = false;
        var cookiesChanged = false;

        try
        {
            for (var hop = 0; hop <= MaxRedirectHops; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
                req.Headers.TryAddWithoutValidation("Referer", $"{_checkUri.GetLeftPart(UriPartial.Authority)}/");

                var cookieHeader = BuildCookieHeader(workingCookies, currentUri);
                if (cookieHeader.Length > 0)
                    req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                var statusCode = (int)resp.StatusCode;

                if (MergeResponseCookies(workingCookies, currentUri.Host, resp))
                    cookiesChanged = true;

                // 重定向：仅允许在受信任校内域（my.zcst.edu.cn / sos.zcst.edu.cn）之间跟进 CAS 换票链。
                if (statusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (!IsTrustedCampusRedirectHost(nextUri.Host))
                    {
                        JwLog.Log($"portal-keepalive: 拦截非校内域重定向 {nextUri.Host}");
                        return new PortalKeepAliveProbeResult(
                            PortalKeepAliveOutcome.Expired,
                            "信息门户：统一身份认证已过期，请重新登录");
                    }

                    if (nextUri.Host.Equals("sos.zcst.edu.cn", StringComparison.OrdinalIgnoreCase))
                    {
                        // 如果没有 sos.zcst.edu.cn 凭据，说明无法无感换票，直接判定过期，不发多余请求。
                        if (!HasCookieForHost(workingCookies, "sos.zcst.edu.cn"))
                        {
                            JwLog.Log("portal-keepalive: 门户 302 到统一认证，但本地无 sos.zcst.edu.cn Cookie");
                            return new PortalKeepAliveProbeResult(
                                PortalKeepAliveOutcome.Expired,
                                "信息门户：登录状态已过期，请重新登录");
                        }
                        visitedSso = true;
                    }

                    currentUri = nextUri;
                    continue;
                }

                if (statusCode == 200)
                {
                    // 停在 sos.zcst.edu.cn/login 返回 200 = 需要人工重新登录（含可能的滑块/扫码）。
                    if (currentUri.Host.Equals("sos.zcst.edu.cn", StringComparison.OrdinalIgnoreCase))
                    {
                        JwLog.Log("portal-keepalive: 统一身份认证返回登录页（HTTP 200），会话已过期");
                        return new PortalKeepAliveProbeResult(
                            PortalKeepAliveOutcome.Expired,
                            "信息门户：统一身份认证已过期，请重新登录");
                    }

                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (LooksLikeSsoLoginPage(body))
                    {
                        JwLog.Log("portal-keepalive: 返回内容命中统一认证登录页特征，判定已过期");
                        return new PortalKeepAliveProbeResult(
                            PortalKeepAliveOutcome.Expired,
                            "信息门户：统一身份认证已过期，请重新登录");
                    }

                    // 确认已经回到门户域并拿到 200：回写任何轮换或新换取的 Cookie。
                    if (cookiesChanged)
                    {
                        try
                        {
                            await _store.SaveAsync(new WaterSessionFile { Cookies = workingCookies }, ct)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            JwLog.Log($"portal-keepalive: 回写 Cookie 失败 {ex.Message}");
                        }
                    }

                    var nowText = DateTime.Now.ToString("HH:mm");
                    var msg = visitedSso
                        ? $"信息门户：已通过统一认证无感续期（{nowText}）"
                        : $"信息门户：会话保活中（上次续期 {nowText}）";
                    JwLog.Log($"portal-keepalive: 成功 visitedSso={visitedSso} cookiesUpdated={cookiesChanged}");
                    return new PortalKeepAliveProbeResult(
                        PortalKeepAliveOutcome.Alive,
                        msg,
                        ReauthenticatedViaSso: visitedSso,
                        CookiesUpdated: cookiesChanged);
                }

                if (statusCode == 401)
                {
                    return new PortalKeepAliveProbeResult(
                        PortalKeepAliveOutcome.Expired,
                        "信息门户：登录状态已过期，请重新登录");
                }

                JwLog.Log($"portal-keepalive: 非预期状态码 HTTP {statusCode} url={currentUri}");
                return new PortalKeepAliveProbeResult(
                    PortalKeepAliveOutcome.TransientError,
                    $"信息门户：保活暂不可用（HTTP {statusCode}）");
            }

            JwLog.Log("portal-keepalive: 重定向超过上限，判定会话失效");
            return new PortalKeepAliveProbeResult(
                PortalKeepAliveOutcome.Expired,
                "信息门户：登录状态已过期，请重新登录");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            JwLog.Log($"portal-keepalive: 网络异常 {ex.GetType().Name}: {ex.Message}");
            return new PortalKeepAliveProbeResult(
                PortalKeepAliveOutcome.TransientError,
                "信息门户：网络波动，稍后重试保活");
        }
    }

    internal static bool IsTrustedCampusRedirectHost(string host) =>
        host.Equals("my.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
        || host.Equals("sos.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
        || host.Equals("mapp.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
        || host.Equals("work.zcst.edu.cn", StringComparison.OrdinalIgnoreCase);

    internal static bool LooksLikeSsoLoginPage(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return false;
        return html.Contains("请输入学工号", StringComparison.OrdinalIgnoreCase)
               || html.Contains("sos.zcst.edu.cn/login", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCookieForHost(List<WaterSessionCookie> cookies, string host) =>
        cookies.Any(c => !string.IsNullOrWhiteSpace(c.Value) && WaterSessionService.MatchesHost(host, c.Domain));

    private static string BuildCookieHeader(List<WaterSessionCookie> cookies, Uri targetUri)
    {
        var path = string.IsNullOrWhiteSpace(targetUri.AbsolutePath) ? "/" : targetUri.AbsolutePath;
        var matched = cookies
            .Where(c => !string.IsNullOrWhiteSpace(c.Name)
                        && !string.IsNullOrWhiteSpace(c.Value)
                        && WaterSessionService.MatchesHost(targetUri.Host, c.Domain)
                        && path.StartsWith(string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path, StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last());
        return string.Join("; ", matched.Select(c => $"{c.Name}={c.Value}"));
    }

    private static bool MergeResponseCookies(List<WaterSessionCookie> cookies, string host, HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var rawValues))
            return false;

        var changed = false;
        foreach (var raw in rawValues)
        {
            var parsed = JwKeepAliveService.ParseSetCookie(raw, host);
            if (parsed is null || !WaterSessionService.IsWaterDomain(parsed.Domain)) continue;

            var existing = cookies.FirstOrDefault(c =>
                c.Name.Equals(parsed.Name, StringComparison.OrdinalIgnoreCase)
                && c.Domain.TrimStart('.').Equals(parsed.Domain.TrimStart('.'), StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path).Equals(parsed.Path, StringComparison.Ordinal));

            if (existing is not null)
            {
                if (!string.Equals(existing.Value, parsed.Value, StringComparison.Ordinal))
                {
                    existing.Value = parsed.Value;
                    existing.Secure = parsed.Secure;
                    existing.HttpOnly = parsed.HttpOnly;
                    existing.ExpiresAt = parsed.ExpiresAt;
                    changed = true;
                }
            }
            else
            {
                cookies.Add(new WaterSessionCookie
                {
                    Name = parsed.Name,
                    Value = parsed.Value,
                    Domain = parsed.Domain,
                    Path = parsed.Path,
                    Secure = parsed.Secure,
                    HttpOnly = parsed.HttpOnly,
                    ExpiresAt = parsed.ExpiresAt,
                });
                changed = true;
            }
        }
        return changed;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
        _http.Dispose();
    }
}
