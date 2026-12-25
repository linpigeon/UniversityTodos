using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>时间表编辑器里的一行：通过时间选择控件修改一个节次的起止时间。</summary>
public sealed partial class PeriodRowViewModel : ViewModelBase
{
    public PeriodRowViewModel(int period, string startTime, string endTime)
    {
        Period = period;
        StartTime = startTime;
        EndTime = endTime;
    }

    /// <summary>节次序号（从 1 起、连续；增删后统一重排）。</summary>
    [ObservableProperty]
    private int _period;

    [ObservableProperty]
    private string _startTime;

    [ObservableProperty]
    private string _endTime;

    [ObservableProperty]
    private bool _compactMode;

    public TimeSpan? StartTimeValue
    {
        get => ParseClock(StartTime);
        set
        {
            if (value is not null) StartTime = FormatClock(value.Value);
        }
    }

    public TimeSpan? EndTimeValue
    {
        get => ParseClock(EndTime);
        set
        {
            if (value is not null) EndTime = FormatClock(value.Value);
        }
    }

    /// <summary>这一节是否停用（起止都是 00:00）。</summary>
    public bool IsDisabled =>
        StartTime.Trim() == Timetable.DisabledPeriodTime && EndTime.Trim() == Timetable.DisabledPeriodTime;

    /// <summary>停用提示（界面上给个明确说法，而不是让用户猜 00:00 是什么意思）。</summary>
    public string DisabledHint => IsDisabled ? "本节停用" : string.Empty;

    public bool HasDisabledHint => IsDisabled;

    /// <summary>时段提示（上午/下午/晚上），便于对照学校作息表核对。</summary>
    public string SessionBand => Period switch
    {
        <= 4 => "上午",
        <= 8 => "下午",
        _ => "晚上",
    };

    partial void OnPeriodChanged(int value) => OnPropertyChanged(nameof(SessionBand));

    partial void OnStartTimeChanged(string value)
    {
        OnPropertyChanged(nameof(StartTimeValue));
        NotifyDisabledChanged();
    }

    partial void OnEndTimeChanged(string value)
    {
        OnPropertyChanged(nameof(EndTimeValue));
        NotifyDisabledChanged();
    }

    private static TimeSpan? ParseClock(string value) =>
        TimeSpan.TryParse(value, out var parsed) ? parsed : null;

    private static string FormatClock(TimeSpan value) => $"{value.Hours:00}:{value.Minutes:00}";

    private void NotifyDisabledChanged()
    {
        OnPropertyChanged(nameof(IsDisabled));
        OnPropertyChanged(nameof(DisabledHint));
        OnPropertyChanged(nameof(HasDisabledHint));
    }
}

/// <summary>周次 / 星期多选切换芯片项。</summary>
public sealed partial class SelectableSlotChip(int value, string label) : ViewModelBase
{
    public int Value { get; } = value;
    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>时间表选择器中的单套方案项。</summary>
public sealed partial class PeriodProfileItemViewModel : ViewModelBase
{
    public PeriodProfileItemViewModel(PeriodScheduleProfile profile)
    {
        Id = string.IsNullOrWhiteSpace(profile.Id) ? $"ps-{Guid.NewGuid():N}"[..11] : profile.Id.Trim();
        _name = string.IsNullOrWhiteSpace(profile.Name) ? "标准作息" : profile.Name.Trim();
        _activeWeeks = (profile.ActiveWeeks ?? string.Empty).Trim();
        _activeWeekdays = (profile.ActiveWeekdays ?? string.Empty).Trim();
        _locationKeywords = (profile.LocationKeywords ?? string.Empty).Trim();
        Periods = Timetable.ClonePeriods(profile.Periods.Count > 0 ? profile.Periods : Timetable.DefaultPeriods);
    }

    public string Id { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _activeWeeks;

    [ObservableProperty]
    private string _activeWeekdays;

    [ObservableProperty]
    private string _locationKeywords;

    public List<PeriodSlot> Periods { get; set; }

    public string ActiveWeeksBadge => Timetable.FormatActiveWeeksLabel(ActiveWeeks);

    public string RuleSummary => Timetable.FormatProfileRuleSummary(ActiveWeeks, ActiveWeekdays, LocationKeywords);

    public string DisplayLabel => $"{Name} · {RuleSummary}";

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DisplayLabel));

    partial void OnActiveWeeksChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveWeeksBadge));
        OnPropertyChanged(nameof(RuleSummary));
        OnPropertyChanged(nameof(DisplayLabel));
    }

    partial void OnActiveWeekdaysChanged(string value)
    {
        OnPropertyChanged(nameof(RuleSummary));
        OnPropertyChanged(nameof(DisplayLabel));
    }

    partial void OnLocationKeywordsChanged(string value)
    {
        OnPropertyChanged(nameof(RuleSummary));
        OnPropertyChanged(nameof(DisplayLabel));
    }

    public PeriodScheduleProfile ToModel() => new()
    {
        Id = Id,
        Name = Name.Trim(),
        ActiveWeeks = ActiveWeeks.Trim(),
        ActiveWeekdays = ActiveWeekdays.Trim(),
        LocationKeywords = LocationKeywords.Trim(),
        Periods = Timetable.ClonePeriods(Periods),
    };
}

/// <summary>
/// 「设置 → 课表」里的节次时间表编辑器。
/// 支持维护多套命名时间表（按教室、星期几、周次组合启用）、一键套用图示 3 套错峰作息，以及 JSON 导出与导入。
/// </summary>
public sealed partial class PeriodsEditorViewModel : ViewModelBase
{
    /// <summary>节次数量上限（与 <see cref="Services.Timetable.MaxPeriod"/> 一致）。</summary>
    public static int MaxPeriods => Timetable.MaxPeriod;

    /// <summary>全部命名时间表方案。</summary>
    public ObservableCollection<PeriodProfileItemViewModel> Profiles { get; } = [];

    /// <summary>当前正在编辑的时间表方案。</summary>
    [ObservableProperty]
    private PeriodProfileItemViewModel? _selectedProfile;

    /// <summary>当前编辑方案的名称。</summary>
    [ObservableProperty]
    private string _profileNameInput = string.Empty;

    /// <summary>当前编辑方案的启用周次（留空 = 全部周；支持如「1-8」「9-16」「1-16(单)」）。</summary>
    [ObservableProperty]
    private string _activeWeeksInput = string.Empty;

    /// <summary>当前编辑方案的启用星期（按天，留空 = 每天；支持如「1-5」「周一,周三」「周末」）。</summary>
    [ObservableProperty]
    private string _activeWeekdaysInput = string.Empty;

    /// <summary>当前编辑方案的匹配教室/教学楼关键字（逗号/顿号分隔，留空 = 不限教室）。</summary>
    [ObservableProperty]
    private string _locationKeywordsInput = string.Empty;

    /// <summary>当前编辑方案的节次行。</summary>
    public ObservableCollection<PeriodRowViewModel> Rows { get; } = [];

    /// <summary>1~20 周可选芯片（供「启用周次」弹出面板勾选）。</summary>
    public ObservableCollection<SelectableSlotChip> WeekChoices { get; } =
        new(Enumerable.Range(1, 20).Select(w => new SelectableSlotChip(w, w.ToString())));

    /// <summary>周一~周日可选芯片（供「启用星期」直接点选）。</summary>
    public ObservableCollection<SelectableSlotChip> WeekdayChoices { get; } =
    [
        new(1, "一"), new(2, "二"), new(3, "三"), new(4, "四"),
        new(5, "五"), new(6, "六"), new(7, "日"),
    ];

    /// <summary>「启用周次」按钮摘要文案（如「全部周」「第 1-8 周」「第 1-16(单) 周」）。</summary>
    public string ActiveWeeksSummary => Timetable.FormatActiveWeeksLabel(ActiveWeeksInput);

    /// <summary>「启用星期」当前状态摘要（如「每天」「周一至周五」「周末」）。</summary>
    public string ActiveWeekdaysSummary => Timetable.IsDefaultAllWeekdays(ActiveWeekdaysInput)
        ? "每天"
        : Timetable.FormatActiveWeekdaysLabel(ActiveWeekdaysInput);

    public bool IsAllWeeksSelected => Timetable.IsDefaultAllWeeks(ActiveWeeksInput);
    public bool IsAllWeekdaysSelected => Timetable.IsDefaultAllWeekdays(ActiveWeekdaysInput);
    public bool IsWorkdaysSelected => ActiveWeekdaysInput.Trim() == "1-5";
    public bool IsWeekendSelected => ActiveWeekdaysInput.Trim() == "6-7";

    [ObservableProperty]
    private bool _compactMode;

    partial void OnCompactModeChanged(bool value)
    {
        foreach (var row in Rows) row.CompactMode = value;
    }

    /// <summary>编辑区的状态/错误提示（校验失败时显示具体原因）。</summary>
    [ObservableProperty]
    private string _status = string.Empty;

    /// <summary>是否有提示要显示。</summary>
    public bool HasStatus => Status.Length > 0;

    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    /// <summary>校验失败时把提示标红（成功提示不标）。</summary>
    [ObservableProperty]
    private bool _statusIsError;

    /// <summary>有未保存的改动（用于提示用户别直接走）。</summary>
    [ObservableProperty]
    private bool _isDirty;

    public bool CanDeleteSelectedProfile => Profiles.Count > 1;
    public string ProfilesSummary => $"共 {Profiles.Count} 套时间表";

    /// <summary>旧版单表保存回调（保留以兼容既有单测）。</summary>
    public Func<IReadOnlyList<PeriodSlot>, Task<string>>? SaveRequested { get; set; }

    /// <summary>多时间表保存回调：把校验通过的全部方案写盘并刷新周视图、今日课程与提醒。</summary>
    public Func<IReadOnlyList<PeriodScheduleProfile>, Task<string>>? SaveProfilesRequested { get; set; }

    private bool _suppressSelectionSync;
    private PeriodProfileItemViewModel? _activeProfile;

    /// <summary>兼容旧接口：加载单套时间表进入编辑区。</summary>
    public void Load(IReadOnlyList<PeriodSlot> periods)
    {
        var source = periods.Count > 0 ? periods : Timetable.DefaultPeriods;
        LoadProfiles(
        [
            new PeriodScheduleProfile
            {
                Id = "default-standard",
                Name = "标准作息（明德/至善等）",
                ActiveWeeks = string.Empty,
                Periods = Timetable.ClonePeriods(source),
            },
        ]);
    }

    /// <summary>加载多套命名时间表进入编辑区（无变更时直接短路复用，避免每次进入页面销毁重建全部节次行）。</summary>
    public void LoadProfiles(
        IReadOnlyList<PeriodScheduleProfile>? profiles,
        IReadOnlyList<PeriodSlot>? fallback = null,
        string? preferredProfileId = null)
    {
        var normalized = Timetable.NormalizePeriodSchedules(profiles, fallback);

        if (!IsDirty && ProfilesEquivalent(normalized, preferredProfileId))
        {
            SetStatus(string.Empty, isError: false);
            return;
        }

        _suppressSelectionSync = true;
        try
        {
            _activeProfile = null;
            Profiles.Clear();
            foreach (var p in normalized)
                Profiles.Add(new PeriodProfileItemViewModel(p));

            var target = Profiles.FirstOrDefault(p => p.Id == preferredProfileId) ?? Profiles.FirstOrDefault();
            SelectedProfile = target;
            _activeProfile = target;
            LoadRowsFromProfile(target);
        }
        finally
        {
            _suppressSelectionSync = false;
        }

        IsDirty = false;
        NotifyProfilesMetaChanged();
        SetStatus(string.Empty, isError: false);
    }

    private bool ProfilesEquivalent(IReadOnlyList<PeriodScheduleProfile> incoming, string? preferredProfileId)
    {
        if (Profiles.Count != incoming.Count || Profiles.Count == 0) return false;
        if (!string.IsNullOrWhiteSpace(preferredProfileId)
            && !string.Equals(SelectedProfile?.Id, preferredProfileId, StringComparison.Ordinal))
            return false;

        for (var i = 0; i < incoming.Count; i++)
        {
            var cur = Profiles[i];
            var next = incoming[i];
            if (!string.Equals(cur.Id, next.Id, StringComparison.Ordinal)
                || !string.Equals(cur.Name, next.Name, StringComparison.Ordinal)
                || !string.Equals(cur.ActiveWeeks, next.ActiveWeeks, StringComparison.Ordinal)
                || !string.Equals(cur.ActiveWeekdays, next.ActiveWeekdays, StringComparison.Ordinal)
                || !string.Equals(cur.LocationKeywords, next.LocationKeywords, StringComparison.Ordinal)
                || cur.Periods.Count != next.Periods.Count)
                return false;

            for (var j = 0; j < next.Periods.Count; j++)
            {
                if (cur.Periods[j].Period != next.Periods[j].Period
                    || !string.Equals(cur.Periods[j].StartTime, next.Periods[j].StartTime, StringComparison.Ordinal)
                    || !string.Equals(cur.Periods[j].EndTime, next.Periods[j].EndTime, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    partial void OnSelectedProfileChanged(PeriodProfileItemViewModel? value)
    {
        if (_suppressSelectionSync) return;

        FlushCurrentProfileDraft();
        _activeProfile = value;
        LoadRowsFromProfile(value);
    }

    partial void OnProfileNameInputChanged(string value)
    {
        if (_suppressSelectionSync || _activeProfile is null) return;
        _activeProfile.Name = value;
        IsDirty = true;
        if (StatusIsError) SetStatus(string.Empty, isError: false);
    }

    partial void OnActiveWeeksInputChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveWeeksSummary));
        OnPropertyChanged(nameof(IsAllWeeksSelected));
        if (!_suppressChipSync) SyncWeekChipsFromInput();
        if (_suppressSelectionSync || _activeProfile is null) return;
        _activeProfile.ActiveWeeks = value;
        IsDirty = true;
        if (StatusIsError) SetStatus(string.Empty, isError: false);
    }

    partial void OnActiveWeekdaysInputChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveWeekdaysSummary));
        OnPropertyChanged(nameof(IsAllWeekdaysSelected));
        OnPropertyChanged(nameof(IsWorkdaysSelected));
        OnPropertyChanged(nameof(IsWeekendSelected));
        if (!_suppressChipSync) SyncWeekdayChipsFromInput();
        if (_suppressSelectionSync || _activeProfile is null) return;
        _activeProfile.ActiveWeekdays = value;
        IsDirty = true;
        if (StatusIsError) SetStatus(string.Empty, isError: false);
    }

    private bool _suppressChipSync;

    /// <summary>切换单个周次的勾选状态，并自动压缩写回 <see cref="ActiveWeeksInput"/>。</summary>
    public void ToggleWeek(int week)
    {
        var chip = WeekChoices.FirstOrDefault(c => c.Value == week);
        if (chip is null) return;

        // 从「全部周」（未显式选任何单周）切入点选某一周时，只选中该周
        chip.IsSelected = !chip.IsSelected;
        CommitWeekChipsToInput();
    }

    /// <summary>套用启用周次快捷预设（all / first8 / second8 / odd / even）。</summary>
    public void ApplyWeeksPreset(string preset)
    {
        foreach (var chip in WeekChoices)
        {
            chip.IsSelected = preset switch
            {
                "first8" => chip.Value is >= 1 and <= 8,
                "second8" => chip.Value is >= 9 and <= 16,
                "odd" => chip.Value <= 16 && chip.Value % 2 == 1,
                "even" => chip.Value <= 16 && chip.Value % 2 == 0,
                _ => false, // all = 留空表示全部周
            };
        }

        CommitWeekChipsToInput();
    }

    /// <summary>切换单个星期的勾选状态，并自动压缩写回 <see cref="ActiveWeekdaysInput"/>。</summary>
    public void ToggleWeekday(int weekday)
    {
        var chip = WeekdayChoices.FirstOrDefault(c => c.Value == weekday);
        if (chip is null) return;

        chip.IsSelected = !chip.IsSelected;
        CommitWeekdayChipsToInput();
    }

    /// <summary>套用启用星期快捷预设（all / workday / weekend）。</summary>
    public void ApplyWeekdaysPreset(string preset)
    {
        foreach (var chip in WeekdayChoices)
        {
            chip.IsSelected = preset switch
            {
                "workday" => chip.Value is >= 1 and <= 5,
                "weekend" => chip.Value is 6 or 7,
                _ => false, // all = 留空表示每天
            };
        }

        CommitWeekdayChipsToInput();
    }

    private void SyncWeekChipsFromInput()
    {
        if (Timetable.IsDefaultAllWeeks(ActiveWeeksInput))
        {
            foreach (var c in WeekChoices) c.IsSelected = false;
            return;
        }

        try
        {
            var parsed = Timetable.ParseActiveWeeks(ActiveWeeksInput);
            foreach (var c in WeekChoices)
                c.IsSelected = parsed is not null && parsed.Contains(c.Value);
        }
        catch (ArgumentException)
        {
            foreach (var c in WeekChoices) c.IsSelected = false;
        }
    }

    private void SyncWeekdayChipsFromInput()
    {
        if (Timetable.IsDefaultAllWeekdays(ActiveWeekdaysInput))
        {
            foreach (var c in WeekdayChoices) c.IsSelected = false;
            return;
        }

        try
        {
            var parsed = Timetable.ParseActiveWeekdays(ActiveWeekdaysInput);
            foreach (var c in WeekdayChoices)
                c.IsSelected = parsed is not null && parsed.Contains(c.Value);
        }
        catch (ArgumentException)
        {
            foreach (var c in WeekdayChoices) c.IsSelected = false;
        }
    }

    private void CommitWeekChipsToInput()
    {
        var selected = WeekChoices.Where(c => c.IsSelected).Select(c => c.Value).OrderBy(v => v).ToList();
        var expr = FormatCompactWeeksExpression(selected, WeekChoices.Count);
        _suppressChipSync = true;
        try
        {
            if (selected.Count == WeekChoices.Count)
            {
                foreach (var c in WeekChoices) c.IsSelected = false;
            }
            ActiveWeeksInput = expr;
        }
        finally
        {
            _suppressChipSync = false;
        }
    }

    private void CommitWeekdayChipsToInput()
    {
        var selected = WeekdayChoices.Where(c => c.IsSelected).Select(c => c.Value).OrderBy(v => v).ToList();
        var expr = selected.Count is 0 or 7 ? string.Empty : FormatCompactIntRanges(selected);
        _suppressChipSync = true;
        try
        {
            if (selected.Count == 7)
            {
                foreach (var c in WeekdayChoices) c.IsSelected = false;
            }
            ActiveWeekdaysInput = expr;
        }
        finally
        {
            _suppressChipSync = false;
        }
    }

    internal static string FormatCompactWeeksExpression(IReadOnlyList<int> sortedWeeks, int fullCount)
    {
        if (sortedWeeks.Count == 0 || sortedWeeks.Count >= fullCount)
            return string.Empty;

        // 检测纯等差单周或双周序列（至少 2 个点且相邻差恒为 2）
        if (sortedWeeks.Count >= 2 && sortedWeeks.All(w => w % 2 == sortedWeeks[0] % 2))
        {
            var contiguousStep2 = true;
            for (var i = 1; i < sortedWeeks.Count; i++)
            {
                if (sortedWeeks[i] - sortedWeeks[i - 1] != 2)
                {
                    contiguousStep2 = false;
                    break;
                }
            }
            if (contiguousStep2)
            {
                var suffix = sortedWeeks[0] % 2 == 1 ? "(单)" : "(双)";
                return $"{sortedWeeks[0]}-{sortedWeeks[^1]}{suffix}";
            }
        }

        return FormatCompactIntRanges(sortedWeeks);
    }

    private static string FormatCompactIntRanges(IReadOnlyList<int> sorted)
    {
        var parts = new List<string>();
        var i = 0;
        while (i < sorted.Count)
        {
            var start = sorted[i];
            var end = start;
            while (i + 1 < sorted.Count && sorted[i + 1] == end + 1)
            {
                end = sorted[++i];
            }
            parts.Add(start == end ? start.ToString() : $"{start}-{end}");
            i++;
        }
        return string.Join(",", parts);
    }

    partial void OnLocationKeywordsInputChanged(string value)
    {
        if (_suppressSelectionSync || _activeProfile is null) return;
        _activeProfile.LocationKeywords = value;
        IsDirty = true;
        if (StatusIsError) SetStatus(string.Empty, isError: false);
    }

    /// <summary>一键批量生成作息参数（使用 decimal? 与 NumericUpDown.Value 对齐，允许清空重输不报转换异常）。</summary>
    [ObservableProperty] private string _genAmStart = "08:00";
    [ObservableProperty] private decimal? _genAmCount = 4m;
    [ObservableProperty] private string _genPmStart = "14:00";
    [ObservableProperty] private decimal? _genPmCount = 4m;
    [ObservableProperty] private string _genEveStart = "19:00";
    [ObservableProperty] private decimal? _genEveCount = 3m;
    [ObservableProperty] private decimal? _genClassMinutes = 45m;
    [ObservableProperty] private decimal? _genShortBreakMinutes = 10m;
    [ObservableProperty] private decimal? _genLongBreakAfter = 2m;
    [ObservableProperty] private decimal? _genLongBreakMinutes = 20m;

    /// <summary>一键按参数批量生成当前时间表的全部节次。</summary>
    public void GeneratePeriods()
    {
        if (!Timetable.IsValidTime(GenAmStart) || !Timetable.IsValidTime(GenPmStart) || !Timetable.IsValidTime(GenEveStart))
        {
            SetStatus("起止时间格式需为 HH:mm（例如 08:00、14:00、19:00）。", isError: true);
            return;
        }

        var amCount = Math.Clamp((int)Math.Round(GenAmCount ?? 0m), 0, 8);
        var pmCount = Math.Clamp((int)Math.Round(GenPmCount ?? 0m), 0, 8);
        var eveCount = Math.Clamp((int)Math.Round(GenEveCount ?? 0m), 0, 6);
        var classMinutes = Math.Clamp((int)Math.Round(GenClassMinutes ?? 45m), 20, 120);
        var shortBreak = Math.Clamp((int)Math.Round(GenShortBreakMinutes ?? 10m), 0, 60);
        var longAfter = Math.Clamp((int)Math.Round(GenLongBreakAfter ?? 2m), 0, 6);
        var longBreak = Math.Clamp((int)Math.Round(GenLongBreakMinutes ?? 20m), 0, 90);

        GenAmCount = amCount;
        GenPmCount = pmCount;
        GenEveCount = eveCount;
        GenClassMinutes = classMinutes;
        GenShortBreakMinutes = shortBreak;
        GenLongBreakAfter = longAfter;
        GenLongBreakMinutes = longBreak;

        var total = amCount + pmCount + eveCount;
        if (total <= 0)
        {
            SetStatus("上午、下午、晚上节数合计至少为 1 节。", isError: true);
            return;
        }
        if (total > MaxPeriods)
        {
            SetStatus($"总节数不能超过 {MaxPeriods} 节（当前为 {total} 节）。", isError: true);
            return;
        }

        var generated = Timetable.GeneratePeriodSlots(
            GenAmStart.Trim(), amCount,
            GenPmStart.Trim(), pmCount,
            GenEveStart.Trim(), eveCount,
            classMinutes,
            shortBreak,
            longAfter,
            longBreak);

        LoadRows(generated);
        FlushCurrentProfileDraft();
        IsDirty = true;
        SetStatus($"已按参数生成 {generated.Count} 节作息（每节 {classMinutes} 分钟），点「保存全部时间表」即可生效。", isError: false);
    }

    /// <summary>一键载入全国高校通用 12 节标准作息（不含特定高校教学楼规则）。</summary>
    public void LoadUniversalPeriods()
    {
        LoadProfiles(Timetable.CreateUniversalPeriodSchedules());
        IsDirty = true;
        SetStatus("已载入全国高校通用 12 节标准作息，点「保存全部时间表」即可生效。", isError: false);
    }

    /// <summary>一键载入珠科 3 套错峰作息（标准兜底 + 博文/敏学/怀德 + 弘毅/国学园区，按教室自动区分）。</summary>
    public void LoadIllustratedBundle()
    {
        LoadProfiles(Timetable.CreateZcstPeriodSchedules());
        IsDirty = true;
        SetStatus("已载入 3 套错峰作息（按教室自动区分 08:00/08:10 与 10:10/10:20），点「保存全部时间表」即可生效。", isError: false);
    }

    /// <summary>新增一套时间表（默认复制当前节次，便于微调并指定启用周次）。</summary>
    public void AddProfile()
    {
        FlushCurrentProfileDraft();
        var basePeriods = Rows.Count > 0
            ? BuildCurrentRowsDraft()
            : Timetable.CreateDefaultPeriods();

        var created = new PeriodProfileItemViewModel(new PeriodScheduleProfile
        {
            Id = $"ps-{Guid.NewGuid():N}"[..11],
            Name = $"时间表 {Profiles.Count + 1}",
            ActiveWeeks = string.Empty,
            Periods = basePeriods,
        });
        Profiles.Add(created);
        SelectedProfile = created;
        IsDirty = true;
        NotifyProfilesMetaChanged();
        SetStatus($"已新增「{created.Name}」，可填写启用周次后点「保存时间表」。", isError: false);
    }

    /// <summary>按图示预设新建一套时间表（标准作息 / 博文等错峰 / 弘毅等混合错峰）。</summary>
    public void AddPresetProfile(string presetKey)
    {
        FlushCurrentProfileDraft();
        var model = Timetable.CreatePresetProfile(presetKey);
        if (Profiles.Any(p => p.Id == model.Id))
            model.Id = $"ps-{Guid.NewGuid():N}"[..11];

        var created = new PeriodProfileItemViewModel(model);
        Profiles.Add(created);
        SelectedProfile = created;
        IsDirty = true;
        NotifyProfilesMetaChanged();
        SetStatus($"已新增图示预设「{created.Name}」，可设置启用周次后保存。", isError: false);
    }

    /// <summary>把图示预设套用到当前正在编辑的时间表。</summary>
    public void ApplyPresetToCurrent(string presetKey)
    {
        var model = Timetable.CreatePresetProfile(presetKey);
        LoadRows(model.Periods);
        if (_activeProfile is not null)
        {
            _activeProfile.Periods = Timetable.ClonePeriods(model.Periods);
            ProfileNameInput = model.Name;
            LocationKeywordsInput = model.LocationKeywords;
        }
        IsDirty = true;
        SetStatus($"已套用图示预设「{model.Name}」，记得点「保存时间表」。", isError: false);
    }

    /// <summary>删除当前选中的时间表（至少保留 1 套）。</summary>
    public void DeleteSelectedProfile()
    {
        if (Profiles.Count <= 1 || _activeProfile is null)
        {
            SetStatus("至少需要保留 1 套时间表。", isError: true);
            return;
        }

        var removed = _activeProfile;
        var idx = Profiles.IndexOf(removed);
        _suppressSelectionSync = true;
        try
        {
            Profiles.Remove(removed);
            var next = Profiles[Math.Clamp(idx - 1, 0, Profiles.Count - 1)];
            SelectedProfile = next;
            _activeProfile = next;
            LoadRowsFromProfile(next);
        }
        finally
        {
            _suppressSelectionSync = false;
        }

        IsDirty = true;
        NotifyProfilesMetaChanged();
        SetStatus($"已删除「{removed.Name}」，记得点「保存时间表」。", isError: false);
    }

    /// <summary>在末尾追加一个节次（时间从上一节往后推，否则给个合理默认）。</summary>
    public void AddPeriod()
    {
        if (Rows.Count >= MaxPeriods)
        {
            SetStatus($"最多 {MaxPeriods} 节，不能再加了。", isError: true);
            return;
        }

        var (start, end) = SuggestNextTime();
        var row = new PeriodRowViewModel(Rows.Count + 1, start, end)
        {
            CompactMode = CompactMode,
        };
        row.PropertyChanged += OnRowChanged;
        Rows.Add(row);
        Renumber();
        FlushCurrentProfileDraft();
        IsDirty = true;
        SetStatus($"已新增第 {Rows.Count} 节，记得点「保存时间表」。", isError: false);
    }

    /// <summary>删掉最后一个节次。</summary>
    public void RemoveLast()
    {
        if (Rows.Count <= 1)
        {
            SetStatus("至少要保留 1 节。", isError: true);
            return;
        }

        var removed = Rows[^1];
        removed.PropertyChanged -= OnRowChanged;
        Rows.RemoveAt(Rows.Count - 1);
        Renumber();
        FlushCurrentProfileDraft();
        IsDirty = true;
        SetStatus($"已删除末节，现在共 {Rows.Count} 节，记得保存。", isError: false);
    }

    /// <summary>恢复默认标准作息到当前时间表（通用模式为 12 节，珠科预设为 10 节）。</summary>
    public void ResetToDefault()
    {
        var isZcst = string.Equals(AppSettings.Current.CampusProfile, "zcst", StringComparison.OrdinalIgnoreCase);
        var slots = isZcst ? Timetable.DefaultPeriods : Timetable.Universal12Periods;
        LoadRows(slots);
        FlushCurrentProfileDraft();
        IsDirty = true;
        SetStatus($"已恢复默认 {slots.Count} 节标准作息，记得点「保存全部时间表」。", isError: false);
    }

    /// <summary>把某一行整节设为停用（起止都写 00:00）。</summary>
    public void Disable(PeriodRowViewModel row)
    {
        row.StartTime = Timetable.DisabledPeriodTime;
        row.EndTime = Timetable.DisabledPeriodTime;
        FlushCurrentProfileDraft();
        IsDirty = true;
    }

    /// <summary>把某一行整节重新启用（给一组不冲突的默认时间）。</summary>
    public void Enable(PeriodRowViewModel row)
    {
        if (!row.IsDisabled) return;
        var (start, end) = SuggestTimeFor(row.Period);
        row.StartTime = start;
        row.EndTime = end;
        FlushCurrentProfileDraft();
        IsDirty = true;
    }

    /// <summary>导出当前全部时间表为 JSON 文本（先校验，避免导出损坏文件）。</summary>
    public string ExportJson()
    {
        FlushCurrentProfileDraft();
        var models = BuildAllProfilesDraft();
        return Timetable.ExportPeriodSchedulesJson(models);
    }

    /// <summary>
    /// 从 JSON 导入时间表并追加/合并到现有时间表列表中（按 Id 覆盖同名 Id、其余追加），随后自动保存。
    /// </summary>
    public async Task<bool> ImportJsonAsync(string json)
    {
        List<PeriodScheduleProfile> imported;
        try
        {
            imported = Timetable.ImportPeriodSchedulesJson(json);
        }
        catch (ArgumentException ex)
        {
            SetStatus($"导入失败：{ex.Message}", isError: true);
            return false;
        }

        FlushCurrentProfileDraft();
        var merged = BuildAllProfilesDraft();
        var replaced = 0;
        var added = 0;

        foreach (var item in imported)
        {
            var existingIdx = merged.FindIndex(p => string.Equals(p.Id, item.Id, StringComparison.Ordinal));
            if (existingIdx >= 0)
            {
                merged[existingIdx] = item;
                replaced++;
            }
            else
            {
                merged.Add(item);
                added++;
            }
        }

        LoadProfiles(merged, preferredProfileId: imported[0].Id);
        IsDirty = true;

        if (SaveProfilesRequested is not null)
        {
            var ok = await SaveAsync().ConfigureAwait(true);
            if (ok)
                SetStatus($"已导入 {imported.Count} 套时间表（新增 {added}、更新 {replaced}）并保存。", isError: false);
            return ok;
        }

        SetStatus($"已导入 {imported.Count} 套时间表（新增 {added}、更新 {replaced}），记得保存。", isError: false);
        return true;
    }

    /// <summary>校验并保存全部时间表。</summary>
    public async Task<bool> SaveAsync()
    {
        FlushCurrentProfileDraft();

        if (SaveProfilesRequested is not null)
        {
            var drafts = BuildAllProfilesDraft();
            try
            {
                Timetable.ValidatePeriodSchedules(drafts);
            }
            catch (ArgumentException ex)
            {
                SetStatus($"时间表有误：{ex.Message}", isError: true);
                return false;
            }

            try
            {
                var message = await SaveProfilesRequested(drafts).ConfigureAwait(true);
                IsDirty = false;
                SetStatus(message, isError: false);
                return true;
            }
            catch (Exception ex)
            {
                SetStatus($"保存失败：{ex.Message}", isError: true);
                return false;
            }
        }

        // 兼容仅挂接旧版 SaveRequested 的测试路径
        var rowDrafts = BuildCurrentRowsDraft();
        try
        {
            Timetable.ValidatePeriods(rowDrafts);
        }
        catch (ArgumentException ex)
        {
            SetStatus($"时间表有误：{ex.Message}", isError: true);
            return false;
        }

        if (SaveRequested is null)
        {
            SetStatus("保存通道未就绪，请重新打开设置页。", isError: true);
            return false;
        }

        try
        {
            var message = await SaveRequested(rowDrafts).ConfigureAwait(true);
            IsDirty = false;
            SetStatus(message, isError: false);
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"保存失败：{ex.Message}", isError: true);
            return false;
        }
    }

    // ---------------- 内部 ----------------

    private void LoadRowsFromProfile(PeriodProfileItemViewModel? profile)
    {
        _suppressSelectionSync = true;
        try
        {
            ProfileNameInput = profile?.Name ?? string.Empty;
            ActiveWeeksInput = profile?.ActiveWeeks ?? string.Empty;
            ActiveWeekdaysInput = profile?.ActiveWeekdays ?? string.Empty;
            LocationKeywordsInput = profile?.LocationKeywords ?? string.Empty;
            LoadRows(profile?.Periods ?? Timetable.DefaultPeriods);
        }
        finally
        {
            _suppressSelectionSync = false;
        }
    }

    private void LoadRows(IReadOnlyList<PeriodSlot> periods)
    {
        var source = periods.Count > 0 ? periods : Timetable.DefaultPeriods;

        // 就地复用已存在的 PeriodRowViewModel 实例，避免 Clear()+Add() 触发整张节次卡片视觉树销毁重建。
        var reuseCount = Math.Min(Rows.Count, source.Count);
        for (var i = 0; i < reuseCount; i++)
        {
            var row = Rows[i];
            var slot = source[i];
            row.PropertyChanged -= OnRowChanged;
            row.Period = i + 1;
            row.StartTime = slot.StartTime;
            row.EndTime = slot.EndTime;
            row.CompactMode = CompactMode;
            row.PropertyChanged += OnRowChanged;
        }

        for (var i = Rows.Count - 1; i >= source.Count; i--)
        {
            var removed = Rows[i];
            removed.PropertyChanged -= OnRowChanged;
            Rows.RemoveAt(i);
        }

        for (var i = reuseCount; i < source.Count; i++)
        {
            var slot = source[i];
            var row = new PeriodRowViewModel(i + 1, slot.StartTime, slot.EndTime)
            {
                CompactMode = CompactMode,
            };
            row.PropertyChanged += OnRowChanged;
            Rows.Add(row);
        }
    }

    private void FlushCurrentProfileDraft()
    {
        if (_activeProfile is null || Rows.Count == 0) return;
        _activeProfile.Periods = BuildCurrentRowsDraft();
    }

    private List<PeriodSlot> BuildCurrentRowsDraft() =>
        Rows.Select(r => new PeriodSlot
        {
            Period = r.Period,
            StartTime = r.StartTime.Trim(),
            EndTime = r.EndTime.Trim(),
        }).ToList();

    private List<PeriodScheduleProfile> BuildAllProfilesDraft() =>
        Profiles.Select(p => p.ToModel()).ToList();

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PeriodRowViewModel.StartTime) or nameof(PeriodRowViewModel.EndTime)))
            return;

        FlushCurrentProfileDraft();
        IsDirty = true;
        if (StatusIsError) SetStatus(string.Empty, isError: false);
    }

    private void NotifyProfilesMetaChanged()
    {
        OnPropertyChanged(nameof(CanDeleteSelectedProfile));
        OnPropertyChanged(nameof(ProfilesSummary));
    }

    private void Renumber()
    {
        for (var i = 0; i < Rows.Count; i++) Rows[i].Period = i + 1;
    }

    private (string Start, string End) SuggestNextTime()
    {
        var last = Rows.LastOrDefault(r => !r.IsDisabled);
        if (last is null) return ("08:00", "08:45");

        if (!TryParseMinutes(last.EndTime, out var end)) return ("08:00", "08:45");
        var start = Math.Min(end + 10, 23 * 60 + 15);
        return (Format(start), Format(start + 45));
    }

    private (string Start, string End) SuggestTimeFor(int period)
    {
        if (period >= 1 && period <= Timetable.DefaultPeriods.Count)
        {
            var slot = Timetable.DefaultPeriods[period - 1];
            return (slot.StartTime, slot.EndTime);
        }

        var start = Math.Min(8 * 60 + (period - 1) * 50, 23 * 60);
        return (Format(start), Format(start + 45));
    }

    private static bool TryParseMinutes(string? value, out int minutes)
    {
        minutes = 0;
        if (!Timetable.IsValidTime(value)) return false;
        minutes = int.Parse(value!.AsSpan(0, 2)) * 60 + int.Parse(value.AsSpan(3, 2));
        return true;
    }

    private static string Format(int minutes) =>
        $"{Math.Clamp(minutes, 0, 23 * 60 + 59) / 60:00}:{Math.Clamp(minutes, 0, 23 * 60 + 59) % 60:00}";

    private void SetStatus(string message, bool isError)
    {
        Status = message;
        StatusIsError = isError;
    }
}
