using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using UniversityTodos.Models;

namespace UniversityTodos.Services;

public static class WaterService
{
    public const string WaterPageUrl =
        "https://mapp.zcst.edu.cn/_web/_apps/lightapp/waterCharges/mobile/permit/pc/pub/index.jsp";

    private static string BuildLatestPageScript(string? account, string? password)
    {
        var accountJson = JsonSerializer.Serialize(account ?? string.Empty, AppJsonContext.Default.String);
        var passwordJson = JsonSerializer.Serialize(password ?? string.Empty, AppJsonContext.Default.String);
        return $$"""
            (()=>{
              if(location.host==='sos.zcst.edu.cn' && {{accountJson}}.length>0 && !window.__utWaterCredentialSubmitted){
                var a=document.querySelector('input[placeholder="请输入学工号"]');
                var p=document.querySelector('input[placeholder="请输入密码"]');
                if(a&&p){
                  a.value={{accountJson}};
                  p.value={{passwordJson}};
                  a.dispatchEvent(new Event('input',{bubbles:true}));
                  p.dispatchEvent(new Event('input',{bubbles:true}));
                  var b=Array.from(document.querySelectorAll('button')).find(x=>(x.textContent||'').includes('登'));
                  if(b){window.__utWaterCredentialSubmitted=true;b.click();return 'credentials';}
                }
              }
              if(location.host!=='mapp.zcst.edu.cn') return '';
              var rows=document.querySelectorAll('table tbody tr');
              if(rows.length===0) return '';
              if(!window.__utWaterLatest){
                var target=null,max=0;
                document.querySelectorAll('.paginate_button, .pagination a, .pagination button, ul.pagination li a').forEach(function(a){
                  var n=parseInt((a.textContent||'').trim(),10);
                  if(Number.isFinite(n)&&n>max){max=n;target=a;}
                });
                window.__utWaterLatest=Date.now();
                if(target) target.click();
                return 'paging';
              }
              if(Date.now()-window.__utWaterLatest<1200) return 'waiting';
              return 'ready';
            })()
            """;
    }

    private const string ReadTableScript = """
        (()=>JSON.stringify(Array.from(document.querySelectorAll('table tbody tr')).map(
          r=>Array.from(r.cells).map(c=>(c.innerText||'').trim()))))()
        """;

    /// <summary>
    /// 若水费页面采用客户端 DataTables（全部历史行已在前端内存缓存），一次性读取所有行，免去逐页点击。
    /// 若为服务端分页或无 DataTables 实例，返回空串由调用方回落逐页回翻。
    /// </summary>
    private const string ReadAllDataTableRowsScript = """
        (()=>{
          try{
            if(window.jQuery){
              var tables=jQuery('table').filter(function(){return jQuery(this).find('tbody tr').length>0;});
              if(tables.length>0 && jQuery.fn && jQuery.fn.DataTable && jQuery.fn.DataTable.isDataTable(tables[0])){
                var dt=jQuery(tables[0]).DataTable();
                var domCount=jQuery(tables[0]).find('tbody tr').length;
                var nodes=dt.rows().nodes();
                if(nodes && nodes.length>domCount){
                  var out=[];
                  for(var i=0;i<nodes.length;i++){
                    var cells=nodes[i].cells;
                    if(!cells || cells.length<7) continue;
                    out.push(Array.from(cells).map(function(c){return (c.innerText||c.textContent||'').trim();}));
                  }
                  if(out.length>domCount) return JSON.stringify(out);
                }
                var data=dt.rows().data();
                if(data && data.length>domCount){
                  var arr=[];
                  for(var j=0;j<data.length;j++){
                    var row=data[j];
                    if(Array.isArray(row) && row.length>=7){
                      arr.push(row.map(function(x){return String(x==null?'':x).replace(/<[^>]*>/g,'').trim();}));
                    }
                  }
                  if(arr.length>domCount) return JSON.stringify(arr);
                }
              }
            }
          }catch(e){}
          return '';
        })()
        """;

    private const string PreviousPageScript = """
        (()=>{
          var allBtns=Array.from(document.querySelectorAll('.paginate_button, .pagination a, .pagination button, ul.pagination li a'));
          var active=allBtns.find(function(a){
            var p=a.parentElement;
            return a.classList.contains('current')
              || a.classList.contains('active')
              || a.getAttribute('aria-current')==='page'
              || (p && p.classList && p.classList.contains('active'));
          });
          var curNum=active ? parseInt((active.textContent||'').trim(),10) : NaN;
          if(Number.isFinite(curNum)){
            if(curNum<=1) return 'done';
            var prevNumBtn=allBtns.find(function(a){
              return parseInt((a.textContent||'').trim(),10)===curNum-1;
            });
            if(prevNumBtn){prevNumBtn.click();return 'previous';}
          }
          var target=allBtns.find(function(a){
            var p=a.parentElement;
            var text=(a.textContent||'').trim();
            var isPrev=a.classList.contains('previous')
              || (p && p.classList && p.classList.contains('previous'))
              || text==='<' || text==='‹' || text==='«' || text==='上一页';
            if(!isPrev) return false;
            var disabled=a.disabled
              || a.classList.contains('disabled')
              || a.getAttribute('aria-disabled')==='true'
              || (p && p.classList && p.classList.contains('disabled'));
            return !disabled;
          });
          if(!target) return 'done';
          target.click();
          return 'previous';
        })()
        """;

    public static async Task<IReadOnlyList<WaterBill>?> WaitForLatestAsync(
        NativeWebView webView,
        IProgress<string>? progress = null,
        TimeSpan? timeout = null,
        string? account = null,
        string? password = null,
        bool navigate = true,
        PageReadyGate? pageGate = null,
        DateOnly? semesterStart = null,
        DateOnly? semesterEnd = null,
        bool includeHistory = false,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.Now + (timeout ?? TimeSpan.FromMinutes(5));
        if (navigate)
        {
            try
            {
                webView.Navigate(new Uri(WaterPageUrl));
            }
            catch (Exception)
            {
                return null;
            }
        }

        var pendingAccount = account;
        var pendingPassword = password;
        var loginHintShown = false;
        var firstPoll = true;
        var pollInterval = TimeSpan.FromMilliseconds(250);
        while (DateTimeOffset.Now < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!firstPoll) await Task.Delay(pollInterval, ct).ConfigureAwait(true);
            firstPoll = false;
            if (pageGate is { HasCompletedNavigation: false }) continue;
            string? state;
            try
            {
                state = await webView.InvokeScript(BuildLatestPageScript(pendingAccount, pendingPassword)).ConfigureAwait(true);
            }
            catch (Exception)
            {
                continue;
            }

            var normalized = state?.Trim().Trim('"');
            if (normalized == "credentials")
            {
                // 凭据已提交后立即清空，后续轮询不再把明文密码反复拼进 JS 跨进程传递。
                pendingAccount = null;
                pendingPassword = null;
                progress?.Report("正在提交统一身份认证…");
                continue;
            }
            if (string.IsNullOrEmpty(normalized))
            {
                if (!loginHintShown)
                {
                    progress?.Report("请在学校统一身份认证页面完成登录，成功后自动读取水费");
                    loginHintShown = true;
                }
                continue;
            }

            if (normalized != "ready")
            {
                progress?.Report("正在读取最近一期水费账单…");
                continue;
            }

            try
            {
                // 优先尝试直接从前端 DataTables 内存读取全部历史行（客户端分页时 1 次拿全 110+ 条）。
                if (includeHistory || semesterStart is not null)
                {
                    var allRaw = await webView.InvokeScript(ReadAllDataTableRowsScript).ConfigureAwait(true);
                    var directAll = ParseTablePageJson(allRaw);
                    if (directAll.Count > 0)
                    {
                        var mergedDirect = MergeBills(directAll);
                        return includeHistory
                            ? mergedDirect
                            : FilterBySemester(mergedDirect, semesterStart, semesterEnd);
                    }
                }

                var raw = await webView.InvokeScript(ReadTableScript).ConfigureAwait(true);
                if (!includeHistory)
                {
                    if (semesterStart is null)
                    {
                        var bills = ParseTableJson(raw);
                        if (bills.Count > 0) return bills;
                        continue;
                    }

                    // 已配置学期开始日时：从尾页开始收集本学期全部月份，必要时自动回翻一页避免截断本学期账单。
                    var termBills = ParseTablePageJson(raw).ToList();
                    if (termBills.Count == 0) continue;
                    var prevKey = PageSignature(termBills);
                    for (var page = 1; page < 20 && DateTimeOffset.Now < deadline; page++)
                    {
                        var oldestOnPage = termBills
                            .Select(b => DateOnly.TryParse(b.EndDate, out var d) ? (DateOnly?)d : null)
                            .Where(d => d.HasValue)
                            .Min();
                        if (oldestOnPage is { } minDate && minDate < semesterStart.Value) break;

                        progress?.Report($"正在读取本学期水费账单，已收集 {termBills.Count} 条…");
                        var previous = await ReadPreviousPageAsync(webView, raw, prevKey, deadline, ct).ConfigureAwait(true);
                        if (previous is not { } previousPage) break;
                        raw = previousPage.Raw;
                        prevKey = PageSignature(previousPage.Bills);
                        termBills.AddRange(previousPage.Bills);
                    }
                    return FilterBySemester(MergeBills(termBills), semesterStart, semesterEnd);
                }

                var allBills = ParseTablePageJson(raw).ToList();
                if (allBills.Count == 0) continue;
                var lastSig = PageSignature(allBills);
                for (var page = 1; page < 120 && DateTimeOffset.Now < deadline; page++)
                {
                    progress?.Report($"正在读取往期水费账单，已收集 {allBills.Count} 条…");
                    var previous = await ReadPreviousPageAsync(webView, raw, lastSig, deadline, ct).ConfigureAwait(true);
                    if (previous is not { } previousPage) break;
                    raw = previousPage.Raw;
                    lastSig = PageSignature(previousPage.Bills);
                    allBills.AddRange(previousPage.Bills);
                }
                return MergeBills(allBills);
            }
            catch (Exception)
            {
                // 表格尚未稳定时下一轮重试。
            }
        }

        progress?.Report("水费查询超时，请检查统一认证是否完成");
        return null;
    }

    private static string PageSignature(IReadOnlyList<WaterBill> bills) =>
        string.Join("|", bills.Select(b => $"{b.Sequence}:{b.WaterType}:{b.EndDate}"));

    private static async Task<(string Raw, IReadOnlyList<WaterBill> Bills)?> ReadPreviousPageAsync(
        NativeWebView webView, string? previousRaw, string previousSignature, DateTimeOffset deadline, CancellationToken ct)
    {
        string? state;
        try
        {
            state = await webView.InvokeScript(PreviousPageScript).ConfigureAwait(true);
        }
        catch (Exception)
        {
            return null;
        }
        if (state?.Trim().Trim('"') != "previous") return null;

        var pageDeadline = DateTimeOffset.Now + TimeSpan.FromSeconds(6);
        if (pageDeadline > deadline) pageDeadline = deadline;
        while (DateTimeOffset.Now < pageDeadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(220, ct).ConfigureAwait(true);
            try
            {
                var raw = await webView.InvokeScript(ReadTableScript).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(raw) || raw == previousRaw) continue;
                var bills = ParseTablePageJson(raw);
                if (bills.Count > 0 && PageSignature(bills) != previousSignature)
                    return (raw, bills);
            }
            catch (Exception)
            {
                return null;
            }
        }
        return null;
    }

    internal static IReadOnlyList<WaterBill> FilterBySemester(
        IReadOnlyList<WaterBill> bills, DateOnly? semesterStart, DateOnly? semesterEnd)
    {
        if (semesterStart is null) return bills;
        return bills.Where(bill =>
            DateOnly.TryParse(bill.EndDate, out var billEnd)
            && billEnd >= semesterStart.Value
            && (semesterEnd is null || billEnd <= semesterEnd.Value)).ToList();
    }

    internal static IReadOnlyList<WaterBill> FilterHistoryBySemester(
        IReadOnlyList<WaterBill> bills, DateOnly? semesterStart)
    {
        if (semesterStart is not null)
        {
            return bills.Where(bill =>
                DateOnly.TryParse(bill.EndDate, out var billEnd)
                && billEnd < semesterStart.Value).ToList();
        }

        // 未设置学期第一周周一时，不再直接返回空：以最新抄表所在月份作为当期，其余更早月份全部归入历史。
        var merged = MergeBills(bills);
        var latestMonth = merged
            .Select(ResolveBillMonth)
            .Where(m => m.HasValue)
            .Select(m => m!.Value)
            .DefaultIfEmpty()
            .Max();
        if (latestMonth == default) return [];
        return merged.Where(bill =>
            ResolveBillMonth(bill) is { } m
            && (m.Year < latestMonth.Year || (m.Year == latestMonth.Year && m.Month < latestMonth.Month)))
            .ToList();
    }

    /// <summary>
    /// 按学期边界（或未设学期边界时按最新账单月份）将水费账单拆分为「当期/本学期」与「往期历史」。
    /// </summary>
    internal static (List<WaterBill> Current, List<WaterBill> History) SplitCurrentAndHistory(
        IEnumerable<WaterBill> bills, DateOnly? semesterStart, DateOnly? semesterEnd = null)
    {
        var merged = MergeBills(bills);
        if (merged.Count == 0) return ([], []);

        if (semesterStart is not null)
        {
            var current = FilterBySemester(merged, semesterStart, semesterEnd).ToList();
            var history = FilterHistoryBySemester(merged, semesterStart).ToList();
            return (current, history);
        }

        var latestMonth = merged
            .Select(ResolveBillMonth)
            .Where(m => m.HasValue)
            .Select(m => m!.Value)
            .DefaultIfEmpty()
            .Max();
        if (latestMonth == default) return (merged.ToList(), []);

        var latest = merged.Where(b => ResolveBillMonth(b) == latestMonth).ToList();
        var earlier = merged.Where(b =>
            ResolveBillMonth(b) is { } m
            && (m.Year < latestMonth.Year || (m.Year == latestMonth.Year && m.Month < latestMonth.Month)))
            .ToList();
        return (latest, earlier);
    }

    internal static (int Year, int Month)? ResolveBillMonth(WaterBill bill)
    {
        if (DateOnly.TryParse(bill.EndDate, out var end)) return (end.Year, end.Month);
        if (DateOnly.TryParse(bill.StartDate, out var start)) return (start.Year, start.Month);
        return null;
    }

    /// <summary>
    /// 将水费账单严格按归属月份（<c>yyyy年MM月</c>）归组聚合，并按月份由近到远倒序排列。
    /// </summary>
    internal static List<WaterMonthlySummary> GroupByMonth(IEnumerable<WaterBill> bills)
    {
        var merged = MergeBills(bills);
        return merged
            .Select(b => (Bill: b, Month: ResolveBillMonth(b)))
            .Where(x => x.Month.HasValue)
            .GroupBy(x => x.Month!.Value)
            .OrderByDescending(g => g.Key.Year)
            .ThenByDescending(g => g.Key.Month)
            .Select(g =>
            {
                var monthBills = g.Select(x => x.Bill)
                    .OrderBy(b => b.WaterType == "冷水" ? 0 : 1)
                    .ThenBy(b => b.Sequence)
                    .ToList();

                var coldBills = monthBills.Where(b => b.WaterType.Contains("冷", StringComparison.Ordinal)).ToList();
                var hotBills = monthBills.Where(b => b.WaterType.Contains("热", StringComparison.Ordinal)).ToList();
                var otherBills = monthBills.Where(b => !b.WaterType.Contains("冷", StringComparison.Ordinal)
                    && !b.WaterType.Contains("热", StringComparison.Ordinal)).ToList();

                double? coldUsage = coldBills.Count > 0 ? Math.Round(coldBills.Sum(b => b.Usage), 2) : null;
                double? coldFee = coldBills.Count > 0 ? Math.Round(coldBills.Sum(b => b.Fee), 2) : null;
                double? hotUsage = hotBills.Count > 0 ? Math.Round(hotBills.Sum(b => b.Usage), 2) : null;
                double? hotFee = hotBills.Count > 0 ? Math.Round(hotBills.Sum(b => b.Fee), 2) : null;

                var parts = new List<string>();
                if (coldUsage.HasValue && coldFee.HasValue)
                    parts.Add($"冷水 {coldUsage.Value:0.##} m³ (¥{coldFee.Value:F2})");
                if (hotUsage.HasValue && hotFee.HasValue)
                    parts.Add($"热水 {hotUsage.Value:0.##} m³ (¥{hotFee.Value:F2})");
                foreach (var other in otherBills)
                    parts.Add($"{other.WaterType} {other.Usage:0.##} m³ (¥{other.Fee:F2})");

                var minStart = monthBills
                    .Select(b => (Raw: b.StartDate, Parsed: DateOnly.TryParse(b.StartDate, out var d) ? (DateOnly?)d : null))
                    .Where(x => x.Parsed.HasValue)
                    .OrderBy(x => x.Parsed!.Value)
                    .FirstOrDefault().Raw ?? monthBills[0].StartDate;
                var maxEnd = monthBills
                    .Select(b => (Raw: b.EndDate, Parsed: DateOnly.TryParse(b.EndDate, out var d) ? (DateOnly?)d : null))
                    .Where(x => x.Parsed.HasValue)
                    .OrderByDescending(x => x.Parsed!.Value)
                    .FirstOrDefault().Raw ?? monthBills[0].EndDate;

                return new WaterMonthlySummary
                {
                    Year = g.Key.Year,
                    Month = g.Key.Month,
                    YearMonth = $"{g.Key.Year:D4}-{g.Key.Month:D2}",
                    MonthLabel = $"{g.Key.Year}年{g.Key.Month:D2}月",
                    PeriodText = string.IsNullOrWhiteSpace(minStart) && string.IsNullOrWhiteSpace(maxEnd)
                        ? string.Empty
                        : $"{minStart} – {maxEnd}",
                    RoomNumber = monthBills.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.RoomNumber))?.RoomNumber ?? string.Empty,
                    TotalUsage = Math.Round(monthBills.Sum(b => b.Usage), 2),
                    TotalFee = Math.Round(monthBills.Sum(b => b.Fee), 2),
                    ColdUsage = coldUsage,
                    ColdFee = coldFee,
                    HotUsage = hotUsage,
                    HotFee = hotFee,
                    DetailText = string.Join(" · ", parts),
                    Bills = monthBills,
                };
            })
            .ToList();
    }

    internal static IReadOnlyList<WaterBill> MergeBills(IEnumerable<WaterBill> bills)
    {
        return bills
            .GroupBy(bill => (bill.Sequence, bill.WaterType, bill.StartDate, bill.EndDate))
            .Select(group => group.First())
            .OrderByDescending(bill =>
                DateOnly.TryParse(bill.EndDate, out var endDate) ? endDate : DateOnly.MinValue)
            .ThenBy(bill => bill.WaterType == "冷水" ? 0 : 1)
            .ThenBy(bill => bill.Sequence)
            .ToList();
    }

    public static IReadOnlyList<WaterBill> ParseTableJson(string? scriptResult)
    {
        var bills = ParseTablePageJson(scriptResult);
        if (bills.Count == 0) return [];
        var latestDate = bills.Max(b => b.EndDate)!;
        return bills
            .Where(b => b.EndDate == latestDate)
            .OrderBy(b => b.WaterType == "冷水" ? 0 : 1)
            .ThenBy(b => b.Sequence)
            .ToList();
    }

    internal static IReadOnlyList<WaterBill> ParseTablePageJson(string? scriptResult)
    {
        if (string.IsNullOrWhiteSpace(scriptResult)) return [];
        var json = scriptResult;
        if (json.StartsWith('"'))
        {
            using var unwrapDoc = JsonDocument.Parse(json);
            json = unwrapDoc.RootElement.GetString() ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(json)) return [];

        using var doc = JsonDocument.Parse(json);
        var bills = new List<WaterBill>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var cells = row.EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToArray();
            if (cells.Length < 7
                || !int.TryParse(cells[0], out var sequence)
                || !double.TryParse(cells[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var usage)
                || !double.TryParse(cells[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var fee)
                || !double.IsFinite(usage) || !double.IsFinite(fee))
                continue;

            bills.Add(new WaterBill
            {
                Sequence = sequence,
                RoomNumber = cells[1],
                WaterType = cells[2],
                StartDate = cells[3],
                EndDate = cells[4],
                Usage = Math.Round(usage, 2),
                Fee = Math.Round(fee, 2)
            });
        }
        return bills;
    }
}
