using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace UniversityTodos.Models;

/// <summary>
/// 单双周。与教务系统「1-15周(单)」这类表述对应。
/// </summary>
public enum WeekParity
{
    /// <summary>每周都上。</summary>
    Every = 0,

    /// <summary>单周（第 1、3、5… 周）。</summary>
    Odd = 1,

    /// <summary>双周（第 2、4、6… 周）。</summary>
    Even = 2,
}

/// <summary>
/// 一条课表条目：**一个「星期 + 节次 + 连续周次段」的上课安排**。
/// <para>
/// 为什么不是「一门课一条」：教务系统的原始记录常带不连续周次
/// （如 <c>1-8,10-16周</c>）或单双周。这里按**连续段拆开**，
/// 每条只表示一段连续周次，让「某周是否有课」变成一次简单的区间判断，
/// 周视图与提醒都不必再做区间合并。
/// </para>
/// </summary>
public sealed class ScheduleItem
{
    /// <summary>稳定 Id（导入时用于匹配既有条目）。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>课程名。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>任课教师（可空）。</summary>
    public string? Teacher { get; set; }

    /// <summary>上课地点（可空）。</summary>
    public string? Location { get; set; }

    /// <summary>星期，1 = 周一 … 7 = 周日。</summary>
    public int Weekday { get; set; }

    /// <summary>起始节次。</summary>
    public int StartPeriod { get; set; }

    /// <summary>结束节次。</summary>
    public int EndPeriod { get; set; }

    /// <summary>起始周（1 基）。</summary>
    public int StartWeek { get; set; }

    /// <summary>结束周（1 基，含）。</summary>
    public int EndWeek { get; set; }

    /// <summary>单双周。</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<WeekParity>))]
    public WeekParity WeekParity { get; set; } = WeekParity.Every;

    /// <summary>上课开始时间（HH:mm）。由节次时间表推导，见 <see cref="Services.Timetable.ResolveSessionTime"/>。</summary>
    public string StartTime { get; set; } = "08:00";

    /// <summary>上课结束时间（HH:mm）。</summary>
    public string EndTime { get; set; } = "09:40";

    /// <summary>学期标识（与 AppSettings.Term 一致）。</summary>
    public int Term { get; set; }

    /// <summary>可选自定义课块颜色（<c>#RRGGBB</c>）；为空时按课程名自动稳定配色。</summary>
    public string? CustomColor { get; set; }

    /// <summary>可选学分（WakeUp / 教务 / 脚本导入时保留）。</summary>
    public double? Credit { get; set; }

    /// <summary>可选课程备注。</summary>
    public string? Note { get; set; }
}

/// <summary>单次调课 / 停课 / 节假日调休类型。</summary>
public enum ScheduleOverrideKind
{
    /// <summary>某日单节课停课（不出现在周视图、今日课程、课前提醒与 ICS 导出）。</summary>
    CancelCourse = 0,

    /// <summary>某日单节课临时改地点或改节次。</summary>
    ModifyCourse = 1,

    /// <summary>节假日按日调休：指定日期整天按「目标星期」的课表上课（如国庆周日上周二的课）。</summary>
    SwapWeekday = 2,
}

/// <summary>
/// 单次调课 / 停课 / 节假日调休记录。
/// 作用于指定具体日期（<c>yyyy-MM-dd</c>），周视图、今日课程、课前提醒与 ICS 导出统一生效。
/// </summary>
public sealed class ScheduleOverride
{
    public string Id { get; set; } = string.Empty;

    /// <summary>生效日期（<c>yyyy-MM-dd</c>）。</summary>
    public string Date { get; set; } = string.Empty;

    [JsonConverter(typeof(JsonStringEnumConverter<ScheduleOverrideKind>))]
    public ScheduleOverrideKind Kind { get; set; }

    /// <summary>目标课程条目 Id（<see cref="ScheduleOverrideKind.CancelCourse"/> / <see cref="ScheduleOverrideKind.ModifyCourse"/>）。</summary>
    public string? ScheduleItemId { get; set; }

    /// <summary>按日调休时套用的目标星期（1=周一 … 7=周日，0=当天整天放假停课）。</summary>
    public int SubstituteWeekday { get; set; }

    /// <summary>临时修改后的教室/地点（可选）。</summary>
    public string? OverrideLocation { get; set; }

    /// <summary>临时修改后的起始节次（可选）。</summary>
    public int? OverrideStartPeriod { get; set; }

    /// <summary>临时修改后的结束节次（可选）。</summary>
    public int? OverrideEndPeriod { get; set; }

    /// <summary>调休/停课说明（如「国庆调休：本周日上周二课」）。</summary>
    public string? Note { get; set; }
}

/// <summary>一套命名课表（支持多课表切换，如主修课表 / 辅修 / 考研自习 / 好友课表）。</summary>
public sealed class NamedTimetable
{
    public string Id { get; set; } = "default";
    public string Name { get; set; } = "主课表";
    public int Term { get; set; }
    public string? TermStartDate { get; set; }
    public int TotalWeeks { get; set; } = 20;
    public List<ScheduleItem> Items { get; set; } = [];
    public List<ScheduleOverride> Overrides { get; set; } = [];
}

/// <summary>单个节次的时间映射。</summary>
public sealed class PeriodSlot
{
    /// <summary>节次序号（从 1 起、连续）。</summary>
    public int Period { get; set; }

    /// <summary>开始时间（HH:mm）。</summary>
    public string StartTime { get; set; } = "08:00";

    /// <summary>结束时间（HH:mm）。</summary>
    public string EndTime { get; set; } = "08:45";
}

/// <summary>
/// 一套命名的节次时间表，支持按周次、按星期（按天）及按教室/教学楼关键字自动启用；
/// 三项条件均可留空（表示不限），同时填写多项时需全部满足，条件更具体者优先匹配。
/// </summary>
public sealed class PeriodScheduleProfile
{
    /// <summary>稳定标识。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>时间表名称（如「标准作息（明德/至善等）」「错峰作息（博文/敏学/怀德）」）。</summary>
    public string Name { get; set; } = "标准作息";

    /// <summary>启用周次表达式；留空表示全部周次（如「1-8」「9-16」「1-16(单)」）。</summary>
    public string ActiveWeeks { get; set; } = string.Empty;

    /// <summary>启用星期表达式（按天）；留空表示每天（如「1-5」「周一,周三,周五」「周末」）。</summary>
    public string ActiveWeekdays { get; set; } = string.Empty;

    /// <summary>匹配教室 / 教学楼关键字（逗号/顿号/斜杠分隔）；留空表示不限教室（如「博文,二教,敏学,怀德」）。</summary>
    public string LocationKeywords { get; set; } = string.Empty;

    /// <summary>该时间表下的节次列表。</summary>
    public List<PeriodSlot> Periods { get; set; } = [];
}

/// <summary>时间表导出/导入文件（JSON）结构。</summary>
public sealed class PeriodScheduleBundle
{
    public int Version { get; set; } = 1;
    public List<PeriodScheduleProfile> Profiles { get; set; } = [];
}

/// <summary>
/// 某一天要上的课（由 <see cref="ScheduleItem"/> 按周次展开而来）。
/// 周视图与「今日课程」都用它，避免各自再算一遍周次。
/// </summary>
public sealed class ClassSession
{
    /// <summary>展开后的唯一标识：<c>{条目Id}:{yyyy-MM-dd}</c>。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>来源条目 Id。</summary>
    public string ScheduleItemId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Location { get; set; }

    /// <summary>上课日期（yyyy-MM-dd）。</summary>
    public string Date { get; set; } = string.Empty;

    public string StartTime { get; set; } = "08:00";

    public string EndTime { get; set; } = "09:40";
}
