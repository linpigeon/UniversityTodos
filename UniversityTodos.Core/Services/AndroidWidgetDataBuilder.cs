using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>课表小组件单节课的状态。</summary>
public enum WidgetClassState
{
    Upcoming = 0,
    Ongoing = 1,
    Finished = 2,
}

/// <summary>课表桌面小组件的一行展示数据。</summary>
public sealed record ScheduleWidgetRow(
    string SessionId,
    string Name,
    string Location,
    string StartTime,
    string EndTime,
    string AccentHex,
    WidgetClassState State,
    string StateBadge);

/// <summary>课表桌面小组件的完整快照（纯数据，不含任何平台 UI 类型）。</summary>
public sealed record ScheduleWidgetSnapshot(
    int DayOffset,
    string Title,
    string HeaderSubtitle,
    string ToggleButtonText,
    IReadOnlyList<ScheduleWidgetRow> Rows,
    int TotalCount,
    int HiddenCount,
    string EmptyTitle,
    string EmptySubtitle,
    string FooterText,
    bool IsFallbackNoTermStart,
    DateTimeOffset GeneratedAt);

/// <summary>待办桌面小组件的一行展示数据。</summary>
public sealed record TodoWidgetRow(
    string Id,
    string DisplayTitle,
    string MetaText,
    string DueText,
    string SourceLabel,
    string AccentHex,
    bool IsOverdue,
    bool IsStarred);

/// <summary>待办桌面小组件的完整快照（纯数据，不含任何平台 UI 类型）。</summary>
public sealed record TodoWidgetSnapshot(
    string Title,
    string SummaryBadge,
    string OverdueBadge,
    int TotalPendingCount,
    int OverdueCount,
    IReadOnlyList<TodoWidgetRow> Rows,
    int HiddenCount,
    string EmptyTitle,
    string EmptySubtitle,
    string FooterText,
    DateTimeOffset GeneratedAt);

/// <summary>「下节课 (2×2)」小尺寸桌面小组件快照。</summary>
public sealed record NextClassWidgetSnapshot(
    bool HasClass,
    bool IsTomorrow,
    WidgetClassState State,
    string StatusBadge,
    string CourseName,
    string TimeRange,
    string Location,
    string AccentHex,
    string FooterText,
    DateTimeOffset GeneratedAt);

/// <summary>
/// 安卓桌面小组件（AppWidget）的纯数据引擎与直接勾选服务。
/// <para>
/// 刻意放在 <c>UniversityTodos.Core</c> 中且不引用任何 Avalonia / Android UI 类型：
/// 1) 安卓 <c>AppWidgetProvider</c> 后台刷新时直接读取明文 JSON 缓存，冷启动零 UI 负担；
/// 2) 全部展开、裁剪、优先级排序与勾选持久化均可在桌面端 <c>--jsoncheck</c> 中离线单测。
/// </para>
/// </summary>
public static class AndroidWidgetDataBuilder
{
    public const int MaxScheduleRows = 4;
    public const int MaxTodoRows = 4;
    public const int MaxScrollableTodoRows = 30;

    /// <summary>从本地数据目录读取课表与设置，构建今日（0）或明日（1）课表小组件快照。</summary>
    public static async Task<ScheduleWidgetSnapshot> LoadScheduleSnapshotAsync(
        int dayOffset = 0,
        DateTimeOffset? now = null,
        string? dataDir = null,
        CancellationToken ct = default)
    {
        var scheduleStore = new ScheduleStore(dataDir);
        var schedule = await scheduleStore.LoadAsync(ct).ConfigureAwait(false);
        var settings = LoadSettingsFromDirectory(dataDir);
        return BuildScheduleSnapshot(schedule, settings, now ?? DateTimeOffset.Now, dayOffset);
    }

    /// <summary>从本地数据目录读取课表与设置，构建 2×2「下节课」小组件快照。</summary>
    public static async Task<NextClassWidgetSnapshot> LoadNextClassSnapshotAsync(
        DateTimeOffset? now = null,
        string? dataDir = null,
        CancellationToken ct = default)
    {
        var scheduleStore = new ScheduleStore(dataDir);
        var schedule = await scheduleStore.LoadAsync(ct).ConfigureAwait(false);
        var settings = LoadSettingsFromDirectory(dataDir);
        return BuildNextClassSnapshot(schedule, settings, now ?? DateTimeOffset.Now);
    }

    /// <summary>纯函数：构建 2×2「下节课」小组件快照（优先当前上课中 → 今日下节 → 明日首节 → 无课空态）。</summary>
    public static NextClassWidgetSnapshot BuildNextClassSnapshot(
        ScheduleFile? schedule,
        AppSettings? settings,
        DateTimeOffset now)
    {
        schedule ??= new ScheduleFile();
        settings ??= new AppSettings();

        var todaySnap = BuildScheduleSnapshot(schedule, settings, now, dayOffset: 0);
        var tomorrowSnap = BuildScheduleSnapshot(schedule, settings, now, dayOffset: 1);

        var activeRow = todaySnap.Rows.FirstOrDefault(r => r.State == WidgetClassState.Ongoing)
                        ?? todaySnap.Rows.FirstOrDefault(r => r.State == WidgetClassState.Upcoming);
        if (activeRow is not null)
        {
            var remainingToday = todaySnap.Rows.Count(r => r.State != WidgetClassState.Finished) + todaySnap.HiddenCount;
            var badge = activeRow.State == WidgetClassState.Ongoing ? "上课中" : "下节课";
            var timeLabel = $"{activeRow.StartTime}-{activeRow.EndTime}";
            if (activeRow.State == WidgetClassState.Upcoming
                && TryParseClock(activeRow.StartTime, out var startTs))
            {
                var mins = (int)Math.Ceiling((startTs - now.LocalDateTime.TimeOfDay).TotalMinutes);
                if (mins is > 0 and <= 120)
                    badge = mins <= 1 ? "马上上课" : $"{mins} 分钟后";
            }

            var footer = remainingToday > 1
                ? $"{todaySnap.HeaderSubtitle} · 剩 {remainingToday} 节"
                : todaySnap.HeaderSubtitle;

            return new NextClassWidgetSnapshot(
                HasClass: true,
                IsTomorrow: false,
                State: activeRow.State,
                StatusBadge: badge,
                CourseName: activeRow.Name,
                TimeRange: timeLabel,
                Location: string.IsNullOrWhiteSpace(activeRow.Location) ? "教室待定" : activeRow.Location,
                AccentHex: activeRow.AccentHex,
                FooterText: footer,
                GeneratedAt: now);
        }

        var tomorrowFirst = tomorrowSnap.Rows.FirstOrDefault();
        if (tomorrowFirst is not null)
        {
            var footer = todaySnap.TotalCount > 0
                ? $"今日已结课 · 明日共 {tomorrowSnap.TotalCount} 节"
                : $"今日无课 · 明日共 {tomorrowSnap.TotalCount} 节";
            return new NextClassWidgetSnapshot(
                HasClass: true,
                IsTomorrow: true,
                State: WidgetClassState.Upcoming,
                StatusBadge: "明日首节",
                CourseName: tomorrowFirst.Name,
                TimeRange: $"{tomorrowFirst.StartTime}-{tomorrowFirst.EndTime}",
                Location: string.IsNullOrWhiteSpace(tomorrowFirst.Location) ? "教室待定" : tomorrowFirst.Location,
                AccentHex: tomorrowFirst.AccentHex,
                FooterText: footer,
                GeneratedAt: now);
        }

        if (schedule.Items.Count == 0)
        {
            return new NextClassWidgetSnapshot(
                HasClass: false,
                IsTomorrow: false,
                State: WidgetClassState.Finished,
                StatusBadge: "未导入",
                CourseName: "还没有课表",
                TimeRange: "点击打开导入",
                Location: "教务一键导入或手动添加",
                AccentHex: "#2563EB",
                FooterText: todaySnap.HeaderSubtitle,
                GeneratedAt: now);
        }

        return new NextClassWidgetSnapshot(
            HasClass: false,
            IsTomorrow: false,
            State: WidgetClassState.Finished,
            StatusBadge: todaySnap.TotalCount > 0 ? "已结课" : "无课",
            CourseName: todaySnap.TotalCount > 0 ? "今日课程已结束" : "今天没有课",
            TimeRange: "明天也无安排",
            Location: "点击查看整周课表",
            AccentHex: "#2563EB",
            FooterText: todaySnap.HeaderSubtitle,
            GeneratedAt: now);
    }

    /// <summary>从本地数据目录读取待办缓存、自建待办、教务考试与本地状态，构建待办小组件快照。</summary>
    public static async Task<TodoWidgetSnapshot> LoadTodoSnapshotAsync(
        DateTimeOffset? now = null,
        string? dataDir = null,
        CancellationToken ct = default,
        int maxRows = MaxTodoRows)
    {
        var cacheStore = new TodoCacheStore(dataDir);
        var manualStore = new ManualTodoStore(dataDir);
        var localStateStore = new LocalStateStore(dataDir);
        var examStore = new ExamCacheStore(dataDir);

        var cacheTask = cacheStore.LoadAsync(ct);
        var manualTask = manualStore.LoadAsync(ct);
        var localStateTask = localStateStore.LoadAsync(ct);
        var examTask = examStore.LoadAsync(ct);
        await Task.WhenAll(cacheTask, manualTask, localStateTask, examTask).ConfigureAwait(false);

        return BuildTodoSnapshot(
            await cacheTask.ConfigureAwait(false),
            await manualTask.ConfigureAwait(false),
            await localStateTask.ConfigureAwait(false),
            now ?? DateTimeOffset.Now,
            maxRows,
            (await examTask.ConfigureAwait(false)).Items);
    }

    /// <summary>同进程内小组件完成某条待办后的即时回调（用于前台 MainViewModel 立刻同步内存状态）。</summary>
    public static event Action<string>? WidgetTodoMarkedDone;

    /// <summary>
    /// 在小组件上直接勾选完成某条待办：将 <paramref name="itemId"/> 原子写入 <c>local-state.json</c> 的 <c>Done</c> 集合，
    /// 并同步登记到云同步离线脏队列（防止应用被杀期间勾选的记录漏推云端）。
    /// 返回 <c>true</c> 表示本次新写入完成标记，<c>false</c> 表示参数非法或早已完成。
    /// </summary>
    public static async Task<bool> MarkTodoDoneFromWidgetAsync(
        string itemId,
        string? dataDir = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return false;
        var cleanId = itemId.Trim();
        var store = new LocalStateStore(dataDir);
        var added = await store.UpdateAsync(state => state.Done.Add(cleanId), ct).ConfigureAwait(false);
        if (!added) return false;

        // 即使主应用已被系统杀死，也先写入 cloud-sync-state.json 的 pending 队列，保证下次同步必推云端。
        try
        {
            var engine = new CloudSyncEngine(new CloudSyncStateStore(dataDir));
            await engine.RecordLocalFlagAsync("done", cleanId, true, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 云同步队列登记失败不影响本地完成落盘。
        }

        try { WidgetTodoMarkedDone?.Invoke(cleanId); } catch (Exception) { }
        return true;
    }

    /// <summary>纯函数：构建今日或明日课表小组件快照。</summary>
    public static ScheduleWidgetSnapshot BuildScheduleSnapshot(
        ScheduleFile? schedule,
        AppSettings? settings,
        DateTimeOffset now,
        int dayOffset = 0)
    {
        dayOffset = dayOffset == 1 ? 1 : 0;
        schedule ??= new ScheduleFile();
        settings ??= new AppSettings();

        var localNow = now.LocalDateTime;
        var today = DateOnly.FromDateTime(localNow);
        var targetDate = today.AddDays(dayOffset);
        var tomorrowDate = today.AddDays(1);
        var todayIso = today.ToString("yyyy-MM-dd");
        var targetIso = targetDate.ToString("yyyy-MM-dd");
        var tomorrowIso = tomorrowDate.ToString("yyyy-MM-dd");

        var targetWeekday = ((int)targetDate.DayOfWeek + 6) % 7 + 1;
        var tomorrowWeekday = ((int)tomorrowDate.DayOfWeek + 6) % 7 + 1;
        var weekdayLabel = Timetable.WeekdayLabels[targetWeekday - 1];

        var weekNumber = Timetable.ComputeWeekNumber(targetIso, settings.TermStartDate);
        var headerSubtitle = weekNumber is { } w
            ? $"第 {w} 周 · {weekdayLabel} · {targetDate.Month}/{targetDate.Day}"
            : $"{weekdayLabel} · {targetDate.Month}/{targetDate.Day}";

        var title = dayOffset == 0 ? "今日课表" : "明日课表";
        var toggleText = dayOffset == 0 ? "明日" : "今日";

        var activeTerm = AppSettings.ResolveDisplayTerm(settings.Term, localNow);
        var termItems = Timetable.ForTerm(schedule.Items, activeTerm);
        var customColorById = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in termItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Id))
                customColorById[item.Id] = item.CustomColor;
        }

        List<ClassSession> targetSessions;
        List<ClassSession> tomorrowSessions;
        var isFallbackNoTermStart = false;

        if (Timetable.ParseDate(settings.TermStartDate) is not null)
        {
            var expanded = Timetable.Expand(
                termItems,
                settings.TermStartDate,
                schedule.PeriodSchedules,
                schedule.Periods,
                fromDate: todayIso,
                days: 2,
                overrides: schedule.Overrides);

            targetSessions = expanded
                .Where(s => string.Equals(s.Date, targetIso, StringComparison.Ordinal))
                .ToList();
            tomorrowSessions = expanded
                .Where(s => string.Equals(s.Date, tomorrowIso, StringComparison.Ordinal))
                .ToList();
        }
        else
        {
            isFallbackNoTermStart = termItems.Count > 0;
            targetSessions = ExpandFallbackByWeekday(termItems, schedule, targetWeekday, targetIso);
            tomorrowSessions = ExpandFallbackByWeekday(termItems, schedule, tomorrowWeekday, tomorrowIso);
        }

        var allRows = new List<ScheduleWidgetRow>(targetSessions.Count);
        var markedNext = false;
        var nowTime = localNow.TimeOfDay;

        foreach (var session in targetSessions)
        {
            var state = WidgetClassState.Upcoming;
            var badge = string.Empty;

            if (dayOffset == 0
                && TryParseClock(session.StartTime, out var startTs)
                && TryParseClock(session.EndTime, out var endTs))
            {
                if (nowTime >= startTs && nowTime < endTs)
                {
                    state = WidgetClassState.Ongoing;
                    badge = "上课中";
                }
                else if (nowTime >= endTs)
                {
                    state = WidgetClassState.Finished;
                    badge = "已结束";
                }
                else if (!markedNext)
                {
                    markedNext = true;
                    badge = "下节";
                }
            }

            customColorById.TryGetValue(session.ScheduleItemId, out var customHex);
            var accentHex = CourseColor.Resolve(session.Name, customHex, dark: false).Line;

            allRows.Add(new ScheduleWidgetRow(
                SessionId: session.Id,
                Name: string.IsNullOrWhiteSpace(session.Name) ? "未命名课程" : session.Name.Trim(),
                Location: (session.Location ?? string.Empty).Trim(),
                StartTime: session.StartTime,
                EndTime: session.EndTime,
                AccentHex: accentHex,
                State: state,
                StateBadge: badge));
        }

        var visibleRows = SelectVisibleScheduleRows(allRows, dayOffset, MaxScheduleRows);
        var hiddenCount = Math.Max(0, allRows.Count - visibleRows.Count);
        var tomorrowFirst = tomorrowSessions.FirstOrDefault();

        string emptyTitle;
        string emptySubtitle;
        if (schedule.Items.Count == 0)
        {
            emptyTitle = "还没有课表";
            emptySubtitle = "点击前往教务导入或手动添加课程";
        }
        else if (dayOffset == 0)
        {
            emptyTitle = "今天没有课";
            emptySubtitle = tomorrowFirst is not null
                ? $"明日首节 {tomorrowFirst.StartTime} {tomorrowFirst.Name}" + FormatLocationSuffix(tomorrowFirst.Location)
                : "明天也没有安排课程，好好休息";
        }
        else
        {
            emptyTitle = "明天没有课";
            emptySubtitle = "可切换回今日或点此查看整周课表";
        }

        string footerText;
        if (hiddenCount > 0)
        {
            footerText = $"还有 {hiddenCount} 节课 · 点击查看全部";
        }
        else if (allRows.Count > 0)
        {
            var allFinished = dayOffset == 0 && allRows.All(r => r.State == WidgetClassState.Finished);
            if (allFinished && tomorrowFirst is not null)
                footerText = $"今日已结课 · 明日 {tomorrowFirst.StartTime} {tomorrowFirst.Name}";
            else if (isFallbackNoTermStart)
                footerText = $"共 {allRows.Count} 节课（未设开学日期，按星期匹配）";
            else
                footerText = $"共 {allRows.Count} 节课 · 点击打开课表";
        }
        else if (schedule.Items.Count == 0)
        {
            footerText = "点击打开应用导入课表";
        }
        else if (dayOffset == 0 && tomorrowFirst is not null)
        {
            footerText = $"明日 {tomorrowFirst.StartTime} {tomorrowFirst.Name}";
        }
        else
        {
            footerText = "点击打开完整周课表";
        }

        return new ScheduleWidgetSnapshot(
            DayOffset: dayOffset,
            Title: title,
            HeaderSubtitle: headerSubtitle,
            ToggleButtonText: toggleText,
            Rows: visibleRows,
            TotalCount: allRows.Count,
            HiddenCount: hiddenCount,
            EmptyTitle: emptyTitle,
            EmptySubtitle: emptySubtitle,
            FooterText: footerText,
            IsFallbackNoTermStart: isFallbackNoTermStart,
            GeneratedAt: now);
    }

    /// <summary>纯函数：构建待办桌面小组件快照。</summary>
    public static TodoWidgetSnapshot BuildTodoSnapshot(
        TodoCacheFile? cache,
        IReadOnlyList<TodoItem>? manualItems,
        LocalState? localState,
        DateTimeOffset now,
        int maxRows = MaxTodoRows,
        IReadOnlyList<ExamInfo>? examItems = null)
    {
        maxRows = Math.Max(1, maxRows);
        localState ??= new LocalState();
        var doneSet = localState.Done;
        var starredSet = localState.Starred;

        var candidates = new List<TodoItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Collect(IEnumerable<TodoItem>? source)
        {
            if (source is null) return;
            foreach (var item in source)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Title))
                    continue;
                if (item.Kind == TodoKind.Announcement) continue;
                if (item.Status == TodoStatus.Completed) continue;
                if (doneSet.Contains(item.Id)) continue;
                if (!seen.Add(item.Id)) continue;
                candidates.Add(item);
            }
        }

        if (cache is not null)
        {
            Collect(cache.Homework);
            Collect(cache.Chaoxing);
            Collect(cache.Pigai);
        }
        Collect(manualItems);
        if (examItems is { Count: > 0 })
            Collect(ExamTodoProjector.Project(examItems, now));

        var enriched = candidates
            .Select(item =>
            {
                var due = item.EffectiveDueAt;
                var isOverdue = item.Kind != TodoKind.Exam && due is { } d && d < now;
                var isStarred = starredSet.Contains(item.Id);
                var priority = item.GetEffectivePriority(now);
                return (Item: item, Due: due, IsOverdue: isOverdue, IsStarred: isStarred, Priority: priority);
            })
            .OrderByDescending(x => x.IsStarred)
            .ThenByDescending(x => x.IsOverdue)
            .ThenBy(x => x.Due.HasValue ? 0 : 1)
            .ThenBy(x => x.Due ?? DateTimeOffset.MaxValue)
            .ThenByDescending(x => (int)x.Priority)
            .ThenBy(x => x.Item.Title, StringComparer.Ordinal)
            .ToList();

        var totalPending = enriched.Count;
        var overdueCount = enriched.Count(x => x.IsOverdue);

        var rows = new List<TodoWidgetRow>(Math.Min(maxRows, totalPending));
        foreach (var entry in enriched.Take(maxRows))
        {
            var item = entry.Item;
            var sourceLabel = item.Source switch
            {
                TodoSource.Ykt => "雨课堂",
                TodoSource.Chaoxing => "学习通",
                TodoSource.Pigai => "批改网",
                TodoSource.Exam => "考试",
                _ => "自建",
            };
            var accentHex = entry.IsOverdue
                ? "#DC2626"
                : item.Source switch
                {
                    TodoSource.Ykt => "#2563EB",
                    TodoSource.Chaoxing => "#0D9488",
                    TodoSource.Pigai => "#D97706",
                    TodoSource.Exam => "#EA580C",
                    _ => "#7C3AED",
                };

            var dueText = item.Kind == TodoKind.Exam && entry.Due is { } examStart && examStart <= now
                ? "正在考试"
                : FormatDueCompact(entry.Due, now);
            var courseOrSource = item.Kind == TodoKind.Exam && !string.IsNullOrWhiteSpace(item.Location)
                ? item.Location.Trim()
                : !string.IsNullOrWhiteSpace(item.Subject)
                    ? item.Subject.Trim()
                    : !string.IsNullOrWhiteSpace(item.CourseName)
                        ? item.CourseName.Trim()
                        : sourceLabel;
            if (courseOrSource.Length > 14)
                courseOrSource = courseOrSource[..13] + "…";

            var title = entry.IsStarred ? $"★ {item.Title.Trim()}" : item.Title.Trim();
            var meta = $"{courseOrSource} · {dueText}";

            rows.Add(new TodoWidgetRow(
                Id: item.Id,
                DisplayTitle: title,
                MetaText: meta,
                DueText: dueText,
                SourceLabel: sourceLabel,
                AccentHex: accentHex,
                IsOverdue: entry.IsOverdue,
                IsStarred: entry.IsStarred));
        }

        var hiddenCount = Math.Max(0, totalPending - rows.Count);
        var summaryBadge = totalPending == 0 ? "已清空" : $"{totalPending} 项";
        var overdueBadge = overdueCount > 0 ? $"{overdueCount} 逾期" : string.Empty;

        var footerText = hiddenCount > 0
            ? $"还有 {hiddenCount} 项待办 · 点圆圈直接勾选"
            : totalPending > 0
                ? "点左侧圆圈直接勾选完成"
                : "点右上角 + 快速新建待办";

        return new TodoWidgetSnapshot(
            Title: "待办清单",
            SummaryBadge: summaryBadge,
            OverdueBadge: overdueBadge,
            TotalPendingCount: totalPending,
            OverdueCount: overdueCount,
            Rows: rows,
            HiddenCount: hiddenCount,
            EmptyTitle: "全部搞定啦",
            EmptySubtitle: "暂无未完成作业或待办事项",
            FooterText: footerText,
            GeneratedAt: now);
    }

    private static List<ClassSession> ExpandFallbackByWeekday(
        IReadOnlyList<ScheduleItem> items,
        ScheduleFile schedule,
        int weekday,
        string dateIso)
    {
        var result = new List<ClassSession>();
        foreach (var item in items
                     .Where(i => i.Weekday == weekday)
                     .OrderBy(i => i.StartPeriod)
                     .ThenBy(i => i.EndPeriod))
        {
            var (startTime, endTime, _, _) = Timetable.ResolveSessionTime(
                item, weekNumber: 1, schedule.PeriodSchedules, schedule.Periods);
            result.Add(new ClassSession
            {
                Id = $"{item.Id}:{dateIso}",
                ScheduleItemId = item.Id,
                Name = item.Name,
                Location = item.Location,
                Date = dateIso,
                StartTime = startTime,
                EndTime = endTime,
            });
        }

        return result
            .OrderBy(s => s.StartTime, StringComparer.Ordinal)
            .ToList();
    }

    private static List<ScheduleWidgetRow> SelectVisibleScheduleRows(
        List<ScheduleWidgetRow> allRows,
        int dayOffset,
        int limit)
    {
        if (allRows.Count <= limit)
            return allRows;

        if (dayOffset != 0)
            return allRows.Take(limit).ToList();

        // 今日课超过 4 节时优先展示「上课中 + 尚未开始」，避免上午已结束的课把下午/晚上的课挤出卡片。
        var firstActiveIndex = allRows.FindIndex(r => r.State != WidgetClassState.Finished);
        if (firstActiveIndex < 0)
            return allRows.Skip(allRows.Count - limit).ToList();

        var startIndex = Math.Min(firstActiveIndex, allRows.Count - limit);
        return allRows.Skip(startIndex).Take(limit).ToList();
    }

    private static string FormatDueCompact(DateTimeOffset? due, DateTimeOffset now)
    {
        if (due is not { } d) return "无截止";
        var diff = d - now;
        if (diff < TimeSpan.Zero)
        {
            var over = -diff;
            if (over < TimeSpan.FromHours(1)) return "已逾期";
            if (over < TimeSpan.FromHours(24)) return $"逾期 {(int)Math.Max(1, Math.Floor(over.TotalHours))}h";
            return $"逾期 {(int)Math.Floor(over.TotalDays)} 天";
        }

        if (diff < TimeSpan.FromHours(1))
            return $"{Math.Max(1, (int)Math.Ceiling(diff.TotalMinutes))} 分钟后";
        if (diff < TimeSpan.FromHours(12))
            return $"{Math.Max(1, (int)Math.Ceiling(diff.TotalHours))} 小时后";

        var dueLocal = d.LocalDateTime;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var dueDate = DateOnly.FromDateTime(dueLocal);
        if (dueDate == today)
            return $"今天 {dueLocal:HH:mm}";
        if (dueDate == today.AddDays(1))
            return $"明天 {dueLocal:HH:mm}";
        if (diff < TimeSpan.FromDays(7))
            return $"{(int)Math.Ceiling(diff.TotalDays)} 天后";
        return $"{dueLocal:MM/dd HH:mm}";
    }

    private static string FormatLocationSuffix(string? location) =>
        string.IsNullOrWhiteSpace(location) ? string.Empty : $" · {location.Trim()}";

    private static bool TryParseClock(string? value, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length != 5 || value[2] != ':')
            return false;
        if (!int.TryParse(value.AsSpan(0, 2), out var h)
            || !int.TryParse(value.AsSpan(3, 2), out var m))
            return false;
        if (h < 0 || h > 23 || m < 0 || m > 59) return false;
        time = new TimeSpan(h, m, 0);
        return true;
    }

    private static AppSettings LoadSettingsFromDirectory(string? dataDir)
    {
        var dir = dataDir ?? AppPaths.DataDirectory;
        var path = Path.Combine(dir, "settings.json");
        if (!File.Exists(path))
            return dataDir is null ? AppSettings.Current : new AppSettings();
        try
        {
            var text = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize(text, AppJsonContext.Default.AppSettings) ?? new AppSettings();
            AppSettings.MigrateLoadedSettings(settings, text);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return dataDir is null ? AppSettings.Current : new AppSettings();
        }
    }
}
