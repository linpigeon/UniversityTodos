using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>学习通登录态失效（列表页被重定向回登录页或返回登录页 HTML）。</summary>
public sealed class ChaoxingAuthExpiredException(string message) : Exception(message);

/// <summary>课程任务页（activelist）中的互动待办类型。</summary>
public enum ChaoxingActivityKind
{
    /// <summary>分组任务（<c>activeType == 35</c>）。</summary>
    GroupTask,

    /// <summary>主题讨论（<c>activeType == 5</c>）。</summary>
    TopicDiscuss,
}

public static class ChaoxingActivityKindExtensions
{
    public static string ToDisplayLabel(this ChaoxingActivityKind kind) => kind switch
    {
        ChaoxingActivityKind.GroupTask => "分组任务",
        ChaoxingActivityKind.TopicDiscuss => "主题讨论",
        _ => "活动",
    };

    public static string IdPrefix(this ChaoxingActivityKind kind) => kind switch
    {
        ChaoxingActivityKind.GroupTask => "group",
        ChaoxingActivityKind.TopicDiscuss => "discuss",
        _ => "activity",
    };
}

/// <summary>学习通 Cookie 按业务域优先级提取、粘贴解析与单键读取工具。</summary>
public static class ChaoxingCookieHelper
{
    private static readonly Dictionary<string, int> DomainPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mooc1-api.chaoxing.com"] = 7,
        ["mooc1-2.chaoxing.com"] = 6,
        ["mooc1.chaoxing.com"] = 5,
        ["mobilelearn.chaoxing.com"] = 4,
        ["notice.chaoxing.com"] = 4,
        [".chaoxing.com"] = 3,
        ["chaoxing.com"] = 3,
        ["i.chaoxing.com"] = 2,
        ["passport2.chaoxing.com"] = 1,
    };

    /// <summary>判断域名是否属于 <c>chaoxing.com</c> 及其子域。</summary>
    public static bool IsChaoxingDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return false;
        var normalized = domain.Trim().ToLowerInvariant();
        var bare = normalized.StartsWith('.') ? normalized[1..] : normalized;
        return bare == "chaoxing.com" || bare.EndsWith(".chaoxing.com", StringComparison.Ordinal);
    }

    /// <summary>
    /// 从一组 Cookie 中按业务域名优先级去重提取学习通请求头与 <c>_uid</c>，
    /// 跳过已过期项并防止 <c>passport2.chaoxing.com</c> 同名 Cookie 覆盖业务域。
    /// </summary>
    public static (string CookieHeader, string Uid)? ExtractSession(
        IEnumerable<(string Name, string Value, string Domain, DateTimeOffset? Expires)> cookies,
        DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        var bestByName = new Dictionary<string, (string Value, int Priority)>(StringComparer.Ordinal);

        foreach (var (name, value, domain, expires) in cookies)
        {
            if (string.IsNullOrWhiteSpace(name) || !IsChaoxingDomain(domain)) continue;
            if (expires is { } exp && exp > DateTimeOffset.MinValue && exp <= current) continue;

            var normalizedDomain = domain.Trim().ToLowerInvariant();
            var priority = DomainPriority.TryGetValue(normalizedDomain, out var p)
                ? p
                : (normalizedDomain.StartsWith('.') ? 2 : 1);

            if (!bestByName.TryGetValue(name, out var existing) || priority > existing.Priority)
                bestByName[name] = (value, priority);
        }

        if (!bestByName.TryGetValue("_uid", out var uidEntry) || string.IsNullOrWhiteSpace(uidEntry.Value))
            return null;

        var header = string.Join("; ", bestByName.Keys
            .OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => $"{k}={bestByName[k].Value}"));

        return string.IsNullOrEmpty(header) ? null : (header, uidEntry.Value.Trim());
    }

    /// <summary>解析手工粘贴或整串 Cookie（支持 <c>Cookie:</c> 前缀、引号包裹、分号/换行分隔，须含非空 <c>_uid</c>）。</summary>
    public static (string CookieHeader, string Uid)? ParsePastedCookieHeader(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            text = text["cookie:".Length..].Trim();
        text = text.Trim('"', '\'');

        var parts = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split([';', '\n']);
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;

            var name = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value)) continue;

            if (!pairs.ContainsKey(name))
                order.Add(name);
            pairs[name] = value;
        }

        if (!pairs.TryGetValue("_uid", out var uid) || string.IsNullOrWhiteSpace(uid))
            return null;

        var normalized = string.Join("; ", order.Select(k => $"{k}={pairs[k]}"));
        return string.IsNullOrEmpty(normalized) ? null : (normalized, uid);
    }

    /// <summary>从持久化 Cookie 头中读取指定键值（如 <c>_uid</c>、<c>fid</c>）。</summary>
    public static string? GetCookieValue(string cookieHeader, string name)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader) || string.IsNullOrWhiteSpace(name)) return null;

        foreach (var rawPart in cookieHeader.Split(';'))
        {
            var part = rawPart.Trim();
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;

            var key = part[..eq].Trim();
            if (!string.Equals(key, name, StringComparison.Ordinal)) continue;

            var value = part[(eq + 1)..].Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        return null;
    }
}

/// <summary>
/// 学习通（超星）接口客户端。
/// <para>
/// 端点均为实测（2026-10 / 2026-12，真实账号验证）：作业列表是
/// <c>GET /work/stu-work</c>、考试列表是 <c>GET /exam-ans/exam/phone/examcode</c>，
/// 课程首页 <c>stucoursemiddle</c> 与单课作业页 <c>work/getAllWork</c> 均为服务端渲染 HTML；
/// 课程列表 <c>backclazzdata</c>、通知中心 <c>getNoticeList</c> 及课程任务页活动接口
/// （<c>activelist</c> / <c>getMyGroupInfo</c> / <c>getTopicDiscussInfo</c>）均为免 <c>enc</c> JSON。
/// </para>
/// </summary>
public sealed partial class ChaoxingApiClient : IDisposable
{
    private const string HomeworkUrl = ChaoxingUrls.HomeworkList;
    private const string ExamUrl = ChaoxingUrls.ExamList;
    private const string MoocApiReferer = "https://mooc1-api.chaoxing.com/";
    private const string CoursePageReferer = "https://mooc1-2.chaoxing.com/";
    private const string MobileLearnReferer = "https://mobilelearn.chaoxing.com/";
    private const string NoticeListUrl = "https://notice.chaoxing.com/pc/notice/getNoticeList";
    private const string NoticeReferer = "https://notice.chaoxing.com/pc/notice/myNotice";
    private const string DesktopUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    private readonly HttpClient _http;
    private readonly string _cookieHeader;

    public ChaoxingApiClient(string cookieHeader)
    {
        _cookieHeader = cookieHeader;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>一条作业/考试（解析后的统一形态）。</summary>
    public sealed record ChaoxingTask(
        long TaskRefId,
        long CourseId,
        string Title,
        string CourseName,
        string Status,
        TimeSpan? Remaining,
        string SourceUrl,
        bool IsExam);

    /// <summary>
    /// 一门课程（来自 <c>backclazzdata</c> 课程列表）。
    /// <para>
    /// 三个 id 缺一不可且**不能混用**：<see cref="ClazzId"/> 是班级 id、
    /// <see cref="CourseId"/> 是课程 id、<see cref="PersonId"/> 是选课关系 id。
    /// 混用会拿到空白页或别的课程（实测踩过）。
    /// </para>
    /// </summary>
    public sealed record ChaoxingCourse(
        long CourseId,
        long ClazzId,
        long PersonId,
        string ClazzName,
        string CourseName,
        bool IsRetired,
        DateTimeOffset? EndDate = null);

    /// <summary>课程「任务」页中的分组任务或主题讨论条目。</summary>
    public sealed record ChaoxingActivity(
        long ActiveId,
        long CourseId,
        long ClazzId,
        string CourseName,
        ChaoxingActivityKind Kind,
        string Title,
        TodoStatus Status,
        string RawStatus,
        DateTimeOffset? StartDate,
        DateTimeOffset? EndDate,
        TimeSpan? Remaining,
        string SourceUrl);

    /// <summary>一个叶子章节的未完成任务点。</summary>
    public sealed record ChaoxingTaskPoint(string ChapterNumber, string Name, int PendingCount);

    /// <summary>一门课的未完成任务点汇总。</summary>
    public sealed record ChaoxingCourseTaskPoints(
        long CourseId,
        int PendingTotal,
        IReadOnlyList<ChaoxingTaskPoint> Leaves);

    /// <summary>课程首页（<c>stucoursemiddle</c>）单次抓取得到的结果：任务点 + 带签名的课程作业页地址。</summary>
    public sealed record ChaoxingCoursePageInfo(
        ChaoxingCourseTaskPoints TaskPoints,
        string? WorkListUrl);

    /// <summary>单门课程作业页（<c>work/getAllWork</c>）解析出的详细作业记录（含精确起止时间、细粒度状态与分数）。</summary>
    public sealed record ChaoxingCourseWork(
        long WorkId,
        long CourseId,
        long ClazzId,
        string CourseName,
        string Title,
        string Status,
        DateTimeOffset? StartAt,
        DateTimeOffset? DueAt,
        double? Score,
        bool IsPeerReview,
        string? SourceUrl);

    /// <summary>学习通通知中心（<c>notice.chaoxing.com/pc/notice/getNoticeList</c>）解析出的结构化通知。</summary>
    public sealed record ChaoxingNotice(
        string IdCode,
        string Title,
        string Content,
        string Sender,
        string CourseName,
        DateTimeOffset? SendTime,
        bool IsRead,
        bool IsWorkOrExam,
        string? WorkOrExamKind,
        long TaskRefId,
        long CourseId,
        long ClazzId,
        DateTimeOffset? TaskStartAt,
        DateTimeOffset? TaskEndAt,
        string? SourceUrl,
        IReadOnlyList<TodoAttachment>? Attachments = null);

    // ---------------- 会话校验 & 课程列表（backclazzdata） ----------------

    private const string CourseListUrl = ChaoxingUrls.CourseList;

    /// <summary>探测当前 Cookie 是否真实有效（请求课程列表 JSON 并校验顶层 <c>channelList</c>）。</summary>
    public async Task<bool> VerifySessionAsync(CancellationToken ct = default)
    {
        var json = await GetAsync(CourseListUrl, ct, referer: MoocApiReferer).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("channelList", out var channels)
                   && channels.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 课程列表。用 <c>backclazzdata</c>：它一次给出 clazzId / courseId / personId /
    /// 班级名 / 课程名 / 是否结课（<c>content.state == 1</c>），正是任务点与活动接口需要的三元组。
    /// </summary>
    public async Task<IReadOnlyList<ChaoxingCourse>> GetCoursesAsync(CancellationToken ct = default)
    {
        var json = await GetAsync(CourseListUrl, ct, referer: MoocApiReferer).ConfigureAwait(false);
        return ParseCourses(json);
    }

    /// <summary>
    /// 解析课程列表 JSON。
    /// <para>
    /// <b>关键修正</b>：超星 <c>backclazzdata</c> 中 <c>content.state == 1</c> 才是已结课（<c>0</c> 为开课中）；
    /// <c>content.isretire</c> 是退课相关字段（未结课课程常为 <c>1</c>），不得用于判断结课；
    /// <c>personId</c> 优先读 <c>content.cpi</c>，缺失或 <c>&lt;= 0</c> 时回退 <c>channel.cpi</c>，并按 <c>(courseId, clazzId)</c> 去重。
    /// </para>
    /// </summary>
    internal static IReadOnlyList<ChaoxingCourse> ParseCourses(string json)
    {
        var list = new List<ChaoxingCourse>();
        var seen = new HashSet<(long CourseId, long ClazzId)>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return list;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("channelList", out var channels)
                || channels.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var channel in channels.EnumerateArray())
            {
                if (!channel.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.Object)
                    continue;

                var clazzId = ReadLong(content, "id");
                var contentCpi = ReadLong(content, "cpi");
                var personId = contentCpi > 0 ? contentCpi : ReadLong(channel, "cpi");
                var clazzName = (ReadText(content, "name") ?? string.Empty).Trim();
                // content.state == 1 表示已结课，0 表示开课中；isretire 与 enddate 不可用于判定结课。
                var retired = ReadLong(content, "state") == 1;

                var courseId = 0L;
                var courseName = string.Empty;
                if (content.TryGetProperty("course", out var course)
                    && course.ValueKind == JsonValueKind.Object
                    && course.TryGetProperty("data", out var data)
                    && data.ValueKind == JsonValueKind.Array
                    && data.GetArrayLength() > 0)
                {
                    var first = data[0];
                    courseId = ReadLong(first, "id");
                    courseName = (ReadText(first, "name") ?? string.Empty).Trim();
                }

                // 三元组缺一就没法查任务点：宁可不显示，也不要拿错课程的数据。
                if (clazzId <= 0 || courseId <= 0 || personId <= 0) continue;
                if (!seen.Add((courseId, clazzId))) continue;

                var endDate = ParseOptionalEpochDate(content, "enddate");
                list.Add(new ChaoxingCourse(
                    CourseId: courseId,
                    ClazzId: clazzId,
                    PersonId: personId,
                    ClazzName: clazzName,
                    // 课程名为空时退回班级名，避免界面出现空标题。
                    CourseName: string.IsNullOrWhiteSpace(courseName) ? clazzName : courseName,
                    IsRetired: retired,
                    EndDate: endDate));
            }
        }

        return list;
    }

    // ---------------- 未完成任务点（stucoursemiddle） ----------------

    /// <summary>
    /// 未完成任务点。走课程首页 <c>stucoursemiddle</c>（实测**不需要 enc 参数**，
    /// cookie 直连即可；新版移动端 JSON 接口基本都要求 enc）。
    /// </summary>
    public async Task<ChaoxingCourseTaskPoints> GetPendingTaskPointsAsync(
        long courseId, long clazzId, long personId, CancellationToken ct = default)
    {
        var page = await GetCoursePageInfoAsync(courseId, clazzId, personId, ct).ConfigureAwait(false);
        return page.TaskPoints;
    }

    /// <summary>
    /// 拉取课程首页 <c>stucoursemiddle</c> 一次，同时解析未完成任务点与该课带签名的 <c>work/getAllWork</c> 地址。
    /// </summary>
    public async Task<ChaoxingCoursePageInfo> GetCoursePageInfoAsync(
        long courseId, long clazzId, long personId, CancellationToken ct = default)
    {
        var url = ChaoxingUrls.CoursePage(courseId, clazzId, personId)
                  ?? throw new ArgumentException("课程三元组不完整，无法生成课程页地址。");
        var html = await GetAsync(url, ct, referer: "https://mooc1-2.chaoxing.com/").ConfigureAwait(false);
        var points = ParseTaskPoints(html, courseId);
        var workListUrl = ExtractWorkListUrl(html);
        return new ChaoxingCoursePageInfo(points, workListUrl);
    }

    internal static string? ExtractWorkListUrl(string html)
    {
        var m = Regex.Match(html, @"(?:href|data)\s*=\s*[""'](/[^""'\s<>]*work/getAllWork\?[^""'\s<>]+)[""']",
            RegexOptions.IgnoreCase);
        if (!m.Success)
            m = Regex.Match(html, @"(/[^""'\s<>]*work/getAllWork\?[^""'\s<>]+)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        var raw = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
        return raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? raw
            : "https://mooc1-2.chaoxing.com" + raw;
    }

    /// <summary>抓取单门课程的作业列表页（<c>work/getAllWork</c>），拿到精确开始/截止时间、细分状态与分数。</summary>
    public async Task<IReadOnlyList<ChaoxingCourseWork>> GetCourseWorksAsync(
        string workListUrl, long courseId, long clazzId, string courseName, CancellationToken ct = default)
    {
        var html = await GetAsync(workListUrl, ct, referer: "https://mooc1-2.chaoxing.com/").ConfigureAwait(false);
        return ParseCourseWorks(html, courseId, clazzId, courseName, workListUrl);
    }

    internal static IReadOnlyList<ChaoxingCourseWork> ParseCourseWorks(
        string html, long courseId, long clazzId, string courseName, string? fallbackUrl = null)
    {
        var items = new List<ChaoxingCourseWork>();
        var ulIdx = html.IndexOf("<div class=\"ulDiv\"", StringComparison.OrdinalIgnoreCase);
        if (ulIdx < 0) ulIdx = html.IndexOf("class=\"ulDiv\"", StringComparison.OrdinalIgnoreCase);
        if (ulIdx < 0) return items;

        var ulStart = html.IndexOf("<ul", ulIdx, StringComparison.OrdinalIgnoreCase);
        if (ulStart < 0) return items;
        var ulEnd = html.IndexOf("</ul>", ulStart, StringComparison.OrdinalIgnoreCase);
        var ulBlock = ulEnd > ulStart ? html[ulStart..ulEnd] : html[ulStart..];

        foreach (Match liMatch in Regex.Matches(ulBlock, @"<li\b[^>]*>([\s\S]*?)</li>", RegexOptions.IgnoreCase))
        {
            var li = liMatch.Groups[1].Value;

            var titleMatch = Regex.Match(li, @"<a\b[^>]*\btitle=""([^""]+)""", RegexOptions.IgnoreCase);
            var title = titleMatch.Success ? WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(title)) continue;

            var workId = 0L;
            var idAttr = Regex.Match(li, @"\bdata=""(\d+)""", RegexOptions.IgnoreCase);
            if (idAttr.Success) long.TryParse(idAttr.Groups[1].Value, out workId);
            if (workId <= 0)
            {
                var idQuery = Regex.Match(li, @"[?&]workId=(\d+)", RegexOptions.IgnoreCase);
                if (idQuery.Success) long.TryParse(idQuery.Groups[1].Value, out workId);
            }
            if (workId <= 0) continue;

            var startMatch = Regex.Match(li, @"开始时间[：:]\s*</span>\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})", RegexOptions.IgnoreCase);
            var dueMatch = Regex.Match(li, @"截止时间[：:]\s*</span>\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})", RegexOptions.IgnoreCase);
            var statusMatch = Regex.Match(li, @"作业状态[：:]\s*</span>[\s\S]{0,120}?<strong[^>]*>([\s\S]*?)</strong>", RegexOptions.IgnoreCase);
            var status = statusMatch.Success
                ? Regex.Replace(WebUtility.HtmlDecode(statusMatch.Groups[1].Value), @"\s+", " ").Trim()
                : string.Empty;

            double? score = null;
            var operIdx = li.IndexOf("titOper", StringComparison.OrdinalIgnoreCase);
            if (operIdx >= 0)
            {
                var operBlock = li[operIdx..];
                var scoreMatch = Regex.Match(operBlock, @"<span[^>]*>\s*(\d+(?:\.\d+)?)\s*分?\s*</span>", RegexOptions.IgnoreCase);
                if (scoreMatch.Success && double.TryParse(scoreMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScore))
                    score = parsedScore;
            }

            var isPeerReview = li.Contains("class=\"huping\"", StringComparison.OrdinalIgnoreCase);

            items.Add(new ChaoxingCourseWork(
                WorkId: workId,
                CourseId: courseId,
                ClazzId: clazzId,
                CourseName: courseName,
                Title: title,
                Status: status,
                StartAt: TryParseChinaDateTime(startMatch.Success ? startMatch.Groups[1].Value : null),
                DueAt: TryParseChinaDateTime(dueMatch.Success ? dueMatch.Groups[1].Value : null),
                Score: score,
                IsPeerReview: isPeerReview,
                SourceUrl: !string.IsNullOrWhiteSpace(fallbackUrl) ? fallbackUrl : ChaoxingUrls.HomeworkList));
        }

        return items;
    }

    // ---------------- 通知中心（notice.chaoxing.com/pc/notice/getNoticeList） ----------------

    /// <summary>
    /// 拉取学习通通知中心的结构化 JSON 列表（支持翻页，默认最多 2 页 = 40 条）。
    /// 既包含老师/课程公告，也包含作业/考试发布通知（可用于反哺精确开始/截止时间与真实课程名）。
    /// </summary>
    public async Task<IReadOnlyList<ChaoxingNotice>> GetNoticesAsync(int maxPages = 2, CancellationToken ct = default)
    {
        var all = new List<ChaoxingNotice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lastValue = string.Empty;

        for (var page = 0; page < Math.Max(1, maxPages); page++)
        {
            var form = new Dictionary<string, string>
            {
                ["type"] = "2",
                ["notice_type"] = string.Empty,
                ["lastValue"] = lastValue,
                ["sort"] = string.Empty,
                ["folderUUID"] = string.Empty,
                ["kw"] = string.Empty,
                ["startTime"] = string.Empty,
                ["endTime"] = string.Empty,
                ["gKw"] = string.Empty,
                ["gName"] = string.Empty,
                ["year"] = string.Empty,
                ["tag"] = string.Empty,
                ["fidsCode"] = string.Empty,
                ["queryFolderSize"] = "0",
            };

            var json = await PostFormAsync(NoticeListUrl, form, ct, referer: NoticeReferer).ConfigureAwait(false);
            var (items, nextLastGetId, isLastPage) = ParseNotices(json);
            var added = 0;
            foreach (var item in items)
            {
                if (seen.Add(item.IdCode))
                {
                    all.Add(item);
                    added++;
                }
            }

            if (isLastPage || added == 0 || string.IsNullOrWhiteSpace(nextLastGetId)
                || string.Equals(nextLastGetId, lastValue, StringComparison.Ordinal))
                break;

            lastValue = nextLastGetId;
        }

        return all;
    }

    internal static (IReadOnlyList<ChaoxingNotice> Items, string? NextLastGetId, bool IsLastPage) ParseNotices(string json)
    {
        var items = new List<ChaoxingNotice>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return (items, null, true);
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("notices", out var notices)
                || notices.ValueKind != JsonValueKind.Object)
                return (items, null, true);

            var nextLastGetId = ReadText(notices, "lastGetId");
            var isLastPage = ReadLong(notices, "lastPage") == 1;

            if (!notices.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                return (items, nextLastGetId, true);

            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;

                var idCode = ReadText(entry, "idCode")?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(idCode)) idCode = ReadText(entry, "uuid")?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(idCode)) continue;

                var title = WebUtility.HtmlDecode(ReadText(entry, "title") ?? string.Empty).Trim();
                var rawContent = WebUtility.HtmlDecode(ReadText(entry, "content") ?? string.Empty)
                    .Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                var sender = WebUtility.HtmlDecode(ReadText(entry, "createrName") ?? string.Empty).Trim();
                var sendTime = TryParseChinaDateTime(ReadText(entry, "sendTime"));
                var isRead = ReadLong(entry, "isread") == 1 || ReadLong(entry, "readStatus") == 1;

                var isWorkOrExam = false;
                string? workOrExamKind = null;
                var taskRefId = 0L;
                var courseId = 0L;
                var clazzId = 0L;
                string? attUrl = null;

                var attRaw = ReadText(entry, "attachment");
                if (!string.IsNullOrWhiteSpace(attRaw))
                {
                    try
                    {
                        using var attDoc = JsonDocument.Parse(attRaw);
                        if (attDoc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var att in attDoc.RootElement.EnumerateArray())
                            {
                                if (att.ValueKind != JsonValueKind.Object) continue;
                                if (att.TryGetProperty("att_web", out var web) && web.ValueKind == JsonValueKind.Object)
                                {
                                    var kind = ReadText(web, "examOrWork");
                                    if (!string.IsNullOrWhiteSpace(kind))
                                    {
                                        isWorkOrExam = true;
                                        workOrExamKind = kind.Trim().ToLowerInvariant();
                                    }
                                    var refId = ReadLong(web, "examOrWorkId");
                                    if (refId > 0) taskRefId = refId;
                                    var cid = ReadLong(web, "courseId");
                                    if (cid > 0) courseId = cid;
                                    var clz = ReadLong(web, "clazzId");
                                    if (clz <= 0) clz = ReadLong(web, "classId");
                                    if (clz > 0) clazzId = clz;
                                    var u = ReadText(web, "url");
                                    if (!string.IsNullOrWhiteSpace(u) && attUrl is null)
                                        attUrl = u.Trim();
                                }
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // 附件非标准 JSON 时忽略附件解析，不丢弃通知本体
                    }
                }

                var attachments = ExtractNoticeAttachments(attRaw, rawContent);

                // 兜底识别纯文本型作业/考试系统提醒（如「作业结束提醒」「考试通知」）
                if (!isWorkOrExam && (title.StartsWith("作业:", StringComparison.Ordinal)
                                      || title.StartsWith("作业：", StringComparison.Ordinal)
                                      || title == "作业结束提醒"
                                      || title == "考试通知"))
                {
                    isWorkOrExam = true;
                    workOrExamKind ??= title.Contains("考试", StringComparison.Ordinal) ? "exam" : "work";
                }

                var courseName = ExtractCourseNameFromNotice(title, rawContent);
                var (taskStart, taskEnd) = ExtractTaskWindowFromNotice(rawContent, sendTime);

                items.Add(new ChaoxingNotice(
                    IdCode: idCode,
                    Title: string.IsNullOrWhiteSpace(title) ? "学习通通知" : title,
                    Content: rawContent,
                    Sender: sender,
                    CourseName: courseName,
                    SendTime: sendTime,
                    IsRead: isRead,
                    IsWorkOrExam: isWorkOrExam,
                    WorkOrExamKind: workOrExamKind,
                    TaskRefId: taskRefId,
                    CourseId: courseId,
                    ClazzId: clazzId,
                    TaskStartAt: taskStart,
                    TaskEndAt: taskEnd,
                    SourceUrl: attUrl ?? NoticeReferer,
                    Attachments: attachments));
            }

            return (items, nextLastGetId, isLastPage);
        }
    }

    /// <summary>
    /// 解析学习通通知中心 <c>attachment</c> JSON 字段及正文内嵌附件链接，提取可下载文件与配图。
    /// 兼容超星常见的 <c>att_clouddisk</c>、<c>att_file</c>、<c>att_pic</c>/<c>att_img</c>、
    /// <c>att_voice</c>/<c>att_video</c> 及嵌套对象与直出 <c>objectId</c>/<c>downPath</c> 结构。
    /// </summary>
    internal static IReadOnlyList<TodoAttachment> ExtractNoticeAttachments(string? attRaw, string rawContent)
    {
        var results = new List<TodoAttachment>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(TodoAttachment? candidate)
        {
            if (candidate is null) return;
            if (string.IsNullOrWhiteSpace(candidate.Url)) return;
            if (!PlatformUrlValidator.TryGetSafeWebUri(candidate.Url, out var safeUri)) return;
            candidate.Url = safeUri.AbsoluteUri;
            if (!seenUrls.Add(candidate.Url)) return;
            results.Add(candidate);
        }

        if (!string.IsNullOrWhiteSpace(attRaw))
        {
            try
            {
                using var attDoc = JsonDocument.Parse(attRaw);
                if (attDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in attDoc.RootElement.EnumerateArray())
                        CollectChaoxingAttachmentObject(elem, TryAdd, results.Count);
                }
                else if (attDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    CollectChaoxingAttachmentObject(attDoc.RootElement, TryAdd, results.Count);
                }
            }
            catch (JsonException)
            {
                // 附件字段非合法 JSON 时忽略，保留正文内嵌链接兜底。
            }
        }

        if (!string.IsNullOrWhiteSpace(rawContent))
        {
            foreach (Match m in ChaoxingInlineAttachmentUrlRegex().Matches(rawContent))
            {
                var url = NormalizeChaoxingAttachmentUrl(m.Value);
                if (string.IsNullOrWhiteSpace(url)) continue;
                var fileName = GuessFileNameFromUrl(url, isImage: false, fallbackIndex: results.Count + 1);
                var ext = ExtractExt(fileName);
                TryAdd(new TodoAttachment
                {
                    Name = fileName,
                    Url = url,
                    FileExt = string.IsNullOrEmpty(ext) ? null : ext,
                    IsImage = IsImageExtension(ext),
                });
            }
        }

        return results;
    }

    private static void CollectChaoxingAttachmentObject(
        JsonElement node,
        Action<TodoAttachment?> add,
        int existingCount)
    {
        if (node.ValueKind != JsonValueKind.Object) return;

        // 1) 云盘/文件附件（兼容 att_file 内部再嵌套 att_clouddisk 的形态）
        if (TryGetObject(node, "att_clouddisk", out var cloudDisk))
            add(ParseChaoxingFileElement(cloudDisk, isImage: false, existingCount + 1));

        if (TryGetObject(node, "att_file", out var attFile))
        {
            if (TryGetObject(attFile, "att_clouddisk", out var nestedDisk))
                add(ParseChaoxingFileElement(nestedDisk, isImage: false, existingCount + 1));
            else
                add(ParseChaoxingFileElement(attFile, isImage: false, existingCount + 1));
        }

        foreach (var fileKey in new[] { "att_doc", "att_resource", "att_notice_file", "att_attachment", "file" })
        {
            if (TryGetObject(node, fileKey, out var obj))
                add(ParseChaoxingFileElement(obj, isImage: false, existingCount + 1));
        }

        // 2) 图片附件
        foreach (var imgKey in new[] { "att_pic", "att_img", "att_image" })
        {
            if (TryGetObject(node, imgKey, out var imgObj))
                add(ParseChaoxingFileElement(imgObj, isImage: true, existingCount + 1));
        }

        // 3) 音频/视频附件
        foreach (var mediaKey in new[] { "att_voice", "att_audio", "att_video" })
        {
            if (TryGetObject(node, mediaKey, out var mediaObj))
                add(ParseChaoxingFileElement(mediaObj, isImage: false, existingCount + 1));
        }

        // 4) 无外层包装、直接给出 objectId / downPath / fileUrl 的扁平对象（排除作业/考试 att_web）
        var hasWrappedKnownKey =
            node.TryGetProperty("att_web", out _)
            || node.TryGetProperty("att_chat_course", out _)
            || node.TryGetProperty("att_clouddisk", out _)
            || node.TryGetProperty("att_file", out _)
            || node.TryGetProperty("att_pic", out _)
            || node.TryGetProperty("att_img", out _)
            || node.TryGetProperty("att_image", out _);
        if (!hasWrappedKnownKey)
            add(ParseChaoxingFileElement(node, isImage: false, existingCount + 1));
    }

    private static TodoAttachment? ParseChaoxingFileElement(JsonElement obj, bool isImage, int fallbackIndex)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;

        var objectId = FirstNonEmpty(obj, "objectId", "objectid", "object_id");
        var rawUrl = FirstNonEmpty(
            obj,
            "downPath", "downloadUrl", "download_url", "fileUrl", "file_url",
            "originUrl", "imgUrl", "picUrl", "url", "src", "shareUrl");

        var rawExt = FirstNonEmpty(obj, "suffix", "ext", "fileType", "file_type", "type")
            ?.Trim().TrimStart('.').ToLowerInvariant();
        if (rawExt is not null && (rawExt.Length > 8 || rawExt.Any(c => !char.IsLetterOrDigit(c))))
            rawExt = null;

        var url = NormalizeChaoxingAttachmentUrl(rawUrl);
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(objectId))
        {
            var cleanObjId = Uri.EscapeDataString(objectId.Trim());
            url = isImage
                ? $"https://p.ananas.chaoxing.com/star3/origin/{cleanObjId}.{(string.IsNullOrEmpty(rawExt) ? "png" : rawExt)}"
                : $"https://d0.ananas.chaoxing.com/download/{cleanObjId}";
        }

        if (string.IsNullOrWhiteSpace(url)) return null;

        var rawName = FirstNonEmpty(obj, "name", "fileName", "filename", "file_name", "originalName", "title");
        var name = string.IsNullOrWhiteSpace(rawName)
            ? GuessFileNameFromUrl(url, isImage, fallbackIndex)
            : DecodeHtml(rawName).Trim();

        var ext = !string.IsNullOrEmpty(rawExt) ? rawExt : ExtractExt(name);
        if (!string.IsNullOrEmpty(ext) && !name.Contains('.', StringComparison.Ordinal))
            name = $"{name}.{ext}";

        var resolvedIsImage = isImage || IsImageExtension(ext);
        var (sizeBytes, sizeText) = ReadAttachmentSize(obj, "size", "fileSize", "filesize", "file_size");

        return new TodoAttachment
        {
            Name = name,
            Url = url,
            SizeBytes = sizeBytes,
            SizeText = sizeText,
            FileExt = string.IsNullOrEmpty(ext) ? null : ext,
            IsImage = resolvedIsImage,
            ObjectId = string.IsNullOrWhiteSpace(objectId) ? null : objectId.Trim(),
        };
    }

    private static bool TryGetObject(JsonElement parent, string key, out JsonElement obj)
    {
        if (parent.TryGetProperty(key, out obj) && obj.ValueKind == JsonValueKind.Object)
            return true;
        obj = default;
        return false;
    }

    private static string? FirstNonEmpty(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            var text = ReadText(obj, k);
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return null;
    }

    private static (long? Bytes, string? Text) ReadAttachmentSize(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0)
                return (n, null);
            if (v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(s)) continue;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    return (parsed, null);
                return (null, s);
            }
        }
        return (null, null);
    }

    private static string? NormalizeChaoxingAttachmentUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var u = DecodeHtml(rawUrl).Trim();
        if (u.StartsWith("//", StringComparison.Ordinal))
            u = "https:" + u;
        else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                 && Uri.TryCreate(u, UriKind.Absolute, out var parsed)
                 && ChaoxingCookieHelper.IsChaoxingDomain(parsed.Host))
            u = "https://" + u[7..];
        return u;
    }

    private static string GuessFileNameFromUrl(string url, bool isImage, int fallbackIndex)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var lastSegment = uri.Segments.LastOrDefault()?.Trim('/');
            if (!string.IsNullOrWhiteSpace(lastSegment))
            {
                var decoded = Uri.UnescapeDataString(lastSegment);
                if (decoded.Contains('.', StringComparison.Ordinal) && decoded.Length <= 120)
                    return decoded;
            }
        }
        return isImage ? $"公告图片_{fallbackIndex}.png" : $"公告附件_{fallbackIndex}";
    }

    private static string ExtractExt(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        if (dot <= 0 || dot >= fileName.Length - 1) return string.Empty;
        var ext = fileName[(dot + 1)..].Trim().ToLowerInvariant();
        return ext.Length is >= 1 and <= 8 && ext.All(char.IsLetterOrDigit) ? ext : string.Empty;
    }

    private static bool IsImageExtension(string ext) =>
        ext is "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp";

    private const long MaxAttachmentBytes = 80L * 1024 * 1024;

    /// <summary>
    /// 下载学习通公告附件（自动携带当前会话 Cookie 与 Referer，避免直链 403/302 登录页）。
    /// Cookie 仅发往 <c>*.chaoxing.com</c> 域，避免向外部域名泄露凭据。
    /// </summary>
    public async Task<(byte[] Bytes, string? SuggestedFileName)> DownloadAttachmentAsync(
        TodoAttachment attachment,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);

        var targetUrl = NormalizeChaoxingAttachmentUrl(attachment.Url);
        if (string.IsNullOrWhiteSpace(targetUrl) && !string.IsNullOrWhiteSpace(attachment.ObjectId))
            targetUrl = $"https://d0.ananas.chaoxing.com/download/{Uri.EscapeDataString(attachment.ObjectId)}";

        if (string.IsNullOrWhiteSpace(targetUrl) || !PlatformUrlValidator.TryGetSafeWebUri(targetUrl, out var uri))
            throw new ChaoxingApiException("附件下载地址无效");

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", DesktopUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", NoticeReferer);
        if (ChaoxingCookieHelper.IsChaoxingDomain(uri.Host))
            req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChaoxingApiException("附件下载超时");
        }
        catch (HttpRequestException ex)
        {
            throw new ChaoxingApiException($"附件下载失败：{ex.Message}");
        }

        using (resp)
        {
            var finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri;
            if (!string.IsNullOrEmpty(finalUrl)
                && finalUrl.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase))
                throw new ChaoxingAuthExpiredException("学习通登录态已失效，无法下载附件");

            if (!resp.IsSuccessStatusCode)
                throw new ChaoxingApiException($"附件下载失败（HTTP {(int)resp.StatusCode}）");

            if (resp.Content.Headers.ContentLength is { } len && len > MaxAttachmentBytes)
                throw new ChaoxingApiException($"附件体积超过 80 MB（{TodoAttachment.FormatSize(len)}），请改用浏览器下载");

            var suggested = TryExtractContentDispositionFileName(resp);
            var bytes = await ReadBoundedBytesAsync(resp.Content, MaxAttachmentBytes, ct).ConfigureAwait(false);

            // 若下载到的实际是超星登录 HTML 页面，按会话失效提示用户。
            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) && bytes.Length < 64 * 1024)
            {
                var head = System.Text.Encoding.UTF8.GetString(bytes);
                if (head.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase)
                    || head.Contains("<title>登录</title>", StringComparison.Ordinal))
                    throw new ChaoxingAuthExpiredException("学习通登录态已失效，无法下载附件");
            }

            return (bytes, suggested);
        }
    }

    internal static string? TryExtractContentDispositionFileName(HttpResponseMessage resp)
    {
        var cd = resp.Content.Headers.ContentDisposition;
        var raw = cd?.FileNameStar ?? cd?.FileName;
        if (!string.IsNullOrWhiteSpace(raw))
            return raw.Trim().Trim('"');

        if (resp.Content.Headers.TryGetValues("Content-Disposition", out var vals))
        {
            var header = string.Join("; ", vals);
            var star = Regex.Match(header, @"filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;\r\n]+)", RegexOptions.IgnoreCase);
            if (star.Success)
                return Uri.UnescapeDataString(star.Groups[1].Value.Trim().Trim('"'));

            var plain = Regex.Match(header, @"filename\s*=\s*""?([^"";\r\n]+)""?", RegexOptions.IgnoreCase);
            if (plain.Success)
                return plain.Groups[1].Value.Trim();
        }
        return null;
    }

    internal static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new System.IO.MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                throw new ChaoxingApiException("附件体积超过 80 MB 上限，请改用浏览器下载");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    [GeneratedRegex(@"https?://(?:d0\.ananas\.chaoxing\.com/download/[A-Za-z0-9_\-]+|noteyd\.chaoxing\.com/attachment/[^\s""'<>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ChaoxingInlineAttachmentUrlRegex();

    private static string ExtractCourseNameFromNotice(string title, string content)
    {
        var m = Regex.Match(content, @"课程名称[：:]\s*([^\r\n,，]+)");
        if (m.Success) return m.Groups[1].Value.Trim().Trim('《', '》');

        var t = Regex.Match(title, @"《([^》]+)》");
        if (t.Success) return t.Groups[1].Value.Trim();

        return string.Empty;
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) ExtractTaskWindowFromNotice(
        string content, DateTimeOffset? referenceTime)
    {
        if (string.IsNullOrWhiteSpace(content)) return (null, null);

        var startMatch = Regex.Match(content, @"开始时间[：:]\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})");
        var endMatch = Regex.Match(content, @"结束时间[：:]\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})");
        if (startMatch.Success || endMatch.Success)
        {
            return (
                TryParseChinaDateTime(startMatch.Success ? startMatch.Groups[1].Value : null),
                TryParseChinaDateTime(endMatch.Success ? endMatch.Groups[1].Value : null));
        }

        // 考试通知常见格式：「考试时间：09-07 00:00 至 12-25 23:59」或带年份
        var examFull = Regex.Match(content,
            @"考试时间[：:]\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s*至\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})");
        if (examFull.Success)
        {
            return (
                TryParseChinaDateTime(examFull.Groups[1].Value),
                TryParseChinaDateTime(examFull.Groups[2].Value));
        }

        var examShort = Regex.Match(content,
            @"考试时间[：:]\s*(\d{2}-\d{2}\s+\d{2}:\d{2})\s*至\s*(\d{2}-\d{2}\s+\d{2}:\d{2})");
        if (examShort.Success && referenceTime is { } refTime)
        {
            var year = refTime.Year;
            var start = TryParseChinaDateTime($"{year}-{examShort.Groups[1].Value}");
            var end = TryParseChinaDateTime($"{year}-{examShort.Groups[2].Value}");
            // 跨年补偿（如 12 月收到次年 1 月考试通知）：若按当年解析落在发信时间半年之前，则整体 +1 年。
            if (start is not null && start < refTime.AddDays(-180))
            {
                start = start.Value.AddYears(1);
                if (end is not null) end = end.Value.AddYears(1);
            }
            if (start is not null && end is not null && end < start)
                end = end.Value.AddYears(1);
            return (start, end);
        }

        return (null, null);
    }

    private static DateTimeOffset? TryParseChinaDateTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        string[] formats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm"];
        if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return new DateTimeOffset(dt, ChinaOffset);
        return null;
    }

    /// <summary>
    /// 解析「待完成任务点」章节树。
    /// <para>
    /// <b>核心口径：只统计叶子章节。</b>父层级的 <c>knowledgeJobCount</c> 是子层级的
    /// <b>汇总值</b>，朴素求和会重复计数——实测「信号与系统」朴素求和得 16，
    /// 按叶子口径才是 13。
    /// </para>
    /// <para>
    /// 叶子判定：某个带任务点的章节，若它之后（同一章单元内）还存在更深层级的任务点，
    /// 它就是父层汇总，跳过。这样同时兼容两种课程结构：
    /// 有的课没有三级嵌套（任务点全在 <c>leveltwo</c>），有的课有 <c>levelthree</c>。
    /// </para>
    /// </summary>
    internal static ChaoxingCourseTaskPoints ParseTaskPoints(string html, long courseId)
    {
        var leaves = new List<ChaoxingTaskPoint>();

        // 没有这个区块 = 该课没有未完成任务点（已结课 / 纯资料课）。
        var start = html.IndexOf("待完成任务点", StringComparison.Ordinal);
        if (start < 0) return new ChaoxingCourseTaskPoints(courseId, 0, leaves);

        var block = html[start..];

        foreach (var unit in SplitUnits(block))
        {
            var rawNodes = new List<(int Pos, int Depth)>();
            foreach (var (className, depth) in new[] { ("levelfirst", 1), ("leveltwo", 2), ("levelthree", 3) })
            {
                foreach (Match m in Regex.Matches(unit, $@"class=""{className}[^""]*"""))
                    rawNodes.Add((m.Index, depth));
            }

            // 必须先按文档位置排序，才能按紧邻下一个节点边界切片，避免父节点无计数时跨节点误读子节点。
            rawNodes.Sort((a, b) => a.Pos.CompareTo(b.Pos));

            var marks = new List<(int Pos, int Depth, string Number, string Name, int Count)>();
            for (var i = 0; i < rawNodes.Count; i++)
            {
                var (pos, depth) = rawNodes[i];
                var nextPos = i + 1 < rawNodes.Count ? rawNodes[i + 1].Pos : unit.Length;
                var sliceLength = Math.Clamp(nextPos - pos, 0, 4000);
                if (sliceLength <= 0) continue;

                var slice = unit.Substring(pos, sliceLength);
                var countMatch = JobCountRegex().Match(slice);
                if (!countMatch.Success) continue;

                var nameMatch = ArticleNameRegex().Match(slice);
                var numMatch = ChapterNumberRegex().Match(slice);
                var number = numMatch.Success ? DecodeHtml(numMatch.Groups[1].Value).Trim() : string.Empty;
                var name = nameMatch.Success ? DecodeHtml(nameMatch.Groups[1].Value).Trim() : string.Empty;

                if (int.TryParse(countMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
                    marks.Add((pos, depth, number, name, parsedCount));
            }

            for (var i = 0; i < marks.Count; i++)
            {
                var mark = marks[i];
                // 仅检查紧邻的下一个已排序节点深度：避免同章内 2.1（无三级子节）被 2.2.1 误杀。
                var hasDeeperChild = i + 1 < marks.Count && marks[i + 1].Depth > mark.Depth;
                if (hasDeeperChild || mark.Count <= 0) continue;

                leaves.Add(new ChaoxingTaskPoint(mark.Number, mark.Name, mark.Count));
            }
        }

        return new ChaoxingCourseTaskPoints(courseId, leaves.Sum(l => l.PendingCount), leaves);
    }

    // ---------------- 课程「任务」页活动：分组任务（35）与主题讨论（5） ----------------

    /// <summary>
    /// 抓取单门课程「任务」页内的分组任务（<c>activeType == 35</c>）与主题讨论（<c>activeType == 5</c>），
    /// 并对进行中条目补充请求详情接口核验真实提交状态或补全跳转链接。
    /// </summary>
    public async Task<IReadOnlyList<ChaoxingActivity>> GetCourseActivitiesAsync(
        long courseId,
        long clazzId,
        long personId,
        string courseName,
        string fid,
        string? uid,
        CancellationToken ct = default)
    {
        var listUrl = ChaoxingUrls.ActiveList(courseId, clazzId, fid);
        if (listUrl is null) return [];

        var json = await GetAsync(listUrl, ct, referer: MobileLearnReferer).ConfigureAwait(false);
        var activities = ParseCourseActivities(json, courseId, clazzId, courseName, fid, personId).ToList();

        for (var i = 0; i < activities.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = activities[i];
            if (item.Status != TodoStatus.NotStarted) continue;

            switch (item.Kind)
            {
                case ChaoxingActivityKind.GroupTask:
                {
                    var infoUrl = ChaoxingUrls.GroupTaskMyInfo(item.ActiveId, uid ?? string.Empty);
                    if (infoUrl is null) continue;
                    try
                    {
                        var infoJson = await GetAsync(infoUrl, ct, referer: MobileLearnReferer).ConfigureAwait(false);
                        var (submitted, isMarked) = ParseGroupTaskSubmissionStatus(infoJson);
                        if (submitted)
                        {
                            activities[i] = item with
                            {
                                Status = TodoStatus.Completed,
                                RawStatus = isMarked ? "分组任务 · 已批阅" : "分组任务 · 已提交",
                            };
                        }
                    }
                    catch (ChaoxingAuthExpiredException)
                    {
                        throw;
                    }
                    catch (ChaoxingApiException)
                    {
                        // 单条分组详情核验失败时保留“未提交”兜底，不中断整课同步。
                    }
                    break;
                }

                case ChaoxingActivityKind.TopicDiscuss:
                {
                    var topicUrl = ChaoxingUrls.TopicDiscussInfo(item.ActiveId);
                    if (topicUrl is null) continue;
                    try
                    {
                        var topicJson = await GetAsync(topicUrl, ct, referer: MobileLearnReferer).ConfigureAwait(false);
                        var resolvedUrl = ParseTopicDiscussUrl(topicJson, personId);
                        if (!string.IsNullOrEmpty(resolvedUrl))
                            activities[i] = item with { SourceUrl = resolvedUrl };
                    }
                    catch (ChaoxingAuthExpiredException)
                    {
                        throw;
                    }
                    catch (ChaoxingApiException)
                    {
                        // 单条讨论详情失败时保留任务列表兜底链接。
                    }
                    break;
                }
            }
        }

        return activities;
    }

    /// <summary>解析课程任务流 JSON（<c>activelist</c>），仅提取分组任务（35）与主题讨论（5）。</summary>
    internal static IReadOnlyList<ChaoxingActivity> ParseCourseActivities(
        string json,
        long courseId,
        long clazzId,
        string courseName,
        string fid,
        long personId)
    {
        var results = new List<ChaoxingActivity>();
        var seen = new HashSet<long>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return results;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var dataObj)
                || dataObj.ValueKind != JsonValueKind.Object
                || !dataObj.TryGetProperty("activeList", out var activeList)
                || activeList.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var item in activeList.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var activeId = ReadLong(item, "id");
                if (activeId <= 0 || !seen.Add(activeId)) continue;

                var activeType = ReadLong(item, "activeType");
                var resolvedType = activeType > 0 ? activeType : ReadLong(item, "type");
                ChaoxingActivityKind kind;
                if (resolvedType == 35) kind = ChaoxingActivityKind.GroupTask;
                else if (resolvedType == 5) kind = ChaoxingActivityKind.TopicDiscuss;
                else continue;

                var rawTitle = (ReadText(item, "nameOne") ?? string.Empty).Trim();
                var title = DecodeHtml(string.IsNullOrEmpty(rawTitle) ? kind.ToDisplayLabel() : rawTitle).Trim();
                var rawRemaining = (ReadText(item, "nameFour") ?? string.Empty).Trim();
                var statusNum = ReadLong(item, "status");
                var startDate = ParseOptionalEpochDate(item, "startTime");
                var endDate = ParseOptionalEpochDate(item, "endTime");

                var (status, rawStatus) = statusNum == 2
                    ? (TodoStatus.Completed, $"{kind.ToDisplayLabel()} · 已结束")
                    : (TodoStatus.NotStarted, kind == ChaoxingActivityKind.GroupTask
                        ? "分组任务 · 未提交"
                        : "主题讨论 · 进行中");

                var fallbackUrl = kind == ChaoxingActivityKind.GroupTask
                    ? ChaoxingUrls.GroupTaskDetail(activeId, courseId, clazzId, fid)
                    : ChaoxingUrls.ActiveListPage(courseId, clazzId, personId);

                results.Add(new ChaoxingActivity(
                    ActiveId: activeId,
                    CourseId: courseId,
                    ClazzId: clazzId,
                    CourseName: courseName,
                    Kind: kind,
                    Title: title,
                    Status: status,
                    RawStatus: rawStatus,
                    StartDate: startDate,
                    EndDate: endDate,
                    Remaining: ParseRemaining(rawRemaining),
                    SourceUrl: fallbackUrl));
            }
        }

        return results;
    }

    /// <summary>解析分组任务详情（<c>getMyGroupInfo</c>）中的小组或个人真实提交状态。</summary>
    internal static (bool Submitted, bool IsMarked) ParseGroupTaskSubmissionStatus(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return (false, false);
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var dataObj)
                || dataObj.ValueKind != JsonValueKind.Object)
                return (false, false);

            var hasGroup = dataObj.TryGetProperty("taskGroupInfo", out var groupInfo)
                           && groupInfo.ValueKind == JsonValueKind.Object;
            var hasAttend = dataObj.TryGetProperty("pptUserAttend", out var userAttend)
                            && userAttend.ValueKind == JsonValueKind.Object;

            var groupSubmitted = hasGroup && (
                ReadLong(groupInfo, "submitStatus") > 0
                || ReadLong(groupInfo, "stusubnum") > 0
                || HasNonEmptyValue(groupInfo, "submitTime"));

            var userSubmitted = hasAttend && (
                ReadLong(userAttend, "status") > 0
                || HasNonEmptyValue(userAttend, "submittime"));

            var isMarked = hasGroup && (
                ReadLong(groupInfo, "ifMark") > 0
                || ReadLong(groupInfo, "ifMarkGroup") > 0);

            return (groupSubmitted || userSubmitted, isMarked);
        }
    }

    /// <summary>解析主题讨论详情（<c>getTopicDiscussInfo</c>）的跳转 URL，并补全空 <c>cpi=</c> 参数。</summary>
    internal static string? ParseTopicDiscussUrl(string json, long personId)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var dataObj)
                || dataObj.ValueKind != JsonValueKind.Object)
                return null;

            var rawUrl = (ReadText(dataObj, "topicV3Url") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(rawUrl)) return null;

            if (personId > 0)
            {
                if (rawUrl.Contains("cpi=&", StringComparison.Ordinal))
                    rawUrl = rawUrl.Replace("cpi=&", $"cpi={personId}&", StringComparison.Ordinal);
                else if (rawUrl.EndsWith("cpi=", StringComparison.Ordinal))
                    rawUrl += personId.ToString(CultureInfo.InvariantCulture);
            }

            return rawUrl;
        }
    }

    /// <summary>按 <c>&lt;div class="units"&gt;</c> 切出章单元（跳过第一个空片段）。</summary>
    private static IEnumerable<string> SplitUnits(string block)
    {
        var parts = Regex.Split(block, @"<div class=""units"">");
        for (var i = 1; i < parts.Length; i++) yield return parts[i];
    }

    private static long ReadLong(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var l) => l,
            JsonValueKind.String when long.TryParse(v.GetString()?.Trim(), out var s) => s,
            _ => 0,
        };
    }

    private static string? ReadText(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool HasNonEmptyValue(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(v.GetString()),
            JsonValueKind.Number => v.TryGetInt64(out var n) ? n > 0 : v.GetDouble() > 0,
            _ => true,
        };
    }

    private static DateTimeOffset? ParseOptionalEpochDate(JsonElement e, string name)
    {
        var value = ReadLong(e, name);
        if (value > 1_000_000_000_000L)
            return DateTimeOffset.FromUnixTimeMilliseconds(value);
        if (value > 1_000_000_000L)
            return DateTimeOffset.FromUnixTimeSeconds(value);
        return null;
    }

    internal static string DecodeHtml(string text) =>
        WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');

    [GeneratedRegex(@"<input type=""hidden"" value=""(\d+)"" class=""knowledgeJobCount""")]
    private static partial Regex JobCountRegex();

    [GeneratedRegex(@"<span class=""articlename""[^>]*title=""([^""]*)""")]
    private static partial Regex ArticleNameRegex();

    [GeneratedRegex(@"<span class=""chapterNumber"">\s*([^<]*?)\s*</span>")]
    private static partial Regex ChapterNumberRegex();

    [GeneratedRegex(@"<li[^>]*data=""(https://mooc1-api\.chaoxing\.com/mooc-ans/android/mtaskmsgspecial[^""]*)""[^>]*>")]
    private static partial Regex HomeworkLiRegex();

    [GeneratedRegex(@"aria-label=""作业名称(.+?)作业状态(.+?)所属课程(.+?)(?:剩余时间(.+?))?""")]
    private static partial Regex HomeworkAriaRegex();

    [GeneratedRegex(@"<li[^>]*data=""(/exam-ans/exam/phone/task-exam\?[^""]*)""[\s\S]{0,800}?aria-label='考试名称：(.+?);\s*考试状态：(.+?);\s*(?:剩余时间：(.+?))?\s*'")]
    private static partial Regex ExamBlockRegex();

    public async Task<IReadOnlyList<ChaoxingTask>> GetHomeworkAsync(CancellationToken ct = default)
    {
        var html = await GetAsync(HomeworkUrl, ct, referer: MoocApiReferer).ConfigureAwait(false);
        return ParseHomework(html);
    }

    internal static IReadOnlyList<ChaoxingTask> ParseHomework(string html)
    {
        // 每条 <li data="{深链}">，限定切片在当前 </li> 内（上限 2500 字符），避免跨条目误匹配。
        var items = new List<ChaoxingTask>();
        foreach (Match li in HomeworkLiRegex().Matches(html))
        {
            var url = DecodeHtml(li.Groups[1].Value);
            var taskRefId = GetQueryLong(url, "taskrefId");
            var courseId = GetQueryLong(url, "courseId");
            if (taskRefId <= 0) continue;

            var start = li.Index;
            var maxLen = Math.Min(html.Length - start, 2500);
            var endLi = html.IndexOf("</li>", start, maxLen, StringComparison.OrdinalIgnoreCase);
            var sliceLen = endLi >= 0 ? Math.Min(2500, (endLi - start) + "</li>".Length) : maxLen;
            var slice = html.Substring(start, sliceLen);

            var label = HomeworkAriaRegex().Match(slice);
            if (!label.Success) continue;

            items.Add(new ChaoxingTask(
                TaskRefId: taskRefId,
                CourseId: courseId,
                Title: DecodeHtml(label.Groups[1].Value).Trim(),
                CourseName: DecodeHtml(label.Groups[3].Value).Trim().Trim('《', '》'),
                Status: DecodeHtml(label.Groups[2].Value).Trim(),
                Remaining: ParseRemaining(label.Groups[4].Success ? DecodeHtml(label.Groups[4].Value) : null),
                SourceUrl: url,
                IsExam: false));
        }
        return items;
    }

    public async Task<IReadOnlyList<ChaoxingTask>> GetExamsAsync(CancellationToken ct = default)
    {
        var html = await GetAsync(ExamUrl, ct, referer: MoocApiReferer).ConfigureAwait(false);
        return ParseExams(html);
    }

    internal static IReadOnlyList<ChaoxingTask> ParseExams(string html)
    {
        var items = new List<ChaoxingTask>();
        foreach (Match block in ExamBlockRegex().Matches(html))
        {
            var path = DecodeHtml(block.Groups[1].Value);
            var taskRefId = GetQueryLong(path, "taskrefId");
            var courseId = GetQueryLong(path, "courseId");
            if (taskRefId <= 0) continue;

            var title = DecodeHtml(block.Groups[2].Value).Trim();
            items.Add(new ChaoxingTask(
                TaskRefId: taskRefId,
                CourseId: courseId,
                Title: title,
                CourseName: title, // 页面没有单独课程字段，后续由通知中心或课程列表按 CourseId 反哺真实课程名
                Status: DecodeHtml(block.Groups[3].Value).Trim(),
                Remaining: ParseRemaining(block.Groups[4].Success ? DecodeHtml(block.Groups[4].Value) : null),
                SourceUrl: "https://mooc1-api.chaoxing.com" + path,
                IsExam: true));
        }
        return items;
    }

    /// <summary>「剩余X天X小时X分钟」→ TimeSpan；解析不出返回 null（页面没给期限）。</summary>
    private static TimeSpan? ParseRemaining(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // 注意不能用一个全可选的组合正则：它会在位置 0 匹配到空串。
        var days = MatchInt(text, @"(\d+)天");
        var hours = MatchInt(text, @"(\d+)小时");
        var minutes = MatchInt(text, @"(\d+)分钟");
        if (days == 0 && hours == 0 && minutes == 0) return null;
        return new TimeSpan(days, hours, minutes, 0);
    }

    private static int MatchInt(string text, string pattern)
    {
        var m = Regex.Match(text, pattern);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static long GetQueryLong(string url, string key)
    {
        var m = Regex.Match(url, $@"[?&]{key}=(\d+)");
        return m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private async Task<string> GetAsync(string url, CancellationToken ct,
        string referer = MoocApiReferer)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        req.Headers.TryAddWithoutValidation("User-Agent", DesktopUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", referer);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChaoxingApiException("学习通接口请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw new ChaoxingApiException($"学习通网络请求失败：{ex.Message}");
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // 会话失效时超星把列表页重定向回登录页（HTTP 200），同时检查最终 URL 与正文。
            var finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri;
            if ((!string.IsNullOrEmpty(finalUrl) && finalUrl.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase))
                || text.Contains("<title>登录</title>", StringComparison.Ordinal)
                || text.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase))
                throw new ChaoxingAuthExpiredException("学习通登录态已失效");

            if (!resp.IsSuccessStatusCode)
                throw new ChaoxingApiException($"接口返回 {(int)resp.StatusCode}");

            return text;
        }
    }

    private async Task<string> PostFormAsync(
        string url,
        IReadOnlyDictionary<string, string> form,
        CancellationToken ct,
        string referer = MoocApiReferer)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        req.Headers.TryAddWithoutValidation("User-Agent", DesktopUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", referer);
        req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ChaoxingApiException("学习通接口请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw new ChaoxingApiException($"学习通网络请求失败：{ex.Message}");
        }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri;
            if ((!string.IsNullOrEmpty(finalUrl) && finalUrl.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase))
                || text.Contains("<title>登录</title>", StringComparison.Ordinal)
                || text.Contains("passport2.chaoxing.com/login", StringComparison.OrdinalIgnoreCase))
                throw new ChaoxingAuthExpiredException("学习通登录态已失效");

            if (!resp.IsSuccessStatusCode)
                throw new ChaoxingApiException($"接口返回 {(int)resp.StatusCode}");

            return text;
        }
    }

    public void Dispose() => _http.Dispose();
}

public sealed class ChaoxingApiException(string message) : Exception(message);
