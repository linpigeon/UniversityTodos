using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

/// <summary>通用考试信息解析结果。</summary>
public sealed record UniversalExamParseResult(
    string SourceLabel,
    List<ExamInfo> Items,
    List<string> Warnings);

/// <summary>通用成绩与学分解析结果。</summary>
public sealed record UniversalGradeParseResult(
    string SourceLabel,
    List<GradeInfo> Items,
    AcademicStats Stats,
    List<string> Warnings);

/// <summary>
/// 跨校通用考试与成绩解析器：
/// <list type="number">
///   <item>自动提取正方教务上下文路径前缀（兼容根路径与 <c>/jwglxt</c> 等子路径部署）；</item>
///   <item>支持正方 JSON、金智 ehall JSON、URP JSON、汕大医学院 JSON 原生字段解析；</item>
///   <item>支持强智（<c>/jsxsd/kscj/cjcx_list</c>、<c>/jsxsd/xsks/xsksap_list</c>）、树维 EAMS、青果以及任意高校教务页的
///   <b>HTML 表格表头语义自动识别</b>（含同源 iframe 内容）。</item>
/// </list>
/// </summary>
public static class UniversalAcademicParser
{
    /// <summary>
    /// 从学校教务登录网址提取正方上下文前缀（如 <c>https://jwxt.nfu.edu.cn/jwglxt/xtgl/login_slogin.html</c> → <c>"/jwglxt"</c>；
    /// 根路径部署如 <c>https://jw.zcst.edu.cn/xtgl/login_slogin.html</c> → <c>""</c>）。
    /// </summary>
    public static string ExtractZhengfangContextPrefix(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return string.Empty;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0) return string.Empty;

        var markers = new[]
        {
            "/xtgl/", "/kwgl/", "/cjcx/", "/kbcx/", "/jxzxjhgl/", "/xsxxxggl/",
        };
        foreach (var marker in markers)
        {
            var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx > 0) return path[..idx];
            if (idx == 0) return string.Empty;
        }

        // 若路径仅有一段且形如 /jwglxt / /jwgl / /zfjw，保留作为前缀
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 1 && !segments[0].Contains('.', StringComparison.Ordinal)
            && !segments[0].Equals("jsxsd", StringComparison.OrdinalIgnoreCase)
            && !segments[0].Equals("eams", StringComparison.OrdinalIgnoreCase))
        {
            return "/" + segments[0];
        }

        return string.Empty;
    }

    /// <summary>判断给定网址是否大概率为新正方教务（决定是否可自动跳转正方固定路径或后台静默刷新）。</summary>
    public static bool IsLikelyZhengfangUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var s = url.Trim();
        if (s.Contains("/jsxsd", StringComparison.OrdinalIgnoreCase)
            || s.Contains("/eams", StringComparison.OrdinalIgnoreCase)
            || s.Contains("ehall.", StringComparison.OrdinalIgnoreCase)
            || s.Contains("urp", StringComparison.OrdinalIgnoreCase)
            || s.Contains("med.stu.edu.cn", StringComparison.OrdinalIgnoreCase))
            return false;

        return s.Contains("jwglxt", StringComparison.OrdinalIgnoreCase)
               || s.Contains("/xtgl/", StringComparison.OrdinalIgnoreCase)
               || s.Contains("/kwgl/", StringComparison.OrdinalIgnoreCase)
               || s.Contains("/cjcx/", StringComparison.OrdinalIgnoreCase)
               || s.Contains("jw.zcst.edu.cn", StringComparison.OrdinalIgnoreCase)
               || s.Contains("jwzf.", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 考试信息统一解析
    // =========================================================================

    public static UniversalExamParseResult ParseExamsAuto(
        string? pageUrl,
        string payload,
        int fallbackAcademicYear,
        int fallbackSemester)
    {
        var warnings = new List<string>();
        var text = (payload ?? string.Empty).Trim();
        if (text.Length == 0)
            return new UniversalExamParseResult("空白页面", [], ["页面内容为空"]);

        // 1. JSON 优先识别（正方 / 金智 ehall / 汕大医学院等）
        if (text.StartsWith('{') || text.StartsWith('['))
        {
            if (TryParseExamsJson(text, fallbackAcademicYear, fallbackSemester, out var sourceLabel, out var jsonItems))
                return new UniversalExamParseResult(sourceLabel, DeduplicateExams(jsonItems), warnings);
        }

        // 2. HTML 表格表头语义识别（强智 / 树维 / 青果 / 正方渲染页 / 任意高校教务）
        var htmlItems = ParseExamsFromHtmlTables(text, fallbackAcademicYear, fallbackSemester, out var tableHint);
        var sysLabel = DetectExamHtmlSourceLabel(pageUrl, text, tableHint);
        if (htmlItems.Count == 0)
            warnings.Add("未在当前页面表格中找到包含「课程名 + 考试时间」的考试安排行");

        return new UniversalExamParseResult(sysLabel, DeduplicateExams(htmlItems), warnings);
    }

    private static bool TryParseExamsJson(
        string json,
        int fallbackYear,
        int fallbackSemester,
        out string sourceLabel,
        out List<ExamInfo> items)
    {
        sourceLabel = "教务 JSON";
        items = [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement rows = default;
            var found = false;

            if (root.ValueKind == JsonValueKind.Array)
            {
                rows = root;
                found = true;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("items", out var zfItems) && zfItems.ValueKind == JsonValueKind.Array)
                {
                    rows = zfItems;
                    sourceLabel = "正方教务 JSON";
                    found = true;
                }
                else if (TryFindNestedArray(root, ["datas", "wdksap", "rows"], out var jz1)
                         || TryFindFirstDatasRows(root, out jz1))
                {
                    rows = jz1;
                    sourceLabel = "金智 / ehall JSON";
                    found = true;
                }
                else if ((root.TryGetProperty("rows", out var medRows) && medRows.ValueKind == JsonValueKind.Array)
                         || (root.TryGetProperty("ksapList", out medRows) && medRows.ValueKind == JsonValueKind.Array)
                         || (root.TryGetProperty("data", out medRows) && medRows.ValueKind == JsonValueKind.Array))
                {
                    rows = medRows;
                    sourceLabel = "高校教务接口 JSON";
                    found = true;
                }
            }

            if (!found) return false;

            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var name = FirstJsonText(row, "kcmc", "KCM", "KCMC", "courseName", "kcm");
                if (name.Length == 0) continue;

                var rawTime = FirstJsonText(row, "kssj", "KSSJ", "examTime", "kssjmc");
                var rawDate = FirstJsonText(row, "ksrq", "KSRQ", "examDate");
                if (!TryParseFlexibleExamTime(rawDate.Length > 0 && !rawTime.Contains(rawDate, StringComparison.Ordinal)
                        ? $"{rawDate} {rawTime}" : rawTime, out var start, out var end))
                    continue;

                var (yr, sem) = ParseTermCode(
                    FirstJsonText(row, "xnxqdm", "XNXQDM", "xnxqmc", "XNXQMC"),
                    fallbackYear, fallbackSemester);

                items.Add(new ExamInfo
                {
                    AcademicYear = yr,
                    Semester = sem,
                    CourseName = name,
                    CourseCode = FirstJsonText(row, "kch", "KCH", "kcbh", "KCBH", "courseCode"),
                    ExamName = FirstJsonText(row, "ksmc", "KSMC", "ksapmc", "KSAPMC", "examName") is { Length: > 0 } en ? en : "期末考试",
                    ExamMethod = FirstJsonText(row, "ksfs", "KSFS", "ksfsmc", "KSFSMC"),
                    Location = FirstJsonText(row, "cdmc", "JASMC", "jxcdmc", "ksmc_dd", "KSMC_DD", "kcdd", "location"),
                    Campus = FirstJsonText(row, "cdxqmc", "xqmc", "XQMC", "szxqmc"),
                    SeatNumber = FirstJsonText(row, "zwh", "ZWH", "seatNo"),
                    TeachingClass = FirstJsonText(row, "jxbmc", "JXBMC"),
                    College = FirstJsonText(row, "kkxy", "KKDWMC", "kkbmmc"),
                    RetakeFlag = FirstJsonText(row, "cxbj", "CXBJ"),
                    Remark = FirstJsonText(row, "bz", "BZ", "remark"),
                    StartAt = start,
                    EndAt = end,
                });
            }

            return items.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<ExamInfo> ParseExamsFromHtmlTables(
        string html, int fallbackYear, int fallbackSemester, out bool matchedStructuredTable)
    {
        matchedStructuredTable = false;
        var items = new List<ExamInfo>();

        foreach (var tableInner in ExtractBalancedTables(html))
        {
            var rows = ExtractTableRows(tableInner);
            if (rows.Count < 2) continue;

            // 在前 10 行中寻找有效表头（部分教务上方有标题/筛选行）
            var headerRowIdx = -1;
            var colName = -1;
            var colTime = -1;
            var colDate = -1;
            var colLoc = -1;
            var colSeat = -1;
            var colCampus = -1;
            var colExamName = -1;
            var colMethod = -1;
            var colCode = -1;
            var colRemark = -1;

            for (var r = 0; r < Math.Min(10, rows.Count); r++)
            {
                var headers = rows[r];
                var cn = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "courseName", "课程名称", "课程名", "考试课程", "课程", "科目"));
                var ct = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "examTime", "考试时间", "时间段", "考试时段", "时间"));
                var cd = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "examDate", "考试日期", "日期"));
                if (cn >= 0 && (ct >= 0 || cd >= 0))
                {
                    headerRowIdx = r;
                    colName = cn;
                    colTime = ct;
                    colDate = cd;
                    colLoc = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "location", "考场名称", "考试地点", "考场地点", "考场", "教室", "场地", "地点"));
                    colSeat = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "seat", "座位号", "座号", "座位"));
                    colCampus = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "campus", "考试校区", "校区"));
                    colExamName = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "examName", "考试场次", "考试名称", "考试类型", "场次"));
                    colMethod = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "method", "考试方式", "考核方式", "考试形式"));
                    colCode = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "courseCode", "课程编号", "课程代码", "课号", "课程号"));
                    colRemark = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("exam", "remark", "备注", "说明"));
                    break;
                }
            }

            if (headerRowIdx < 0) continue;
            matchedStructuredTable = true;

            for (var r = headerRowIdx + 1; r < rows.Count; r++)
            {
                var cells = rows[r];
                var courseName = CellAt(cells, colName);
                if (courseName.Length == 0 || courseName.Contains("课程名称", StringComparison.Ordinal)) continue;

                var dateStr = CellAt(cells, colDate);
                var timeStr = CellAt(cells, colTime);
                var combinedTime = dateStr.Length > 0 && timeStr.Length > 0 && !timeStr.Contains(dateStr, StringComparison.Ordinal)
                    ? $"{dateStr} {timeStr}"
                    : (timeStr.Length > 0 ? timeStr : dateStr);

                if (!TryParseFlexibleExamTime(combinedTime, out var start, out var end))
                    continue;

                items.Add(new ExamInfo
                {
                    AcademicYear = fallbackYear,
                    Semester = fallbackSemester,
                    CourseName = courseName,
                    CourseCode = CellAt(cells, colCode),
                    ExamName = CellAt(cells, colExamName) is { Length: > 0 } en ? en : "考试",
                    ExamMethod = CellAt(cells, colMethod),
                    Location = CellAt(cells, colLoc),
                    Campus = CellAt(cells, colCampus),
                    SeatNumber = CellAt(cells, colSeat),
                    Remark = CellAt(cells, colRemark),
                    StartAt = start,
                    EndAt = end,
                });
            }
        }

        return items;
    }

    /// <summary>
    /// 宽松解析全国高校常见考试时间表达：
    /// <c>2026-06-20(09:00-11:00)</c>、<c>2026-06-20 09:00~11:00</c>、
    /// <c>2026/06/20 09:00-11:00</c>、<c>2026年6月20日 09:00—11:00</c> 等。
    /// </summary>
    public static bool TryParseFlexibleExamTime(string? raw, out DateTime start, out DateTime end)
    {
        start = default;
        end = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim()
            .Replace('（', '(').Replace('）', ')')
            .Replace('：', ':')
            .Replace('～', '~');

        var dateMatch = Regex.Match(s, @"(\d{4})[-/年.](\d{1,2})[-/月.](\d{1,2})日?");
        if (!dateMatch.Success) return false;
        if (!int.TryParse(dateMatch.Groups[1].Value, out var year)
            || !int.TryParse(dateMatch.Groups[2].Value, out var month)
            || !int.TryParse(dateMatch.Groups[3].Value, out var day))
            return false;

        var timeMatches = Regex.Matches(s[dateMatch.Index..], @"(\d{1,2}):(\d{2})");
        if (timeMatches.Count < 2) return false;

        if (!int.TryParse(timeMatches[0].Groups[1].Value, out var sh)
            || !int.TryParse(timeMatches[0].Groups[2].Value, out var sm)
            || !int.TryParse(timeMatches[1].Groups[1].Value, out var eh)
            || !int.TryParse(timeMatches[1].Groups[2].Value, out var em))
            return false;

        try
        {
            start = new DateTime(year, month, day, sh, sm, 0);
            end = new DateTime(year, month, day, eh, em, 0);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        return start < end;
    }

    private static List<ExamInfo> DeduplicateExams(IEnumerable<ExamInfo> items) =>
        items
            .GroupBy(i => (i.CourseName, i.StartAt, i.Location, i.SeatNumber))
            .Select(g => g.First())
            .OrderBy(i => i.StartAt)
            .ThenBy(i => i.CourseName, StringComparer.Ordinal)
            .ToList();

    private static string DetectExamHtmlSourceLabel(string? url, string html, bool matchedTable)
    {
        var u = url ?? string.Empty;
        if (u.Contains("/jsxsd/", StringComparison.OrdinalIgnoreCase) || html.Contains("jsxsd", StringComparison.OrdinalIgnoreCase))
            return "强智教务考试表";
        if (u.Contains("/eams/", StringComparison.OrdinalIgnoreCase) || html.Contains("eams", StringComparison.OrdinalIgnoreCase))
            return "树维 EAMS 考试表";
        if (u.Contains("jwglxt", StringComparison.OrdinalIgnoreCase) || u.Contains("kscx_", StringComparison.OrdinalIgnoreCase))
            return "正方教务考试表";
        return matchedTable ? "通用教务表格识别" : "网页表格识别";
    }

    // =========================================================================
    // 成绩与学分统一解析
    // =========================================================================

    public static UniversalGradeParseResult ParseGradesAuto(
        string? pageUrl,
        string payload,
        int fallbackAcademicYear,
        int fallbackSemester)
    {
        var warnings = new List<string>();
        var text = (payload ?? string.Empty).Trim();
        if (text.Length == 0)
            return new UniversalGradeParseResult("空白页面", [], new AcademicStats(), ["页面内容为空"]);

        // 1. JSON 优先识别（正方 / 金智 / URP / 汕大医学院）
        if (text.StartsWith('{') || text.StartsWith('['))
        {
            if (TryParseGradesJson(text, fallbackAcademicYear, fallbackSemester, out var sourceLabel, out var jsonItems))
            {
                var deduped = DeduplicateGrades(jsonItems);
                return new UniversalGradeParseResult(sourceLabel, deduped, ComputeStats(deduped), warnings);
            }
        }

        // 2. HTML 表格表头语义识别（强智 / 树维 / 青果 / 正方渲染页 / 任意高校教务）
        var htmlItems = ParseGradesFromHtmlTables(text, fallbackAcademicYear, fallbackSemester, out var matchedTable);
        var sysLabel = DetectGradeHtmlSourceLabel(pageUrl, text, matchedTable);
        if (htmlItems.Count == 0)
            warnings.Add("未在当前页面表格中找到包含「课程名 + 成绩」的成绩单行");

        var finalItems = DeduplicateGrades(htmlItems);
        return new UniversalGradeParseResult(sysLabel, finalItems, ComputeStats(finalItems), warnings);
    }

    private static bool TryParseGradesJson(
        string json,
        int fallbackYear,
        int fallbackSemester,
        out string sourceLabel,
        out List<GradeInfo> items)
    {
        sourceLabel = "教务成绩 JSON";
        items = [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement rows = default;
            var found = false;

            if (root.ValueKind == JsonValueKind.Array)
            {
                rows = root;
                found = true;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("items", out var zfItems) && zfItems.ValueKind == JsonValueKind.Array)
                {
                    rows = zfItems;
                    sourceLabel = "正方教务成绩 JSON";
                    found = true;
                }
                else if (root.TryGetProperty("kccjList", out var medItems) && medItems.ValueKind == JsonValueKind.Array)
                {
                    rows = medItems;
                    sourceLabel = "强智教学服务平台成绩 JSON";
                    found = true;
                }
                else if (TryFindNestedArray(root, ["datas", "xscjcx", "rows"], out var jzItems)
                         || TryFindFirstDatasRows(root, out jzItems))
                {
                    rows = jzItems;
                    sourceLabel = "金智 / ehall 成绩 JSON";
                    found = true;
                }
                else if ((root.TryGetProperty("list", out var urpList) && urpList.ValueKind == JsonValueKind.Array)
                         || (root.TryGetProperty("cjList", out urpList) && urpList.ValueKind == JsonValueKind.Array)
                         || (root.TryGetProperty("lnList", out urpList) && urpList.ValueKind == JsonValueKind.Array))
                {
                    rows = urpList;
                    sourceLabel = "URP 教务成绩 JSON";
                    found = true;
                }
            }

            if (!found) return false;

            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;

                // URP lnList 有时会把成绩嵌套在 cjList 子数组里
                if (row.TryGetProperty("cjList", out var nestedCj) && nestedCj.ValueKind == JsonValueKind.Array)
                {
                    foreach (var sub in nestedCj.EnumerateArray())
                        TryAddJsonGradeRow(sub, fallbackYear, fallbackSemester, items);
                    continue;
                }

                TryAddJsonGradeRow(row, fallbackYear, fallbackSemester, items);
            }

            return items.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void TryAddJsonGradeRow(
        JsonElement row, int fallbackYear, int fallbackSemester, List<GradeInfo> items)
    {
        if (row.ValueKind != JsonValueKind.Object) return;
        var name = FirstJsonText(row, "kcmc", "KCM", "KCMC", "courseName", "kcm");
        if (name.Length == 0) return;

        var gradeText = FirstJsonText(row, "cj", "ZCJ", "zcj", "XSZCJMC", "courseScore", "cjmc", "grade");
        var credits = FirstJsonDouble(row, "xf", "XF", "credit", "CREDIT") ?? 0;
        var rawGp = FirstJsonDouble(row, "jd", "JD", "gradePoint", "GPA");
        var rawPct = FirstJsonDouble(row, "bfzcj", "BFZCJ") ?? ParsePercentScore(gradeText);
        var gp = rawGp ?? EstimateGradePoint(gradeText, rawPct);

        var termRaw = FirstJsonText(row, "xnxqdm", "XNXQDM", "xnxqmc", "XNXQMC", "zxjxjhm", "academicTerm");
        var (yr, sem) = ParseTermCode(termRaw, fallbackYear, fallbackSemester);
        var explicitYr = FirstJsonInt(row, "xnm", "XNM");
        var explicitSem = FirstJsonInt(row, "xqmmc", "XQMMC");
        if (explicitYr is >= 2000 and <= 2100) yr = explicitYr.Value;
        if (explicitSem is >= 1 and <= 3) sem = explicitSem.Value;

        items.Add(new GradeInfo
        {
            AcademicYear = yr,
            Semester = sem,
            CourseCode = FirstJsonText(row, "kch", "KCH", "kcbh", "KCBH", "courseNumber"),
            CourseName = name,
            CourseNature = FirstJsonText(row, "kcxzmc", "KCXZDM_DISPLAY", "kcdlmc", "courseAttributeName"),
            Credits = credits,
            GradeText = gradeText,
            PercentScore = rawPct,
            GradePoint = gp,
            CreditPoint = FirstJsonDouble(row, "xfjd", "XFJD") ?? Math.Round(credits * gp, 4),
            Assessment = FirstJsonText(row, "khfsmc", "KSLXDM_DISPLAY"),
            ExamNature = FirstJsonText(row, "ksxz", "CXCKDM_DISPLAY"),
            Teacher = FirstJsonText(row, "jsxm", "JSXM", "teacherName"),
            College = FirstJsonText(row, "kkbmmc", "KKDWDM_DISPLAY"),
            CollegeId = FirstJsonText(row, "jg_id"),
            MajorId = FirstJsonText(row, "zyh_id"),
            AdmissionYear = FirstJsonText(row, "njdm_id"),
            IsVoid = FirstJsonText(row, "cjsfzf") == "是",
        });
    }

    private static List<GradeInfo> ParseGradesFromHtmlTables(
        string html, int fallbackYear, int fallbackSemester, out bool matchedStructuredTable)
    {
        matchedStructuredTable = false;
        var items = new List<GradeInfo>();

        foreach (var tableInner in ExtractBalancedTables(html))
        {
            var rows = ExtractTableRows(tableInner);
            if (rows.Count < 2) continue;

            var headerRowIdx = -1;
            var colName = -1;
            var colScore = -1;
            var colCredit = -1;
            var colGp = -1;
            var colTerm = -1;
            var colYear = -1;
            var colSem = -1;
            var colCode = -1;
            var colNature = -1;
            var colAssess = -1;
            var colExamNature = -1;
            var colTeacher = -1;
            var colCollege = -1;

            for (var r = 0; r < Math.Min(10, rows.Count); r++)
            {
                var headers = rows[r];
                var cn = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "courseName", "课程名称", "课程名", "课程"));
                var cs = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "score", "总评成绩", "最终成绩", "总成绩", "成绩", "分数"));
                var cc = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "credit", "学分"));
                if (cn >= 0 && cs >= 0 && (cc >= 0 || FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "gpa", "绩点", "开课学期", "学年学期", "课程编号")) >= 0))
                {
                    headerRowIdx = r;
                    colName = cn;
                    colScore = cs;
                    colCredit = cc;
                    colGp = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "gpa", "绩点", "GPA", "平均学分绩点"));
                    colTerm = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "term", "开课学期", "学年学期", "修读学期"));
                    colYear = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "year", "学年"));
                    colSem = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "semester", "学期"));
                    colCode = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "courseCode", "课程编号", "课程代码", "课号", "课程号"));
                    colNature = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "courseNature", "课程属性", "课程性质", "修读性质", "课程类别"));
                    colAssess = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "assessment", "考核方式", "考试方式"));
                    colExamNature = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "examNature", "成绩标识", "考试性质", "修读方式"));
                    colTeacher = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "teacher", "任课教师", "教师"));
                    colCollege = FindHeaderIndex(headers, AcademicRulesService.MergeHeaderKeywords("grade", "college", "开课学院", "开课单位", "开课部门"));
                    break;
                }
            }

            if (headerRowIdx < 0) continue;
            matchedStructuredTable = true;

            for (var r = headerRowIdx + 1; r < rows.Count; r++)
            {
                var cells = rows[r];
                var courseName = CellAt(cells, colName);
                if (courseName.Length == 0
                    || courseName.Contains("课程名称", StringComparison.Ordinal)
                    || courseName.Contains("合计", StringComparison.Ordinal)
                    || courseName.Contains("总计", StringComparison.Ordinal))
                    continue;

                var gradeText = CellAt(cells, colScore);
                if (gradeText.Length == 0) continue;

                var credits = ParseDoubleOrZero(CellAt(cells, colCredit));
                var percent = ParsePercentScore(gradeText);
                var gpText = CellAt(cells, colGp);
                var gp = double.TryParse(gpText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedGp)
                    ? parsedGp
                    : EstimateGradePoint(gradeText, percent);

                var termText = CellAt(cells, colTerm);
                if (termText.Length == 0 && (colYear >= 0 || colSem >= 0))
                    termText = $"{CellAt(cells, colYear)}-{CellAt(cells, colSem)}";
                var (yr, sem) = ParseTermCode(termText, fallbackYear, fallbackSemester);

                items.Add(new GradeInfo
                {
                    AcademicYear = yr,
                    Semester = sem,
                    CourseCode = CellAt(cells, colCode),
                    CourseName = courseName,
                    CourseNature = CellAt(cells, colNature),
                    Credits = credits,
                    GradeText = gradeText,
                    PercentScore = percent,
                    GradePoint = gp,
                    CreditPoint = Math.Round(credits * gp, 4),
                    Assessment = CellAt(cells, colAssess),
                    ExamNature = CellAt(cells, colExamNature),
                    Teacher = CellAt(cells, colTeacher),
                    College = CellAt(cells, colCollege),
                });
            }
        }

        return items;
    }

    public static AcademicStats ComputeStats(IEnumerable<GradeInfo> grades)
    {
        var valid = grades.Where(item => !item.IsVoid).ToList();
        var earned = valid.Where(item => item.GradePoint > 0 || (item.PercentScore is >= 60)).Sum(item => item.Credits);
        var creditTotal = valid.Where(item => item.Credits > 0).Sum(item => item.Credits);
        var pointTotal = valid.Sum(item => item.CreditPoint);
        var percentages = valid.Where(item => item.PercentScore.HasValue)
            .Select(item => item.PercentScore!.Value).ToList();
        return new AcademicStats
        {
            EarnedCredits = Math.Round(earned, 2),
            WeightedGradePoint = creditTotal > 0 ? Math.Round(pointTotal / creditTotal, 2) : 0,
            AverageScore = percentages.Count > 0 ? Math.Round(percentages.Average(), 2) : 0,
        };
    }

    private static List<GradeInfo> DeduplicateGrades(IEnumerable<GradeInfo> items) =>
        items
            .GroupBy(i => (i.AcademicYear, i.Semester, i.CourseCode, i.CourseName, i.GradeText))
            .Select(g => g.First())
            .ToList();

    private static string DetectGradeHtmlSourceLabel(string? url, string html, bool matchedTable)
    {
        var u = url ?? string.Empty;
        if (u.Contains("/jsxsd/", StringComparison.OrdinalIgnoreCase) || html.Contains("jsxsd", StringComparison.OrdinalIgnoreCase))
            return "强智教务成绩单";
        if (u.Contains("/eams/", StringComparison.OrdinalIgnoreCase) || html.Contains("eams", StringComparison.OrdinalIgnoreCase))
            return "树维 EAMS 成绩单";
        if (u.Contains("jwglxt", StringComparison.OrdinalIgnoreCase) || u.Contains("cjcx_", StringComparison.OrdinalIgnoreCase))
            return "正方教务成绩单";
        return matchedTable ? "通用教务表格识别" : "网页表格识别";
    }

    // =========================================================================
    // 公共解析辅助工具
    // =========================================================================

    private static readonly Regex TableTagRegex = new(@"</?table\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RowRegex = new(@"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CellRegex = new(@"<t[hd]\b[^>]*>([\s\S]*?)</t[hd]>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 栈式提取平衡的 <c>&lt;table&gt;...&lt;/table&gt;</c> 内部 HTML（最内层优先），
    /// 避免外层布局表把内层成绩/考试表格截断。
    /// </summary>
    internal static List<string> ExtractBalancedTables(string html)
    {
        var results = new List<string>();
        if (string.IsNullOrEmpty(html)) return results;

        var openStack = new Stack<int>();
        foreach (Match m in TableTagRegex.Matches(html))
        {
            if (m.Value.StartsWith("</", StringComparison.Ordinal))
            {
                if (openStack.Count > 0)
                {
                    var contentStart = openStack.Pop();
                    if (m.Index >= contentStart)
                        results.Add(html[contentStart..m.Index]);
                }
            }
            else
            {
                openStack.Push(m.Index + m.Length);
            }
        }
        return results;
    }

    private static List<List<string>> ExtractTableRows(string tableInnerHtml)
    {
        var rows = new List<List<string>>();
        foreach (Match rm in RowRegex.Matches(tableInnerHtml))
        {
            var cells = new List<string>();
            foreach (Match cm in CellRegex.Matches(rm.Groups[1].Value))
                cells.Add(StripHtml(cm.Groups[1].Value));
            if (cells.Count > 0) rows.Add(cells);
        }
        return rows;
    }

    private static int FindHeaderIndex(IReadOnlyList<string> headers, params string[] keywords)
    {
        // 先做精确匹配，避免左侧「成绩标识」「课程编号」误命中「成绩」「课程」。
        foreach (var kw in keywords)
        {
            for (var i = 0; i < headers.Count; i++)
            {
                if (string.Equals(headers[i].Trim(), kw, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        foreach (var kw in keywords)
        {
            for (var i = 0; i < headers.Count; i++)
            {
                if (headers[i].Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static string CellAt(IReadOnlyList<string> cells, int index) =>
        index >= 0 && index < cells.Count ? cells[index] : string.Empty;

    private static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var noTags = Regex.Replace(html, @"<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(noTags).Replace('\u00A0', ' ');
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    internal static (int Year, int Semester) ParseTermCode(string? raw, int fallbackYear, int fallbackSemester)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (fallbackYear, fallbackSemester);
        var s = raw.Trim();

        // 形如 2025-2026-1 / 2025-2026-2 / 2025-2026学年第一学期
        var m = Regex.Match(s, @"(20\d{2})\s*[-–~]\s*(20\d{2})\D*([123一二三秋春夏])");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var yr))
        {
            var sem = m.Groups[3].Value switch
            {
                "1" or "一" or "秋" => 1,
                "2" or "二" or "春" => 2,
                "3" or "三" or "夏" => 3,
                _ => fallbackSemester,
            };
            return (yr, sem);
        }

        // 形如 202501 / 202502
        var m6 = Regex.Match(s, @"^(20\d{2})0?([123])$");
        if (m6.Success && int.TryParse(m6.Groups[1].Value, out var yr6) && int.TryParse(m6.Groups[2].Value, out var sem6))
            return (yr6, sem6);

        // 形如 2025-1 / 2025-2 / 2025秋（独立学年+学期列拼出的单年格式）
        var mSingle = Regex.Match(s, @"^(20\d{2})\s*[-–~/]?\s*([123一二三秋春夏])$");
        if (mSingle.Success && int.TryParse(mSingle.Groups[1].Value, out var yrS))
        {
            var semS = mSingle.Groups[2].Value switch
            {
                "1" or "一" or "秋" => 1,
                "2" or "二" or "春" => 2,
                "3" or "三" or "夏" => 3,
                _ => fallbackSemester,
            };
            return (yrS, semS);
        }

        return (fallbackYear, fallbackSemester);
    }

    private static double? ParsePercentScore(string? gradeText)
    {
        var s = (gradeText ?? string.Empty).Trim();
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            return num;
        return s switch
        {
            "优秀" or "优" or "A+" or "A" => 95,
            "良好" or "良" or "A-" or "B+" or "B" => 85,
            "中等" or "中" or "B-" or "C+" or "C" => 75,
            "及格" or "合格" or "通过" or "P" or "D" => 65,
            "不及格" or "不合格" or "未通过" or "F" => 0,
            _ => null,
        };
    }

    private static double EstimateGradePoint(string? gradeText, double? percentScore)
    {
        var s = (gradeText ?? string.Empty).Trim();
        if (s is "不及格" or "不合格" or "未通过" or "缺考" or "缓考" or "F") return 0;
        if (percentScore is { } pct)
            return pct >= 60 ? Math.Round(Math.Max(1.0, (pct - 50.0) / 10.0), 2) : 0;
        return 0;
    }

    private static double ParseDoubleOrZero(string s) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    private static bool TryFindNestedArray(JsonElement root, string[] path, out JsonElement array)
    {
        array = default;
        var cur = root;
        foreach (var key in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(key, out cur))
                return false;
        }
        if (cur.ValueKind != JsonValueKind.Array) return false;
        array = cur;
        return true;
    }

    private static bool TryFindFirstDatasRows(JsonElement root, out JsonElement array)
    {
        array = default;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("datas", out var datas)
            || datas.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var prop in datas.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object
                && prop.Value.TryGetProperty("rows", out var rows)
                && rows.ValueKind == JsonValueKind.Array)
            {
                array = rows;
                return true;
            }
        }
        return false;
    }

    private static string FirstJsonText(JsonElement row, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!row.TryGetProperty(k, out var v)) continue;
            if (v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            else if (v.ValueKind == JsonValueKind.Number)
            {
                return v.GetRawText();
            }
        }
        return string.Empty;
    }

    private static double? FirstJsonDouble(JsonElement row, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!row.TryGetProperty(k, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
            if (v.ValueKind == JsonValueKind.String
                && double.TryParse(v.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                return d;
        }
        return null;
    }

    private static int? FirstJsonInt(JsonElement row, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!row.TryGetProperty(k, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
            if (v.ValueKind == JsonValueKind.String
                && int.TryParse(v.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out i))
                return i;
        }
        return null;
    }
}
