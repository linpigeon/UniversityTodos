using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 学习通统一同步：
/// <list type="bullet">
///   <item>并发拉取全局作业（<c>stu-work</c>）、考试（<c>examcode</c>）、通知中心（<c>getNoticeList</c>）与课程列表（<c>backclazzdata</c>）；</item>
///   <item>以 4 路受控并发拉取课程页 <c>stucoursemiddle</c> 统计未完成任务点，并顺手提取带签名的 <c>work/getAllWork</c> 链接；</item>
///   <item>对活跃课程及近期有作业的课程拉取 <c>work/getAllWork</c>，结合通知中心数据反哺精确开始/截止时间、分数、真实考试课程名，并补齐 <c>stu-work</c> 遗漏的作业；</item>
///   <item>将非作业/考试类的老师与课程公告收入「公告」视图。</item>
/// </list>
/// </summary>
public static class ChaoxingSyncService
{
    private const int CourseConcurrency = 4;
    private const int MaxCourseWorkFetches = 10;

    /// <summary>单次全量学习通同步结果。</summary>
    public sealed record FullSyncResult(
        IReadOnlyList<TodoItem> Items,
        IReadOnlyList<TodoItem> ForCache,
        IReadOnlyList<TodoItem> Announcements,
        IReadOnlyList<ChaoxingCourse> Courses,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// 统一入口：复用同一个 <see cref="ChaoxingApiClient"/> 连接池，一次完成作业、考试、公告与课程任务点同步。
    /// </summary>
    public static async Task<FullSyncResult> SyncAllAsync(
        string cookieHeader,
        DateTimeOffset syncedAt,
        IReadOnlyList<ChaoxingCourse>? previousCourses = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        using var api = new ChaoxingApiClient(cookieHeader);
        var warnings = new List<string>();

        var homeworkTask = api.GetHomeworkAsync(ct);
        var examsTask = api.GetExamsAsync(ct);
        var coursesTask = api.GetCoursesAsync(ct);
        var noticesTask = FetchNoticesSafeAsync(api, warnings, ct);

        await Task.WhenAll(homeworkTask, examsTask, coursesTask, noticesTask).ConfigureAwait(false);

        var measuredAt = DateTimeOffset.Now;
        var homeworks = homeworkTask.Result;
        var exams = examsTask.Result;
        var rawCourses = coursesTask.Result;
        var notices = noticesTask.Result;

        // 4 路受控并发拉取课程页（同时拿到任务点 + work/getAllWork 签名链接）
        var (courses, workListUrls) = await FetchCoursePagesConcurrentAsync(
            api, rawCourses, previousCourses, warnings, progress, ct).ConfigureAwait(false);

        // 对未结课课程以及出现在 stu-work / 通知里的课程并发补拉 work/getAllWork（获取精确截止时间、分数与漏掉的往期作业）
        var relevantCourseIds = new HashSet<long>(
            homeworks.Select(h => h.CourseId)
                .Concat(notices.Where(n => n.CourseId > 0).Select(n => n.CourseId))
                .Where(id => id > 0));

        var workFetchTargets = rawCourses
            .Where(c => workListUrls.ContainsKey((c.CourseId, c.ClazzId)))
            .Where(c => !c.IsRetired || relevantCourseIds.Contains(c.CourseId))
            .Take(MaxCourseWorkFetches)
            .ToList();

        var courseWorks = await FetchCourseWorksConcurrentAsync(
            api, workFetchTargets, workListUrls, ct).ConfigureAwait(false);

        var courseWorkListUrls = BuildCourseWorkListUrlMap(rawCourses, workListUrls);
        var (items, forCache, announcements) = MergeAll(
            homeworks, exams, courseWorks, notices, measuredAt, syncedAt, courseWorkListUrls);

        return new FullSyncResult(items, forCache, announcements, courses, warnings);
    }

    /// <summary>兼容旧接口：同步学习通作业 + 考试（不含课程任务点与公告）。</summary>
    public static async Task<(IReadOnlyList<TodoItem> Items, IReadOnlyList<TodoItem> ForCache)> SyncAsync(
        string cookieHeader, DateTimeOffset syncedAt, CancellationToken ct = default)
    {
        using var api = new ChaoxingApiClient(cookieHeader);
        var workTask = api.GetHomeworkAsync(ct);
        var examsTask = api.GetExamsAsync(ct);
        var noticesTask = FetchNoticesSafeAsync(api, [], ct);
        await Task.WhenAll(workTask, examsTask, noticesTask).ConfigureAwait(false);

        var measuredAt = DateTimeOffset.Now;
        var (items, forCache, _) = MergeAll(
            workTask.Result, examsTask.Result, [], noticesTask.Result, measuredAt, syncedAt);
        return (items, forCache);
    }

    /// <summary>兼容旧接口：以 4 路受控并发同步课程维度的未完成任务点。</summary>
    public static async Task<(IReadOnlyList<ChaoxingCourse> Courses, IReadOnlyList<string> Warnings)>
        SyncCoursesAsync(
            string cookieHeader,
            IProgress<string>? progress = null,
            IReadOnlyList<ChaoxingCourse>? previous = null,
            CancellationToken ct = default)
    {
        using var api = new ChaoxingApiClient(cookieHeader);
        var warnings = new List<string>();
        var rawCourses = await api.GetCoursesAsync(ct).ConfigureAwait(false);
        var (courses, _) = await FetchCoursePagesConcurrentAsync(
            api, rawCourses, previous, warnings, progress, ct).ConfigureAwait(false);
        return (courses, warnings);
    }

    private static async Task<IReadOnlyList<ChaoxingApiClient.ChaoxingNotice>> FetchNoticesSafeAsync(
        ChaoxingApiClient api, List<string> warnings, CancellationToken ct)
    {
        try
        {
            return await api.GetNoticesAsync(maxPages: 2, ct: ct).ConfigureAwait(false);
        }
        catch (ChaoxingAuthExpiredException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            lock (warnings)
                warnings.Add($"学习通通知中心读取失败（不影响作业同步）：{ex.Message}");
            return [];
        }
    }

    private static async Task<(IReadOnlyList<ChaoxingCourse> Courses, Dictionary<(long CourseId, long ClazzId), string> WorkListUrls)>
        FetchCoursePagesConcurrentAsync(
            ChaoxingApiClient api,
            IReadOnlyList<ChaoxingApiClient.ChaoxingCourse> rawCourses,
            IReadOnlyList<ChaoxingCourse>? previous,
            List<string> warnings,
            IProgress<string>? progress,
            CancellationToken ct)
    {
        var results = new ChaoxingCourse?[rawCourses.Count];
        var workUrls = new Dictionary<(long CourseId, long ClazzId), string>();
        using var gate = new SemaphoreSlim(CourseConcurrency, CourseConcurrency);
        var completed = 0;

        var tasks = rawCourses.Select(async (c, idx) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var page = await api.GetCoursePageInfoAsync(c.CourseId, c.ClazzId, c.PersonId, ct)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(page.WorkListUrl))
                {
                    lock (workUrls)
                        workUrls[(c.CourseId, c.ClazzId)] = page.WorkListUrl;
                }

                results[idx] = new ChaoxingCourse
                {
                    CourseId = c.CourseId,
                    ClazzId = c.ClazzId,
                    PersonId = c.PersonId,
                    CourseName = c.CourseName,
                    ClazzName = c.ClazzName,
                    IsRetired = c.IsRetired,
                    PendingTaskPoints = page.TaskPoints.PendingTotal,
                    Leaves = page.TaskPoints.Leaves
                        .Select(l => new ChaoxingTaskPoint
                        {
                            ChapterNumber = l.ChapterNumber,
                            Name = l.Name,
                            PendingCount = l.PendingCount,
                        })
                        .ToList(),
                };
            }
            catch (ChaoxingAuthExpiredException)
            {
                throw;
            }
            catch (ChaoxingApiException ex)
            {
                lock (warnings)
                    warnings.Add($"{c.CourseName}：任务点读取失败（{ex.Message}）");
                var cached = previous?.FirstOrDefault(old =>
                    old.CourseId == c.CourseId && old.ClazzId == c.ClazzId);
                if (cached is not null)
                {
                    results[idx] = cached.PersonId > 0
                        ? cached
                        : new ChaoxingCourse
                        {
                            CourseId = cached.CourseId,
                            ClazzId = cached.ClazzId,
                            PersonId = c.PersonId,
                            CourseName = cached.CourseName,
                            ClazzName = cached.ClazzName,
                            IsRetired = cached.IsRetired,
                            PendingTaskPoints = cached.PendingTaskPoints,
                            Leaves = cached.Leaves,
                        };
                }
            }
            finally
            {
                var done = Interlocked.Increment(ref completed);
                progress?.Report($"正在读取学习通课程任务点 {done}/{rawCourses.Count}：{c.CourseName}");
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return (results.Where(r => r is not null).Cast<ChaoxingCourse>().ToList(), workUrls);
    }

    private static async Task<IReadOnlyList<ChaoxingApiClient.ChaoxingCourseWork>> FetchCourseWorksConcurrentAsync(
        ChaoxingApiClient api,
        IReadOnlyList<ChaoxingApiClient.ChaoxingCourse> targets,
        Dictionary<(long CourseId, long ClazzId), string> workUrls,
        CancellationToken ct)
    {
        if (targets.Count == 0) return [];

        var all = new List<ChaoxingApiClient.ChaoxingCourseWork>();
        using var gate = new SemaphoreSlim(CourseConcurrency, CourseConcurrency);

        var tasks = targets.Select(async c =>
        {
            if (!workUrls.TryGetValue((c.CourseId, c.ClazzId), out var url)) return;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                var works = await api.GetCourseWorksAsync(url, c.CourseId, c.ClazzId, c.CourseName, ct)
                    .ConfigureAwait(false);
                if (works.Count > 0)
                {
                    lock (all) all.AddRange(works);
                }
            }
            catch (ChaoxingAuthExpiredException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // 单课作业页增强失败静默降级，不影响全局 stu-work 主数据
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return all;
    }

    /// <summary>
    /// 纯函数合并与反哺：便于离线单元测试完整断言状态映射、精确时间反哺、漏项补齐与公告过滤。
    /// </summary>
    internal static (IReadOnlyList<TodoItem> Items, IReadOnlyList<TodoItem> ForCache, IReadOnlyList<TodoItem> Announcements)
        MergeAll(
            IReadOnlyList<ChaoxingApiClient.ChaoxingTask> homeworks,
            IReadOnlyList<ChaoxingApiClient.ChaoxingTask> exams,
            IReadOnlyList<ChaoxingApiClient.ChaoxingCourseWork> courseWorks,
            IReadOnlyList<ChaoxingApiClient.ChaoxingNotice> notices,
            DateTimeOffset measuredAt,
            DateTimeOffset syncedAt,
            IReadOnlyDictionary<long, string>? courseWorkListUrls = null)
    {
        var noticeByWorkId = new Dictionary<long, ChaoxingApiClient.ChaoxingNotice>();
        var noticeByExamId = new Dictionary<long, ChaoxingApiClient.ChaoxingNotice>();
        var noticeByExamTitle = new Dictionary<string, ChaoxingApiClient.ChaoxingNotice>(StringComparer.OrdinalIgnoreCase);

        foreach (var n in notices)
        {
            if (!n.IsWorkOrExam) continue;
            if (string.Equals(n.WorkOrExamKind, "exam", StringComparison.OrdinalIgnoreCase))
            {
                if (n.TaskRefId > 0) noticeByExamId.TryAdd(n.TaskRefId, n);
                if (!string.IsNullOrWhiteSpace(n.CourseName))
                    noticeByExamTitle.TryAdd(n.CourseName, n);
            }
            else if (n.TaskRefId > 0)
            {
                // 优先保留带开始/结束时间的发布通知（排除纯「作业结束提醒」覆盖）
                if (!noticeByWorkId.TryGetValue(n.TaskRefId, out var existing)
                    || (existing.TaskEndAt is null && n.TaskEndAt is not null))
                {
                    noticeByWorkId[n.TaskRefId] = n;
                }
            }
        }

        var courseWorkById = new Dictionary<long, ChaoxingApiClient.ChaoxingCourseWork>();
        foreach (var cw in courseWorks)
            courseWorkById.TryAdd(cw.WorkId, cw);

        var items = new List<TodoItem>();
        var forCache = new List<TodoItem>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // 1. stu-work 作业 + work/getAllWork / 通知中心反哺
        foreach (var t in homeworks)
        {
            var id = $"hw-cx-work-{t.TaskRefId}";
            if (!seenIds.Add(id)) continue;

            courseWorkById.TryGetValue(t.TaskRefId, out var cw);
            noticeByWorkId.TryGetValue(t.TaskRefId, out var notice);

            var exactDue = cw?.DueAt ?? notice?.TaskEndAt;
            var publishedAt = cw?.StartAt ?? notice?.TaskStartAt ?? notice?.SendTime;
            var rawStatus = PickBetterStatus(t.Status, cw?.Status);
            var courseName = !string.IsNullOrWhiteSpace(t.CourseName)
                ? t.CourseName
                : (!string.IsNullOrWhiteSpace(cw?.CourseName) ? cw.CourseName : notice?.CourseName ?? string.Empty);

            var resolvedCourseId = t.CourseId > 0 ? t.CourseId : (cw?.CourseId ?? 0);
            var (displayItem, cacheItem) = CreateHomeworkPair(
                id: id,
                title: t.Title,
                courseName: courseName,
                courseId: resolvedCourseId,
                rawStatus: rawStatus,
                exactDue: exactDue,
                relativeRemaining: t.Remaining,
                publishedAt: publishedAt,
                score: cw?.Score,
                isPeerReview: cw?.IsPeerReview == true,
                sourceUrl: ResolveHomeworkListUrl(resolvedCourseId, cw?.SourceUrl, courseWorkListUrls),
                measuredAt: measuredAt,
                anchor: syncedAt);

            items.Add(displayItem);
            forCache.Add(cacheItem);
        }

        // 2. 补齐 work/getAllWork 中有、但 stu-work 没返回的课程作业
        foreach (var cw in courseWorks)
        {
            var id = $"hw-cx-work-{cw.WorkId}";
            if (!seenIds.Add(id)) continue;

            noticeByWorkId.TryGetValue(cw.WorkId, out var notice);
            var exactDue = cw.DueAt ?? notice?.TaskEndAt;
            var publishedAt = cw.StartAt ?? notice?.TaskStartAt ?? notice?.SendTime;

            var (displayItem, cacheItem) = CreateHomeworkPair(
                id: id,
                title: cw.Title,
                courseName: cw.CourseName,
                courseId: cw.CourseId,
                rawStatus: cw.Status,
                exactDue: exactDue,
                relativeRemaining: null,
                publishedAt: publishedAt,
                score: cw.Score,
                isPeerReview: cw.IsPeerReview,
                sourceUrl: ResolveHomeworkListUrl(cw.CourseId, cw.SourceUrl, courseWorkListUrls),
                measuredAt: measuredAt,
                anchor: syncedAt);

            items.Add(displayItem);
            forCache.Add(cacheItem);
        }

        // 3. examcode 考试 + 通知中心反哺真实课程名与精确考试时间
        foreach (var e in exams)
        {
            var id = $"hw-cx-exam-{e.TaskRefId}";
            if (!seenIds.Add(id)) continue;

            if (!noticeByExamId.TryGetValue(e.TaskRefId, out var notice))
                noticeByExamTitle.TryGetValue(e.Title, out notice);

            var exactDue = notice?.TaskEndAt;
            var publishedAt = notice?.TaskStartAt ?? notice?.SendTime;
            var courseName = !string.IsNullOrWhiteSpace(notice?.CourseName)
                ? notice.CourseName
                : e.CourseName;

            var (displayItem, cacheItem) = CreateHomeworkPair(
                id: id,
                title: e.Title,
                courseName: courseName,
                courseId: e.CourseId > 0 ? e.CourseId : (notice?.CourseId ?? 0),
                rawStatus: e.Status,
                exactDue: exactDue,
                relativeRemaining: e.Remaining,
                publishedAt: publishedAt,
                score: null,
                isPeerReview: false,
                sourceUrl: e.SourceUrl,
                measuredAt: measuredAt,
                anchor: syncedAt);

            items.Add(displayItem);
            forCache.Add(cacheItem);
        }

        // 4. 非作业/考试类的老师与课程公告 → 进入「公告」视图
        var announcements = notices
            .Where(n => !n.IsWorkOrExam)
            .Select(MapAnnouncement)
            .OrderBy(a => a.IsRead)
            .ThenByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();

        return (items, forCache, announcements);
    }

    private static Dictionary<long, string> BuildCourseWorkListUrlMap(
        IReadOnlyList<ChaoxingApiClient.ChaoxingCourse> rawCourses,
        Dictionary<(long CourseId, long ClazzId), string> workListUrls)
    {
        var map = new Dictionary<long, string>();
        // 未结课课程优先，确保同一 courseId 下优先取当前学期班级的作业列表页
        foreach (var c in rawCourses.OrderBy(c => c.IsRetired ? 1 : 0))
        {
            if (c.CourseId <= 0 || map.ContainsKey(c.CourseId)) continue;
            if (workListUrls.TryGetValue((c.CourseId, c.ClazzId), out var url)
                && !string.IsNullOrWhiteSpace(url))
            {
                map[c.CourseId] = url;
            }
        }
        return map;
    }

    /// <summary>
    /// 学习通作业统一跳转到作业列表页：优先该课程的 PC 作业列表（<c>work/getAllWork</c>），
    /// 拿不到签名链接时回落全局作业列表（<c>work/stu-work</c>），避免落到仅限 Android 端的 <c>mtaskmsgspecial</c>。
    /// </summary>
    internal static string ResolveHomeworkListUrl(
        long courseId,
        string? courseWorkUrl,
        IReadOnlyDictionary<long, string>? courseWorkListUrls)
    {
        if (courseId > 0
            && courseWorkListUrls is not null
            && courseWorkListUrls.TryGetValue(courseId, out var listUrl)
            && IsHomeworkListUrl(listUrl))
            return listUrl;

        if (IsHomeworkListUrl(courseWorkUrl))
            return courseWorkUrl!;

        return ChaoxingUrls.HomeworkList;
    }

    internal static bool IsHomeworkListUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return url.Contains("/work/getAllWork", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/work/stu-work", StringComparison.OrdinalIgnoreCase);
    }

    private static (TodoItem Display, TodoItem ForCache) CreateHomeworkPair(
        string id,
        string title,
        string courseName,
        long courseId,
        string rawStatus,
        DateTimeOffset? exactDue,
        TimeSpan? relativeRemaining,
        DateTimeOffset? publishedAt,
        double? score,
        bool isPeerReview,
        string? sourceUrl,
        DateTimeOffset measuredAt,
        DateTimeOffset anchor)
    {
        var status = MapStatus(rawStatus);
        var platformStatus = FormatPlatformStatus(rawStatus, score, isPeerReview);

        // 有精确绝对截止时间时直接写 DueAt（不走相对时间推算，零漂移）；否则沿用「基准 + 相对剩余量」机制。
        var cacheItem = new TodoItem
        {
            Id = id,
            Kind = TodoKind.Homework,
            Title = title,
            CourseName = courseName,
            Subject = courseName,
            ClassroomId = courseId,
            DueAt = exactDue,
            DeadlineAnchor = exactDue is null && relativeRemaining is not null ? anchor : null,
            RemainingAtSync = exactDue is null ? relativeRemaining : null,
            PublishedAt = publishedAt,
            Status = status,
            PlatformStatusText = platformStatus,
            Score = score,
            SourceUrl = sourceUrl,
        };

        var displayItem = new TodoItem
        {
            Id = id,
            Kind = TodoKind.Homework,
            Title = title,
            CourseName = courseName,
            Subject = courseName,
            ClassroomId = courseId,
            DueAt = exactDue ?? (relativeRemaining is { } r ? measuredAt + r : null),
            DeadlineAnchor = exactDue is null && relativeRemaining is not null ? measuredAt : null,
            RemainingAtSync = exactDue is null ? relativeRemaining : null,
            PublishedAt = publishedAt,
            Status = status,
            PlatformStatusText = platformStatus,
            Score = score,
            SourceUrl = sourceUrl,
        };

        return (displayItem, cacheItem);
    }

    private static TodoItem MapAnnouncement(ChaoxingApiClient.ChaoxingNotice n)
    {
        var courseName = !string.IsNullOrWhiteSpace(n.CourseName)
            ? n.CourseName
            : (!string.IsNullOrWhiteSpace(n.Sender) ? n.Sender : "学习通通知");

        return new TodoItem
        {
            Id = $"ann-cx-{n.IdCode}",
            Kind = TodoKind.Announcement,
            Title = BuildAnnouncementTitle(n),
            CourseName = courseName,
            Subject = !string.IsNullOrWhiteSpace(n.CourseName) ? n.CourseName : null,
            ClassroomId = n.CourseId,
            PublishedAt = n.SendTime,
            IsRead = n.IsRead,
            Status = TodoStatus.Unknown,
            Note = BuildAnnouncementNote(n),
            SourceUrl = n.SourceUrl,
        };
    }

    internal static string BuildAnnouncementTitle(ChaoxingApiClient.ChaoxingNotice n)
    {
        var title = n.Title.Trim();
        // 老师批量发送任务通知时标题常固定为「您有一个学习任务,请及时查看」，优先提取正文的「任务名称：…」做主标题
        if (title.Contains("您有一个学习任务", StringComparison.Ordinal) || title == "课程通知")
        {
            var taskMatch = Regex.Match(n.Content, @"任务名称[：:]\s*([^\r\n]+)");
            if (taskMatch.Success && !string.IsNullOrWhiteSpace(taskMatch.Groups[1].Value))
                return taskMatch.Groups[1].Value.Trim();

            if (title == "课程通知" && !string.IsNullOrWhiteSpace(n.CourseName))
                return $"课程通知 · {n.CourseName}";
        }
        return string.IsNullOrWhiteSpace(title) ? "学习通通知" : title;
    }

    internal static string BuildAnnouncementNote(ChaoxingApiClient.ChaoxingNotice n)
    {
        var sb = new StringBuilder();
        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(n.Sender)) meta.Add($"发送人：{n.Sender}");
        if (n.SendTime is { } t) meta.Add($"发布时间：{t:yyyy-MM-dd HH:mm}");
        if (meta.Count > 0) sb.AppendLine(string.Join(" · ", meta));
        if (!string.IsNullOrWhiteSpace(n.Content))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(n.Content.Trim());
        }
        return sb.ToString().Trim();
    }

    private static string PickBetterStatus(string primary, string? secondary)
    {
        var p = primary?.Trim() ?? string.Empty;
        var s = secondary?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(p)) return s;
        if (string.IsNullOrEmpty(s)) return p;
        // work/getAllWork 对「打回重做」「已批阅」「待互评」等细分状态更准确，优先采信
        if (s.Contains("重做", StringComparison.Ordinal) || s.Contains("打回", StringComparison.Ordinal)
            || s.Contains("互评", StringComparison.Ordinal) || s.Contains("已批阅", StringComparison.Ordinal))
            return s;
        return p;
    }

    /// <summary>
    /// 细粒度作业/考试状态映射：
    /// <list type="bullet">
    ///   <item>打回重做 / 重做 / 草稿 / 进行中 → <see cref="TodoStatus.InProgress"/>（仍需处理）</item>
    ///   <item>未提交 / 未交 / 待做 / 未开始 / 已过期 → <see cref="TodoStatus.NotStarted"/>（待完成）</item>
    ///   <item>待批阅 / 已提交 / 已交 / 待互评 / 互评中 / 已批阅 / 已完成 / 已结束 → <see cref="TodoStatus.Completed"/>（已提交，不再占未完成列表）</item>
    /// </list>
    /// </summary>
    internal static TodoStatus MapStatus(string? status)
    {
        var s = status?.Trim() ?? string.Empty;
        if (s.Length == 0) return TodoStatus.Unknown;

        if (s.Contains("打回", StringComparison.Ordinal)
            || s.Contains("重做", StringComparison.Ordinal)
            || s.Contains("草稿", StringComparison.Ordinal)
            || s.Contains("进行中", StringComparison.Ordinal)
            || s.Contains("作答中", StringComparison.Ordinal)
            || s.Contains("保存", StringComparison.Ordinal))
            return TodoStatus.InProgress;

        if (s.Contains("未提交", StringComparison.Ordinal)
            || s.Contains("未交", StringComparison.Ordinal)
            || s.Contains("待做", StringComparison.Ordinal)
            || s.Contains("未做", StringComparison.Ordinal)
            || s.Contains("未开始", StringComparison.Ordinal)
            || s.Contains("过期", StringComparison.Ordinal))
            return TodoStatus.NotStarted;

        if (s.Contains("待批阅", StringComparison.Ordinal)
            || s.Contains("批阅中", StringComparison.Ordinal)
            || s.Contains("已提交", StringComparison.Ordinal)
            || s.Contains("已交", StringComparison.Ordinal)
            || s.Contains("待互评", StringComparison.Ordinal)
            || s.Contains("互评", StringComparison.Ordinal)
            || s.Contains("已批阅", StringComparison.Ordinal)
            || s.Contains("已完成", StringComparison.Ordinal)
            || s.Contains("已结束", StringComparison.Ordinal))
            return TodoStatus.Completed;

        return TodoStatus.Unknown;
    }

    internal static string? FormatPlatformStatus(string? rawStatus, double? score, bool isPeerReview)
    {
        var s = rawStatus?.Trim() ?? string.Empty;
        if (s.Length == 0) return score is { } onlyScore ? $"已完成 · {onlyScore:0.##} 分" : null;

        var label = s switch
        {
            "待做" => "未提交",
            "未交" => "未提交",
            "重做" => "打回重做",
            _ => s,
        };

        if (score is { } sc)
            return $"{label} · {sc:0.##} 分";

        if (isPeerReview && label == "待批阅")
            return "待批阅（含互评）";

        return label;
    }
}
