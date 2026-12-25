using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>课程实况通知的实时状态。</summary>
public enum LiveClassPhase
{
    /// <summary>当前无待展示课程且未开启常驻保活，应收起实况通知。</summary>
    None = 0,

    /// <summary>即将上课（距开课 ≤ 提前展示窗口）。</summary>
    Upcoming = 1,

    /// <summary>正在上课（实时展示上课进度条与剩余分钟）。</summary>
    Ongoing = 2,

    /// <summary>今日其余时段无临近课程，但已开启「实况 + 云推送保活」，以静默低存在感模式待机。</summary>
    StandbyKeepAlive = 3,
}

/// <summary>由课表与当前时刻计算出的单帧课程实况快照（供 Android 实况通知 / Android 16 Live Updates 渲染）。</summary>
public sealed record LiveClassSnapshot(
    LiveClassPhase Phase,
    string Title,
    string Body,
    string SubText,
    string ChipText,
    int Progress,
    int ProgressMax,
    bool Indeterminate,
    int NextRefreshSeconds,
    string? CourseName = null,
    string? Location = null);

/// <summary>
/// 通用课程实况通知规划器（纯函数，无 Android 依赖，可离线单测）：
/// <list type="bullet">
///   <item>正在上课 → 实时计算已上/剩余分钟与 0..100 进度条；</item>
///   <item>课前倒计时（默认提前 45 分钟）→ 展示教室、时间与临近进度；</item>
///   <item>其余时段 → 若开启云推送前台保活则降级为低存在感常驻待机态，否则返回 <see cref="LiveClassPhase.None"/> 自动收起。</item>
/// </list>
/// </summary>
public static class LiveClassNotificationPlanner
{
    public const int DefaultLeadMinutes = 45;
    public const int MinLeadMinutes = 10;
    public const int MaxLeadMinutes = 180;

    public static int NormalizeLeadMinutes(int minutes) =>
        Math.Clamp(minutes, MinLeadMinutes, MaxLeadMinutes);

    public static LiveClassSnapshot Build(
        ScheduleFile schedule,
        AppSettings settings,
        DateTimeOffset now,
        bool cloudSseOnline = false)
    {
        var enabled = settings.AndroidLiveClassNotificationEnabled;
        var keepAlive = enabled && settings.AndroidLiveClassKeepAliveSse && settings.CloudPushEnabled && settings.CloudSyncEnabled;
        if (!enabled)
            return Inactive();

        var leadMinutes = NormalizeLeadMinutes(settings.AndroidLiveClassLeadMinutes);
        var todaySessions = ExpandTodaySessions(schedule, settings, now);

        // 1. 优先匹配「正在上课」
        ClassSession? ongoing = null;
        DateTimeOffset ongoingStart = default;
        DateTimeOffset ongoingEnd = default;
        ClassSession? nextUpcoming = null;
        DateTimeOffset nextStart = default;
        var remainingTodayCount = 0;

        foreach (var session in todaySessions)
        {
            if (!TryParseSessionWindow(session, now.Offset, out var start, out var end))
                continue;

            if (now >= start && now < end)
            {
                if (ongoing is null || start < ongoingStart)
                {
                    ongoing = session;
                    ongoingStart = start;
                    ongoingEnd = end;
                }
            }
            else if (start > now)
            {
                remainingTodayCount++;
                if (nextUpcoming is null || start < nextStart)
                {
                    nextUpcoming = session;
                    nextStart = start;
                }
            }
        }

        var itemLookup = schedule.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.Id))
            .GroupBy(i => i.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        if (ongoing is not null)
        {
            itemLookup.TryGetValue(ongoing.ScheduleItemId, out var ongoingItem);
            var totalSeconds = Math.Max(60.0, (ongoingEnd - ongoingStart).TotalSeconds);
            var elapsedSeconds = Math.Clamp((now - ongoingStart).TotalSeconds, 0, totalSeconds);
            var leftMinutes = Math.Max(1, (int)Math.Ceiling((ongoingEnd - now).TotalMinutes));
            var progress = (int)Math.Clamp(Math.Round(elapsedSeconds / totalSeconds * 100.0), 0, 100);
            var locPart = FormatLocationAndTeacher(ongoing.Location, ongoingItem?.Teacher);
            var nextHint = nextUpcoming is not null
                ? $" · 下节 {nextUpcoming.Name} {nextUpcoming.StartTime}"
                : string.Empty;

            var title = $"正在上课 · {ongoing.Name}";
            var body = $"{ongoing.StartTime}–{ongoing.EndTime}（剩余 {leftMinutes} 分钟）"
                       + (locPart.Length > 0 ? $" · {locPart}" : string.Empty)
                       + nextHint;
            var periodLabel = ongoingItem is not null
                ? $"第 {ongoingItem.StartPeriod}–{ongoingItem.EndPeriod} 节"
                : "课程实况";
            var subText = keepAlive
                ? (cloudSseOnline ? "课程实况 · 云推送在线" : "课程实况 · 云推送保活中")
                : periodLabel;
            var chipText = leftMinutes >= 60 ? $"剩{leftMinutes / 60}h{leftMinutes % 60}m" : $"剩{leftMinutes}分";
            var secToEnd = (int)Math.Ceiling((ongoingEnd - now).TotalSeconds);

            return new LiveClassSnapshot(
                LiveClassPhase.Ongoing,
                title,
                body,
                subText,
                chipText,
                progress,
                100,
                Indeterminate: false,
                NextRefreshSeconds: Math.Clamp(Math.Min(60, secToEnd), 15, 60),
                CourseName: ongoing.Name,
                Location: ongoing.Location);
        }

        // 2. 其次匹配「即将上课」（距开课 <= leadMinutes）
        if (nextUpcoming is not null)
        {
            itemLookup.TryGetValue(nextUpcoming.ScheduleItemId, out var nextItem);
            var minutesUntil = Math.Max(1, (int)Math.Ceiling((nextStart - now).TotalMinutes));
            if (minutesUntil <= leadMinutes)
            {
                var progress = (int)Math.Clamp(
                    Math.Round((leadMinutes - (nextStart - now).TotalMinutes) / leadMinutes * 100.0),
                    0,
                    100);
                var locPart = FormatLocationAndTeacher(nextUpcoming.Location, nextItem?.Teacher);
                var title = $"即将上课 · {nextUpcoming.Name}";
                var body = $"{minutesUntil} 分钟后开始（{nextUpcoming.StartTime}–{nextUpcoming.EndTime}）"
                           + (locPart.Length > 0 ? $" · {locPart}" : string.Empty);
                var periodLabel = nextItem is not null
                    ? $"第 {nextItem.StartPeriod}–{nextItem.EndPeriod} 节"
                    : "课前实况";
                var subText = keepAlive
                    ? (cloudSseOnline ? "课前实况 · 云推送在线" : "课前实况 · 云推送保活中")
                    : periodLabel;
                var chipText = minutesUntil >= 60 ? $"{minutesUntil / 60}h后上课" : $"{minutesUntil}分后";
                var secToStart = (int)Math.Ceiling((nextStart - now).TotalSeconds);

                return new LiveClassSnapshot(
                    LiveClassPhase.Upcoming,
                    title,
                    body,
                    subText,
                    chipText,
                    progress,
                    100,
                    Indeterminate: false,
                    NextRefreshSeconds: Math.Clamp(Math.Min(60, secToStart), 15, 60),
                    CourseName: nextUpcoming.Name,
                    Location: nextUpcoming.Location);
            }
        }

        // 3. 非临近上课时段：若开启云推送保活则保持低存在感待机，否则收起实况通知
        if (!keepAlive)
            return Inactive();

        var standbyTitle = nextUpcoming is not null
            ? $"今日下节 · {nextUpcoming.Name}（{nextUpcoming.StartTime}）"
            : "今日课程已结束";
        var standbyBody = nextUpcoming is not null
            ? $"今日剩余 {remainingTodayCount} 节课"
              + (string.IsNullOrWhiteSpace(nextUpcoming.Location) ? string.Empty : $" · {nextUpcoming.Location}")
              + (cloudSseOnline ? " · 云推送实时在线" : " · 正在维持云推送连接")
            : (cloudSseOnline ? "云推送实时在线，新作业与水电预警将秒级送达" : "后台保活运行中，联网后自动接收云端推送");
        var standbyChip = nextUpcoming is not null ? nextUpcoming.StartTime : "在线";

        var refreshSec = 300;
        if (nextUpcoming is not null)
        {
            var secToWindow = (int)Math.Ceiling((nextStart.AddMinutes(-leadMinutes) - now).TotalSeconds);
            if (secToWindow > 0)
                refreshSec = Math.Clamp(secToWindow, 30, 300);
        }

        return new LiveClassSnapshot(
            LiveClassPhase.StandbyKeepAlive,
            standbyTitle,
            standbyBody,
            "课程实况 · 云推送保活",
            standbyChip,
            Progress: 0,
            ProgressMax: 0,
            Indeterminate: false,
            NextRefreshSeconds: refreshSec,
            CourseName: nextUpcoming?.Name,
            Location: nextUpcoming?.Location);
    }

    private static LiveClassSnapshot Inactive() => new(
        LiveClassPhase.None,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        0,
        0,
        false,
        0);

    private static List<ClassSession> ExpandTodaySessions(
        ScheduleFile schedule,
        AppSettings settings,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(settings.TermStartDate))
            return [];

        var term = AppSettings.ResolveDisplayTerm(settings.Term);
        var items = Timetable.ForTerm(schedule.Items, term);
        if (items.Count == 0) return [];

        return Timetable.Expand(
            items,
            settings.TermStartDate,
            schedule.PeriodSchedules,
            schedule.Periods,
            fromDate: now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            days: 1,
            overrides: schedule.Overrides);
    }

    private static bool TryParseSessionWindow(
        ClassSession session,
        TimeSpan offset,
        out DateTimeOffset start,
        out DateTimeOffset end)
    {
        start = default;
        end = default;
        if (!DateOnly.TryParseExact(session.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        if (!TimeSpan.TryParse(session.StartTime, CultureInfo.InvariantCulture, out var st))
            return false;
        if (!TimeSpan.TryParse(session.EndTime, CultureInfo.InvariantCulture, out var et))
            return false;
        if (et <= st) return false;

        start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue) + st, offset);
        end = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue) + et, offset);
        return true;
    }

    private static string FormatLocationAndTeacher(string? location, string? teacher)
    {
        var loc = (location ?? string.Empty).Trim();
        var tch = (teacher ?? string.Empty).Trim();
        if (loc.Length > 0 && tch.Length > 0) return $"{loc} · {tch}";
        return loc.Length > 0 ? loc : tch;
    }
}
