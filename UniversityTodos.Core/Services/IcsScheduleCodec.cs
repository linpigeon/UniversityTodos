using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary><c>.ics</c>（iCalendar / RFC 5545）导入结果。</summary>
public sealed record IcsImportResult(
    List<ScheduleItem> Items,
    List<PeriodSlot> InferredPeriods,
    string? InferredTermStartDate,
    List<string> Warnings);

/// <summary>
/// 标准 iCalendar（<c>.ics</c>）课表导入导出编解码器。
/// <para>
/// 导出可直接导入 Apple 日历 / Google Calendar / Outlook / 华为/小米日历；
/// 导入兼容各高校 <c>*-to-ics</c> 工具、WakeUp 导出的 <c>.ics</c>（含 <c>RRULE:FREQ=WEEKLY</c> 与逐次 VEVENT）。
/// </para>
/// </summary>
public static class IcsScheduleCodec
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    /// <summary>将整学期课表导出为标准 RFC 5545 <c>.ics</c> 文本（自动应用多套作息与调休停课）。</summary>
    public static string Export(
        IEnumerable<ScheduleItem> items,
        string? termStartDate,
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        IReadOnlyList<PeriodSlot>? fallbackPeriods = null,
        IReadOnlyList<ScheduleOverride>? overrides = null,
        int totalWeeks = 20,
        string calendarName = "大学课程表")
    {
        var startDate = Timetable.ParseDate(termStartDate) is { } d
            ? Timetable.MondayOf(d)
            : Timetable.MondayOf(DateOnly.FromDateTime(DateTime.Today));

        var weeks = Math.Clamp(totalWeeks, 1, Timetable.MaxWeek);
        var sessions = Timetable.Expand(
            items,
            startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            profiles,
            fallbackPeriods,
            fromDate: startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            days: weeks * 7,
            term: null,
            overrides: overrides);

        var itemById = items
            .GroupBy(i => i.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.Append("BEGIN:VCALENDAR\r\n");
        sb.Append("VERSION:2.0\r\n");
        sb.Append("PRODID:-//UniversityTodos//Timetable//ZH\r\n");
        sb.Append("CALSCALE:GREGORIAN\r\n");
        sb.Append("METHOD:PUBLISH\r\n");
        sb.Append($"X-WR-CALNAME:{EscapeText(calendarName)}\r\n");
        sb.Append("X-WR-TIMEZONE:Asia/Shanghai\r\n");
        sb.Append("BEGIN:VTIMEZONE\r\n");
        sb.Append("TZID:Asia/Shanghai\r\n");
        sb.Append("BEGIN:STANDARD\r\n");
        sb.Append("TZOFFSETFROM:+0800\r\n");
        sb.Append("TZOFFSETTO:+0800\r\n");
        sb.Append("TZNAME:CST\r\n");
        sb.Append("DTSTART:19700101T000000\r\n");
        sb.Append("END:STANDARD\r\n");
        sb.Append("END:VTIMEZONE\r\n");

        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        foreach (var s in sessions)
        {
            if (Timetable.ParseDate(s.Date) is not { } date) continue;
            var dtStart = $"{date:yyyyMMdd}T{s.StartTime.Replace(":", "")}00";
            var dtEnd = $"{date:yyyyMMdd}T{s.EndTime.Replace(":", "")}00";
            itemById.TryGetValue(s.ScheduleItemId, out var src);

            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append($"UID:{EscapeText(s.Id)}@universitytodos\r\n");
            sb.Append($"DTSTAMP:{stamp}\r\n");
            sb.Append($"DTSTART;TZID=Asia/Shanghai:{dtStart}\r\n");
            sb.Append($"DTEND;TZID=Asia/Shanghai:{dtEnd}\r\n");
            sb.Append($"SUMMARY:{EscapeText(s.Name)}\r\n");
            if (!string.IsNullOrWhiteSpace(s.Location))
                sb.Append($"LOCATION:{EscapeText(s.Location)}\r\n");
            var descParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(src?.Teacher)) descParts.Add($"教师：{src.Teacher}");
            if (src is not null) descParts.Add($"第 {src.StartPeriod}-{src.EndPeriod} 节");
            if (!string.IsNullOrWhiteSpace(src?.Note)) descParts.Add(src.Note);
            if (descParts.Count > 0)
                sb.Append($"DESCRIPTION:{EscapeText(string.Join("\n", descParts))}\r\n");
            sb.Append("END:VEVENT\r\n");
        }

        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private sealed record Occurrence(
        string Summary,
        string? Location,
        string? Teacher,
        DateOnly Date,
        string StartTime,
        string EndTime);

    /// <summary>解析标准 <c>.ics</c> 文件，自动展开周循环、匹配节次并压缩为 <see cref="ScheduleItem"/>。</summary>
    public static IcsImportResult Import(
        string content,
        int term,
        IReadOnlyList<PeriodSlot> existingPeriods,
        string? knownTermStartDate = null)
    {
        var warnings = new List<string>();
        var items = new List<ScheduleItem>();
        if (string.IsNullOrWhiteSpace(content))
        {
            warnings.Add("ICS 文件内容为空");
            return new IcsImportResult(items, [], null, warnings);
        }

        var unfolded = UnfoldLines(content);
        var occurrences = new List<Occurrence>();

        var inEvent = false;
        string? summary = null, location = null, description = null, rrule = null;
        DateTime? dtStart = null, dtEnd = null;

        foreach (var line in unfolded)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                summary = location = description = rrule = null;
                dtStart = dtEnd = null;
                continue;
            }
            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && !string.IsNullOrWhiteSpace(summary) && dtStart is { } st)
                {
                    var ed = dtEnd is { } e && e > st ? e : st.AddMinutes(90);
                    var teacher = ExtractTeacherFromDescription(description);
                    var startClock = $"{st.Hour:D2}:{st.Minute:D2}";
                    var endClock = $"{ed.Hour:D2}:{ed.Minute:D2}";

                    foreach (var date in ExpandRRuleDates(DateOnly.FromDateTime(st), rrule))
                    {
                        occurrences.Add(new Occurrence(
                            summary.Trim(),
                            string.IsNullOrWhiteSpace(location) ? null : location.Trim(),
                            teacher,
                            date,
                            startClock,
                            endClock));
                    }
                }
                inEvent = false;
                continue;
            }
            if (!inEvent) continue;

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var keyPart = line[..colon];
            var valPart = line[(colon + 1)..];
            var semi = keyPart.IndexOf(';');
            var propName = (semi > 0 ? keyPart[..semi] : keyPart).Trim().ToUpperInvariant();

            switch (propName)
            {
                case "SUMMARY":
                    summary = UnescapeText(valPart);
                    break;
                case "LOCATION":
                    location = UnescapeText(valPart);
                    break;
                case "DESCRIPTION":
                    description = UnescapeText(valPart);
                    break;
                case "RRULE":
                    rrule = valPart.Trim();
                    break;
                case "DTSTART":
                    dtStart = ParseIcsDateTime(valPart);
                    break;
                case "DTEND":
                    dtEnd = ParseIcsDateTime(valPart);
                    break;
            }
        }

        if (occurrences.Count == 0)
        {
            warnings.Add("未在 ICS 文件中解析出任何课程日程（VEVENT）");
            return new IcsImportResult(items, [], null, warnings);
        }

        var earliest = occurrences.Min(o => o.Date);
        var baseMonday = Timetable.ParseDate(knownTermStartDate) is { } known
            ? Timetable.MondayOf(known)
            : Timetable.MondayOf(earliest);
        // 若已知开学周一晚于最早课程超过 1 周，则改用最早课程所在周的周一
        if (baseMonday > Timetable.MondayOf(earliest))
            baseMonday = Timetable.MondayOf(earliest);

        var inferredTermStart = baseMonday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var periods = Timetable.NormalizePeriods(existingPeriods);

        var groups = occurrences.GroupBy(o =>
        {
            var offset = o.Date.DayNumber - baseMonday.DayNumber;
            var weekday = offset % 7 + 1;
            return (Summary: o.Summary, Location: o.Location ?? string.Empty, Teacher: o.Teacher ?? string.Empty, weekday, StartTime: o.StartTime, EndTime: o.EndTime);
        });

        foreach (var g in groups)
        {
            var weeks = g
                .Select(o => (o.Date.DayNumber - baseMonday.DayNumber) / 7 + 1)
                .Where(w => w >= 1 && w <= Timetable.MaxWeek)
                .ToList();
            if (weeks.Count == 0) continue;

            var (startPeriod, endPeriod) = MatchPeriods(periods, g.Key.StartTime, g.Key.EndTime);
            foreach (var (sw, ew, parity) in Timetable.CompressWeeksToSegments(weeks))
            {
                var item = new ScheduleItem
                {
                    Name = g.Key.Summary,
                    Teacher = string.IsNullOrWhiteSpace(g.Key.Teacher) ? null : g.Key.Teacher,
                    Location = string.IsNullOrWhiteSpace(g.Key.Location) ? null : g.Key.Location,
                    Weekday = g.Key.weekday,
                    StartPeriod = startPeriod,
                    EndPeriod = endPeriod,
                    StartWeek = sw,
                    EndWeek = ew,
                    WeekParity = parity,
                    StartTime = g.Key.StartTime,
                    EndTime = g.Key.EndTime,
                    Term = term,
                };
                item.Id = ScheduleStore.StableIdOf(item);
                items.Add(item);
            }
        }

        return new IcsImportResult(items, [], inferredTermStart, warnings);
    }

    private static (int StartPeriod, int EndPeriod) MatchPeriods(
        IReadOnlyList<PeriodSlot> periods, string startClock, string endClock)
    {
        var startMin = ClockToMinutes(startClock);
        var endMin = ClockToMinutes(endClock);
        if (periods.Count == 0 || startMin < 0 || endMin <= startMin) return (1, 2);

        var bestStart = 1;
        var bestStartDiff = int.MaxValue;
        var bestEnd = 1;
        var bestEndDiff = int.MaxValue;

        foreach (var p in periods)
        {
            if (Timetable.IsPeriodDisabled(p)) continue;
            var ps = ClockToMinutes(p.StartTime);
            var pe = ClockToMinutes(p.EndTime);
            var sd = Math.Abs(ps - startMin);
            if (sd < bestStartDiff)
            {
                bestStartDiff = sd;
                bestStart = p.Period;
            }
            var ed = Math.Abs(pe - endMin);
            if (ed < bestEndDiff)
            {
                bestEndDiff = ed;
                bestEnd = p.Period;
            }
        }
        if (bestEnd < bestStart) bestEnd = bestStart;
        return (bestStart, bestEnd);
    }

    private static int ClockToMinutes(string clock)
    {
        if (!Timetable.IsValidTime(clock)) return -1;
        return ((clock[0] - '0') * 10 + (clock[1] - '0')) * 60 + ((clock[3] - '0') * 10 + (clock[4] - '0'));
    }

    private static List<DateOnly> ExpandRRuleDates(DateOnly startDate, string? rrule)
    {
        if (string.IsNullOrWhiteSpace(rrule)) return [startDate];

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var seg in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = seg.IndexOf('=');
            if (eq > 0) parts[seg[..eq].Trim()] = seg[(eq + 1)..].Trim();
        }

        if (!parts.TryGetValue("FREQ", out var freq) || !freq.Equals("WEEKLY", StringComparison.OrdinalIgnoreCase))
            return [startDate];

        var interval = parts.TryGetValue("INTERVAL", out var iv) && int.TryParse(iv, out var parsedIv) && parsedIv >= 1
            ? Math.Min(parsedIv, 4)
            : 1;
        var maxCount = Timetable.MaxWeek;
        if (parts.TryGetValue("COUNT", out var cnt) && int.TryParse(cnt, out var parsedCnt) && parsedCnt >= 1)
            maxCount = Math.Min(parsedCnt, Timetable.MaxWeek);

        DateOnly? until = null;
        if (parts.TryGetValue("UNTIL", out var untilRaw) && ParseIcsDateTime(untilRaw) is { } untilDt)
            until = DateOnly.FromDateTime(untilDt);

        var dates = new List<DateOnly>();
        for (var i = 0; i < maxCount; i++)
        {
            var d = startDate.AddDays(i * 7 * interval);
            if (until is { } u && d > u) break;
            dates.Add(d);
        }
        return dates.Count > 0 ? dates : [startDate];
    }

    private static DateTime? ParseIcsDateTime(string raw)
    {
        var s = raw.Trim();
        if (s.EndsWith('Z') && DateTime.TryParseExact(
                s, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
        {
            return utc.Add(BeijingOffset);
        }
        if (DateTime.TryParseExact(s, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return local;
        if (DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
            return dateOnly;
        return null;
    }

    private static string? ExtractTeacherFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var m = Regex.Match(description, @"(?:教师|老师|任课教师|Teacher)[：:\s]+([^\r\n,;，；]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static List<string> UnfoldLines(string content)
    {
        var rawLines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var result = new List<string>(rawLines.Length);
        foreach (var line in rawLines)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && result.Count > 0)
                result[^1] += line[1..];
            else if (line.Length > 0)
                result.Add(line);
        }
        return result;
    }

    private static string EscapeText(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string UnescapeText(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('\\')) return text;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                var next = text[++i];
                sb.Append(next switch
                {
                    'n' or 'N' => '\n',
                    ',' => ',',
                    ';' => ';',
                    '\\' => '\\',
                    _ => next,
                });
            }
            else
            {
                sb.Append(text[i]);
            }
        }
        return sb.ToString();
    }
}
