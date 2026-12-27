using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

public static class ExamService
{
    public const string ExamPagePath = "/kwgl/kscx_cxXsksxxIndex.html";
    private const string ExamPageUrl = ExamPagePath + "?gnmkdm=N358105&layout=default";
    private const string ExamQueryPath = ExamPagePath + "?doType=query&gnmkdm=N358105";
    private const int PageSize = 100;
    private const int MaxPages = 100;

    internal sealed record ExamQueryPage(
        IReadOnlyList<ExamInfo> Items, int TotalCount, int TotalPages, int CurrentPage);

    public static string BuildExamPageUrl(string loginUrl)
    {
        var baseUri = new Uri(loginUrl);
        var prefix = UniversalAcademicParser.ExtractZhengfangContextPrefix(loginUrl);
        return $"{baseUri.GetLeftPart(UriPartial.Authority)}{prefix}{ExamPageUrl}";
    }

    public static bool IsExamPage(Uri? uri) =>
        uri?.AbsolutePath.EndsWith(ExamPagePath, StringComparison.OrdinalIgnoreCase) == true;

    internal static string SemesterCode(int semester) => semester switch
    {
        1 => "3",
        2 => "12",
        3 => "16",
        _ => throw new ArgumentOutOfRangeException(nameof(semester)),
    };

    public static async Task<ExamFetchResult> FetchExamsAsync(
        JwWebViewHandle dialog,
        PageReadyGate pageGate,
        int academicYear,
        int semester,
        TimeSpan? timeout = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (academicYear is < 2000 or > 2100)
            return new ExamFetchResult(false, "学年应在 2000–2100 之间", []);
        if (semester is < 1 or > 3)
            return new ExamFetchResult(false, "学期应在 1–3 之间", []);

        var deadline = DateTimeOffset.Now + (timeout ?? TimeSpan.FromMinutes(2));

        // 0. 优先匹配热更新资源包中的该校专属考试提取脚本（免发版热适配）
        var currentUrl = await JwCaptureService.TryEvalAsync(dialog, JwCaptureService.BuildUrlCaptureScript(), ct).ConfigureAwait(true) ?? string.Empty;
        if (AcademicRulesService.FindAcademicScriptForUrl(currentUrl) is { ExamScript.Length: > 0 } hotRule)
        {
            progress?.Report($"正在运行「{hotRule.SchoolName}」热更新考试适配脚本…");
            var wrapped = "(function(){ try { var r = (function(){\n" + hotRule.ExamScript + "\n})(); return typeof r === 'string' ? r : JSON.stringify(r ?? []); } catch (e) { return ''; } })()";
            var rawJson = await JwCaptureService.TryEvalAsync(dialog, wrapped, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                var parsedHot = UniversalAcademicParser.ParseExamsAuto(currentUrl, rawJson, academicYear, semester);
                if (parsedHot.Items.Count > 0)
                {
                    JwCaptureService.Log($"exam: 热更新脚本 [{hotRule.Id}] 获取 {parsedHot.Items.Count} 场考试");
                    return new ExamFetchResult(true,
                        $"已通过热更新适配（{hotRule.SchoolName}）获取 {parsedHot.Items.Count} 场考试",
                        parsedHot.Items);
                }
            }
        }

        // 1. 先检查当前页是否已经是正方考试接口页；如果不是，先尝试通用 HTML/iframe 表头语义识别（支持强智/树维/金智/青果/任意教务）！
        var currentPath = Uri.TryCreate(currentUrl, UriKind.Absolute, out var curUri) ? curUri.AbsolutePath : string.Empty;
        var isZhengfangExam = currentPath.EndsWith(ExamPagePath, StringComparison.OrdinalIgnoreCase);

        if (!isZhengfangExam)
        {
            progress?.Report("正在识别当前页面考试安排表…");
            var (deepUrl, deepHtml) = await JwCaptureService.CaptureDeepPageAsync(dialog, pageGate, ct).ConfigureAwait(true);
            var generic = UniversalAcademicParser.ParseExamsAuto(deepUrl, deepHtml, academicYear, semester);
            if (generic.Items.Count > 0)
            {
                JwCaptureService.Log($"exam: 通用解析 [{generic.SourceLabel}] 获取 {generic.Items.Count} 场考试");
                return new ExamFetchResult(true,
                    $"已识别{generic.SourceLabel}，获取 {generic.Items.Count} 场考试",
                    generic.Items);
            }

            return new ExamFetchResult(false,
                "未在当前页识别到考试安排表。请先在教务窗口登录并进入「考试安排 / 考试信息查询」页面后，再点悬浮球或下方按钮。",
                []);
        }

        var contextPrefix = UniversalAcademicParser.ExtractZhengfangContextPrefix(currentUrl);
        JwCaptureService.Log($"exam: 正方页面就绪（prefix='{contextPrefix}'），开始读取 {academicYear} 学年第 {semester} 学期");
        var allItems = new List<ExamInfo>();
        var totalPages = 1;
        var apiFailed = false;
        for (var page = 1; page <= totalPages && page <= MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(totalPages > 1 ? $"正在读取第 {page}/{totalPages} 页考试信息…" : "正在读取考试信息…");
            var json = await FetchPageAsync(dialog, pageGate, academicYear, semester, page, contextPrefix, deadline, ct)
                .ConfigureAwait(true);
            if (json is null)
            {
                apiFailed = true;
                break;
            }

            ExamQueryPage parsed;
            try
            {
                parsed = ParsePage(json, academicYear, semester);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                apiFailed = true;
                break;
            }

            allItems.AddRange(parsed.Items);
            totalPages = parsed.TotalPages;
        }

        // 若正方 JSON 接口因学校定制菜单码/权限失败，自动降级为当前页 HTML 表格语义识别兜底
        if (apiFailed && allItems.Count == 0)
        {
            var (deepUrl, deepHtml) = await JwCaptureService.CaptureDeepPageAsync(dialog, pageGate, ct).ConfigureAwait(true);
            var fallback = UniversalAcademicParser.ParseExamsAuto(deepUrl, deepHtml, academicYear, semester);
            if (fallback.Items.Count > 0)
                return new ExamFetchResult(true, $"已通过{fallback.SourceLabel}获取 {fallback.Items.Count} 场考试", fallback.Items);
            return new ExamFetchResult(false, "考试信息读取失败，请确认教务登录状态并已点击「查询」后重试", []);
        }

        var items = allItems
            .GroupBy(item => (item.CourseCode, item.ExamName, item.StartAt, item.Location, item.SeatNumber))
            .Select(group => group.First())
            .OrderBy(item => item.StartAt)
            .ThenBy(item => item.CourseName)
            .ToList();
        var termText = $"{academicYear}-{academicYear + 1} 学年第 {semester} 学期";
        return new ExamFetchResult(true,
            items.Count == 0 ? $"{termText}暂无考试安排" : $"已获取 {items.Count} 场考试（{termText}）",
            items);
    }

    private static async Task<string?> FetchPageAsync(
        JwWebViewHandle dialog,
        PageReadyGate pageGate,
        int academicYear,
        int semester,
        int page,
        string contextPrefix,
        DateTimeOffset deadline,
        CancellationToken ct)
    {
        if (!pageGate.HasCompletedNavigation) return null;
        var started = await JwCaptureService.TryEvalAsync(
            dialog, BuildFetchScript(academicYear, semester, page, contextPrefix), ct).ConfigureAwait(true);
        if (started is null)
        {
            JwCaptureService.Log($"exam: 第 {page} 页请求脚本启动失败");
            return null;
        }

        while (DateTimeOffset.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct).ConfigureAwait(true);
            if (!pageGate.HasCompletedNavigation) return null;
            var raw = await JwCaptureService.TryEvalAsync(dialog, ReadFetchResultScript, ct).ConfigureAwait(true);
            if (string.IsNullOrEmpty(raw)) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                var ok = root.GetProperty("ok").GetBoolean();
                var status = root.GetProperty("status").GetInt32();
                var text = root.GetProperty("text").GetString() ?? string.Empty;
                JwCaptureService.Log($"exam: 第 {page} 页 HTTP {status}，ok={ok}，返回 {text.Length} 字符");
                return ok ? text : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                JwCaptureService.Log($"exam: 第 {page} 页结果外壳无法解析：{ex.GetType().Name}");
                return null;
            }
        }
        JwCaptureService.Log($"exam: 第 {page} 页请求超时");
        return null;
    }

    internal static string BuildFetchScript(int academicYear, int semester, int page, string? contextPrefix = null)
    {
        var endpointJson = JsonSerializer.Serialize(
            $"{contextPrefix ?? string.Empty}{ExamQueryPath}",
            AppJsonContext.Default.String);
        return $$"""
        (()=>{
          var p=new URLSearchParams();
          p.set('xnm','{{academicYear}}');
          p.set('xqm','{{SemesterCode(semester)}}');
          p.set('ksmcdmb_id','');
          p.set('kch','');p.set('kc','');p.set('ksrq','');p.set('kkbm_id','');
          p.set('_search','false');p.set('nd',String(Date.now()));
          p.set('queryModel.showCount','{{PageSize}}');
          p.set('queryModel.currentPage','{{page}}');
          p.set('queryModel.sortName',' ');p.set('queryModel.sortOrder','asc');
          p.set('time','{{page}}');
          window.__utExamPage={done:false,ok:false,status:0,text:''};
          fetch({{endpointJson}},{
            method:'POST',credentials:'same-origin',
            headers:{'Content-Type':'application/x-www-form-urlencoded;charset=UTF-8','X-Requested-With':'XMLHttpRequest'},
            body:p.toString()
          }).then(function(r){return r.text().then(function(t){
            window.__utExamPage={done:true,ok:r.ok,status:r.status,text:t};
          });}).catch(function(e){
            window.__utExamPage={done:true,ok:false,status:0,text:String(e)};
          });
          return 'started';
        })()
        """;
    }

    private const string ReadFetchResultScript = """
        (()=>{
          var r=window.__utExamPage;
          if(!r||!r.done)return '';
          window.__utExamPage=null;
          return JSON.stringify(r);
        })()
        """;

    internal static ExamQueryPage ParsePage(string json, int academicYear, int semester)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var items = new List<ExamInfo>();
        if (root.TryGetProperty("items", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var courseName = Text(row, "kcmc");
                if (courseName.Length == 0 || !TryParseExamTime(Text(row, "kssj"), out var start, out var end))
                    continue;
                items.Add(new ExamInfo
                {
                    AcademicYear = academicYear,
                    Semester = semester,
                    CourseName = courseName,
                    CourseCode = Text(row, "kch"),
                    ExamName = Text(row, "ksmc"),
                    ExamMethod = Text(row, "ksfs"),
                    Location = Text(row, "cdmc"),
                    Campus = Text(row, "cdxqmc") is { Length: > 0 } campus ? campus : Text(row, "xqmc"),
                    SeatNumber = Text(row, "zwh"),
                    TeachingClass = Text(row, "jxbmc"),
                    College = Text(row, "kkxy"),
                    RetakeFlag = Text(row, "cxbj"),
                    Remark = Text(row, "bz"),
                    StartAt = start,
                    EndAt = end,
                });
            }
        }

        return new ExamQueryPage(items,
            Int(root, "totalCount", items.Count),
            Int(root, "totalPage", 1),
            Int(root, "currentPage", 1));
    }

    internal static bool TryParseExamTime(string raw, out DateTime start, out DateTime end)
    {
        start = default;
        end = default;
        var match = Regex.Match(raw.Trim(),
            @"^(\d{4}-\d{2}-\d{2})\((\d{2}:\d{2})-(\d{2}:\d{2})\)$");
        if (!match.Success) return false;
        if (!DateTime.TryParseExact(match.Groups[1].Value + " " + match.Groups[2].Value,
                "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
            return false;
        if (!DateTime.TryParseExact(match.Groups[1].Value + " " + match.Groups[3].Value,
                "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
            return false;
        return start < end;
    }

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static int Int(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return fallback;
    }
}
