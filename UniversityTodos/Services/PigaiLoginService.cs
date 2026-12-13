using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace UniversityTodos.Services;

/// <summary>
/// 批改网（pigai.org）的 WebView 登录：加载站点首页（账号密码表单就在首页上），
/// 登录成功后从 Cookie 捕获会话。
/// <para>
/// 与 <see cref="YktLoginService"/> / <see cref="ChaoxingLoginService"/> 同款结构：
/// 桌面走 Avalonia 的 CookieManager 抽象，Android 走平台注入的原生读取。
/// </para>
/// <para>
/// 官网页面用于手动登录、第三方登录，以及直接 POST 不可用时的回退；应用只捕获会话 Cookie
/// （且用 DPAPI 加密落盘）。可选的账密直接 POST 由 <see cref="PigaiDirectLoginService"/> 实现。
/// </para>
/// </summary>
public static class PigaiLoginService
{
    /// <summary>
    /// 登录入口。直接用首页——批改网的账号密码表单就渲染在首页上
    /// （<c>POST /index.php?a=login</c>，字段 <c>username</c> / <c>password</c> / <c>remember</c>）。
    /// <c>?a=loginForm</c> 未登录时会 302 回首页，没必要单独用它。
    /// </summary>
    public const string LoginUrl = "https://www.pigai.org/";

    /// <summary>未完成作文列表页，登录成功后导航过去以便立刻看到内容。</summary>
    public const string WaitCompleteUrl = "https://www.pigai.org/index.php?c=write&a=waitComplete&bf=4";

    public const string WeChatLoginUrl = "https://www.pigai.org/d3/weixin/wxlogin.html";

    internal static string BuildCredentialLoginScript(string account, string password) =>
        "(()=>{" +
        "var a=document.querySelector('#username'),p=document.querySelector('#password'),b=document.querySelector('#ulogin');" +
        "if(!a||!p||!b)return '';" +
        $"a.value={System.Text.Json.JsonSerializer.Serialize(account, AppJsonContext.Default.String)};p.value={System.Text.Json.JsonSerializer.Serialize(password, AppJsonContext.Default.String)};" +
        "a.dispatchEvent(new Event('input',{bubbles:true}));p.dispatchEvent(new Event('input',{bubbles:true}));" +
        "a.dispatchEvent(new Event('change',{bubbles:true}));p.dispatchEvent(new Event('change',{bubbles:true}));" +
        "b.click();return 'submitted';})()";

    /// <summary>Android 注入的原生 Cookie 读取（返回 pigai.org 域的整条 Cookie）。</summary>
    public static Func<Task<string?>>? CookieReaderOverride { get; set; }

    /// <summary>Android 注入的原生 Cookie 清理。</summary>
    public static Func<Task>? CookieClearOverride { get; set; }

    private static bool IsPigaiDomain(string domain) =>
        domain.EndsWith("pigai.org", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 在页面上下文里探测登录态，返回 <c>'in'</c> / <c>'out'</c>（尚未拿到结果时返回空串）。
    /// <para>
    /// <b>脚本必须同步返回，不能返回 Promise。</b>与 <see cref="YktLoginService.CourseProbeScript"/>
    /// 同一个坑：WebView2 的 ExecuteScript 不会等待 Promise，而是把「等待中的 Promise 对象」
    /// 序列化成 <c>{}</c>。所以脚本只负责发起 fetch 并把结果写进
    /// <c>window.__hrPigaiLogin</c>，本次同步读出上一次的结果，下一次轮询再取新的。
    /// </para>
    /// <para>
    /// 探测目标是<b>必须登录才能访问的页面</b>（未完成作文列表）。批改网未登录时该页
    /// 返回 200 但渲染「请先登录」，所以判定必须看<b>响应正文</b>而不是状态码——
    /// 这一点与「受限页面也返回 200」的实测结论一致。
    /// </para>
    /// </summary>
    public const string LoginProbeScript =
        "(()=>{" +
        "try{" +
        "var h=(location.hostname||'').toLowerCase();" +
        "if(h!=='pigai.org'&&!h.endsWith('.pigai.org'))return 'out';" +
        "var bodyText=(document.body&&document.body.innerText)||'';" +
        "if(bodyText.indexOf('请先登录')<0&&bodyText.indexOf('使用此功能')<0&&" +
        "(bodyText.indexOf('我的题库')>=0||bodyText.indexOf('查找作文')>=0||bodyText.indexOf('作文ID')>=0))" +
        "return 'in';" +
        "var prev=window.__hrPigaiLogin||'';" +
        "if(!window.__hrPigaiPending){" +
        "window.__hrPigaiPending=true;" +
        "fetch('/index.php?c=write&a=waitComplete&bf=4',{credentials:'include',cache:'no-store'})" +
        ".then(r=>r.ok?r.text():'请先登录')" +
        ".then(t=>{" +
        "var ok=!!t&&t.indexOf('请先登录')<0&&t.indexOf('redirect_msg')<0;" +
        "window.__hrPigaiLogin=ok?'in':'out';" +
        "})" +
        ".catch(()=>{window.__hrPigaiLogin='';})" +
        ".finally(()=>{window.__hrPigaiPending=false;});" +
        "}" +
        "return prev;" +
        "}catch(e){return '';}" +
        "})()";

    /// <summary>单次 InvokeScript 的超时；页面跳转或 WebView 未就绪时它可能长时间不返回。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 在 UI 线程上探测一次登录态（与 <see cref="YktLoginService.TryProbeAsync"/> 同款）。
    /// <para>
    /// 必须是 async 且正常 await：WebView2 执行脚本的结果通过窗口消息回来，
    /// 只有让 UI 线程继续泵消息才会完成。外层再套超时：WebView 未就绪或页面正在跳转时
    /// <c>InvokeScript</c> 可能长时间不返回，不能让轮询被它拖住。
    /// </para>
    /// </summary>
    /// <returns>拿到状态时返回 "in"/"out"；超时或未就绪返回 null。</returns>
    public static async Task<string?> TryProbeAsync(
        NativeWebView webView, CancellationToken ct = default, PageReadyGate? pageGate = null)
    {
        if (pageGate is { IsReady: false }) return null;
        var script = InvokeScriptAsync(webView);
        var delay = Task.Delay(ProbeTimeout, ct);

        var finished = await Task.WhenAny(script, delay).ConfigureAwait(true);
        if (!ReferenceEquals(finished, script))
        {
            script.Observe();
            delay.Observe();
            return null;
        }

        // 计时器抢输后仍会继续跑；登录页关闭时 ct 取消它，不观察会变成未观察异常。
        delay.Observe();

        var raw = await script.ConfigureAwait(true);
        var code = raw?.Trim().Trim('"');
        return string.IsNullOrEmpty(code) ? null : code;
    }

    private static async Task<string?> InvokeScriptAsync(NativeWebView webView)
    {
        try
        {
            return await webView.InvokeScript(LoginProbeScript).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 页面正在跳转或适配器尚未就绪。
            return null;
        }
    }

    /// <summary>
    /// 在给定 WebView 上等待登录完成（严格照搬 <see cref="YktLoginService.WaitForLoginAsync"/> 的形状）。
    /// <para>
    /// <b>必须从 UI 线程调用，且本方法刻意不在 await 上用 ConfigureAwait(false)。</b>
    /// <see cref="NativeWebView"/> 是 COM/STA 控件，所有成员只能在 UI 线程访问；
    /// 续体一旦被切到线程池，<c>InvokeScript</c> 永远不会返回，表现为
    /// 「页面已经登录了，但状态一直不动」。
    /// </para>
    /// <para>
    /// 与雨课堂的差别只有判定方式：雨课堂看接口状态码 200，这里看探测脚本的
    /// <c>'in'/'out'</c>（因为批改网受限页未登录时也返回 200）。
    /// </para>
    /// </summary>
    /// <param name="webView">已挂载的 WebView；可在后台隐藏，转人工时显示同一实例。</param>
    /// <param name="pollInterval">页面内探测间隔。</param>
    /// <param name="timeout">整体超时。</param>
    public static async Task<PigaiSessionFile?> WaitForLoginAsync(
        NativeWebView webView,
        TimeSpan? pollInterval = null,
        TimeSpan? timeout = null,
        PageReadyGate? pageGate = null,
        Action<string>? onStatus = null,
        CancellationToken ct = default)
    {
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(1500);
        var limit = timeout ?? TimeSpan.FromMinutes(10);
        var deadline = DateTimeOffset.Now + limit;

        while (DateTimeOffset.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();
            // 回到 UI 线程再碰 WebView。
            await Task.Delay(interval, ct).ConfigureAwait(true);

            // 路径 ①：页面内 DOM / 同源 JS 探测（用 IsReady 而非 HasCompletedNavigation，防止重定向卡死闸门）。
            if (pageGate is not { IsReady: false })
            {
                var status = await TryProbeAsync(webView, ct, pageGate).ConfigureAwait(true);
                Log($"probe: {(status ?? "(null)")}");
                if (status == "in")
                {
                    onStatus?.Invoke("已检测到登录成功，正在保存会话…");
                    var cookieHeader = await ReadCookieHeaderAsync(webView).ConfigureAwait(true);
                    var session = BuildSessionFromVerifiedLogin(cookieHeader, webView);
                    if (session is not null) return session;
                    onStatus?.Invoke("页面已登录，正在等待 Cookie 落盘…");
                    Log("probe: 探测判定已登录，但没有读到任何 pigai cookie");
                }
            }

            // 路径 ②（Android 兜底）：批改网登录后可能复用同一个 PHPSESSID，
            // 因此不能因为 Cookie 字符串没变就跳过——每轮直接向 www.pigai.org 核验一次受限页。
            if (CookieReaderOverride is not null)
            {
                var cookieHeader = await ReadCookieHeaderAsync(webView).ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(cookieHeader))
                {
                    if (await VerifyCookieWithServerAsync(cookieHeader, ct).ConfigureAwait(true))
                    {
                        onStatus?.Invoke("服务端校验通过，正在返回设置页…");
                        var session = BuildSessionFromVerifiedLogin(cookieHeader, webView);
                        if (session is not null) return session;
                    }
                }
            }
        }

        Log($"probe: 等待登录超时（{(int)limit.TotalMinutes} 分钟）");
        return null;
    }

    /// <summary>供手动「我已登录」按钮调用：立刻读取当前 Cookie 并向批改网服务端核验。</summary>
    public static async Task<(PigaiSessionFile? Session, string Message)> TryVerifyNowAsync(
        NativeWebView webView, CancellationToken ct = default)
    {
        var cookieHeader = await ReadCookieHeaderAsync(webView).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(cookieHeader))
            return (null, "尚未读到批改网 Cookie，请先完成登录");

        if (await VerifyCookieWithServerAsync(cookieHeader, ct).ConfigureAwait(true))
        {
            var session = BuildSessionFromVerifiedLogin(cookieHeader, webView);
            if (session is not null) return (session, "校验成功，正在返回…");
        }

        // 兜底：若页面 DOM 已明确处于登录后的作文列表页但服务端请求因网络波动失败，再测一次页面脚本。
        var probe = await TryProbeAsync(webView, ct, pageGate: null).ConfigureAwait(true);
        if (probe == "in")
        {
            var session = BuildSessionFromVerifiedLogin(cookieHeader, webView);
            if (session is not null) return (session, "页面已确认登录，正在返回…");
        }

        return (null, $"批改网仍返回未登录（已读到 {DescribeCookies(cookieHeader)}）");
    }

    /// <summary>
    /// 直接携捕获到的 Cookie 请求批改网受限作文页，确认服务端认可该会话。
    /// 与 <see cref="PigaiApiClient.GetIncompleteEssaysAsync"/> 保持同一判定口径（不含「请先登录」且不含未登录跳转块）。
    /// </summary>
    private static async Task<bool> VerifyCookieWithServerAsync(string cookieHeader, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            using var req = new HttpRequestMessage(HttpMethod.Get, WaitCompleteUrl);
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            req.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Headers.Referrer = new Uri(LoginUrl);

            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var ok = !string.IsNullOrWhiteSpace(html)
                && !html.Contains("请先登录", StringComparison.Ordinal)
                && !html.Contains("redirect_msg", StringComparison.Ordinal);
            Log($"cookie-verify: ok={ok} len={html.Length}");
            return ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"cookie-verify: 异常 {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 由整条 Cookie 构造会话，<b>不再要求特定 cookie 名</b>。
    /// 登录是否成立由调用方（页面探测 / API 请求）判定，这里只负责「把会话存下来」。
    /// </summary>
    /// <param name="cookieHeader">pigai.org 域的整条 cookie；为空则返回 null。</param>
    /// <param name="webView">用于记录当前页面地址（仅在开启诊断日志时使用，可为 null）。</param>
    /// <remarks>internal 供离线自检（<c>--jsoncheck</c>）验证判定规则，不是另写一份逻辑。</remarks>
    internal static PigaiSessionFile? BuildSessionFromVerifiedLogin(
        string? cookieHeader, NativeWebView? webView = null)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader))
        {
            Log("session: pigai 域内没有任何 cookie");
            return null;
        }

        Log($"session: 采用探测确认过的登录态，cookie 项={DescribeCookies(cookieHeader)}" +
            (webView is null ? string.Empty : $"，页面={webView.Source}"));

        return new PigaiSessionFile
        {
            CookieHeader = cookieHeader,
            // 仅用于界面显示；_JKU 在就用它，否则退回页面 URL / 占位。
            Account = ExtractAccount(cookieHeader)
                      ?? webView?.Source?.Host
                      ?? "批改网",
            SavedAt = DateTimeOffset.Now,
        };
    }

    /// <summary>从 cookie 里取 _JKU 作为账号显示名（可能没有，不算错误）。</summary>
    private static string? ExtractAccount(string cookieHeader)
    {
        foreach (var part in cookieHeader.Split(';'))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim() == "_JKU")
            {
                var v = kv[1].Trim();
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
        }
        return null;
    }

    /// <summary>只列出 cookie 的**名字**（不记值），供诊断日志使用。</summary>
    private static string DescribeCookies(string cookieHeader) =>
        string.Join(",", cookieHeader.Split(';')
            .Select(p => p.Split('=', 2)[0].Trim())
            .Where(n => n.Length > 0));

    /// <summary>
    /// 尝试从 WebView 捕获批改网会话。
    /// <para>
    /// <b>不再用「cookie 里必须有某个名字」来判定是否已登录</b>：
    /// 登录是否成立由页面探测（<see cref="WaitForLoginAsync"/>）或后续 API 请求判定，
    /// 这里只负责把读到的会话交出去。曾经要求必须有 <c>_JKU</c>，
    /// 而真机登录后 cookie 里未必有该项，结果是探测确认已登录、代码却一路跳过——
    /// 会话永不落盘，重启后显示未登录、待办里也没有作文。
    /// </para>
    /// </summary>
    public static async Task<PigaiSessionFile?> CaptureAsync(NativeWebView webView)
    {
        if (CookieReaderOverride is not null)
        {
            var overridden = await CookieReaderOverride().ConfigureAwait(true);
            Log($"cookie(override): {(overridden is null ? "null" : overridden.Length + " chars")}");
            return BuildSessionFromVerifiedLogin(overridden, webView);
        }

        return await ReadSessionAsync(webView).ConfigureAwait(true);
    }

    /// <summary>
    /// 读会话并交给调用方判定（Android 用平台注入通道的版本）。
    /// 只要求「读到了 pigai 域的 cookie」；有效性由调用方的探测或 API 请求负责。
    /// </summary>
    public static async Task<PigaiSessionFile?> ReadSessionAsync(NativeWebView webView)
    {
        var cookieHeader = await ReadCookieHeaderAsync(webView).ConfigureAwait(true);
        return BuildSessionFromVerifiedLogin(cookieHeader, webView);
    }

    /// <summary>
    /// 诊断开关（环境变量 <c>UNIVERSITYTODOS_PIGAI_DEBUG=1</c>）：把每次导航、Cookie 读取结果
    /// 与捕获判定写进数据目录的 <c>pigai-login.log</c>。
    /// <para>
    /// 存在的理由：登录捕获依赖 WebView2 的 CookieManager，而「Cookie 到底有没有、
    /// 域是什么、导航是否触发」在界面上完全看不出来——出问题时只能靠这个日志定位。
    /// 只记录 Cookie 的**名字**与总长度，不记录值。
    /// </para>
    /// </summary>
    public static bool DebugLoggingEnabled { get; set; } =
        Environment.GetEnvironmentVariable("UNIVERSITYTODOS_PIGAI_DEBUG") == "1";

    internal static void Log(string message)
    {
        if (!DebugLoggingEnabled) return;
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppPaths.DataDirectory, "pigai-login.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 日志失败不能影响登录。
        }
    }

    /// <summary>
    /// 从 WebView 读出 pigai.org 域的整条 Cookie。
    /// <para>
    /// 只负责「读」；是否算已登录交给调用方的探测结果判定
    /// （见 <see cref="WaitForLoginAsync"/> 与 <see cref="BuildSessionFromVerifiedLogin"/>）。
    /// 与 <see cref="YktLoginService.ReadSessionAsync"/> / <see cref="ChaoxingLoginService.CaptureAsync"/>
    /// 的分层保持一致。
    /// </para>
    /// </summary>
    private static async Task<string?> ReadCookieHeaderAsync(NativeWebView webView)
    {
        if (CookieReaderOverride is not null)
        {
            var overridden = await CookieReaderOverride().ConfigureAwait(true);
            Log($"cookie(override): {(overridden is null ? "null" : overridden.Length + " chars")}");
            return overridden;
        }

        var manager = webView.TryGetCookieManager();
        if (manager is null)
        {
            // 适配器尚未就绪时这里就是 null：必须记下来，
            // 否则会表现成「登录了却什么都没发生」。
            Log("cookie: TryGetCookieManager() == null（适配器未就绪？）");
            return null;
        }

        var cookies = await manager.GetCookiesAsync().ConfigureAwait(true);
        if (cookies is null)
        {
            Log("cookie: GetCookiesAsync() == null");
            return null;
        }

        var all = cookies.Cast<Cookie>().ToList();
        Log($"cookie: 共 {all.Count} 个；pigai 域内: " +
            string.Join(",", all.Where(c => IsPigaiDomain(c.Domain)).Select(c => $"{c.Name}@{c.Domain}")));

        return string.Join("; ", all
            .Where(c => IsPigaiDomain(c.Domain))
            .Select(c => $"{c.Name}={c.Value}"));
    }

    /// <summary>清掉 WebView 里 pigai.org 域的 Cookie（退出登录）。</summary>
    public static async Task ClearCookiesAsync(NativeWebView webView)
    {
        if (CookieClearOverride is not null)
        {
            await CookieClearOverride().ConfigureAwait(true);
            return;
        }

        try
        {
            var manager = webView.TryGetCookieManager();
            if (manager is null) return;
            var cookies = await manager.GetCookiesAsync().ConfigureAwait(true);
            if (cookies is null) return;
            foreach (var c in cookies.Cast<Cookie>().Where(c => IsPigaiDomain(c.Domain)).ToList())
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
