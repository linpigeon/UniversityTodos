using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>
/// 课表纯逻辑：节次时间表、单双周、周次换算、按周展开为具体日期的课次。
/// <para>
/// 刻意不含任何 I/O 与网络：这部分是最容易算错也最值得单测的地方，
/// 全部逻辑都能在 <c>--jsoncheck</c> 里离线验证。
/// </para>
/// </summary>
public static class Timetable
{
    /// <summary>节次数量上限（与教务系统常见的一天最多节数一致）。</summary>
    public const int MaxPeriod = 20;

    /// <summary>周次上限。</summary>
    public const int MaxWeek = 30;

    /// <summary>
    /// 停用哨兵：某节开始与结束时间都是 <c>00:00</c> 即表示该节停用。
    /// <para>
    /// 不参与先后/相邻重叠校验，周视图不显示该节行，落在其上的课块也不显示。
    /// 这样学校作息调整（例如某天只有 11 节）不必删节次，改时间即可。
    /// </para>
    /// </summary>
    public const string DisabledPeriodTime = "00:00";

    /// <summary>列头星期文案（周一 = 第 1 列，与 <see cref="ScheduleItem.Weekday"/> 一致）。</summary>
    public static readonly string[] WeekdayLabels = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];

    /// <summary>
    /// 内置默认节次时间表（按图示标准作息编排：一天 10 节）：
    /// 上午 1-4 节（08:00 起，第 3 节 10:10 起）+ 下午 5-8 节（14:00 起）+ 晚上 9-10 节（19:00 起）。
    /// 对应：明德楼（一教）、至善楼（三教）、雅韵楼（音乐楼）、知行楼、体育场馆。
    /// </summary>
    public static IReadOnlyList<PeriodSlot> DefaultPeriods { get; } =
    [
        new() { Period = 1, StartTime = "08:00", EndTime = "08:45" },
        new() { Period = 2, StartTime = "08:55", EndTime = "09:40" },
        new() { Period = 3, StartTime = "10:10", EndTime = "10:55" },
        new() { Period = 4, StartTime = "11:05", EndTime = "11:50" },
        new() { Period = 5, StartTime = "14:00", EndTime = "14:45" },
        new() { Period = 6, StartTime = "14:55", EndTime = "15:40" },
        new() { Period = 7, StartTime = "16:00", EndTime = "16:45" },
        new() { Period = 8, StartTime = "16:55", EndTime = "17:40" },
        new() { Period = 9, StartTime = "19:00", EndTime = "19:45" },
        new() { Period = 10, StartTime = "19:55", EndTime = "20:40" },
    ];

    /// <summary>图示预设 2：博文楼（二教）、敏学楼（实验楼）、怀德楼（机电楼）错峰作息。</summary>
    public static IReadOnlyList<PeriodSlot> StaggeredBowenPeriods { get; } =
    [
        new() { Period = 1, StartTime = "08:10", EndTime = "08:55" },
        new() { Period = 2, StartTime = "09:05", EndTime = "09:50" },
        new() { Period = 3, StartTime = "10:20", EndTime = "11:05" },
        new() { Period = 4, StartTime = "11:15", EndTime = "12:00" },
        new() { Period = 5, StartTime = "14:00", EndTime = "14:45" },
        new() { Period = 6, StartTime = "14:55", EndTime = "15:40" },
        new() { Period = 7, StartTime = "16:00", EndTime = "16:45" },
        new() { Period = 8, StartTime = "16:55", EndTime = "17:40" },
        new() { Period = 9, StartTime = "19:00", EndTime = "19:45" },
        new() { Period = 10, StartTime = "19:55", EndTime = "20:40" },
    ];

    /// <summary>图示预设 3：弘毅楼（六教）、国学园区教学楼（格物楼、正心楼）混合错峰作息。</summary>
    public static IReadOnlyList<PeriodSlot> StaggeredHongyiPeriods { get; } =
    [
        new() { Period = 1, StartTime = "08:00", EndTime = "08:45" },
        new() { Period = 2, StartTime = "08:55", EndTime = "09:40" },
        new() { Period = 3, StartTime = "10:20", EndTime = "11:05" },
        new() { Period = 4, StartTime = "11:15", EndTime = "12:00" },
        new() { Period = 5, StartTime = "14:00", EndTime = "14:45" },
        new() { Period = 6, StartTime = "14:55", EndTime = "15:40" },
        new() { Period = 7, StartTime = "16:00", EndTime = "16:45" },
        new() { Period = 8, StartTime = "16:55", EndTime = "17:40" },
        new() { Period = 9, StartTime = "19:00", EndTime = "19:45" },
        new() { Period = 10, StartTime = "19:55", EndTime = "20:40" },
    ];

    public const string PresetKeyStandard = "standard";
    public const string PresetKeyUniversal12 = "universal12";
    public const string PresetKeyBowen = "bowen";
    public const string PresetKeyHongyi = "hongyi";

    /// <summary>通用 12 节标准作息（上午 4 节 + 下午 4 节 + 晚上 4 节，不含特定高校教学楼名）。</summary>
    public static IReadOnlyList<PeriodSlot> Universal12Periods { get; } = GeneratePeriodSlots(
        amStart: "08:00", amCount: 4,
        pmStart: "14:00", pmCount: 4,
        eveStart: "19:00", eveCount: 4,
        classMinutes: 45, shortBreakMinutes: 10, longBreakAfter: 2, longBreakMinutes: 20);

    public static PeriodScheduleProfile CreatePresetProfile(string presetKey) => presetKey switch
    {
        PresetKeyUniversal12 => new PeriodScheduleProfile
        {
            Id = "default-universal",
            Name = "标准作息（12 节）",
            ActiveWeeks = string.Empty,
            ActiveWeekdays = string.Empty,
            LocationKeywords = string.Empty,
            Periods = ClonePeriods(Universal12Periods),
        },
        PresetKeyBowen => new PeriodScheduleProfile
        {
            Id = "preset-bowen",
            Name = "错峰作息（博文/敏学/怀德）",
            ActiveWeeks = string.Empty,
            ActiveWeekdays = string.Empty,
            LocationKeywords = "博文,二教,敏学,实验楼,怀德,机电楼",
            Periods = ClonePeriods(StaggeredBowenPeriods),
        },
        PresetKeyHongyi => new PeriodScheduleProfile
        {
            Id = "preset-hongyi",
            Name = "混合错峰（弘毅/国学园区）",
            ActiveWeeks = string.Empty,
            ActiveWeekdays = string.Empty,
            LocationKeywords = "弘毅,六教,国学,格物,正心",
            Periods = ClonePeriods(StaggeredHongyiPeriods),
        },
        _ => new PeriodScheduleProfile
        {
            Id = "default-standard",
            Name = "标准作息",
            ActiveWeeks = string.Empty,
            ActiveWeekdays = string.Empty,
            LocationKeywords = string.Empty,
            Periods = CreateDefaultPeriods(),
        },
    };

    /// <summary>克隆节次表（避免共享实例被联动修改）。</summary>
    public static List<PeriodSlot> ClonePeriods(IReadOnlyList<PeriodSlot> source) =>
        source.Select(s => new PeriodSlot { Period = s.Period, StartTime = s.StartTime, EndTime = s.EndTime }).ToList();

    /// <summary>默认节次表的副本（避免调用方改到共享实例）。</summary>
    public static List<PeriodSlot> CreateDefaultPeriods() => ClonePeriods(DefaultPeriods);

    /// <summary>全国高校通用默认作息集合（单套干净标准作息，不含珠科教学楼关键字）。</summary>
    public static List<PeriodScheduleProfile> CreateUniversalPeriodSchedules() =>
    [
        CreatePresetProfile(PresetKeyUniversal12),
    ];

    /// <summary>珠海科技学院预设的 3 套错峰作息（标准作息 + 博文/敏学/怀德 + 弘毅/国学园区）。</summary>
    public static List<PeriodScheduleProfile> CreateZcstPeriodSchedules() =>
    [
        CreatePresetProfile(PresetKeyStandard),
        CreatePresetProfile(PresetKeyBowen),
        CreatePresetProfile(PresetKeyHongyi),
    ];

    /// <summary>
    /// 按当前校园预设返回默认作息集合：珠科预设返回 3 套错峰作息，全国高校通用模式返回通用 12 节标准作息。
    /// </summary>
    public static List<PeriodScheduleProfile> CreateDefaultPeriodSchedules() =>
        string.Equals(AppSettings.Current.CampusProfile, CampusProfiles.Zcst, StringComparison.OrdinalIgnoreCase)
            ? CreateZcstPeriodSchedules()
            : CreateUniversalPeriodSchedules();

    /// <summary>
    /// 一键批量生成节次时间表（对齐 WakeUp / 拾光课程表）：
    /// 指定上午/下午/晚上首节时间、各时段节数、单节时长、课间与大课间即可生成整天作息，免去逐节手填。
    /// </summary>
    public static List<PeriodSlot> GeneratePeriodSlots(
        string amStart = "08:00",
        int amCount = 4,
        string pmStart = "14:00",
        int pmCount = 4,
        string eveStart = "19:00",
        int eveCount = 4,
        int classMinutes = 45,
        int shortBreakMinutes = 10,
        int longBreakAfter = 2,
        int longBreakMinutes = 20)
    {
        amCount = Math.Clamp(amCount, 0, 8);
        pmCount = Math.Clamp(pmCount, 0, 8);
        eveCount = Math.Clamp(eveCount, 0, 6);
        classMinutes = Math.Clamp(classMinutes, 20, 120);
        shortBreakMinutes = Math.Clamp(shortBreakMinutes, 0, 60);
        longBreakMinutes = Math.Clamp(longBreakMinutes, 0, 90);

        var slots = new List<PeriodSlot>();
        var periodNo = 1;

        void AppendBlock(string blockStart, int count)
        {
            if (count <= 0) return;
            if (!TryParseClock(blockStart, out var cursor)) return;
            for (var i = 1; i <= count && periodNo <= MaxPeriod; i++)
            {
                var start = cursor;
                var end = start.Add(TimeSpan.FromMinutes(classMinutes));
                if (end >= TimeSpan.FromHours(24)) break;
                slots.Add(new PeriodSlot
                {
                    Period = periodNo++,
                    StartTime = $"{start.Hours:D2}:{start.Minutes:D2}",
                    EndTime = $"{end.Hours:D2}:{end.Minutes:D2}",
                });
                var gap = (longBreakAfter > 0 && i == longBreakAfter) ? longBreakMinutes : shortBreakMinutes;
                cursor = end.Add(TimeSpan.FromMinutes(gap));
            }
        }

        AppendBlock(amStart, amCount);
        AppendBlock(pmStart, pmCount);
        AppendBlock(eveStart, eveCount);
        return slots.Count > 0 ? slots : CreateDefaultPeriods();
    }

    /// <summary>
    /// 把离散周次数组（如 WakeUp / AISchedule / ICS 的 <c>[1,3,5,7,10,11,12]</c>）无损压缩为最少的
    /// <c>(StartWeek, EndWeek, WeekParity)</c> 连续段，直接映射到 <see cref="ScheduleItem"/>。
    /// </summary>
    public static List<(int StartWeek, int EndWeek, WeekParity Parity)> CompressWeeksToSegments(IEnumerable<int> weeks)
    {
        var sorted = weeks
            .Where(w => w >= 1 && w <= MaxWeek)
            .Distinct()
            .OrderBy(w => w)
            .ToList();
        var segments = new List<(int StartWeek, int EndWeek, WeekParity Parity)>();
        if (sorted.Count == 0) return segments;

        var i = 0;
        while (i < sorted.Count)
        {
            // 先尝试连续步长 1（Every）
            var j1 = i;
            while (j1 + 1 < sorted.Count && sorted[j1 + 1] == sorted[j1] + 1) j1++;
            var len1 = j1 - i + 1;

            // 再尝试连续步长 2（单周 / 双周，至少 2 周才值得合并为单双周）
            var j2 = i;
            while (j2 + 1 < sorted.Count && sorted[j2 + 1] == sorted[j2] + 2) j2++;
            var len2 = j2 - i + 1;

            if (len1 >= 2 && len1 >= len2)
            {
                segments.Add((sorted[i], sorted[j1], WeekParity.Every));
                i = j1 + 1;
            }
            else if (len2 >= 2)
            {
                var parity = sorted[i] % 2 == 1 ? WeekParity.Odd : WeekParity.Even;
                segments.Add((sorted[i], sorted[j2], parity));
                i = j2 + 1;
            }
            else
            {
                segments.Add((sorted[i], sorted[i], WeekParity.Every));
                i++;
            }
        }
        return segments;
    }

    /// <summary>时间格式：<c>HH:mm</c>（24 小时制）。</summary>
    public static bool IsValidTime(string? value)
    {
        if (value is not { Length: 5 } || value[2] != ':') return false;
        if (!char.IsAsciiDigit(value[0]) || !char.IsAsciiDigit(value[1])) return false;
        if (!char.IsAsciiDigit(value[3]) || !char.IsAsciiDigit(value[4])) return false;

        // 必须逐位判范围。原先只比较字符串大小（value &lt; "24:00"），
        // 于是 "23:99"、"08:60" 都能通过：节次表会存进不可能的时间，
        // 而 TryParseClock 把它滚成次日 00:39，上课提醒的时间就错了。
        var hour = (value[0] - '0') * 10 + (value[1] - '0');
        var minute = (value[3] - '0') * 10 + (value[4] - '0');
        return hour < 24 && minute < 60;
    }

    /// <summary>该节是否停用（开始与结束均为 <c>00:00</c>）。</summary>
    public static bool IsPeriodDisabled(PeriodSlot slot) =>
        slot.StartTime == DisabledPeriodTime && slot.EndTime == DisabledPeriodTime;

    /// <summary>单双周判定。</summary>
    public static bool ParityMatches(int week, WeekParity parity) => parity switch
    {
        WeekParity.Every => true,
        WeekParity.Odd => week % 2 == 1,
        WeekParity.Even => week % 2 == 0,
        _ => true,
    };

    /// <summary>
    /// 取第 N 节的时间；越界或该节停用时返回 null。
    /// </summary>
    public static (string StartTime, string EndTime)? ResolvePeriodTime(IReadOnlyList<PeriodSlot> periods, int period)
    {
        if (period < 1 || period > periods.Count) return null;
        var slot = periods[period - 1];
        if (IsPeriodDisabled(slot)) return null;
        return (slot.StartTime, slot.EndTime);
    }

    /// <summary>
    /// 推导条目的实际上下课时间。
    /// <para>
    /// 全部引用的节次都在时间表内 → 取首节开始 + 末节结束；
    /// 任一节越界（例如学校有 13 节而表里只有 12 节）→ **回退条目自带的时间**
    /// 并标记 <paramref name="outOfRange"/>，而不是静默显示错误时间。
    /// </para>
    /// </summary>
    public static (string StartTime, string EndTime, bool OutOfRange) ResolveSessionTime(
        ScheduleItem item, IReadOnlyList<PeriodSlot> periods)
    {
        var start = ResolvePeriodTime(periods, item.StartPeriod);
        var end = ResolvePeriodTime(periods, item.EndPeriod);
        if (start is { } s && end is { } e && item.StartPeriod <= item.EndPeriod)
            return (s.StartTime, e.EndTime, false);

        return (item.StartTime, item.EndTime, true);
    }

    /// <summary>
    /// 校验节次时间表。非法时抛出带中文说明的异常（而不是静默接受）。
    /// <para>规则：序号从 1 起且连续、时间格式合法、单节开始早于结束、相邻节次不重叠。</para>
    /// </summary>
    public static void ValidatePeriods(IReadOnlyList<PeriodSlot> periods, int maxPeriod = MaxPeriod)
    {
        if (periods.Count == 0) throw new ArgumentException("节次时间表不能为空");
        if (periods.Count > maxPeriod) throw new ArgumentException($"节次数量不能超过 {maxPeriod} 节");

        PeriodSlot? lastActive = null;
        for (var i = 0; i < periods.Count; i++)
        {
            var slot = periods[i];
            if (slot.Period != i + 1) throw new ArgumentException("节次序号必须从 1 起且连续");
            if (!IsValidTime(slot.StartTime) || !IsValidTime(slot.EndTime))
                throw new ArgumentException($"第 {slot.Period} 节时间格式需为 HH:mm");

            if (IsPeriodDisabled(slot)) continue;

            if (string.CompareOrdinal(slot.StartTime, slot.EndTime) >= 0)
                throw new ArgumentException($"第 {slot.Period} 节开始时间需早于结束时间");

            if (lastActive is { } prev && string.CompareOrdinal(slot.StartTime, prev.EndTime) < 0)
                throw new ArgumentException($"第 {prev.Period} 节与第 {slot.Period} 节时间重叠");

            lastActive = slot;
        }
    }

    /// <summary>规整节次时间表：非法或为空时整体回退默认值（宁可回默认，不可展示错乱时间）。</summary>
    public static List<PeriodSlot> NormalizePeriods(IReadOnlyList<PeriodSlot>? raw)
    {
        if (raw is null || raw.Count == 0 || raw.Count > MaxPeriod) return CreateDefaultPeriods();
        try
        {
            var sorted = raw.OrderBy(s => s.Period).ToList();
            ValidatePeriods(sorted);
            return sorted;
        }
        catch (ArgumentException)
        {
            return CreateDefaultPeriods();
        }
    }

    // ---------------- 多时间表（按周启用 + 导入导出） ----------------

    private static readonly Regex ActiveWeekSegmentRegex = new(
        @"^第?(\d+)(?:\s*[-~—至到]\s*(\d+))?周?(?:[（(]?(单|双)周?[）)]?)?$",
        RegexOptions.Compiled);

    /// <summary>
    /// 校验启用周次表达式。留空或「全部」「*」表示默认全周兜底；
    /// 其余支持逗号/顿号/空格分隔的区间与单双周，如「1-8」「9-16」「1-8,10-16」「1-16(单)」。
    /// 非法时抛出带中文说明的 <see cref="ArgumentException"/>。
    /// </summary>
    public static HashSet<int>? ParseActiveWeeks(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        if (text.Length == 0 || text == "*" || text == "全部" || text == "全部周")
            return null; // null = 全部周（默认兜底）

        var parts = text.Split([',', '，', '、', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var weeks = new HashSet<int>();
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            var m = ActiveWeekSegmentRegex.Match(part);
            if (!m.Success)
                throw new ArgumentException($"无法识别启用周次「{part}」，示例：1-8、9-16 或 1-16(单)");

            var start = int.Parse(m.Groups[1].Value);
            var end = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : start;
            if (start < 1 || end > MaxWeek || start > end)
                throw new ArgumentException($"启用周次「{part}」需在 1-{MaxWeek} 且起始周不大于结束周");

            var parity = m.Groups[3].Value switch
            {
                "单" => WeekParity.Odd,
                "双" => WeekParity.Even,
                _ => WeekParity.Every,
            };

            for (var w = start; w <= end; w++)
            {
                if (ParityMatches(w, parity)) weeks.Add(w);
            }
        }

        if (weeks.Count == 0)
            throw new ArgumentException($"启用周次「{text}」未命中任何周次");

        return weeks;
    }

    public static bool IsDefaultAllWeeks(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        return text.Length == 0 || text == "*" || text == "全部" || text == "全部周";
    }

    public static string FormatActiveWeeksLabel(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        return IsDefaultAllWeeks(text) ? "全部周" : $"第 {text} 周";
    }

    public static bool IsDefaultAllWeekdays(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        return text.Length == 0 || text == "*" || text == "全部" || text == "每天" || text == "每日"
               || text == "全周" || text == "1-7" || text == "周一-周日" || text == "周一至周日";
    }

    private static bool TryParseSingleWeekday(string token, out int weekday)
    {
        weekday = 0;
        var t = token.Trim();
        if (t.StartsWith("星期", StringComparison.Ordinal)) t = t[2..];
        else if (t.StartsWith("周", StringComparison.Ordinal) || t.StartsWith("週", StringComparison.Ordinal)) t = t[1..];
        else if (t.StartsWith("礼拜", StringComparison.Ordinal)) t = t[2..];

        weekday = t switch
        {
            "1" or "一" => 1,
            "2" or "二" => 2,
            "3" or "三" => 3,
            "4" or "四" => 4,
            "5" or "五" => 5,
            "6" or "六" => 6,
            "7" or "日" or "天" => 7,
            _ => 0,
        };
        return weekday > 0;
    }

    /// <summary>
    /// 校验并解析启用星期表达式（按天）。
    /// 留空或「每天」「全部」「*」返回 null（不限星期）；
    /// 支持如「1-5」「1,3,5」「周一,周三,周五」「周一至周五」「工作日」「周末」。
    /// 非法时抛出带中文说明的 <see cref="ArgumentException"/>。
    /// </summary>
    public static HashSet<int>? ParseActiveWeekdays(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        if (IsDefaultAllWeekdays(text))
            return null;

        var parts = text.Split([',', '，', '、', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var days = new HashSet<int>();
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part is "工作日" or "平日")
            {
                for (var d = 1; d <= 5; d++) days.Add(d);
                continue;
            }
            if (part is "周末" or "双休日")
            {
                days.Add(6);
                days.Add(7);
                continue;
            }

            var rangeTokens = Regex.Split(part, @"\s*[-~—至到]\s*");
            if (rangeTokens.Length == 1)
            {
                if (!TryParseSingleWeekday(rangeTokens[0], out var single))
                    throw new ArgumentException($"无法识别启用星期「{part}」，示例：1-5、周一,周三 或 周末");
                days.Add(single);
            }
            else if (rangeTokens.Length == 2
                     && TryParseSingleWeekday(rangeTokens[0], out var start)
                     && TryParseSingleWeekday(rangeTokens[1], out var end))
            {
                if (start > end)
                    throw new ArgumentException($"启用星期区间「{part}」起始日不能晚于结束日");
                for (var d = start; d <= end; d++) days.Add(d);
            }
            else
            {
                throw new ArgumentException($"无法识别启用星期「{part}」，示例：1-5、周一,周三 或 周末");
            }
        }

        if (days.Count == 0)
            throw new ArgumentException($"启用星期「{text}」未命中任何星期");

        return days.Count == 7 ? null : days;
    }

    public static string FormatActiveWeekdaysLabel(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        if (IsDefaultAllWeekdays(text)) return "每天";
        try
        {
            var set = ParseActiveWeekdays(text);
            if (set is null) return "每天";
            var ordered = set.OrderBy(d => d).ToList();
            if (ordered.SequenceEqual([1, 2, 3, 4, 5])) return "周一至周五";
            if (ordered.SequenceEqual([6, 7])) return "周末";
            return string.Join("、", ordered.Select(d => WeekdayLabels[d - 1]));
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    /// <summary>解析教室/教学楼匹配关键字列表（留空表示不限教室）。</summary>
    public static List<string> ParseLocationKeywords(string? expression)
    {
        var text = (expression ?? string.Empty).Trim();
        if (text.Length == 0 || text == "*" || text == "全部" || text == "不限")
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in text.Split([',', '，', '、', ';', '；', '/', '|', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            if (token.Length > 0 && seen.Add(token))
                result.Add(token);
        }
        return result;
    }

    public static bool LocationMatches(string? location, IReadOnlyList<string> keywords)
    {
        if (keywords.Count == 0) return true;
        if (string.IsNullOrWhiteSpace(location)) return false;
        foreach (var kw in keywords)
        {
            if (location.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsWildcardProfile(PeriodScheduleProfile profile) =>
        IsDefaultAllWeeks(profile.ActiveWeeks)
        && IsDefaultAllWeekdays(profile.ActiveWeekdays)
        && ParseLocationKeywords(profile.LocationKeywords).Count == 0;

    /// <summary>生成单套时间表的简明生效规则徽标（供下拉选择器和状态摘要显示）。</summary>
    public static string FormatProfileRuleSummary(string? activeWeeks, string? activeWeekdays, string? locationKeywords)
    {
        var tags = new List<string>();
        if (!IsDefaultAllWeeks(activeWeeks))
            tags.Add(FormatActiveWeeksLabel(activeWeeks));
        if (!IsDefaultAllWeekdays(activeWeekdays))
            tags.Add(FormatActiveWeekdaysLabel(activeWeekdays));
        var kws = ParseLocationKeywords(locationKeywords);
        if (kws.Count > 0)
        {
            var preview = kws.Count <= 3
                ? string.Join("/", kws)
                : $"{string.Join("/", kws.Take(3))}等{kws.Count}项";
            tags.Add($"教室:{preview}");
        }

        return tags.Count == 0 ? "默认兜底（全周·每天）" : string.Join(" · ", tags);
    }

    public static void ValidatePeriodSchedules(IReadOnlyList<PeriodScheduleProfile> profiles)
    {
        if (profiles.Count == 0)
            throw new ArgumentException("至少需要保留 1 套节次时间表");

        for (var i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            var label = string.IsNullOrWhiteSpace(p.Name) ? $"第 {i + 1} 套时间表" : $"「{p.Name.Trim()}」";
            if (string.IsNullOrWhiteSpace(p.Name))
                throw new ArgumentException($"第 {i + 1} 套时间表的名称不能为空");
            try
            {
                _ = ParseActiveWeeks(p.ActiveWeeks);
                _ = ParseActiveWeekdays(p.ActiveWeekdays);
                ValidatePeriods(p.Periods);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"{label}：{ex.Message}", ex);
            }
        }
    }

    public static List<PeriodScheduleProfile> NormalizePeriodSchedules(
        IReadOnlyList<PeriodScheduleProfile>? raw,
        IReadOnlyList<PeriodSlot>? legacyPeriods = null)
    {
        var result = new List<PeriodScheduleProfile>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var profile in raw ?? [])
        {
            if (profile is null) continue;
            var id = string.IsNullOrWhiteSpace(profile.Id)
                ? $"ps-{Guid.NewGuid():N}"[..11]
                : profile.Id.Trim();
            while (!seenIds.Add(id))
                id = $"ps-{Guid.NewGuid():N}"[..11];

            var name = string.IsNullOrWhiteSpace(profile.Name) ? $"时间表 {result.Count + 1}" : profile.Name.Trim();
            var activeWeeks = (profile.ActiveWeeks ?? string.Empty).Trim();
            try { _ = ParseActiveWeeks(activeWeeks); }
            catch (ArgumentException) { activeWeeks = string.Empty; }

            var activeWeekdays = (profile.ActiveWeekdays ?? string.Empty).Trim();
            try { _ = ParseActiveWeekdays(activeWeekdays); }
            catch (ArgumentException) { activeWeekdays = string.Empty; }

            var locationKeywords = (profile.LocationKeywords ?? string.Empty).Trim();

            result.Add(new PeriodScheduleProfile
            {
                Id = id,
                Name = name,
                ActiveWeeks = activeWeeks,
                ActiveWeekdays = activeWeekdays,
                LocationKeywords = locationKeywords,
                Periods = NormalizePeriods(profile.Periods),
            });
        }

        if (result.Count == 0)
        {
            if (legacyPeriods is { Count: > 0 })
            {
                result.Add(new PeriodScheduleProfile
                {
                    Id = "default-standard",
                    Name = "标准作息（明德/至善等）",
                    ActiveWeeks = string.Empty,
                    ActiveWeekdays = string.Empty,
                    LocationKeywords = string.Empty,
                    Periods = NormalizePeriods(legacyPeriods),
                });
            }
            else
            {
                return CreateDefaultPeriodSchedules();
            }
        }

        return result;
    }

    public static IReadOnlyList<PeriodSlot> GetDefaultPeriods(
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        IReadOnlyList<PeriodSlot>? fallback = null)
    {
        if (profiles is { Count: > 0 })
        {
            var defaultProfile = profiles.FirstOrDefault(IsWildcardProfile)
                ?? profiles.FirstOrDefault(p => IsDefaultAllWeeks(p.ActiveWeeks) && ParseLocationKeywords(p.LocationKeywords).Count == 0)
                ?? profiles[0];
            if (defaultProfile.Periods is { Count: > 0 })
                return defaultProfile.Periods;
        }
        return fallback is { Count: > 0 } ? fallback : DefaultPeriods;
    }

    /// <summary>
    /// 按周次 + 星期几 + 教室三维匹配最合适的时间表方案：
    /// 1) 所有非空条件必须同时满足；
    /// 2) 命中的条件维度越多越优先（3 维 &gt; 2 维 &gt; 1 维 &gt; 默认兜底）；
    /// 3) 同维度数量时按「教室 &gt; 星期 &gt; 周次」优先，同分按列表顺序取首项；
    /// 4) 若均未命中，则回退至默认兜底方案或首套方案。
    /// </summary>
    public static PeriodScheduleProfile? ResolveProfileForCourse(
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        int weekNumber,
        int weekday,
        string? location)
    {
        if (profiles is null || profiles.Count == 0) return null;

        PeriodScheduleProfile? best = null;
        var bestScore = -1;
        PeriodScheduleProfile? wildcardFallback = null;

        foreach (var profile in profiles)
        {
            if (IsWildcardProfile(profile))
            {
                wildcardFallback ??= profile;
                if (bestScore < 0)
                {
                    best = profile;
                    bestScore = 0;
                }
                continue;
            }

            HashSet<int>? weekSet;
            HashSet<int>? daySet;
            try
            {
                weekSet = ParseActiveWeeks(profile.ActiveWeeks);
                daySet = ParseActiveWeekdays(profile.ActiveWeekdays);
            }
            catch (ArgumentException)
            {
                continue;
            }

            var keywords = ParseLocationKeywords(profile.LocationKeywords);

            if (weekSet is not null && (weekNumber < 1 || !weekSet.Contains(weekNumber)))
                continue;
            if (daySet is not null && (weekday is < 1 or > 7 || !daySet.Contains(weekday)))
                continue;
            if (keywords.Count > 0 && !LocationMatches(location, keywords))
                continue;

            var hasLoc = keywords.Count > 0;
            var hasDay = daySet is not null;
            var hasWeek = weekSet is not null;
            var dims = (hasLoc ? 1 : 0) + (hasDay ? 1 : 0) + (hasWeek ? 1 : 0);
            var weight = (hasLoc ? 4 : 0) + (hasDay ? 2 : 0) + (hasWeek ? 1 : 0);
            var score = dims * 10 + weight;

            if (score > bestScore)
            {
                bestScore = score;
                best = profile;
            }
        }

        return best ?? wildcardFallback ?? profiles[0];
    }

    public static IReadOnlyList<PeriodSlot> ResolvePeriodsForCourse(
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        int weekNumber,
        int weekday,
        string? location,
        IReadOnlyList<PeriodSlot>? fallback = null)
    {
        var profile = ResolveProfileForCourse(profiles, weekNumber, weekday, location);
        if (profile is { Periods.Count: > 0 })
            return profile.Periods;
        return fallback is { Count: > 0 } ? fallback : DefaultPeriods;
    }

    /// <summary>
    /// 按周次 + 星期 + 教室解析单门课的实际上下课时间及命中的方案名。
    /// </summary>
    public static (string StartTime, string EndTime, bool OutOfRange, string ProfileName) ResolveSessionTime(
        ScheduleItem item,
        int weekNumber,
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        IReadOnlyList<PeriodSlot>? fallbackPeriods = null)
    {
        var profile = ResolveProfileForCourse(profiles, weekNumber, item.Weekday, item.Location);
        var periods = profile is { Periods.Count: > 0 }
            ? (IReadOnlyList<PeriodSlot>)profile.Periods
            : (fallbackPeriods is { Count: > 0 } ? fallbackPeriods : DefaultPeriods);
        var (start, end, outOfRange) = ResolveSessionTime(item, periods);
        return (start, end, outOfRange, profile?.Name ?? string.Empty);
    }

    /// <summary>
    /// 解析指定教学周的「基准时间表」（供周视图左侧节次刻度轴使用）：
    /// 忽略按教室/按星期限定的局部规则，仅在通用方案中按周次匹配，未命中回退默认方案。
    /// </summary>
    public static PeriodScheduleProfile? ResolveProfileForWeek(
        IReadOnlyList<PeriodScheduleProfile>? profiles, int weekNumber)
    {
        if (profiles is null || profiles.Count == 0) return null;

        PeriodScheduleProfile? fallbackDefault = null;
        foreach (var profile in profiles)
        {
            if (ParseLocationKeywords(profile.LocationKeywords).Count > 0)
                continue;
            if (!IsDefaultAllWeekdays(profile.ActiveWeekdays))
                continue;

            if (IsDefaultAllWeeks(profile.ActiveWeeks))
            {
                fallbackDefault ??= profile;
                continue;
            }

            try
            {
                var set = ParseActiveWeeks(profile.ActiveWeeks);
                if (set is not null && set.Contains(weekNumber))
                    return profile;
            }
            catch (ArgumentException)
            {
                // 忽略单条损坏规则，继续匹配其余方案
            }
        }

        return fallbackDefault ?? profiles.FirstOrDefault(IsWildcardProfile) ?? profiles[0];
    }

    public static IReadOnlyList<PeriodSlot> ResolvePeriodsForWeek(
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        int weekNumber,
        IReadOnlyList<PeriodSlot>? fallback = null)
    {
        var profile = ResolveProfileForWeek(profiles, weekNumber);
        if (profile is { Periods.Count: > 0 })
            return profile.Periods;
        return fallback is { Count: > 0 } ? fallback : DefaultPeriods;
    }

    /// <summary>导出时间表集合为可读 JSON 文本（支持跨设备/双端分享）。</summary>
    public static string ExportPeriodSchedulesJson(IReadOnlyList<PeriodScheduleProfile> profiles)
    {
        ValidatePeriodSchedules(profiles);
        var bundle = new PeriodScheduleBundle
        {
            Version = 1,
            Profiles = profiles.Select(p => new PeriodScheduleProfile
            {
                Id = string.IsNullOrWhiteSpace(p.Id) ? $"ps-{Guid.NewGuid():N}"[..11] : p.Id.Trim(),
                Name = p.Name.Trim(),
                ActiveWeeks = (p.ActiveWeeks ?? string.Empty).Trim(),
                ActiveWeekdays = (p.ActiveWeekdays ?? string.Empty).Trim(),
                LocationKeywords = (p.LocationKeywords ?? string.Empty).Trim(),
                Periods = ClonePeriods(p.Periods),
            }).ToList(),
        };
        return JsonSerializer.Serialize(bundle, AppJsonContext.Default.PeriodScheduleBundle);
    }

    /// <summary>
    /// 从 JSON 文本导入时间表集合（支持 <see cref="PeriodScheduleBundle"/>、
    /// <see cref="List{PeriodScheduleProfile}"/>、单个 <see cref="PeriodScheduleProfile"/> 或纯 <see cref="List{PeriodSlot}"/>）。
    /// 全部校验通过后才返回，否则抛出带中文原因的 <see cref="ArgumentException"/>。
    /// </summary>
    public static List<PeriodScheduleProfile> ImportPeriodSchedulesJson(string rawJson)
    {
        var json = (rawJson ?? string.Empty).TrimStart('\uFEFF').Trim();
        if (json.Length == 0)
            throw new ArgumentException("导入文件内容为空");

        List<PeriodScheduleProfile>? parsed = null;
        try
        {
            if (json.StartsWith('['))
            {
                // 既支持 PeriodScheduleProfile[] 也支持旧的 PeriodSlot[]
                if (json.Contains("\"periods\"", StringComparison.OrdinalIgnoreCase)
                    || json.Contains("\"activeWeeks\"", StringComparison.OrdinalIgnoreCase)
                    || json.Contains("\"activeWeekdays\"", StringComparison.OrdinalIgnoreCase)
                    || json.Contains("\"locationKeywords\"", StringComparison.OrdinalIgnoreCase))
                {
                    parsed = JsonSerializer.Deserialize(json, AppJsonContext.Default.ListPeriodScheduleProfile);
                }
                else
                {
                    var slots = JsonSerializer.Deserialize(json, AppJsonContext.Default.ListPeriodSlot);
                    if (slots is { Count: > 0 })
                    {
                        parsed =
                        [
                            new PeriodScheduleProfile
                            {
                                Id = $"imp-{Guid.NewGuid():N}"[..12],
                                Name = "导入的时间表",
                                ActiveWeeks = string.Empty,
                                ActiveWeekdays = string.Empty,
                                LocationKeywords = string.Empty,
                                Periods = slots,
                            },
                        ];
                    }
                }
            }
            else if (json.StartsWith('{'))
            {
                var bundle = JsonSerializer.Deserialize(json, AppJsonContext.Default.PeriodScheduleBundle);
                if (bundle is { Profiles.Count: > 0 })
                {
                    parsed = bundle.Profiles;
                }
                else
                {
                    var single = JsonSerializer.Deserialize(json, AppJsonContext.Default.PeriodScheduleProfile);
                    if (single is { Periods.Count: > 0 })
                        parsed = [single];
                }
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"时间表 JSON 格式无效：{ex.Message}", ex);
        }

        if (parsed is null || parsed.Count == 0)
            throw new ArgumentException("未在文件中识别到有效的节次时间表（请确认文件为导出的时间表 JSON）");

        var cleaned = new List<PeriodScheduleProfile>();
        foreach (var p in parsed)
        {
            var sorted = (p.Periods ?? []).OrderBy(s => s.Period).ToList();
            cleaned.Add(new PeriodScheduleProfile
            {
                Id = string.IsNullOrWhiteSpace(p.Id) ? $"imp-{Guid.NewGuid():N}"[..12] : p.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(p.Name) ? $"导入时间表 {cleaned.Count + 1}" : p.Name.Trim(),
                ActiveWeeks = (p.ActiveWeeks ?? string.Empty).Trim(),
                ActiveWeekdays = (p.ActiveWeekdays ?? string.Empty).Trim(),
                LocationKeywords = (p.LocationKeywords ?? string.Empty).Trim(),
                Periods = sorted,
            });
        }

        ValidatePeriodSchedules(cleaned);
        return cleaned;
    }

    // ---------------- 周次与日期 ----------------

    /// <summary>解析 <c>yyyy-MM-dd</c>；非法返回 null。</summary>
    public static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", out var d) ? d : null;

    /// <summary>规整到所在周的周一（周日归上一周）。</summary>
    public static DateOnly MondayOf(DateOnly date) =>
        date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    /// <summary>
    /// 计算某天是学期第几周（1 基）。无有效基准或日期非法时返回 null；
    /// 早于第 1 周按第 1 周处理。
    /// </summary>
    public static int? ComputeWeekNumber(string? date, string? termStartDate)
    {
        var today = ParseDate(date);
        var term = ParseDate(termStartDate);
        if (today is null || term is null) return null;

        var days = MondayOf(today.Value).DayNumber - MondayOf(term.Value).DayNumber;
        return Math.Max(1, days / 7 + 1);
    }

    /// <summary>第 N 周的周一日期；基准非法返回 null。</summary>
    public static DateOnly? WeekStartDate(string? termStartDate, int weekNumber)
    {
        var term = ParseDate(termStartDate);
        if (term is null || weekNumber < 1) return null;
        return MondayOf(term.Value).AddDays((weekNumber - 1) * 7);
    }

    /// <summary>从某周周一展开连续若干天的日期（默认 7 天），用于表头。</summary>
    public static List<string> WeekDates(string? mondayIso, int count = 7)
    {
        var monday = ParseDate(mondayIso);
        if (monday is null) return [];
        var start = MondayOf(monday.Value);
        return Enumerable.Range(0, count).Select(i => start.AddDays(i).ToString("yyyy-MM-dd")).ToList();
    }

    /// <summary>
    /// 按学期筛条目。
    /// <para>
    /// <paramref name="term"/> 为 0（未配置/旧数据）时**不过滤**；条目自身 <c>Term</c> 为 0
    /// （早期版本导入、没写学期）时也保留——宁可多显示，也不能把用户的课全藏起来。
    /// </para>
    /// <para>
    /// 为什么要 filter：<see cref="ScheduleMerge"/> 刻意「绝不删除」，换学期重新导入后
    /// 旧学期课程仍留在 schedule.json；不筛就会在新学期按新日期显示，甚至继续发上课提醒。
    /// </para>
    /// </summary>
    public static List<ScheduleItem> ForTerm(IEnumerable<ScheduleItem> items, int term) =>
        term == 0 ? items.ToList() : items.Where(i => i.Term == 0 || i.Term == term).ToList();

    /// <summary>
    /// 按周次 / 单双周 / 学期过滤条目。
    /// </summary>
    public static List<ScheduleItem> FilterForWeek(IEnumerable<ScheduleItem> items, int weekNumber, int? term = null) =>
        items.Where(i =>
            (term is null || i.Term == term)
            && weekNumber >= i.StartWeek
            && weekNumber <= i.EndWeek
            && ParityMatches(weekNumber, i.WeekParity)).ToList();

    /// <summary>
    /// 把条目展开为具体日期的课次（按起止周与单双周逐周展开，再按日期过滤）。
    /// </summary>
    /// <param name="items">条目。</param>
    /// <param name="termStartDate">学期第一周周一（yyyy-MM-dd）；非法则返回空。</param>
    /// <param name="periods">节次时间表（用于推导实际时间）。</param>
    /// <param name="fromDate">起始日期（含）；null = 今天。</param>
    /// <param name="days">展开天数。</param>
    /// <param name="term">学期过滤；null = 不过滤。</param>
    public static List<ClassSession> Expand(
        IEnumerable<ScheduleItem> items,
        string? termStartDate,
        IReadOnlyList<PeriodSlot> periods,
        string? fromDate = null,
        int days = 14,
        int? term = null) =>
        Expand(items, termStartDate, profiles: null, fallbackPeriods: periods, fromDate, days, term);

    /// <summary>
    /// 按周生效的多时间表展开具体日期的课次：每周自动取该周命中的时间表推导上下课时间，
    /// 并自动应用节假日调休（<see cref="ScheduleOverrideKind.SwapWeekday"/>）、单次停课与改教室/节次。
    /// </summary>
    public static List<ClassSession> Expand(
        IEnumerable<ScheduleItem> items,
        string? termStartDate,
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        IReadOnlyList<PeriodSlot>? fallbackPeriods = null,
        string? fromDate = null,
        int days = 14,
        int? term = null,
        IReadOnlyList<ScheduleOverride>? overrides = null)
    {
        var termStart = ParseDate(termStartDate);
        if (termStart is null) return [];

        var monday = MondayOf(termStart.Value);
        var from = ParseDate(fromDate) ?? DateOnly.FromDateTime(DateTime.Now);
        var until = from.AddDays(days);
        var filteredItems = (term is null ? items : items.Where(i => i.Term == term)).ToList();

        var swapByDate = new Dictionary<string, ScheduleOverride>(StringComparer.Ordinal);
        var itemOverridesByDate = new Dictionary<(string Date, string ItemId), ScheduleOverride>();
        if (overrides is { Count: > 0 })
        {
            foreach (var ov in overrides)
            {
                if (string.IsNullOrWhiteSpace(ov.Date)) continue;
                if (ov.Kind == ScheduleOverrideKind.SwapWeekday)
                    swapByDate[ov.Date] = ov;
                else if (!string.IsNullOrWhiteSpace(ov.ScheduleItemId))
                    itemOverridesByDate[(ov.Date, ov.ScheduleItemId!)] = ov;
            }
        }

        var sessions = new List<ClassSession>();
        for (var date = from; date < until; date = date.AddDays(1))
        {
            var offset = date.DayNumber - monday.DayNumber;
            if (offset < 0) continue;
            var week = offset / 7 + 1;
            if (week > MaxWeek) continue;

            var dateStr = date.ToString("yyyy-MM-dd");
            var effectiveWeekday = offset % 7 + 1;

            if (swapByDate.TryGetValue(dateStr, out var swap))
            {
                if (swap.SubstituteWeekday == 0) continue; // 当天整天放假停课
                effectiveWeekday = swap.SubstituteWeekday;
            }

            foreach (var item in filteredItems)
            {
                if (item.Weekday != effectiveWeekday) continue;
                if (week < item.StartWeek || week > item.EndWeek) continue;
                if (!ParityMatches(week, item.WeekParity)) continue;

                var location = item.Location;
                var startPeriod = item.StartPeriod;
                var endPeriod = item.EndPeriod;

                if (itemOverridesByDate.TryGetValue((dateStr, item.Id), out var ov))
                {
                    if (ov.Kind == ScheduleOverrideKind.CancelCourse) continue;
                    if (ov.Kind == ScheduleOverrideKind.ModifyCourse)
                    {
                        if (!string.IsNullOrWhiteSpace(ov.OverrideLocation))
                            location = ov.OverrideLocation;
                        if (ov.OverrideStartPeriod is { } sp && sp >= 1 && sp <= MaxPeriod)
                            startPeriod = sp;
                        if (ov.OverrideEndPeriod is { } ep && ep >= startPeriod && ep <= MaxPeriod)
                            endPeriod = ep;
                    }
                }

                var coursePeriods = ResolvePeriodsForCourse(profiles, week, effectiveWeekday, location, fallbackPeriods);
                var startResolved = ResolvePeriodTime(coursePeriods, startPeriod);
                var endResolved = ResolvePeriodTime(coursePeriods, endPeriod);
                var startTime = startResolved?.StartTime ?? item.StartTime;
                var endTime = endResolved?.EndTime ?? item.EndTime;

                sessions.Add(new ClassSession
                {
                    Id = $"{item.Id}:{dateStr}",
                    ScheduleItemId = item.Id,
                    Name = item.Name,
                    Location = location,
                    Date = dateStr,
                    StartTime = startTime,
                    EndTime = endTime,
                });
            }
        }
        return sessions
            .OrderBy(s => s.Date, StringComparer.Ordinal)
            .ThenBy(s => s.StartTime, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>该校次是否落在已停用的节次上（用于周视图隐藏）。</summary>
    public static bool RangeIncludesDisabled(IReadOnlyList<PeriodSlot> periods, int startPeriod, int endPeriod)
    {
        var from = Math.Min(startPeriod, endPeriod);
        var to = Math.Max(startPeriod, endPeriod);
        for (var p = from; p <= to; p++)
        {
            if (p < 1 || p > periods.Count) continue;
            if (IsPeriodDisabled(periods[p - 1])) return true;
        }
        return false;
    }

    // ---------------- 上课提醒 ----------------

    /// <summary>该发提醒的一节课。</summary>
    /// <param name="Session">课次。</param>
    /// <param name="MinutesUntil">距上课还有多少分钟（向上取整，最小 1）。</param>
    public readonly record struct ClassReminder(ClassSession Session, int MinutesUntil);

    /// <summary>
    /// 找出「现在该提醒」的课次。**纯函数**，不碰时间也不碰通知，便于离线断言。
    /// <para>
    /// 规则（三条缺一不可）：
    /// </para>
    /// <list type="number">
    /// <item>还没提醒过（<paramref name="alreadyNotified"/> 里没有它）——否则每分钟都会重复提醒一次；</item>
    /// <item>还没开始上课——已开始的课再提醒没有意义，也避免「打开应用就被补一条过时提醒」；</item>
    /// <item>距上课时间不超过提前量——提前量设为 15 分钟，就不该在提前 40 分钟时提醒。</item>
    /// </list>
    /// <para>
    /// <paramref name="minutesBefore"/> 为 0 时按「关闭提醒」处理，直接返回空。
    /// </para>
    /// </summary>
    /// <param name="sessions">候选课次（通常只传今天的）。</param>
    /// <param name="now">当前时间。</param>
    /// <param name="minutesBefore">提前多少分钟提醒；0 = 不提醒。</param>
    /// <param name="alreadyNotified">已经提醒过的课次 Id。</param>
    public static List<ClassReminder> DueReminders(
        IEnumerable<ClassSession> sessions,
        DateTime now,
        int minutesBefore,
        IReadOnlySet<string> alreadyNotified)
    {
        var result = new List<ClassReminder>();
        if (minutesBefore <= 0) return result;

        var today = now.ToString("yyyy-MM-dd");
        foreach (var session in sessions)
        {
            // 只认今天：跨夜的候选（例如次日凌晨的课）不该在今晚被提醒。
            if (!string.Equals(session.Date, today, StringComparison.Ordinal)) continue;
            if (alreadyNotified.Contains(session.Id)) continue;

            if (!TryParseClock(session.StartTime, out var start)) continue;

            var until = start - now.TimeOfDay;
            // 已经上课了（或正好在上课）→ 不补提醒。
            if (until <= TimeSpan.Zero) continue;
            // 还早得很 → 等进入提前量窗口再说。
            if (until > TimeSpan.FromMinutes(minutesBefore)) continue;

            var minutes = (int)Math.Ceiling(until.TotalMinutes);
            result.Add(new ClassReminder(session, Math.Max(1, minutes)));
        }

        return result.OrderBy(r => r.Session.StartTime, StringComparer.Ordinal).ToList();
    }

    /// <summary>把 <c>HH:mm</c> 解析成一天内的偏移；格式非法返回 false。</summary>
    private static bool TryParseClock(string? value, out TimeSpan time)
    {
        time = default;
        if (!IsValidTime(value)) return false;
        time = new TimeSpan(int.Parse(value!.AsSpan(0, 2)), int.Parse(value.AsSpan(3, 2)), 0);
        return true;
    }

    /// <summary>
    /// 把一节课组装成通知内容。
    /// <para>与实际发送分离，便于离线自检校验「课次 → 通知文案」的映射。</para>
    /// </summary>
    public static AppNotification BuildReminderNotification(ClassSession session, int minutesUntil)
    {
        var where = string.IsNullOrWhiteSpace(session.Location) ? string.Empty : $" · {session.Location}";
        return new AppNotification(
            Title: session.Name,
            Body: $"{session.StartTime}-{session.EndTime}{where}",
            Attribution: minutesUntil <= 1 ? "马上上课" : $"{minutesUntil} 分钟后上课");
    }
}
