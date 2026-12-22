using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;

namespace UniversityTodos.Services;

/// <summary>
/// 雨课堂登录态。实测：仅凭 <c>sessionid</c> + <c>csrftoken</c> 两个 cookie 就能驱动全部接口，
/// 不需要浏览器参与（浏览器只在获取 cookie 时需要）。
/// </summary>
public sealed class YktSession
{
    public required string SessionId { get; init; }

    /// <summary>POST 请求必须带 X-CSRFToken 头，否则 403。</summary>
    public string? CsrfToken { get; init; }

    public string? LoginType { get; init; }

    /// <summary>会话过期时间（来自 cookie 的 expires，可能为空）。</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>雨课堂站点根地址（默认取当前配置，支持长江/荷塘/黄河/标准版与自定义校域）。</summary>
    public string BaseUrl { get; init; } = YktUrls.CurrentBase;

    /// <summary>所属高校 id。默认取自 <see cref="AppSettings.Current"/>（0 表示自动探测）。</summary>
    public int UniversityId { get; init; } = AppSettings.Current.UniversityId;

    /// <summary>学期标识。默认取自 <see cref="AppSettings.Current"/>（0 表示自动匹配最新学期）。</summary>
    public int Term { get; init; } = AppSettings.Current.Term;

    [JsonIgnore]
    public bool IsExpired => ExpiresAt is { } e && e <= DateTimeOffset.Now;

    /// <summary>拼装 Cookie 请求头。</summary>
    [JsonIgnore]
    public string CookieHeader
    {
        get
        {
            var parts = new List<string> { $"sessionid={SessionId}" };
            if (!string.IsNullOrEmpty(CsrfToken)) parts.Add($"csrftoken={CsrfToken}");
            parts.Add("django_language=zh-cn");
            return string.Join("; ", parts);
        }
    }

    /// <summary>
    /// 导出可跨端共用的精简会话串（供电脑端与安卓端导入同一 <c>sessionid</c>，避免双端各自登录互踢）。
    /// 格式与 <see cref="ParseCookieString"/> 完全兼容。
    /// </summary>
    public string ExportShareText()
    {
        var parts = new List<string> { $"sessionid={SessionId}" };
        if (!string.IsNullOrWhiteSpace(CsrfToken)) parts.Add($"csrftoken={CsrfToken}");
        if (!string.IsNullOrWhiteSpace(LoginType)) parts.Add($"login_type={LoginType}");
        if (UniversityId > 0) parts.Add($"university_id={UniversityId}");
        var host = YktUrls.GetHost(BaseUrl);
        if (!host.Equals(YktUrls.GetHost(YktUrls.DefaultBase), StringComparison.OrdinalIgnoreCase))
            parts.Add($"ykt_host={host}");
        return string.Join("; ", parts);
    }

    /// <summary>返回更新了高校 id 的新会话副本；无效或未变化时返回自身。</summary>
    public YktSession WithUniversityId(int universityId)
    {
        if (universityId <= 0 || universityId == UniversityId) return this;
        return new YktSession
        {
            SessionId = SessionId,
            CsrfToken = CsrfToken,
            LoginType = LoginType,
            ExpiresAt = ExpiresAt,
            BaseUrl = BaseUrl,
            UniversityId = universityId,
            Term = Term,
        };
    }

    /// <summary>
    /// 规范化 WebView / <see cref="Cookie.Expires"/> 的过期时间。
    /// <para>
    /// 解决两个导致「刚登录一重启就判过期」的隐患：
    /// ① Chromium/WebView2 对 Session Cookie 常返回 <c>1970-01-01</c> / <c>1601-01-01</c>
    /// 等哨兵值（不是 <see cref="DateTime.MinValue"/>），直接存下来会被 <see cref="IsExpired"/>
    /// 立刻判为过期；这里把 2000 年以前的哨兵值一律归为 <c>null</c>（会话级，交给服务端判定）；
    /// ② <see cref="DateTimeKind.Unspecified"/> 在 .NET Cookie 里通常是 UTC，直接调
    /// <c>ToUniversalTime()</c> 会在 UTC+8 机器上把有效期白白减掉 8 小时。
    /// </para>
    /// </summary>
    public static DateTimeOffset? TryNormalizeCookieExpiry(DateTime expires)
    {
        if (expires == DateTime.MinValue || expires.Year <= 2000) return null;
        var utc = expires.Kind switch
        {
            DateTimeKind.Utc => expires,
            DateTimeKind.Local => expires.ToUniversalTime(),
            _ => DateTime.SpecifyKind(expires, DateTimeKind.Utc),
        };
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    /// <summary>
    /// 将服务端响应的 <c>Set-Cookie</c> 合并到当前会话（处理滑动续期、sessionid 轮换与 csrftoken 刷新）。
    /// 仅当 <see cref="SessionId"/>、<see cref="CsrfToken"/> 变化，或新过期时间延后至少 5 分钟时返回新实例；
    /// 否则返回 <c>null</c>，避免每次请求都反复写盘。
    /// </summary>
    public YktSession? ApplySetCookies(IEnumerable<string> setCookieHeaders, DateTimeOffset? now = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var nextSessionId = SessionId;
        var nextCsrf = CsrfToken;
        var nextLoginType = LoginType;
        var nextExpires = ExpiresAt;
        var nextUniversityId = UniversityId;
        var changed = false;

        foreach (var header in setCookieHeaders)
        {
            if (string.IsNullOrWhiteSpace(header)) continue;
            var segments = header.Split(';');
            var first = segments[0];
            var eq = first.IndexOf('=');
            if (eq <= 0) continue;

            var name = first[..eq].Trim();
            var value = first[(eq + 1)..].Trim().Trim('"');
            if (!name.Equals("sessionid", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("csrftoken", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("login_type", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("university_id", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("uv_id", StringComparison.OrdinalIgnoreCase))
                continue;

            string? domain = null;
            long? maxAge = null;
            DateTimeOffset? parsedExpires = null;
            for (var i = 1; i < segments.Length; i++)
            {
                var attr = segments[i].Trim();
                if (attr.Length == 0) continue;
                var aEq = attr.IndexOf('=');
                if (aEq <= 0) continue;
                var attrName = attr[..aEq].Trim();
                var attrVal = attr[(aEq + 1)..].Trim().Trim('"');
                if (attrName.Equals("Domain", StringComparison.OrdinalIgnoreCase))
                    domain = attrVal;
                else if (attrName.Equals("Max-Age", StringComparison.OrdinalIgnoreCase)
                         && long.TryParse(attrVal, System.Globalization.NumberStyles.Integer,
                             System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                    maxAge = seconds;
                else if (attrName.Equals("Expires", StringComparison.OrdinalIgnoreCase)
                         && DateTimeOffset.TryParse(attrVal, System.Globalization.CultureInfo.InvariantCulture,
                             System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                             out var dt))
                    parsedExpires = dt;
            }

            if (domain is { Length: > 0 } && !MatchesYktHost(domain, BaseUrl)) continue;

            // Max-Age <= 0 或空值代表删除 Cookie，这里不把有效会话覆写成空。
            if (string.IsNullOrWhiteSpace(value) || maxAge is <= 0) continue;

            if (name.Equals("sessionid", StringComparison.OrdinalIgnoreCase))
            {
                var candidateExpires = maxAge is > 0
                    ? currentTime.AddSeconds(maxAge.Value)
                    : parsedExpires is { Year: > 2000 } validExp
                        ? validExp
                        : (DateTimeOffset?)null;

                if (!string.Equals(value, nextSessionId, StringComparison.Ordinal))
                {
                    nextSessionId = value;
                    if (candidateExpires is not null) nextExpires = candidateExpires;
                    changed = true;
                }
                else if (candidateExpires is { } later
                         && (nextExpires is null || later - nextExpires.Value >= TimeSpan.FromMinutes(5)))
                {
                    nextExpires = later;
                    changed = true;
                }
            }
            else if (name.Equals("csrftoken", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(value, nextCsrf, StringComparison.Ordinal))
            {
                nextCsrf = value;
                changed = true;
            }
            else if (name.Equals("login_type", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(value, nextLoginType, StringComparison.Ordinal))
            {
                nextLoginType = value;
                changed = true;
            }
            else if ((name.Equals("university_id", StringComparison.OrdinalIgnoreCase)
                      || name.Equals("uv_id", StringComparison.OrdinalIgnoreCase))
                     && int.TryParse(value, System.Globalization.NumberStyles.Integer,
                         System.Globalization.CultureInfo.InvariantCulture, out var parsedUv)
                     && parsedUv > 0
                     && parsedUv != nextUniversityId)
            {
                nextUniversityId = parsedUv;
                changed = true;
            }
        }

        if (!changed) return null;

        return new YktSession
        {
            SessionId = nextSessionId,
            CsrfToken = nextCsrf,
            LoginType = nextLoginType,
            ExpiresAt = nextExpires,
            BaseUrl = BaseUrl,
            UniversityId = nextUniversityId,
            Term = Term,
        };
    }

    internal static bool MatchesYktHost(string cookieDomain, string? baseUrl = null)
    {
        var d = cookieDomain.Trim().TrimStart('.');
        var targetHost = YktUrls.GetHost(baseUrl ?? YktUrls.CurrentBase);
        return d.Equals(targetHost, StringComparison.OrdinalIgnoreCase)
            || d.Equals("yuketang.cn", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从浏览器 F12 里复制的一整条 cookie 字符串中解析出所需字段。
    /// 兼容 "a=1; b=2" 与 "a=1;\nb=2" 两种粘贴形态。
    /// </summary>
    /// <param name="universityId">高校 id；传 0（默认）表示取 <see cref="AppSettings.Current"/>。</param>
    /// <param name="term">学期标识；传 0（默认）表示取 <see cref="AppSettings.Current"/>。</param>
    public static YktSession ParseCookieString(string raw, int universityId = 0, int term = 0)
    {
        if (term == 0) term = AppSettings.Current.Term;

        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("cookie 内容为空", nameof(raw));

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in raw.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = segment.IndexOf('=');
            if (idx <= 0) continue;
            var name = segment[..idx].Trim();
            var value = segment[(idx + 1)..].Trim();
            // 浏览器「复制为 cURL」等形式可能带引号
            value = value.Trim('"');
            if (name.Length > 0) map[name] = value;
        }

        if (!map.TryGetValue("sessionid", out var sessionId) || string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("cookie 里没有找到 sessionid，请确认复制的是雨课堂网页端的请求头", nameof(raw));

        map.TryGetValue("csrftoken", out var csrf);
        map.TryGetValue("login_type", out var loginType);
        map.TryGetValue("ykt_host", out var rawHost);
        var resolvedBaseUrl = YktUrls.TryNormalizeBaseUrl(rawHost, out var normalizedHostUrl)
            ? normalizedHostUrl
            : YktUrls.CurrentBase;

        var resolvedUniversityId = universityId;
        if (resolvedUniversityId <= 0)
        {
            if ((map.TryGetValue("university_id", out var rawUv) || map.TryGetValue("uv_id", out rawUv))
                && int.TryParse(rawUv, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsedUv)
                && parsedUv > 0)
            {
                resolvedUniversityId = parsedUv;
            }
            else
            {
                resolvedUniversityId = AppSettings.Current.UniversityId;
            }
        }

        return new YktSession
        {
            SessionId = sessionId,
            CsrfToken = csrf,
            LoginType = loginType,
            BaseUrl = resolvedBaseUrl,
            UniversityId = resolvedUniversityId,
            Term = term,
        };
    }
}

/// <summary>持久化到磁盘的会话文件结构。</summary>
public sealed class SessionFile
{
    public string? SessionId { get; set; }
    public string? CsrfToken { get; set; }
    public string? LoginType { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? BaseUrl { get; set; }
    public int UniversityId { get; set; } = AppSettings.Current.UniversityId;
    public int Term { get; set; } = AppSettings.Current.Term;

    /// <summary>以下字段仅用于诊断，不参与认证，也不记录任何 Cookie 内容。</summary>
    public DateTimeOffset? SavedAt { get; set; }
    public DateTimeOffset? LastValidatedAt { get; set; }
    public DateTimeOffset? LastAuthFailureAt { get; set; }
    public int? LastAuthFailureCode { get; set; }

    [JsonIgnore]
    public bool HasUnrecoveredAuthFailure => LastAuthFailureAt is { } failed
        && (LastValidatedAt is null || failed > LastValidatedAt);

    // ---- 用户资料缓存 ----
    // 仅用于下次启动时立刻显示姓名/头像，不参与认证；每次同步成功后会刷新。
    public string? UserName { get; set; }
    public string? UserSubtitle { get; set; }
    public string? UserAvatarUrl { get; set; }

    [JsonIgnore]
    public bool HasValue => !string.IsNullOrWhiteSpace(SessionId);

    public YktSession ToSession() => new()
    {
        SessionId = SessionId!,
        CsrfToken = CsrfToken,
        LoginType = LoginType,
        ExpiresAt = ExpiresAt,
        BaseUrl = YktUrls.NormalizeBaseUrl(string.IsNullOrWhiteSpace(BaseUrl) ? YktUrls.CurrentBase : BaseUrl),
        UniversityId = UniversityId,
        Term = Term,
    };

    public static SessionFile From(YktSession s) => new()
    {
        SessionId = s.SessionId,
        CsrfToken = s.CsrfToken,
        LoginType = s.LoginType,
        ExpiresAt = s.ExpiresAt,
        BaseUrl = YktUrls.NormalizeBaseUrl(s.BaseUrl),
        UniversityId = s.UniversityId,
        Term = s.Term,
    };

    /// <summary>
    /// 从 Playwright 风格的 cookie 数组 JSON 构造（上一轮会话保存的就是这种格式），
    /// 便于直接复用已有登录态。
    /// </summary>
    /// <param name="universityId">高校 id；传 0（默认）表示取 <see cref="AppSettings.Current"/>。</param>
    /// <param name="term">学期标识；传 0（默认）表示取 <see cref="AppSettings.Current"/>。</param>
    public static SessionFile? FromCookieArrayJson(string json, int universityId = 0, int term = 0)
    {
        if (term == 0) term = AppSettings.Current.Term;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return null;

            string? sessionId = null, csrf = null, loginType = null;
            int cookieUvId = 0;
            DateTimeOffset? expires = null;

            foreach (var c in doc.RootElement.EnumerateArray())
            {
                var name = c.TryGetProperty("name", out var n) ? n.GetString() : null;
                var value = c.TryGetProperty("value", out var v) ? v.GetString() : null;
                switch (name)
                {
                    case "sessionid":
                        sessionId = value;
                        // Playwright 导出的 cookie 用 Unix 秒表示过期时间。
                        if (c.TryGetProperty("expires", out var exp)
                            && exp.ValueKind == System.Text.Json.JsonValueKind.Number
                            && exp.TryGetDouble(out var epoch)
                            && epoch > 0)
                        {
                            expires = DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000));
                        }
                        break;
                    case "csrftoken":
                        csrf = value;
                        break;
                    case "login_type":
                        loginType = value;
                        break;
                    case "university_id":
                    case "uv_id":
                        if (cookieUvId <= 0
                            && int.TryParse(value, System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out var uv)
                            && uv > 0)
                        {
                            cookieUvId = uv;
                        }
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(sessionId)) return null;

            var resolvedUvId = universityId > 0
                ? universityId
                : (cookieUvId > 0 ? cookieUvId : AppSettings.Current.UniversityId);

            return new SessionFile
            {
                SessionId = sessionId,
                CsrfToken = csrf,
                LoginType = loginType,
                ExpiresAt = expires,
                UniversityId = resolvedUvId,
                Term = term,
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
