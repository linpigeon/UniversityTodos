using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace UniversityTodos.Models;

/// <summary>学习通课程智能筛选归因（决定是否请求课程首页任务点、单课作业与互动活动）。</summary>
public enum ChaoxingCourseSyncReason
{
    /// <summary>用户手动排除，跳过抓取。</summary>
    Excluded,

    /// <summary>用户手动钉选，强制抓取。</summary>
    Pinned,

    /// <summary>本次作业/考试/通知中存在活跃任务的课程，抓取。</summary>
    ActiveTask,

    /// <summary>归一化名称匹配当前学期课表，抓取。</summary>
    CurrentTimetable,

    /// <summary>无显式锚点或全量扫描时兜底纳入的未结课课程，抓取。</summary>
    FallbackRecent,

    /// <summary>已结课（<c>content.state == 1</c>），跳过抓取。</summary>
    Retired,

    /// <summary>历史未结课但无近期任务与课表命中的课程，默认跳过。</summary>
    InactiveHistory,
}

public static class ChaoxingCourseSyncReasonExtensions
{
    public static bool ShouldFetch(this ChaoxingCourseSyncReason reason) => reason is
        ChaoxingCourseSyncReason.Pinned
        or ChaoxingCourseSyncReason.ActiveTask
        or ChaoxingCourseSyncReason.CurrentTimetable
        or ChaoxingCourseSyncReason.FallbackRecent;
}

/// <summary>
/// 一门学习通课程的「未完成任务点」汇总。
/// <para>
/// 与 <see cref="TodoItem"/> 分开建模是刻意的：任务点是**课程维度的进度指标**
/// （粒度到小节，一门课动辄几十个），不是一条条待办。把它拆成逐条待办会把列表淹掉，
/// 所以这里按课程汇总展示，明细放在 <see cref="Leaves"/> 里供展开查看。
/// </para>
/// </summary>
public sealed class ChaoxingCourse
{
    /// <summary>课程 id（超星的 courseId）。</summary>
    public long CourseId { get; init; }

    /// <summary>班级 id（超星的 clazzId）。</summary>
    public long ClazzId { get; init; }

    /// <summary>
    /// 选课关系 id（超星的 personId / cpi）。
    /// <para>
    /// 课程页 URL 的必需参数，与 <see cref="CourseId"/>、<see cref="ClazzId"/> 不能混用。
    /// 旧缓存没有这个字段，反序列化后为 0；此时课程照常展示，只是不能直达课程页。
    /// </para>
    /// </summary>
    public long PersonId { get; init; }

    /// <summary>课程名（如「信号与系统」）。</summary>
    public string CourseName { get; init; } = string.Empty;

    /// <summary>班级名（如「2026-2027-1-通信」），用于区分同一门课的多个班。</summary>
    public string ClazzName { get; init; } = string.Empty;

    /// <summary>该课是否已结课（<c>content.state == 1</c>）。</summary>
    public bool IsRetired { get; init; }

    /// <summary>可选课程结束时间元数据（不用于判定结课）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? EndDate { get; init; }

    /// <summary>最近一次拉取该课任务点的时间。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastCheckedAt { get; set; }

    /// <summary>未完成任务点总数（只统计叶子章节，已排除父层汇总值）。</summary>
    public int PendingTaskPoints { get; set; }

    /// <summary>未完成任务点的明细（叶子章节）。</summary>
    public List<ChaoxingTaskPoint> Leaves { get; set; } = [];
}

/// <summary>一个叶子章节的未完成任务点。</summary>
public sealed class ChaoxingTaskPoint
{
    /// <summary>章节号，如「4.5」。</summary>
    public string ChapterNumber { get; init; } = string.Empty;

    /// <summary>章节名，如「傅里叶变换的性质」。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>该节的未完成任务点数。</summary>
    public int PendingCount { get; init; }
}
