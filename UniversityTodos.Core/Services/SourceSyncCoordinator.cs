using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

internal enum ExtraSourceState
{
    NotLoggedIn,
    Success,
    Failed,
}

internal sealed record SourceSyncBatch(
    SyncResult Result,
    bool ChaoxingAuthExpired,
    bool PigaiAuthExpired,
    YktAuthExpiredException? YktAuthFailure = null);

internal sealed record ChaoxingSyncOutcome(
    IReadOnlyList<TodoItem> Items,
    IReadOnlyList<TodoItem> ForCache,
    IReadOnlyList<TodoItem> Announcements,
    IReadOnlyList<ChaoxingCourse> Courses,
    ExtraSourceState State,
    bool AuthExpired,
    IReadOnlyList<string> Warnings);

internal sealed record PigaiSyncOutcome(
    IReadOnlyList<TodoItem> Items,
    ExtraSourceState State,
    bool AuthExpired,
    IReadOnlyList<string> Warnings);

internal sealed class SourceSyncDependencies
{
    public Func<IYktApi?, TodoCacheFile?, IProgress<string>?, CancellationToken, Task<SyncResult>>? Ykt { get; init; }
    public Func<string?, TodoCacheFile?, DateTimeOffset, CancellationToken, Task<ChaoxingSyncOutcome>>? Chaoxing { get; init; }
    public Func<string?, CancellationToken, Task<PigaiSyncOutcome>>? Pigai { get; init; }
}

internal static class SourceSyncCoordinator
{
    public static async Task<SourceSyncBatch> SyncAsync(
        IYktApi? api,
        TodoCacheFile? previousCache,
        string? chaoxingCookie,
        string? pigaiCookie,
        IProgress<string>? progress,
        CancellationToken ct,
        SourceSyncDependencies? dependencies = null,
        IReadOnlyCollection<string>? timetableCourseNames = null)
    {
        var yktTask = SyncYktAsync(api, previousCache, progress, ct, dependencies?.Ykt);
        var chaoxingTask = dependencies?.Chaoxing is { } chaoxingSync
            ? chaoxingSync(chaoxingCookie, previousCache, DateTimeOffset.Now, ct)
            : SyncChaoxingAsync(chaoxingCookie, previousCache, DateTimeOffset.Now, timetableCourseNames, ct);
        var pigaiTask = dependencies?.Pigai is { } pigaiSync
            ? pigaiSync(pigaiCookie, ct)
            : SyncPigaiAsync(pigaiCookie, ct);

        await Task.WhenAll(yktTask, chaoxingTask, pigaiTask).ConfigureAwait(false);

        var (yktResult, yktAuthFailure) = yktTask.Result;
        var chaoxing = chaoxingTask.Result;
        var pigai = pigaiTask.Result;
        var warnings = chaoxing.Warnings.Concat(pigai.Warnings).ToList();
        var result = MergeExtraSources(
            yktResult,
            previousCache,
            chaoxing.Items,
            chaoxing.ForCache,
            chaoxing.Announcements,
            chaoxing.Courses,
            chaoxing.State,
            pigai.Items,
            pigai.State,
            warnings);

        return new SourceSyncBatch(result, chaoxing.AuthExpired, pigai.AuthExpired, yktAuthFailure);
    }

    private static async Task<(SyncResult Result, YktAuthExpiredException? AuthFailure)> SyncYktAsync(
        IYktApi? api,
        TodoCacheFile? previousCache,
        IProgress<string>? progress,
        CancellationToken ct,
        Func<IYktApi?, TodoCacheFile?, IProgress<string>?, CancellationToken, Task<SyncResult>>? overrideSync)
    {
        try
        {
            var result = overrideSync is not null
                ? await overrideSync(api, previousCache, progress, ct).ConfigureAwait(false)
                : api is null
                    ? new SyncResult()
                    : await new SyncService(api).SyncAsync(previousCache, progress, ct).ConfigureAwait(false);
            return (result, null);
        }
        catch (YktAuthExpiredException ex)
        {
            // 真实网络路径下遇到单次 401/401000 先做一次轻量延迟复核，避免网关瞬时抖动把有效会话误判为失效。
            if (api is not null && overrideSync is null)
            {
                try
                {
                    await Task.Delay(1200, ct).ConfigureAwait(false);
                    _ = await api.GetCoursesAsync(ct).ConfigureAwait(false);
                    var retryResult = await new SyncService(api).SyncAsync(previousCache, progress, ct).ConfigureAwait(false);
                    return (retryResult, null);
                }
                catch (YktAuthExpiredException confirmed)
                {
                    ex = confirmed;
                }
                catch (YktApiException)
                {
                    // 复核遇到非鉴权网络错误时，仍保留首次鉴权异常由上层处理。
                }
            }

            // 雨课堂 401 时不中断另外两源的并发同步，并保留雨课堂既有缓存以免页面闪烁空白。
            return (BuildCachedYktFallback(previousCache), ex);
        }
    }

    private static SyncResult BuildCachedYktFallback(TodoCacheFile? previousCache)
    {
        if (previousCache is null) return new SyncResult();
        return new SyncResult
        {
            Homework = previousCache.Homework.ToList(),
            HomeworkForCache = previousCache.Homework.ToList(),
            Announcements = previousCache.Announcements.ToList(),
            CourseCount = previousCache.CourseCount,
            ActivityCount = previousCache.ActivityCount,
            UnreadNotificationCount = previousCache.UnreadNotificationCount,
            SyncedAt = DateTimeOffset.Now,
            CourseSignatures = new Dictionary<long, string>(previousCache.CourseSignatures),
            CourseFullSyncedAt = new Dictionary<long, DateTimeOffset>(previousCache.CourseFullSyncedAt),
        };
    }

    private static async Task<ChaoxingSyncOutcome> SyncChaoxingAsync(
        string? cookie,
        TodoCacheFile? previousCache,
        DateTimeOffset syncedAt,
        IReadOnlyCollection<string>? timetableCourseNames,
        CancellationToken ct)
    {
        if (cookie is null) return new([], [], [], [], ExtraSourceState.NotLoggedIn, false, []);

        try
        {
            var options = timetableCourseNames is { Count: > 0 }
                ? new ChaoxingSyncOptions(TimetableCourseNames: timetableCourseNames)
                : null;
            var full = await ChaoxingSyncService.SyncAllAsync(
                cookie, syncedAt, previousCache?.ChaoxingCourses, options, null, ct).ConfigureAwait(false);
            return new(full.Items, full.ForCache, full.Announcements, full.Courses,
                ExtraSourceState.Success, false, full.Warnings);
        }
        catch (ChaoxingAuthExpiredException)
        {
            return new([], [], [], [], ExtraSourceState.Failed, true, ["学习通登录态已失效，请重新登录。"]);
        }
        catch (ChaoxingApiException ex)
        {
            return new([], [], [], [], ExtraSourceState.Failed, false, [$"学习通同步失败：{ex.Message}"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new([], [], [], [], ExtraSourceState.Failed, false, [$"学习通同步失败：{ex.Message}"]);
        }
    }

    private static async Task<PigaiSyncOutcome> SyncPigaiAsync(string? cookie, CancellationToken ct)
    {
        if (cookie is null) return new([], ExtraSourceState.NotLoggedIn, false, []);

        try
        {
            var items = await PigaiSyncService.SyncAsync(cookie, ct).ConfigureAwait(false);
            PigaiSessionHelper.Log($"sync: 批改网返回 {items.Count} 条未完成作文");
            return new(items.ToList(), ExtraSourceState.Success, false, []);
        }
        catch (PigaiAuthExpiredException)
        {
            PigaiSessionHelper.Log("sync: 批改网登录态已失效");
            return new([], ExtraSourceState.Failed, true, ["批改网登录态已失效，请重新登录。"]);
        }
        catch (PigaiApiException ex)
        {
            PigaiSessionHelper.Log($"sync: 批改网同步失败 {ex.Message}");
            return new([], ExtraSourceState.Failed, false, [$"批改网同步失败：{ex.Message}"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            PigaiSessionHelper.Log($"sync: 批改网同步异常 {ex.GetType().Name}: {ex.Message}");
            return new([], ExtraSourceState.Failed, false, [$"批改网同步失败：{ex.Message}"]);
        }
    }

    internal static SyncResult MergeExtraSources(
        SyncResult result,
        TodoCacheFile? previousCache,
        IReadOnlyList<TodoItem> cxItems,
        IReadOnlyList<TodoItem> cxForCache,
        IReadOnlyList<ChaoxingCourse> cxCourses,
        ExtraSourceState cxState,
        IReadOnlyList<TodoItem> pgItems,
        ExtraSourceState pgState,
        IReadOnlyList<string> extraWarnings)
        => MergeExtraSources(result, previousCache, cxItems, cxForCache, [], cxCourses, cxState, pgItems, pgState, extraWarnings);

    internal static SyncResult MergeExtraSources(
        SyncResult result,
        TodoCacheFile? previousCache,
        IReadOnlyList<TodoItem> cxItems,
        IReadOnlyList<TodoItem> cxForCache,
        IReadOnlyList<TodoItem> cxAnnouncements,
        IReadOnlyList<ChaoxingCourse> cxCourses,
        ExtraSourceState cxState,
        IReadOnlyList<TodoItem> pgItems,
        ExtraSourceState pgState,
        IReadOnlyList<string> extraWarnings)
    {
        static IReadOnlyList<T> Pick<T>(
            ExtraSourceState state, IReadOnlyList<T> fresh, IReadOnlyList<T>? previous) =>
            state == ExtraSourceState.Success ? fresh : previous ?? [];

        var cxDisplay = Pick(cxState, cxItems, previousCache?.Chaoxing);
        var cxCache = Pick(cxState, cxForCache, previousCache?.Chaoxing);
        var cxAnnDisplay = Pick(cxState, cxAnnouncements, previousCache?.ChaoxingAnnouncements);
        var cxCourseList = Pick(cxState, cxCourses, previousCache?.ChaoxingCourses);
        var pgDisplay = Pick(pgState, pgItems, previousCache?.Pigai);

        var mergedAnnouncements = result.Announcements
            .Concat(cxAnnDisplay)
            .DistinctBy(a => a.Id)
            .OrderBy(a => a.IsRead)
            .ThenByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
            .ToList();

        return new SyncResult
        {
            Homework = result.Homework.Concat(cxDisplay).Concat(pgDisplay).ToList(),
            HomeworkForCache = result.HomeworkForCache,
            ChaoxingForCache = cxCache,
            ChaoxingAnnouncementsForCache = cxAnnDisplay,
            PigaiForCache = pgDisplay,
            ChaoxingCourses = cxCourseList,
            Announcements = mergedAnnouncements,
            CourseCount = result.CourseCount,
            ActivityCount = result.ActivityCount,
            UnreadNotificationCount = result.UnreadNotificationCount,
            SyncedAt = result.SyncedAt,
            Warnings = result.Warnings.Concat(extraWarnings).ToList(),
            CourseSignatures = result.CourseSignatures,
            CourseFullSyncedAt = result.CourseFullSyncedAt,
            ReusedCourses = result.ReusedCourses,
            ArchivedCourses = result.ArchivedCourses,
        };
    }
}
