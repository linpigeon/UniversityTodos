using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 一次同步的结果。
/// <para>
/// 作业以学习日志为主源，完成状态一律以 pub_new_pro 的 leaf_schedules 判定；
/// 公告以通知中心为主源。两者都只是"候选"，真正的待办由界面层按完成状态筛选。
/// </para>
/// </summary>
public sealed class SyncResult
{
    public IReadOnlyList<TodoItem> Homework { get; init; } = [];
    public IReadOnlyList<TodoItem> Announcements { get; init; } = [];
    public int CourseCount { get; init; }
    public int ActivityCount { get; init; }
    public int UnreadNotificationCount { get; init; }
    public DateTimeOffset SyncedAt { get; init; } = DateTimeOffset.Now;
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>本次同步每门课的作业日志签名（供下次增量比对、落盘进 todos.json）。</summary>
    public IReadOnlyDictionary<long, string> CourseSignatures { get; init; } =
        new Dictionary<long, string>();

    /// <summary>
    /// 每门课最近一次走全量路径（章节树+逐条详情）的时间。增量路径不刷新它——
    /// 否则每次同步都刷新 SyncedAt，24 小时全量校验永远不会触发（issue #1）。
    /// </summary>
    public IReadOnlyDictionary<long, DateTimeOffset> CourseFullSyncedAt { get; init; } =
        new Dictionary<long, DateTimeOffset>();

    /// <summary>
    /// 去重合并前的作业列表（每项保留自己的 ClassroomId），供落盘缓存。
    /// 合并会丢课堂归属，被并掉的课程下次就无法增量复用，所以缓存必须用合并前的。
    /// </summary>
    public IReadOnlyList<TodoItem> HomeworkForCache { get; init; } = [];

    /// <summary>
    /// 学习通（超星）条目，供落盘缓存。
    /// <para>
    /// 单独一份的原因：它的 <c>DueAt</c> 是用「同步时刻 + 页面上的相对剩余时间」推出来的，
    /// 缓存里的 <see cref="TodoItem.RemainingAtSync"/> 才是可复原的那一份。
    /// 若只放进 <see cref="HomeworkForCache"/>，冷启动的秒开列表里会永远缺学习通作业
    /// （见 <see cref="TodoCacheStore"/>）。
    /// </para>
    /// </summary>
    public IReadOnlyList<TodoItem> ChaoxingForCache { get; init; } = [];

    /// <summary>
    /// 批改网（pigai.org）条目，供落盘缓存。
    /// 与 <see cref="ChaoxingForCache"/> 同理：不单独存一份的话，冷启动的秒开列表会缺这一路。
    /// </summary>
    public IReadOnlyList<TodoItem> PigaiForCache { get; init; } = [];

    /// <summary>学习通公告与课程通知，供落盘缓存。</summary>
    public IReadOnlyList<TodoItem> ChaoxingAnnouncementsForCache { get; init; } = [];

    /// <summary>
    /// 学习通课程维度的未完成任务点汇总。不是待办条目，单独一条通道
    /// （任务点粒度到小节，拆成逐条待办会把列表淹掉）。
    /// </summary>
    public IReadOnlyList<ChaoxingCourse> ChaoxingCourses { get; init; } = [];

    /// <summary>这次同步里走增量捷径（跳过节点的课程数），仅用于状态展示。</summary>
    public int ReusedCourses { get; init; }

    /// <summary>参与本次同步的已归档课程数（归档班级不在课程列表接口里），仅用于状态展示。</summary>
    public int ArchivedCourses { get; init; }

    /// <summary>从本次课程元数据自动探测到的高校 id（跨校自适应）。</summary>
    public int? DetectedUniversityId { get; init; }

    /// <summary>实际生效的学期标识（当配置学期未命中课程时自动回落至最新学期）。</summary>
    public int? DetectedTerm { get; init; }

    public IEnumerable<TodoItem> PendingHomework =>
        Homework.Where(h => h.Status != TodoStatus.Completed);

    public IEnumerable<TodoItem> CompletedHomework =>
        Homework.Where(h => h.Status == TodoStatus.Completed);
}

public interface ISyncService
{
    /// <param name="previous">上次的缓存（todos.json）。null 或过期则全量同步。</param>
    Task<SyncResult> SyncAsync(TodoCacheFile? previous, IProgress<string>? progress = null, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class SyncService(IYktApi api) : ISyncService
{
    /// <summary>Beijing time; all 雨课堂 timestamps are in this zone regardless of host locale.</summary>
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

    /// <summary>区间外的时间戳视为脏数据（例如 0 或哨兵值）。</summary>
    private static readonly DateTimeOffset MinPlausible = new(2015, 1, 1, 0, 0, 0, Beijing);
    private static readonly DateTimeOffset MaxPlausible = new(2100, 1, 1, 0, 0, 0, Beijing);

    /// <summary>
    /// 缓存超过这个时间就强制全量校验：增量签名只覆盖学习日志，章节树里改截止时间、
    /// 老师删了章节项这类「日志不动」的变更，只能靠周期性全量兜住。
    /// </summary>
    private static readonly TimeSpan FullRevalidateAfter = TimeSpan.FromHours(24);

    public async Task<SyncResult> SyncAsync(TodoCacheFile? previous, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var warnings = new List<string>();

        progress?.Report("正在读取课程列表…");
        var activeCourses = (await api.GetCoursesAsync(ct).ConfigureAwait(false)).ToList();
        var archivedExtra = new List<YktCourse>();

        // 归档班级不在 courses/list 里，但内容接口仍然可用：合并进来，旧学期才能同步。
        // 归档列表读失败只降级（归档课不参与本次同步），不阻断主流程。
        try
        {
            var archived = await api.GetArchivedCoursesAsync(ct).ConfigureAwait(false);
            var known = new HashSet<long>(activeCourses.Select(c => c.ClassroomId));
            archivedExtra = archived.Where(c => known.Add(c.ClassroomId)).ToList();
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException ex)
        {
            warnings.Add($"归档课程读取失败（{ex.Message}），已归档的课程不参与本次同步。");
        }

        var allCourses = new List<YktCourse>(activeCourses.Count + archivedExtra.Count);
        allCourses.AddRange(activeCourses);
        allCourses.AddRange(archivedExtra);

        var (courses, effectiveTerm, archivedInTerm, autoSwitchedTerm) =
            SelectTermCourses(activeCourses, archivedExtra, allCourses, api.Session.Term);

        if (autoSwitchedTerm)
        {
            warnings.Add(effectiveTerm > 0
                ? $"当前设置的学期 {api.Session.Term} 未匹配到课程，已自动切换为最新学期 {effectiveTerm}（共 {courses.Count} 门课）。"
                : $"当前设置的学期 {api.Session.Term} 未匹配到课程，已自动同步在册课程（共 {courses.Count} 门课）。");
        }

        var detectedUniversityId = DetectDominantUniversityId(courses)
                                   ?? DetectDominantUniversityId(allCourses);
        var fallbackUniversityId = detectedUniversityId ?? api.Session.UniversityId;

        var signatures = new Dictionary<long, string>();

        if (courses.Count == 0)
        {
            warnings.Add($"没有找到 {api.Session.Term} 学期的课程（接口共返回 {allCourses.Count} 门）。" +
                         "如果课程确实存在，可能是学期标识需要调整，或课程已被归档。");

            // **不能用空结果覆盖缓存**：接口抖动、学期标识暂时对不上时，
            // 空结果会让用户瞬间丢掉全部待办（下次启动也只剩空缓存）。
            // 保留上一轮的列表与签名，等下次同步纠正。
            return new SyncResult
            {
                Homework = previous is null ? [] : YktOnly(previous.Homework),
                HomeworkForCache = previous is null ? [] : YktOnly(previous.Homework),
                Announcements = previous?.Announcements ?? [],
                CourseCount = 0,
                ActivityCount = 0,
                UnreadNotificationCount = previous?.UnreadNotificationCount ?? 0,
                Warnings = warnings,
                CourseSignatures = previous is null
                    ? signatures
                    : new Dictionary<long, string>(previous.CourseSignatures),
                CourseFullSyncedAt = previous is null
                    ? []
                    : new Dictionary<long, DateTimeOffset>(previous.CourseFullSyncedAt),
                ArchivedCourses = archivedInTerm,
            };
        }

        // 全量校验时间戳从上次缓存继承：只有走全量路径的课程才刷新它；
        // 缓存里缺某门课的时间戳（旧缓存）→ 该课自动走全量校验。
        var fullSyncedAt = previous?.CourseFullSyncedAt is { } prev
            ? new Dictionary<long, DateTimeOffset>(prev)
            : new Dictionary<long, DateTimeOffset>();

        var homework = new List<TodoItem>();
        var announcements = new List<TodoItem>();
        var prevAnnouncementsById = previous?.Announcements is { Count: > 0 }
            ? previous.Announcements
                .GroupBy(a => a.Id)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal)
            : null;
        var activityCount = 0;
        var reusedCourses = 0;

        for (var i = 0; i < courses.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var course = courses[i];
            var courseUvId = course.EffectiveUniversityId > 0 ? course.EffectiveUniversityId : fallbackUniversityId;
            progress?.Report($"正在读取课程 {i + 1}/{courses.Count}：{Trim(course.Name)}");

            List<YktActivity> activities;
            try
            {
                activities = (await api.GetLearnLogsAsync(course.ClassroomId, courseUvId, ct).ConfigureAwait(false)).ToList();
            }
            catch (YktAuthExpiredException)
            {
                throw;
            }
            catch (YktApiException ex)
            {
                warnings.Add($"{Trim(course.Name)}：学习日志读取失败（{ex.Message}）");

                // 本次读不到不等于这些作业消失了：把上一轮缓存里**本课**的作业原样带进结果，
                // 否则一次超时/500 就会让这门课的作业从列表与 todos.json 一起消失，
                // 直到下一次该课成功同步（自动同步默认 30 分钟）。
                // 不写签名 → 下次同步仍会走全量，不会把缺失当成「没变化」。
                if (previous is not null)
                {
                    homework.AddRange(previous.Homework.Where(
                        h => h.ClassroomId == course.ClassroomId && IsYktItem(h)));
                }
                continue;
            }

            activityCount += activities.Count;

            // 公告直接来自学习日志：type=9，hasRead 是唯一可靠的未读信号。
            foreach (var act in activities.Where(a => a.Type == YktActivityType.Announcement))
            {
                // 公告详情页的 notice id 取学习日志 type=9 的 courseware_id。
                // 依据：本机离线学习日志样本 26109213 的 type=9 条目
                // id=33917170、courseware_id="9004135"；前端 studentLog 对 type=9 的
                // 跳转同样取 tableData.courseware_id。日志自身的 id 与通知中心
                // notify_id 都不是这个身份。
                var noticeId = PositiveId(act.CoursewareId);
                var annId = $"ann-{course.ClassroomId}-{act.Id}";
                TodoItem? prevAnn = null;
                prevAnnouncementsById?.TryGetValue(annId, out prevAnn);

                announcements.Add(new TodoItem
                {
                    Id = annId,
                    Kind = TodoKind.Announcement,
                    Title = act.Title,
                    CourseName = course.Name,
                    Subject = course.Course?.Name,
                    ClassroomId = course.ClassroomId,
                    PublishedAt = FromUnixMs(act.CreateTime.OrZero),
                    Status = TodoStatus.Unknown,
                    IsRead = act.HasRead ?? false,
                    // 保留此前按需加载并缓存的正文与附件，避免日常同步覆盖掉。
                    Note = prevAnn is { DetailLoaded: true } ? prevAnn.Note : null,
                    Attachments = prevAnn is { DetailLoaded: true, Attachments.Count: > 0 } ? [.. prevAnn.Attachments] : null,
                    DetailLoaded = prevAnn?.DetailLoaded ?? false,
                    // 落盘 noticeId：下次冷启动可据此重建深链，不依赖链接字符串。
                    NoticeId = noticeId,
                    // 拿不到合法 courseware_id 时回落课程日志页，不拿日志 id 猜。
                    SourceUrl = noticeId is { } id
                        ? YktUrls.Notice(course.ClassroomId, id, api.Session.BaseUrl)
                        : YktUrls.CourseLog(course.ClassroomId, courseUvId, api.Session.BaseUrl),
                });
            }

            var homeworkActivities = activities
                .Where(a => a.Type is YktActivityType.ExamHomework or YktActivityType.ChapterHomework or YktActivityType.ChapterExam)
                .ToList();

            // 签名覆盖作业推导的全部日志侧输入（id/类型/标题/发布时间/leaf_id/截止时间），
            // 签名相同 ⇒ 这门课的作业身份、标题、截止时间不可能变。
            signatures[course.ClassroomId] = SignatureOf(homeworkActivities);

            if (homeworkActivities.Count == 0) continue;

            // 增量捷径：签名未变、缓存里有这门课的作业、且距上次全量校验未超时 →
            // 跳过章节树与逐条详情（请求数的大头），只拉一次完成进度校验已有项目的状态。
            // 缺全量时间戳（旧缓存）或超时（默认 24h）都自动落回全量路径（issue #1）。
            if (previous is not null
                && previous.CourseSignatures.TryGetValue(course.ClassroomId, out var oldSignature)
                && oldSignature == signatures[course.ClassroomId]
                && fullSyncedAt.TryGetValue(course.ClassroomId, out var lastFull)
                && lastFull > DateTimeOffset.Now - FullRevalidateAfter)
            {
                var cached = previous.Homework
                    .Where(h => h.ClassroomId == course.ClassroomId)
                    .ToList();
                if (cached.Count > 0)
                {
                    // 旧缓存没有 Subject 字段，按本次课程信息回填（零额外请求）。
                    foreach (var item in cached)
                        item.Subject ??= course.Course?.Name;

                    // 缓存项的链接按本次新日志重建：深链规则是后加的，旧缓存里还是课程页。
                    // 日志是每次同步必拉的，这里零额外请求。按归一化标题配对——
                    // 稳定 Id 的尾段是章节树 id，与日志 id 不同族，按 id 配对会漏。
                    var byTitle = new Dictionary<string, YktActivity>(StringComparer.Ordinal);
                    foreach (var a in homeworkActivities) byTitle[Normalize(a.Title)] = a;
                    foreach (var item in cached)
                    {
                        if (byTitle.TryGetValue(Normalize(item.Title), out var act))
                            item.SourceUrl = HomeworkUrl(act, course, courseUvId, api.Session.BaseUrl, LeafIdOf(item));
                    }

                    await RefreshStatusOnly(course, courseUvId, cached, warnings, ct).ConfigureAwait(false);
                    homework.AddRange(cached);
                    reusedCourses++;
                    continue;
                }
            }

            // 完成状态：唯一的权威来源。
            IReadOnlyDictionary<string, YktLeafProgress> progressMap =
                new Dictionary<string, YktLeafProgress>();
            try
            {
                progressMap = await api.GetProgressAsync(course.ClassroomId, courseUvId, ct).ConfigureAwait(false);
            }
            catch (YktAuthExpiredException)
            {
                throw;
            }
            catch (YktApiException ex)
            {
                warnings.Add($"{Trim(course.Name)}：完成进度读取失败，这些作业的状态将显示为「未知」（{ex.Message}）");
            }

            // 章节树有两个用途：给试卷类作业（type=5）补截止时间，以及把日志里的
            // leaf_id 归一到「章节项 id」。
            //
            // 实测要点：leaf_schedules 的键、以及 /leaf_info/{room}/{id}/ 的 {id}，
            // 用的都是章节项的 `id`，而不是 `leafinfo_id`（后者是另一个体系的 id，
            // 拿它去查会得到 "Objects does not exist."，用它当 leaf_schedules 的键
            // 则一律查不到 → 完成状态全部退化成「未知」）。
            Dictionary<string, YktLeafInfo> tree = new(StringComparer.Ordinal);
            var chaptersOk = true;
            try
            {
                var chapters = await api.GetChaptersAsync(course.ClassroomId, courseUvId, ct).ConfigureAwait(false);
                foreach (var leaf in chapters.SelectMany(c => c.SectionLeafList ?? []))
                {
                    if (!string.IsNullOrEmpty(leaf.Name)) tree[Normalize(leaf.Name)] = leaf;
                }
            }
            catch (YktAuthExpiredException)
            {
                throw;
            }
            catch (YktApiException ex)
            {
                chaptersOk = false;
                warnings.Add($"{Trim(course.Name)}：章节树读取失败，截止时间与完成状态可能缺失（{ex.Message}）");
            }

            foreach (var act in homeworkActivities)
            {
                ct.ThrowIfCancellationRequested();

                long? leafId = act.Content?.LeafId;
                long deadlineMs = act.Content?.ScoreDeadlineRaw.OrZero ?? 0;

                // 按标题对齐章节项：type=5 的日志没有内容体，只能这样找；
                // 其他类型用于校正 leaf_id 并补齐章节树里更权威的截止时间。
                if (tree.TryGetValue(Normalize(act.Title), out var node))
                {
                    leafId = node.Id;
                    if (node.ScoreDeadline.OrZero > 0) deadlineMs = node.ScoreDeadline.OrZero;
                }

                DateTimeOffset? published = FromUnixMs(act.CreateTime.OrZero);

                if (leafId is { } lid && lid > 0)
                {
                    // leaf_info 提供发布时间；拿不到就退回日志时间。
                    try
                    {
                        var detail = await api.GetLeafDetailAsync(course.ClassroomId, lid, ct).ConfigureAwait(false);
                        if (detail is { } d2)
                        {
                            if (d2.PublishTime.OrZero > 0) published = FromUnixMs(d2.PublishTime.OrZero);
                            if (deadlineMs <= 0 && d2.ScoreDeadline.OrZero > 0) deadlineMs = d2.ScoreDeadline.OrZero;
                        }
                    }
                    catch (YktAuthExpiredException)
                    {
                        throw;
                    }
                    catch (YktApiException)
                    {
                        // 详情失败不影响主流程，发布时间退回日志时间。
                    }
                }

                var (status, done, total, score) = Judge(leafId, progressMap);

                homework.Add(new TodoItem
                {
                    Id = $"hw-{course.ClassroomId}-{leafId?.ToString() ?? act.Id.ToString()}",
                    Kind = TodoKind.Homework,
                    Title = act.Title,
                    CourseName = course.Name,
                    Subject = course.Course?.Name,
                    ClassroomId = course.ClassroomId,
                    DueAt = FromUnixMs(deadlineMs),
                    PublishedAt = published,
                    Status = status,
                    Done = done,
                    Total = total,
                    Score = score,
                    // 直达作业页：试卷类（type=5）用日志 courseware_id；
                    // 章节作业（type=19）用 leaf_id + sku_id（studentLog 前端路由先拿 leaf_id 查 leaf_info）；
                    // 章节测验（type=20）用 leaf_type_id + leaf_id。拿不到就回落课程日志页。
                    SourceUrl = HomeworkUrl(act, course, courseUvId, api.Session.BaseUrl, leafId),
                });
            }

            // 这门课走了全量路径（章节树 + 逐条详情）：记录时间戳。
            // 增量路径不触碰它，24h 全量校验才真的会周期触发。
            //
            // **章节树失败时不能记录**：试卷类作业（type=5）的截止时间只来自章节树，
            // 记了时间戳意味着接下来 24 小时都走增量、不会再拉树，这门考试会一整天
            // 没有截止时间（用户也就收不到截止提醒）。留空 → 下次同步重新全量。
            if (chaptersOk) fullSyncedAt[course.ClassroomId] = DateTimeOffset.Now;
        }

        // 未读总数仅用于展示角标，失败不影响主流程。
        var unread = 0;
        try
        {
            unread = await api.GetUnreadCountAsync(ct).ConfigureAwait(false);
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException ex)
        {
            warnings.Add($"未读总数读取失败：{ex.Message}");
        }

        // 去重只按含课堂身份的稳定 Id：同一课堂对同一作业的重复日志会合并，
        // 但不推测跨课堂等价关系——不同课堂里同名同截止时间的作业是各自独立的
        // 作答记录，按「标题+截止时间」误合并会丢掉其中一门课的进度（issue #1）。
        var merged = homework
            .GroupBy(h => h.Id)
            .Select(g => g
                .OrderBy(x => x.Status == TodoStatus.Completed ? 1 : 0)
                .ThenBy(x => x.CourseName.Length)
                .First())
            .ToList();

        return new SyncResult
        {
            Homework = merged,
            HomeworkForCache = homework,
            Announcements = announcements
                .GroupBy(a => a.Id)
                .Select(g => g.First())
                .OrderByDescending(a => a.PublishedAt)
                .ToList(),
            CourseCount = courses.Count,
            ActivityCount = activityCount,
            UnreadNotificationCount = unread,
            Warnings = warnings,
            CourseSignatures = signatures,
            CourseFullSyncedAt = fullSyncedAt,
            ReusedCourses = reusedCourses,
            ArchivedCourses = archivedInTerm,
            DetectedUniversityId = detectedUniversityId,
            DetectedTerm = effectiveTerm > 0 ? effectiveTerm : null,
        };
    }

    /// <summary>
    /// 学期选课（跨校自适应）：
    /// 优先按配置学期精确筛选；若配置为 0（自动）或配置学期未匹配到任何课程（但接口返回了课程），
    /// 自动回落至在册课程里的最新学期（若全部为 0 学期则同步全部在册课程）。
    /// 当接口本身返回 0 门课时保持空列表，确保不误清缓存。
    /// </summary>
    private static (List<YktCourse> Courses, int EffectiveTerm, int ArchivedInTerm, bool AutoSwitched)
        SelectTermCourses(
            List<YktCourse> activeCourses,
            List<YktCourse> archivedExtra,
            List<YktCourse> allCourses,
            int configuredTerm)
    {
        if (allCourses.Count == 0)
            return ([], configuredTerm, 0, false);

        if (configuredTerm > 0)
        {
            var exact = allCourses.Where(c => c.Term == configuredTerm).ToList();
            if (exact.Count > 0)
                return (exact, configuredTerm, archivedExtra.Count(c => c.Term == configuredTerm), false);
        }

        // 在册课程优先；全空时再看归档课程。
        var pool = activeCourses.Count > 0 ? activeCourses : archivedExtra;
        var latestTerm = pool.Where(c => c.Term > 0).Select(c => c.Term).DefaultIfEmpty(0).Max();
        if (latestTerm > 0)
        {
            var matched = allCourses.Where(c => c.Term == latestTerm).ToList();
            return (matched, latestTerm, archivedExtra.Count(c => c.Term == latestTerm), configuredTerm > 0);
        }

        // 所有课程均未标学期（term=0）：同步全部在册（或归档）课程。
        var archivedCount = activeCourses.Count > 0 ? 0 : archivedExtra.Count;
        return (pool.ToList(), 0, archivedCount, configuredTerm > 0);
    }

    private static int? DetectDominantUniversityId(IEnumerable<YktCourse> courses)
    {
        var id = courses
            .Select(c => c.EffectiveUniversityId)
            .Where(uv => uv > 0)
            .GroupBy(uv => uv)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();
        return id > 0 ? id : null;
    }

    /// <summary>把日志的 courseware_id 解析为正数 id；缺失、非数字或不为正数时返回 null。</summary>
    private static long? PositiveId(string? raw)
        => long.TryParse(raw, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>
    /// 作业的直达链接。试卷类（type=5）用日志的 courseware_id（用户实测直达答题页）；
    /// 章节作业（type=19）用章节叶子 id（<paramref name="resolvedLeafId"/> 或 <c>content.leaf_id</c>）+ <c>content.sku_id</c>
    /// 走 <c>/v2/web/cloud/student/exercise/{cid}/{leafId}/{skuId}</c>（前端组件会据此先调 <c>get_leaf_info</c>）；
    /// 章节测验（type=20）用 <c>content.leaf_type_id</c> + <c>leaf_id</c> 走 <c>/v2/web/exam/{cid}/{leafTypeId}?leaf_id={leafId}</c>。
    /// 拿不到就回落课程日志页。
    /// </summary>
    private static string HomeworkUrl(
        YktActivity act, YktCourse course, int universityId, string? baseUrl, long? resolvedLeafId = null)
    {
        if (act.Type == YktActivityType.ExamHomework
            && long.TryParse(act.CoursewareId, CultureInfo.InvariantCulture, out var examId)
            && examId > 0)
            return YktUrls.Exam(course.ClassroomId, examId, baseUrl);

        if (act.Type == YktActivityType.ChapterHomework
            && (resolvedLeafId ?? act.Content?.LeafId) is { } leafId && leafId > 0
            && act.Content?.SkuId is { } skuId && skuId > 0)
            return YktUrls.Exercise(course.ClassroomId, leafId, skuId, baseUrl);

        if (act.Type == YktActivityType.ChapterExam
            && act.Content?.LeafTypeId is { } chapterExamId && chapterExamId > 0)
            return YktUrls.ChapterExam(course.ClassroomId, chapterExamId, resolvedLeafId ?? act.Content?.LeafId, baseUrl);

        return YktUrls.CourseLog(course.ClassroomId, universityId, baseUrl);
    }

    /// <summary>
    /// 增量捷径里的「轻量校验」：只拉完成进度（每课 1 个请求），
    /// 就地刷新缓存项的完成状态/进度/成绩。作业的叶子 id 从稳定 Id（hw-{classroomId}-{leafId}）解析。
    /// </summary>
    private async Task RefreshStatusOnly(
        YktCourse course, int universityId, List<TodoItem> cached, List<string> warnings, CancellationToken ct)
    {
        IReadOnlyDictionary<string, YktLeafProgress> progressMap;
        try
        {
            progressMap = await api.GetProgressAsync(course.ClassroomId, universityId, ct).ConfigureAwait(false);
        }
        catch (YktAuthExpiredException)
        {
            throw;
        }
        catch (YktApiException ex)
        {
            // 校验失败就保留缓存里的旧状态，不影响展示。
            warnings.Add($"{Trim(course.Name)}：完成状态校验失败，沿用缓存（{ex.Message}）");
            return;
        }

        foreach (var item in cached)
        {
            var (status, done, total, score) = Judge(LeafIdOf(item), progressMap);
            item.Status = status;
            item.Done = done;
            item.Total = total;
            item.Score = score;
        }
    }

    /// <summary>从稳定 Id（hw-{classroomId}-{leafId}）解析叶子 id；解析失败返回 null（判 Unknown）。</summary>
    private static long? LeafIdOf(TodoItem item)
    {
        var tail = item.Id[(item.Id.LastIndexOf('-') + 1)..];
        return long.TryParse(tail, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>作业日志条的增量签名：覆盖作业推导的全部日志侧输入字段。</summary>
    private static string SignatureOf(List<YktActivity> homeworkActivities)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var a in homeworkActivities.OrderBy(x => x.Id))
        {
            sb.Append(a.Id).Append('|')
              .Append(a.Type).Append('|')
              .Append(Normalize(a.Title)).Append('|')
              .Append(a.CreateTime.OrZero).Append('|')
              .Append(a.Content?.LeafId?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('|')
              .Append(a.Content?.ScoreDeadlineRaw.OrZero ?? 0).Append(';');
        }
        return Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// 判定完成状态。
    /// 实测 leaf_schedules 的值有两种形态：数字（该 leaf 无作答内容）或对象。
    /// 数字形态在实测中无法区分「未开始」与「已完成」，因此报 Unknown 而不是猜。
    /// </summary>
    private static (TodoStatus Status, int? Done, int? Total, double? Score) Judge(
        long? leafId,
        IReadOnlyDictionary<string, YktLeafProgress> map)
    {
        if (leafId is not { } id) return (TodoStatus.Unknown, null, null, null);
        if (!map.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var p)) return (TodoStatus.Unknown, null, null, null);
        if (p.IsBareNumber) return (TodoStatus.Unknown, null, null, null);

        var status = p switch
        {
            { Done: 0 } => TodoStatus.NotStarted,
            { Total: { } t, Done: { } d } when d < t => TodoStatus.InProgress,
            { Total: { } t2, Done: { } d2 } when d2 >= t2 => TodoStatus.Completed,
            // total 为 0/空（题目尚未组卷）时，done=0 已经在上面的分支处理，
            // 其余情况按已完成处理——与雨课堂页面一致。
            _ => TodoStatus.Completed,
        };

        return (status, p.Done, p.Total, p.Score);
    }

    private static DateTimeOffset? FromUnixMs(long ms)
    {
        if (ms <= 0) return null;
        DateTimeOffset value;
        try
        {
            value = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Beijing);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        return value < MinPlausible || value > MaxPlausible ? null : value;
    }

    private static string Trim(string name) => name.Length <= 18 ? name : name[..18] + "…";

    /// <summary>
    /// 缓存里属于雨课堂的作业。
    /// <para>
    /// 旧版本曾把学习通/批改网条目也写进 <c>TodoCacheFile.Homework</c>，
    /// 而这两路本来就有各自的缓存字段。回填旧缓存时必须排除，否则会把它们
    /// 重复带进本次结果（冷启动首屏出现两份的同一个根因）。
    /// </para>
    /// </summary>
    private static List<TodoItem> YktOnly(IEnumerable<TodoItem> items) => items.Where(IsYktItem).ToList();

    private static bool IsYktItem(TodoItem item) =>
        !item.Id.StartsWith("hw-cx-", StringComparison.Ordinal)
        && !item.Id.StartsWith("hw-pg-", StringComparison.Ordinal);

    /// <summary>
    /// 标题归一化，用于日志与章节树的匹配。
    /// 两侧可能出现全角/半角空白或多余空格的差异，直接比较会漏配。
    /// </summary>
    private static string Normalize(string title) =>
        title.Trim().Replace('\u3000', ' ').Replace("  ", " ");
}
