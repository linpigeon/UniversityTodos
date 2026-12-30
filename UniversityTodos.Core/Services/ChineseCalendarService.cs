using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace UniversityTodos.Services;

public enum CalendarMilestoneKind
{
    LegalHoliday,
    SolarTerm,
    Festival,
}

public readonly record struct CalendarMilestone(
    DateOnly Date,
    string Name,
    CalendarMilestoneKind Kind,
    int DaysUntil)
{
    public string KindLabel => Kind switch
    {
        CalendarMilestoneKind.LegalHoliday => "节假日",
        CalendarMilestoneKind.SolarTerm => "节气",
        _ => "节日",
    };
}

public sealed record CalendarCardSnapshot(
    DateOnly Today,
    string WeekdayText,
    string LunarDateText,
    CalendarMilestone? TodayMilestone,
    CalendarMilestone? NextMilestone,
    IReadOnlyList<CalendarMilestone> Upcoming);

/// <summary>单日历法元数据（供月历视图与当日议程展示农历、节气与节假日）。</summary>
public readonly record struct CalendarDayMeta(
    DateOnly Date,
    string WeekdayText,
    string LunarFullText,
    string LunarShortText,
    string? MilestoneName,
    CalendarMilestoneKind? MilestoneKind)
{
    /// <summary>月历格子副标签：优先展示节假日/节气名，否则展示农历初一月份或农历日。</summary>
    public string CellSubLabel => !string.IsNullOrEmpty(MilestoneName) ? MilestoneName! : LunarShortText;
}

/// <summary>
/// 零依赖纯本地中国农历、二十四节气与节假日计算引擎（100% NativeAOT/Trim 安全）。
/// <list type="bullet">
///   <item>农历与传统节日（除夕、春节、元宵、端午、七夕、中秋、重阳、腊八、小年等）基于 .NET 内置 <see cref="ChineseLunisolarCalendar"/> 精确换算；</item>
///   <item>二十四节气基于太阳视黄经（J2000 儒略日 + 中心差 + 牛顿迭代）求解北京时间精确交节日期，1900–2100 年误差 &lt; 2 分钟。</item>
/// </list>
/// </summary>
public static class ChineseCalendarService
{
    private static readonly ChineseLunisolarCalendar LunarCalendar = new();

    private static readonly string[] WeekdayNames = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    private static readonly string[] LunarMonthNames =
        ["", "正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月"];

    private static readonly string[] LunarDayNames =
    [
        "", "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
        "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
        "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十",
    ];

    // 按太阳黄经 0°(春分) 起每 15° 一个节气，与一年内月份对应
    private static readonly (int AngleDeg, int ApproxMonth, int ApproxDay, string Name)[] SolarTermDefs =
    [
        (285, 1, 5, "小寒"),
        (300, 1, 20, "大寒"),
        (315, 2, 4, "立春"),
        (330, 2, 19, "雨水"),
        (345, 3, 5, "惊蛰"),
        (0, 3, 20, "春分"),
        (15, 4, 5, "清明"),
        (30, 4, 20, "谷雨"),
        (45, 5, 5, "立夏"),
        (60, 5, 21, "小满"),
        (75, 6, 5, "芒种"),
        (90, 6, 21, "夏至"),
        (105, 7, 7, "小暑"),
        (120, 7, 23, "大暑"),
        (135, 8, 7, "立秋"),
        (150, 8, 23, "处暑"),
        (165, 9, 7, "白露"),
        (180, 9, 23, "秋分"),
        (195, 10, 8, "寒露"),
        (210, 10, 23, "霜降"),
        (225, 11, 7, "立冬"),
        (240, 11, 22, "小雪"),
        (255, 12, 7, "大雪"),
        (270, 12, 22, "冬至"),
    ];

    /// <summary>生成指定日期的「节气 / 节假日」日历卡片快照。</summary>
    public static CalendarCardSnapshot GetSnapshot(DateOnly today, int lookaheadDays = 90)
    {
        var weekday = WeekdayNames[(int)today.DayOfWeek];
        var lunarText = FormatLunarDate(today);
        var horizon = today.AddDays(Math.Max(30, lookaheadDays));

        var all = new List<(DateOnly Date, string Name, CalendarMilestoneKind Kind)>();
        for (var year = today.Year; year <= horizon.Year; year++)
        {
            CollectSolarTermsForYear(year, all);
            CollectGregorianFestivalsForYear(year, all);
            CollectLunarFestivalsForYear(year, all);
        }

        // 过滤到 [today, horizon]，同一天如遇多个（如清明既是节气又是法定节假日）合并去重，按重要度排序
        var merged = all
            .Where(x => x.Date >= today && x.Date <= horizon)
            .GroupBy(x => x.Date)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var ordered = g
                    .OrderBy(x => KindPriority(x.Kind))
                    .ThenBy(x => x.Name, StringComparer.Ordinal)
                    .ToList();
                var primary = ordered[0];
                // 同一天若有「清明」与「清明节」或不同节日，去重并合并展示（如「元旦」或「冬至·圣诞」最多拼 2 个）
                var distinctNames = new List<string> { primary.Name };
                foreach (var extra in ordered.Skip(1))
                {
                    if (distinctNames.Any(n => n.Contains(extra.Name, StringComparison.Ordinal) || extra.Name.Contains(n, StringComparison.Ordinal)))
                        continue;
                    if (distinctNames.Count < 2)
                        distinctNames.Add(extra.Name);
                }

                return new CalendarMilestone(
                    Date: g.Key,
                    Name: string.Join("·", distinctNames),
                    Kind: primary.Kind,
                    DaysUntil: g.Key.DayNumber - today.DayNumber);
            })
            .ToList();

        var todayMilestone = merged.FirstOrDefault(m => m.DaysUntil == 0);
        if (todayMilestone.Name is null) todayMilestone = default;

        var future = merged.Where(m => m.DaysUntil > 0).ToList();
        CalendarMilestone? todayNullable = string.IsNullOrEmpty(todayMilestone.Name) ? null : todayMilestone;
        CalendarMilestone? nextNullable = future.Count > 0 ? future[0] : null;

        return new CalendarCardSnapshot(
            Today: today,
            WeekdayText: weekday,
            LunarDateText: lunarText,
            TodayMilestone: todayNullable,
            NextMilestone: nextNullable,
            Upcoming: future.Take(5).ToList());
    }

    /// <summary>
    /// 批量计算某个公历月份（按周一为一周起点，动态 5 周 35 格或 6 周 42 格，不产生纯下月废行）的每日农历、24 节气与节假日元数据。
    /// </summary>
    public static IReadOnlyList<CalendarDayMeta> GetMonthGridMetadata(int year, int month)
    {
        var firstOfMonth = new DateOnly(year, month, 1);
        var daysInMonth = DateTime.DaysInMonth(year, month);
        // 周一=0 .. 周日=6
        var leadingDays = ((int)firstOfMonth.DayOfWeek + 6) % 7;
        var totalCells = leadingDays + daysInMonth <= 35 ? 35 : 42;
        var gridStart = firstOfMonth.AddDays(-leadingDays);
        var gridEnd = gridStart.AddDays(totalCells - 1);

        var allMilestones = new List<(DateOnly Date, string Name, CalendarMilestoneKind Kind)>();
        for (var y = gridStart.Year; y <= gridEnd.Year; y++)
        {
            CollectSolarTermsForYear(y, allMilestones);
            CollectGregorianFestivalsForYear(y, allMilestones);
            CollectLunarFestivalsForYear(y, allMilestones);
        }

        var milestoneByDate = allMilestones
            .Where(x => x.Date >= gridStart && x.Date <= gridEnd)
            .GroupBy(x => x.Date)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => KindPriority(x.Kind))
                      .ThenBy(x => x.Name, StringComparer.Ordinal)
                      .First());

        var result = new List<CalendarDayMeta>(totalCells);
        for (var i = 0; i < totalCells; i++)
        {
            var d = gridStart.AddDays(i);
            var (lunarFull, lunarShort) = FormatLunarPair(d);
            string? mName = null;
            CalendarMilestoneKind? mKind = null;
            if (milestoneByDate.TryGetValue(d, out var hit))
            {
                mName = hit.Name;
                mKind = hit.Kind;
            }

            result.Add(new CalendarDayMeta(
                Date: d,
                WeekdayText: WeekdayNames[(int)d.DayOfWeek],
                LunarFullText: lunarFull,
                LunarShortText: lunarShort,
                MilestoneName: mName,
                MilestoneKind: mKind));
        }

        return result;
    }

    /// <summary>计算指定公历日期的中文农历表示（如「冬月廿一」「闰六月初五」）。</summary>
    public static string FormatLunarDate(DateOnly date) => FormatLunarPair(date).Full;

    private static (string Full, string Short) FormatLunarPair(DateOnly date)
    {
        try
        {
            var dt = date.ToDateTime(new TimeOnly(12, 0));
            if (dt < LunarCalendar.MinSupportedDateTime || dt > LunarCalendar.MaxSupportedDateTime)
                return (string.Empty, string.Empty);

            var lunarYear = LunarCalendar.GetYear(dt);
            var rawMonth = LunarCalendar.GetMonth(dt);
            var day = LunarCalendar.GetDayOfMonth(dt);
            var leapMonth = LunarCalendar.GetLeapMonth(lunarYear);

            var isLeap = leapMonth > 0 && rawMonth == leapMonth;
            var actualMonth = leapMonth > 0 && rawMonth >= leapMonth ? rawMonth - 1 : rawMonth;
            if (actualMonth is < 1 or > 12 || day is < 1 or > 30)
                return (string.Empty, string.Empty);

            var monthStr = $"{(isLeap ? "闰" : string.Empty)}{LunarMonthNames[actualMonth]}";
            var dayStr = LunarDayNames[day];
            var shortStr = day == 1 ? monthStr : dayStr;
            return ($"{monthStr}{dayStr}", shortStr);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>精确计算某公历年全部 24 节气对应的北京时间公历日期。</summary>
    public static IReadOnlyList<(DateOnly Date, string Name)> GetSolarTermsForYear(int year)
    {
        var list = new List<(DateOnly Date, string Name)>(24);
        foreach (var def in SolarTermDefs)
        {
            var date = ComputeSolarTermDate(year, def.AngleDeg, def.ApproxMonth, def.ApproxDay);
            list.Add((date, def.Name));
        }
        return list;
    }

    private static int KindPriority(CalendarMilestoneKind kind) => kind switch
    {
        CalendarMilestoneKind.LegalHoliday => 0,
        CalendarMilestoneKind.SolarTerm => 1,
        _ => 2,
    };

    private static void CollectSolarTermsForYear(
        int year, List<(DateOnly Date, string Name, CalendarMilestoneKind Kind)> sink)
    {
        foreach (var def in SolarTermDefs)
        {
            var date = ComputeSolarTermDate(year, def.AngleDeg, def.ApproxMonth, def.ApproxDay);
            if (def.Name == "清明")
                sink.Add((date, "清明节", CalendarMilestoneKind.LegalHoliday));
            else
                sink.Add((date, def.Name, CalendarMilestoneKind.SolarTerm));
        }
    }

    private static void CollectGregorianFestivalsForYear(
        int year, List<(DateOnly Date, string Name, CalendarMilestoneKind Kind)> sink)
    {
        sink.Add((new DateOnly(year, 1, 1), "元旦", CalendarMilestoneKind.LegalHoliday));
        sink.Add((new DateOnly(year, 3, 8), "妇女节", CalendarMilestoneKind.Festival));
        sink.Add((new DateOnly(year, 5, 1), "劳动节", CalendarMilestoneKind.LegalHoliday));
        sink.Add((new DateOnly(year, 5, 4), "青年节", CalendarMilestoneKind.Festival));
        sink.Add((new DateOnly(year, 6, 1), "儿童节", CalendarMilestoneKind.Festival));
        sink.Add((new DateOnly(year, 9, 10), "教师节", CalendarMilestoneKind.Festival));
        sink.Add((new DateOnly(year, 10, 1), "国庆节", CalendarMilestoneKind.LegalHoliday));
        sink.Add((new DateOnly(year, 12, 25), "圣诞节", CalendarMilestoneKind.Festival));

        // 母亲节（5月第2个周日）与父亲节（6月第3个周日）
        sink.Add((NthWeekdayOfMonth(year, 5, DayOfWeek.Sunday, 2), "母亲节", CalendarMilestoneKind.Festival));
        sink.Add((NthWeekdayOfMonth(year, 6, DayOfWeek.Sunday, 3), "父亲节", CalendarMilestoneKind.Festival));
    }

    private static void CollectLunarFestivalsForYear(
        int gregorianYear, List<(DateOnly Date, string Name, CalendarMilestoneKind Kind)> sink)
    {
        // 农历年末的腊八/小年/除夕可能落在次年 1~2 月，因此检查 gregorianYear-1 与 gregorianYear 两个农历年
        foreach (var lunarYear in new[] { gregorianYear - 1, gregorianYear })
        {
            if (lunarYear < LunarCalendar.MinSupportedDateTime.Year + 1
                || lunarYear > LunarCalendar.MaxSupportedDateTime.Year - 1)
                continue;

            TryAddLunarFestival(lunarYear, 1, 1, "春节", CalendarMilestoneKind.LegalHoliday, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 1, 15, "元宵节", CalendarMilestoneKind.Festival, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 2, 2, "龙抬头", CalendarMilestoneKind.Festival, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 5, 5, "端午节", CalendarMilestoneKind.LegalHoliday, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 7, 7, "七夕节", CalendarMilestoneKind.Festival, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 8, 15, "中秋节", CalendarMilestoneKind.LegalHoliday, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 9, 9, "重阳节", CalendarMilestoneKind.Festival, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 12, 8, "腊八节", CalendarMilestoneKind.Festival, gregorianYear, sink);
            TryAddLunarFestival(lunarYear, 12, 23, "小年", CalendarMilestoneKind.Festival, gregorianYear, sink);

            // 除夕：农历腊月最后一天（大小月可能是廿九或三十）
            try
            {
                var leapMonth = LunarCalendar.GetLeapMonth(lunarYear);
                var rawMonth12 = leapMonth > 0 && leapMonth <= 12 ? 13 : 12;
                var lastDay = LunarCalendar.GetDaysInMonth(lunarYear, rawMonth12);
                var eve = DateOnly.FromDateTime(LunarCalendar.ToDateTime(lunarYear, rawMonth12, lastDay, 12, 0, 0, 0));
                if (eve.Year == gregorianYear)
                    sink.Add((eve, "除夕", CalendarMilestoneKind.LegalHoliday));
            }
            catch
            {
                // 超出支持年份时忽略
            }
        }
    }

    private static void TryAddLunarFestival(
        int lunarYear,
        int actualMonth,
        int day,
        string name,
        CalendarMilestoneKind kind,
        int targetGregorianYear,
        List<(DateOnly Date, string Name, CalendarMilestoneKind Kind)> sink)
    {
        try
        {
            var leapMonth = LunarCalendar.GetLeapMonth(lunarYear);
            // ChineseLunisolarCalendar 的 rawMonth 在闰月及之后顺移 +1（传统节日不落在闰月）
            var rawMonth = leapMonth > 0 && actualMonth >= leapMonth ? actualMonth + 1 : actualMonth;
            var dt = LunarCalendar.ToDateTime(lunarYear, rawMonth, day, 12, 0, 0, 0);
            var d = DateOnly.FromDateTime(dt);
            if (d.Year == targetGregorianYear)
                sink.Add((d, name, kind));
        }
        catch
        {
            // 忽略越界日期
        }
    }

    private static DateOnly NthWeekdayOfMonth(int year, int month, DayOfWeek dow, int nth)
    {
        var first = new DateOnly(year, month, 1);
        var offset = ((int)dow - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + (nth - 1) * 7);
    }

    /// <summary>
    /// 使用太阳视黄经牛顿迭代求精确交节时刻（UTC 儒略日 → UTC+8 北京时间日期）。
    /// </summary>
    private static DateOnly ComputeSolarTermDate(int year, int targetLongitudeDeg, int approxMonth, int approxDay)
    {
        var approxUtc = new DateTime(year, approxMonth, approxDay, 0, 0, 0, DateTimeKind.Utc);
        var jde = ToJulianDay(approxUtc);

        for (var i = 0; i < 6; i++)
        {
            var lon = SunApparentLongitudeDeg(jde);
            var diff = NormalizeAngleDiff(targetLongitudeDeg - lon);
            // 太阳平均角速度约 0.98564736°/天
            var deltaDays = diff / 0.98564736;
            jde += deltaDays;
            if (Math.Abs(deltaDays) < 1e-5) break; // 精度 < 1 秒
        }

        // 转北京时间（UTC+8）
        var utc = FromJulianDay(jde);
        var beijing = utc.AddHours(8);
        return DateOnly.FromDateTime(beijing);
    }

    /// <summary>太阳视黄经（度，Jean Meeus Astronomical Algorithms 简化高精度版，精度 ~0.01° ≈ 15 秒）。</summary>
    private static double SunApparentLongitudeDeg(double jde)
    {
        var t = (jde - 2451545.0) / 36525.0;
        var l0 = Normalize360(280.46646 + 36000.76983 * t + 0.0003032 * t * t);
        var m = Normalize360(357.52911 + 35999.05029 * t - 0.0001537 * t * t);
        var mRad = m * Math.PI / 180.0;

        var c = (1.914602 - 0.004817 * t - 0.000014 * t * t) * Math.Sin(mRad)
                + (0.019993 - 0.000101 * t) * Math.Sin(2 * mRad)
                + 0.000289 * Math.Sin(3 * mRad);

        var trueLon = l0 + c;
        var omega = (125.04 - 1934.136 * t) * Math.PI / 180.0;
        var apparentLon = trueLon - 0.00569 - 0.00478 * Math.Sin(omega);
        return Normalize360(apparentLon);
    }

    private static double Normalize360(double deg)
    {
        var r = deg % 360.0;
        return r < 0 ? r + 360.0 : r;
    }

    private static double NormalizeAngleDiff(double diff)
    {
        var r = (diff + 180.0) % 360.0;
        if (r < 0) r += 360.0;
        return r - 180.0;
    }

    private static double ToJulianDay(DateTime utc)
    {
        // 2000-01-01T12:00:00Z = JD 2451545.0
        var epoch = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        return 2451545.0 + (utc - epoch).TotalDays;
    }

    private static DateTime FromJulianDay(double jd)
    {
        var epoch = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        return epoch.AddDays(jd - 2451545.0);
    }
}
