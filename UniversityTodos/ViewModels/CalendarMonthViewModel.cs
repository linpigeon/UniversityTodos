using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>月历宽格内的迷你日程预览条（最多展示 4 条）。</summary>
public sealed class CalendarCellPreviewItem(string title, bool isExam, bool isManual, bool isDone)
{
    public string Title { get; } = title;
    public bool IsExam { get; } = isExam;
    public bool IsManual { get; } = isManual;
    public bool IsDone { get; } = isDone;
}

/// <summary>月历单个日期格子（动态 35 或 42 格：周一至周日 × 5/6 周）。</summary>
public sealed partial class CalendarDayCellViewModel : ViewModelBase
{
    public DateOnly Date { get; }
    public string DayNumberText { get; }
    public bool IsCurrentMonth { get; }
    public bool IsToday { get; }
    public bool IsWeekend { get; }
    public string SubLabel { get; }
    public string LunarFullText { get; }
    public string? MilestoneName { get; }
    public CalendarMilestoneKind? MilestoneKind { get; }

    public bool IsHoliday => MilestoneKind == CalendarMilestoneKind.LegalHoliday;
    public bool IsSolarTerm => MilestoneKind == CalendarMilestoneKind.SolarTerm;
    public bool IsFestival => MilestoneKind == CalendarMilestoneKind.Festival;

    public bool HasExam { get; }
    public bool HasTask { get; }
    public bool HasManual { get; }
    public bool HasClassOnly { get; }
    public bool HasAnyDot => HasExam || HasTask || HasManual || HasClassOnly;
    public int ItemCount { get; }
    public IReadOnlyList<CalendarCellPreviewItem> PreviewItems { get; }
    public string OverflowText { get; }
    public bool HasOverflow => !string.IsNullOrEmpty(OverflowText);
    public string TooltipText { get; }

    [ObservableProperty]
    private bool _isSelected;

    public CalendarDayCellViewModel(
        CalendarDayMeta meta,
        bool isCurrentMonth,
        bool isToday,
        bool isSelected,
        int examCount,
        int taskCount,
        int manualCount,
        int classCount,
        IReadOnlyList<CalendarCellPreviewItem> previewItems,
        int overflowCount)
    {
        Date = meta.Date;
        DayNumberText = meta.Date.Day.ToString(CultureInfo.InvariantCulture);
        IsCurrentMonth = isCurrentMonth;
        IsToday = isToday;
        IsWeekend = meta.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        SubLabel = meta.CellSubLabel;
        LunarFullText = meta.LunarFullText;
        MilestoneName = meta.MilestoneName;
        MilestoneKind = meta.MilestoneKind;
        _isSelected = isSelected;

        HasExam = examCount > 0;
        HasTask = taskCount > 0;
        HasManual = manualCount > 0;
        ItemCount = examCount + taskCount + manualCount;
        HasClassOnly = ItemCount == 0 && classCount > 0;
        PreviewItems = previewItems;
        OverflowText = overflowCount > 0 ? $"+{overflowCount}" : string.Empty;

        var parts = new List<string>(4) { $"{meta.Date:yyyy-MM-dd} {meta.WeekdayText}" };
        if (!string.IsNullOrEmpty(meta.LunarFullText)) parts.Add(meta.LunarFullText);
        if (!string.IsNullOrEmpty(meta.MilestoneName)) parts.Add(meta.MilestoneName);
        if (examCount > 0) parts.Add($"{examCount} 场考试");
        if (taskCount + manualCount > 0) parts.Add($"{taskCount + manualCount} 项待办");
        if (classCount > 0) parts.Add($"{classCount} 节课");
        TooltipText = string.Join(" · ", parts);
    }
}

/// <summary>月视图「临近节气与节假日」可点击倒计时胶囊。</summary>
public sealed class CalendarMilestoneChip(CalendarMilestone milestone)
{
    public DateOnly Date { get; } = milestone.Date;
    public string Name { get; } = milestone.Name;
    public int DaysUntil { get; } = milestone.DaysUntil;
    public bool IsHoliday { get; } = milestone.Kind == CalendarMilestoneKind.LegalHoliday;
    public bool IsSolarTerm { get; } = milestone.Kind == CalendarMilestoneKind.SolarTerm;
    public string Label { get; } = milestone.DaysUntil == 0
        ? $"{milestone.Name} · 今天"
        : $"距{milestone.Name} {milestone.DaysUntil}天";
    public string Tooltip { get; } = $"{milestone.Date:yyyy年M月d日}（点击跳转到当天）";
}

/// <summary>
/// 轻量校园月历视图模型：聚合当前展示月份的农历/24 节气/法定节假日、
/// 平台作业、教务考试、自建/群通知日程与课表当日排课。
/// </summary>
public sealed partial class CalendarMonthViewModel : ViewModelBase
{
    private readonly Action _requestRefresh;
    private IReadOnlyDictionary<DateOnly, List<TodoItemViewModel>> _itemsByDate =
        new Dictionary<DateOnly, List<TodoItemViewModel>>();
    private IReadOnlyDictionary<DateOnly, List<ClassSessionViewModel>> _classesByDate =
        new Dictionary<DateOnly, List<ClassSessionViewModel>>();
    private IReadOnlyDictionary<DateOnly, CalendarDayMeta> _metaByDate =
        new Dictionary<DateOnly, CalendarDayMeta>();
    private string? _termStartDate;

    public CalendarMonthViewModel(Action requestRefresh)
    {
        _requestRefresh = requestRefresh;
        var today = DateOnly.FromDateTime(DateTime.Today);
        _displayYear = today.Year;
        _displayMonth = today.Month;
        _selectedDate = today;
    }

    [ObservableProperty]
    private int _displayYear;

    [ObservableProperty]
    private int _displayMonth;

    [ObservableProperty]
    private DateOnly _selectedDate;

    [ObservableProperty]
    private int _gridRows = 5;

    [ObservableProperty]
    private string _headerSubtitle = string.Empty;

    [ObservableProperty]
    private string _todayLunarText = string.Empty;

    [ObservableProperty]
    private string _monthSummaryText = string.Empty;

    [ObservableProperty]
    private string _selectedDateTitle = string.Empty;

    [ObservableProperty]
    private string _selectedLunarBadge = string.Empty;

    [ObservableProperty]
    private string _selectedMilestoneBadge = string.Empty;

    [ObservableProperty]
    private string _selectedWeekBadge = string.Empty;

    [ObservableProperty]
    private string _selectedAgendaSummary = string.Empty;

    public ObservableCollection<CalendarDayCellViewModel> Days { get; } = [];
    public ObservableCollection<TodoItemViewModel> SelectedExams { get; } = [];
    public ObservableCollection<TodoItemViewModel> SelectedTodos { get; } = [];
    public ObservableCollection<ClassSessionViewModel> SelectedClasses { get; } = [];
    public ObservableCollection<CalendarMilestoneChip> UpcomingMilestones { get; } = [];
    public ObservableCollection<CalendarMilestoneChip> HeaderCountdownChips { get; } = [];

    public string MonthTitle => $"{DisplayYear} 年 {DisplayMonth} 月";
    public string SelectedShortDateText => $"{SelectedDate:M月d日}";
    public string QuickAddPlaceholder => $"在 {SelectedDate:M月d日} 新建待办，按 Enter 添加…";
    public bool HasTodayLunar => !string.IsNullOrEmpty(TodayLunarText);
    public bool HasSelectedMilestone => !string.IsNullOrEmpty(SelectedMilestoneBadge);
    public bool HasSelectedLunar => !string.IsNullOrEmpty(SelectedLunarBadge);
    public bool HasSelectedWeek => !string.IsNullOrEmpty(SelectedWeekBadge);
    public bool HasSelectedExams => SelectedExams.Count > 0;
    public bool HasSelectedTodos => SelectedTodos.Count > 0;
    public bool HasSelectedClasses => SelectedClasses.Count > 0;
    public bool HasNoSelectedAgenda => SelectedExams.Count == 0 && SelectedTodos.Count == 0 && SelectedClasses.Count == 0;
    public bool HasUpcomingMilestones => UpcomingMilestones.Count > 0;
    public bool HasHeaderCountdown => HeaderCountdownChips.Count > 0;

    partial void OnDisplayYearChanged(int value) => OnPropertyChanged(nameof(MonthTitle));
    partial void OnDisplayMonthChanged(int value) => OnPropertyChanged(nameof(MonthTitle));
    partial void OnTodayLunarTextChanged(string value) => OnPropertyChanged(nameof(HasTodayLunar));
    partial void OnSelectedDateChanged(DateOnly value)
    {
        OnPropertyChanged(nameof(SelectedShortDateText));
        OnPropertyChanged(nameof(QuickAddPlaceholder));
    }
    partial void OnSelectedMilestoneBadgeChanged(string value) => OnPropertyChanged(nameof(HasSelectedMilestone));
    partial void OnSelectedLunarBadgeChanged(string value) => OnPropertyChanged(nameof(HasSelectedLunar));
    partial void OnSelectedWeekBadgeChanged(string value) => OnPropertyChanged(nameof(HasSelectedWeek));

    public void PreviousMonth()
    {
        var cur = new DateOnly(DisplayYear, DisplayMonth, 1).AddMonths(-1);
        NavigateToMonth(cur.Year, cur.Month, keepOrFirst: true);
    }

    public void NextMonth()
    {
        var cur = new DateOnly(DisplayYear, DisplayMonth, 1).AddMonths(1);
        NavigateToMonth(cur.Year, cur.Month, keepOrFirst: true);
    }

    public void GoToday(DateOnly? todayOverride = null)
    {
        var target = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        DisplayYear = target.Year;
        DisplayMonth = target.Month;
        SelectedDate = target;
        _requestRefresh();
    }

    public void SelectDate(DateOnly date)
    {
        var monthChanged = date.Year != DisplayYear || date.Month != DisplayMonth;
        SelectedDate = date;
        if (monthChanged)
        {
            DisplayYear = date.Year;
            DisplayMonth = date.Month;
            _requestRefresh();
            return;
        }

        foreach (var cell in Days)
            cell.IsSelected = cell.Date == date;

        RebuildSelectedAgenda();
    }

    private void NavigateToMonth(int year, int month, bool keepOrFirst)
    {
        DisplayYear = year;
        DisplayMonth = month;
        if (keepOrFirst)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            SelectedDate = (today.Year == year && today.Month == month)
                ? today
                : new DateOnly(year, month, 1);
        }
        _requestRefresh();
    }

    /// <summary>按当前月份批量刷新 42 格日期数据与选中日议程。</summary>
    public void Rebuild(
        IReadOnlyList<TodoItemViewModel> allItems,
        Func<DateOnly, int, IReadOnlyList<ClassSessionViewModel>> expandClasses,
        string? termStartDate,
        DateOnly? todayOverride = null)
    {
        _termStartDate = termStartDate;
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var todaySnap = ChineseCalendarService.GetSnapshot(today, 90);
        var lunarPart = string.IsNullOrEmpty(todaySnap.LunarDateText) ? string.Empty : $" · 农历{todaySnap.LunarDateText}";
        var hitPart = todaySnap.TodayMilestone is { } todayHit ? $" · {todayHit.Name}" : string.Empty;
        HeaderSubtitle = $"今日 {today:M月d日} {todaySnap.WeekdayText}{lunarPart}{hitPart}";
        TodayLunarText = string.IsNullOrEmpty(todaySnap.LunarDateText)
            ? string.Empty
            : $"农历{todaySnap.LunarDateText}";

        UpcomingMilestones.Clear();
        if (todaySnap.TodayMilestone is { } hitM)
            UpcomingMilestones.Add(new CalendarMilestoneChip(hitM));
        foreach (var m in todaySnap.Upcoming.Take(UpcomingMilestones.Count == 0 ? 3 : 2))
            UpcomingMilestones.Add(new CalendarMilestoneChip(m));
        OnPropertyChanged(nameof(HasUpcomingMilestones));

        // 右上角节日倒计时（最多 2 枚：优先展示当天节点 + 最近节假日/传统节日，再补最近节气，按天数升序）
        HeaderCountdownChips.Clear();
        var picked = new List<CalendarMilestone>(2);
        if (todaySnap.TodayMilestone is { } todayM)
            picked.Add(todayM);

        var nearestFestival = todaySnap.Upcoming.FirstOrDefault(
            m => m.Kind is CalendarMilestoneKind.LegalHoliday or CalendarMilestoneKind.Festival);
        if (!string.IsNullOrEmpty(nearestFestival.Name)
            && picked.Count < 2
            && !picked.Any(x => x.Date == nearestFestival.Date && x.Name == nearestFestival.Name))
        {
            picked.Add(nearestFestival);
        }

        foreach (var m in todaySnap.Upcoming)
        {
            if (picked.Count >= 2) break;
            if (picked.Any(x => x.Date == m.Date && x.Name == m.Name)) continue;
            picked.Add(m);
        }

        foreach (var m in picked.OrderBy(x => x.DaysUntil))
            HeaderCountdownChips.Add(new CalendarMilestoneChip(m));
        OnPropertyChanged(nameof(HasHeaderCountdown));

        var gridMeta = ChineseCalendarService.GetMonthGridMetadata(DisplayYear, DisplayMonth);
        GridRows = Math.Max(5, gridMeta.Count / 7);
        var gridStart = gridMeta[0].Date;
        var gridEnd = gridMeta[^1].Date;

        var metaMap = new Dictionary<DateOnly, CalendarDayMeta>(gridMeta.Count);
        foreach (var m in gridMeta)
            metaMap[m.Date] = m;
        _metaByDate = metaMap;

        // 按有效截止日期分桶全部非公告待办（含作业、考试、自建待办）
        var itemBuckets = new Dictionary<DateOnly, List<TodoItemViewModel>>();
        foreach (var item in allItems)
        {
            if (item.Kind == TodoKind.Announcement) continue;
            if (item.Model.EffectiveDueAt is not { } due) continue;
            var d = DateOnly.FromDateTime(due.LocalDateTime);
            if (d < gridStart || d > gridEnd) continue;
            if (!itemBuckets.TryGetValue(d, out var list))
            {
                list = [];
                itemBuckets[d] = list;
            }
            list.Add(item);
        }
        _itemsByDate = itemBuckets;

        // 一次性展开整月网格范围（35 或 42 天）的排课（耗时 < 1 ms）
        var classBuckets = new Dictionary<DateOnly, List<ClassSessionViewModel>>();
        var expanded = expandClasses(gridStart, gridMeta.Count);
        foreach (var cls in expanded)
        {
            if (!DateOnly.TryParseExact(cls.Model.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            if (d < gridStart || d > gridEnd) continue;
            if (!classBuckets.TryGetValue(d, out var list))
            {
                list = [];
                classBuckets[d] = list;
            }
            list.Add(cls);
        }
        _classesByDate = classBuckets;

        // 填充 42 格
        var monthExamCount = 0;
        var monthTodoCount = 0;
        Days.Clear();
        foreach (var meta in gridMeta)
        {
            var isCurMonth = meta.Date.Year == DisplayYear && meta.Date.Month == DisplayMonth;
            var dayItems = itemBuckets.TryGetValue(meta.Date, out var di) ? di : null;
            var dayClasses = classBuckets.TryGetValue(meta.Date, out var dc) ? dc : null;

            var examCount = 0;
            var taskCount = 0;
            var manualCount = 0;
            var previewItems = new List<CalendarCellPreviewItem>(4);
            var overflowCount = 0;
            if (dayItems is not null)
            {
                var orderedForPreview = dayItems
                    .OrderBy(it => (it.IsExam || it.Model.Source == TodoSource.Exam) ? 0 : 1)
                    .ThenBy(it => it.IsEffectivelyCompleted ? 1 : 0)
                    .ThenBy(it => it.Model.EffectiveDueAt)
                    .ToList();

                foreach (var it in orderedForPreview)
                {
                    var isExam = it.IsExam || it.Model.Source == TodoSource.Exam;
                    var isManual = it.Model.Source == TodoSource.Manual;
                    if (isExam) examCount++;
                    else if (isManual) manualCount++;
                    else taskCount++;

                    if (previewItems.Count < 4)
                        previewItems.Add(new CalendarCellPreviewItem(it.CardTitle, isExam, isManual, it.IsEffectivelyCompleted));
                    else
                        overflowCount++;
                }
            }

            if (isCurMonth)
            {
                monthExamCount += examCount;
                monthTodoCount += taskCount + manualCount;
            }

            Days.Add(new CalendarDayCellViewModel(
                meta: meta,
                isCurrentMonth: isCurMonth,
                isToday: meta.Date == today,
                isSelected: meta.Date == SelectedDate,
                examCount: examCount,
                taskCount: taskCount,
                manualCount: manualCount,
                classCount: dayClasses?.Count ?? 0,
                previewItems: previewItems,
                overflowCount: overflowCount));
        }

        var summaryParts = new List<string>(2);
        if (monthTodoCount > 0) summaryParts.Add($"{monthTodoCount} 项待办");
        if (monthExamCount > 0) summaryParts.Add($"{monthExamCount} 场考试");
        MonthSummaryText = summaryParts.Count > 0
            ? $"本月 {string.Join(" · ", summaryParts)}"
            : "本月暂无排期日程";

        RebuildSelectedAgenda();
    }

    private void RebuildSelectedAgenda()
    {
        var d = SelectedDate;
        if (!_metaByDate.TryGetValue(d, out var meta))
        {
            var snap = ChineseCalendarService.GetSnapshot(d, 1);
            meta = new CalendarDayMeta(
                d, snap.WeekdayText, snap.LunarDateText, snap.LunarDateText,
                snap.TodayMilestone?.Name, snap.TodayMilestone?.Kind);
        }

        SelectedDateTitle = $"{d:M月d日} {meta.WeekdayText}";
        SelectedLunarBadge = meta.LunarFullText;
        SelectedMilestoneBadge = meta.MilestoneName ?? string.Empty;
        SelectedWeekBadge = TryFormatSemesterWeek(d, _termStartDate);

        SelectedExams.Clear();
        SelectedTodos.Clear();
        SelectedClasses.Clear();

        if (_itemsByDate.TryGetValue(d, out var items))
        {
            var ordered = items
                .OrderBy(i => i.IsEffectivelyCompleted)
                .ThenBy(i => i.Model.EffectiveDueAt)
                .ToList();
            foreach (var it in ordered)
            {
                if (it.IsExam || it.Model.Source == TodoSource.Exam)
                    SelectedExams.Add(it);
                else
                    SelectedTodos.Add(it);
            }
        }

        if (_classesByDate.TryGetValue(d, out var classes))
        {
            foreach (var c in classes.OrderBy(x => x.StartTimeText, StringComparer.Ordinal))
                SelectedClasses.Add(c);
        }

        OnPropertyChanged(nameof(HasSelectedExams));
        OnPropertyChanged(nameof(HasSelectedTodos));
        OnPropertyChanged(nameof(HasSelectedClasses));
        OnPropertyChanged(nameof(HasNoSelectedAgenda));

        var parts = new List<string>(3);
        if (SelectedExams.Count > 0) parts.Add($"{SelectedExams.Count} 场考试");
        if (SelectedTodos.Count > 0) parts.Add($"{SelectedTodos.Count} 项待办");
        if (SelectedClasses.Count > 0) parts.Add($"{SelectedClasses.Count} 节课");
        SelectedAgendaSummary = parts.Count > 0
            ? string.Join(" · ", parts)
            : "当日无课程与截止事项";
    }

    private static string TryFormatSemesterWeek(DateOnly date, string? termStartDate)
    {
        if (string.IsNullOrWhiteSpace(termStartDate)) return string.Empty;
        if (!DateOnly.TryParseExact(termStartDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            return string.Empty;
        var diff = date.DayNumber - start.DayNumber;
        if (diff < 0) return string.Empty;
        var week = diff / 7 + 1;
        return week is >= 1 and <= 25 ? $"第 {week} 周" : string.Empty;
    }
}
