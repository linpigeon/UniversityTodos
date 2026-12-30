using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>
/// 课表增强能力（阶段 1~3）：
/// <list type="bullet">
///   <item>WakeUp（<c>.wakeup_schedule</c>）与标准 iCalendar（<c>.ics</c>）导入导出；</item>
///   <item>自定义 JS 适配脚本（兼容小爱 AISchedule / 拾光标准 JSON）执行导入；</item>
///   <item>多课表切换（主修 / 辅修 / 好友课表 / 自习课表）与新建/删除；</item>
///   <item>单次停课 / 临时改教室 / 节假日按日调休（<see cref="ScheduleOverride"/>）；</item>
///   <item>自定义单门课程主题色（<see cref="ScheduleItem.CustomColor"/>）。</item>
/// </list>
/// </summary>
public partial class MainViewModel
{
    /// <summary>多套命名课表列表（供课表顶部菜单切换）。</summary>
    public ObservableCollection<NamedTimetable> NamedTimetables { get; } = [];

    /// <summary>当前生效的调休 / 停课记录列表。</summary>
    public ObservableCollection<ScheduleOverride> ScheduleOverrides { get; } = [];

    public bool HasMultipleTimetables => NamedTimetables.Count > 1;
    public bool HasScheduleOverrides => ScheduleOverrides.Count > 0;

    /// <summary>当前激活课表的名称（默认「主课表」）。</summary>
    public string ActiveTimetableName =>
        _scheduleFile.Timetables.FirstOrDefault(t => string.Equals(t.Id, _scheduleFile.ActiveTimetableId, StringComparison.Ordinal))?.Name
        ?? "主课表";

    /// <summary>教务导入面板中可折叠的自定义 JS 适配脚本输入区。</summary>
    [ObservableProperty]
    private bool _jwAdapterScriptExpanded;

    [ObservableProperty]
    private string _jwAdapterScriptInput = string.Empty;

    // ---------------- 高校索引式课表导入（ShiGuangSchedule/shiguang_warehouse + 手动网址兜底） ----------------

    private SchoolIndexData? _schoolIndex;

    /// <summary>当前是否处于已打开教务 WebView 窗口的抓取阶段（false 时显示高校索引选择器）。</summary>
    [ObservableProperty]
    private bool _jwWebSessionActive;

    partial void OnJwWebSessionActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSchoolIndexPicker));
        OnPropertyChanged(nameof(JwImportDescription));
    }

    /// <summary>课表导入模式下、尚未启动具体教务窗口时显示高校索引选择器。</summary>
    public bool ShowSchoolIndexPicker => !JwWebSessionActive;

    /// <summary>当前教务窗口将打开的目标网址（优先选中高校适配器的 import_url，否则回退手动输入的网址）。</summary>
    [ObservableProperty]
    private string _jwActiveTargetUrl = string.Empty;

    /// <summary>手动输入教务网址兜底框。</summary>
    [ObservableProperty]
    private string _jwManualUrlInput = string.Empty;

    /// <summary>高校搜索关键词（支持学校中文名、缩写 ID、拼音首字母或教务系统名）。</summary>
    [ObservableProperty]
    private string _schoolIndexSearchQuery = string.Empty;

    partial void OnSchoolIndexSearchQueryChanged(string value) => ApplySchoolIndexFilter();

    /// <summary>高校分类筛选：all / general / undergrad / postgrad。</summary>
    [ObservableProperty]
    private string _schoolIndexCategoryFilter = "all";

    partial void OnSchoolIndexCategoryFilterChanged(string value)
    {
        OnPropertyChanged(nameof(SchoolCatAllActive));
        OnPropertyChanged(nameof(SchoolCatGeneralActive));
        OnPropertyChanged(nameof(SchoolCatUndergradActive));
        OnPropertyChanged(nameof(SchoolCatPostgradActive));
        ApplySchoolIndexFilter();
    }

    public bool SchoolCatAllActive => SchoolIndexCategoryFilter == "all";
    public bool SchoolCatGeneralActive => SchoolIndexCategoryFilter == "general";
    public bool SchoolCatUndergradActive => SchoolIndexCategoryFilter == "undergrad";
    public bool SchoolCatPostgradActive => SchoolIndexCategoryFilter == "postgrad";

    /// <summary>过滤后的高校列表。</summary>
    public ObservableCollection<SchoolIndexEntry> FilteredSchools { get; } = [];

    /// <summary>当前在索引列表中点选展开的高校。</summary>
    [ObservableProperty]
    private SchoolIndexEntry? _selectedSchool;

    partial void OnSelectedSchoolChanged(SchoolIndexEntry? value)
    {
        SelectedSchoolAdapters.Clear();
        if (value is not null)
        {
            foreach (var a in value.Adapters)
                SelectedSchoolAdapters.Add(a);
        }
        OnPropertyChanged(nameof(HasSelectedSchool));
    }

    public bool HasSelectedSchool => SelectedSchool is not null;

    /// <summary>当前点选高校名下的适配器列表。</summary>
    public ObservableCollection<SchoolAdapterEntry> SelectedSchoolAdapters { get; } = [];

    /// <summary>高校索引顶部摘要文案。</summary>
    [ObservableProperty]
    private string _schoolIndexSummary = string.Empty;

    [ObservableProperty]
    private bool _isRefreshingSchoolIndex;

    [ObservableProperty]
    private bool _isRunningShiguangAdapter;

    /// <summary>当前正在使用的高校适配器（为空表示处于通用手动网址抓取模式）。</summary>
    [ObservableProperty]
    private SchoolAdapterEntry? _activeSchoolAdapter;

    partial void OnActiveSchoolAdapterChanged(SchoolAdapterEntry? value)
    {
        OnPropertyChanged(nameof(HasActiveSchoolAdapter));
        OnPropertyChanged(nameof(ActiveSchoolAdapterHeader));
        OnPropertyChanged(nameof(ActiveSchoolAdapterDescription));
        OnPropertyChanged(nameof(ActiveSchoolAdapterMaintainer));
        OnPropertyChanged(nameof(JwImportDescription));
    }

    /// <summary>已拉取/缓存的当前高校适配器 JS 源码。</summary>
    public string? ActiveSchoolAdapterScript { get; private set; }

    public bool HasActiveSchoolAdapter => ActiveSchoolAdapter is not null;

    public string ActiveSchoolAdapterHeader => ActiveSchoolAdapter is { } a
        ? $"{a.SchoolName} · {a.AdapterName}"
        : string.Empty;

    public string ActiveSchoolAdapterDescription => ActiveSchoolAdapter?.Description ?? string.Empty;

    public string ActiveSchoolAdapterMaintainer => ActiveSchoolAdapter is { } a && !string.IsNullOrWhiteSpace(a.Maintainer)
        ? $"适配来源：ShiGuangSchedule (MIT) · 维护者：{a.Maintainer}"
        : "适配来源：ShiGuangSchedule (MIT)";

    /// <summary>进入课表导入页时准备高校索引并预填历史教务网址。</summary>
    private void PrepareSchoolIndexForImport()
    {
        EnsureSchoolIndexLoaded();
        if (string.IsNullOrWhiteSpace(JwManualUrlInput) && !string.IsNullOrWhiteSpace(JwEffectiveLoginUrl))
            JwManualUrlInput = JwEffectiveLoginUrl;
        ActiveSchoolAdapter = null;
        ActiveSchoolAdapterScript = null;
        JwWebSessionActive = false;
        OnPropertyChanged(nameof(ShowSchoolIndexPicker));
        OnPropertyChanged(nameof(JwImportDescription));
    }

    /// <summary>考试 / 成绩导入跳过高校索引，直接启动已配置教务窗口。</summary>
    private void ActivateDirectJwWebSession(string targetUrl)
    {
        ActiveSchoolAdapter = null;
        ActiveSchoolAdapterScript = null;
        JwActiveTargetUrl = targetUrl;
        JwWebSessionActive = true;
        OnPropertyChanged(nameof(ShowSchoolIndexPicker));
    }

    private void EnsureSchoolIndexLoaded()
    {
        if (_schoolIndex is null)
        {
            _schoolIndex = ShiguangWarehouseService.LoadLocalOrBundledIndex();
            UpdateSchoolIndexSummary();
            ApplySchoolIndexFilter();
        }
    }

    /// <summary>热更新适配资源包变化后强制重建内存高校索引并刷新筛选列表。</summary>
    internal void ReloadSchoolIndexFromLocal()
    {
        if (_schoolIndex is null) return;
        _schoolIndex = ShiguangWarehouseService.LoadLocalOrBundledIndex();
        UpdateSchoolIndexSummary();
        ApplySchoolIndexFilter();
    }

    private void UpdateSchoolIndexSummary()
    {
        var count = _schoolIndex?.Schools.Count ?? 0;
        var source = _schoolIndex?.IsFromOnlineCache == true ? "已在线更新" : "离线快照";
        var hotTag = AcademicRulesService.CurrentPack.IsHotLoaded
            ? $" · 规则 {AcademicRulesService.CurrentPack.RulesVersion}"
            : string.Empty;
        SchoolIndexSummary = $"已收录 {count} 所高校与通用入口（{source}{hotTag}）";
    }

    private void ApplySchoolIndexFilter()
    {
        if (_schoolIndex is null) return;
        var list = ShiguangWarehouseService.SearchSchools(
            _schoolIndex, SchoolIndexSearchQuery, SchoolIndexCategoryFilter);
        FilteredSchools.Clear();
        foreach (var item in list)
            FilteredSchools.Add(item);

        var q = (SchoolIndexSearchQuery ?? string.Empty).Trim();
        var exact = q.Length > 0
            ? list.FirstOrDefault(s =>
                string.Equals(s.Id, q, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Name, q, StringComparison.OrdinalIgnoreCase))
            : null;

        if (exact is not null)
            SelectedSchool = exact;
        else if (SelectedSchool is not null && !list.Any(s => string.Equals(s.Id, SelectedSchool.Id, StringComparison.Ordinal)))
            SelectedSchool = list.Count == 1 ? list[0] : null;
        else if (SelectedSchool is null && list.Count == 1)
            SelectedSchool = list[0];
    }

    /// <summary>在线刷新最新全国高校适配索引，并同步检查教务适配资源热更新（课表/考试/成绩）。</summary>
    public async Task RefreshSchoolIndexAsync()
    {
        if (IsRefreshingSchoolIndex) return;
        IsRefreshingSchoolIndex = true;
        try
        {
            TimetableStatus = "正在检查教务适配资源热更新并刷新高校索引…";
            var rulesRes = await AcademicRulesService.CheckAndApplyUpdateAsync().ConfigureAwait(true);
            NotifyAcademicRulesChanged();

            var (fresh, error) = await ShiguangWarehouseService.RefreshIndexAsync().ConfigureAwait(true);
            if (fresh is not null)
            {
                _schoolIndex = fresh;
                UpdateSchoolIndexSummary();
                ApplySchoolIndexFilter();
                var hotHint = rulesRes.Success && rulesRes.Updated ? $"；{rulesRes.Message}" : string.Empty;
                TimetableStatus = $"高校索引已更新：共收录 {fresh.Schools.Count} 所高校与通用工具（版本 {fresh.VersionId}）{hotHint}。";
                ShowToast(rulesRes.Updated ? $"高校索引与适配资源（{rulesRes.CurrentVersion}）已更新" : "高校索引已更新");
            }
            else if (rulesRes.Success && rulesRes.Updated)
            {
                ReloadSchoolIndexFromLocal();
                TimetableStatus = rulesRes.Message;
                ShowToast($"教务适配资源已更新至 {rulesRes.CurrentVersion}");
            }
            else
            {
                TimetableStatus = error ?? "刷新高校索引失败，已继续使用内置快照。";
            }
        }
        finally
        {
            IsRefreshingSchoolIndex = false;
        }
    }

    /// <summary>选中具体高校适配器：拉取/读取缓存脚本，并打开对应教务网址窗口。</summary>
    public async Task LaunchSchoolAdapterAsync(SchoolAdapterEntry adapter)
    {
        if (adapter is null) return;

        var targetUrl = adapter.HasImportUrl
            ? adapter.ImportUrl.Trim()
            : NormalizeManualUrl(JwManualUrlInput, JwEffectiveLoginUrl);

        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            TimetableStatus = $"「{adapter.AdapterName}」为通用适配脚本，请先在上方「自行输入教务网址」框填写你校教务登录网址，再点击打开。";
            return;
        }

        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            TimetableStatus = $"教务网址格式无效：{targetUrl}（需以 http:// 或 https:// 开头）。";
            return;
        }

        // 考试/成绩导入模式，或无外部 JS 脚本的高校网址条目（如 WakeUp 开源目录）：直接打开官方教务网址并走内置通用解析器
        if (!IsJwImportForTimetable || adapter.IsUniversalParserAdapter)
        {
            JwManualUrlInput = targetUrl;
            ActiveSchoolAdapter = null;
            ActiveSchoolAdapterScript = null;
            JwActiveTargetUrl = targetUrl;
            JwWebSessionActive = true;
            TimetableStatus = JwImportForGrades
                ? $"已打开「{adapter.SchoolName}」教务登录页。登录后进入成绩查询页，点悬浮球即可自动读取成绩与学分。"
                : JwImportForExam
                    ? $"已打开「{adapter.SchoolName}」教务登录页。登录后进入考试安排页，点悬浮球即可自动读取考试信息。"
                    : $"已打开「{adapter.SchoolName}」教务登录页（{adapter.AdapterName}）。登录后进入课表页，点悬浮球或下方按钮即可自动识别导入。";
            return;
        }

        TimetableStatus = $"正在加载「{adapter.SchoolName} · {adapter.AdapterName}」适配脚本…";
        var (script, err) = await ShiguangWarehouseService.FetchAdapterScriptAsync(adapter).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(script))
        {
            // 拉取脚本失败仍允许打开教务窗口，用户可直接用六大教务通用解析兜底！
            ActiveSchoolAdapter = adapter;
            ActiveSchoolAdapterScript = null;
            JwActiveTargetUrl = targetUrl;
            JwWebSessionActive = true;
            TimetableStatus = $"{err} 已为你打开教务窗口，登录后可点「通用六大教务解析」抓取。";
            return;
        }

        ActiveSchoolAdapter = adapter;
        ActiveSchoolAdapterScript = script;
        JwActiveTargetUrl = targetUrl;
        JwWebSessionActive = true;
        TimetableStatus = $"已加载「{adapter.SchoolName}」适配脚本并打开教务窗口。请登录后进入课表页，再点悬浮球或下方「执行高校适配脚本导入」。";
    }

    /// <summary>校验教务主机名是否有效（拒绝无点号的单段乱码如 aaa，允许域名、IPv4/IPv6 与 localhost）。</summary>
    public static bool IsValidJwHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim();
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (System.Net.IPAddress.TryParse(h.Trim('[', ']'), out _)) return true;
        if (!h.Contains('.', StringComparison.Ordinal) || h.StartsWith('.') || h.EndsWith('.'))
            return false;

        var parts = h.Split('.');
        if (parts.Length < 2) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Length > 63 || part.StartsWith('-') || part.EndsWith('-'))
                return false;
            foreach (var ch in part)
            {
                if (!char.IsLetterOrDigit(ch) && ch != '-') return false;
            }
        }
        return parts[^1].Length >= 2;
    }

    /// <summary>仅在页面加载成功或课表导入成功后，才将已验证可用的教务网址持久化，避免坏地址污染考试/成绩入口。</summary>
    public async Task RememberVerifiedJwUrlAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
        if (!IsValidJwHost(uri.Host)) return;

        var normalized = uri.AbsoluteUri;
        if (string.Equals(_jwProfile.LoginUrl, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        JwLoginUrlInput = normalized;
        _jwProfile.LoginUrl = normalized;
        OnPropertyChanged(nameof(HasJwProfile));
        OnPropertyChanged(nameof(JwEffectiveLoginUrl));
        try { await _jwProfileStore.SaveAsync(_jwProfile).ConfigureAwait(true); } catch { }
    }

    /// <summary>手动输入教务网址兜底：先严格校验域名，待窗口成功加载后再记忆，避免坏地址污染考试/成绩功能。</summary>
    public Task StartManualUrlJwImportAsync()
    {
        var url = NormalizeManualUrl(JwManualUrlInput, JwEffectiveLoginUrl);
        if (string.IsNullOrWhiteSpace(url))
        {
            TimetableStatus = "请输入你校教务系统的登录页网址（例如 https://jw.xxx.edu.cn/）。";
            return Task.CompletedTask;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !IsValidJwHost(uri.Host))
        {
            TimetableStatus = "网址格式无效（缺少有效域名），请输入完整的 http:// 或 https:// 教务地址（例如 https://jw.xxx.edu.cn/）。";
            return Task.CompletedTask;
        }

        ActiveSchoolAdapter = null;
        ActiveSchoolAdapterScript = null;
        JwActiveTargetUrl = url;
        JwWebSessionActive = true;
        TimetableStatus = "正在打开教务窗口…登录后进入课表页，点悬浮球或下方按钮即可自动识别（正方/强智/树维/URP/青果/金智）。";
        return Task.CompletedTask;
    }

    /// <summary>返回高校索引选择页（同时关闭当前教务弹窗）。</summary>
    public void BackToSchoolIndex()
    {
        ActiveSchoolAdapter = null;
        ActiveSchoolAdapterScript = null;
        JwWebSessionActive = false;
        TimetableStatus = string.Empty;
    }

    /// <summary>在当前打开的教务窗口中执行已选高校的拾光适配脚本（支持页内弹窗交互）。</summary>
    public async Task<ShiguangRunResult> RunActiveSchoolAdapterNowAsync()
    {
        if (IsRunningShiguangAdapter)
            return new ShiguangRunResult(false, "适配脚本正在运行中，请在教务窗口内完成操作。", 0, 0, 0);

        var dialog = JwDialogAccessor?.Invoke();
        var gate = JwPageGate;
        if (dialog is null)
        {
            TimetableStatus = "教务窗口未打开，请点「重新打开教务窗口」。";
            return new ShiguangRunResult(false, TimetableStatus, 0, 0, 0);
        }
        if (gate is null || !gate.IsReady)
        {
            TimetableStatus = "教务页面还在加载中，请等页面加载完成后再点导入。";
            return new ShiguangRunResult(false, TimetableStatus, 0, 0, 0);
        }
        if (string.IsNullOrWhiteSpace(ActiveSchoolAdapterScript) || ActiveSchoolAdapter is null)
        {
            await FetchJwScheduleNowAsync().ConfigureAwait(true);
            return new ShiguangRunResult(true, TimetableStatus, 0, 0, 0);
        }

        IsRunningShiguangAdapter = true;
        try
        {
            var label = ActiveSchoolAdapter.AdapterName;
            var res = await ShiguangBridgeRuntime.RunShiguangAdapterAsync(
                dialog,
                gate,
                ActiveSchoolAdapterScript,
                label,
                () => CurrentSchedule,
                (file, merge) => ApplyImportedScheduleAsync(file, merge),
                CurrentTerm,
                onProgress: msg => TimetableStatus = msg).ConfigureAwait(true);

            if (res.Success)
            {
                if (!string.IsNullOrWhiteSpace(res.SuggestedTermStartDate)
                    && string.IsNullOrWhiteSpace(AppSettings.Current.TermStartDate))
                {
                    TermStartDate = CreateTermStartDate(res.SuggestedTermStartDate);
                }
                if (res.SuggestedPeriods is { Count: > 0 })
                    PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
                ShowToast("高校课表导入成功");
            }

            TimetableStatus = res.Message;
            return res;
        }
        catch (Exception ex)
        {
            TimetableStatus = $"运行高校适配脚本出错：{ex.Message}";
            return new ShiguangRunResult(false, TimetableStatus, 0, 0, 0);
        }
        finally
        {
            IsRunningShiguangAdapter = false;
        }
    }

    private static string NormalizeManualUrl(string? input, string? fallback)
    {
        var raw = (input ?? string.Empty).Trim();
        if (raw.Length == 0) raw = (fallback ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw;
        return raw;
    }

    /// <summary>刷新多课表与调休集合投影（由 <see cref="SetScheduleFile"/> 统一调用）。</summary>
    private void RefreshTimetableCollections()
    {
        ScheduleStore.NormalizeTimetables(_scheduleFile);

        NamedTimetables.Clear();
        foreach (var tt in _scheduleFile.Timetables)
            NamedTimetables.Add(tt);

        ScheduleOverrides.Clear();
        foreach (var ov in _scheduleFile.Overrides.OrderBy(o => o.Date, StringComparer.Ordinal))
            ScheduleOverrides.Add(ov);

        OnPropertyChanged(nameof(ActiveTimetableName));
        OnPropertyChanged(nameof(HasMultipleTimetables));
        OnPropertyChanged(nameof(HasScheduleOverrides));
    }

    // ---------------- WakeUp (.wakeup_schedule) 导入 / 导出 ----------------

    /// <summary>从 <c>.wakeup_schedule</c> 文本导入课表（自动合并课程、可选补全作息与开学日期）。</summary>
    public async Task<JwFetchResult> ImportWakeUpScheduleAsync(string content)
    {
        var parsed = WakeUpScheduleCodec.Import(content, CurrentTerm, _scheduleFile.Periods);
        if (parsed.Items.Count == 0)
        {
            var why = parsed.Warnings.Count > 0 ? string.Join("；", parsed.Warnings) : "未解析出课程";
            TimetableStatus = $"导入 WakeUp 课表失败：{why}";
            return new JwFetchResult(false, TimetableStatus, 0, 0, 0);
        }

        var hadNoCourses = _scheduleFile.Items.Count == 0;
        if (parsed.Periods.Count > 0 && hadNoCourses)
        {
            _scheduleFile.Periods = Services.Timetable.ClonePeriods(parsed.Periods);
            var profiles = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
            profiles[0].Periods = Services.Timetable.ClonePeriods(parsed.Periods);
            _scheduleFile.PeriodSchedules = profiles;
            PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        }

        if (parsed.TotalWeeks is > 0 and <= Services.Timetable.MaxWeek)
            _scheduleFile.TotalWeeks = parsed.TotalWeeks;

        if (!string.IsNullOrWhiteSpace(parsed.TermStartDate)
            && string.IsNullOrWhiteSpace(AppSettings.Current.TermStartDate))
        {
            TermStartDate = CreateTermStartDate(parsed.TermStartDate);
        }

        var (merged, mergeResult) = ScheduleMerge.SyncImportedTerm(_scheduleFile.Items, parsed.Items, CurrentTerm);
        _scheduleFile.Items = merged;
        await ApplyImportedScheduleAsync(_scheduleFile, mergeResult).ConfigureAwait(true);

        var extras = new List<string>();
        if (parsed.Periods.Count > 0 && hadNoCourses) extras.Add($"同步了 {parsed.Periods.Count} 节作息");
        if (!string.IsNullOrWhiteSpace(parsed.TermStartDate)) extras.Add($"开学周一 {parsed.TermStartDate}");
        if (parsed.Warnings.Count > 0) extras.Add($"{parsed.Warnings.Count} 条警告");
        var extraNote = extras.Count > 0 ? $"（{string.Join("，", extras)}）" : string.Empty;

        TimetableStatus = $"已导入 WakeUp 课表：{mergeResult}{extraNote}。";
        ShowToast("WakeUp 课表已导入");
        return new JwFetchResult(true, TimetableStatus, mergeResult.Added, mergeResult.Updated, mergeResult.Skipped);
    }

    /// <summary>导出当前学期课表为 WakeUp 标准 5 行 <c>.wakeup_schedule</c> 文本。</summary>
    public string ExportWakeUpScheduleText()
    {
        var termItems = Services.Timetable.ForTerm(_scheduleFile.Items, CurrentTerm);
        var periods = Services.Timetable.GetDefaultPeriods(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        return WakeUpScheduleCodec.Export(
            termItems,
            periods,
            CurrentTermStartDate,
            ActiveTimetableName,
            _scheduleFile.TotalWeeks);
    }

    // ---------------- 标准 iCalendar (.ics) 导入 / 导出 ----------------

    /// <summary>从 <c>.ics</c> 文件导入课表（兼容各高校 ICS 工具与 WakeUp 导出的日历）。</summary>
    public async Task<JwFetchResult> ImportIcsScheduleAsync(string content)
    {
        var parsed = IcsScheduleCodec.Import(content, CurrentTerm, _scheduleFile.Periods, CurrentTermStartDate);
        if (parsed.Items.Count == 0)
        {
            var why = parsed.Warnings.Count > 0 ? string.Join("；", parsed.Warnings) : "未解析出有效课程日程";
            TimetableStatus = $"导入 ICS 日历失败：{why}";
            return new JwFetchResult(false, TimetableStatus, 0, 0, 0);
        }

        if (!string.IsNullOrWhiteSpace(parsed.InferredTermStartDate)
            && string.IsNullOrWhiteSpace(AppSettings.Current.TermStartDate))
        {
            TermStartDate = CreateTermStartDate(parsed.InferredTermStartDate);
        }

        var (merged, mergeResult) = ScheduleMerge.SyncImportedTerm(_scheduleFile.Items, parsed.Items, CurrentTerm);
        _scheduleFile.Items = merged;
        await ApplyImportedScheduleAsync(_scheduleFile, mergeResult).ConfigureAwait(true);

        var warn = parsed.Warnings.Count > 0 ? $"（{parsed.Warnings.Count} 条警告）" : string.Empty;
        TimetableStatus = $"已导入 ICS 课表：{mergeResult}{warn}。";
        ShowToast("ICS 课表已导入");
        return new JwFetchResult(true, TimetableStatus, mergeResult.Added, mergeResult.Updated, mergeResult.Skipped);
    }

    /// <summary>导出当前学期课表为标准 RFC 5545 <c>.ics</c> 文本（含多作息错峰与调休停课）。</summary>
    public string ExportIcsScheduleText()
    {
        var termItems = Services.Timetable.ForTerm(_scheduleFile.Items, CurrentTerm);
        return IcsScheduleCodec.Export(
            termItems,
            CurrentTermStartDate,
            _scheduleFile.PeriodSchedules,
            _scheduleFile.Periods,
            _scheduleFile.Overrides,
            _scheduleFile.TotalWeeks,
            ActiveTimetableName);
    }

    // ---------------- CSV / TSV 课表导入 / 导出 ----------------

    /// <summary>从 <c>.csv</c> / <c>.tsv</c> 文本导入课表（兼容 WakeUp 7 列模板与 11 列标准模板）。</summary>
    public async Task<JwFetchResult> ImportCsvScheduleAsync(string content)
    {
        var periods = Services.Timetable.GetDefaultPeriods(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        var rows = ScheduleImport.Parse(content, CurrentTerm, periods);
        var validItems = rows.Where(r => r.Item is not null).Select(r => r.Item!).ToList();
        var errors = rows.Where(r => r.Error is not null).ToList();

        if (validItems.Count == 0)
        {
            var why = errors.Count > 0
                ? $"第 {errors[0].RowNumber} 行：{errors[0].Error}"
                : "未解析出有效课程（请确认列包含课程名、星期、节次、周数）";
            TimetableStatus = $"导入 CSV 课表失败：{why}";
            return new JwFetchResult(false, TimetableStatus, 0, 0, 0);
        }

        var (merged, mergeResult) = ScheduleMerge.SyncImportedTerm(_scheduleFile.Items, validItems, CurrentTerm);
        _scheduleFile.Items = merged;
        await ApplyImportedScheduleAsync(_scheduleFile, mergeResult).ConfigureAwait(true);

        var errNote = errors.Count > 0
            ? $"（已跳过 {errors.Count} 行异常，首个原因：第 {errors[0].RowNumber} 行 {errors[0].Error}）"
            : string.Empty;
        TimetableStatus = $"已导入 CSV 课表：{mergeResult}{errNote}。";
        ShowToast($"CSV 课表已导入（{validItems.Count} 条）");
        return new JwFetchResult(true, TimetableStatus, mergeResult.Added, mergeResult.Updated, mergeResult.Skipped);
    }

    /// <summary>导出当前学期课表为兼容 WakeUp 与 Excel 的 UTF-8 CSV 文本。</summary>
    public string ExportCsvScheduleText()
    {
        var termItems = Services.Timetable.ForTerm(_scheduleFile.Items, CurrentTerm);
        return ScheduleImport.ExportCsv(termItems);
    }

    // ---------------- 自定义 JS 适配脚本 ----------------

    /// <summary>在已打开的教务 WebView 中执行用户提供的 JS 适配脚本（兼容小爱/拾光 JSON 输出）。</summary>
    public async Task RunJwAdapterScriptAsync(string? scriptSource = null)
    {
        var source = string.IsNullOrWhiteSpace(scriptSource) ? JwAdapterScriptInput : scriptSource;
        var dialog = JwDialogAccessor?.Invoke();
        var gate = JwPageGate;
        if (dialog is null)
        {
            TimetableStatus = "请先打开教务窗口并登录到课表页，再运行适配脚本。";
            return;
        }
        if (gate is null || !gate.IsReady)
        {
            TimetableStatus = "教务页面还在加载中，请等页面加载完成后再运行脚本。";
            return;
        }

        try
        {
            var result = await JwCaptureService.RunAdapterScriptAsync(
                dialog,
                gate,
                source,
                () => CurrentSchedule,
                (file, merge) => ApplyImportedScheduleAsync(file, merge),
                CurrentTerm).ConfigureAwait(true);
            TimetableStatus = result.Message;
            if (result.Success) ShowToast("适配脚本导入成功");
        }
        catch (Exception ex)
        {
            TimetableStatus = $"运行适配脚本出错：{ex.Message}";
        }
    }

    // ---------------- 多课表切换 ----------------

    /// <summary>切换到指定 Id 的命名课表并持久化。</summary>
    public async Task SwitchTimetableAsync(string timetableId)
    {
        ScheduleStore.SyncActiveTimetable(_scheduleFile);
        var target = _scheduleFile.Timetables.FirstOrDefault(t => string.Equals(t.Id, timetableId, StringComparison.Ordinal));
        if (target is null) return;
        if (string.Equals(_scheduleFile.ActiveTimetableId, target.Id, StringComparison.Ordinal)) return;

        _scheduleFile.ActiveTimetableId = target.Id;
        _scheduleFile.Items = target.Items.ToList();
        _scheduleFile.Overrides = target.Overrides.ToList();
        _scheduleFile.TotalWeeks = target.TotalWeeks;

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = $"已切换到「{target.Name}」（{target.Items.Count} 条排课）。";
        ShowToast($"已切换到 {target.Name}");
    }

    /// <summary>新建一套空白命名课表并切换过去。</summary>
    public async Task CreateTimetableAsync(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) trimmed = $"课表 {_scheduleFile.Timetables.Count + 1}";

        ScheduleStore.SyncActiveTimetable(_scheduleFile);
        var created = new NamedTimetable
        {
            Id = $"tt-{Guid.NewGuid():N}"[..12],
            Name = trimmed,
            Term = CurrentTerm,
            TermStartDate = CurrentTermStartDate,
            TotalWeeks = _scheduleFile.TotalWeeks,
            Items = [],
            Overrides = [],
        };
        _scheduleFile.Timetables.Add(created);
        _scheduleFile.ActiveTimetableId = created.Id;
        _scheduleFile.Items = [];
        _scheduleFile.Overrides = [];

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = $"已新建并切换到课表「{created.Name}」，可通过教务抓取 / WakeUp / ICS 导入课程。";
        ShowToast($"已新建课表：{created.Name}");
    }

    /// <summary>删除指定命名课表（至少保留 1 套）。</summary>
    public async Task DeleteTimetableAsync(string timetableId)
    {
        if (_scheduleFile.Timetables.Count <= 1)
        {
            TimetableStatus = "至少保留 1 套课表，无法删除。";
            return;
        }

        ScheduleStore.SyncActiveTimetable(_scheduleFile);
        var idx = _scheduleFile.Timetables.FindIndex(t => string.Equals(t.Id, timetableId, StringComparison.Ordinal));
        if (idx < 0) return;

        var removed = _scheduleFile.Timetables[idx];
        _scheduleFile.Timetables.RemoveAt(idx);

        if (string.Equals(_scheduleFile.ActiveTimetableId, removed.Id, StringComparison.Ordinal))
        {
            var next = _scheduleFile.Timetables[Math.Clamp(idx - 1, 0, _scheduleFile.Timetables.Count - 1)];
            _scheduleFile.ActiveTimetableId = next.Id;
            _scheduleFile.Items = next.Items.ToList();
            _scheduleFile.Overrides = next.Overrides.ToList();
            _scheduleFile.TotalWeeks = next.TotalWeeks;
        }

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = $"已删除课表「{removed.Name}」。";
        ShowToast("课表已删除");
    }

    // ---------------- 单次停课 / 调课 / 节假日按日调休 ----------------

    /// <summary>添加或覆盖某一天的按日调休（substituteWeekday: 1~7 = 按该星期上课，0 = 当天放假停课）。</summary>
    public async Task AddWeekdaySwapOverrideAsync(string date, int substituteWeekday, string? note = null)
    {
        if (Services.Timetable.ParseDate(date) is null || substituteWeekday is < 0 or > 7)
        {
            TimetableStatus = "调休日期或目标星期无效。";
            return;
        }

        _scheduleFile.Overrides.RemoveAll(o =>
            string.Equals(o.Date, date, StringComparison.Ordinal)
            && o.Kind == ScheduleOverrideKind.SwapWeekday);

        var desc = substituteWeekday == 0
            ? (string.IsNullOrWhiteSpace(note) ? $"{date} 放假停课" : note.Trim())
            : (string.IsNullOrWhiteSpace(note)
                ? $"{date} 调休上{Services.Timetable.WeekdayLabels[substituteWeekday - 1]}课"
                : note.Trim());

        _scheduleFile.Overrides.Add(new ScheduleOverride
        {
            Id = $"ov-{Guid.NewGuid():N}"[..16],
            Date = date,
            Kind = ScheduleOverrideKind.SwapWeekday,
            SubstituteWeekday = substituteWeekday,
            Note = desc,
        });

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = $"已设置调休：{desc}。";
        ShowToast("已保存调休安排");
    }

    /// <summary>将某门课在指定日期单次停课。</summary>
    public async Task CancelCourseOnDateAsync(string date, string scheduleItemId, string? courseName = null)
    {
        if (Services.Timetable.ParseDate(date) is null || string.IsNullOrWhiteSpace(scheduleItemId))
        {
            TimetableStatus = "缺少有效日期（请先在 设置 → 通用 配置学期第一周周一）。";
            return;
        }

        _scheduleFile.Overrides.RemoveAll(o =>
            string.Equals(o.Date, date, StringComparison.Ordinal)
            && string.Equals(o.ScheduleItemId, scheduleItemId, StringComparison.Ordinal));

        _scheduleFile.Overrides.Add(new ScheduleOverride
        {
            Id = $"ov-{Guid.NewGuid():N}"[..16],
            Date = date,
            Kind = ScheduleOverrideKind.CancelCourse,
            ScheduleItemId = scheduleItemId,
            Note = string.IsNullOrWhiteSpace(courseName) ? $"{date} 单次停课" : $"{date} 「{courseName}」停课",
        });

        Timetable.SelectedBlock = null;
        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = $"已将 {date} 的「{courseName ?? "该课程"}」设为单次停课（不影响其它周次）。";
        ShowToast("已设为单次停课");
    }

    /// <summary>临时修改某门课在指定日期的教室或节次。</summary>
    public async Task ModifyCourseOnDateAsync(
        string date,
        string scheduleItemId,
        string? newLocation,
        int? newStartPeriod = null,
        int? newEndPeriod = null,
        string? courseName = null)
    {
        if (Services.Timetable.ParseDate(date) is null || string.IsNullOrWhiteSpace(scheduleItemId))
        {
            TimetableStatus = "缺少有效日期（请先在 设置 → 通用 配置学期第一周周一）。";
            return;
        }

        _scheduleFile.Overrides.RemoveAll(o =>
            string.Equals(o.Date, date, StringComparison.Ordinal)
            && string.Equals(o.ScheduleItemId, scheduleItemId, StringComparison.Ordinal));

        _scheduleFile.Overrides.Add(new ScheduleOverride
        {
            Id = $"ov-{Guid.NewGuid():N}"[..16],
            Date = date,
            Kind = ScheduleOverrideKind.ModifyCourse,
            ScheduleItemId = scheduleItemId,
            OverrideLocation = string.IsNullOrWhiteSpace(newLocation) ? null : newLocation.Trim(),
            OverrideStartPeriod = newStartPeriod,
            OverrideEndPeriod = newEndPeriod,
            Note = $"{date} 「{courseName ?? "课程"}」临时调课",
        });

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = $"已临时修改 {date}「{courseName ?? "课程"}」的上课安排。";
        ShowToast("单次调课已生效");
    }

    /// <summary>删除一条调休 / 停课记录并恢复原课表。</summary>
    public async Task RemoveOverrideAsync(string overrideId)
    {
        var removed = _scheduleFile.Overrides.RemoveAll(o => string.Equals(o.Id, overrideId, StringComparison.Ordinal));
        if (removed == 0) return;

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        TimetableStatus = "已撤销调休/停课记录并恢复原课表。";
        ShowToast("已恢复原课表");
    }

    // ---------------- 课表快速手动加课 ----------------

    /// <summary>在课表页快速新增一门手动课程并自动保存、同步云端与刷新桌面小组件。</summary>
    public async Task<(bool Ok, string Message)> QuickAddCourseAsync(
        string name,
        int weekday,
        int startPeriod,
        int endPeriod,
        int startWeek,
        int endWeek,
        WeekParity parity = WeekParity.Every,
        string? location = null,
        string? teacher = null,
        string? note = null)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
            return (false, "请填写课程名称。");

        if (weekday is < 1 or > 7)
            return (false, "星期必须在周一到周日之间。");

        if (startPeriod < 1 || endPeriod < startPeriod || endPeriod > Services.Timetable.MaxPeriod)
            return (false, $"节次范围无效（允许 1-{Services.Timetable.MaxPeriod} 节，且结束节次不能小于开始节次）。");

        if (startWeek < 1 || endWeek < startWeek || endWeek > Services.Timetable.MaxWeek)
            return (false, $"周次范围无效（允许 1-{Services.Timetable.MaxWeek} 周，且结束周不能小于开始周）。");

        var trimmedLoc = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        var trimmedTeacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher.Trim();
        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        var item = new ScheduleItem
        {
            Id = $"manual-{Guid.NewGuid():N}"[..16],
            Name = trimmedName,
            Teacher = trimmedTeacher,
            Location = trimmedLoc,
            Weekday = weekday,
            StartPeriod = startPeriod,
            EndPeriod = endPeriod,
            StartWeek = startWeek,
            EndWeek = endWeek,
            WeekParity = parity,
            Term = CurrentTerm,
            Note = trimmedNote,
        };

        var (startTime, endTime, _, _) = Services.Timetable.ResolveSessionTime(
            item,
            startWeek,
            _scheduleFile.PeriodSchedules,
            _scheduleFile.Periods);
        item.StartTime = startTime;
        item.EndTime = endTime;

        _scheduleFile.Items.Add(item);
        if (endWeek > _scheduleFile.TotalWeeks)
            _scheduleFile.TotalWeeks = endWeek;
        ScheduleStore.SyncActiveTimetable(_scheduleFile);

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);

        var dayLabel = Services.Timetable.WeekdayLabels[weekday - 1];
        var periodLabel = startPeriod == endPeriod ? $"第 {startPeriod} 节" : $"{startPeriod}-{endPeriod} 节";
        TimetableStatus = $"已添加课程「{trimmedName}」（{dayLabel} {periodLabel} · {startWeek}-{endWeek} 周）。";
        ShowToast($"已添加课程：{trimmedName}");
        return (true, TimetableStatus);
    }

    // ---------------- 课表点击课程编辑与删除 ----------------

    /// <summary>统计当前学期内与指定课程同名的排课时段数（用于删除确认提示）。</summary>
    public int CountSameNameCoursesInTerm(string? courseName)
    {
        var trimmed = (courseName ?? string.Empty).Trim();
        if (trimmed.Length == 0) return 0;
        var term = CurrentTerm;
        return _scheduleFile.Items.Count(i =>
            i.Term == term && string.Equals(i.Name?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>修改课表中已存在的一条课程安排（保留原 Id、配色与学分），并同步落盘、云同步与小组件。</summary>
    public async Task<(bool Ok, string Message)> UpdateCourseAsync(
        string courseId,
        string name,
        int weekday,
        int startPeriod,
        int endPeriod,
        int startWeek,
        int endWeek,
        WeekParity parity = WeekParity.Every,
        string? location = null,
        string? teacher = null,
        string? note = null)
    {
        if (string.IsNullOrWhiteSpace(courseId))
            return (false, "未找到要修改的课程。");

        var idx = _scheduleFile.Items.FindIndex(i => string.Equals(i.Id, courseId, StringComparison.Ordinal));
        if (idx < 0)
            return (false, "该课程已不存在或已被删除。");

        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
            return (false, "请填写课程名称。");

        if (weekday is < 1 or > 7)
            return (false, "星期必须在周一到周日之间。");

        if (startPeriod < 1 || endPeriod < startPeriod || endPeriod > Services.Timetable.MaxPeriod)
            return (false, $"节次范围无效（允许 1-{Services.Timetable.MaxPeriod} 节，且结束节次不能小于开始节次）。");

        if (startWeek < 1 || endWeek < startWeek || endWeek > Services.Timetable.MaxWeek)
            return (false, $"周次范围无效（允许 1-{Services.Timetable.MaxWeek} 周，且结束周不能小于开始周）。");

        var existing = _scheduleFile.Items[idx];
        var updated = new ScheduleItem
        {
            Id = existing.Id,
            Name = trimmedName,
            Teacher = string.IsNullOrWhiteSpace(teacher) ? null : teacher.Trim(),
            Location = string.IsNullOrWhiteSpace(location) ? null : location.Trim(),
            Weekday = weekday,
            StartPeriod = startPeriod,
            EndPeriod = endPeriod,
            StartWeek = startWeek,
            EndWeek = endWeek,
            WeekParity = parity,
            Term = existing.Term,
            CustomColor = existing.CustomColor,
            Credit = existing.Credit,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
        };

        var (startTime, endTime, _, _) = Services.Timetable.ResolveSessionTime(
            updated,
            startWeek,
            _scheduleFile.PeriodSchedules,
            _scheduleFile.Periods);
        updated.StartTime = startTime;
        updated.EndTime = endTime;

        _scheduleFile.Items[idx] = updated;
        if (endWeek > _scheduleFile.TotalWeeks)
            _scheduleFile.TotalWeeks = endWeek;
        ScheduleStore.SyncActiveTimetable(_scheduleFile);

        Timetable.SelectedBlock = null;
        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);

        var dayLabel = Services.Timetable.WeekdayLabels[weekday - 1];
        var periodLabel = startPeriod == endPeriod ? $"第 {startPeriod} 节" : $"{startPeriod}-{endPeriod} 节";
        TimetableStatus = $"已更新课程「{trimmedName}」（{dayLabel} {periodLabel} · {startWeek}-{endWeek} 周）。";
        ShowToast($"已更新课程：{trimmedName}");
        return (true, TimetableStatus);
    }

    /// <summary>删除指定课程条目（可选删除当前学期内同名课程的全部时段），并自动清理失效的单日覆盖记录。</summary>
    public async Task<(bool Ok, int RemovedCount, string Message)> DeleteCourseAsync(
        string courseId,
        bool deleteSameNameInTerm = false)
    {
        if (string.IsNullOrWhiteSpace(courseId))
            return (false, 0, "未找到要删除的课程。");

        var target = _scheduleFile.Items.FirstOrDefault(i => string.Equals(i.Id, courseId, StringComparison.Ordinal));
        if (target is null)
            return (false, 0, "该课程已不存在或已被删除。");

        var removedIds = new HashSet<string>(StringComparer.Ordinal);
        if (deleteSameNameInTerm)
        {
            var trimmedName = (target.Name ?? string.Empty).Trim();
            foreach (var item in _scheduleFile.Items)
            {
                if (item.Term == target.Term
                    && string.Equals(item.Name?.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase))
                {
                    removedIds.Add(item.Id);
                }
            }
        }
        else
        {
            removedIds.Add(target.Id);
        }

        var removedCount = _scheduleFile.Items.RemoveAll(i => removedIds.Contains(i.Id));
        if (removedCount == 0)
            return (false, 0, "未删除任何课程。");

        _scheduleFile.Overrides.RemoveAll(o =>
            !string.IsNullOrWhiteSpace(o.ScheduleItemId) && removedIds.Contains(o.ScheduleItemId));
        ScheduleStore.SyncActiveTimetable(_scheduleFile);

        Timetable.SelectedBlock = null;
        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);

        TimetableStatus = removedCount > 1
            ? $"已删除课程「{target.Name}」本学期全部 {removedCount} 个时段。"
            : $"已删除课程「{target.Name}」。";
        ShowToast($"已删除课程：{target.Name}");
        return (true, removedCount, TimetableStatus);
    }

    // ---------------- 自定义课程配色 ----------------

    /// <summary>为同名课程设置自定义主题色（传 null 或空串恢复自动稳定配色）。</summary>
    public async Task SetCourseColorAsync(string courseName, string? hexColor)
    {
        if (string.IsNullOrWhiteSpace(courseName)) return;
        var normalized = string.IsNullOrWhiteSpace(hexColor) ? null : hexColor.Trim();
        var updated = 0;
        foreach (var item in _scheduleFile.Items)
        {
            if (string.Equals(item.Name, courseName, StringComparison.Ordinal))
            {
                item.CustomColor = normalized;
                updated++;
            }
        }
        if (updated == 0) return;

        SetScheduleFile(_scheduleFile);
        await PersistScheduleSilentAsync().ConfigureAwait(true);
        ShowToast(normalized is null ? "已恢复自动配色" : "课程配色已更新");
    }

    private async Task PersistScheduleSilentAsync()
    {
        try
        {
            await _scheduleStore.SaveAsync(_scheduleFile).ConfigureAwait(true);
            EnqueueCloudScheduleUpsert(includeCourses: true, immediate: true);
        }
        catch (Exception ex)
        {
            TimetableStatus = $"课表已更新，但保存失败：{ex.Message}";
        }
    }
}
