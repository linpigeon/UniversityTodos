using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private CalendarMonthViewModel? _calendar;

    /// <summary>「计划内」内嵌轻量月历视图模型（按需惰性初始化）。</summary>
    public CalendarMonthViewModel Calendar
    {
        get
        {
            if (_calendar is null)
            {
                _calendar = new CalendarMonthViewModel(() => RefreshCalendar(force: true));
                _calendar.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(CalendarMonthViewModel.SelectedDate))
                        OnPropertyChanged(nameof(AddTodoMenuLabel));
                };
            }
            return _calendar;
        }
    }

    /// <summary>「计划内」页面当前是否处于月历模式（false=列表，true=月历）。</summary>
    [ObservableProperty]
    private bool _plannedCalendarMode;

    /// <summary>是否在页头展示「列表 | 月历」切换分段（仅在「计划内」非搜索态展示）。</summary>
    public bool ShowPlannedViewSwitch => !IsSearching && SelectedNav?.Key == "planned";

    /// <summary>当前是否展示「计划内」月历视图。</summary>
    public bool ShowPlannedCalendar => ShowPlannedViewSwitch && PlannedCalendarMode;

    public bool IsPlannedListMode => !PlannedCalendarMode;
    public bool IsPlannedCalendarMode => PlannedCalendarMode;

    /// <summary>悬浮合并按钮里「新建待办」菜单项的动态文案（月历模式自动提示选中的日期）。</summary>
    public string AddTodoMenuLabel => ShowPlannedCalendar
        ? $"新建待办（{Calendar.SelectedDate:M月d日}）"
        : "新建待办";

    partial void OnPlannedCalendarModeChanged(bool value)
    {
        NotifyPlannedCalendarChanged();
        if (ShowPlannedCalendar)
            RefreshCalendar(force: true);
    }

    public void SetPlannedCalendarMode(bool calendarMode)
    {
        if (PlannedCalendarMode == calendarMode)
        {
            if (calendarMode && ShowPlannedCalendar) RefreshCalendar(force: true);
            return;
        }
        PlannedCalendarMode = calendarMode;
    }

    /// <summary>切到「计划内 → 月历」视图并定位到指定日期（默认今天），供「节气与节假日」卡片一键直达。</summary>
    public void OpenPlannedCalendar(DateOnly? focusDate = null)
    {
        PlannedCalendarMode = true;
        if (focusDate is { } d)
            Calendar.GoToday(d);
        else
            Calendar.GoToday();
        NavigateToKey("planned");
        RefreshCalendar(force: true);
    }

    /// <summary>在月历右侧快捷输入框按 Enter 为当前选中日期秒建一条待办。</summary>
    public async Task<bool> QuickAddCalendarTodoAsync(string rawTitle, DateOnly date)
    {
        var title = (rawTitle ?? string.Empty).Trim();
        if (title.Length == 0) return false;

        var dueAt = new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)));
        var draft = new ManualTodoDraft(
            Title: title,
            DueAt: dueAt,
            RemindAt: null,
            Priority: Models.TodoPriority.Normal,
            Tags: [],
            Note: null,
            Location: null,
            EndAt: null);
        await AddManualTodoAsync(draft);
        RefreshCalendar(force: true);
        return true;
    }

    private void NotifyPlannedCalendarChanged()
    {
        OnPropertyChanged(nameof(ShowPlannedViewSwitch));
        OnPropertyChanged(nameof(ShowPlannedCalendar));
        OnPropertyChanged(nameof(IsPlannedListMode));
        OnPropertyChanged(nameof(IsPlannedCalendarMode));
        OnPropertyChanged(nameof(ShowQuickAddBar));
        OnPropertyChanged(nameof(ShowDesktopFilterBar));
        OnPropertyChanged(nameof(ShowListLayoutControls));
        OnPropertyChanged(nameof(ShowQuickFilterChips));
        OnPropertyChanged(nameof(ShowHideDoneToggle));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ListSubtitle));
        OnPropertyChanged(nameof(AddTodoMenuLabel));
    }

    /// <summary>当月历处于打开态（或 force=true）时，聚合全量待办/考试与当月排课刷新月历。</summary>
    internal void RefreshCalendar(bool force = false)
    {
        if (!force && !ShowPlannedCalendar) return;
        IReadOnlyList<TodoItemViewModel> source = _cache.Count > 0 ? _cache : List.Items;
        Calendar.Rebuild(
            allItems: source,
            expandClasses: ExpandClassesForRange,
            termStartDate: CurrentTermStartDate);
    }

    private IReadOnlyList<ClassSessionViewModel> ExpandClassesForRange(DateOnly fromDate, int days)
    {
        if (string.IsNullOrWhiteSpace(CurrentTermStartDate) || days <= 0)
            return [];

        var items = Services.Timetable.ForTerm(
            _scheduleFile.Items,
            AppSettings.ResolveDisplayTerm(AppSettings.Current.Term));
        var sessions = Services.Timetable.Expand(
            items,
            CurrentTermStartDate,
            _scheduleFile.PeriodSchedules,
            _scheduleFile.Periods,
            fromDate: fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            days: days,
            overrides: _scheduleFile.Overrides);
        return sessions.Select(s => new ClassSessionViewModel(s)).ToList();
    }
}
