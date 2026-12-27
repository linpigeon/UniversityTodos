using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>CSV/TSV 导入的一行解析结果。</summary>
/// <param name="RowNumber">原始行号（1 基，含表头）。</param>
/// <param name="Raw">原文（截断）。</param>
/// <param name="Item">解析成功时的条目。</param>
/// <param name="Error">失败原因。</param>
public sealed record ScheduleImportRow(int RowNumber, string Raw, ScheduleItem? Item, string? Error);

/// <summary>
/// 课表模板导入与导出（CSV / TSV / 文本）。
/// <para>
/// 支持两种模式：
/// <list type="bullet">
///   <item><b>智能表头识别</b>：首行包含表头时自动按列名映射，兼容 WakeUp 标准 7 列 CSV
///   （<c>课程名称,星期,开始节数,结束节数,老师,地点,周数</c>）、合并节次列（如 <c>1-2</c>）、
///   多段周数（如 <c>1-8、10-16单</c>）及自定义列顺序；</item>
///   <item><b>固定 11 列模板</b>（无表头时兜底）：
///   <c>课程名,教师,地点,星期,起始节,结束节,起始周,结束周,单双周,开始时间,结束时间</c>。</item>
/// </list>
/// 时间列可留空——自动按节次时间表推导。
/// </para>
/// </summary>
public static partial class ScheduleImport
{
    private sealed class ColumnMap
    {
        public int Name = -1;
        public int Teacher = -1;
        public int Location = -1;
        public int Weekday = -1;
        public int StartPeriod = -1;
        public int EndPeriod = -1;
        public int PeriodRange = -1;
        public int StartWeek = -1;
        public int EndWeek = -1;
        public int WeekExpr = -1;
        public int Parity = -1;
        public int StartTime = -1;
        public int EndTime = -1;
        public int Note = -1;
        public int Credit = -1;

        public static ColumnMap DefaultFixed() => new()
        {
            Name = 0,
            Teacher = 1,
            Location = 2,
            Weekday = 3,
            StartPeriod = 4,
            EndPeriod = 5,
            StartWeek = 6,
            EndWeek = 7,
            Parity = 8,
            StartTime = 9,
            EndTime = 10,
        };
    }

    private static readonly Dictionary<string, int> WeekdayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["周一"] = 1, ["星期一"] = 1, ["礼拜一"] = 1, ["mon"] = 1, ["monday"] = 1,
        ["周二"] = 2, ["星期二"] = 2, ["礼拜二"] = 2, ["tue"] = 2, ["tuesday"] = 2,
        ["周三"] = 3, ["星期三"] = 3, ["礼拜三"] = 3, ["wed"] = 3, ["wednesday"] = 3,
        ["周四"] = 4, ["星期四"] = 4, ["礼拜四"] = 4, ["thu"] = 4, ["thursday"] = 4,
        ["周五"] = 5, ["星期五"] = 5, ["礼拜五"] = 5, ["fri"] = 5, ["friday"] = 5,
        ["周六"] = 6, ["星期六"] = 6, ["礼拜六"] = 6, ["sat"] = 6, ["saturday"] = 6,
        ["周日"] = 7, ["星期日"] = 7, ["周天"] = 7, ["星期天"] = 7, ["礼拜日"] = 7, ["礼拜天"] = 7, ["sun"] = 7, ["sunday"] = 7,
        ["一"] = 1, ["二"] = 2, ["三"] = 3, ["四"] = 4,
        ["五"] = 5, ["六"] = 6, ["日"] = 7, ["天"] = 7,
    };

    /// <summary>解析整份 CSV / TSV 文本；空行忽略，首行表头自动识别列映射。</summary>
    public static List<ScheduleImportRow> Parse(
        string text, int term, IReadOnlyList<PeriodSlot> periods)
    {
        var rows = new List<ScheduleImportRow>();
        if (string.IsNullOrWhiteSpace(text)) return rows;

        // 剥离可能残留的 UTF-8 BOM
        text = text.TrimStart('\uFEFF');

        var lines = SplitCsvLines(text);
        if (lines.Count == 0) return rows;

        ColumnMap map;
        var startIndex = 0;
        var hasHeader = LooksLikeHeader(lines[0]);
        if (hasHeader)
        {
            var headerCells = SplitRow(lines[0]);
            map = TryBuildHeaderMap(headerCells) ?? ColumnMap.DefaultFixed();
            startIndex = 1;
        }
        else
        {
            map = ColumnMap.DefaultFixed();
        }

        for (var i = startIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            var rowNumber = i + 1;

            var cells = SplitRow(line);
            var raw = line.Length > 120 ? line[..120] + "…" : line;

            if (!hasHeader && cells.Count < 8)
            {
                rows.Add(new ScheduleImportRow(rowNumber, raw, null,
                    "列数不足（至少需要 课程名/教师/地点/星期/起始节/结束节/起始周/结束周，或提供标准表头）"));
                continue;
            }

            if (hasHeader && cells.Count < 4)
            {
                rows.Add(new ScheduleImportRow(rowNumber, raw, null, "列数不足"));
                continue;
            }

            var name = Cell(cells, map.Name);
            if (name.Length == 0)
            {
                rows.Add(new ScheduleImportRow(rowNumber, raw, null, "课程名为空"));
                continue;
            }

            var weekdayRaw = Cell(cells, map.Weekday);
            var weekday = ParseWeekday(weekdayRaw);
            if (weekday is null)
            {
                rows.Add(new ScheduleImportRow(rowNumber, raw, null, $"星期无法识别：{weekdayRaw}"));
                continue;
            }

            if (!TryParsePeriods(cells, map, out var startPeriod, out var endPeriod))
            {
                rows.Add(new ScheduleImportRow(rowNumber, raw, null, "节次无法识别"));
                continue;
            }

            var weekSpans = ParseWeekSpans(cells, map);
            if (weekSpans.Count == 0)
            {
                rows.Add(new ScheduleImportRow(rowNumber, raw, null, "周次无法识别"));
                continue;
            }

            var startRaw = Cell(cells, map.StartTime);
            var endRaw = Cell(cells, map.EndTime);

            string startTime;
            string endTime;
            if (startRaw.Length == 0 && endRaw.Length == 0)
            {
                // 时间留空 → 按节次时间表推导（周视图/提醒的同一份口径）。
                var fromPeriods = ResolveFromPeriods(periods, startPeriod, endPeriod);
                if (fromPeriods is null)
                {
                    rows.Add(new ScheduleImportRow(rowNumber, raw, null,
                        $"第 {startPeriod}-{endPeriod} 节不在节次时间表内，且没有填写时间"));
                    continue;
                }
                startTime = fromPeriods.Value.Start;
                endTime = fromPeriods.Value.End;
            }
            else
            {
                var normalizedStart = NormalizeTime(startRaw);
                var normalizedEnd = NormalizeTime(endRaw);
                if (normalizedStart is null || normalizedEnd is null)
                {
                    rows.Add(new ScheduleImportRow(rowNumber, raw, null,
                        "开始/结束时间格式无法识别（应为 HH:mm，且两列都要填）"));
                    continue;
                }
                startTime = normalizedStart;
                endTime = normalizedEnd;
            }

            var teacher = Cell(cells, map.Teacher);
            var location = Cell(cells, map.Location);
            var note = Cell(cells, map.Note);
            var creditRaw = Cell(cells, map.Credit);
            double? credit = double.TryParse(creditRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var cr) && cr > 0
                ? cr
                : null;

            foreach (var (startWeek, endWeek, parity) in weekSpans)
            {
                var item = new ScheduleItem
                {
                    Id = string.Empty,
                    Name = name,
                    Teacher = teacher,
                    Location = location,
                    Weekday = weekday.Value,
                    StartPeriod = startPeriod,
                    EndPeriod = endPeriod,
                    StartWeek = startWeek,
                    EndWeek = endWeek,
                    WeekParity = parity,
                    StartTime = startTime,
                    EndTime = endTime,
                    Term = term,
                    Note = string.IsNullOrWhiteSpace(note) ? null : note,
                    Credit = credit,
                };
                item.Id = ScheduleStore.StableIdOf(item);

                try
                {
                    ScheduleStore.ValidateOne(item);
                    rows.Add(new ScheduleImportRow(rowNumber, raw, item, null));
                }
                catch (ArgumentException ex)
                {
                    rows.Add(new ScheduleImportRow(rowNumber, raw, null, ex.Message));
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// 将课表导出为标准 CSV（兼容 WakeUp 前 7 列格式，并附带开始/结束时间以支持无损导回）。
    /// </summary>
    public static string ExportCsv(IReadOnlyList<ScheduleItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("课程名称,星期,开始节数,结束节数,老师,地点,周数,开始时间,结束时间");

        var ordered = items
            .OrderBy(i => i.Weekday)
            .ThenBy(i => i.StartPeriod)
            .ThenBy(i => i.StartWeek)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture);

        foreach (var item in ordered)
        {
            var weekExpr = FormatWeekExpr(item.StartWeek, item.EndWeek, item.WeekParity);
            sb.Append(EscapeCsv(item.Name)).Append(',')
              .Append(item.Weekday.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(item.StartPeriod.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(item.EndPeriod.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(EscapeCsv(item.Teacher)).Append(',')
              .Append(EscapeCsv(item.Location)).Append(',')
              .Append(EscapeCsv(weekExpr)).Append(',')
              .Append(EscapeCsv(item.StartTime)).Append(',')
              .AppendLine(EscapeCsv(item.EndTime));
        }

        return sb.ToString();
    }

    private static string FormatWeekExpr(int startWeek, int endWeek, WeekParity parity)
    {
        var core = startWeek == endWeek ? $"{startWeek}" : $"{startWeek}-{endWeek}";
        return parity switch
        {
            WeekParity.Odd => $"{core}单",
            WeekParity.Even => $"{core}双",
            _ => core,
        };
    }

    private static string EscapeCsv(string? value)
    {
        var text = (value ?? string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        if (text.Contains(',') || text.Contains('"') || text.Contains('\t'))
            return $"\"{text.Replace("\"", "\"\"")}\"";
        return text;
    }

    private static ColumnMap? TryBuildHeaderMap(List<string> headers)
    {
        var map = new ColumnMap();
        for (var i = 0; i < headers.Count; i++)
        {
            var h = headers[i].Trim().TrimStart('\uFEFF').ToLowerInvariant()
                .Replace(" ", string.Empty)
                .Replace("_", string.Empty)
                .Replace("-", string.Empty);

            if (map.Name < 0 && (h.Contains("课程") || h is "科目" or "name" or "course" or "coursename" or "title"))
                map.Name = i;
            else if (map.Teacher < 0 && (h.Contains("教师") || h.Contains("老师") || h is "teacher" or "instructor"))
                map.Teacher = i;
            else if (map.Location < 0 && (h.Contains("地点") || h.Contains("教室") || h.Contains("课室") || h is "location" or "room" or "classroom" or "place"))
                map.Location = i;
            else if (map.Weekday < 0 && (h.Contains("星期") || h.Contains("周几") || h is "weekday" or "day" or "dayofweek"))
                map.Weekday = i;
            else if (map.StartPeriod < 0 && ((h.Contains("起") || h.Contains("开始") || h.Contains("start")) && h.Contains("节") || h is "startperiod" or "startnode" or "stepstart"))
                map.StartPeriod = i;
            else if (map.EndPeriod < 0 && ((h.Contains("结") || h.Contains("止") || h.Contains("end")) && h.Contains("节") || h is "endperiod" or "endnode" or "stepend"))
                map.EndPeriod = i;
            else if (map.PeriodRange < 0 && (h is "节次" or "节数" or "上课节次" or "period" or "periods" or "node"))
                map.PeriodRange = i;
            else if (map.StartWeek < 0 && ((h.Contains("起") || h.Contains("开始") || h.Contains("start")) && h.Contains("周") || h is "startweek"))
                map.StartWeek = i;
            else if (map.EndWeek < 0 && ((h.Contains("结") || h.Contains("止") || h.Contains("end")) && h.Contains("周") || h is "endweek"))
                map.EndWeek = i;
            else if (map.Parity < 0 && (h.Contains("单双") || h.Contains("周类型") || h is "parity" or "weektype"))
                map.Parity = i;
            else if (map.WeekExpr < 0 && (h.Contains("周数") || h.Contains("周次") || h is "周" or "weeks" or "week"))
                map.WeekExpr = i;
            else if (map.StartTime < 0 && ((h.Contains("起") || h.Contains("开始") || h.Contains("start")) && h.Contains("时间") || h is "starttime"))
                map.StartTime = i;
            else if (map.EndTime < 0 && ((h.Contains("结") || h.Contains("止") || h.Contains("end")) && h.Contains("时间") || h is "endtime"))
                map.EndTime = i;
            else if (map.Note < 0 && (h.Contains("备注") || h is "note" or "remark"))
                map.Note = i;
            else if (map.Credit < 0 && (h.Contains("学分") || h is "credit" or "credits"))
                map.Credit = i;
        }

        var hasPeriods = (map.StartPeriod >= 0 && map.EndPeriod >= 0) || map.PeriodRange >= 0;
        var hasWeeks = (map.StartWeek >= 0 && map.EndWeek >= 0) || map.WeekExpr >= 0;
        return map.Name >= 0 && map.Weekday >= 0 && hasPeriods && hasWeeks ? map : null;
    }

    private static string Cell(List<string> cells, int index) =>
        index >= 0 && index < cells.Count ? cells[index].Trim() : string.Empty;

    private static bool TryParsePeriods(List<string> cells, ColumnMap map, out int startPeriod, out int endPeriod)
    {
        startPeriod = 0;
        endPeriod = 0;

        if (map.StartPeriod >= 0 && map.EndPeriod >= 0)
        {
            var s = ExtractFirstInt(Cell(cells, map.StartPeriod));
            var e = ExtractFirstInt(Cell(cells, map.EndPeriod));
            if (s is { } sv && e is { } ev)
            {
                startPeriod = sv;
                endPeriod = ev;
                return true;
            }
        }

        if (map.PeriodRange >= 0)
        {
            var raw = Cell(cells, map.PeriodRange);
            var nums = DigitsRegex().Matches(raw)
                .Select(m => int.TryParse(m.Value, out var v) ? v : -1)
                .Where(v => v > 0)
                .ToList();
            if (nums.Count >= 2)
            {
                startPeriod = nums[0];
                endPeriod = nums[^1];
                return true;
            }
            if (nums.Count == 1)
            {
                startPeriod = nums[0];
                endPeriod = nums[0];
                return true;
            }
        }

        return false;
    }

    private static List<(int StartWeek, int EndWeek, WeekParity Parity)> ParseWeekSpans(
        List<string> cells, ColumnMap map)
    {
        var result = new List<(int, int, WeekParity)>();
        var explicitParity = map.Parity >= 0 ? ParseParity(Cell(cells, map.Parity)) : (WeekParity?)null;

        if (map.StartWeek >= 0 && map.EndWeek >= 0)
        {
            var s = ExtractFirstInt(Cell(cells, map.StartWeek));
            var e = ExtractFirstInt(Cell(cells, map.EndWeek));
            if (s is { } sv && e is { } ev)
            {
                result.Add((sv, ev, explicitParity ?? WeekParity.Every));
                return result;
            }
        }

        if (map.WeekExpr < 0) return result;
        var raw = Cell(cells, map.WeekExpr);
        if (raw.Length == 0) return result;

        // 支持顿号、逗号、分号分隔的多段周次，如「1-8、10-16单」「1-16 单」「1-16周(双)」「1,3,5,7」
        // 不按空格直接切分，避免把「1-16 单」「1 - 16周」拆散；末尾共享单双周自动向前面未指定单双周的段落传播。
        var normalizedRaw = Regex.Replace(raw.Trim(), @"\s*([-~—–至])\s*", "$1");
        var segments = normalizedRaw.Split(['、', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries);
        var parsedEntries = new List<(int Start, int End, WeekParity? Parity)>();
        foreach (var seg in segments)
        {
            var token = seg.Trim();
            if (token.Length == 0) continue;

            WeekParity? segParity = token.Contains('单') || token.Contains("odd", StringComparison.OrdinalIgnoreCase)
                ? WeekParity.Odd
                : token.Contains('双') || token.Contains("even", StringComparison.OrdinalIgnoreCase)
                    ? WeekParity.Even
                    : null;

            var rangeMatch = WeekRangeRegex().Match(token);
            if (rangeMatch.Success
                && int.TryParse(rangeMatch.Groups[1].Value, out var sw)
                && int.TryParse(rangeMatch.Groups[2].Value, out var ew))
            {
                parsedEntries.Add((sw, ew, segParity));
                continue;
            }

            if (ExtractFirstInt(token) is { } single)
            {
                parsedEntries.Add((single, single, segParity));
            }
        }

        // 若仅有单段写有空格（如「1-16 单」「1 - 16周」），归一化连字符两侧空格但不按空格拆段；
        // 按 WakeUp CSV 规范，多段以顿号/逗号/分号分隔时每段独立判定单双周（如「1-8、10-16单」→ 1-8每周 + 10-16单周）。
        foreach (var (sw, ew, segParity) in parsedEntries)
        {
            var finalParity = segParity ?? explicitParity ?? WeekParity.Every;
            result.Add((sw, ew, finalParity));
        }

        return result;
    }

    private static int? ExtractFirstInt(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var direct))
            return direct;
        var m = DigitsRegex().Match(raw);
        return m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>按 RFC 4180 拆分 CSV 行（允许双引号包裹字段内嵌换行符）。</summary>
    private static List<string> SplitCsvLines(string text)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
            }
            else if (!inQuotes && (ch == '\n' || ch == '\r'))
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                var line = current.ToString();
                if (line.Trim().Length > 0) lines.Add(line);
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            var tail = current.ToString();
            if (tail.Trim().Length > 0) lines.Add(tail);
        }

        return lines;
    }

    private static bool LooksLikeHeader(string line)
    {
        var hasCourse = line.Contains("课程", StringComparison.Ordinal)
                        || line.Contains("course", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("name", StringComparison.OrdinalIgnoreCase);
        var hasDay = line.Contains("星期", StringComparison.Ordinal)
                     || line.Contains("周几", StringComparison.Ordinal)
                     || line.Contains("周", StringComparison.Ordinal)
                     || line.Contains("weekday", StringComparison.OrdinalIgnoreCase);
        var hasPeriod = line.Contains("节", StringComparison.Ordinal)
                        || line.Contains("period", StringComparison.OrdinalIgnoreCase);
        return hasCourse && hasDay && hasPeriod;
    }

    private static int? ParseWeekday(string raw)
    {
        var text = raw.Trim();
        if (int.TryParse(text, out var n) && n is >= 1 and <= 7) return n;
        return WeekdayNames.TryGetValue(text, out var value) ? value : null;
    }

    private static WeekParity ParseParity(string raw)
    {
        var text = raw.Trim();
        if (text.Contains('单') || text.Equals("odd", StringComparison.OrdinalIgnoreCase) || text == "1")
            return WeekParity.Odd;
        if (text.Contains('双') || text.Equals("even", StringComparison.OrdinalIgnoreCase) || text == "2")
            return WeekParity.Even;
        return WeekParity.Every;
    }

    private static (string Start, string End)? ResolveFromPeriods(
        IReadOnlyList<PeriodSlot> periods, int startPeriod, int endPeriod)
    {
        var start = Timetable.ResolvePeriodTime(periods, startPeriod);
        var end = Timetable.ResolvePeriodTime(periods, endPeriod);
        if (start is null || end is null || startPeriod > endPeriod) return null;
        return (start.Value.StartTime, end.Value.EndTime);
    }

    /// <summary>拆分一行：支持制表符与逗号，字段可用双引号包裹（内部双引号写成两个；仅按引号外的制表符识别 TSV）。</summary>
    internal static List<string> SplitRow(string line)
    {
        var hasUnquotedTab = false;
        var scanInQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (scanInQuotes && i + 1 < line.Length && line[i + 1] == '"') { i++; continue; }
                scanInQuotes = !scanInQuotes;
            }
            else if (!scanInQuotes && ch == '\t')
            {
                hasUnquotedTab = true;
                break;
            }
        }

        var delimiter = hasUnquotedTab ? '\t' : ',';
        var cells = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else inQuotes = false;
                }
                else current.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == delimiter)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(ch);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    /// <summary>把时间列规范化成 <c>HH:mm</c>（允许 <c>8:00</c>）；非法返回 null。</summary>
    internal static string? NormalizeTime(string raw)
    {
        var text = raw.Trim().Replace('：', ':');
        if (text.Length == 0) return null;
        var parts = text.Split(':');
        if (parts.Length != 2) return null;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m))
            return null;
        if (h is < 0 or > 23 || m is < 0 or > 59) return null;
        return $"{h:00}:{m:00}";
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"(\d+)\s*[-~～至到]\s*(\d+)")]
    private static partial Regex WeekRangeRegex();
}
