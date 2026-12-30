using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 长江雨课堂内部接口客户端。
/// <para>
/// 全部端点均为实测：域名 <c>changjiang.yuketang.cn</c>，认证仅需 sessionid cookie
/// （POST 另需 X-CSRFToken 头）。这些不是公开契约接口，雨课堂前端改版可能导致失效，
/// 因此每个调用都做了容错：字段缺失只跳过，不抛异常。
/// </para>
/// </summary>
public interface IYktApi : IDisposable
{
    YktSession Session { get; }

    /// <summary>服务端通过 <c>Set-Cookie</c> 刷新了 sessionid / csrftoken / 过期时间时触发。</summary>
    event Action<YktSession>? SessionRefreshed;

    /// <summary>校验登录态。失效时抛 <see cref="YktAuthExpiredException"/>。</summary>
    Task<IReadOnlyList<YktCourse>> GetCoursesAsync(CancellationToken ct = default);

    /// <summary>
    /// 已归档的班级。归档后不再出现在 courses/list，但内容接口（学习日志等）仍可用。
    /// 归档列表读取失败不应阻断主流程，实现方按异常透出、由调用方决定是否降级。
    /// </summary>
    Task<IReadOnlyList<YktCourse>> GetArchivedCoursesAsync(CancellationToken ct = default);

    Task<IReadOnlyList<YktActivity>> GetLearnLogsAsync(long classroomId, CancellationToken ct = default);

    /// <summary>按指定高校 id 拉取学习日志（用于跨校/选修课程覆盖默认 <see cref="YktSession.UniversityId"/>）。</summary>
    Task<IReadOnlyList<YktActivity>> GetLearnLogsAsync(long classroomId, int? universityId, CancellationToken ct = default)
        => GetLearnLogsAsync(classroomId, ct);

    /// <summary>拉取完成进度。返回 leafId -> 进度 的字典。</summary>
    Task<IReadOnlyDictionary<string, YktLeafProgress>> GetProgressAsync(long classroomId, CancellationToken ct = default);

    /// <summary>按指定高校 id 拉取完成进度。</summary>
    Task<IReadOnlyDictionary<string, YktLeafProgress>> GetProgressAsync(long classroomId, int? universityId, CancellationToken ct = default)
        => GetProgressAsync(classroomId, ct);

    Task<YktLeafDetail?> GetLeafDetailAsync(long classroomId, long leafId, CancellationToken ct = default);

    /// <summary>章节树，用于给试卷类作业补截止时间。</summary>
    Task<IReadOnlyList<YktChapter>> GetChaptersAsync(long classroomId, CancellationToken ct = default);

    /// <summary>按指定高校 id 拉取章节树。</summary>
    Task<IReadOnlyList<YktChapter>> GetChaptersAsync(long classroomId, int? universityId, CancellationToken ct = default)
        => GetChaptersAsync(classroomId, ct);

    /// <summary>未读总数。</summary>
    Task<int> GetUnreadCountAsync(CancellationToken ct = default);

    /// <summary>
    /// 当前登录用户的信息（姓名、学号、学校、头像）。
    /// 这是可选的展示信息，失败不应影响同步，因此失败时返回 null。
    /// </summary>
    Task<YktUserProfile?> GetUserProfileAsync(CancellationToken ct = default);

    /// <summary>
    /// 全部标记为已读。这是雨课堂唯一可反写的已读接口——实测前端对单条消息只改本地
    /// Vue 状态（<c>this.$set(t,"is_read",!0)</c>），并没有单条已读的服务端调用。
    /// <para>
    /// 失败时**抛异常**（<see cref="YktAuthExpiredException"/> 表示要重新登录），
    /// 而不是返回 false——这个端点的响应格式从未被验证过，失败原因是唯一线索，
    /// 必须原样交给调用方展示。
    /// </para>
    /// </summary>
    Task<bool> MarkAllReadAsync(CancellationToken ct = default);

    /// <summary>获取某门课程的历史课堂（type=14）与独立课件卡片（type=2）列表。</summary>
    Task<IReadOnlyList<YktPptLessonItem>> GetPptLessonsAsync(YktCourse course, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YktPptLessonItem>>([]);

    /// <summary>获取单节历史课堂（或课件卡片）内的全部 PPT 及其幻灯片列表。</summary>
    Task<IReadOnlyList<YktPresentation>> GetLessonPresentationsAsync(YktPptLessonItem lesson, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<YktPresentation>>([]);

    /// <summary>下载幻灯片图片字节（用于预览或合成 PDF / 批量存图）。</summary>
    Task<byte[]> DownloadMediaBytesAsync(string imageUrl, CancellationToken ct = default)
        => Task.FromResult(Array.Empty<byte>());

    /// <summary>
    /// 拉取单条雨课堂公告的完整详情（正文、配图与文件附件列表）。
    /// 优先新版 <c>/v/discussion/v2/topic/{noticeId}/</c>，失败时兜底旧版 <c>/v2/api/web/link/notice</c>。
    /// </summary>
    Task<YktAnnouncementDetail?> GetAnnouncementDetailAsync(long classroomId, long noticeId, CancellationToken ct = default)
        => Task.FromResult<YktAnnouncementDetail?>(null);

    /// <summary>下载雨课堂公告附件字节，并返回服务端建议文件名（如 Content-Disposition）。</summary>
    Task<(byte[] Bytes, string? SuggestedFileName)> DownloadAttachmentAsync(
        string url, string? fileName = null, CancellationToken ct = default)
        => Task.FromResult<(byte[], string?)>((Array.Empty<byte>(), fileName));
}

/// <summary>单条雨课堂公告的完整正文与附件列表。</summary>
public sealed record YktAnnouncementDetail(
    string? Text,
    string? PublisherName,
    IReadOnlyList<TodoAttachment> Attachments,
    bool IsLegacy = false);

/// <inheritdoc />
public sealed class YktApiClient : IYktApi, IDisposable
{
    private string BaseUrl => YktUrls.NormalizeBaseUrl(Session.BaseUrl);
    private const string Xtbz = "ykt";

    /// <summary>实测节流：单账号串行 + 延迟，避免触发风控。</summary>
    private const int ThrottleMs = 200;

    /// <summary>
    /// 空 JSON 对象（<c>{}</c>）元素，用于「本次没有数据」的降级返回。
    /// <para>
    /// <b>不能返回 <c>default(JsonElement)</c></b>：它的 ValueKind 是 Undefined，
    /// 任何 <c>TryGetProperty</c> / <c>Deserialize</c> 都会抛
    /// <c>InvalidOperationException</c>（.NET 实测），而各消费方只 catch
    /// <c>YktApiException</c> 系列 → 异常直接冒到 SyncService 之外，整次三源同步失败。
    /// 返回空对象则让消费方自然得到「空列表 / 空值」。
    /// </para>
    /// </summary>
    private static readonly JsonElement EmptyObject = CreateEmptyObject();

    private static JsonElement CreateEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private YktSession _session;

    public YktApiClient(YktSession session, HttpClient? http = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _ownsHttp = http is null;
        // 用托管的 SocketsHttpHandler 而不是平台原生 handler：Android 上 HttpClientHandler
        // 走 Java HttpURLConnection，雨课堂的 /api/v3 与 /v/ 端点（Envoy 网关）对它一律
        // 返回 UNAUTHENTICATED/web_redirect，v2 系却正常；托管栈与桌面行为一致，没有这个问题。
        // 显式关闭 UseCookies：Cookie 由本类手工从 Session 拼装并解析 Set-Cookie 写回，
        // 避免底层 CookieContainer 与手工 Cookie 头双重叠加。
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            Timeout = TimeSpan.FromSeconds(45),
        };
    }

    public YktSession Session => Volatile.Read(ref _session);

    public event Action<YktSession>? SessionRefreshed;

    public async Task<IReadOnlyList<YktCourse>> GetCoursesAsync(CancellationToken ct = default)
    {
        var data = await GetDataAsync("/v2/api/web/courses/list?identity=2", ct).ConfigureAwait(false);
        var list = data.TryGetProperty("list", out var l) && l.ValueKind == JsonValueKind.Array
            ? l.Deserialize(AppJsonContext.Default.ListYktCourse)
            : null;
        var courses = list ?? [];
        TryAdoptUniversityId(courses);
        return courses;
    }

    public async Task<IReadOnlyList<YktCourse>> GetArchivedCoursesAsync(CancellationToken ct = default)
    {
        var data = await GetDataAsync("/v2/api/web/classroom_archive", ct).ConfigureAwait(false);
        var list = data.TryGetProperty("classrooms", out var c) && c.ValueKind == JsonValueKind.Array
            ? c.Deserialize(AppJsonContext.Default.ListYktArchivedClassroom)
            : null;
        var courses = list?.Select(a => a.ToCourse()).ToList() ?? [];
        TryAdoptUniversityId(courses);
        return courses;
    }

    public Task<IReadOnlyList<YktActivity>> GetLearnLogsAsync(long classroomId, CancellationToken ct = default)
        => GetLearnLogsAsync(classroomId, null, ct);

    public async Task<IReadOnlyList<YktActivity>> GetLearnLogsAsync(
        long classroomId, int? universityId, CancellationToken ct = default)
    {
        var uvId = ResolveUniversityId(universityId);
        // 注意：这里的 offset 语义是「每页条数」，不是偏移量（实测）。
        var url = $"/v2/api/web/logs/learn/{classroomId}" +
                  $"?actype=-1&page=0&offset=500&sort=-1&term=latest&uv_id={uvId}";
        var data = await GetDataAsync(url, ct).ConfigureAwait(false);
        var acts = data.TryGetProperty("activities", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.Deserialize(AppJsonContext.Default.ListYktActivity)
            : null;
        return acts ?? [];
    }

    public Task<IReadOnlyDictionary<string, YktLeafProgress>> GetProgressAsync(
        long classroomId, CancellationToken ct = default)
        => GetProgressAsync(classroomId, null, ct);

    public async Task<IReadOnlyDictionary<string, YktLeafProgress>> GetProgressAsync(
        long classroomId, int? universityId, CancellationToken ct = default)
    {
        var uvId = ResolveUniversityId(universityId);
        // /course/schedule 返回同样数据但要会话级 sign 参数，外部脚本拿不到，
        // 所以改用 pub_new_pro：POST + X-CSRFToken，无需 sign。
        var url = $"/mooc-api/v1/lms/learn/course/pub_new_pro" +
                  $"?cid={classroomId}&term=latest&uv_id={uvId}&classroom_id={classroomId}";
        var body = new YktProgressRequest
        {
            ClassroomId = classroomId,
            Cid = classroomId,
            UniversityId = uvId,
        };

        var data = await PostDataAsync(url, body, AppJsonContext.Default.YktProgressRequest, ct).ConfigureAwait(false);
        var payload = data.Deserialize(AppJsonContext.Default.YktProgressData);
        return payload?.LeafSchedules ?? new Dictionary<string, YktLeafProgress>();
    }

    public async Task<YktLeafDetail?> GetLeafDetailAsync(long classroomId, long leafId, CancellationToken ct = default)
    {
        var url = $"/mooc-api/v1/lms/learn/leaf_info/{classroomId}/{leafId}/";
        try
        {
            // 该端点在缺少 classroom-id 请求头时会返回「Objects does not exist.」，必须带上。
            var data = await GetDataAsync(url, ct, new Dictionary<string, string>
            {
                ["classroom-id"] = classroomId.ToString(),
            }).ConfigureAwait(false);

            return data.Deserialize(AppJsonContext.Default.YktLeafDetail);
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<YktChapter>> GetChaptersAsync(long classroomId, CancellationToken ct = default)
        => GetChaptersAsync(classroomId, null, ct);

    public async Task<IReadOnlyList<YktChapter>> GetChaptersAsync(
        long classroomId, int? universityId, CancellationToken ct = default)
    {
        var uvId = ResolveUniversityId(universityId);
        var url = $"/mooc-api/v1/lms/learn/course/chapter" +
                  $"?cid={classroomId}&term=latest&uv_id={uvId}&classroom_id={classroomId}";
        try
        {
            var data = await GetDataAsync(url, ct).ConfigureAwait(false);
            var chapters = data.TryGetProperty("course_chapter", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.Deserialize(AppJsonContext.Default.ListYktChapter)
                : null;
            return chapters ?? [];
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException)
        {
            return [];
        }
    }

    public async Task<int> GetUnreadCountAsync(CancellationToken ct = default)
    {
        var url = "/smart_education/notification/message_assistant/user_summary/" +
                  $"?term=latest&uv_id={Session.UniversityId}";
        var data = await GetDataAsync(url, ct).ConfigureAwait(false);
        return ReadInt(data, "total_unread") ?? 0;
    }

    /// <summary>
    /// 全部标记为已读。返回 true 表示雨课堂接受了请求。
    /// <para>
    /// <b>失败会抛异常而不是返回 false</b>：这个端点的响应格式从未被真正验证过
    /// （见 docs/ykt-api.md「POST 的具体响应未验证」），所以失败原因是排查的唯一线索，
    /// 必须原样透出给调用方展示，不能在传输层就吞掉——
    /// 原先 <c>catch (YktApiException) { return false; }</c> 让界面只能笼统地说
    /// 「可能登录态失效，或接口有变动」，既误导用户也让问题无从定位。
    /// </para>
    /// </summary>
    public async Task<bool> MarkAllReadAsync(CancellationToken ct = default)
    {
        var url = "/smart_education/notification/message_assistant/user_read_all/" +
                  $"?term=latest&uv_id={Session.UniversityId}";
        await PostDataAsync(
            url,
            new YktMarkAllReadRequest { UniversityId = Session.UniversityId },
            AppJsonContext.Default.YktMarkAllReadRequest,
            ct).ConfigureAwait(false);
        return true;
    }

    public async Task<YktUserProfile?> GetUserProfileAsync(CancellationToken ct = default)
    {
        try
        {
            // 主用 v 系端点：/api/v3/* 在 API 网关（Envoy）后面，
            // 实测 Android 原生 HTTP 栈打过去一律 UNAUTHENTICATED（v2/v 系正常），原因未明。
            var data = await GetDataAsync("/v/course_meta/user_info", ct).ConfigureAwait(false);
            if (data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("user_profile", out var up)
                && up.ValueKind == JsonValueKind.Object)
            {
                var p = up.Deserialize(AppJsonContext.Default.YktUserProfile);
                if (p?.UniversityId is { } uv && uv > 0) TryAdoptUniversityId(uv);
                if (!string.IsNullOrWhiteSpace(p?.DisplayName)) return p;
            }

            // 兜底：老的 v3 端点（桌面端一直可用）。
            var legacy = await GetDataAsync("/api/v3/user/basic-info", ct).ConfigureAwait(false);
            if (legacy.ValueKind != JsonValueKind.Object) return null;

            var profile = legacy.Deserialize(AppJsonContext.Default.YktUserProfile);
            if (profile?.UniversityId is { } legacyUv && legacyUv > 0) TryAdoptUniversityId(legacyUv);
            return string.IsNullOrWhiteSpace(profile?.DisplayName) ? null : profile;
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (Exception ex) when (ex is YktApiException or System.Text.Json.JsonException)
        {
            // 纯展示信息，拿不到就退回「已登录」文案。
            return null;
        }
    }

    public async Task<IReadOnlyList<YktPptLessonItem>> GetPptLessonsAsync(
        YktCourse course, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(course);
        var uvId = ResolveUniversityId(course.EffectiveUniversityId > 0 ? course.EffectiveUniversityId : null);
        var url = $"/v2/api/web/logs/learn/{course.ClassroomId}" +
                  $"?actype=-1&page=0&offset=500&sort=-1&term=latest&uv_id={uvId}";
        var headers = new Dictionary<string, string>
        {
            ["classroom-id"] = course.ClassroomId.ToString(),
            ["university-id"] = uvId.ToString(),
            ["uv-id"] = uvId.ToString(),
            ["Referer"] = $"{BaseUrl}/v2/web/studentLog/{course.ClassroomId}",
        };

        var data = await GetDataAsync(url, ct, headers).ConfigureAwait(false);
        var acts = data.TryGetProperty("activities", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.Deserialize(AppJsonContext.Default.ListYktActivity)
            : null;
        var courseName = !string.IsNullOrWhiteSpace(course.Course?.Name)
            ? course.Course!.Name
            : course.Name;
        return YktPptParser.ExtractLessonsFromActivities(acts ?? [], course.ClassroomId, uvId, courseName);
    }

    public async Task<IReadOnlyList<YktPresentation>> GetLessonPresentationsAsync(
        YktPptLessonItem lesson, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lesson);
        var uvId = ResolveUniversityId(lesson.UniversityId > 0 ? lesson.UniversityId : null);

        // 1) 独立课件卡片（type=2）：直接查 cards/detlist。
        if (lesson.IsCoursewareCard)
        {
            var cardHeaders = BuildLessonHeaders(
                lesson.ClassroomId,
                uvId,
                $"{BaseUrl}/v2/web/studentLog/{lesson.ClassroomId}");
            var cardUrl = $"/v2/api/web/cards/detlist/{Uri.EscapeDataString(lesson.LessonId)}" +
                          $"?classroom_id={lesson.ClassroomId}&uv_id={uvId}";
            var cardData = await GetDataAsync(cardUrl, ct, cardHeaders).ConfigureAwait(false);
            var cardSlides = YktPptParser.ParsePresentationSlides(cardData);
            if (cardSlides.Count == 0) return [];
            return
            [
                new YktPresentation
                {
                    PresentationId = lesson.LessonId,
                    Title = lesson.Title,
                    Slides = cardSlides,
                    SourceNote = "来自雨课堂课件卡片（完整页）",
                },
            ];
        }

        // 2) 历史课堂（type=14）：优先走新版完整接口（含未在课上放映的页）。
        var v3Referer = YktUrls.LessonReplay(lesson.ClassroomId, lesson.LessonId, lesson.ActivityId, BaseUrl);
        var v3Headers = BuildLessonHeaders(lesson.ClassroomId, uvId, v3Referer);

        IReadOnlyList<(string Id, string Title)> presentations = [];
        try
        {
            var summaryUrl = $"/api/v3/lesson-summary/student?lesson_id={Uri.EscapeDataString(lesson.LessonId)}";
            var summaryData = await GetDataAsync(summaryUrl, ct, v3Headers).ConfigureAwait(false);
            presentations = YktPptParser.ParseLessonSummaryPresentations(summaryData);
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException)
        {
            // 新版接口 404 或旧课堂无多 PPT 概览 → 走下面的 review 兜底。
            presentations = [];
        }

        if (presentations.Count > 0)
        {
            var results = new List<YktPresentation>(presentations.Count);
            foreach (var (pid, pTitle) in presentations)
            {
                var pUrl = $"/api/v3/lesson-summary/student/presentation" +
                           $"?presentation_id={Uri.EscapeDataString(pid)}&lesson_id={Uri.EscapeDataString(lesson.LessonId)}";
                try
                {
                    var pData = await GetDataAsync(pUrl, ct, v3Headers).ConfigureAwait(false);
                    var slides = YktPptParser.ParsePresentationSlides(pData);
                    if (slides.Count == 0) continue;

                    results.Add(new YktPresentation
                    {
                        PresentationId = pid,
                        Title = string.IsNullOrWhiteSpace(pTitle) ? lesson.Title : pTitle,
                        Slides = slides,
                        SourceNote = "已获取完整课件（含未在课堂放映页）",
                    });
                }
                catch (YktAuthExpiredException)
                {
                    throw;
                }
                catch (YktApiException)
                {
                    // 单份 presentation 拉取失败时继续尝试同课其余 PPT。
                }
            }

            if (results.Count > 0) return results;
        }

        // 3) 旧版回退：课堂回顾时间线（通常仅含课上放映过的幻灯片）。
        var frontTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var reviewReferer = $"{BaseUrl}/m/v2/lesson/student/{Uri.EscapeDataString(lesson.LessonId)}/overview";
        var reviewHeaders = BuildLessonHeaders(lesson.ClassroomId, uvId, reviewReferer);

        var reviewUrl = $"/api/v3/classroom-report/student/review?lesson_id={Uri.EscapeDataString(lesson.LessonId)}&front_time={frontTime}";
        var reviewData = await GetDataAsync(reviewUrl, ct, reviewHeaders).ConfigureAwait(false);
        var reviewSlides = YktPptParser.ParseReviewTimelineSlides(reviewData);
        if (reviewSlides.Count == 0) return [];

        int? expectedTotal = null;
        try
        {
            var detailUrl = $"/api/v3/classroom-report/student/detail?lesson_id={Uri.EscapeDataString(lesson.LessonId)}&front_time={frontTime}";
            var detailData = await GetDataAsync(detailUrl, ct, reviewHeaders).ConfigureAwait(false);
            expectedTotal = YktPptParser.ParseDetailExpectedSlideCount(detailData);
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException)
        {
            // detail 仅用于对比预期总页数，失败不影响已拿到的幻灯片。
        }

        var partialNote = expectedTotal is { } exp && reviewSlides.Count < exp
            ? $"已通过课堂回顾模式提取 {reviewSlides.Count} / {exp} 页（仅含课堂放映过的页面）"
            : $"已通过课堂回顾模式提取 {reviewSlides.Count} 页";

        return
        [
            new YktPresentation
            {
                PresentationId = lesson.LessonId,
                Title = lesson.Title,
                Slides = reviewSlides,
                IsPartialFallback = true,
                ExpectedTotalSlides = expectedTotal,
                SourceNote = partialNote,
            },
        ];
    }

    public async Task<byte[]> DownloadMediaBytesAsync(string imageUrl, CancellationToken ct = default)
    {
        var normalized = YktPptParser.NormalizeImageUrl(imageUrl);
        if (string.IsNullOrEmpty(normalized))
            throw new YktApiException("幻灯片图片地址无效");

        using var req = new HttpRequestMessage(HttpMethod.Get, normalized);
        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");

        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && YktUrls.IsYuketangHost(uri.Host))
            req.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/");

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new YktApiException("图片下载超时");
        }
        catch (HttpRequestException ex)
        {
            throw new YktApiException($"图片下载失败：{ex.Message}", inner: ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new YktApiException($"图片下载失败（HTTP {(int)resp.StatusCode}）", (int)resp.StatusCode);

            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<YktAnnouncementDetail?> GetAnnouncementDetailAsync(
        long classroomId, long noticeId, CancellationToken ct = default)
    {
        if (classroomId <= 0 || noticeId <= 0) return null;

        var referer = YktUrls.Notice(classroomId, noticeId, BaseUrl);
        var headers = new Dictionary<string, string>
        {
            ["classroom-id"] = classroomId.ToString(),
            ["Referer"] = referer,
        };

        // 1) 新版公告（type=9）：/v/discussion/v2/topic/{noticeId}/?classroom_id={classroomId}
        try
        {
            var url = $"/v/discussion/v2/topic/{noticeId}/?classroom_id={classroomId}";
            var data = await GetDataAsync(url, ct, headers).ConfigureAwait(false);
            var parsed = ParseAnnouncementDetailTopic(data);
            if (parsed is not null) return parsed;
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException)
        {
            // 部分历史公告为旧版 type=6，自动回落旧版端点。
        }

        // 2) 旧版公告（type=6 兜底）：/v2/api/web/link/notice?classroom_id=...&notice_id=...&is_teacher=0
        try
        {
            var legacyUrl = $"/v2/api/web/link/notice?classroom_id={classroomId}&notice_id={noticeId}&is_teacher=0";
            var legacyData = await GetDataAsync(legacyUrl, ct, headers).ConfigureAwait(false);
            return ParseAnnouncementDetailLegacy(legacyData);
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException)
        {
            return null;
        }
    }

    internal static YktAnnouncementDetail? ParseAnnouncementDetailTopic(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;

        // 兼容 SendAsync 解壳一层 data 后仍存在 data.topic 或直接 topic 的两种嵌套形态。
        JsonElement topic;
        if (data.TryGetProperty("topic", out var directTopic) && directTopic.ValueKind == JsonValueKind.Object)
        {
            topic = directTopic;
        }
        else if (data.TryGetProperty("data", out var innerData)
                 && innerData.ValueKind == JsonValueKind.Object
                 && innerData.TryGetProperty("topic", out var nestedTopic)
                 && nestedTopic.ValueKind == JsonValueKind.Object)
        {
            topic = nestedTopic;
        }
        else
        {
            return null;
        }

        var publisher = ReadString(topic, "publisher_name");
        if (string.IsNullOrWhiteSpace(publisher)
            && topic.TryGetProperty("user_info", out var userInfo)
            && userInfo.ValueKind == JsonValueKind.Object)
        {
            publisher = ReadString(userInfo, "name");
        }

        string? text = null;
        var attachments = new List<TodoAttachment>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (topic.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object)
        {
            text = CleanAnnouncementHtmlText(ReadString(content, "text"));

            if (content.TryGetProperty("accessory_list", out var accessories)
                && accessories.ValueKind == JsonValueKind.Array)
            {
                foreach (var acc in accessories.EnumerateArray())
                    TryCollectYktAttachment(acc, isImage: false, attachments, seenUrls);
            }

            if (content.TryGetProperty("upload_images", out var images)
                && images.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in images.EnumerateArray())
                    TryCollectYktImage(img, attachments, seenUrls);
            }
        }
        else if (topic.TryGetProperty("content", out var contentStr) && contentStr.ValueKind == JsonValueKind.String)
        {
            text = CleanAnnouncementHtmlText(contentStr.GetString());
        }

        return new YktAnnouncementDetail(
            Text: string.IsNullOrWhiteSpace(text) ? null : text,
            PublisherName: string.IsNullOrWhiteSpace(publisher) ? null : publisher.Trim(),
            Attachments: attachments,
            IsLegacy: false);
    }

    internal static YktAnnouncementDetail? ParseAnnouncementDetailLegacy(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return null;

        var hasContent = data.TryGetProperty("content", out _)
                         || data.TryGetProperty("attachment", out _)
                         || data.TryGetProperty("title", out _);
        if (!hasContent) return null;

        var text = CleanAnnouncementHtmlText(ReadString(data, "content"));
        string? publisher = null;
        if (data.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            publisher = ReadString(user, "name");

        var attachments = new List<TodoAttachment>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (data.TryGetProperty("attachment", out var att))
        {
            if (att.ValueKind == JsonValueKind.Object
                && att.TryGetProperty("filelist", out var fileList)
                && fileList.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in fileList.EnumerateArray())
                    TryCollectYktAttachment(f, isImage: false, attachments, seenUrls);
            }
            else if (att.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in att.EnumerateArray())
                    TryCollectYktAttachment(f, isImage: false, attachments, seenUrls);
            }
        }

        if (data.TryGetProperty("pics", out var pics))
        {
            if (pics.ValueKind == JsonValueKind.Object
                && pics.TryGetProperty("pics", out var picArr)
                && picArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in picArr.EnumerateArray())
                    TryCollectYktImage(p, attachments, seenUrls);
            }
            else if (pics.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pics.EnumerateArray())
                    TryCollectYktImage(p, attachments, seenUrls);
            }
        }

        return new YktAnnouncementDetail(
            Text: string.IsNullOrWhiteSpace(text) ? null : text,
            PublisherName: string.IsNullOrWhiteSpace(publisher) ? null : publisher.Trim(),
            Attachments: attachments,
            IsLegacy: true);
    }

    private static void TryCollectYktAttachment(
        JsonElement item,
        bool isImage,
        List<TodoAttachment> target,
        HashSet<string> seenUrls)
    {
        if (item.ValueKind != JsonValueKind.Object) return;

        var rawUrl = ReadString(item, "file_url")
                     ?? ReadString(item, "fileUrl")
                     ?? ReadString(item, "url")
                     ?? ReadString(item, "download_url");
        var normalizedUrl = NormalizeYktAttachmentUrl(rawUrl);
        if (string.IsNullOrWhiteSpace(normalizedUrl) || !PlatformUrlValidator.TryGetSafeWebUri(normalizedUrl, out var safeUri))
            return;

        var url = safeUri.AbsoluteUri;
        if (!seenUrls.Add(url)) return;

        var rawName = ReadString(item, "file_name")
                      ?? ReadString(item, "fileName")
                      ?? ReadString(item, "name");
        var name = string.IsNullOrWhiteSpace(rawName)
            ? GuessYktFileName(url, isImage, target.Count + 1)
            : WebUtility.HtmlDecode(rawName).Trim();

        long? sizeBytes = null;
        string? sizeText = null;
        foreach (var sizeKey in new[] { "file_size", "fileSize", "size" })
        {
            if (!item.TryGetProperty(sizeKey, out var sv)) continue;
            if (sv.ValueKind == JsonValueKind.Number && sv.TryGetInt64(out var n) && n > 0)
            {
                sizeBytes = n;
                break;
            }
            if (sv.ValueKind == JsonValueKind.String)
            {
                var st = sv.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(st)) continue;
                if (long.TryParse(st, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                {
                    sizeBytes = parsed;
                    break;
                }
                sizeText = st;
                break;
            }
        }

        var ext = ExtractYktExt(name);
        var resolvedImage = isImage || ext is "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp";

        target.Add(new TodoAttachment
        {
            Name = name,
            Url = url,
            SizeBytes = sizeBytes,
            SizeText = sizeText,
            FileExt = string.IsNullOrEmpty(ext) ? null : ext,
            IsImage = resolvedImage,
        });
    }

    private static void TryCollectYktImage(
        JsonElement item,
        List<TodoAttachment> target,
        HashSet<string> seenUrls)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeYktAttachmentUrl(item.GetString());
            if (string.IsNullOrWhiteSpace(normalized) || !PlatformUrlValidator.TryGetSafeWebUri(normalized, out var safeUri))
                return;
            var url = safeUri.AbsoluteUri;
            if (!seenUrls.Add(url)) return;

            var name = GuessYktFileName(url, isImage: true, target.Count + 1);
            var ext = ExtractYktExt(name);
            target.Add(new TodoAttachment
            {
                Name = name,
                Url = url,
                FileExt = string.IsNullOrEmpty(ext) ? "png" : ext,
                IsImage = true,
            });
            return;
        }

        if (item.ValueKind == JsonValueKind.Object)
        {
            var rawUrl = ReadString(item, "pic")
                         ?? ReadString(item, "url")
                         ?? ReadString(item, "file_url")
                         ?? ReadString(item, "src")
                         ?? ReadString(item, "thumb");
            var normalized = NormalizeYktAttachmentUrl(rawUrl);
            if (string.IsNullOrWhiteSpace(normalized) || !PlatformUrlValidator.TryGetSafeWebUri(normalized, out var safeUri))
                return;
            var url = safeUri.AbsoluteUri;
            if (!seenUrls.Add(url)) return;

            var rawName = ReadString(item, "name") ?? ReadString(item, "file_name");
            var name = string.IsNullOrWhiteSpace(rawName)
                ? GuessYktFileName(url, isImage: true, target.Count + 1)
                : rawName.Trim();
            var ext = ExtractYktExt(name);
            target.Add(new TodoAttachment
            {
                Name = name,
                Url = url,
                FileExt = string.IsNullOrEmpty(ext) ? "png" : ext,
                IsImage = true,
            });
        }
    }

    private static string? NormalizeYktAttachmentUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var u = rawUrl.Trim().Replace("#", "%23", StringComparison.Ordinal);
        if (u.StartsWith("//", StringComparison.Ordinal))
            u = "https:" + u;
        else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            u = "https://" + u[7..];
        return u;
    }

    private static string GuessYktFileName(string url, bool isImage, int index)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var seg = uri.Segments.LastOrDefault()?.Trim('/');
            if (!string.IsNullOrWhiteSpace(seg))
            {
                var decoded = Uri.UnescapeDataString(seg);
                if (decoded.Contains('.', StringComparison.Ordinal) && decoded.Length <= 120)
                    return decoded;
            }
        }
        return isImage ? $"公告图片_{index}.png" : $"公告附件_{index}";
    }

    private static string ExtractYktExt(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        if (dot <= 0 || dot >= fileName.Length - 1) return string.Empty;
        var ext = fileName[(dot + 1)..].Trim().ToLowerInvariant();
        return ext.Length is >= 1 and <= 8 && ext.All(char.IsLetterOrDigit) ? ext : string.Empty;
    }

    internal static string? CleanAnnouncementHtmlText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        // 常见富文本块级标签转换为换行，避免剥标签后文字粘连。
        s = System.Text.RegularExpressions.Regex.Replace(s, @"<br\s*/?>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"</(?:p|div|li|tr|h[1-6])>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"<[^>]+>", string.Empty);
        s = WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private const long MaxAttachmentBytes = 80L * 1024 * 1024;

    public async Task<(byte[] Bytes, string? SuggestedFileName)> DownloadAttachmentAsync(
        string url, string? fileName = null, CancellationToken ct = default)
    {
        var normalized = NormalizeYktAttachmentUrl(url);
        if (string.IsNullOrWhiteSpace(normalized) || !PlatformUrlValidator.TryGetSafeWebUri(normalized, out var uri))
            throw new YktApiException("附件下载地址无效");

        // 与雨课堂前端 getDownloadURL filter 保持一致：无 query 的 CDN 直链可附加 ?attname= 获取原始文件名。
        var requestUri = uri;
        if (!string.IsNullOrWhiteSpace(fileName)
            && string.IsNullOrEmpty(uri.Query)
            && (uri.Host.EndsWith("yuketang.cn", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("xuetangx.com", StringComparison.OrdinalIgnoreCase)))
        {
            var withAttName = $"{uri.AbsoluteUri}?attname={Uri.EscapeDataString(fileName)}";
            if (Uri.TryCreate(withAttName, UriKind.Absolute, out var built))
                requestUri = built;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/");
        if (YktUrls.IsYuketangHost(requestUri.Host))
            req.Headers.TryAddWithoutValidation("Cookie", Session.CookieHeader);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new YktApiException("附件下载超时");
        }
        catch (HttpRequestException ex)
        {
            throw new YktApiException($"附件下载失败：{ex.Message}", inner: ex);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw BuildAuthExpiredException(string.Empty, 401, 401, requestUri.AbsolutePath);

            if (!resp.IsSuccessStatusCode)
                throw new YktApiException($"附件下载失败（HTTP {(int)resp.StatusCode}）", (int)resp.StatusCode);

            if (resp.Content.Headers.ContentLength is { } len && len > MaxAttachmentBytes)
                throw new YktApiException($"附件体积超过 80 MB（{TodoAttachment.FormatSize(len)}），请改用浏览器下载");

            var suggested = ChaoxingApiClient.TryExtractContentDispositionFileName(resp);
            try
            {
                var bytes = await ChaoxingApiClient.ReadBoundedBytesAsync(resp.Content, MaxAttachmentBytes, ct).ConfigureAwait(false);
                return (bytes, suggested);
            }
            catch (ChaoxingApiException ex)
            {
                throw new YktApiException(ex.Message);
            }
        }
    }

    private Dictionary<string, string> BuildLessonHeaders(long classroomId, int uvId, string referer)
    {
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = referer,
            ["xt-agent"] = "web",
            ["x-client"] = "web",
            ["university-id"] = uvId.ToString(),
            ["uv-id"] = uvId.ToString(),
        };
        if (classroomId > 0)
            headers["classroom-id"] = classroomId.ToString();
        if (!string.IsNullOrEmpty(Session.CsrfToken))
            headers["X-CSRFToken"] = Session.CsrfToken;
        return headers;
    }

    private int ResolveUniversityId(int? universityId)
        => universityId is { } uv && uv > 0 ? uv : Session.UniversityId;

    private void TryAdoptUniversityId(IReadOnlyList<YktCourse> courses)
    {
        var dominant = courses
            .Select(c => c.EffectiveUniversityId)
            .Where(uv => uv > 0)
            .GroupBy(uv => uv)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();
        if (dominant > 0) TryAdoptUniversityId(dominant);
    }

    private void TryAdoptUniversityId(int universityId)
    {
        if (universityId <= 0) return;
        var current = Session;
        var updated = current.WithUniversityId(universityId);
        if (ReferenceEquals(updated, current)) return;
        Volatile.Write(ref _session, updated);
        try { SessionRefreshed?.Invoke(updated); } catch { /* 回调异常不影响接口解析 */ }
    }

    // ---------------- 传输层 ----------------

    private async Task<JsonElement> GetDataAsync(
        string url,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + url);
            ApplyHeaders(req);
            if (extraHeaders is not null)
            {
                foreach (var (k, v) in extraHeaders)
                {
                    req.Headers.Remove(k);
                    req.Headers.TryAddWithoutValidation(k, v);
                }
            }

            var json = await SendAsync(req, ct).ConfigureAwait(false);
            await Task.Delay(ThrottleMs, ct).ConfigureAwait(false);
            return json;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonElement> PostDataAsync<T>(
        string url,
        T body,
        JsonTypeInfo<T> bodyType,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + url)
            {
                // 显式传源生成的 JsonTypeInfo：匿名对象/反射序列化在裁剪发布下会崩。
                Content = JsonContent.Create(body, bodyType),
            };
            ApplyHeaders(req);
            if (!string.IsNullOrEmpty(Session.CsrfToken))
                req.Headers.TryAddWithoutValidation("X-CSRFToken", Session.CsrfToken);

            var json = await SendAsync(req, ct).ConfigureAwait(false);
            await Task.Delay(ThrottleMs, ct).ConfigureAwait(false);
            return json;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ApplyHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("xtbz", Xtbz);
        req.Headers.TryAddWithoutValidation("Cookie", Session.CookieHeader);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/");
        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new YktApiException("请求超时，雨课堂没有在预期时间内响应");
        }
        catch (HttpRequestException ex)
        {
            throw new YktApiException($"网络请求失败：{ex.Message}", inner: ex);
        }

        using (resp)
        {
            if (resp.StatusCode != HttpStatusCode.Unauthorized
                && resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                var updated = Session.ApplySetCookies(setCookies);
                if (updated is not null)
                {
                    Volatile.Write(ref _session, updated);
                    try { SessionRefreshed?.Invoke(updated); } catch { /* 回调异常不影响接口解析 */ }
                }
            }

            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // 只有 401 才是「会话失效」。403 在雨课堂有别的来源：
            //   - POST 缺 X-CSRFToken（docs/ykt-api.md 明确记录）；
            //   - 风控 / WAF 拦截。
            // 把 403 也当成登录失效会丢掉**仍然有效**的会话：界面提示重新登录、
            // 自动同步被停，而用户重贴同一个 cookie 后每次 POST 依旧 403，陷入死循环。
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw BuildAuthExpiredException(text, (int)resp.StatusCode, (int)resp.StatusCode, req.RequestUri?.AbsolutePath);

            if (string.IsNullOrWhiteSpace(text))
            {
                // 非 2xx 且响应体为空：这属于失败，不能当成「没有数据」静默降级。
                if (!resp.IsSuccessStatusCode)
                    throw new YktApiException(
                        $"接口返回 {(int)resp.StatusCode}（空响应）", (int)resp.StatusCode);
                return EmptyObject;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                // leaf_info 等端点在对象不存在时会返回非 JSON 的提示文本。
                if (!resp.IsSuccessStatusCode)
                    throw new YktApiException($"接口返回 {(int)resp.StatusCode}：{Truncate(text)}", (int)resp.StatusCode);
                return EmptyObject;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    if (!resp.IsSuccessStatusCode)
                        throw new YktApiException(
                            $"接口返回 {(int)resp.StatusCode}：{Truncate(text)}", (int)resp.StatusCode);
                    return EmptyObject;
                }

                // 雨课堂用多种字段名表达错误：v2 用 errcode / error_code / errorcode，v3 用 code。
                var errCode = ReadInt(root, "errcode")
                              ?? ReadInt(root, "error_code")
                              ?? ReadInt(root, "errorcode")
                              ?? ReadInt(root, "code");
                var explicitFailure = root.TryGetProperty("success", out var s)
                                      && s.ValueKind == JsonValueKind.False;

                if (errCode is 401000 or 401002 or 401)
                    throw BuildAuthExpiredException(text, errCode.Value, (int)resp.StatusCode, req.RequestUri?.AbsolutePath);

                if (explicitFailure || (errCode is not null and not 0))
                {
                    var msg = ReadString(root, "errmsg")
                              ?? ReadString(root, "errormsg")
                              ?? ReadString(root, "msg")
                              ?? ReadString(root, "detail")
                              ?? Truncate(text);
                    if (msg.Contains("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("未登录", StringComparison.Ordinal))
                        throw BuildAuthExpiredException(text, errCode ?? 401, (int)resp.StatusCode, req.RequestUri?.AbsolutePath);
                    throw new YktApiException(msg, errCode);
                }

                if (!resp.IsSuccessStatusCode)
                    throw new YktApiException($"接口返回 {(int)resp.StatusCode}：{Truncate(text)}", (int)resp.StatusCode);

                return root.TryGetProperty("data", out var data) ? data.Clone() : root.Clone();
            }
        }
    }

    private static YktAuthExpiredException BuildAuthExpiredException(
        string responseText, int fallbackCode, int? httpStatusCode = null, string? endpointPath = null)
    {
        int? errCode = null;
        string? errMsg = null;
        if (!string.IsNullOrWhiteSpace(responseText))
        {
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    errCode = ReadInt(doc.RootElement, "errcode")
                              ?? ReadInt(doc.RootElement, "error_code")
                              ?? ReadInt(doc.RootElement, "errorcode");
                    errMsg = ReadString(doc.RootElement, "errmsg")
                             ?? ReadString(doc.RootElement, "errormsg")
                             ?? ReadString(doc.RootElement, "msg")
                             ?? ReadString(doc.RootElement, "detail");
                }
            }
            catch (JsonException)
            {
                // 401 响应体未必是 JSON，回退 HTTP 状态码即可。
            }
        }

        var code = errCode ?? fallbackCode;
        if (code == 401000 || (errMsg?.Contains("Session not exists", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return new YktAuthExpiredException(
                "雨课堂服务端会话已失效（可能因服务端定期回收，或在其他浏览器/微信端重新登录被顶掉），请重新登录",
                401000,
                httpStatusCode,
                endpointPath,
                errMsg ?? "Session not exists");
        }

        if (code == 401002)
            return new YktAuthExpiredException(
                "会话已失效（Cookie has no sessionid），请重新登录",
                401002,
                httpStatusCode,
                endpointPath,
                errMsg ?? "Cookie has no sessionid");

        return new YktAuthExpiredException(
            $"登录态失效（HTTP {httpStatusCode ?? fallbackCode}），请重新扫码登录",
            code,
            httpStatusCode,
            endpointPath,
            errMsg);
    }

    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";

    private static int? ReadInt(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var i) => i,
            JsonValueKind.String when int.TryParse(v.GetString(), out var s) => s,
            _ => null,
        };
    }

    private static string? ReadString(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object
           && e.TryGetProperty(name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public void Dispose()
    {
        // 不主动 Dispose _gate：未访问 AvailableWaitHandle 时它不持有 OS 内核句柄，
        // 避免与在途请求的 finally { _gate.Release(); } 竞争抛出 ObjectDisposedException。
        if (_ownsHttp) _http.Dispose();
    }
}
