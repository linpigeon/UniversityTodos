using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>
/// 周视图里的一个课块（跨多个节次的整块）。
/// <para>
/// 位置与尺寸由 <see cref="Services.TimetableLayout"/> 一次算好（绝对像素坐标），
/// 视图只负责把矩形摆到画布上——这样跨节次占高、同格多门课分栏这两件事
/// 都不必依赖布局控件的能力。
/// </para>
/// </summary>
public sealed partial class TimetableBlockViewModel : ViewModelBase
{
    private readonly double _rowHeight;

    public TimetableBlockViewModel(
        ScheduleItem item,
        TimetableViewModels owner,
        TimetableLayout.BlockRect rect,
        string? resolvedStartTime = null,
        string? resolvedEndTime = null,
        string? matchedScheduleName = null,
        bool isCustomTime = false,
        int? displayWeekday = null,
        string? blockDate = null,
        string? overrideLocation = null,
        int? overrideStartPeriod = null,
        int? overrideEndPeriod = null,
        string? overrideBadgeText = null,
        bool? isCurrentWeekOverride = null)
    {
        Model = item;
        Rect = rect;
        _rowHeight = owner.CurrentRowHeight;
        CompactMode = owner.CompactMode;
        var palette = CourseColor.Resolve(item.Name, item.CustomColor, owner.IsDarkTheme);
        Fill = palette.Fill;
        Line = palette.Line;
        TextColor = palette.Text;
        Name = string.IsNullOrWhiteSpace(item.Name) ? "（未命名课程）" : item.Name;
        DisplayWeekday = displayWeekday ?? item.Weekday;
        BlockDate = blockDate ?? string.Empty;
        Location = overrideLocation ?? item.Location;
        DisplayStartPeriod = overrideStartPeriod ?? item.StartPeriod;
        DisplayEndPeriod = overrideEndPeriod ?? item.EndPeriod;
        OverrideBadgeText = overrideBadgeText ?? string.Empty;
        DetailText = string.Join(" · ",
            new[] { item.Teacher, Location }.Where(s => !string.IsNullOrWhiteSpace(s)));
        StartTime = string.IsNullOrWhiteSpace(resolvedStartTime) ? item.StartTime : resolvedStartTime;
        EndTime = string.IsNullOrWhiteSpace(resolvedEndTime) ? item.EndTime : resolvedEndTime;
        MatchedScheduleName = matchedScheduleName ?? string.Empty;
        IsCustomTime = isCustomTime;
        _isCurrentWeek = isCurrentWeekOverride ?? owner.IsCourseActiveInWeek(item);
    }

    public ScheduleItem Model { get; }

    /// <summary>创建时的移动紧凑模式（课块在窄卡片里允许更早显示地点）。</summary>
    public bool CompactMode { get; }

    /// <summary>画布上的矩形（绝对定位）。</summary>
    public TimetableLayout.BlockRect Rect { get; }

    public string Name { get; }

    public double X => Rect.X;

    public double Y => Rect.Y;

    public double Width => Rect.Width;

    public double Height => Rect.Height;

    /// <summary>课块底色（按课程名稳定取色）。</summary>
    public string Fill { get; }

    /// <summary>课块左边线与强调色。</summary>
    public string Line { get; }

    /// <summary>文字色（与底色配套，保证对比度）。</summary>
    public string TextColor { get; }

    public string? Teacher => Model.Teacher;

    public bool ShowTeacher => CompactMode && !string.IsNullOrWhiteSpace(Teacher);

    public string? Location { get; }

    /// <summary>实际展示所在的星期列（正常等于 Model.Weekday，按日调休时为调休目标列）。</summary>
    public int DisplayWeekday { get; }

    /// <summary>该课块在当前显示周对应的具体日期（yyyy-MM-dd）；未配置开学基准时为空。</summary>
    public string BlockDate { get; }
    public bool HasBlockDate => BlockDate.Length > 0;

    public int DisplayStartPeriod { get; }
    public int DisplayEndPeriod { get; }

    /// <summary>单次调课/调休角标（如「已调课」「调休」）。</summary>
    public string OverrideBadgeText { get; }
    public bool HasOverrideBadge => OverrideBadgeText.Length > 0;

    /// <summary>可选学分文案（如「3.5 学分」）。</summary>
    public string CreditText => Model.Credit is > 0 ? $"{Model.Credit:0.#} 学分" : string.Empty;
    public bool HasCredit => CreditText.Length > 0;

    /// <summary>可选课程备注。</summary>
    public string NoteText => (Model.Note ?? string.Empty).Trim();
    public bool HasNote => NoteText.Length > 0;

    /// <summary>是否设置了自定义主题色。</summary>
    public bool HasCustomColor => !string.IsNullOrWhiteSpace(Model.CustomColor);

    /// <summary>教师与地点的合并副标题（空则整行不显示）。</summary>
    public string DetailText { get; }

    public bool HasDetail => DetailText.Length > 0;

    /// <summary>节次文案（如「3-4 节」）。</summary>
    public string PeriodText => DisplayStartPeriod == DisplayEndPeriod
        ? $"第 {DisplayStartPeriod} 节"
        : $"{DisplayStartPeriod}-{DisplayEndPeriod} 节";

    /// <summary>本课块实际解析出的上课开始时间（按周次/星期/教室命中对应时间表）。</summary>
    public string StartTime { get; }

    /// <summary>本课块实际解析出的下课结束时间。</summary>
    public string EndTime { get; }

    /// <summary>时间文案（由命中的节次时间表推导）。</summary>
    public string TimeText => $"{StartTime}-{EndTime}";

    /// <summary>命中的时间表方案名（如「错峰作息（博文/敏学/怀德）」）。</summary>
    public string MatchedScheduleName { get; }

    /// <summary>是否命中与左侧基准时间轴不同的错峰/定制时间。</summary>
    public bool IsCustomTime { get; }

    /// <summary>桌面课块内是否直接显示错峰时间（仅当与左侧基准不同且卡片足够高宽时展示，避免拥挤）。</summary>
    public bool ShowBlockTime => !CompactMode && IsCustomTime && CanShowDetail && CanShowLocation;

    /// <summary>详情面板时间横幅文案：错峰时同时给出命中的方案名便于核对。</summary>
    public string DetailTimeText => IsCustomTime && MatchedScheduleName.Length > 0
        ? $"{TimeText} · {MatchedScheduleName}"
        : TimeText;

    /// <summary>周次文案（如「1-16 周」或「1-15 周(单)」）。</summary>
    public string WeekText
    {
        get
        {
            var range = Model.StartWeek == Model.EndWeek
                ? $"{Model.StartWeek} 周"
                : $"{Model.StartWeek}-{Model.EndWeek} 周";
            return Model.WeekParity switch
            {
                WeekParity.Odd => $"{range}(单)",
                WeekParity.Even => $"{range}(双)",
                _ => range,
            };
        }
    }

    /// <summary>这一周是否真的有这门课（否则是「其它周次」的课，弱化显示）。</summary>
    [ObservableProperty]
    private bool _isCurrentWeek;

    partial void OnIsCurrentWeekChanged(bool value)
    {
        OnPropertyChanged(nameof(IsOtherWeek));
        OnPropertyChanged(nameof(WeekBadge));
        OnPropertyChanged(nameof(Tooltip));
    }

    /// <summary>不是本周的课（仅当「显示其它周次课程」打开时才会出现在网格里）。</summary>
    public bool IsOtherWeek => !IsCurrentWeek;

    /// <summary>课块角标：非本周时标出它实际是哪几周，避免看起来像「排错了」。</summary>
    public string WeekBadge => IsCurrentWeek ? string.Empty : WeekText;

    /// <summary>课块高度是否够显示副标题（只有一行高时挤不下）。</summary>
    public bool CanShowDetail => Height >= _rowHeight + 8;

    /// <summary>
    /// 课块宽度是否够显示地点。
    /// <para>
    /// 桌面在 960–1180px 窗口七列平铺时每列约 84–115px，允许从 72px 起显示地点（超长用省略号）；
    /// 移动紧凑模式一天只有约 34–40px，仍保留地点并允许完整换行。
    /// </para>
    /// </summary>
    public bool CanShowLocation => Width >= (CompactMode ? 24 : 72);

    /// <summary>提示：课程、时间、周次、教师地点，供 hover 显示完整信息。</summary>
    public string Tooltip
    {
        get
        {
            var head = IsCurrentWeek ? Name : $"{Name}（{WeekText}，本周不上）";
            return $"{head}\n{PeriodText} {DetailTimeText}\n{WeekText}"
                   + (HasDetail ? $"\n{DetailText}" : string.Empty);
        }
    }
}

/// <summary>周视图的一天列表头（星期 + 日期，以及「今天」标记）。</summary>
public sealed partial class TimetableDayHeaderViewModel : ViewModelBase
{
    public TimetableDayHeaderViewModel(
        int weekday, string name, string dateText, bool isToday, bool compactMode = false,
        string? dateIso = null, string? overrideBadge = null)
    {
        Weekday = weekday;
        DayName = name;
        DateText = dateText;
        IsToday = isToday;
        CompactMode = compactMode;
        DateIso = dateIso ?? string.Empty;
        OverrideBadge = overrideBadge ?? string.Empty;
    }

    public bool CompactMode { get; }

    /// <summary>星期（1 = 周一 … 7 = 周日）。</summary>
    public int Weekday { get; }

    /// <summary>「周一」这类星期文案。</summary>
    public string DayName { get; }

    /// <summary>移动紧凑表头使用「一」这类单字星期。</summary>
    public string ShortDayName => DayName.StartsWith("周", StringComparison.Ordinal)
        ? DayName[1..]
        : DayName;

    /// <summary>日期文案（未配置学期基准时为空）。</summary>
    [ObservableProperty]
    private string _dateText = string.Empty;

    /// <summary>该列完整 ISO 日期（yyyy-MM-dd）。</summary>
    [ObservableProperty]
    private string _dateIso = string.Empty;

    /// <summary>按日调休/放假角标（如「调休·周二」「放假」）。</summary>
    [ObservableProperty]
    private string _overrideBadge = string.Empty;

    public bool HasOverrideBadge => OverrideBadge.Length > 0;

    /// <summary>是否今天（列头高亮）。</summary>
    [ObservableProperty]
    private bool _isToday;

    public bool HasDate => DateText.Length > 0;

    partial void OnDateTextChanged(string value) => OnPropertyChanged(nameof(HasDate));

    partial void OnOverrideBadgeChanged(string value) => OnPropertyChanged(nameof(HasOverrideBadge));

    public void Update(string dateText, string dateIso, bool isToday, string overrideBadge)
    {
        DateText = dateText;
        DateIso = dateIso;
        IsToday = isToday;
        OverrideBadge = overrideBadge;
    }
}

/// <summary>课表左侧的节次刻度（第 N 节 + 时间）。</summary>
public sealed class TimetablePeriodViewModel(int period, string timeText, double top, double height, bool compactMode = false)
{
    public int Period { get; } = period;

    /// <summary>节次序号文案。</summary>
    public string Label { get; } = period.ToString();

    /// <summary>该节起止时间（停用节次为空）。</summary>
    public string TimeText { get; } = timeText;

    /// <summary>该节的开始时间（紧凑刻度只显示开始时间）。</summary>
    public string StartTimeText { get; } = timeText.Length == 0
        ? string.Empty
        : timeText.Split('-')[0].Trim();

    /// <summary>该节的结束时间；移动刻度与开始时间分行显示。</summary>
    public string EndTimeText { get; } = timeText.Contains('-')
        ? timeText.Split('-', 2)[1].Trim()
        : string.Empty;

    public bool HasTime => TimeText.Length > 0;

    /// <summary>桌面刻度：节次 + 完整起止时间。</summary>
    public bool ShowFullTime => !compactMode;

    /// <summary>移动紧凑刻度：节次、开始时间、结束时间分行显示。</summary>
    public bool ShowCompactTime => compactMode;

    /// <summary>在网格画布上的顶部位置。</summary>
    public double Top { get; } = top;

    /// <summary>行高。</summary>
    public double Height { get; } = height;
}

/// <summary>
/// 课表视图模型：周次切换、按周投影网格、教务导入入口、课程详情与「下一节课」。
/// <para>
/// 网格是**时间轴**：行 = 节次、列 = 星期，课块按绝对像素矩形摆放，
/// 因此「1-2 节」的课真的占两行高，第 3 节紧接其下。
/// </para>
/// <para>
/// 「本周不上、但整个学期有这门课」的条目默认**不画**（与开源课表类应用一致：
/// 网格只呈现这一周真实要上的课），打开开关后以淡化样式画出并标注实际周次。
/// </para>
/// </summary>
public sealed partial class TimetableViewModels : ViewModelBase
{
    /// <summary>
    /// 节次刻度列宽度（与视图一致）。
    /// <para>
    /// 要放得下 <c>08:00-08:45</c> 这串时间（字号 9）。54px 时会被裁成「08:00-08:4」——
    /// 因为刻度内容要居中，两边都得留出余量，不能按文字裸宽算。
    /// </para>
    /// </summary>
    public const double PeriodColumnWidth = 68;

    /// <summary>移动紧凑模式的节次刻度列宽；桌面仍用 <see cref="PeriodColumnWidth"/>。</summary>
    public const double CompactPeriodColumnWidth = 38;

    /// <summary>桌面自适应模式下的最小单天宽度：窄桌面窗下也能 7 天同屏自适应，无需强制横滚。</summary>
    public const double DesktopMinDayWidth = 64;

    /// <summary>桌面分栏后的最小单栏宽度（允许 2 栏并发课在 960px 窄桌面窗下仍可完整同屏展示）。</summary>
    public const double DesktopMinColumnWidth = 40;

    /// <summary>移动紧凑模式的最小天宽（≈36，取 34 以保证 320dp 七列同屏不横滚）。</summary>
    public const double CompactMinDayWidth = 34;

    /// <summary>移动紧凑模式分栏后的最小栏宽。</summary>
    public const double CompactMinColumnWidth = 18;

    /// <summary>桌面模式单节自适应行高下限/上限（窗口变矮可紧凑到 44，拉高最大化可拉伸到 96）。</summary>
    private const double DesktopMinRowHeight = 44;
    private const double DesktopMaxRowHeight = 96;

    /// <summary>移动紧凑模式单节自适应行高上限（下限保持 56 避免多行课程名被裁切）。</summary>
    private const double CompactMaxRowHeight = 78;

    /// <summary>
    /// 当前实际使用的节次刻度列宽。视图宽度、网格可用宽度都按它计算；
    /// 桌面是 68，移动紧凑是 38。
    /// </summary>
    public double VisiblePeriodColumnWidth =>
        CompactMode ? CompactPeriodColumnWidth : PeriodColumnWidth;

    /// <summary>移动紧凑模式：七列同屏、更小的刻度列与课块。</summary>
    [ObservableProperty]
    private bool _compactMode;

    partial void OnCompactModeChanged(bool value)
    {
        OnPropertyChanged(nameof(VisiblePeriodColumnWidth));
        RebuildRequested?.Invoke();
    }

    /// <summary>网格最小高度：避免空节次表时画布塌成一条。</summary>
    private const double MinGridHeight = 520;

    /// <summary>网格总宽度（由视图在尺寸变化时写入）。</summary>
    [ObservableProperty]
    private double _gridWidth = 900;

    partial void OnGridWidthChanged(double value)
    {
        if (!_suppressViewportRebuild) RebuildRequested?.Invoke();
    }

    /// <summary>网格可视区高度（由视图在尺寸变化时写入；0 表示未指定，沿用默认 56 行高）。</summary>
    [ObservableProperty]
    private double _gridViewportHeight;

    partial void OnGridViewportHeightChanged(double value)
    {
        if (!_suppressViewportRebuild) RebuildRequested?.Invoke();
    }

    /// <summary>当前重建使用的单节行高（随视口高度自适应，默认 56）。</summary>
    public double CurrentRowHeight { get; private set; } = TimetableLayout.PeriodRowHeight;

    private bool _suppressViewportRebuild;

    /// <summary>一次性更新视口宽与高，拖拽窗口缩放时合并为单次网格重建，避免重复排版抖动。</summary>
    public void UpdateViewportSize(double totalWidth, double viewportHeight)
    {
        var widthChanged = totalWidth > 0 && Math.Abs(GridWidth - totalWidth) >= 0.5;
        var heightChanged = viewportHeight > 0 && Math.Abs(GridViewportHeight - viewportHeight) >= 0.5;
        if (!widthChanged && !heightChanged) return;

        _suppressViewportRebuild = true;
        try
        {
            if (widthChanged) GridWidth = totalWidth;
            if (heightChanged) GridViewportHeight = viewportHeight;
        }
        finally
        {
            _suppressViewportRebuild = false;
        }

        RebuildRequested?.Invoke();
    }

    /// <summary>当前显示的周次（1 基）。</summary>
    [ObservableProperty]
    private int _weekNumber = 1;

    /// <summary>
    /// 周次变了就重算网格。
    /// <para>
    /// <b>这条不能少</b>：<see cref="MainViewModel.ShiftTimetableWeek"/> 只改这个属性，
    /// 漏掉它就会出现「周次变了、课表没变」——箭头点了像没反应
    /// （实测踩过：重写时把这一条弄丢了，WeekNumber 从 7 一路加到 11，WeekLabel 还停在「第 7 周」）。
    /// </para>
    /// </summary>
    partial void OnWeekNumberChanged(int value)
    {
        OnPropertyChanged(nameof(WeekNavText));
        RebuildRequested?.Invoke();
    }

    /// <summary>是否配置了学期第一周（决定是否显示日期）。</summary>
    [ObservableProperty]
    private bool _hasTermAnchor;

    /// <summary>周次提示（如「第 3 周 · 09-21 ~ 09-27」）。</summary>
    [ObservableProperty]
    private string _weekLabel = string.Empty;

    /// <summary>移动紧凑头部的周次按钮文案。</summary>
    public string WeekNavText => $"第 {WeekNumber} 周";

    /// <summary>当前显示的周次是不是「今天所在的周」（决定是否高亮今天）。</summary>
    [ObservableProperty]
    private bool _isCurrentWeekDisplayed = true;

    /// <summary>本周课程数（表头副标题用）。</summary>
    [ObservableProperty]
    private int _blockCount;

    partial void OnBlockCountChanged(int value) => OnPropertyChanged(nameof(BlockCountText));

    /// <summary>移动紧凑头部的课程数文案。</summary>
    public string BlockCountText => $"{BlockCount} 节";

    /// <summary>「下一节课」提示（如「下一节：高等数学 · 10:00 明德楼B107」）。</summary>
    [ObservableProperty]
    private string _nextClassText = string.Empty;

    /// <summary>下一节课是否有内容（控制提示条可见性）。</summary>
    public bool HasNextClass => NextClassText.Length > 0;

    partial void OnNextClassTextChanged(string value) => OnPropertyChanged(nameof(HasNextClass));

    /// <summary>是否显示周六周日（桌面宽度足够时默认显示）。</summary>
    [ObservableProperty]
    private bool _showWeekend = true;

    partial void OnShowWeekendChanged(bool value) => RebuildRequested?.Invoke();

    /// <summary>是否把「其它周次」的课程也画出来（淡化 + 标注周次）。</summary>
    [ObservableProperty]
    private bool _showOtherWeeks;

    partial void OnShowOtherWeeksChanged(bool value) => RebuildRequested?.Invoke();

    /// <summary>当前选中的课块（点击课块后显示详情面板）。</summary>
    [ObservableProperty]
    private TimetableBlockViewModel? _selectedBlock;

    public bool HasSelection => SelectedBlock is not null;

    partial void OnSelectedBlockChanged(TimetableBlockViewModel? value) =>
        OnPropertyChanged(nameof(HasSelection));

    /// <summary>当前主题是否深色（决定课程配色取哪一套）。</summary>
    public bool IsDarkTheme { get; private set; }

    /// <summary>课块（绝对定位，按画布摆放）。重建完成后一次性替换，避免逐条触发集合通知。</summary>
    public IReadOnlyList<TimetableBlockViewModel> Blocks { get; private set; } = [];

    /// <summary>节次刻度（左侧一列）。</summary>
    public IReadOnlyList<TimetablePeriodViewModel> Periods { get; private set; } = [];

    /// <summary>星期列表头。</summary>
    public IReadOnlyList<TimetableDayHeaderViewModel> DayHeaders { get; private set; } = [];

    /// <summary>网格内容高度（视图据此设置画布高度）。</summary>
    [ObservableProperty]
    private double _gridHeight = MinGridHeight;

    /// <summary>7 天区域的宽度（画布宽度）。随分栏数与控件宽度变化。</summary>
    public double DaysWidth => _daysWidth;

    private double _daysWidth = 900;

    /// <summary>本周是否一节课都没有。</summary>
    [ObservableProperty]
    private bool _hasBlocks;

    /// <summary>画布中是否完全没有任何可见课块（含非本周课程）：仅全空时才展示空态提示卡片。</summary>
    [ObservableProperty]
    private bool _showEmptyState = true;

    /// <summary>学期第一周未配置时的提示。</summary>
    public bool ShowTermHint => !HasTermAnchor;

    partial void OnHasTermAnchorChanged(bool value) => OnPropertyChanged(nameof(ShowTermHint));

    partial void OnGridHeightChanged(double value) => OnPropertyChanged(nameof(DaysWidth));

    /// <summary>周次变化时请求重算（由 MainViewModel 提供数据）。</summary>
    public Action? RebuildRequested { get; set; }

    /// <summary>「今天」的日期（yyyy-MM-dd）；由调用方注入，便于离线自检固定日期。</summary>
    public string TodayDate { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");

    /// <summary>「当前时刻」（HH:mm）；仅离线自检注入，默认读系统当前时刻。</summary>
    public string? NowTimeOverride { get; set; }

    /// <summary>推荐的 8 色自定义课程色板。</summary>
    public IReadOnlyList<string> PresetColorSwatches => CourseColor.PresetSwatches;

    /// <summary>今日当前时刻指示红线是否显示（仅本周且当前时刻落在首末节之间时显示）。</summary>
    [ObservableProperty] private bool _showCurrentTimeLine;
    [ObservableProperty] private double _currentTimeLineX;
    [ObservableProperty] private double _currentTimeLineY;
    [ObservableProperty] private double _currentTimeLineWidth;

    /// <summary>本周是否真的有这门课（供课块初始化时判定）。</summary>
    internal bool IsCourseActiveInWeek(ScheduleItem item) => _activeItemIds.Contains(item.Id);

    private readonly HashSet<string> _activeItemIds = new(StringComparer.Ordinal);

    private int _lastMaxUsedPeriod;

    /// <summary>用指定周次的条目与单一节次时间表重建网格。</summary>
    public void Rebuild(
        IReadOnlyList<ScheduleItem> items,
        int weekNumber,
        string? termStartDate,
        IReadOnlyList<PeriodSlot> periods,
        bool darkTheme,
        bool estimatedAnchor = false) =>
        Rebuild(items, weekNumber, termStartDate, profiles: null, fallbackPeriods: periods, darkTheme, estimatedAnchor);

    /// <summary>
    /// 用指定周次的条目与多套命名时间表（支持按教室、按星期、按周次自动匹配）重建网格。
    /// </summary>
    /// <param name="estimatedAnchor">
    /// 未设置学期第一周时，是否按「本周为第 1 周」估算出日期用于预览。
    /// 估算只影响显示：<see cref="HasTermAnchor"/> 仍为 false，界面会保留提示。
    /// </param>
    public void Rebuild(
        IReadOnlyList<ScheduleItem> items,
        int weekNumber,
        string? termStartDate,
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        IReadOnlyList<PeriodSlot>? fallbackPeriods,
        bool darkTheme,
        bool estimatedAnchor = false,
        IReadOnlyList<ScheduleOverride>? overrides = null)
    {
        IsDarkTheme = darkTheme;
        var periods = Services.Timetable.ResolvePeriodsForWeek(profiles, weekNumber, fallbackPeriods);

        var weekStart = Services.Timetable.WeekStartDate(termStartDate, weekNumber);
        var hasRealAnchor = weekStart is not null;

        if (weekStart is null && estimatedAnchor && weekNumber >= 1)
        {
            var today = Services.Timetable.ParseDate(TodayDate)
                        ?? DateOnly.FromDateTime(DateTime.Now);
            weekStart = Services.Timetable.MondayOf(today).AddDays((weekNumber - 1) * 7);
        }

        HasTermAnchor = hasRealAnchor;
        IsCurrentWeekDisplayed = hasRealAnchor
            ? Services.Timetable.ComputeWeekNumber(TodayDate, termStartDate) is { } todayWeek
              && todayWeek == weekNumber
            : estimatedAnchor;

        WeekLabel = weekStart is { } s
            ? hasRealAnchor
                ? $"第 {weekNumber} 周 · {s:MM-dd} ~ {s.AddDays(6):MM-dd}"
                : $"第 {weekNumber} 周 · 估算 {s:MM-dd} ~ {s.AddDays(6):MM-dd}（未设置学期第一周）"
            : $"第 {weekNumber} 周（未设置学期第一周，暂不显示日期）";

        // 本周真正要上的课（含单双周判定）——决定课块是否弱化。
        _activeItemIds.Clear();
        foreach (var item in Services.Timetable.FilterForWeek(items, weekNumber))
            _activeItemIds.Add(item.Id);

        // 候选条目：默认只要本周的；打开开关后把同学期的其它条目也纳入（弱化显示）。
        var candidates = items.Where(i => ShowOtherWeeks || _activeItemIds.Contains(i.Id)).ToList();

        // 记住当前选中的课块：重建（改窗口宽度、换周次）不该把详情面板关掉——
        // 实测踩过：GridWidth 的 setter 会触发重建，而重建原本无条件清空选中，
        // 于是窗口一有尺寸变化（首次布局就会有一次）详情面板就自己消失了。
        var selectedKey = SelectedBlock is { } previous ? BlockKey(previous) : null;

        var nextBlocks = new List<TimetableBlockViewModel>();
        var nextPeriods = new List<TimetablePeriodViewModel>();
        var nextDayHeaders = new List<TimetableDayHeaderViewModel>();

        var dayCount = ShowWeekend ? 7 : 5;
        var overrideList = overrides ?? [];
        var swapByDate = new Dictionary<string, ScheduleOverride>(StringComparer.Ordinal);
        var cancelSet = new HashSet<string>(StringComparer.Ordinal);
        var modifyMap = new Dictionary<string, ScheduleOverride>(StringComparer.Ordinal);
        foreach (var ov in overrideList)
        {
            if (ov.Kind == ScheduleOverrideKind.SwapWeekday)
                swapByDate[ov.Date] = ov;
            else if (ov.Kind == ScheduleOverrideKind.CancelCourse && !string.IsNullOrWhiteSpace(ov.ScheduleItemId))
                cancelSet.Add($"{ov.Date}|{ov.ScheduleItemId}");
            else if (ov.Kind == ScheduleOverrideKind.ModifyCourse && !string.IsNullOrWhiteSpace(ov.ScheduleItemId))
                modifyMap[$"{ov.Date}|{ov.ScheduleItemId}"] = ov;
        }

        BuildDayHeaders(nextDayHeaders, weekStart, termStartDate, swapByDate);

        // 收集可画课块（按真实列日期应用节假日按日调休、单次停课与单次调课，并剔除停用节次）。
        var drawable = new List<(ScheduleItem Item, int DisplayDay, int Start, int End, string DateIso, string? OverrideLoc, string? Badge, bool IsCurrent)>();
        for (var displayDay = 1; displayDay <= dayCount; displayDay++)
        {
            var dateIso = weekStart is { } ws && hasRealAnchor
                ? ws.AddDays(displayDay - 1).ToString("yyyy-MM-dd")
                : string.Empty;

            var sourceWeekday = displayDay;
            string? daySwapBadge = null;
            if (dateIso.Length > 0 && swapByDate.TryGetValue(dateIso, out var swapOv))
            {
                if (swapOv.SubstituteWeekday == 0)
                    continue; // 当天整天放假停课
                sourceWeekday = swapOv.SubstituteWeekday;
                daySwapBadge = "调休";
            }

            foreach (var item in candidates)
            {
                if (item.Weekday != sourceWeekday) continue;
                var isCurrent = _activeItemIds.Contains(item.Id);

                // 按日调休只搬运本周有效课，非本周课不再重复搬运
                if (daySwapBadge is not null && !isCurrent) continue;

                var start = item.StartPeriod;
                var end = item.EndPeriod;
                var location = item.Location;
                var badge = daySwapBadge;

                if (dateIso.Length > 0 && isCurrent)
                {
                    var key = $"{dateIso}|{item.Id}";
                    if (cancelSet.Contains(key)) continue;
                    if (modifyMap.TryGetValue(key, out var mod))
                    {
                        if (!string.IsNullOrWhiteSpace(mod.OverrideLocation)) location = mod.OverrideLocation;
                        if (mod.OverrideStartPeriod is >= 1 and <= Services.Timetable.MaxPeriod) start = mod.OverrideStartPeriod.Value;
                        if (mod.OverrideEndPeriod is >= 1 and <= Services.Timetable.MaxPeriod && mod.OverrideEndPeriod.Value >= start) end = mod.OverrideEndPeriod.Value;
                        badge = badge is null ? "已调课" : $"{badge}·已调课";
                    }
                }

                var coursePeriods = Services.Timetable.ResolvePeriodsForCourse(
                    profiles, weekNumber, displayDay, location, periods);
                if (Services.Timetable.RangeIncludesDisabled(coursePeriods, start, end)) continue;
                drawable.Add((item, displayDay, start, end, dateIso, location, badge, isCurrent));
            }
        }

        var maxUsed = TimetableLayout.MaxPeriodOf(drawable.Select(d => (d.Start, d.End)));
        // 整学期保持一致的网格行数：避免有晚课的周（12 行）与无晚课的周（10 行）在左右切周时
        // 来回跳变 rowCount / rowHeight，进而触发左侧时间表重建与整页闪动。
        var termMaxUsed = TimetableLayout.MaxPeriodOf(items.Select(i => (i.StartPeriod, i.EndPeriod)));

        var rowCount = TimetableLayout.VisibleRowCount(
            Math.Max(maxUsed, termMaxUsed), periods.Count,
            p => p <= periods.Count && Services.Timetable.IsPeriodDisabled(periods[p - 1]));
        _lastMaxUsedPeriod = maxUsed;

        var rowHeight = TimetableLayout.ComputeAdaptiveRowHeight(
            GridViewportHeight,
            rowCount,
            minRowHeight: CompactMode ? TimetableLayout.PeriodRowHeight : DesktopMinRowHeight,
            maxRowHeight: CompactMode ? CompactMaxRowHeight : DesktopMaxRowHeight);
        CurrentRowHeight = rowHeight;

        GridHeight = rowCount <= 0
            ? MinGridHeight
            : TimetableLayout.GridHeight(rowCount, rowHeight);

        for (var period = 1; period <= rowCount; period++)
        {
            var slot = period <= periods.Count ? periods[period - 1] : null;
            var timeText = slot is null || Services.Timetable.IsPeriodDisabled(slot)
                ? string.Empty
                : $"{slot.StartTime}-{slot.EndTime}";
            nextPeriods.Add(new TimetablePeriodViewModel(
                period, timeText, TimetableLayout.RowTop(period, rowHeight), rowHeight,
                CompactMode));
        }

        // 同一天 + 节次区间相交的课块分栏（同格多门课不再互相压住）。
        // 分栏数与天宽互相牵制：先算出「任一天最多几栏」，再据此定天宽，
        // 否则栏一多每栏就被压成读不出来的窄条（宁可让网格横向滚动）。
        var perDayColumns = new List<(int Day, int Columns)>();
        var perDaySpans = new List<(int Day, List<(int Start, int End)>)>();
        foreach (var day in drawable.GroupBy(d => d.DisplayDay).ToList())
        {
            var spans = day.Select(d => (d.Start, d.End)).ToList();
            var columns = TimetableLayout.AssignColumns(spans);
            var columnCount = columns.Length == 0 ? 1 : columns.Max(c => c.ColumnCount);
            perDayColumns.Add((day.Key, columnCount));
            perDaySpans.Add((day.Key, spans));
        }

        var maxColumns = perDayColumns.Count == 0 ? 1 : perDayColumns.Max(d => d.Columns);
        var nextDaysWidth = TimetableLayout.RequiredDaysWidth(
            Math.Max(0, GridWidth - VisiblePeriodColumnWidth), dayCount, maxColumns,
            CompactMode ? CompactMinDayWidth : DesktopMinDayWidth,
            CompactMode ? CompactMinColumnWidth : DesktopMinColumnWidth);
        if (Math.Abs(_daysWidth - nextDaysWidth) > 0.1)
        {
            _daysWidth = nextDaysWidth;
            OnPropertyChanged(nameof(DaysWidth));
        }

        var spanIndex = 0;
        foreach (var day in drawable.GroupBy(d => d.DisplayDay).ToList())
        {
            var spans = perDaySpans[spanIndex].Item2;
            spanIndex++;
            var columns = TimetableLayout.AssignColumns(spans);
            var list = day.ToList();
            for (var i = 0; i < list.Count; i++)
            {
                var (item, displayDay, start, end, dateIso, overrideLoc, badge, isCurrent) = list[i];
                var (column, columnCount) = columns[i];
                var rect = TimetableLayout.Measure(
                    displayDay, start, end, DaysWidth, column, columnCount, dayCount, rowHeight);

                var probeItem = displayDay == item.Weekday && start == item.StartPeriod && end == item.EndPeriod && overrideLoc == item.Location
                    ? item
                    : new ScheduleItem
                    {
                        Id = item.Id,
                        Name = item.Name,
                        Weekday = displayDay,
                        StartPeriod = start,
                        EndPeriod = end,
                        Location = overrideLoc,
                        StartTime = item.StartTime,
                        EndTime = item.EndTime,
                    };
                var resolved = Services.Timetable.ResolveSessionTime(probeItem, weekNumber, profiles, periods);
                var axisTime = Services.Timetable.ResolveSessionTime(probeItem, periods);
                var isCustomTime = !string.Equals(resolved.StartTime, axisTime.StartTime, StringComparison.Ordinal)
                                   || !string.Equals(resolved.EndTime, axisTime.EndTime, StringComparison.Ordinal);

                nextBlocks.Add(new TimetableBlockViewModel(
                    item, this, rect,
                    resolvedStartTime: resolved.StartTime,
                    resolvedEndTime: resolved.EndTime,
                    matchedScheduleName: resolved.ProfileName,
                    isCustomTime: isCustomTime,
                    displayWeekday: displayDay,
                    blockDate: dateIso,
                    overrideLocation: overrideLoc,
                    overrideStartPeriod: start,
                    overrideEndPeriod: end,
                    overrideBadgeText: badge,
                    isCurrentWeekOverride: isCurrent));
            }
        }

        // 计算今日当前时刻红色指示线坐标
        UpdateCurrentTimeLine(weekStart, periods, rowCount, dayCount, rowHeight);

        // 所有计算完成后再一次性通知视图，避免 Clear/Add 触发多轮中间布局。
        // 左侧节次刻度与水平参考线在切周时通常完全不变，相同则复用原集合；
        // 星期表头在列数与紧凑模式一致时原地更新日期/高亮，避免销毁重建导致闪烁。
        var periodsUnchanged = PeriodsEquivalent(Periods, nextPeriods);
        Blocks = nextBlocks;
        if (!periodsUnchanged) Periods = nextPeriods;
        var headersReused = TryUpdateDayHeadersInPlace(DayHeaders, nextDayHeaders);
        if (!headersReused) DayHeaders = nextDayHeaders;
        OnPropertyChanged(nameof(Blocks));
        if (!periodsUnchanged) OnPropertyChanged(nameof(Periods));
        if (!headersReused) OnPropertyChanged(nameof(DayHeaders));

        // 本周真实要上的课数（不含淡化显示的其它周次课）。
        BlockCount = Blocks.Count(b => b.IsCurrentWeek);
        HasBlocks = BlockCount > 0;
        ShowEmptyState = Blocks.Count == 0;
        NextClassText = BuildNextClassText(Blocks, weekStart, weekNumber);

        // 恢复选中（课块是新实例，按稳定键找回）；这一周没有它了就清掉。
        SelectedBlock = selectedKey is null
            ? null
            : Blocks.FirstOrDefault(b => BlockKey(b) == selectedKey);
    }

    private void UpdateCurrentTimeLine(
        DateOnly? weekStart,
        IReadOnlyList<PeriodSlot> periods,
        int rowCount,
        int dayCount,
        double rowHeight)
    {
        ShowCurrentTimeLine = false;
        if (!IsCurrentWeekDisplayed || weekStart is null || rowCount <= 0) return;

        var today = Services.Timetable.ParseDate(TodayDate);
        if (today is null) return;
        var todayWeekday = ((int)today.Value.DayOfWeek + 6) % 7 + 1;
        if (todayWeekday < 1 || todayWeekday > dayCount) return;

        var nowText = string.IsNullOrWhiteSpace(NowTimeOverride)
            ? DateTime.Now.ToString("HH:mm")
            : NowTimeOverride.Trim();
        if (!TryParseClockMinutes(nowText, out var nowMin)) return;

        var active = new List<(int Period, int Start, int End)>();
        for (var p = 1; p <= rowCount && p <= periods.Count; p++)
        {
            var slot = periods[p - 1];
            if (Services.Timetable.IsPeriodDisabled(slot)) continue;
            if (TryParseClockMinutes(slot.StartTime, out var sm)
                && TryParseClockMinutes(slot.EndTime, out var em)
                && em > sm)
                active.Add((p, sm, em));
        }

        if (active.Count == 0) return;
        if (nowMin < active[0].Start || nowMin > active[^1].End) return;

        double y = -1;
        for (var i = 0; i < active.Count; i++)
        {
            var cur = active[i];
            if (nowMin >= cur.Start && nowMin <= cur.End)
            {
                var frac = (double)(nowMin - cur.Start) / (cur.End - cur.Start);
                y = TimetableLayout.RowTop(cur.Period, rowHeight) + frac * rowHeight;
                break;
            }
            if (i + 1 < active.Count && nowMin > cur.End && nowMin < active[i + 1].Start)
            {
                var next = active[i + 1];
                var y1 = TimetableLayout.RowTop(cur.Period, rowHeight) + rowHeight;
                var y2 = TimetableLayout.RowTop(next.Period, rowHeight);
                var frac = (double)(nowMin - cur.End) / (next.Start - cur.End);
                y = y1 + frac * (y2 - y1);
                break;
            }
        }

        if (y < 0) return;
        var dayRect = TimetableLayout.Measure(todayWeekday, 1, 1, DaysWidth, 0, 1, dayCount, rowHeight);
        CurrentTimeLineX = dayRect.X;
        CurrentTimeLineY = y;
        CurrentTimeLineWidth = dayRect.Width;
        ShowCurrentTimeLine = true;
    }

    private static bool TryUpdateDayHeadersInPlace(
        IReadOnlyList<TimetableDayHeaderViewModel> existing,
        IReadOnlyList<TimetableDayHeaderViewModel> next)
    {
        if (existing.Count == 0 || existing.Count != next.Count) return false;
        for (var i = 0; i < existing.Count; i++)
        {
            if (existing[i].Weekday != next[i].Weekday
                || existing[i].CompactMode != next[i].CompactMode)
                return false;
        }
        for (var i = 0; i < existing.Count; i++)
            existing[i].Update(next[i].DateText, next[i].DateIso, next[i].IsToday, next[i].OverrideBadge);
        return true;
    }

    private static bool PeriodsEquivalent(
        IReadOnlyList<TimetablePeriodViewModel> a,
        IReadOnlyList<TimetablePeriodViewModel> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Period != y.Period
                || x.ShowFullTime != y.ShowFullTime
                || !string.Equals(x.TimeText, y.TimeText, StringComparison.Ordinal)
                || Math.Abs(x.Top - y.Top) > 0.05
                || Math.Abs(x.Height - y.Height) > 0.05)
                return false;
        }
        return true;
    }

    private static bool TryParseClockMinutes(string? hhmm, out int minutes)
    {
        minutes = 0;
        if (!Services.Timetable.IsValidTime(hhmm)) return false;
        minutes = int.Parse(hhmm!.AsSpan(0, 2)) * 60 + int.Parse(hhmm.AsSpan(3, 2));
        return true;
    }

    /// <summary>
    /// 课块的稳定标识：条目 Id + 星期 + 起始节次。
    /// <para>
    /// 不能直接用课块对象——每次重建都会 new 一批新实例；也不能只用条目 Id，
    /// 因为同一门课可能有多条（不同周次段）落在同一格。
    /// </para>
    /// </summary>
    private static string BlockKey(TimetableBlockViewModel block) =>
        $"{block.Model.Id}|{block.DisplayWeekday}|{block.DisplayStartPeriod}";

    /// <summary>重建列表头（星期 + 日期 + 今天 + 调休角标）。</summary>
    private void BuildDayHeaders(
        IList<TimetableDayHeaderViewModel> target,
        DateOnly? weekStart,
        string? termStartDate,
        IReadOnlyDictionary<string, ScheduleOverride> swapByDate)
    {
        var today = Services.Timetable.ParseDate(TodayDate);
        var count = ShowWeekend ? 7 : 5;

        for (var i = 0; i < count; i++)
        {
            var label = Services.Timetable.WeekdayLabels[i];
            var dateText = string.Empty;
            var dateIso = string.Empty;
            var isToday = false;
            string? overrideBadge = null;

            if (weekStart is { } start)
            {
                var date = start.AddDays(i);
                dateText = date.ToString("MM-dd");
                dateIso = date.ToString("yyyy-MM-dd");
                isToday = IsCurrentWeekDisplayed && today is { } t && t == date;
                if (HasTermAnchor && swapByDate.TryGetValue(dateIso, out var ov))
                {
                    overrideBadge = ov.SubstituteWeekday == 0
                        ? "放假"
                        : $"调·{Services.Timetable.WeekdayLabels[ov.SubstituteWeekday - 1]}";
                }
            }

            target.Add(new TimetableDayHeaderViewModel(
                i + 1, label, dateText, isToday, CompactMode, dateIso, overrideBadge));
        }

        _ = termStartDate;
    }

    /// <summary>
    /// 「下一节课」文案：只在**显示的就是今天所在的周**时才有意义。
    /// 取今天尚未开始的最近一节课；今天已无课则取明天的第一节。
    /// </summary>
    private string BuildNextClassText(IReadOnlyList<TimetableBlockViewModel> blocks, DateOnly? weekStart, int weekNumber)
    {
        if (weekStart is null || !IsCurrentWeekDisplayed) return string.Empty;
        var today = Services.Timetable.ParseDate(TodayDate);
        if (today is null) return string.Empty;

        var todayWeekday = ((int)today.Value.DayOfWeek + 6) % 7 + 1;
        var now = DateTime.Now.ToString("HH:mm");

        var upcoming = blocks
            .Where(b => b.IsCurrentWeek && b.DisplayWeekday == todayWeekday
                        && string.CompareOrdinal(b.StartTime, now) > 0)
            .OrderBy(b => b.StartTime, StringComparer.Ordinal)
            .FirstOrDefault();

        if (upcoming is not null)
            return $"下一节：{upcoming.Name} · {upcoming.StartTime}"
                   + (upcoming.Location is { Length: > 0 } loc ? $" · {loc}" : string.Empty);

        // 今天没有后续课程 → 报明天的第一节（若明天在本周内）。
        if (todayWeekday >= 7) return string.Empty;
        var tomorrow = todayWeekday + 1;
        var first = blocks
            .Where(b => b.IsCurrentWeek && b.DisplayWeekday == tomorrow)
            .OrderBy(b => b.StartTime, StringComparer.Ordinal)
            .FirstOrDefault();

        return first is null
            ? string.Empty
            : $"明天第一节：{first.Name} · {first.StartTime}"
              + (first.Location is { Length: > 0 } loc2 ? $" · {loc2}" : string.Empty);
    }

    /// <summary>供自检读取：网格用了多少节次行。</summary>
    public int RowCount => Periods.Count;

    /// <summary>供自检读取：本周实际有课的节次上限。</summary>
    public int MaxUsedPeriod => _lastMaxUsedPeriod;
}
