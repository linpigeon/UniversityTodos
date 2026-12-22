using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary><c>.wakeup_schedule</c> 导入结果。</summary>
public sealed record WakeUpImportResult(
    List<ScheduleItem> Items,
    List<PeriodSlot> Periods,
    string? TermStartDate,
    string? TableName,
    int TotalWeeks,
    List<string> Warnings);

/// <summary>
/// WakeUp 课程表标准 5 行 NDJSON（<c>.wakeup_schedule</c>）导入导出编解码器。
/// <para>
/// 支持：
/// 1) WakeUp 官方 5 行格式（行 1 时间表元信息 / 行 2 节次时间数组 / 行 3 课表配置与开学日期 /
///    行 4 课程基础信息 <c>CourseBaseBean[]</c> / 行 5 课程排期实例 <c>CourseDetailBean[]</c>）；
/// 2) 社区转换工具生成的扁平格式（直接把 <c>day/startSection/endSection/weeks</c> 写在行 4）。
/// </para>
/// 导出严格输出官方 5 行单行 JSON，可直接导入 WakeUp App 或分享给同学。
/// </summary>
public static class WakeUpScheduleCodec
{
    public static WakeUpImportResult Import(
        string content,
        int term,
        IReadOnlyList<PeriodSlot>? fallbackPeriods = null)
    {
        var warnings = new List<string>();
        var items = new List<ScheduleItem>();
        var periods = new List<PeriodSlot>();
        string? termStartDate = null;
        string? tableName = null;
        var totalWeeks = 20;

        if (string.IsNullOrWhiteSpace(content))
        {
            warnings.Add("文件内容为空");
            return new WakeUpImportResult(items, periods, termStartDate, tableName, totalWeeks, warnings);
        }

        var lines = content
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim().TrimStart('\uFEFF'))
            .Where(l => l.Length > 0)
            .ToList();

        if (lines.Count < 4)
        {
            warnings.Add($"格式不是标准的 WakeUp 课表文件（需要 4~5 行 JSON，当前仅 {lines.Count} 行）");
            return new WakeUpImportResult(items, periods, termStartDate, tableName, totalWeeks, warnings);
        }

        // Line 2: 节次时间列表 TimeDetailBean[]
        periods = ParseTimeDetails(lines[1], warnings);
        var effectivePeriods = periods.Count > 0
            ? periods
            : (fallbackPeriods is { Count: > 0 } ? Timetable.ClonePeriods(fallbackPeriods) : Timetable.CreateDefaultPeriods());

        // Line 3: 课表全局配置 TableBean（开学日期 / 名称 / 总周数）
        ParseTableConfig(lines[2], out tableName, out termStartDate, out totalWeeks);

        // Line 4 (+ optional Line 5): 课程基础 + 排期实例
        var hasLine5Array = lines.Count >= 5 && lines[4].StartsWith('[');
        if (hasLine5Array)
        {
            var baseMap = ParseCourseBases(lines[3], warnings);
            ParseCourseDetails(lines[4], baseMap, term, effectivePeriods, items, warnings);
            // 若 Line 5 没解析出任何项但 Line 4 本身自带扁平排期字段，尝试扁平解析
            if (items.Count == 0)
                ParseFlatCourses(lines[3], term, effectivePeriods, items, warnings);
        }
        else
        {
            ParseFlatCourses(lines[3], term, effectivePeriods, items, warnings);
        }

        return new WakeUpImportResult(items, periods, termStartDate, tableName, totalWeeks, warnings);
    }

    public static string Export(
        IEnumerable<ScheduleItem> items,
        IReadOnlyList<PeriodSlot> periods,
        string? termStartDate = null,
        string tableName = "我的课表",
        int totalWeeks = 20)
    {
        var activePeriods = Timetable.NormalizePeriods(periods);
        var itemList = items.ToList();
        var courseLen = InferClassMinutes(activePeriods);
        var startDate = Timetable.ParseDate(termStartDate) is { } d
            ? Timetable.MondayOf(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var sb = new StringBuilder();

        // Line 1: TimeTableBean
        using (var ms = new System.IO.MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("courseLen", courseLen);
                w.WriteNumber("id", 1);
                w.WriteString("name", "默认时间表");
                w.WriteBoolean("sameBreakLen", false);
                w.WriteBoolean("sameLen", true);
                w.WriteNumber("theBreakLen", 10);
                w.WriteEndObject();
            }
            sb.AppendLine(Encoding.UTF8.GetString(ms.ToArray()));
        }

        // Line 2: TimeDetailBean[]
        using (var ms = new System.IO.MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var p in activePeriods)
                {
                    w.WriteStartObject();
                    w.WriteString("endTime", p.EndTime);
                    w.WriteNumber("node", p.Period);
                    w.WriteString("startTime", p.StartTime);
                    w.WriteNumber("timeTable", 1);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            sb.AppendLine(Encoding.UTF8.GetString(ms.ToArray()));
        }

        // Line 3: TableBean
        using (var ms = new System.IO.MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("background", "");
                w.WriteNumber("courseTextColor", -1);
                w.WriteNumber("id", 1);
                w.WriteNumber("maxWeek", Math.Clamp(totalWeeks, 1, Timetable.MaxWeek));
                w.WriteNumber("nodes", activePeriods.Count);
                w.WriteBoolean("showOtherWeekCourse", true);
                w.WriteBoolean("showSat", true);
                w.WriteBoolean("showSun", true);
                w.WriteString("startDate", startDate);
                w.WriteBoolean("sundayFirst", false);
                w.WriteString("tableName", string.IsNullOrWhiteSpace(tableName) ? "我的课表" : tableName);
                w.WriteNumber("timeTable", 1);
                w.WriteNumber("type", 0);
                w.WriteEndObject();
            }
            sb.AppendLine(Encoding.UTF8.GetString(ms.ToArray()));
        }

        // 按课程名归并出 CourseBaseBean (Line 4) 与 CourseDetailBean (Line 5)
        var courseGroups = itemList
            .GroupBy(i => i.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select((g, idx) => (Id: idx, Name: g.First().Name.Trim(), Items: g.ToList()))
            .ToList();

        // Line 4: CourseBaseBean[]
        using (var ms = new System.IO.MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var g in courseGroups)
                {
                    var first = g.Items[0];
                    w.WriteStartObject();
                    w.WriteString("color", NormalizeHexColor(first.CustomColor) ?? CourseColor.For(g.Name, dark: false).Line);
                    w.WriteString("courseName", g.Name);
                    w.WriteNumber("credit", first.Credit ?? 0.0);
                    w.WriteNumber("id", g.Id);
                    w.WriteString("note", first.Note ?? string.Empty);
                    w.WriteNumber("tableId", 1);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            sb.AppendLine(Encoding.UTF8.GetString(ms.ToArray()));
        }

        // Line 5: CourseDetailBean[]
        using (var ms = new System.IO.MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var g in courseGroups)
                {
                    foreach (var it in g.Items)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("day", it.Weekday);
                        w.WriteNumber("endWeek", it.EndWeek);
                        w.WriteNumber("id", g.Id);
                        w.WriteNumber("level", 0);
                        w.WriteBoolean("ownTime", false);
                        w.WriteString("room", it.Location ?? string.Empty);
                        w.WriteNumber("startNode", it.StartPeriod);
                        w.WriteString("startTime", it.StartTime);
                        w.WriteNumber("startWeek", it.StartWeek);
                        w.WriteNumber("step", Math.Max(1, it.EndPeriod - it.StartPeriod + 1));
                        w.WriteNumber("tableId", 1);
                        w.WriteString("teacher", it.Teacher ?? string.Empty);
                        w.WriteNumber("type", it.WeekParity switch
                        {
                            WeekParity.Odd => 1,
                            WeekParity.Even => 2,
                            _ => 0,
                        });
                        w.WriteEndObject();
                    }
                }
                w.WriteEndArray();
            }
            sb.Append(Encoding.UTF8.GetString(ms.ToArray()));
        }

        return sb.ToString();
    }

    private sealed record CourseBaseInfo(string Name, string? Color, double? Credit, string? Note);

    private static List<PeriodSlot> ParseTimeDetails(string json, List<string> warnings)
    {
        var result = new List<PeriodSlot>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var node = ReadInt(el, "node") ?? ReadInt(el, "section") ?? ReadInt(el, "period") ?? 0;
                var start = NormalizeClock(ReadString(el, "startTime"));
                var end = NormalizeClock(ReadString(el, "endTime"));
                if (node < 1 || node > Timetable.MaxPeriod || start is null || end is null) continue;
                result.Add(new PeriodSlot { Period = node, StartTime = start, EndTime = end });
            }
            result.Sort((a, b) => a.Period.CompareTo(b.Period));
            // 仅当节次连续从 1 起且合法时采信
            if (result.Count > 0)
            {
                var normalized = new List<PeriodSlot>();
                for (var i = 0; i < result.Count; i++)
                {
                    if (result[i].Period != i + 1) return [];
                    normalized.Add(result[i]);
                }
                return normalized;
            }
        }
        catch (JsonException)
        {
            warnings.Add("WakeUp 时间段配置（第 2 行）解析失败，已沿用当前节次时间表");
        }
        return result;
    }

    private static void ParseTableConfig(string json, out string? tableName, out string? startDate, out int totalWeeks)
    {
        tableName = null;
        startDate = null;
        totalWeeks = 20;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            tableName = ReadString(doc.RootElement, "tableName")?.Trim();
            var rawDate = ReadString(doc.RootElement, "startDate")?.Trim();
            if (Timetable.ParseDate(rawDate) is { } parsed)
                startDate = Timetable.MondayOf(parsed).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var maxWeek = ReadInt(doc.RootElement, "maxWeek") ?? ReadInt(doc.RootElement, "weekCount");
            if (maxWeek is > 0 and <= Timetable.MaxWeek) totalWeeks = maxWeek.Value;
        }
        catch (JsonException)
        {
            // 配置行非必须，忽略即可
        }
    }

    private static Dictionary<int, CourseBaseInfo> ParseCourseBases(string json, List<string> warnings)
    {
        var map = new Dictionary<int, CourseBaseInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return map;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var id = ReadInt(el, "id");
                var name = ReadString(el, "courseName") ?? ReadString(el, "name");
                if (id is null || string.IsNullOrWhiteSpace(name)) continue;
                var color = NormalizeHexColor(ReadString(el, "color"));
                var credit = ReadDouble(el, "credit");
                var note = ReadString(el, "note")?.Trim();
                map[id.Value] = new CourseBaseInfo(
                    name.Trim(),
                    color,
                    credit is > 0 ? credit : null,
                    string.IsNullOrWhiteSpace(note) ? null : note);
            }
        }
        catch (JsonException)
        {
            warnings.Add("WakeUp 课程基础表（第 4 行）解析失败");
        }
        return map;
    }

    private static void ParseCourseDetails(
        string json,
        Dictionary<int, CourseBaseInfo> baseMap,
        int term,
        IReadOnlyList<PeriodSlot> periods,
        List<ScheduleItem> items,
        List<string> warnings)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var id = ReadInt(el, "id");
                CourseBaseInfo? info = null;
                if (id is not null) baseMap.TryGetValue(id.Value, out info);
                var name = info?.Name ?? ReadString(el, "courseName") ?? ReadString(el, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;

                AddScheduleEntry(el, name.Trim(), info?.Color, info?.Credit, info?.Note, term, periods, items);
            }
        }
        catch (JsonException)
        {
            warnings.Add("WakeUp 课程排期表（第 5 行）解析失败");
        }
    }

    private static void ParseFlatCourses(
        string json,
        int term,
        IReadOnlyList<PeriodSlot> periods,
        List<ScheduleItem> items,
        List<string> warnings)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var name = ReadString(el, "courseName") ?? ReadString(el, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var color = NormalizeHexColor(ReadString(el, "color"));
                var credit = ReadDouble(el, "credit");
                var note = ReadString(el, "note")?.Trim();
                AddScheduleEntry(el, name.Trim(), color, credit is > 0 ? credit : null, string.IsNullOrWhiteSpace(note) ? null : note, term, periods, items);
            }
        }
        catch (JsonException)
        {
            warnings.Add("WakeUp 扁平课程数组解析失败");
        }
    }

    private static void AddScheduleEntry(
        JsonElement el,
        string name,
        string? color,
        double? credit,
        string? note,
        int term,
        IReadOnlyList<PeriodSlot> periods,
        List<ScheduleItem> items)
    {
        var day = ReadInt(el, "day") ?? ReadInt(el, "weekday") ?? 0;
        if (day < 1 || day > 7) return;

        var startPeriod = ReadInt(el, "startNode") ?? ReadInt(el, "startSection") ?? ReadInt(el, "startPeriod") ?? 0;
        var step = ReadInt(el, "step");
        var endPeriod = ReadInt(el, "endNode") ?? ReadInt(el, "endSection") ?? ReadInt(el, "endPeriod")
            ?? (step is > 0 ? startPeriod + step.Value - 1 : startPeriod);
        if (startPeriod < 1 || endPeriod < startPeriod || endPeriod > Timetable.MaxPeriod) return;

        var room = (ReadString(el, "room") ?? ReadString(el, "position") ?? ReadString(el, "location"))?.Trim();
        var teacher = ReadString(el, "teacher")?.Trim();

        var segments = new List<(int StartWeek, int EndWeek, WeekParity Parity)>();
        if (el.TryGetProperty("weeks", out var weeksProp) && weeksProp.ValueKind == JsonValueKind.Array)
        {
            var rawWeeks = new List<int>();
            foreach (var w in weeksProp.EnumerateArray())
            {
                if (w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out var wi))
                    rawWeeks.Add(wi);
            }
            segments.AddRange(Timetable.CompressWeeksToSegments(rawWeeks));
        }
        else
        {
            var startWeek = ReadInt(el, "startWeek") ?? 1;
            var endWeek = ReadInt(el, "endWeek") ?? startWeek;
            if (startWeek < 1 || endWeek < startWeek || endWeek > Timetable.MaxWeek) return;
            var parity = (ReadInt(el, "type") ?? 0) switch
            {
                1 => WeekParity.Odd,
                2 => WeekParity.Even,
                _ => WeekParity.Every,
            };
            segments.Add((startWeek, endWeek, parity));
        }

        var startTime = Timetable.ResolvePeriodTime(periods, startPeriod)?.StartTime ?? "08:00";
        var endTime = Timetable.ResolvePeriodTime(periods, endPeriod)?.EndTime ?? "09:40";

        foreach (var (sw, ew, parity) in segments)
        {
            var item = new ScheduleItem
            {
                Name = name,
                Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
                Location = string.IsNullOrWhiteSpace(room) ? null : room,
                Weekday = day,
                StartPeriod = startPeriod,
                EndPeriod = endPeriod,
                StartWeek = sw,
                EndWeek = ew,
                WeekParity = parity,
                StartTime = startTime,
                EndTime = endTime,
                Term = term,
                CustomColor = color,
                Credit = credit,
                Note = note,
            };
            item.Id = ScheduleStore.StableIdOf(item);
            items.Add(item);
        }
    }

    private static int InferClassMinutes(IReadOnlyList<PeriodSlot> periods)
    {
        foreach (var p in periods)
        {
            if (Timetable.IsPeriodDisabled(p)) continue;
            if (TimeSpan.TryParseExact(p.StartTime, @"hh\:mm", CultureInfo.InvariantCulture, out var s)
                && TimeSpan.TryParseExact(p.EndTime, @"hh\:mm", CultureInfo.InvariantCulture, out var e)
                && e > s)
            {
                return (int)(e - s).TotalMinutes;
            }
        }
        return 45;
    }

    private static string? NormalizeClock(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 4 && s[1] == ':') s = "0" + s;
        if (s.Length > 5 && s[2] == ':') s = s[..5];
        return Timetable.IsValidTime(s) ? s : null;
    }

    private static string? NormalizeHexColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('#') && s.Length == 9) s = "#" + s[3..]; // #AARRGGBB -> #RRGGBB
        if (s.Length == 7 && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit))
            return s.ToUpperInvariant();
        return null;
    }

    private static string? ReadString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? ReadInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    private static double? ReadDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }
}
