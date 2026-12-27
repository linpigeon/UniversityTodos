using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

public enum JwKeepAliveOutcome
{
    NoSession,
    Alive,
    Expired,
    TransientError,
}

public sealed record JwKeepAliveProbeResult(
    JwKeepAliveOutcome Outcome,
    string Message,
    bool CookiesRotated = false);

/// <summary>
/// 教务系统轻量滑动保活服务（纯 HttpClient，不启动 WebView，不触发验证码）。
/// <para>
/// 正方新教务服务端 <c>JSESSIONID</c> 通常在 20–30 分钟无请求后失效。
/// 本服务在用户手动完成一次登录（含滑块验证码）后，每 10 分钟携带加密保存的
/// <c>JSESSIONID</c> 与 <c>route</c> 发一次只读菜单心跳（<c>AllowAutoRedirect=false</c>）：
/// <list type="bullet">
/// <item>返回 200（非登录页）→ 重置服务端空闲计时器；若服务端通过 <c>Set-Cookie</c> 轮换了 Cookie 则自动回写；</item>
/// <item>返回 302 / 401 或登录页内容 → 立刻熔断停止心跳，避免无效请求触发风控，并通知界面登录态已过期；</item>
/// <item>偶发网络波动 → 宽容重试，连续失败超过上限后自动暂停。</item>
/// </list>
/// </para>
/// </summary>
public sealed class JwKeepAliveService : IDisposable
{
    public const string HeartbeatPath = "/xtgl/index_initMenu.html";
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(10);
    private const int MaxConsecutiveTransientErrors = 5;

    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly JwSessionStore _store;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();

    private CancellationTokenSource? _loopCts;
    private bool _disposed;

    public event Action<JwKeepAliveProbeResult>? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _loopCts is { IsCancellationRequested: false };
        }
    }

    public JwKeepAliveService(
        JwSessionStore? store = null,
        HttpMessageHandler? handler = null,
        TimeSpan? interval = null)
    {
        _store = store ?? new JwSessionStore();
        _interval = interval ?? DefaultInterval;
        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttp = true;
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
            _ownsHttp = true;
        }
    }

    /// <summary>构建教务只读心跳端点（保留原协议、主机、端口及正方子路径上下文如 <c>/jwglxt</c>）。</summary>
    public static bool TryBuildHeartbeatUri(string? loginUrl, out Uri heartbeatUri)
    {
        heartbeatUri = null!;
        if (!PlatformUrlValidator.TryGetSafeWebUri(loginUrl, out var baseUri))
            return false;
        var prefix = UniversalAcademicParser.ExtractZhengfangContextPrefix(loginUrl);
        heartbeatUri = new Uri($"{baseUri.GetLeftPart(UriPartial.Authority)}{prefix}{HeartbeatPath}");
        return true;
    }

    /// <summary>启动（或重置）定时保活循环。</summary>
    public void Start(string? loginUrl, bool probeImmediately = false)
    {
        if (!TryBuildHeartbeatUri(loginUrl, out var heartbeatUri))
        {
            Stop();
            return;
        }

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

        _ = RunLoopAsync(heartbeatUri, probeImmediately, cts);
    }

    /// <summary>停止当前保活循环。</summary>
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

    private async Task RunLoopAsync(Uri heartbeatUri, bool probeImmediately, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var consecutiveErrors = 0;
        try
        {
            if (probeImmediately)
            {
                var first = await ProbeOnceAsync(heartbeatUri, ct).ConfigureAwait(false);
                if (!HandleLoopResult(first, ref consecutiveErrors)) return;
            }

            using var timer = new PeriodicTimer(_interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var result = await ProbeOnceAsync(heartbeatUri, ct).ConfigureAwait(false);
                if (!HandleLoopResult(result, ref consecutiveErrors)) return;
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消或被新一轮会话重启取代。
        }
        catch (Exception ex)
        {
            JwLog.Log($"jw-keepalive: 循环异常 {ex.GetType().Name}: {ex.Message}");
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

    private bool HandleLoopResult(JwKeepAliveProbeResult result, ref int consecutiveErrors)
    {
        StatusChanged?.Invoke(result);

        switch (result.Outcome)
        {
            case JwKeepAliveOutcome.Alive:
                consecutiveErrors = 0;
                return true;

            case JwKeepAliveOutcome.Expired:
            case JwKeepAliveOutcome.NoSession:
                // 失效即熔断：绝不再反复请求，防止触发正方盾或网关风控。
                return false;

            case JwKeepAliveOutcome.TransientError:
                consecutiveErrors++;
                if (consecutiveErrors >= MaxConsecutiveTransientErrors)
                {
                    StatusChanged?.Invoke(new JwKeepAliveProbeResult(
                        JwKeepAliveOutcome.TransientError,
                        "教务系统：连续多次心跳超时，已暂停保活（重新登录后自动恢复）"));
                    return false;
                }
                return true;

            default:
                return false;
        }
    }

    /// <summary>执行单次轻量保活探测（也可供测试直接断言结果与 Cookie 轮换）。</summary>
    public async Task<JwKeepAliveProbeResult> ProbeOnceAsync(string? loginUrl, CancellationToken ct = default)
    {
        if (!TryBuildHeartbeatUri(loginUrl, out var uri))
            return new JwKeepAliveProbeResult(JwKeepAliveOutcome.NoSession, "教务系统：未配置有效网址");
        return await ProbeOnceAsync(uri, ct).ConfigureAwait(false);
    }

    internal async Task<JwKeepAliveProbeResult> ProbeOnceAsync(Uri heartbeatUri, CancellationToken ct = default)
    {
        JwSessionFile? session;
        try
        {
            session = await _store.LoadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            JwLog.Log($"jw-keepalive: 读取会话失败 {ex.GetType().Name}: {ex.Message}");
            return new JwKeepAliveProbeResult(JwKeepAliveOutcome.NoSession, "教务系统：未保存登录状态");
        }

        if (session is null)
            return new JwKeepAliveProbeResult(JwKeepAliveOutcome.NoSession, "教务系统：未保存登录状态");

        var matchingCookies = session.Cookies
            .Where(c => JwSessionService.IsSessionCookie(c.Name)
                        && JwSessionService.MatchesHost(heartbeatUri.Host, c.Domain)
                        && !string.IsNullOrWhiteSpace(c.Value))
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        if (!matchingCookies.Any(c => c.Name.Equals("JSESSIONID", StringComparison.OrdinalIgnoreCase)))
            return new JwKeepAliveProbeResult(JwKeepAliveOutcome.NoSession, "教务系统：未保存登录状态");

        var cookieHeader = string.Join("; ", matchingCookies.Select(c => $"{c.Name}={c.Value}"));

        using var req = new HttpRequestMessage(HttpMethod.Get, heartbeatUri);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        req.Headers.TryAddWithoutValidation("Referer", $"{heartbeatUri.GetLeftPart(UriPartial.Authority)}/");
        req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var statusCode = (int)resp.StatusCode;

            // 301/302/303/307/308 或 401：正方教务未登录时会 302 跳回 login_slogin.html 或统一认证页。
            if (statusCode is >= 300 and < 400 or 401)
            {
                var location = resp.Headers.Location?.ToString() ?? string.Empty;
                JwLog.Log($"jw-keepalive: 会话已过期 HTTP {statusCode} Location={location}");
                return new JwKeepAliveProbeResult(
                    JwKeepAliveOutcome.Expired,
                    "教务系统：登录状态已过期，请重新登录");
            }

            if (statusCode == 200)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (LooksLikeLoginPage(body))
                {
                    JwLog.Log("jw-keepalive: HTTP 200 但返回登录页特征，判定会话已过期");
                    return new JwKeepAliveProbeResult(
                        JwKeepAliveOutcome.Expired,
                        "教务系统：登录状态已过期，请重新登录");
                }

                var rotated = await TryApplyRotatedCookiesAsync(session, heartbeatUri.Host, resp, ct)
                    .ConfigureAwait(false);
                var nowText = DateTime.Now.ToString("HH:mm");
                JwLog.Log($"jw-keepalive: 续期成功 ({nowText}) rotated={rotated}");
                return new JwKeepAliveProbeResult(
                    JwKeepAliveOutcome.Alive,
                    $"教务系统：会话保活中（上次续期 {nowText}）",
                    rotated);
            }

            JwLog.Log($"jw-keepalive: 异常状态码 HTTP {statusCode}");
            return new JwKeepAliveProbeResult(
                JwKeepAliveOutcome.TransientError,
                $"教务系统：保活暂不可用（HTTP {statusCode}）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            JwLog.Log($"jw-keepalive: 网络异常 {ex.GetType().Name}: {ex.Message}");
            return new JwKeepAliveProbeResult(
                JwKeepAliveOutcome.TransientError,
                "教务系统：网络波动，稍后重试保活");
        }
    }

    internal static bool LooksLikeLoginPage(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return false;
        return html.Contains("login_slogin", StringComparison.OrdinalIgnoreCase)
               || html.Contains("name=\"dlsfbxyzm\"", StringComparison.OrdinalIgnoreCase)
               || html.Contains("zfdun_captcha", StringComparison.OrdinalIgnoreCase)
               || (html.Contains("id=\"csrftoken\"", StringComparison.OrdinalIgnoreCase)
                   && html.Contains("id=\"yhm\"", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> TryApplyRotatedCookiesAsync(
        JwSessionFile session,
        string host,
        HttpResponseMessage resp,
        CancellationToken ct)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var rawValues))
            return false;

        var changed = false;
        foreach (var raw in rawValues)
        {
            var parsed = ParseSetCookie(raw, host);
            if (parsed is null || !JwSessionService.IsSessionCookie(parsed.Name)) continue;

            var existing = session.Cookies.FirstOrDefault(c =>
                c.Name.Equals(parsed.Name, StringComparison.OrdinalIgnoreCase)
                && JwSessionService.MatchesHost(host, c.Domain));

            if (existing is not null)
            {
                if (!string.Equals(existing.Value, parsed.Value, StringComparison.Ordinal))
                {
                    existing.Value = parsed.Value;
                    existing.Path = parsed.Path;
                    existing.Secure = parsed.Secure;
                    existing.HttpOnly = parsed.HttpOnly;
                    existing.ExpiresAt = parsed.ExpiresAt;
                    changed = true;
                }
            }
            else
            {
                session.Cookies.Add(parsed);
                changed = true;
            }
        }

        if (changed)
        {
            try
            {
                await _store.SaveAsync(session, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                JwLog.Log($"jw-keepalive: 轮换 Cookie 回写失败 {ex.Message}");
            }
        }

        return changed;
    }

    internal static JwSessionCookie? ParseSetCookie(string rawHeader, string defaultHost)
    {
        if (string.IsNullOrWhiteSpace(rawHeader)) return null;
        var parts = rawHeader.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var eq = parts[0].IndexOf('=');
        if (eq <= 0) return null;

        var name = parts[0][..eq].Trim();
        var value = parts[0][(eq + 1)..].Trim();
        if (name.Length == 0 || value.Length == 0) return null;

        var cookie = new JwSessionCookie
        {
            Name = name,
            Value = value,
            Domain = defaultHost,
            Path = "/",
        };

        for (var i = 1; i < parts.Length; i++)
        {
            var token = parts[i].Trim();
            if (token.Equals("Secure", StringComparison.OrdinalIgnoreCase))
                cookie.Secure = true;
            else if (token.Equals("HttpOnly", StringComparison.OrdinalIgnoreCase))
                cookie.HttpOnly = true;
            else if (token.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))
            {
                var p = token[5..].Trim();
                if (p.Length > 0) cookie.Path = p;
            }
            else if (token.StartsWith("Domain=", StringComparison.OrdinalIgnoreCase))
            {
                var d = token[7..].Trim();
                if (d.Length > 0) cookie.Domain = d;
            }
            else if (token.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase)
                     && int.TryParse(token[8..].Trim(), out var maxAge))
            {
                cookie.ExpiresAt = maxAge > 0 ? DateTime.UtcNow.AddSeconds(maxAge) : DateTime.UtcNow.AddSeconds(-1);
            }
        }

        return cookie;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
        if (_ownsHttp) _http.Dispose();
    }
}
