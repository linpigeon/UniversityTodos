using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>小组件顶部的分组选项。Icon 是 Font Awesome 6 Free Solid 图标字形。</summary>
public sealed record WidgetGroup(string Key, string Label, string Icon);

/// <summary>
/// 桌面小组件的 ViewModel。
/// <para>
/// 数据直接取自 <see cref="MainViewModel"/> 的缓存（不额外请求网络），
/// 因此小组件与主界面永远一致；主界面同步完成后调用 <see cref="Refresh"/> 即可。
/// </para>
/// </summary>
public sealed partial class WidgetViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly OverviewCardViewModel _classCard = new(OverviewCardConfig.CreatePreset(OverviewCardConfig.KindNextClass));

    public WidgetViewModel(MainViewModel main)
    {
        _main = main;

        Groups =
        [
            new WidgetGroup("myday", "我的一天", "\uF185"),    // 太阳
            new WidgetGroup("homework", "作业", "\uF19D"),     // 学士帽
            new WidgetGroup("planned", "计划内", "\uF133"),    // 日历
            new WidgetGroup("all", "所有", "\uF03A"),          // 列表
        ];

        _selectedGroup = Groups.FirstOrDefault(g => g.Key == AppSettings.Current.WidgetGroup) ?? Groups[0];

        // 转发主界面的同步状态：IsSyncing 驱动同步按钮动画与状态绿点，SyncStatus 是页脚文字。
        _main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsSyncing))
            {
                OnPropertyChanged(nameof(IsSyncing));
                OnPropertyChanged(nameof(FooterStatusText));
            }
            else if (e.PropertyName == nameof(MainViewModel.SyncStatus))
            {
                OnPropertyChanged(nameof(SyncStatus));
                OnPropertyChanged(nameof(FooterStatusText));
            }
            else if (e.PropertyName is nameof(MainViewModel.EnableUtilityModule)
                or nameof(MainViewModel.EnableZcstCampusServices))
            {
                OnPropertyChanged(nameof(ShowUtilityMiniCard));
                OnPropertyChanged(nameof(ClassCardColumnSpan));
                OnPropertyChanged(nameof(UtilityCardTitle));
                SyncMiniCardUtilityVisibility();
                RefreshMiniCards();
            }
        };

        _main.Electricity.PropertyChanged += (_, _) => RefreshMiniCards();
        _main.Water.BillsChanged += RefreshMiniCards;
        _main.TodayClasses.CollectionChanged += (_, _) => RefreshMiniCards();
        _main.CloudConfigPulled += ReloadMiniCardsFromSettings;

        InitializeMiniCards();
    }

    public void ReloadMiniCardsFromSettings()
    {
        MiniCards.Clear();
        InitializeMiniCards();
        Refresh();
    }

    public IReadOnlyList<WidgetGroup> Groups { get; }

    public ObservableCollection<TodoItemViewModel> Items { get; } = [];

    /// <summary>桌面小组件顶部可自定义增删的迷你卡片集合。</summary>
    public ObservableCollection<OverviewCardViewModel> MiniCards { get; } = [];

    public bool HasMiniCards => MiniCards.Count > 0;

    /// <summary>单张卡片时铺满一行，2 张及以上采用双列网格排布。</summary>
    public int MiniCardColumns => MiniCards.Count <= 1 ? 1 : 2;

    /// <summary>是否允许在自定义菜单中勾选「宿舍水电费」。</summary>
    public bool CanToggleUtilityMiniCard => _main.EnableUtilityModule;

    [ObservableProperty]
    private WidgetGroup _selectedGroup;

    [ObservableProperty]
    private string _emptyText = "没有待办事项";

    // ---------------- 顶部迷你 Bento 摘要（当前/下节课程 + 宿舍水电费） ----------------

    [ObservableProperty]
    private string _classLabel = "当前 / 下节课程";

    [ObservableProperty]
    private string _classPrimary = "今日无课";

    [ObservableProperty]
    private string _classSub = "今天没有排课";

    [ObservableProperty]
    private bool _classShowProgress;

    [ObservableProperty]
    private double _classProgress;

    [ObservableProperty]
    private string _electricityPrimary = "待查询";

    [ObservableProperty]
    private string _waterPrimary = string.Empty;

    [ObservableProperty]
    private string _utilitySub = "点击打开水电详情";

    [ObservableProperty]
    private bool _isElectricityLow;

    public bool HasWaterPrimary => !string.IsNullOrWhiteSpace(WaterPrimary);

    /// <summary>仅当用户开启宿舍水电费模块时展示水电迷你卡；非珠科通用模式默认隐藏。</summary>
    public bool ShowUtilityMiniCard => _main.EnableUtilityModule;

    /// <summary>隐藏水电卡时，课程迷你卡自动占满两列宽度。</summary>
    public int ClassCardColumnSpan => ShowUtilityMiniCard ? 1 : 2;

    public string UtilityCardTitle => _main.UtilitySectionTitle;

    partial void OnWaterPrimaryChanged(string value) => OnPropertyChanged(nameof(HasWaterPrimary));

    /// <summary>同步进行中（转发主界面状态），同步按钮据此旋转。</summary>
    public bool IsSyncing => _main.IsSyncing;

    /// <summary>主界面的同步状态文字（「获取课程…」之类）。</summary>
    public string SyncStatus => _main.SyncStatus;

    /// <summary>页脚状态文案：同步中显示进度，空闲显示简洁提示。</summary>
    public string FooterStatusText => IsSyncing && !string.IsNullOrWhiteSpace(SyncStatus)
        ? SyncStatus
        : "双击打开详情 · Enter 快捷新建";

    /// <summary>发起一次手动同步；在途时主界面会忽略。同步完成后经 Synced 事件刷新列表。</summary>
    public void RequestSync() => _main.RequestManualSync();

    partial void OnSelectedGroupChanged(WidgetGroup value)
    {
        var settings = AppSettings.Current;
        settings.WidgetGroup = value.Key;
        settings.Save();
        Refresh();
    }

    /// <summary>
    /// 按分组 key 切换（供自检使用）。找不到该 key 时保持当前分组不变。
    /// </summary>
    public void SelectGroup(string key)
    {
        var match = Groups.FirstOrDefault(g => g.Key == key);
        if (match is not null) SelectedGroup = match;
    }

    /// <summary>从主界面缓存重建列表与顶部迷你卡片。由主界面在同步完成后调用。</summary>
    public void Refresh()
    {
        var pending = _main.WidgetSource
            .Where(i => i.Kind == TodoKind.Announcement || i.Model.Status != TodoStatus.Completed)
            .Where(i => !i.IsDone)
            .ToList();

        var query = SelectedGroup.Key switch
        {
            "myday" => pending
                .Where(i => i.Kind != TodoKind.Announcement)
                .Where(i => i.InMyDay || i.IsOverdue || (i.Model.EffectiveDueAt is { } d && d.Date <= DateTimeOffset.Now.Date))
                .OrderBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue),

            "planned" => pending
                .Where(i => i.Model.EffectiveDueAt is not null)
                .OrderBy(i => i.Model.EffectiveDueAt),

            "homework" => pending
                .Where(i => i.Kind == TodoKind.Homework)
                .OrderBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue),

            _ => pending.OrderBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue),
        };

        Items.Clear();
        foreach (var item in query.Take(30)) Items.Add(item);

        EmptyText = SelectedGroup.Key switch
        {
            "myday" => "今天没有到期事项",
            "planned" => "没有带截止时间的事项",
            "homework" => "没有待完成的作业",
            _ => "没有待办事项",
        };

        RefreshMiniCards();
    }

    private static readonly string[] SupportedMiniCardKinds =
    [
        OverviewCardConfig.KindNextClass,
        OverviewCardConfig.KindPending,
        OverviewCardConfig.KindExams,
        OverviewCardConfig.KindAnnouncements,
        OverviewCardConfig.KindCalendar,
        OverviewCardConfig.KindUtility,
    ];

    private IReadOnlyList<string> DefaultMiniCardKinds() =>
        _main.EnableUtilityModule
            ? [OverviewCardConfig.KindNextClass, OverviewCardConfig.KindUtility]
            : [OverviewCardConfig.KindNextClass, OverviewCardConfig.KindPending];

    private void InitializeMiniCards()
    {
        var saved = AppSettings.Current.WidgetMiniCards;
        var kinds = saved is null
            ? DefaultMiniCardKinds().ToList()
            : saved
                .Where(k => SupportedMiniCardKinds.Contains(k, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

        if (!_main.EnableUtilityModule)
            kinds.RemoveAll(k => k == OverviewCardConfig.KindUtility);

        MiniCards.Clear();
        foreach (var kind in kinds)
            MiniCards.Add(new OverviewCardViewModel(OverviewCardConfig.CreatePreset(kind)));

        NotifyMiniCardLayout();
        RefreshMiniCards();
    }

    private void SyncMiniCardUtilityVisibility()
    {
        if (!_main.EnableUtilityModule)
        {
            var removed = false;
            for (var i = MiniCards.Count - 1; i >= 0; i--)
            {
                if (MiniCards[i].Kind == OverviewCardConfig.KindUtility)
                {
                    MiniCards.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                PersistMiniCards();
                NotifyMiniCardLayout();
            }
        }
        OnPropertyChanged(nameof(CanToggleUtilityMiniCard));
    }

    public bool HasMiniCardKind(string kind) =>
        MiniCards.Any(c => string.Equals(c.Kind, kind, StringComparison.Ordinal));

    /// <summary>切换指定类型的顶部迷你卡（已存在则移除，不存在则新增）。</summary>
    public bool ToggleMiniCardKind(string kind)
    {
        if (!SupportedMiniCardKinds.Contains(kind, StringComparer.Ordinal)) return false;
        if (kind == OverviewCardConfig.KindUtility && !_main.EnableUtilityModule) return false;

        var existing = MiniCards.FirstOrDefault(c => c.Kind == kind);
        if (existing is not null)
        {
            MiniCards.Remove(existing);
            PersistMiniCards();
            NotifyMiniCardLayout();
            return false;
        }

        var vm = new OverviewCardViewModel(OverviewCardConfig.CreatePreset(kind));
        _main.PopulateOverviewCard(vm);
        MiniCards.Add(vm);
        PersistMiniCards();
        NotifyMiniCardLayout();
        return true;
    }

    public bool RemoveMiniCard(string id)
    {
        var target = MiniCards.FirstOrDefault(c => c.Id == id);
        if (target is null) return false;
        MiniCards.Remove(target);
        PersistMiniCards();
        NotifyMiniCardLayout();
        return true;
    }

    public void ClearAllMiniCards()
    {
        if (MiniCards.Count == 0) return;
        MiniCards.Clear();
        PersistMiniCards();
        NotifyMiniCardLayout();
    }

    public void ResetDefaultMiniCards()
    {
        MiniCards.Clear();
        foreach (var kind in DefaultMiniCardKinds())
            MiniCards.Add(new OverviewCardViewModel(OverviewCardConfig.CreatePreset(kind)));
        PersistMiniCards();
        NotifyMiniCardLayout();
        RefreshMiniCards();
    }

    public void InvokeMiniCard(OverviewCardViewModel card) => _main.InvokeOverviewCard(card);

    private void PersistMiniCards()
    {
        var settings = AppSettings.Current;
        settings.WidgetMiniCards = MiniCards.Select(c => c.Kind).ToList();
        settings.Save();
    }

    private void NotifyMiniCardLayout()
    {
        OnPropertyChanged(nameof(HasMiniCards));
        OnPropertyChanged(nameof(MiniCardColumns));
        OnPropertyChanged(nameof(CanToggleUtilityMiniCard));
    }

    private void RefreshMiniCards()
    {
        foreach (var card in MiniCards)
            _main.PopulateOverviewCard(card);

        MainViewModel.PopulateNextClassCardCore(
            _classCard,
            _main.TodayClasses,
            AppSettings.Current.TermStartDate,
            DateTime.Now);

        ClassLabel = _classCard.Title;
        ClassPrimary = _classCard.HasUnit
            ? $"{_classCard.PrimaryValue} · {_classCard.Unit}"
            : _classCard.PrimaryValue;
        ClassSub = string.IsNullOrWhiteSpace(_classCard.TagText)
            ? _classCard.Subtitle
            : $"{_classCard.TagText}";
        ClassShowProgress = _classCard.ShowProgressBar;
        ClassProgress = _classCard.ProgressPercent;

        var elec = _main.Electricity;
        var water = _main.Water;
        IsElectricityLow = elec.SelectedRoomLowBalance;

        if (elec.HasSelectedRoom && water.HasData)
        {
            ElectricityPrimary = $"{elec.SelectedRoomOddText} 度";
            WaterPrimary = $"¥{water.TotalFee:F2}";
            UtilitySub = IsElectricityLow
                ? "电量低于阈值 · 请及时充值"
                : $"本学期用水 {water.TotalUsage:F1} m³";
        }
        else if (elec.HasSelectedRoom)
        {
            ElectricityPrimary = $"{elec.SelectedRoomOddText} 度";
            WaterPrimary = string.Empty;
            UtilitySub = IsElectricityLow ? "电量低于阈值" : elec.SelectedRoomOverviewName;
        }
        else if (water.HasData)
        {
            ElectricityPrimary = $"¥{water.TotalFee:F2}";
            WaterPrimary = string.Empty;
            UtilitySub = $"本学期用水 {water.TotalUsage:F1} m³";
        }
        else
        {
            ElectricityPrimary = "待查询";
            WaterPrimary = string.Empty;
            UtilitySub = "前往设置配置学号";
        }
    }

    /// <summary>在小组件内快捷新建一条自建待办并立即同步回主界面。</summary>
    public async Task<bool> QuickAddAsync(string rawTitle)
    {
        var title = (rawTitle ?? string.Empty).Trim();
        if (title.Length == 0) return false;

        var inMyDay = SelectedGroup.Key == "myday";
        var draft = new MainViewModel.ManualTodoDraft(
            Title: title,
            DueAt: inMyDay ? DateTimeOffset.Now.Date.AddHours(23).AddMinutes(59) : null,
            Priority: TodoPriority.Normal,
            Tags: [],
            Note: null,
            RemindAt: null);

        var id = await _main.AddManualTodoAsync(draft).ConfigureAwait(true);
        if (id is null) return false;

        Refresh();
        return true;
    }

    /// <summary>勾选：复用主界面的本地勾选逻辑，保证两边状态一致。由视图直接调用。</summary>
    public async Task ToggleAsync(TodoItemViewModel? item)
    {
        if (item is null) return;
        await _main.ToggleDoneAsync(item).ConfigureAwait(true);
        Refresh();
    }

    /// <summary>在浏览器中打开该事项对应的源平台页面；自建事项返回 false 交由主界面查看详情。</summary>
    public bool Open(TodoItemViewModel? item)
    {
        if (item is null) return false;
        if (item.IsManual)
        {
            _main.FocusItemInMain(item);
            return false;
        }
        _main.OpenSource(item);
        return true;
    }

    public void OpenTimetableInMain() => _main.OpenTimetable();
    public void OpenElectricityInMain() => _main.OpenElectricity();
}
