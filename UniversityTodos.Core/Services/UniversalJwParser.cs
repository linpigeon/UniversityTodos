using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>识别出的高校教务系统或外部适配脚本类型。</summary>
public enum JwSystemKind
{
    Unknown = 0,
    Zhengfang = 1,
    Qiangzhi = 2,
    ShuweiEams = 3,
    Urp = 4,
    Kingosoft = 5,
    JinzhiEhall = 6,
    AdapterScriptJson = 7,
    Ntss = 8,
}

/// <summary>通用教务/脚本解析统一结果。</summary>
public sealed record UniversalJwParseResult(
    JwSystemKind DetectedSystem,
    string SystemLabel,
    List<ScheduleItem> Items,
    List<PeriodSlot> InferredPeriods,
    string? InferredTermStartDate,
    int? InferredTotalWeeks,
    List<string> Warnings);

/// <summary>
/// 全国高校通用教务课表解析器（支持六大主流教务自动识别 + 拾光/小爱标准 JS 适配脚本 JSON）：
/// <list type="number">
///   <item><b>正方教务</b>（新/旧正方 <c>kbList</c> JSON + HTML 网格/列表）；</item>
///   <item><b>强智教务</b>（<c>/jsxsd/xskb/</c>、<c>kbcontent</c> HTML）；</item>
///   <item><b>树维 / EAMS 教务</b>（<c>TaskActivity(...)</c> JS 脚本块 + 表格兜底）；</item>
///   <item><b>新/旧 URP 教务</b>（<c>thisSemesterCurriculum</c> JSON）；</item>
///   <item><b>青果 / Kingosoft 教务</b>（<c>ZNPK</c> 表格解析）；</item>
///   <item><b>金智 / ehall / WeCampus</b>（<c>wdkb</c> / <c>xskcb.rows</c> JSON）；</item>
///   <item><b>外部 JS 适配脚本标准输出</b>（兼容小爱课程表 <c>AISchedule</c> 与拾光 <c>shiguang_warehouse</c> JSON）。</item>
/// </list>
/// </summary>
public static class UniversalJwParser
{
    public static string GetSystemLabel(JwSystemKind kind) => kind switch
    {
        JwSystemKind.Zhengfang => "正方教务",
        JwSystemKind.Qiangzhi => "强智教务",
        JwSystemKind.ShuweiEams => "树维 / EAMS 教务",
        JwSystemKind.Urp => "URP 教务",
        JwSystemKind.Kingosoft => "青果教务",
        JwSystemKind.JinzhiEhall => "金智 / ehall 教务",
        JwSystemKind.AdapterScriptJson => "通用 JS 适配脚本",
        JwSystemKind.Ntss => "乘方新教务（NTSS）",
        _ => "通用教务表格",
    };

    /// <summary>根据页面 URL 与抓取到的原始内容（HTML 或 JSON）自动识别教务类型。</summary>
    public static JwSystemKind DetectSystem(string? pageUrl, string? payload)
    {
        var url = (pageUrl ?? string.Empty).Trim();
        var text = (payload ?? string.Empty).Trim();
        if (text.Length == 0) return JwSystemKind.Unknown;

        // 1. JSON 优先识别
        if (text.StartsWith('{') || text.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array && LooksLikeAdapterCourseArray(root))
                    return JwSystemKind.AdapterScriptJson;

                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("courses", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                        return JwSystemKind.AdapterScriptJson;
                    if (root.TryGetProperty("kbList", out _))
                        return JwSystemKind.Zhengfang;
                    if (root.TryGetProperty("dateList", out _) || root.TryGetProperty("xkxx", out _))
                        return JwSystemKind.Urp;
                    if (TryFindJinzhiRows(root, out _))
                        return JwSystemKind.JinzhiEhall;
                    if (TryFindNtssDataArray(root, out _))
                        return JwSystemKind.Ntss;
                }
            }
            catch (JsonException)
            {
                // 非纯 JSON，继续按 HTML / 脚本特征识别
            }
        }

        // 2. 乘方新教务（NTSS / ENTSS）：FullCalendar lay-tips + kb-tips 或 /new/student/xsgrkb/
        if (url.Contains("/new/student/xsgrkb/", StringComparison.OrdinalIgnoreCase)
            || text.Contains("/new/student/xsgrkb/getCalendarWeekDatas", StringComparison.OrdinalIgnoreCase)
            || text.Contains("kb-tips", StringComparison.OrdinalIgnoreCase))
            return JwSystemKind.Ntss;

        // 3. 树维 / EAMS：标志性的 TaskActivity(...) 初始化脚本
        if (text.Contains("new TaskActivity(", StringComparison.Ordinal)
            || url.Contains("courseTableForStd", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/eams/", StringComparison.OrdinalIgnoreCase))
            return JwSystemKind.ShuweiEams;

        // 3. 强智教务：/jsxsd/ 路径或 kbcontent 单元
        if (url.Contains("/jsxsd/", StringComparison.OrdinalIgnoreCase)
            || text.Contains("class=\"kbcontent\"", StringComparison.OrdinalIgnoreCase)
            || text.Contains("class='kbcontent'", StringComparison.OrdinalIgnoreCase)
            || text.Contains("湖南强智", StringComparison.Ordinal))
            return JwSystemKind.Qiangzhi;

        // 4. 青果教务：ZNPK / kingosoft
        if (url.Contains("ZNPK", StringComparison.OrdinalIgnoreCase)
            || text.Contains("kingosoft", StringComparison.OrdinalIgnoreCase)
            || text.Contains("青果软件", StringComparison.Ordinal))
            return JwSystemKind.Kingosoft;

        // 5. 正方教务
        if (url.Contains("jwglxt", StringComparison.OrdinalIgnoreCase)
            || url.Contains("xskbcx", StringComparison.OrdinalIgnoreCase)
            || text.Contains("正方软件", StringComparison.Ordinal)
            || text.Contains("kbgrid_table", StringComparison.OrdinalIgnoreCase))
            return JwSystemKind.Zhengfang;

        return JwSystemKind.Unknown;
    }

    /// <summary>统一入口：自动识别教务类型并解析课表；若专有解析无结果自动回落通用表格启发式解析。</summary>
    public static UniversalJwParseResult ParseAuto(
        string? pageUrl,
        string payload,
        int term,
        IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var kind = DetectSystem(pageUrl, payload);

        var result = kind switch
        {
            JwSystemKind.AdapterScriptJson => ParseAdapterScriptJson(payload, term, effectivePeriods),
            JwSystemKind.Urp => ParseUrpJson(payload, term, effectivePeriods),
            JwSystemKind.JinzhiEhall => ParseJinzhiJson(payload, term, effectivePeriods),
            JwSystemKind.ShuweiEams => ParseShuweiEamsHtml(payload, term, effectivePeriods),
            JwSystemKind.Qiangzhi => ParseQiangzhiHtml(payload, term, effectivePeriods),
            JwSystemKind.Kingosoft => ParseKingosoftHtml(payload, term, effectivePeriods),
            JwSystemKind.Ntss => ParseNtssPayload(payload, term, effectivePeriods),
            JwSystemKind.Zhengfang => WrapZhengfang(
                ZhengfangParser.ParseSnapshot(payload, term, effectivePeriods),
                JwSystemKind.Zhengfang),
            _ => WrapZhengfang(ZhengfangParser.ParseSnapshot(payload, term, effectivePeriods), JwSystemKind.Unknown),
        };

        // 专有解析失败或为空时，用通用 HTML 网格/列表解析器做一次兜底（除纯 JSON 适配器外）
        if (result.Items.Count == 0 && kind is not (JwSystemKind.AdapterScriptJson or JwSystemKind.Unknown)
            && !payload.TrimStart().StartsWith('{') && !payload.TrimStart().StartsWith('['))
        {
            var fallback = ZhengfangParser.ParseSnapshot(payload, term, effectivePeriods);
            if (fallback.Items.Count > 0)
                return WrapZhengfang(fallback, kind);
        }

        return result;
    }

    // ---------------- 1. 强智教务（/jsxsd/xskb/ HTML） ----------------

    public static UniversalJwParseResult ParseQiangzhiHtml(
        string html, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
            return new UniversalJwParseResult(JwSystemKind.Qiangzhi, GetSystemLabel(JwSystemKind.Qiangzhi), items, [], null, null, ["HTML 内容为空"]);

        // 优先用栈式平衡匹配定位课表主表格 kbtable（避免格内嵌套 table 提前截断）；找不到则扫描整页 tr
        var scope = ExtractBalancedTableById(html, "kbtable") ?? html;

        var rows = Regex.Matches(scope, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        var slotRowIndex = 0;

        foreach (Match rowMatch in rows)
        {
            var rowHtml = rowMatch.Groups[1].Value;
            var cells = Regex.Matches(rowHtml, @"<t[dh]\b[^>]*>([\s\S]*?)</t[dh]>", RegexOptions.IgnoreCase);
            if (cells.Count < 2) continue;

            var firstCellText = StripHtml(cells[0].Groups[1].Value);
            // 跳过表头行（星期一..星期日）与备注行
            if (firstCellText.Contains("星期", StringComparison.Ordinal)
                || firstCellText.Contains("备注", StringComparison.Ordinal)
                || (cells.Count >= 2 && StripHtml(cells[1].Groups[1].Value).Contains("星期一", StringComparison.Ordinal)))
                continue;

            var defaultPeriods = ExtractPeriodRangeFromRowHeader(firstCellText, ++slotRowIndex);

            // cells[1..7] 对应周一..周日
            for (var col = 1; col < cells.Count && col <= 7; col++)
            {
                var tdHtml = cells[col].Groups[1].Value;
                // 强智每个格子通常同时放精简版 kbcontent1 和完整版 kbcontent，优先取完整版
                var contentMatch = Regex.Match(tdHtml, @"<div\b[^>]*class=[""'][^""']*\bkbcontent\b[^""']*[""'][^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
                var blockHtml = contentMatch.Success ? contentMatch.Groups[1].Value : tdHtml;
                if (string.IsNullOrWhiteSpace(StripHtml(blockHtml))) continue;

                // 同格多门课常用 ----- 分隔
                var parts = Regex.Split(blockHtml, @"-{4,}");
                foreach (var part in parts)
                {
                    if (string.IsNullOrWhiteSpace(StripHtml(part))) continue;
                    ParseQiangzhiCourseBlock(part, col, defaultPeriods, term, effectivePeriods, items, warnings);
                }
            }
        }

        return new UniversalJwParseResult(
            JwSystemKind.Qiangzhi, GetSystemLabel(JwSystemKind.Qiangzhi), items, [], null, null, warnings);
    }

    private static string? ExtractBalancedTableById(string html, string id)
    {
        var openMatch = Regex.Match(
            html,
            $@"<table\b[^>]*\bid\s*=\s*[""']{Regex.Escape(id)}[""'][^>]*>",
            RegexOptions.IgnoreCase);
        if (!openMatch.Success) return null;

        var contentStart = openMatch.Index + openMatch.Length;
        var depth = 1;
        foreach (Match m in Regex.Matches(html[contentStart..], @"</?table\b[^>]*>", RegexOptions.IgnoreCase))
        {
            if (m.Value.StartsWith("</", StringComparison.Ordinal))
            {
                depth--;
                if (depth == 0)
                    return html.Substring(contentStart, m.Index);
            }
            else
            {
                depth++;
            }
        }
        return null;
    }

    private static void ParseQiangzhiCourseBlock(
        string blockHtml,
        int weekday,
        (int Start, int End) defaultPeriods,
        int term,
        IReadOnlyList<PeriodSlot> periods,
        List<ScheduleItem> items,
        List<string> warnings)
    {
        var teacher = MatchFontTitle(blockHtml, "老师", "教师");
        var weekSectionRaw = MatchFontTitle(blockHtml, "周次(节次)", "周次");
        var room = MatchFontTitle(blockHtml, "教室", "地点");

        // 课程名通常位于块首（第一个 <br> 或 <font> 之前）
        var cleanedLines = Regex.Split(blockHtml, @"<br\s*/?>", RegexOptions.IgnoreCase)
            .Select(StripHtml)
            .Where(s => s.Length > 0)
            .ToList();
        if (cleanedLines.Count == 0) return;
        var name = cleanedLines[0];
        if (name.Length == 0 || name == "&nbsp;") return;

        // 没找到 <font title=...> 时从文本行启发式补齐
        if (string.IsNullOrWhiteSpace(weekSectionRaw))
            weekSectionRaw = cleanedLines.FirstOrDefault(l => l.Contains('周') || Regex.IsMatch(l, @"\d+-\d+"));

        var (startPeriod, endPeriod) = defaultPeriods;
        if (!string.IsNullOrWhiteSpace(weekSectionRaw))
        {
            // 直接提取强智方括号节次（如 1-22(周)[01-04节]、17(周)[05节]、2,4,6(周)[03-04节]），不再被周次数字上限误拦。
            var bracketSec = Regex.Match(weekSectionRaw, @"\[(\d{1,2})(?:\s*[-~—至]\s*(\d{1,2}))?\s*节?\]");
            if (bracketSec.Success && int.TryParse(bracketSec.Groups[1].Value, out var bsp))
            {
                var bep = bracketSec.Groups[2].Success && int.TryParse(bracketSec.Groups[2].Value, out var b2) ? b2 : bsp;
                if (bsp >= 1 && bep >= bsp && bep <= Timetable.MaxPeriod)
                    (startPeriod, endPeriod) = (bsp, bep);
            }
        }

        // 从周次部分剥离 [01-02节] 后交给 ZhengfangParser.ParseWeekRange
        var weekOnly = Regex.Replace(weekSectionRaw ?? "1-16周", @"\[[^\]]*\]", string.Empty)
            .Replace("(周)", "周", StringComparison.Ordinal)
            .Replace("（周）", "周", StringComparison.Ordinal)
            .Replace("(单周)", "周(单)", StringComparison.Ordinal)
            .Replace("(双周)", "周(双)", StringComparison.Ordinal)
            .Trim();
        var weekSegments = ParseWeekTuples(weekOnly);
        if (weekSegments.Count == 0)
        {
            warnings.Add($"强智课表未能识别「{name}」周次（{weekSectionRaw}），已按 1-16 周兜底");
            weekSegments = [(1, 16, WeekParity.Every)];
        }

        var startTime = Timetable.ResolvePeriodTime(periods, startPeriod)?.StartTime ?? "08:00";
        var endTime = Timetable.ResolvePeriodTime(periods, endPeriod)?.EndTime ?? "09:40";

        foreach (var (sw, ew, parity) in weekSegments)
        {
            var item = new ScheduleItem
            {
                Name = name,
                Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
                Location = string.IsNullOrWhiteSpace(room) ? null : room,
                Weekday = weekday,
                StartPeriod = startPeriod,
                EndPeriod = endPeriod,
                StartWeek = sw,
                EndWeek = ew,
                WeekParity = parity,
                StartTime = startTime,
                EndTime = endTime,
                Term = term,
            };
            item.Id = ScheduleStore.StableIdOf(item);
            // 强智课表（如汕大等校）中跨多个大节的课程（如 [01-04节]）会在每个相交大节行重复出现，按稳定 Id 去重。
            if (!items.Any(existing => string.Equals(existing.Id, item.Id, StringComparison.Ordinal)))
                items.Add(item);
        }
    }

    // ---------------- 2. 树维 / EAMS 教务（TaskActivity JS 块） ----------------

    public static UniversalJwParseResult ParseShuweiEamsHtml(
        string html, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
            return new UniversalJwParseResult(JwSystemKind.ShuweiEams, GetSystemLabel(JwSystemKind.ShuweiEams), items, [], null, null, ["HTML 内容为空"]);

        // 匹配每个 activity = new TaskActivity("tid","tName","cid","cName","rid","rName","validWeeks",...) 块及后续 index = d*unitCount+u
        var actRegex = new Regex(
            @"new\s+TaskActivity\s*\(\s*""([^""]*)""\s*,\s*""([^""]*)""\s*,\s*""([^""]*)""\s*,\s*""([^""]*)""\s*,\s*""([^""]*)""\s*,\s*""([^""]*)""\s*,\s*""([01]+)""",
            RegexOptions.Compiled);
        var idxRegex = new Regex(
            @"index\s*=\s*(\d+)\s*\*\s*unitCount\s*\+\s*(\d+)",
            RegexOptions.Compiled);

        var matches = actRegex.Matches(html);
        var rawSlots = new List<(string Name, string? Teacher, string? Room, string Mask, int Weekday, int Period)>();

        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var nextStart = i + 1 < matches.Count ? matches[i + 1].Index : html.Length;
            var segment = html[m.Index..nextStart];

            var teacher = WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
            var rawName = WebUtility.HtmlDecode(m.Groups[4].Value).Trim();
            // 树维课程名常带 (课程号) 尾巴，温和去掉末尾纯编号括号
            var name = Regex.Replace(rawName, @"\([A-Za-z0-9._-]{4,}\)$", string.Empty).Trim();
            if (name.Length == 0) name = rawName;
            var room = WebUtility.HtmlDecode(m.Groups[6].Value).Trim();
            var mask = m.Groups[7].Value;

            foreach (Match idxM in idxRegex.Matches(segment))
            {
                if (!int.TryParse(idxM.Groups[1].Value, out var d0)
                    || !int.TryParse(idxM.Groups[2].Value, out var u0))
                    continue;
                var weekday = d0 + 1;
                var period = u0 + 1;
                if (weekday < 1 || weekday > 7 || period < 1 || period > Timetable.MaxPeriod) continue;
                rawSlots.Add((name, string.IsNullOrWhiteSpace(teacher) ? null : teacher, string.IsNullOrWhiteSpace(room) ? null : room, mask, weekday, period));
            }
        }

        // 合并同一门课在同一天、同周次掩码的连续节次
        foreach (var grp in rawSlots.GroupBy(s => (s.Name, Teacher: s.Teacher ?? "", Room: s.Room ?? "", s.Mask, s.Weekday)))
        {
            var weeks = ParseBitMaskWeeks(grp.Key.Mask, oneBasedOffset: true);
            if (weeks.Count == 0) continue;
            var weekSegments = Timetable.CompressWeeksToSegments(weeks);
            var sortedPeriods = grp.Select(x => x.Period).Distinct().OrderBy(p => p).ToList();

            foreach (var (sp, ep) in CompressConsecutiveInts(sortedPeriods))
            {
                var startTime = Timetable.ResolvePeriodTime(effectivePeriods, sp)?.StartTime ?? "08:00";
                var endTime = Timetable.ResolvePeriodTime(effectivePeriods, ep)?.EndTime ?? "09:40";
                foreach (var (sw, ew, parity) in weekSegments)
                {
                    var item = new ScheduleItem
                    {
                        Name = grp.Key.Name,
                        Teacher = string.IsNullOrWhiteSpace(grp.Key.Teacher) ? null : grp.Key.Teacher,
                        Location = string.IsNullOrWhiteSpace(grp.Key.Room) ? null : grp.Key.Room,
                        Weekday = grp.Key.Weekday,
                        StartPeriod = sp,
                        EndPeriod = ep,
                        StartWeek = sw,
                        EndWeek = ew,
                        WeekParity = parity,
                        StartTime = startTime,
                        EndTime = endTime,
                        Term = term,
                    };
                    item.Id = ScheduleStore.StableIdOf(item);
                    items.Add(item);
                }
            }
        }

        return new UniversalJwParseResult(
            JwSystemKind.ShuweiEams, GetSystemLabel(JwSystemKind.ShuweiEams), items, [], null, null, warnings);
    }

    // ---------------- 3. 新/旧 URP 教务（thisSemesterCurriculum JSON） ----------------

    public static UniversalJwParseResult ParseUrpJson(
        string json, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var warnings = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var courseElements = new List<JsonElement>();
            if (doc.RootElement.TryGetProperty("dateList", out var dateList) && dateList.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in dateList.EnumerateArray())
                {
                    if (d.TryGetProperty("selectCourseList", out var scl) && scl.ValueKind == JsonValueKind.Array)
                        foreach (var c in scl.EnumerateArray()) courseElements.Add(c);
                }
            }
            if (doc.RootElement.TryGetProperty("xkxx", out var xkxx) && xkxx.ValueKind == JsonValueKind.Array)
            {
                foreach (var obj in xkxx.EnumerateArray())
                {
                    if (obj.ValueKind != JsonValueKind.Object) continue;
                    foreach (var prop in obj.EnumerateObject()) courseElements.Add(prop.Value);
                }
            }

            foreach (var c in courseElements)
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                var name = (ReadString(c, "courseName") ?? ReadString(c, "kcm"))?.Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var teacher = (ReadString(c, "attendClassTeacher") ?? ReadString(c, "teacherName"))?.Trim().Trim('*');
                var credit = ReadDouble(c, "unit");

                if (!c.TryGetProperty("timeAndPlaceList", out var tpl) || tpl.ValueKind != JsonValueKind.Array) continue;
                foreach (var slot in tpl.EnumerateArray())
                {
                    var day = ReadInt(slot, "classDay") ?? 0;
                    var sp = ReadInt(slot, "classSessions") ?? 0;
                    var step = ReadInt(slot, "continuingSession") ?? 1;
                    var ep = sp + Math.Max(1, step) - 1;
                    if (day < 1 || day > 7 || sp < 1 || ep > Timetable.MaxPeriod) continue;

                    var building = ReadString(slot, "teachingBuildingName")?.Trim();
                    var classroom = ReadString(slot, "classroomName")?.Trim();
                    var location = string.Join(" ", new[] { building, classroom }.Where(s => !string.IsNullOrWhiteSpace(s)));

                    var mask = ReadString(slot, "classWeek");
                    var weekDesc = ReadString(slot, "weekDescription");
                    var weekSegments = !string.IsNullOrWhiteSpace(mask) && mask.All(ch => ch is '0' or '1')
                        ? Timetable.CompressWeeksToSegments(ParseBitMaskWeeks(mask, oneBasedOffset: false))
                        : ParseWeekTuples(weekDesc ?? "1-16周");
                    if (weekSegments.Count == 0) weekSegments = [(1, 16, WeekParity.Every)];

                    var startTime = Timetable.ResolvePeriodTime(effectivePeriods, sp)?.StartTime ?? "08:00";
                    var endTime = Timetable.ResolvePeriodTime(effectivePeriods, ep)?.EndTime ?? "09:40";

                    foreach (var (sw, ew, parity) in weekSegments)
                    {
                        var item = new ScheduleItem
                        {
                            Name = name,
                            Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
                            Location = string.IsNullOrWhiteSpace(location) ? null : location,
                            Weekday = day,
                            StartPeriod = sp,
                            EndPeriod = ep,
                            StartWeek = sw,
                            EndWeek = ew,
                            WeekParity = parity,
                            StartTime = startTime,
                            EndTime = endTime,
                            Term = term,
                            Credit = credit is > 0 ? credit : null,
                        };
                        item.Id = ScheduleStore.StableIdOf(item);
                        items.Add(item);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            warnings.Add($"URP JSON 解析失败：{ex.Message}");
        }

        return new UniversalJwParseResult(
            JwSystemKind.Urp, GetSystemLabel(JwSystemKind.Urp), items, [], null, null, warnings);
    }

    // ---------------- 4. 金智 / ehall / WeCampus（xskcb.rows JSON） ----------------

    public static UniversalJwParseResult ParseJinzhiJson(
        string json, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var warnings = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!TryFindJinzhiRows(doc.RootElement, out var rows))
                return new UniversalJwParseResult(JwSystemKind.JinzhiEhall, GetSystemLabel(JwSystemKind.JinzhiEhall), items, [], null, null, ["未找到金智课表 rows 数组"]);

            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var name = (ReadString(row, "KCM") ?? ReadString(row, "kcm"))?.Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;

                var day = ReadInt(row, "SKXQ") ?? ReadInt(row, "skxq") ?? 0;
                var sp = ReadInt(row, "KSJC") ?? ReadInt(row, "ksjc") ?? 0;
                var ep = ReadInt(row, "JSJC") ?? ReadInt(row, "jsjc") ?? sp;
                if (day < 1 || day > 7 || sp < 1 || ep < sp || ep > Timetable.MaxPeriod) continue;

                var teacher = (ReadString(row, "SKJS") ?? ReadString(row, "skjs"))?.Trim();
                var room = (ReadString(row, "JASMC") ?? ReadString(row, "jasmc") ?? ReadString(row, "SKDD"))?.Trim();
                var mask = ReadString(row, "SKZC") ?? ReadString(row, "skzc");
                var zcmc = ReadString(row, "ZCMC") ?? ReadString(row, "zcmc");

                var weekSegments = !string.IsNullOrWhiteSpace(mask) && mask.All(ch => ch is '0' or '1')
                    ? Timetable.CompressWeeksToSegments(ParseBitMaskWeeks(mask, oneBasedOffset: false))
                    : ParseWeekTuples(zcmc ?? "1-16周");
                if (weekSegments.Count == 0) weekSegments = [(1, 16, WeekParity.Every)];

                var startTime = Timetable.ResolvePeriodTime(effectivePeriods, sp)?.StartTime ?? "08:00";
                var endTime = Timetable.ResolvePeriodTime(effectivePeriods, ep)?.EndTime ?? "09:40";

                foreach (var (sw, ew, parity) in weekSegments)
                {
                    var item = new ScheduleItem
                    {
                        Name = name,
                        Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
                        Location = string.IsNullOrWhiteSpace(room) ? null : room,
                        Weekday = day,
                        StartPeriod = sp,
                        EndPeriod = ep,
                        StartWeek = sw,
                        EndWeek = ew,
                        WeekParity = parity,
                        StartTime = startTime,
                        EndTime = endTime,
                        Term = term,
                    };
                    item.Id = ScheduleStore.StableIdOf(item);
                    items.Add(item);
                }
            }
        }
        catch (JsonException ex)
        {
            warnings.Add($"金智课表 JSON 解析失败：{ex.Message}");
        }

        return new UniversalJwParseResult(
            JwSystemKind.JinzhiEhall, GetSystemLabel(JwSystemKind.JinzhiEhall), items, [], null, null, warnings);
    }

    // ---------------- 5. 青果 / Kingosoft（HTML 表格） ----------------

    public static UniversalJwParseResult ParseKingosoftHtml(
        string html, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        // 青果课表在单元格内通常为「课程名<br>教师 1-16[1-2节]<br>教室」，直接先走通用表格提取再兼容 [a-b节]
        var normalized = Regex.Replace(html, @"(\d+-\d+)\s*\[(\d+-\d+)节\]", "$1周 第$2节");
        var parsed = ZhengfangParser.ParseSnapshot(normalized, term, effectivePeriods);
        return WrapZhengfang(parsed, JwSystemKind.Kingosoft);
    }

    // ---------------- 5.5 乘方新教务（NTSS / ENTSS：FullCalendar lay-tips / JSON） ----------------

    /// <summary>解析乘方新教务（NTSS / ENTSS）课表（支持整学期 JSON 与 FullCalendar <c>lay-tips</c> HTML）。</summary>
    public static UniversalJwParseResult ParseNtssPayload(
        string payload, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var trimmed = (payload ?? string.Empty).Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return ParseNtssJson(trimmed, term, periods);
        return ParseNtssHtml(payload ?? string.Empty, term, periods);
    }

    /// <summary>解析乘方新教务 <c>getCalendarWeekDatas</c> 接口返回的 JSON。</summary>
    public static UniversalJwParseResult ParseNtssJson(
        string json, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var warnings = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!TryFindNtssDataArray(doc.RootElement, out var dataArr))
                return new UniversalJwParseResult(JwSystemKind.Ntss, GetSystemLabel(JwSystemKind.Ntss), items, [], null, null, ["未找到乘方教务 data 课表数组"]);

            foreach (var row in dataArr.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var name = CleanNtssCourseName(ReadString(row, "kcmc"), out _);
                if (string.IsNullOrWhiteSpace(name)) continue;

                var day = ReadInt(row, "xq") ?? ReadInt(row, "qsxq") ?? 0;
                var sp = ReadInt(row, "ps") ?? 0;
                var ep = ReadInt(row, "pe") ?? sp;
                if (day < 1 || day > 7 || sp < 1 || ep < sp || ep > Timetable.MaxPeriod) continue;

                var allWeeks = ParseNtssWeekNumbers(ReadString(row, "zc"));
                if (allWeeks.Count == 0) continue;

                var teacher = DedupeNtssTeachers(ReadString(row, "teaxms"), ReadString(row, "flfzmc"));
                var note = ReadString(row, "jxhjmc")?.Trim();
                if (note is "undefined" or "null") note = null;

                var fallbackRoom = ReadString(row, "jxcdmc")?.Trim() ?? string.Empty;
                if (fallbackRoom.Length == 0 && string.Equals(ReadString(row, "bapjxcd"), "1", StringComparison.Ordinal))
                    fallbackRoom = "不用场地";

                var multiRaw = ReadString(row, "jxcdmc2")?.Trim();
                var locGroups = ExpandNtssMultiLocationJson(fallbackRoom, multiRaw, allWeeks);

                var startTime = Timetable.ResolvePeriodTime(effectivePeriods, sp)?.StartTime
                    ?? NormalizeNtssClock(ReadString(row, "qssj"))
                    ?? "08:00";
                var endTime = Timetable.ResolvePeriodTime(effectivePeriods, ep)?.EndTime
                    ?? NormalizeNtssClock(ReadString(row, "jssj"))
                    ?? "09:40";

                foreach (var (room, roomWeeks) in locGroups)
                {
                    foreach (var (sw, ew, parity) in Timetable.CompressWeeksToSegments(roomWeeks))
                    {
                        AddNtssItemDedup(items, name, teacher, room, day, sp, ep, sw, ew, parity, startTime, endTime, term, note);
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            warnings.Add($"乘方教务 JSON 解析失败：{ex.Message}");
        }

        return new UniversalJwParseResult(
            JwSystemKind.Ntss, GetSystemLabel(JwSystemKind.Ntss), items, [], null, null, warnings);
    }

    /// <summary>
    /// 解析乘方新教务（NTSS / ENTSS）页面 HTML（支持多 iframe 深度抓包）：
    /// <list type="bullet">
    ///   <item>自动从 <c>var businessHours = $.parseJSON('...')</c> 提取真实节次作息（如 13 节）及 <c>&lt;select id="zc"&gt;</c> 总周数；</item>
    ///   <item>存在整学期 <c>week.page</c> 帧时，自动忽略首页 <c>/new/desktop</c> 月历预览帧，避免重复与残缺；</item>
    ///   <item>自动解析 <c>教学场地</c> 中的 <c>&lt;br&gt;</c> 分周多教室标注（如 <c>413S实验室 [14,16周]&lt;br&gt;417S实验室 [12,15周]</c>）。</item>
    /// </list>
    /// </summary>
    public static UniversalJwParseResult ParseNtssHtml(
        string html, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
            return new UniversalJwParseResult(JwSystemKind.Ntss, GetSystemLabel(JwSystemKind.Ntss), items, [], null, null, ["HTML 内容为空"]);

        var frames = Regex.Split(html, @"<!--__UTODO_FRAME__-->", RegexOptions.IgnoreCase);
        var inferredPeriods = ExtractNtssBusinessHours(frames);
        if (inferredPeriods.Count > 0)
            effectivePeriods = inferredPeriods;
        var inferredTotalWeeks = ExtractNtssTotalWeeks(frames);

        // 区分整学期课表帧（week.page）与教务首页月历预览帧（/new/desktop）
        var primaryFrames = new List<string>();
        var desktopFrames = new List<string>();
        foreach (var frame in frames)
        {
            if (string.IsNullOrWhiteSpace(frame)) continue;
            var isPrimary = frame.Contains("getCalendarWeekDatas", StringComparison.OrdinalIgnoreCase)
                            || frame.Contains("businessHours", StringComparison.OrdinalIgnoreCase)
                            || (frame.Contains("kb-tips", StringComparison.OrdinalIgnoreCase)
                                && !frame.Contains("事件类型：", StringComparison.Ordinal)
                                && (frame.Contains("&gt;类型：&lt;/th&gt;", StringComparison.Ordinal)
                                    || frame.Contains(">类型：</th>", StringComparison.Ordinal)));
            if (isPrimary)
            {
                primaryFrames.Add(frame);
            }
            else if (frame.Contains("kb-tips", StringComparison.OrdinalIgnoreCase))
            {
                desktopFrames.Add(frame);
            }
        }

        var usingDesktopFallback = primaryFrames.Count == 0 && desktopFrames.Count > 0;
        var targetFrames = primaryFrames.Count > 0 ? primaryFrames : desktopFrames;
        if (usingDesktopFallback)
            warnings.Add("当前抓取的是教务首页月历视图（仅含当月排课），建议进入「个人课表」页再导入整学期课表");

        var tipAttrRegex = new Regex(@"lay-tips\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase);
        var thTdRegex = new Regex(@"<th\b[^>]*>([\s\S]*?)</th>\s*<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);

        foreach (var rawFrame in targetFrames)
        {
            // 先剥离 <script> 块，防止匹配到前端模板代码里的 kb-tips 字符串
            var sanitized = Regex.Replace(rawFrame, @"<script\b[^>]*>[\s\S]*?</script>", string.Empty, RegexOptions.IgnoreCase);
            foreach (Match tipMatch in tipAttrRegex.Matches(sanitized))
            {
                var encoded = tipMatch.Groups[1].Success ? tipMatch.Groups[1].Value : tipMatch.Groups[2].Value;
                if (string.IsNullOrWhiteSpace(encoded)) continue;
                var decoded = WebUtility.HtmlDecode(encoded);
                if (!decoded.Contains("kb-tips", StringComparison.OrdinalIgnoreCase)) continue;

                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Match kv in thTdRegex.Matches(decoded))
                {
                    var key = StripHtml(kv.Groups[1].Value).TrimEnd('：', ':', ' ');
                    if (key.Length == 0) continue;
                    // 保留原始单元格 HTML，教学场地需要按 <br> 拆分多地点
                    fields[key] = kv.Groups[2].Value;
                }

                var typeRaw = fields.TryGetValue("类型", out var t1) ? StripHtml(t1)
                    : fields.TryGetValue("事件类型", out var t2) ? StripHtml(t2)
                    : string.Empty;
                if (typeRaw.Length > 0 && !typeRaw.Contains("上课任务", StringComparison.Ordinal))
                    continue;

                string? note = null;
                var typeBracket = Regex.Match(typeRaw, @"\[([^\]]+)\]");
                if (typeBracket.Success)
                    note = typeBracket.Groups[1].Value.Trim();

                if (!fields.TryGetValue("课程", out var courseHtml)) continue;
                var name = CleanNtssCourseName(StripHtml(courseHtml), out var trailingTag);
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (string.IsNullOrWhiteSpace(note) && !string.IsNullOrWhiteSpace(trailingTag))
                    note = trailingTag;

                if (!fields.TryGetValue("星期", out var xqHtml)) continue;
                if (!TryParseNtssWeekday(StripHtml(xqHtml), out var weekday)) continue;

                if (!fields.TryGetValue("节次", out var jcHtml)) continue;
                if (!TryParseNtssPeriodRange(StripHtml(jcHtml), out var sp, out var ep)) continue;

                if (!fields.TryGetValue("上课周次", out var zcHtml)) continue;
                var allWeeks = ParseNtssWeekNumbers(StripHtml(zcHtml));
                if (allWeeks.Count == 0) continue;

                var teacher = fields.TryGetValue("授课教师", out var teaHtml)
                    ? DedupeNtssTeachers(StripHtml(teaHtml), null)
                    : null;

                var locGroups = fields.TryGetValue("教学场地", out var locHtml)
                    ? ParseNtssLocationGroups(locHtml, allWeeks)
                    : new List<(string? Room, List<int> Weeks)> { (null, allWeeks) };

                var startTime = Timetable.ResolvePeriodTime(effectivePeriods, sp)?.StartTime ?? "08:00";
                var endTime = Timetable.ResolvePeriodTime(effectivePeriods, ep)?.EndTime ?? "09:40";

                foreach (var (room, roomWeeks) in locGroups)
                {
                    foreach (var (sw, ew, parity) in Timetable.CompressWeeksToSegments(roomWeeks))
                    {
                        AddNtssItemDedup(items, name, teacher, room, weekday, sp, ep, sw, ew, parity, startTime, endTime, term, note);
                    }
                }
            }
        }

        return new UniversalJwParseResult(
            JwSystemKind.Ntss,
            GetSystemLabel(JwSystemKind.Ntss),
            items,
            inferredPeriods,
            null,
            inferredTotalWeeks,
            warnings);
    }

    private static void AddNtssItemDedup(
        List<ScheduleItem> items,
        string name,
        string? teacher,
        string? room,
        int weekday,
        int startPeriod,
        int endPeriod,
        int startWeek,
        int endWeek,
        WeekParity parity,
        string startTime,
        string endTime,
        int term,
        string? note)
    {
        var item = new ScheduleItem
        {
            Name = name,
            Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
            Location = string.IsNullOrWhiteSpace(room) ? null : room,
            Weekday = weekday,
            StartPeriod = startPeriod,
            EndPeriod = endPeriod,
            StartWeek = startWeek,
            EndWeek = endWeek,
            WeekParity = parity,
            StartTime = startTime,
            EndTime = endTime,
            Term = term,
            Note = string.IsNullOrWhiteSpace(note) ? null : note,
        };
        item.Id = ScheduleStore.StableIdOf(item);
        if (!items.Any(existing => string.Equals(existing.Id, item.Id, StringComparison.Ordinal)))
            items.Add(item);
    }

    private static bool TryFindNtssDataArray(JsonElement root, out JsonElement dataArr)
    {
        dataArr = default;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (!root.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Array || d.GetArrayLength() == 0)
            return false;
        var first = d[0];
        if (first.ValueKind != JsonValueKind.Object) return false;
        if (first.TryGetProperty("kcmc", out _) && first.TryGetProperty("xq", out _)
            && (first.TryGetProperty("ps", out _) || first.TryGetProperty("qssj", out _)))
        {
            dataArr = d;
            return true;
        }
        return false;
    }

    private static List<PeriodSlot> ExtractNtssBusinessHours(IEnumerable<string> frames)
    {
        var regex = new Regex(@"var\s+businessHours\s*=\s*\$\.parseJSON\s*\(\s*'([^']+)'\s*\)", RegexOptions.IgnoreCase);
        foreach (var frame in frames)
        {
            var m = regex.Match(frame);
            if (!m.Success) continue;
            try
            {
                using var doc = JsonDocument.Parse(m.Groups[1].Value);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                var list = new List<PeriodSlot>();
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var num = ReadInt(el, "jcdm") ?? 0;
                    var st = NormalizeNtssClock(ReadString(el, "qssj") ?? ReadString(el, "start"));
                    var et = NormalizeNtssClock(ReadString(el, "jssj") ?? ReadString(el, "end"));
                    if (num is >= 1 and <= Timetable.MaxPeriod && st is not null && et is not null)
                        list.Add(new PeriodSlot { Period = num, StartTime = st, EndTime = et });
                }
                list.Sort((a, b) => a.Period.CompareTo(b.Period));
                if (list.Count >= 4)
                {
                    Timetable.ValidatePeriods(list);
                    return list;
                }
            }
            catch (Exception)
            {
                // 忽略异常片段，继续找其它帧
            }
        }
        return [];
    }

    private static int? ExtractNtssTotalWeeks(IEnumerable<string> frames)
    {
        var maxW = 0;
        var selRegex = new Regex(@"<select\b[^>]*id=[""']zc[""'][^>]*>([\s\S]*?)</select>", RegexOptions.IgnoreCase);
        var optRegex = new Regex(@"<option\b[^>]*value=[""'](\d+)[""']", RegexOptions.IgnoreCase);
        foreach (var frame in frames)
        {
            var sm = selRegex.Match(frame);
            if (!sm.Success) continue;
            foreach (Match om in optRegex.Matches(sm.Groups[1].Value))
            {
                if (int.TryParse(om.Groups[1].Value, out var n) && n > maxW && n <= Timetable.MaxWeek)
                    maxW = n;
            }
        }
        return maxW > 0 ? maxW : null;
    }

    private static string CleanNtssCourseName(string? raw, out string? trailingTag)
    {
        trailingTag = null;
        var s = (raw ?? string.Empty).Trim();
        // 剥离开头的一个或多个 [课程号] 前缀（如 [203]基础学习 或 [203][203-1]基础学习[实验课]）
        while (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close <= 0) break;
            s = s[(close + 1)..].TrimStart();
        }
        // 首页月历视图会在课程名末尾附 [实验课] / [理论课]，剥离到 note
        var tail = Regex.Match(s, @"\[([^\]]+)\]$");
        if (tail.Success)
        {
            trailingTag = tail.Groups[1].Value.Trim();
            s = s[..tail.Index].TrimEnd();
        }
        return s;
    }

    private static bool TryParseNtssWeekday(string raw, out int weekday)
    {
        var t = raw.Trim();
        if (t.StartsWith("星期", StringComparison.Ordinal)) t = t[2..];
        else if (t.StartsWith("周", StringComparison.Ordinal)) t = t[1..];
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
        return weekday is >= 1 and <= 7;
    }

    private static bool TryParseNtssPeriodRange(string raw, out int startPeriod, out int endPeriod)
    {
        startPeriod = 0;
        endPeriod = 0;
        var t = raw.Trim();

        // 1) 标准 week.page 格式：第01-08节 / 第01-01节 / 1-2
        var range = Regex.Match(t, @"第?\s*(\d{1,2})\s*[-~—至]\s*(\d{1,2})\s*节?");
        if (range.Success
            && int.TryParse(range.Groups[1].Value, out var s)
            && int.TryParse(range.Groups[2].Value, out var e)
            && s >= 1 && e >= s && e <= Timetable.MaxPeriod)
        {
            startPeriod = s;
            endPeriod = e;
            return true;
        }

        // 2) 首页月历视图格式：0102030405060708（每两位一节）
        if (Regex.IsMatch(t, @"^\d{2,}$") && t.Length % 2 == 0)
        {
            var nums = new List<int>();
            for (var i = 0; i < t.Length; i += 2)
            {
                if (int.TryParse(t.AsSpan(i, 2), out var n) && n >= 1 && n <= Timetable.MaxPeriod)
                    nums.Add(n);
            }
            if (nums.Count > 0)
            {
                startPeriod = nums.Min();
                endPeriod = nums.Max();
                return true;
            }
        }

        // 3) 单节：第03节 / 3
        var single = Regex.Match(t, @"^第?\s*(\d{1,2})\s*节?$");
        if (single.Success && int.TryParse(single.Groups[1].Value, out var p) && p is >= 1 and <= Timetable.MaxPeriod)
        {
            startPeriod = endPeriod = p;
            return true;
        }
        return false;
    }

    private static List<int> ParseNtssWeekNumbers(string? raw)
    {
        var text = (raw ?? string.Empty).Replace("第", string.Empty, StringComparison.Ordinal)
            .Replace("周", string.Empty, StringComparison.Ordinal).Trim();
        if (text.Length == 0) return [];
        var set = new SortedSet<int>();
        foreach (var token in text.Split([',', '，', '、', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(token.Trim(), @"^(\d+)(?:\s*[-~—至]\s*(\d+))?(?:\s*[（(]?(单|双)[）)]?)?$");
            if (!m.Success) continue;
            var a = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : a;
            var parity = m.Groups[3].Value;
            if (a < 1 || b < a) continue;
            var cap = Math.Min(b, Timetable.MaxWeek);
            for (var w = a; w <= cap; w++)
            {
                if (parity == "单" && w % 2 == 0) continue;
                if (parity == "双" && w % 2 == 1) continue;
                set.Add(w);
            }
        }
        return set.ToList();
    }

    private static string? DedupeNtssTeachers(string? raw, string? flfzmc)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var part in (raw ?? string.Empty).Split([',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part.Trim();
            if (name.Length > 0 && seen.Add(name))
                list.Add(name);
        }
        var joined = string.Join(",", list);
        var group = (flfzmc ?? string.Empty).Trim();
        if (group.Length > 0 && group is not ("undefined" or "null"))
            joined = joined.Length > 0 ? $"{joined}[{group}]" : $"[{group}]";
        return joined.Length > 0 ? joined : null;
    }

    private static List<(string? Room, List<int> Weeks)> ParseNtssLocationGroups(string rawCellHtml, List<int> allWeeks)
    {
        var lines = Regex.Split(rawCellHtml, @"<br\s*/?>", RegexOptions.IgnoreCase)
            .Select(StripHtml)
            .Where(s => s.Length > 0)
            .ToList();
        if (lines.Count == 0) return [(null, allWeeks)];

        var result = new List<(string? Room, List<int> Weeks)>();
        var assigned = new HashSet<int>();
        var lineWeekRegex = new Regex(@"^(.*?)\s*\[([^\]]+)周\]$");

        foreach (var line in lines)
        {
            var m = lineWeekRegex.Match(line);
            if (!m.Success) continue;
            var room = CleanNtssRoom(m.Groups[1].Value);
            var ws = ParseNtssWeekNumbers(m.Groups[2].Value);
            if (ws.Count > 0)
            {
                result.Add((room, ws));
                foreach (var w in ws) assigned.Add(w);
            }
        }

        if (result.Count > 0)
        {
            var leftover = allWeeks.Where(w => !assigned.Contains(w)).ToList();
            if (leftover.Count > 0)
                result.Add((result[0].Room, leftover));
            return result;
        }

        return [(CleanNtssRoom(string.Join(" ", lines)), allWeeks)];
    }

    private static List<(string? Room, List<int> Weeks)> ExpandNtssMultiLocationJson(
        string fallbackRoom, string? jxcdmc2, List<int> allWeeks)
    {
        if (string.IsNullOrWhiteSpace(jxcdmc2) || !fallbackRoom.Contains(',', StringComparison.Ordinal))
            return [(CleanNtssRoom(fallbackRoom), allWeeks)];

        var byRoom = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        var order = new List<string>();
        var assigned = new HashSet<int>();
        foreach (var token in jxcdmc2.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(token.Trim(), @"^(.*?)-(\d+)$");
            if (!m.Success) continue;
            var room = CleanNtssRoom(m.Groups[1].Value);
            if (string.IsNullOrWhiteSpace(room)) continue;
            if (!int.TryParse(m.Groups[2].Value, out var week) || week < 1 || week > Timetable.MaxWeek) continue;
            if (!byRoom.TryGetValue(room, out var set))
            {
                set = [];
                byRoom[room] = set;
                order.Add(room);
            }
            set.Add(week);
            assigned.Add(week);
        }

        if (order.Count == 0)
            return [(CleanNtssRoom(fallbackRoom), allWeeks)];

        var result = order.Select(r => ((string?)r, byRoom[r].ToList())).ToList();
        var leftover = allWeeks.Where(w => !assigned.Contains(w)).ToList();
        if (leftover.Count > 0)
            result.Add((CleanNtssRoom(fallbackRoom), leftover));
        return result;
    }

    private static string? CleanNtssRoom(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        // 清理首页月历中常见的空括号后缀，如 "[桑浦山校区]417S分子生物实验室()"
        s = Regex.Replace(s, @"\(\s*\)$", string.Empty).Trim();
        return s.Length > 0 ? s : null;
    }

    private static string? NormalizeNtssClock(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length >= 5) s = s[..5];
        return Timetable.IsValidTime(s) ? s : null;
    }

    // ---------------- 6. 外部 JS 适配脚本标准输出（兼容小爱 AISchedule / 拾光） ----------------

    public static UniversalJwParseResult ParseAdapterScriptJson(
        string json, int term, IReadOnlyList<PeriodSlot>? periods = null)
    {
        var effectivePeriods = periods is { Count: > 0 } ? periods : Timetable.DefaultPeriods;
        var items = new List<ScheduleItem>();
        var inferredPeriods = new List<PeriodSlot>();
        string? inferredStartDate = null;
        int? inferredTotalWeeks = null;
        var warnings = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement courseArray;

            if (root.ValueKind == JsonValueKind.Array)
            {
                courseArray = root;
            }
            else if (root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("courses", out var cArr)
                     && cArr.ValueKind == JsonValueKind.Array)
            {
                courseArray = cArr;
                if (root.TryGetProperty("timeSlots", out var ts) && ts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in ts.EnumerateArray())
                    {
                        var num = ReadInt(s, "number") ?? ReadInt(s, "section") ?? ReadInt(s, "node") ?? 0;
                        var st = ReadString(s, "startTime")?.Trim();
                        var et = ReadString(s, "endTime")?.Trim();
                        if (num >= 1 && num <= Timetable.MaxPeriod && Timetable.IsValidTime(st) && Timetable.IsValidTime(et))
                            inferredPeriods.Add(new PeriodSlot { Period = num, StartTime = st!, EndTime = et! });
                    }
                    inferredPeriods.Sort((a, b) => a.Period.CompareTo(b.Period));
                    if (inferredPeriods.Count > 0) effectivePeriods = inferredPeriods;
                }
                var sd = ReadString(root, "startDate")?.Trim();
                if (Timetable.ParseDate(sd) is { } parsedSd)
                    inferredStartDate = Timetable.MondayOf(parsedSd).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var tw = ReadInt(root, "totalWeeks") ?? ReadInt(root, "maxWeek");
                if (tw is > 0 and <= Timetable.MaxWeek) inferredTotalWeeks = tw.Value;
            }
            else
            {
                warnings.Add("JS 适配脚本返回值必须是课程数组，或包含 courses 数组的 JSON 对象");
                return new UniversalJwParseResult(JwSystemKind.AdapterScriptJson, GetSystemLabel(JwSystemKind.AdapterScriptJson), items, inferredPeriods, inferredStartDate, inferredTotalWeeks, warnings);
            }

            foreach (var el in courseArray.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var name = (ReadString(el, "name") ?? ReadString(el, "courseName"))?.Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;

                var day = ReadInt(el, "day") ?? ReadInt(el, "weekday") ?? 0;
                if (day < 1 || day > 7) continue;

                var (sp, ep) = ReadAdapterSectionRange(el);
                if (sp < 1 || ep < sp || ep > Timetable.MaxPeriod) continue;

                var teacher = ReadString(el, "teacher")?.Trim();
                var position = (ReadString(el, "position") ?? ReadString(el, "room") ?? ReadString(el, "location"))?.Trim();
                var credit = ReadDouble(el, "credit");
                var color = ReadString(el, "color")?.Trim();
                var note = ReadString(el, "note")?.Trim();

                var weekSegments = ReadAdapterWeeks(el);
                if (weekSegments.Count == 0) weekSegments = [(1, 16, WeekParity.Every)];

                var startTime = Timetable.ResolvePeriodTime(effectivePeriods, sp)?.StartTime ?? "08:00";
                var endTime = Timetable.ResolvePeriodTime(effectivePeriods, ep)?.EndTime ?? "09:40";

                foreach (var (sw, ew, parity) in weekSegments)
                {
                    var item = new ScheduleItem
                    {
                        Name = name,
                        Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher,
                        Location = string.IsNullOrWhiteSpace(position) ? null : position,
                        Weekday = day,
                        StartPeriod = sp,
                        EndPeriod = ep,
                        StartWeek = sw,
                        EndWeek = ew,
                        WeekParity = parity,
                        StartTime = startTime,
                        EndTime = endTime,
                        Term = term,
                        Credit = credit is > 0 ? credit : null,
                        CustomColor = color is { Length: 7 } && color[0] == '#' ? color : null,
                        Note = string.IsNullOrWhiteSpace(note) ? null : note,
                    };
                    item.Id = ScheduleStore.StableIdOf(item);
                    items.Add(item);
                }
            }
        }
        catch (JsonException ex)
        {
            warnings.Add($"JS 适配脚本返回 JSON 无法解析：{ex.Message}");
        }

        return new UniversalJwParseResult(
            JwSystemKind.AdapterScriptJson, GetSystemLabel(JwSystemKind.AdapterScriptJson), items, inferredPeriods, inferredStartDate, inferredTotalWeeks, warnings);
    }

    // ---------------- 辅助工具 ----------------

    private static UniversalJwParseResult WrapZhengfang(ParsedSchedule parsed, JwSystemKind kind) =>
        new(kind, GetSystemLabel(kind), parsed.Items.ToList(), [], null, null, parsed.Warnings.ToList());

    private static List<(int StartWeek, int EndWeek, WeekParity Parity)> ParseWeekTuples(string text) =>
        ZhengfangParser.ParseWeekRange(text).Select(seg => (seg.StartWeek, seg.EndWeek, seg.Parity)).ToList();

    private static bool LooksLikeAdapterCourseArray(JsonElement arr)
    {
        if (arr.GetArrayLength() == 0) return false;
        var first = arr[0];
        if (first.ValueKind != JsonValueKind.Object) return false;
        return (first.TryGetProperty("name", out _) || first.TryGetProperty("courseName", out _))
               && (first.TryGetProperty("day", out _) || first.TryGetProperty("weekday", out _));
    }

    private static bool TryFindJinzhiRows(JsonElement root, out JsonElement rows)
    {
        rows = default;
        if (root.TryGetProperty("datas", out var datas) && datas.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in datas.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object
                    && prop.Value.TryGetProperty("rows", out var r)
                    && r.ValueKind == JsonValueKind.Array
                    && LooksLikeJinzhiRowArray(r))
                {
                    rows = r;
                    return true;
                }
            }
        }
        if (root.TryGetProperty("rows", out var topRows) && topRows.ValueKind == JsonValueKind.Array && LooksLikeJinzhiRowArray(topRows))
        {
            rows = topRows;
            return true;
        }
        return false;
    }

    private static bool LooksLikeJinzhiRowArray(JsonElement arr)
    {
        if (arr.GetArrayLength() == 0) return false;
        var first = arr[0];
        return first.ValueKind == JsonValueKind.Object
               && (first.TryGetProperty("KCM", out _) || first.TryGetProperty("kcm", out _))
               && (first.TryGetProperty("SKXQ", out _) || first.TryGetProperty("skxq", out _));
    }

    private static (int Start, int End) ReadAdapterSectionRange(JsonElement el)
    {
        var sp = ReadInt(el, "startSection") ?? ReadInt(el, "startPeriod") ?? ReadInt(el, "startNode") ?? 0;
        var ep = ReadInt(el, "endSection") ?? ReadInt(el, "endPeriod") ?? ReadInt(el, "endNode") ?? 0;
        if (sp > 0 && ep >= sp) return (sp, ep);

        // 兼容小爱课程表 AISchedule：sections: [1, 2] 或 [{section:1},{section:2}]
        if (el.TryGetProperty("sections", out var secs) && secs.ValueKind == JsonValueKind.Array)
        {
            var nums = new List<int>();
            foreach (var s in secs.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var n)) nums.Add(n);
                else if (s.ValueKind == JsonValueKind.Object && (ReadInt(s, "section") ?? ReadInt(s, "number")) is { } sn) nums.Add(sn);
            }
            if (nums.Count > 0) return (nums.Min(), nums.Max());
        }
        return sp > 0 ? (sp, sp) : (0, 0);
    }

    private static List<(int StartWeek, int EndWeek, WeekParity Parity)> ReadAdapterWeeks(JsonElement el)
    {
        if (el.TryGetProperty("weeks", out var wProp))
        {
            if (wProp.ValueKind == JsonValueKind.Array)
            {
                var list = new List<int>();
                foreach (var w in wProp.EnumerateArray())
                {
                    if (w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out var wi)) list.Add(wi);
                }
                return Timetable.CompressWeeksToSegments(list);
            }
            if (wProp.ValueKind == JsonValueKind.String)
                return ParseWeekTuples(wProp.GetString() ?? string.Empty);
        }

        var sw = ReadInt(el, "startWeek");
        var ew = ReadInt(el, "endWeek");
        if (sw is > 0 && ew is >= 1 && ew >= sw)
        {
            var parity = (ReadInt(el, "type") ?? 0) switch
            {
                1 => WeekParity.Odd,
                2 => WeekParity.Even,
                _ => WeekParity.Every,
            };
            return [(sw.Value, ew.Value, parity)];
        }
        return [];
    }

    /// <summary>解析 0/1 周次位图（树维从索引 1 开始；URP/金智从索引 0 开始）。</summary>
    internal static List<int> ParseBitMaskWeeks(string mask, bool oneBasedOffset)
    {
        var weeks = new List<int>();
        if (string.IsNullOrEmpty(mask)) return weeks;
        var startIdx = oneBasedOffset ? 1 : 0;
        for (var i = startIdx; i < mask.Length; i++)
        {
            if (mask[i] != '1') continue;
            var weekNo = oneBasedOffset ? i : i + 1;
            if (weekNo >= 1 && weekNo <= Timetable.MaxWeek) weeks.Add(weekNo);
        }
        return weeks;
    }

    private static List<(int Start, int End)> CompressConsecutiveInts(List<int> sorted)
    {
        var result = new List<(int Start, int End)>();
        if (sorted.Count == 0) return result;
        var start = sorted[0];
        var prev = sorted[0];
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == prev + 1) { prev = sorted[i]; continue; }
            result.Add((start, prev));
            start = prev = sorted[i];
        }
        result.Add((start, prev));
        return result;
    }

    private static (int Start, int End) ExtractPeriodRangeFromRowHeader(string header, int slotRowIndex)
    {
        var m = Regex.Match(header, @"(\d{1,2})\s*[-~—至,，]\s*(\d{1,2})");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var s) && int.TryParse(m.Groups[2].Value, out var e)
            && s >= 1 && e >= s && e <= Timetable.MaxPeriod)
            return (s, e);
        var single = Regex.Match(header, @"(\d{1,2})");
        if (single.Success && int.TryParse(single.Groups[1].Value, out var n) && n >= 1 && n <= Timetable.MaxPeriod)
            return (n, n);
        // 强智按大节排版（第 1 大节=1-2节，第 2 大节=3-4节...）
        var start = Math.Min((slotRowIndex - 1) * 2 + 1, Timetable.MaxPeriod);
        var end = Math.Min(start + 1, Timetable.MaxPeriod);
        return (start, end);
    }

    private static string? MatchFontTitle(string html, params string[] titles)
    {
        foreach (var title in titles)
        {
            var m = Regex.Match(html, $@"<font\b[^>]*title=[""']{Regex.Escape(title)}[""'][^>]*>([\s\S]*?)</font>", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var v = StripHtml(m.Groups[1].Value);
                if (v.Length > 0) return v;
            }
        }
        return null;
    }

    private static string StripHtml(string html)
    {
        var noTags = Regex.Replace(html, @"<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(noTags).Replace('\u00A0', ' ');
        return Regex.Replace(decoded, @"\s+", " ").Trim();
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
