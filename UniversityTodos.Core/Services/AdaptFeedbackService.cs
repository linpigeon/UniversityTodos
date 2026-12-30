using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>高校教务适配反馈提交载荷（已本地隐私脱敏）。</summary>
public sealed class AdaptFeedbackRequest
{
    [JsonPropertyName("schoolName")] public string SchoolName { get; set; } = string.Empty;
    [JsonPropertyName("category")] public string Category { get; set; } = "schedule";
    [JsonPropertyName("pageUrl")] public string PageUrl { get; set; } = string.Empty;
    [JsonPropertyName("parserNote")] public string ParserNote { get; set; } = string.Empty;
    [JsonPropertyName("userNote")] public string UserNote { get; set; } = string.Empty;
    [JsonPropertyName("contact")] public string Contact { get; set; } = string.Empty;
    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = string.Empty;
    [JsonPropertyName("platform")] public string Platform { get; set; } = string.Empty;
    [JsonPropertyName("frameCount")] public int FrameCount { get; set; } = 1;
    [JsonPropertyName("redactionSummary")] public string RedactionSummary { get; set; } = string.Empty;
    [JsonPropertyName("html")] public string Html { get; set; } = string.Empty;
}

/// <summary>服务端对适配反馈的响应。</summary>
public sealed class AdaptFeedbackResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("ticketNo")] public string TicketNo { get; set; } = string.Empty;
    [JsonPropertyName("schoolName")] public string SchoolName { get; set; } = string.Empty;
    [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;
    [JsonPropertyName("pageUrl")] public string PageUrl { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
    [JsonPropertyName("aiQueued")] public bool AiQueued { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
}

/// <summary>服务端公开的工单 AI 适配进度查询响应（零隐私数据）。</summary>
public sealed class AdaptFeedbackStatusResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("ticketNo")] public string TicketNo { get; set; } = string.Empty;
    [JsonPropertyName("schoolName")] public string SchoolName { get; set; } = string.Empty;
    [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;
    [JsonPropertyName("ticketStatus")] public string TicketStatus { get; set; } = string.Empty;
    [JsonPropertyName("aiEnabled")] public bool AiEnabled { get; set; }
    [JsonPropertyName("stage")] public string Stage { get; set; } = string.Empty;
    [JsonPropertyName("stageLabel")] public string StageLabel { get; set; } = string.Empty;
    [JsonPropertyName("progressPercent")] public int ProgressPercent { get; set; }
    [JsonPropertyName("done")] public bool Done { get; set; }
    [JsonPropertyName("succeeded")] public bool Succeeded { get; set; }
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("detectedSystem")] public string DetectedSystem { get; set; } = string.Empty;
    [JsonPropertyName("strategy")] public string Strategy { get; set; } = string.Empty;
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
    [JsonPropertyName("coursesCount")] public int CoursesCount { get; set; }
    [JsonPropertyName("matchedTables")] public int MatchedTables { get; set; }
    [JsonPropertyName("publishedRulesVersion")] public string PublishedRulesVersion { get; set; } = string.Empty;
    [JsonPropertyName("summary")] public string Summary { get; set; } = string.Empty;
    [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
}

/// <summary>本地隐私脱敏结果。</summary>
public sealed record AdaptRedactionResult(
    string SanitizedHtml,
    string SanitizedUrl,
    string Summary,
    int TotalRedactions,
    int FrameCount);

/// <summary>
/// 高校教务适配申请服务：本地隐私脱敏 + Gzip 直传适配服务器（默认 <c>https://feeback.pigeon-lin.top</c>）+ 本地导出兜底。
/// </summary>
public static partial class AdaptFeedbackService
{
    public const string DefaultEndpointBaseUrl = "https://feeback.pigeon-lin.top";
    private const int MaxSanitizedHtmlChars = 900_000;

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    /// <summary>
    /// 对抓取到的教务页面 HTML 与 URL 执行严格的本地隐私脱敏，同时完整保留表格 DOM 结构以便后续编写解析器。
    /// </summary>
    public static AdaptRedactionResult RedactHtmlAndUrl(
        string? rawHtml,
        string? rawUrl,
        bool maskNumericScores = false)
    {
        var html = rawHtml ?? string.Empty;
        var frameCount = Math.Max(1, Regex.Matches(html, @"<!--\s*FRAME\s*:", RegexOptions.IgnoreCase).Count + 1);

        var urlStripped = 0;
        var safeUrl = SanitizeUrl(rawUrl, out urlStripped);

        var scriptCount = 0;
        var hiddenTokenCount = 0;
        var cookieCount = 0;
        var piiCount = 0;
        var scoreCount = 0;

        // 1) 移除不含业务课表/成绩关键字的常规 <script> 块，大幅减小体积并清除内嵌登录态/配置脚本。
        html = ScriptBlockRegex().Replace(html, m =>
        {
            var inner = m.Value;
            var likelyData = inner.Contains("kbList", StringComparison.OrdinalIgnoreCase)
                             || inner.Contains("kcmc", StringComparison.OrdinalIgnoreCase)
                             || inner.Contains("cjList", StringComparison.OrdinalIgnoreCase)
                             || inner.Contains("ksmc", StringComparison.OrdinalIgnoreCase)
                             || inner.Contains("TaskActivity", StringComparison.OrdinalIgnoreCase);
            if (likelyData)
            {
                return inner;
            }
            scriptCount++;
            return "<!-- script removed -->";
        });

        // 2) 移除隐藏表单里的 CSRF / ViewState / Ticket / Password 值
        html = HiddenTokenInputRegex().Replace(html, m =>
        {
            hiddenTokenCount++;
            return m.Groups[1].Value + "[REDACTED]" + m.Groups[3].Value;
        });

        // 3) 清洗 Cookie / Session 凭据键值对
        html = SessionKvRegex().Replace(html, m =>
        {
            cookieCount++;
            return m.Groups[1].Value + "[REDACTED]";
        });

        // 4) 脱敏常见 JSON 字段中的个人敏感值（xh/xm/sfzh/sjhm/email/token）
        html = JsonSensitiveFieldRegex().Replace(html, m =>
        {
            piiCount++;
            return m.Groups[1].Value + "[REDACTED]" + m.Groups[3].Value;
        });

        // 5) 脱敏网页文本中的「学号：xxx」「姓名：xxx」「身份证号：xxx」
        html = LabelPiiRegex().Replace(html, m =>
        {
            piiCount++;
            var label = m.Groups[1].Value;
            var token = label.Contains("学号", StringComparison.Ordinal) ? "[STUDENT_ID]"
                : label.Contains("姓名", StringComparison.Ordinal) ? "[NAME]"
                : "[REDACTED]";
            return label + m.Groups[2].Value + token;
        });

        // 6) 脱敏 18 位中国身份证号、11 位手机号、电子邮箱
        html = IdCardRegex().Replace(html, _ => { piiCount++; return "[ID_REDACTED]"; });
        html = PhoneRegex().Replace(html, _ => { piiCount++; return "[PHONE_REDACTED]"; });
        html = EmailRegex().Replace(html, _ => { piiCount++; return "[EMAIL_REDACTED]"; });

        // 7) 可选：成绩页隐藏具体分数（替换为结构占位 85，保留 DOM 列结构）
        if (maskNumericScores)
        {
            html = ScoreCellRegex().Replace(html, m =>
            {
                scoreCount++;
                return m.Groups[1].Value + "85" + m.Groups[3].Value;
            });
        }

        if (html.Length > MaxSanitizedHtmlChars)
            html = html[..MaxSanitizedHtmlChars] + "\n<!-- truncated locally at 900KB -->";

        var details = new List<string>();
        if (urlStripped > 0) details.Add("URL查询参数已剥离");
        if (scriptCount > 0) details.Add($"已移除无关脚本 {scriptCount} 段");
        if (hiddenTokenCount > 0) details.Add($"隐藏令牌 {hiddenTokenCount} 处");
        if (cookieCount > 0) details.Add($"会话凭据 {cookieCount} 处");
        if (piiCount > 0) details.Add($"个人隐私字段 {piiCount} 处");
        if (scoreCount > 0) details.Add($"成绩数值 {scoreCount} 处");

        var total = urlStripped + hiddenTokenCount + cookieCount + piiCount + scoreCount;
        var summary = details.Count > 0
            ? $"已本地脱敏：{string.Join("，", details)}"
            : "已本地安全扫描，未检出明显隐私字段";

        return new AdaptRedactionResult(html, safeUrl, summary, total, frameCount);
    }

    /// <summary>将教务 URL 清洗为仅含 scheme://host/path。</summary>
    public static string SanitizeUrl(string? rawUrl, out int stripped)
    {
        stripped = 0;
        var text = (rawUrl ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            var q = text.IndexOfAny(['?', '#']);
            if (q >= 0)
            {
                stripped = 1;
                return text[..q];
            }
            return text;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            stripped = 1;

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{uri.Host}{portPart}{uri.AbsolutePath}";
    }

    /// <summary>以 Gzip 压缩 JSON 提交脱敏适配申请至反馈服务器。</summary>
    public static async Task<AdaptFeedbackResponse> SubmitAsync(
        AdaptFeedbackRequest request,
        string? baseUrl = null,
        HttpClient? http = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var root = string.IsNullOrWhiteSpace(baseUrl)
            ? DefaultEndpointBaseUrl
            : baseUrl.Trim().TrimEnd('/');
        var endpoint = $"{root}/v1/adapt-feedback";

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(request, AppJsonContext.Default.AdaptFeedbackRequest);
        byte[] gzBytes;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(jsonBytes, 0, jsonBytes.Length);
            gzBytes = ms.ToArray();
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(gzBytes),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        req.Content.Headers.ContentEncoding.Add("gzip");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var client = http ?? SharedHttp;
        try
        {
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            AdaptFeedbackResponse? parsed = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { parsed = JsonSerializer.Deserialize(text, AppJsonContext.Default.AdaptFeedbackResponse); }
                catch (JsonException) { /* 非 JSON 响应按状态码报错 */ }
            }

            if (resp.IsSuccessStatusCode && parsed is { Ok: true })
                return parsed;

            var errMsg = !string.IsNullOrWhiteSpace(parsed?.Error)
                ? parsed!.Error
                : $"服务器返回 HTTP {(int)resp.StatusCode}";
            return new AdaptFeedbackResponse { Ok = false, Error = errMsg };
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AdaptFeedbackResponse { Ok = false, Error = "连接适配反馈服务器超时，可先点「导出脱敏样本」保存到本地。" };
        }
        catch (Exception ex)
        {
            return new AdaptFeedbackResponse { Ok = false, Error = $"发送失败：{ex.Message}" };
        }
    }

    /// <summary>查询已提交反馈工单的 DeepSeek AI 自动适配实时进度（公开只读接口，仅凭工单号查询）。</summary>
    public static async Task<AdaptFeedbackStatusResponse> GetStatusAsync(
        string ticketNo,
        string? baseUrl = null,
        HttpClient? http = null,
        CancellationToken ct = default)
    {
        var clean = (ticketNo ?? string.Empty).Trim().ToUpperInvariant();
        if (clean.Length == 0)
            return new AdaptFeedbackStatusResponse { Ok = false, Error = "工单号为空" };

        var root = string.IsNullOrWhiteSpace(baseUrl)
            ? DefaultEndpointBaseUrl
            : baseUrl.Trim().TrimEnd('/');
        var endpoint = $"{root}/v1/adapt-feedback/status/{Uri.EscapeDataString(clean)}";

        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var client = http ?? SharedHttp;
        try
        {
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            AdaptFeedbackStatusResponse? parsed = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { parsed = JsonSerializer.Deserialize(text, AppJsonContext.Default.AdaptFeedbackStatusResponse); }
                catch (JsonException) { }
            }

            if (resp.IsSuccessStatusCode && parsed is { Ok: true })
                return parsed;

            var errMsg = !string.IsNullOrWhiteSpace(parsed?.Error)
                ? parsed!.Error
                : $"查询进度返回 HTTP {(int)resp.StatusCode}";
            return new AdaptFeedbackStatusResponse { Ok = false, Error = errMsg };
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AdaptFeedbackStatusResponse { Ok = false, Error = "查询适配进度超时，稍后将自动重试" };
        }
        catch (Exception ex)
        {
            return new AdaptFeedbackStatusResponse { Ok = false, Error = $"查询适配进度失败：{ex.Message}" };
        }
    }

    /// <summary>生成可本地保存的脱敏样本 JSON 文本（离线/手动审查兜底）。</summary>
    public static string SerializeForLocalExport(AdaptFeedbackRequest request) =>
        JsonSerializer.Serialize(request, AppJsonContext.Default.AdaptFeedbackRequest);

    [GeneratedRegex(@"<script\b[^>]*>[\s\S]*?</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptBlockRegex();

    [GeneratedRegex(@"(<input\b[^>]*name\s*=\s*[""'](?:_csrf|csrf_token|csrfToken|__VIEWSTATE|__EVENTVALIDATION|__VIEWSTATEGENERATOR|authenticity_token|token|ticket|password|passwd|pwd)[""'][^>]*value\s*=\s*[""'])([^""']+)([""'])", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenTokenInputRegex();

    [GeneratedRegex(@"((?:JSESSIONID|sessionid|csrftoken|CASTGC|MOD_AUTH_CAS|route|BIGipServer[A-Za-z0-9_]*)\s*=\s*)[A-Za-z0-9._\-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex SessionKvRegex();

    [GeneratedRegex(@"([""'](?:xh|xh_id|studentId|studentNo|xm|studentName|sfzh|idCard|sjhm|phone|mobile|email|token|ticket)[""']\s*:\s*[""'])([^""']{2,64})([""'])", RegexOptions.IgnoreCase)]
    private static partial Regex JsonSensitiveFieldRegex();

    [GeneratedRegex(@"(学号|姓名|身份证号|手机号|联系电话)(\s*[:：]\s*)([^\s<""'&,;，；]{2,24})")]
    private static partial Regex LabelPiiRegex();

    [GeneratedRegex(@"(?<![0-9A-Za-z])[1-9]\d{5}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx](?![0-9A-Za-z])")]
    private static partial Regex IdCardRegex();

    [GeneratedRegex(@"(?<![0-9])1[3-9]\d{9}(?![0-9])")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(<td\b[^>]*>\s*)(?:100(?:\.0+)?|[1-9]?\d(?:\.\d{1,2})?)(\s*</td>)", RegexOptions.IgnoreCase)]
    private static partial Regex ScoreCellRegex();
}
