using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>学习通课程筛选与并发控制选项。</summary>
public sealed record ChaoxingSyncOptions(
    IReadOnlyCollection<string>? TimetableCourseNames = null,
    IReadOnlySet<string>? TrackedCourseIds = null,
    IReadOnlySet<string>? ExcludedCourseIds = null,
    bool IncludeAllActive = false,
    int MaxConcurrency = ChaoxingSyncService.MaxConcurrentCourseFetches);

/// <summary>
/// 学习通统一同步：
/// <list type="bullet">
///   <item>拉取全局作业（<c>stu-work</c>）、考试（<c>examcode</c>）、通知中心（<c>getNoticeList</c>）与课程列表（<c>backclazzdata</c>）；</item>
///   <item>按 7 级智能优先级筛选活跃课程（跳过 <c>state == 1</c> 已结课及历史无关课，无显式锚点时 15 门兜底），
///   以 3 路受控并发 + 认证失效熔断拉取课程页 <c>stucoursemiddle</c>（任务点 + <c>work/getAllWork</c> 链接）
///   以及课程「任务」页互动待办（分组任务 <c>activeType=35</c> 与主题讨论 <c>activeType=5</c>）；</item>
///   <item>对活跃课程补拉 <c>work/getAllWork</c>，结合通知中心与课程列表反哺精确开始/截止时间、分数、真实考试课程名，并补齐 <c>stu-work</c> 遗漏的作业；</item>
///   <item>将非作业/考试类的老师与课程公告收入「公告」视图。</item>
/// </list>
/// </summary>
public static partial class ChaoxingSyncService
{
    /// <summary>课程任务点、单课作业与互动活动并发抓取上限。</summary>
    public const int MaxConcurrentCourseFetches = 3;

    /// <summary>找不到任何课表/任务/钉选锚点时的安全兜底上限，避免 70+ 门历史课程全量轮询。</summary>
    public const int FallbackCourseLimit = 15;

    private const int MaxCourseWorkFetches = 10;

    /// <summary>单次全量学习通同步结果。</summary>
    public sealed record FullSyncResult(
        IReadOnlyList<TodoItem> Items,
        IReadOnlyList<TodoItem> ForCache,
        IReadOnlyList<TodoItem> Announcements,
        IReadOnlyList<ChaoxingCourse> Courses,
        IReadOnlyList<string> Warnings);

    // ---------------- 活跃课程智能筛选 ----------------

    /// <summary>
    /// 归一化课程名：去学年学期前缀、去中英文括号标注、去标点空白，以及尾部（保留 ≥2 字符前缀）的分级后缀。
    /// </summary>
    public static string NormalizeCourseName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim().ToLowerInvariant();
        text = SemesterPrefixRegex().Replace(text, string.Empty);
        text = BracketAnnotationRegex().Replace(text, string.Empty);
        text = PunctuationAndSpaceRegex().Replace(text, string.Empty);

        var match = TrailingLevelRegex().Match(text);
        if (match.Success && match.Index >= 2)
            text = text[..match.Index];

        return text;
    }

    /// <summary>判断学习通课程名是否与当前学期课表课程名集合匹配。</summary>
    public static bool MatchesTimetable(string courseName, IReadOnlySet<string> normalizedTimetableNames)
    {
        var norm = NormalizeCourseName(courseName);
        if (string.IsNullOrEmpty(norm)) return false;
        if (normalizedTimetableNames.Contains(norm)) return true;
        if (norm.Length < 3) return false;

        return normalizedTimetableNames.Any(candidate =>
            candidate.Length >= 3
            && (norm.Contains(candidate, StringComparison.Ordinal) || candidate.Contains(norm, StringComparison.Ordinal)));
    }

    /// <summary>提取本次作业/考试中未完成或带剩余时间的课程 id。</summary>
    public static IReadOnlySet<long> GetActiveTaskCourseIds(IEnumerable<ChaoxingApiClient.ChaoxingTask> tasks)
    {
        var result = new HashSet<long>();
        foreach (var task in tasks)
        {
            if (task.CourseId <= 0) continue;
            var status = MapStatus(task.Status);
            if (status != TodoStatus.Completed || task.Remaining is not null)
                result.Add(task.CourseId);
        }
        return result;
    }

    /// <summary>生成课程稳定键（<c>{courseId}-{clazzId}</c>）。</summary>
    public static string CourseKey(long courseId, long clazzId) => $"{courseId}-{clazzId}";

    /// <summary>
    /// 按 7 级优先级对全部课程分类，决定哪些课程需要请求任务点与课程互动活动：
    /// Excluded → Pinned → ActiveTask → Retired(<c>content.state == 1</c>) → IncludeAllActive → CurrentTimetable → InactiveHistory。
    /// 若非全量扫描且不存在任何显式锚点，则将前 <see cref="FallbackCourseLimit"/> 门未结课课程提升为 <see cref="ChaoxingCourseSyncReason.FallbackRecent"/>。
    /// </summary>
    public static IReadOnlyDictionary<string, ChaoxingCourseSyncReason> ClassifyCourses(
        IReadOnlyList<ChaoxingApiClient.ChaoxingCourse> courses,
        IReadOnlySet<long> activeTaskCourseIds,
        IReadOnlyCollection<string>? timetableCourseNames = null,
        IReadOnlySet<string>? trackedCourseIds = null,
        IReadOnlySet<string>? excludedCourseIds = null,
        bool includeAllActive = false)
    {
        var normalizedTimetable = (timetableCourseNames ?? [])
            .Select(NormalizeCourseName)
            .Where(s => !string.IsNullOrEmpty(s))
            .ToHashSet(StringComparer.Ordinal);

        var tracked = trackedCourseIds ?? new HashSet<string>(StringComparer.Ordinal);
        var excluded = excludedCourseIds ?? new HashSet<string>(StringComparer.Ordinal);

        var reasons = new Dictionary<string, ChaoxingCourseSyncReason>(courses.Count, StringComparer.Ordinal);
        var hasExplicitAnchor = false;

        foreach (var course in courses)
        {
            var key = CourseKey(course.CourseId, course.ClazzId);
            ChaoxingCourseSyncReason reason;
            if (excluded.Contains(key))
            {
                reason = ChaoxingCourseSyncReason.Excluded;
            }
            else if (tracked.Contains(key))
            {
                reason = ChaoxingCourseSyncReason.Pinned;
                hasExplicitAnchor = true;
            }
            else if (activeTaskCourseIds.Contains(course.CourseId))
            {
                reason = ChaoxingCourseSyncReason.ActiveTask;
                hasExplicitAnchor = true;
            }
            else if (course.IsRetired)
            {
                reason = ChaoxingCourseSyncReason.Retired;
            }
            else if (includeAllActive)
            {
                reason = ChaoxingCourseSyncReason.FallbackRecent;
            }
            else if (MatchesTimetable(course.CourseName, normalizedTimetable))
            {
                reason = ChaoxingCourseSyncReason.CurrentTimetable;
                hasExplicitAnchor = true;
            }
            else
            {
                reason = ChaoxingCourseSyncReason.InactiveHistory;
            }

            reasons[key] = reason;
        }

        if (!includeAllActive && !hasExplicitAnchor)
        {
            var promoted = 0;
            foreach (var course in courses)
            {
                var key = CourseKey(course.CourseId, course.ClazzId);
                if (reasons[key] != ChaoxingCourseSyncReason.InactiveHistory) continue;
                if (promoted >= FallbackCourseLimit) break;

                reasons[key] = ChaoxingCourseSyncReason.FallbackRecent;
                promoted++;
            }
        }

        return reasons;
    }

    // ---------------- 同步入口 ----------------

    /// <summary>兼容旧签名：使用默认智能筛选执行全量学习通同步。</summary>
    public static Task<FullSyncResult> SyncAllAsync(
        string cookieHeader,
        DateTimeOffset syncedAt,
        IReadOnlyList<ChaoxingCourse>? previousCourses = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        SyncAllAsync(cookieHeader, syncedAt, previousCourses, options: null, progress, ct);

    /// <summary>
    /// 统一入口：复用同一个 <see cref="ChaoxingApiClient"/> 连接池，一次完成作业、考试、公告、
    /// 智能筛选活跃课程的任务点及课程「任务」页分组任务/主题讨论同步。
    /// </summary>
    public static async Task<FullSyncResult> SyncAllAsync(
        string cookieHeader,
        DateTimeOffset syncedAt,
        IReadOnlyList<ChaoxingCourse>? previousCourses,
        ChaoxingSyncOptions? options,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        using var api = new ChaoxingApiClient(cookieHeader);
        var opts = options ?? new ChaoxingSyncOptions();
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

        // 计算活跃课程集合（包含 stu-work / examcode / 通知中心涉及的课程 + 当前课表匹配 + 未结课兜底）
        var activeTaskIds = new HashSet<long>(GetActiveTaskCourseIds(homeworks.Concat(exams)));
        foreach (var n in notices)
        {
            if (n.CourseId > 0) activeTaskIds.Add(n.CourseId);
        }

        var reasons = ClassifyCourses(
            rawCourses,
            activeTaskIds,
            opts.TimetableCourseNames,
            opts.TrackedCourseIds,
            opts.ExcludedCourseIds,
            opts.IncludeAllActive);

        // 3 路受控并发 + 认证失效熔断拉取活跃课程页（任务点 + work/getAllWork 签名链接）与互动活动（分组任务 / 主题讨论）
        var (courses, workListUrls, activities) = await FetchCourseDetailsConcurrentAsync(
            api, cookieHeader, rawCourses, reasons, previousCourses, opts.MaxConcurrency, warnings, progress, ct,
            fetchActivities: true).ConfigureAwait(false);

        // 对已选出的活跃课程补拉 work/getAllWork（获取精确截止时间、分数与漏掉的往期作业）
        var workFetchTargets = rawCourses
            .Where(c => workListUrls.ContainsKey((c.CourseId, c.ClazzId)))
            .OrderBy(c => activeTaskIds.Contains(c.CourseId) ? 0 : 1)
            .ThenBy(c => c.IsRetired ? 1 : 0)
            .Take(MaxCourseWorkFetches)
            .ToList();

        var courseWorks = await FetchCourseWorksConcurrentAsync(
            api, workFetchTargets, workListUrls, opts.MaxConcurrency, ct).ConfigureAwait(false);

        var courseWorkListUrls = BuildCourseWorkListUrlMap(rawCourses, workListUrls);
        var (items, forCache, announcements) = MergeAll(
            homeworks, exams, courseWorks, notices, measuredAt, syncedAt,
            courseWorkListUrls, rawCourses, activities);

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

    /// <summary>兼容旧接口：同步课程维度的未完成任务点（默认扫描全部未结课课程）。</summary>
    public static Task<(IReadOnlyList<ChaoxingCourse> Courses, IReadOnlyList<string> Warnings)>
        SyncCoursesAsync(
            string cookieHeader,
            IProgress<string>? progress = null,
            IReadOnlyList<ChaoxingCourse>? previous = null,
            CancellationToken ct = default) =>
        SyncCoursesAsync(cookieHeader, new ChaoxingSyncOptions(IncludeAllActive: true), progress, previous, ct);

    /// <summary>带筛选与并发选项的课程任务点同步。</summary>
    public static async Task<(IReadOnlyList<ChaoxingCourse> Courses, IReadOnlyList<string> Warnings)>
        SyncCoursesAsync(
            string cookieHeader,
            ChaoxingSyncOptions options,
            IProgress<string>? progress = null,
            IReadOnlyList<ChaoxingCourse>? previous = null,
            CancellationToken ct = default)
    {
        using var api = new ChaoxingApiClient(cookieHeader);
        var warnings = new List<string>();
        var rawCourses = await api.GetCoursesAsync(ct).ConfigureAwait(false);
        var reasons = ClassifyCourses(
            rawCourses,
            activeTaskCourseIds: new HashSet<long>(),
            options.TimetableCourseNames,
            options.TrackedCourseIds,
            options.ExcludedCourseIds,
            options.IncludeAllActive);
        var (courses, _, _) = await FetchCourseDetailsConcurrentAsync(
            api, cookieHeader, rawCourses, reasons, previous, options.MaxConcurrency, warnings, progress, ct,
            fetchActivities: false).ConfigureAwait(false);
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

    private static async Task<(
        IReadOnlyList<ChaoxingCourse> Courses,
        Dictionary<(long CourseId, long ClazzId), string> WorkListUrls,
        IReadOnlyList<ChaoxingApiClient.ChaoxingActivity> Activities)>
        FetchCourseDetailsConcurrentAsync(
            ChaoxingApiClient api,
            string cookieHeader,
            IReadOnlyList<ChaoxingApiClient.ChaoxingCourse> rawCourses,
            IReadOnlyDictionary<string, ChaoxingCourseSyncReason> reasons,
            IReadOnlyList<ChaoxingCourse>? previous,
            int maxConcurrency,
            List<string> warnings,
            IProgress<string>? progress,
            CancellationToken ct,
            bool fetchActivities)
    {
        var results = new ChaoxingCourse?[rawCourses.Count];
        var workUrls = new Dictionary<(long CourseId, long ClazzId), string>();
        var activities = new List<ChaoxingApiClient.ChaoxingActivity>();
        var previousMap = new Dictionary<(long CourseId, long ClazzId), ChaoxingCourse>();
        if (previous is not null)
        {
            foreach (var p in previous)
                previousMap.TryAdd((p.CourseId, p.ClazzId), p);
        }

        var fetchIndices = new List<int>();
        for (var i = 0; i < rawCourses.Count; i++)
        {
            var c = rawCourses[i];
            var key = CourseKey(c.CourseId, c.ClazzId);
            var reason = reasons.TryGetValue(key, out var r) ? r : ChaoxingCourseSyncReason.InactiveHistory;

            if (reason.ShouldFetch())
            {
                fetchIndices.Add(i);
            }
            else if (previousMap.TryGetValue((c.CourseId, c.ClazzId), out var cached))
            {
                // 未命中本轮抓取（如已结课或历史课）：复用旧缓存并同步最新的元数据与结课标记
                results[i] = new ChaoxingCourse
                {
                    CourseId = c.CourseId,
                    ClazzId = c.ClazzId,
                    PersonId = c.PersonId > 0 ? c.PersonId : cached.PersonId,
                    CourseName = c.CourseName,
                    ClazzName = c.ClazzName,
                    IsRetired = c.IsRetired,
                    EndDate = c.EndDate ?? cached.EndDate,
                    LastCheckedAt = cached.LastCheckedAt,
                    PendingTaskPoints = c.IsRetired ? 0 : cached.PendingTaskPoints,
                    Leaves = c.IsRetired ? [] : cached.Leaves,
                };
            }
            else
            {
                results[i] = new ChaoxingCourse
                {
                    CourseId = c.CourseId,
                    ClazzId = c.ClazzId,
                    PersonId = c.PersonId,
                    CourseName = c.CourseName,
                    ClazzName = c.ClazzName,
                    IsRetired = c.IsRetired,
                    EndDate = c.EndDate,
                    PendingTaskPoints = 0,
                    Leaves = [],
                };
            }
        }

        if (fetchIndices.Count == 0)
            return (results.Where(r => r is not null).Cast<ChaoxingCourse>().ToList(), workUrls, activities);

        var concurrency = Math.Clamp(maxConcurrency, 1, 6);
        var fid = ChaoxingCookieHelper.GetCookieValue(cookieHeader, "fid") ?? "0";
        var uid = ChaoxingCookieHelper.GetCookieValue(cookieHeader, "_uid");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        ChaoxingAuthExpiredException? authFailure = null;
        var completed = 0;
        var totalToFetch = fetchIndices.Count;

        var tasks = fetchIndices.Select(async idx =>
        {
            var c = rawCourses[idx];
            var acquired = false;
            try
            {
                await gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                acquired = true;
                linkedCts.Token.ThrowIfCancellationRequested();

                var page = await api.GetCoursePageInfoAsync(c.CourseId, c.ClazzId, c.PersonId, linkedCts.Token)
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
                    EndDate = c.EndDate,
                    LastCheckedAt = DateTimeOffset.Now,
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

                // 顺手抓取该活跃课程「任务」页里的分组任务（35）与主题讨论（5）
                if (fetchActivities)
                {
                    try
                    {
                        var courseActivities = await api.GetCourseActivitiesAsync(
                            c.CourseId, c.ClazzId, c.PersonId, c.CourseName, fid, uid, linkedCts.Token)
                            .ConfigureAwait(false);
                        if (courseActivities.Count > 0)
                        {
                            lock (activities)
                                activities.AddRange(courseActivities);
                        }
                    }
                    catch (ChaoxingAuthExpiredException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // 单课互动活动接口失败时静默降级，不影响作业与任务点主数据
                    }
                }
            }
            catch (ChaoxingAuthExpiredException ex)
            {
                Interlocked.CompareExchange(ref authFailure, ex, null);
                try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                // 由外部取消或兄弟任务认证失效熔断触发
            }
            catch (ChaoxingApiException ex)
            {
                lock (warnings)
                    warnings.Add($"{c.CourseName}：任务点读取失败（{ex.Message}）");
                if (previousMap.TryGetValue((c.CourseId, c.ClazzId), out var cached))
                {
                    results[idx] = new ChaoxingCourse
                    {
                        CourseId = cached.CourseId,
                        ClazzId = cached.ClazzId,
                        PersonId = c.PersonId > 0 ? c.PersonId : cached.PersonId,
                        CourseName = c.CourseName,
                        ClazzName = c.ClazzName,
                        IsRetired = c.IsRetired,
                        EndDate = c.EndDate ?? cached.EndDate,
                        LastCheckedAt = cached.LastCheckedAt,
                        PendingTaskPoints = cached.PendingTaskPoints,
                        Leaves = cached.Leaves,
                    };
                }
            }
            finally
            {
                var done = Interlocked.Increment(ref completed);
                progress?.Report($"正在读取学习通活跃课程 {done}/{totalToFetch}：{c.CourseName}");
                if (acquired) gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (authFailure is not null) throw authFailure;
        ct.ThrowIfCancellationRequested();

        return (results.Where(r => r is not null).Cast<ChaoxingCourse>().ToList(), workUrls, activities);
    }

    private static async Task<IReadOnlyList<ChaoxingApiClient.ChaoxingCourseWork>> FetchCourseWorksConcurrentAsync(
        ChaoxingApiClient api,
        IReadOnlyList<ChaoxingApiClient.ChaoxingCourse> targets,
        Dictionary<(long CourseId, long ClazzId), string> workUrls,
        int maxConcurrency,
        CancellationToken ct)
    {
        if (targets.Count == 0) return [];

        var all = new List<ChaoxingApiClient.ChaoxingCourseWork>();
        var concurrency = Math.Clamp(maxConcurrency, 1, 6);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        ChaoxingAuthExpiredException? authFailure = null;

        var tasks = targets.Select(async c =>
        {
            if (!workUrls.TryGetValue((c.CourseId, c.ClazzId), out var url)) return;
            var acquired = false;
            try
            {
                await gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                acquired = true;
                linkedCts.Token.ThrowIfCancellationRequested();
                var works = await api.GetCourseWorksAsync(url, c.CourseId, c.ClazzId, c.CourseName, linkedCts.Token)
                    .ConfigureAwait(false);
                if (works.Count > 0)
                {
                    lock (all) all.AddRange(works);
                }
            }
            catch (ChaoxingAuthExpiredException ex)
            {
                Interlocked.CompareExchange(ref authFailure, ex, null);
                try { linkedCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                // 熔断或外部取消
            }
            catch (Exception)
            {
                // 单课作业页增强失败静默降级，不影响全局 stu-work 主数据
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (authFailure is not null) throw authFailure;
        ct.ThrowIfCancellationRequested();
        return all;
    }

    /// <summary>
    /// 纯函数合并与反哺：便于离线单元测试完整断言状态映射、精确时间反哺、
    /// 漏项补齐、课程列表回填考试课程名、互动活动合并与公告过滤。
    /// </summary>
    internal static (IReadOnlyList<TodoItem> Items, IReadOnlyList<TodoItem> ForCache, IReadOnlyList<TodoItem> Announcements)
        MergeAll(
            IReadOnlyList<ChaoxingApiClient.ChaoxingTask> homeworks,
            IReadOnlyList<ChaoxingApiClient.ChaoxingTask> exams,
            IReadOnlyList<ChaoxingApiClient.ChaoxingCourseWork> courseWorks,
            IReadOnlyList<ChaoxingApiClient.ChaoxingNotice> notices,
            DateTimeOffset measuredAt,
            DateTimeOffset syncedAt,
            IReadOnlyDictionary<long, string>? courseWorkListUrls = null,
            IReadOnlyList<ChaoxingApiClient.ChaoxingCourse>? rawCourses = null,
            IReadOnlyList<ChaoxingApiClient.ChaoxingActivity>? activities = null)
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

        var courseNameById = new Dictionary<long, string>();
        if (rawCourses is not null)
        {
            foreach (var c in rawCourses.OrderBy(x => x.IsRetired ? 1 : 0))
            {
                if (c.CourseId > 0 && !string.IsNullOrWhiteSpace(c.CourseName))
                    courseNameById.TryAdd(c.CourseId, c.CourseName);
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
            var resolvedCourseId = t.CourseId > 0 ? t.CourseId : (cw?.CourseId ?? 0);
            var courseName = !string.IsNullOrWhiteSpace(t.CourseName)
                ? t.CourseName
                : (!string.IsNullOrWhiteSpace(cw?.CourseName)
                    ? cw.CourseName
                    : (!string.IsNullOrWhiteSpace(notice?.CourseName)
                        ? notice.CourseName
                        : (courseNameById.TryGetValue(resolvedCourseId, out var cn) ? cn : string.Empty)));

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

        // 3. examcode 考试 + 通知中心 / 课程列表反哺真实课程名与精确考试时间
        foreach (var e in exams)
        {
            var id = $"hw-cx-exam-{e.TaskRefId}";
            if (!seenIds.Add(id)) continue;

            if (!noticeByExamId.TryGetValue(e.TaskRefId, out var notice))
                noticeByExamTitle.TryGetValue(e.Title, out notice);

            var resolvedCourseId = e.CourseId > 0 ? e.CourseId : (notice?.CourseId ?? 0);
            var exactDue = notice?.TaskEndAt;
            var publishedAt = notice?.TaskStartAt ?? notice?.SendTime;
            var courseName = !string.IsNullOrWhiteSpace(notice?.CourseName)
                ? notice.CourseName
                : (resolvedCourseId > 0 && courseNameById.TryGetValue(resolvedCourseId, out var mappedCourse)
                    ? mappedCourse
                    : e.CourseName);

            var (displayItem, cacheItem) = CreateHomeworkPair(
                id: id,
                title: e.Title,
                courseName: courseName,
                courseId: resolvedCourseId,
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

        // 4. 课程「任务」页互动待办：分组任务（activeType=35）与主题讨论（activeType=5）
        // 过滤已结束且结束时间早于 7 天前（或无结束时间）的历史活动，避免往期活动刷屏。
        if (activities is { Count: > 0 })
        {
            var recentEndedCutoff = measuredAt.AddDays(-7);
            foreach (var act in activities)
            {
                var id = $"hw-cx-{act.Kind.IdPrefix()}-{act.ActiveId}";
                if (!seenIds.Add(id)) continue;

                if (act.Status == TodoStatus.Completed
                    && (act.EndDate is not { } end || end < recentEndedCutoff))
                    continue;

                var (displayItem, cacheItem) = CreateActivityPair(id, act, measuredAt, syncedAt);
                items.Add(displayItem);
                forCache.Add(cacheItem);
            }
        }

        // 5. 非作业/考试类的老师与课程公告 → 进入「公告」视图
        var announcements = notices
            .Where(n => !n.IsWorkOrExam)
            .Select(MapAnnouncement)
            .OrderBy(a => a.IsRead)
            .ThenByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();

        return (items, forCache, announcements);
    }

    private static (TodoItem Display, TodoItem ForCache) CreateActivityPair(
        string id,
        ChaoxingApiClient.ChaoxingActivity act,
        DateTimeOffset measuredAt,
        DateTimeOffset anchor)
    {
        var exactDue = act.EndDate;
        var relativeRemaining = exactDue is null ? act.Remaining : null;

        var cacheItem = new TodoItem
        {
            Id = id,
            Kind = TodoKind.Homework,
            Title = act.Title,
            CourseName = act.CourseName,
            Subject = act.CourseName,
            ClassroomId = act.CourseId,
            DueAt = exactDue,
            DeadlineAnchor = exactDue is null && relativeRemaining is not null ? anchor : null,
            RemainingAtSync = relativeRemaining,
            PublishedAt = act.StartDate,
            Status = act.Status,
            PlatformStatusText = act.RawStatus,
            SourceUrl = act.SourceUrl,
        };

        var displayItem = new TodoItem
        {
            Id = id,
            Kind = TodoKind.Homework,
            Title = act.Title,
            CourseName = act.CourseName,
            Subject = act.CourseName,
            ClassroomId = act.CourseId,
            DueAt = exactDue ?? (relativeRemaining is { } r ? measuredAt + r : null),
            DeadlineAnchor = exactDue is null && relativeRemaining is not null ? measuredAt : null,
            RemainingAtSync = relativeRemaining,
            PublishedAt = act.StartDate,
            Status = act.Status,
            PlatformStatusText = act.RawStatus,
            SourceUrl = act.SourceUrl,
        };

        return (displayItem, cacheItem);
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
            Attachments = n.Attachments is { Count: > 0 } ? [.. n.Attachments] : null,
            DetailLoaded = true,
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

    [GeneratedRegex(@"^(?:20\d{2}\s*[-—~]\s*20\d{2}\s*[-—~]?\s*[123]?\s*|20\d{2}\s*[春夏秋冬]\s*|\d{2}\s*[春夏秋冬]\s*)")]
    private static partial Regex SemesterPrefixRegex();

    [GeneratedRegex(@"[（(【\[][^）)\]】]*[）)\]】]")]
    private static partial Regex BracketAnnotationRegex();

    [GeneratedRegex(@"[\s\-_—·.,，。:：/\\]+")]
    private static partial Regex PunctuationAndSpaceRegex();

    [GeneratedRegex(@"(?:iii|iv|ii|[a-d]|[1-4]|i|Ⅰ|Ⅱ|Ⅲ|Ⅳ|一|二|三|四)$")]
    private static partial Regex TrailingLevelRegex();
}
