using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public sealed partial class MainViewModel
{
    private bool _overviewCardsDirty;

    /// <summary>「我的一天」顶部可自定义 Bento 摘要卡片集合。</summary>
    public ObservableCollection<OverviewCardViewModel> OverviewCards { get; } = [];

    /// <summary>当前导航在「我的一天」且未处于搜索态时显示顶部 Bento 卡片区。</summary>
    public bool ShowOverviewStrip => !IsSearching && SelectedNav?.Key == "myday";

    /// <summary>顶部是否至少有一张卡片。</summary>
    public bool HasOverviewCards => OverviewCards.Count > 0;

    /// <summary>是否处于「我的一天」且已移除所有顶部卡片（显示轻引导）。</summary>
    public bool ShowEmptyOverviewHint => ShowOverviewStrip && OverviewCards.Count == 0;

    [ObservableProperty]
    private bool _myDayLowElectricityDismissed;

    partial void OnMyDayLowElectricityDismissedChanged(bool value) =>
        OnPropertyChanged(nameof(ShowMyDayLowElectricityBanner));

    /// <summary>是否应该在「我的一天」顶部显示低电量 Fluent InfoBar。</summary>
    public bool ShowMyDayLowElectricityBanner =>
        ShowOverviewStrip && Electricity.SelectedRoomLowBalance && !MyDayLowElectricityDismissed;

    public void DismissMyDayLowElectricityBanner() => MyDayLowElectricityDismissed = true;

    // ---------------- 内联快捷新建待办 & 来源筛选胶囊 ----------------

    public bool ShowQuickAddBar => !IsSearching && SelectedNav?.Key is "myday" or "planned";

    public string QuickAddPlaceholder => SelectedNav?.Key == "myday"
        ? "添加待办到「我的一天」…"
        : "快速添加自建待办…";

    public bool ShowQuickFilterChips => !ShowPlannedCalendar && (IsSearching || SelectedNav?.Key is "myday" or "planned");

    [ObservableProperty]
    private string _quickSourceFilter = "all";

    public bool IsFilterAll => QuickSourceFilter == "all";
    public bool IsFilterStarred => QuickSourceFilter == "starred";
    public bool IsFilterUrgent => QuickSourceFilter == "urgent";
    public bool IsFilterYkt => QuickSourceFilter == "ykt";
    public bool IsFilterChaoxing => QuickSourceFilter == "chaoxing";
    public bool IsFilterPigai => QuickSourceFilter == "pigai";
    public bool IsFilterManual => QuickSourceFilter == "manual";

    partial void OnQuickSourceFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterStarred));
        OnPropertyChanged(nameof(IsFilterUrgent));
        OnPropertyChanged(nameof(IsFilterYkt));
        OnPropertyChanged(nameof(IsFilterChaoxing));
        OnPropertyChanged(nameof(IsFilterPigai));
        OnPropertyChanged(nameof(IsFilterManual));
    }

    public void ToggleStarredQuickFilter() =>
        SetQuickSourceFilter(QuickSourceFilter == "starred" ? "all" : "starred");

    public void SetQuickSourceFilter(string filter)
    {
        var normalized = filter is "starred" or "urgent" or "ykt" or "chaoxing" or "pigai" or "manual"
            ? filter
            : "all";
        if (QuickSourceFilter == normalized) return;
        QuickSourceFilter = normalized;
        ApplyFilter();
    }

    private bool MatchesQuickSourceFilter(TodoItemViewModel item) => QuickSourceFilter switch
    {
        "starred" => item.IsStarred,
        "urgent" => item.IsOverdue || item.IsHighPriority,
        "ykt" => item.IsSourceYkt,
        "chaoxing" => item.IsSourceChaoxing,
        "pigai" => item.IsSourcePigai,
        "manual" => item.IsSourceManual,
        "exam" => item.IsSourceExam,
        _ => true,
    };

    /// <summary>从列表顶部内联输入框按 Enter 快捷创建自建待办。</summary>
    public async Task<bool> QuickAddTodoAsync(string rawTitle)
    {
        var title = (rawTitle ?? string.Empty).Trim();
        if (title.Length == 0) return false;

        var inMyDay = SelectedNav?.Key == "myday";
        var draft = new ManualTodoDraft(
            Title: title,
            DueAt: inMyDay ? DateTimeOffset.Now.Date.AddHours(23).AddMinutes(59) : null,
            Priority: TodoPriority.Normal,
            Tags: [],
            Note: null,
            RemindAt: null);

        var id = await AddManualTodoAsync(draft).ConfigureAwait(true);
        if (id is null) return false;

        if (inMyDay)
        {
            var created = _cache.FirstOrDefault(i => i.Id == id);
            if (created is not null && !created.InMyDay)
                await ToggleMyDayAsync(created).ConfigureAwait(true);
        }

        ShowToast(inMyDay ? "已添加到「我的一天」" : "已创建新待办");
        return true;
    }

    // ---------------- 轻量底部 Toast 反馈 ----------------

    [ObservableProperty]
    private string _toastMessage = string.Empty;

    [ObservableProperty]
    private bool _toastVisible;

    private CancellationTokenSource? _toastCts;

    /// <summary>在窗口底部短暂弹出一条 Fluent 2 Toast 反馈（2.2 秒后自动淡出）。</summary>
    public void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        ToastMessage = message;
        ToastVisible = true;

        // 无界面单元测试下没有 Avalonia UI 调度循环，不启后台定时回帖。
        if (Avalonia.Application.Current is null) return;

        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2200, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cts.IsCancellationRequested) ToastVisible = false;
                });
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    /// <summary>初始化顶部卡片列表（首次运行按校园模块开关自动填充 3 张默认卡片，并兼容合并旧版水/电分卡）。</summary>
    private void InitializeOverviewCards()
    {
        var allowUtility = AppSettings.Current.EnableUtilityModule;
        var configs = AppSettings.Current.OverviewCards;
        if (configs is null)
        {
            configs = [.. OverviewCardConfig.CreateDefaults(allowUtility)];
            AppSettings.Current.OverviewCards = configs;
        }
        else
        {
            configs = NormalizeOverviewConfigs(configs);
            if (!allowUtility)
                configs.RemoveAll(c => c.Kind == OverviewCardConfig.KindUtility);
            AppSettings.Current.OverviewCards = configs;
        }

        OverviewCards.Clear();
        foreach (var cfg in configs)
            OverviewCards.Add(new OverviewCardViewModel(cfg));

        RefreshOverviewCards();
    }

    /// <summary>当用户切换「宿舍水电费」模块或校园预设时，联动隐藏/移除首页水电费卡片。</summary>
    internal void SyncOverviewUtilityVisibility()
    {
        if (!EnableUtilityModule)
        {
            var removed = false;
            for (var i = OverviewCards.Count - 1; i >= 0; i--)
            {
                if (OverviewCards[i].Kind == OverviewCardConfig.KindUtility)
                {
                    OverviewCards.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed) PersistOverviewCards();
        }
        RefreshOverviewCards();
    }

    internal static List<OverviewCardConfig> NormalizeOverviewConfigs(IEnumerable<OverviewCardConfig> source)
    {
        var result = new List<OverviewCardConfig>();
        var hasUtility = false;
        foreach (var cfg in source)
        {
            if (cfg.Kind is OverviewCardConfig.KindUtility
                or OverviewCardConfig.KindElectricity
                or OverviewCardConfig.KindWater)
            {
                if (hasUtility) continue;
                hasUtility = true;
                var title = cfg.Title is "" or "宿舍电费" or "宿舍水费" ? "宿舍水电费" : cfg.Title;
                result.Add(new OverviewCardConfig
                {
                    Id = "preset-utility",
                    Kind = OverviewCardConfig.KindUtility,
                    Title = title,
                });
                continue;
            }
            result.Add(cfg);
        }
        return result;
    }

    /// <summary>根据最新待办、课表、水电、考试数据刷新全部顶部卡片数值（非「我的一天」页时记脏标记，切回时按需刷新）。</summary>
    public void RefreshOverviewCards() => RefreshOverviewCards(force: false);

    internal void RefreshOverviewCards(bool force)
    {
        var shouldPopulateNow = force
            || ShowOverviewStrip
            || Avalonia.Application.Current is null;

        if (shouldPopulateNow)
        {
            _overviewCardsDirty = false;
            foreach (var card in OverviewCards)
                PopulateOverviewCard(card);
        }
        else
        {
            _overviewCardsDirty = true;
        }

        OnPropertyChanged(nameof(HasOverviewCards));
        OnPropertyChanged(nameof(ShowOverviewStrip));
        OnPropertyChanged(nameof(ShowEmptyOverviewHint));
        OnPropertyChanged(nameof(ShowMyDayLowElectricityBanner));
    }

    internal void FlushOverviewCardsIfDirty()
    {
        if (_overviewCardsDirty && ShowOverviewStrip)
            RefreshOverviewCards(force: true);
    }

    /// <summary>添加一张内置实时卡片（若已存在相同内置卡片则不重复添加，只提示）。</summary>
    public bool AddPresetOverviewCard(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind) || kind == OverviewCardConfig.KindCustom)
            return false;

        if (kind is OverviewCardConfig.KindElectricity or OverviewCardConfig.KindWater)
            kind = OverviewCardConfig.KindUtility;

        if (OverviewCards.Any(c => c.Kind == kind))
        {
            ShowToast("该实时卡片已在顶部展示");
            return false;
        }

        var cfg = OverviewCardConfig.CreatePreset(kind);
        var vm = new OverviewCardViewModel(cfg);
        PopulateOverviewCard(vm);
        OverviewCards.Add(vm);
        PersistOverviewCards();
        OnPropertyChanged(nameof(HasOverviewCards));
        OnPropertyChanged(nameof(ShowEmptyOverviewHint));
        ShowToast($"已添加「{vm.Title}」卡片");
        return true;
    }

    /// <summary>添加一张用户自定义卡片并持久化。</summary>
    public OverviewCardViewModel AddCustomOverviewCard(OverviewCardConfig config)
    {
        config.Kind = OverviewCardConfig.KindCustom;
        if (string.IsNullOrWhiteSpace(config.Id))
            config.Id = Guid.NewGuid().ToString("N")[..8];
        if (string.IsNullOrWhiteSpace(config.Title))
            config.Title = "自定义卡片";

        var vm = new OverviewCardViewModel(config);
        PopulateOverviewCard(vm);
        OverviewCards.Add(vm);
        PersistOverviewCards();
        OnPropertyChanged(nameof(HasOverviewCards));
        OnPropertyChanged(nameof(ShowEmptyOverviewHint));
        ShowToast($"已添加自定义卡片「{vm.Title}」");
        return vm;
    }

    /// <summary>按 ID 移除一张顶部卡片并持久化。</summary>
    public bool RemoveOverviewCard(string id)
    {
        var target = OverviewCards.FirstOrDefault(c => c.Id == id);
        if (target is null) return false;

        OverviewCards.Remove(target);
        PersistOverviewCards();
        OnPropertyChanged(nameof(HasOverviewCards));
        OnPropertyChanged(nameof(ShowEmptyOverviewHint));
        ShowToast($"已移除「{target.Title}」卡片");
        return true;
    }

    /// <summary>移动卡片顺序（delta = -1 左移，+1 右移）。</summary>
    public bool MoveOverviewCard(string id, int delta)
    {
        var index = -1;
        for (var i = 0; i < OverviewCards.Count; i++)
        {
            if (OverviewCards[i].Id == id)
            {
                index = i;
                break;
            }
        }
        if (index < 0) return false;

        var next = index + delta;
        if (next < 0 || next >= OverviewCards.Count) return false;

        OverviewCards.Move(index, next);
        PersistOverviewCards();
        return true;
    }

    /// <summary>恢复默认的 3 张顶部卡片（待办进度 / 今日课程 / 近期考试或宿舍水电费）。</summary>
    public void ResetDefaultOverviewCards()
    {
        OverviewCards.Clear();
        foreach (var cfg in OverviewCardConfig.CreateDefaults(EnableUtilityModule))
            OverviewCards.Add(new OverviewCardViewModel(cfg));

        PersistOverviewCards();
        RefreshOverviewCards();
    }

    /// <summary>点击顶部卡片后的联动跳转。</summary>
    public void InvokeOverviewCard(OverviewCardViewModel card)
    {
        switch (card.Kind)
        {
            case OverviewCardConfig.KindPending:
                NavigateToKey("planned");
                break;
            case OverviewCardConfig.KindNextClass:
                NavigateToKey("timetable");
                break;
            case OverviewCardConfig.KindUtility:
            case OverviewCardConfig.KindElectricity:
            case OverviewCardConfig.KindWater:
                NavigateToKey("electricity");
                break;
            case OverviewCardConfig.KindExams:
                NavigateToKey("exam-info");
                break;
            case OverviewCardConfig.KindAnnouncements:
                var hasYktUnread = _cache.Any(i => i.Model.Source == TodoSource.Ykt && i.Kind == TodoKind.Announcement && !i.IsDone);
                var hasCxUnread = EnableChaoxing && _cache.Any(i => i.Model.Source == TodoSource.Chaoxing && i.Kind == TodoKind.Announcement && !i.IsDone);
                NavigateToPlatform(!hasYktUnread && hasCxUnread ? NavKeyChaoxing : NavKeyYkt, SubTabAnnouncement);
                break;
            case OverviewCardConfig.KindCalendar:
                OpenPlannedCalendar();
                break;
            case OverviewCardConfig.KindCustom:
                if (PlatformUrlValidator.TryGetSafeWebUri(card.Config.TargetUrl, out var uri))
                {
                    if (!OperatingSystem.IsAndroid()
                        && AppSettings.Current.OpenLinksInApp
                        && InAppWebRequested is { } openInApp)
                        openInApp(uri.AbsoluteUri, card.Title);
                    else
                        PlatformServices?.OpenUrl(uri.AbsoluteUri);
                }
                break;
        }
    }

    private void NavigateToKey(string key)
    {
        var nav = NavItems.FirstOrDefault(n => n.Key == key);
        if (nav is null) return;
        SelectedNav = nav;
        OnNavChanged();
    }

    private void PersistOverviewCards()
    {
        AppSettings.Current.OverviewCards = OverviewCards.Select(c => c.Config).ToList();
        SaveSettingsDebounced();
        EnqueueCloudOverviewCardsUpsert();
    }

    internal void PopulateOverviewCard(OverviewCardViewModel card)
    {
        card.SecondaryValue = string.Empty;
        card.SecondaryUnit = string.Empty;
        card.ShowProgressBar = false;
        card.ProgressPercent = 0;

        switch (card.Kind)
        {
            case OverviewCardConfig.KindPending:
                PopulatePendingCard(card);
                break;
            case OverviewCardConfig.KindNextClass:
                PopulateNextClassCard(card);
                break;
            case OverviewCardConfig.KindUtility:
            case OverviewCardConfig.KindElectricity:
            case OverviewCardConfig.KindWater:
                PopulateUtilityCard(card);
                break;
            case OverviewCardConfig.KindExams:
                PopulateExamsCard(card);
                break;
            case OverviewCardConfig.KindAnnouncements:
                PopulateAnnouncementsCard(card);
                break;
            case OverviewCardConfig.KindCalendar:
                PopulateCalendarCard(card);
                break;
            default:
                PopulateCustomCard(card);
                break;
        }
    }

    private void PopulatePendingCard(OverviewCardViewModel card)
    {
        IEnumerable<TodoItemViewModel> source = _cache.Count > 0 ? _cache : List.Items;
        var active = source
            .Where(i => i.Kind != TodoKind.Announcement && !i.IsCompletedOnServer && !i.IsDone)
            .ToList();
        var overdue = active.Count(i => i.IsOverdue);
        var dueToday = active.Count(i =>
            i.Model.EffectiveDueAt is { } d && d.Date == DateTimeOffset.Now.Date && !i.IsOverdue);
        var nearest = active
            .Where(i => i.Model.EffectiveDueAt is not null)
            .OrderBy(i => i.Model.EffectiveDueAt)
            .FirstOrDefault();

        card.Title = string.IsNullOrWhiteSpace(card.Config.Title) ? "待办进度" : card.Config.Title;
        card.Glyph = "\uF0AE";
        card.PrimaryValue = active.Count.ToString(CultureInfo.InvariantCulture);
        card.Unit = "项未完成";
        card.IsWarning = overdue > 0 || dueToday > 0;
        card.IsSuccess = active.Count == 0;
        card.TagText = overdue > 0
            ? $"{overdue} 项已逾期"
            : dueToday > 0
                ? $"{dueToday} 项今日截止"
                : active.Count == 0 ? "全部清零" : "节奏良好";
        card.Subtitle = nearest is not null
            ? $"最近：{nearest.CardTitle}（{nearest.DueText}）"
            : active.Count == 0 ? "当前没有待完成的作业或待办" : "暂无设定截止时间的事项";
        card.IsInteractive = true;
    }

    private void PopulateNextClassCard(OverviewCardViewModel card) =>
        PopulateNextClassCardCore(card, TodayClasses, CurrentTermStartDate, DateTime.Now);

    internal static void PopulateNextClassCardCore(
        OverviewCardViewModel card,
        IReadOnlyList<ClassSessionViewModel> todayClasses,
        string? termStartDate,
        DateTime now)
    {
        var customTitle = card.Config.Title is "" or "今日课程" or "当前 / 下节课程"
            ? null
            : card.Config.Title.Trim();
        card.Glyph = "\uF51B";
        card.IsInteractive = true;
        card.ShowProgressBar = false;
        card.ProgressPercent = 0;

        if (todayClasses.Count == 0)
        {
            card.Title = customTitle ?? "当前 / 下节课程";
            card.PrimaryValue = "今日无课";
            card.Unit = string.Empty;
            card.TagText = string.IsNullOrWhiteSpace(termStartDate) ? "未设基准" : "今日空闲";
            card.IsWarning = false;
            card.IsSuccess = !string.IsNullOrWhiteSpace(termStartDate);
            card.Subtitle = string.IsNullOrWhiteSpace(termStartDate)
                ? "在设置 → 通用填写学期第一周周一后自动展示"
                : "今天没有排课，点击查看本周完整课表";
            return;
        }

        var nowText = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        ClassSessionViewModel? current = null;
        ClassSessionViewModel? next = null;
        ClassSessionViewModel? afterNext = null;

        foreach (var session in todayClasses)
        {
            if (current is null
                && string.CompareOrdinal(session.StartTimeText, nowText) <= 0
                && string.CompareOrdinal(nowText, session.EndTimeText) < 0)
            {
                current = session;
                continue;
            }
            if (string.CompareOrdinal(session.StartTimeText, nowText) > 0)
            {
                if (next is null) next = session;
                else if (afterNext is null) afterNext = session;
            }
        }

        if (current is not null)
        {
            card.Title = customTitle ?? "当前课程";
            card.PrimaryValue = current.Name;
            card.Unit = current.HasLocation ? current.Location : string.Empty;
            card.TagText = $"上课中 · 至 {current.EndTimeText}";
            card.IsWarning = false;
            card.IsSuccess = true;
            card.ShowProgressBar = true;
            card.ProgressPercent = ComputeClassProgress(current.StartTimeText, current.EndTimeText, now);
            card.Subtitle = next is not null
                ? $"下节：{next.StartTimeText} {next.Name}{(next.HasLocation ? " · " + next.Location : string.Empty)}"
                : "今日最后一节，上完就空闲";
            return;
        }

        if (next is not null)
        {
            card.Title = customTitle ?? "下一节课程";
            card.PrimaryValue = next.Name;
            card.Unit = next.HasLocation ? next.Location : string.Empty;
            card.TagText = $"下节 {next.StartTimeText}";
            card.IsWarning = false;
            card.IsSuccess = false;
            card.Subtitle = afterNext is not null
                ? $"再下节：{afterNext.StartTimeText} {afterNext.Name}{(afterNext.HasLocation ? " · " + afterNext.Location : string.Empty)}"
                : $"上课时间 {next.TimeText} · 今日最后一节";
            return;
        }

        card.Title = customTitle ?? "当前 / 下节课程";
        card.PrimaryValue = "已全部上完";
        card.Unit = string.Empty;
        card.TagText = "今日已结课";
        card.IsWarning = false;
        card.IsSuccess = true;
        card.Subtitle = $"今日 {todayClasses.Count} 节课已结束，点击查看完整课表";
    }

    internal static double ComputeClassProgress(string startText, string endText, DateTime now)
    {
        if (!TimeSpan.TryParseExact(startText, @"hh\:mm", CultureInfo.InvariantCulture, out var start)
            || !TimeSpan.TryParseExact(endText, @"hh\:mm", CultureInfo.InvariantCulture, out var end)
            || end <= start)
        {
            return 0;
        }
        var ratio = (now.TimeOfDay - start).TotalMinutes / (end - start).TotalMinutes;
        return Math.Clamp(ratio * 100.0, 0, 100);
    }

    private void PopulateUtilityCard(OverviewCardViewModel card)
    {
        var customTitle = card.Config.Title is "" or "宿舍电费" or "宿舍水费"
            ? "宿舍水电费"
            : card.Config.Title.Trim();
        card.Title = customTitle;
        card.Glyph = "\uF0E7";
        card.IsInteractive = true;

        var hasElec = Electricity.HasSelectedRoom;
        var hasWater = Water.HasData;

        if (!hasElec && !hasWater)
        {
            card.PrimaryValue = "待查询";
            card.Unit = string.Empty;
            card.TagText = "未配置";
            card.IsWarning = false;
            card.IsSuccess = false;
            card.Subtitle = "点击查看水电详情，或到设置 → 通用配置学号";
            return;
        }

        if (hasElec && hasWater)
        {
            card.PrimaryValue = Electricity.SelectedRoomOddText;
            card.Unit = "度";
            card.SecondaryValue = $"¥{Water.TotalFee:F2}";
            card.SecondaryUnit = "水";
            card.IsWarning = Electricity.SelectedRoomLowBalance;
            card.IsSuccess = !Electricity.SelectedRoomLowBalance;
            card.TagText = Electricity.SelectedRoomLowBalance ? "低电量预警" : "电量正常";
            card.Subtitle = $"水费人均 ¥{Water.PerPersonTotalFee:F2}（{Water.TotalUsage:F1} m³）· {Electricity.SelectedRoomOverviewName}";
            return;
        }

        if (hasElec)
        {
            card.PrimaryValue = Electricity.SelectedRoomOddText;
            card.Unit = "度";
            card.IsWarning = Electricity.SelectedRoomLowBalance;
            card.IsSuccess = !Electricity.SelectedRoomLowBalance;
            card.TagText = Electricity.SelectedRoomLowBalance ? "低于阈值" : "电量正常";
            card.Subtitle = $"水费待查询 · {Electricity.SelectedRoomOverviewName}";
            return;
        }

        card.PrimaryValue = $"¥{Water.TotalFee:F2}";
        card.Unit = $"{Water.TotalUsage:F1} m³";
        card.IsWarning = false;
        card.IsSuccess = true;
        card.TagText = "电费待查询";
        card.Subtitle = $"4人均摊 ¥{Water.PerPersonTotalFee:F2} · {Water.PeriodText}";
    }

    private void PopulateExamsCard(OverviewCardViewModel card) =>
        PopulateExamsCardCore(card, ExamInfo.Items, DateTime.Now);

    internal static void PopulateExamsCardCore(
        OverviewCardViewModel card,
        IReadOnlyList<ExamListItemViewModel> items,
        DateTime now)
    {
        card.Title = string.IsNullOrWhiteSpace(card.Config.Title) ? "近期考试" : card.Config.Title;
        card.Glyph = "\uF073";
        card.IsInteractive = true;

        if (items.Count == 0)
        {
            card.PrimaryValue = "暂无考试";
            card.Unit = string.Empty;
            card.TagText = "暂无安排";
            card.IsWarning = false;
            card.IsSuccess = true;
            card.Subtitle = "点击进入考试页从教务系统获取";
            return;
        }

        var ordered = items.OrderBy(e => e.StartAt).ToList();
        var upcoming = ordered.Where(e => e.EndAt >= now).ToList();
        var activeList = upcoming.Count > 0 ? upcoming : ordered;

        var first = activeList[0];
        var second = activeList.Count > 1 ? activeList[1] : null;
        var firstLoc = !string.IsNullOrWhiteSpace(first.RoomLocation) ? first.RoomLocation : first.LocationText;

        card.PrimaryValue = first.CourseName;
        card.Unit = firstLoc;
        card.TagText = first.StartAt.ToString("MM-dd ddd", CultureInfo.GetCultureInfo("zh-CN"));
        card.IsWarning = upcoming.Count > 0;
        card.IsSuccess = upcoming.Count == 0;

        if (second is not null)
        {
            var secondLoc = !string.IsNullOrWhiteSpace(second.RoomLocation) ? second.RoomLocation : second.LocationText;
            card.Subtitle = string.IsNullOrWhiteSpace(secondLoc)
                ? $"下一场：{second.StartAt:MM-dd} {second.CourseName}"
                : $"下一场：{second.StartAt:MM-dd} {second.CourseName} · {secondLoc}";
        }
        else
        {
            card.Subtitle = $"考试时间 {first.TimeText} · 暂无更多考试";
        }
    }

    private void PopulateAnnouncementsCard(OverviewCardViewModel card)
    {
        var unread = _cache.Count(i => i.Kind == TodoKind.Announcement && !i.IsDone);
        card.Title = string.IsNullOrWhiteSpace(card.Config.Title) ? "未读公告" : card.Config.Title;
        card.Glyph = "\uF0A1";
        card.PrimaryValue = unread.ToString(CultureInfo.InvariantCulture);
        card.Unit = "条未读";
        card.IsWarning = unread > 0;
        card.IsSuccess = unread == 0;
        card.TagText = unread > 0 ? "待查看" : "已全部阅读";
        card.Subtitle = unread > 0 ? "点击查看课程公告详情" : "当前没有未读课程公告";
        card.IsInteractive = true;
    }

    private void PopulateCalendarCard(OverviewCardViewModel card) =>
        PopulateCalendarCardCore(card, DateOnly.FromDateTime(DateTime.Today));

    internal static void PopulateCalendarCardCore(OverviewCardViewModel card, DateOnly today)
    {
        var snap = ChineseCalendarService.GetSnapshot(today);
        card.Title = string.IsNullOrWhiteSpace(card.Config.Title) ? "节气与节假日" : card.Config.Title.Trim();
        card.Glyph = "\uF073";
        card.IsInteractive = true;

        if (snap.TodayMilestone is { } hit)
        {
            card.PrimaryValue = hit.Name;
            card.Unit = $"今天 · {today:M月d日}";
            card.IsSuccess = true;
            card.IsWarning = false;
            card.TagText = string.IsNullOrEmpty(snap.LunarDateText)
                ? $"今日{hit.KindLabel}"
                : $"今日 · {snap.LunarDateText}";

            var afterText = snap.Upcoming.Count > 0
                ? "下个：" + string.Join(" · ", snap.Upcoming.Take(2)
                    .Select(m => $"{m.Name}({m.Date:M/d}，{m.DaysUntil}天后)"))
                : $"{today:M月d日} {snap.WeekdayText}";
            card.Subtitle = afterText;
            return;
        }

        if (snap.NextMilestone is { } next)
        {
            card.PrimaryValue = next.Name;
            card.Unit = $"{next.DaysUntil} 天后 · {next.Date:M月d日}";
            card.IsSuccess = next.Kind == CalendarMilestoneKind.LegalHoliday && next.DaysUntil <= 7;
            card.IsWarning = next.Kind == CalendarMilestoneKind.LegalHoliday && next.DaysUntil <= 2;
            card.TagText = string.IsNullOrEmpty(snap.LunarDateText)
                ? $"{today:M/d} {snap.WeekdayText}"
                : $"{snap.WeekdayText} · {snap.LunarDateText}";

            var more = snap.Upcoming.Skip(1).Take(2)
                .Select(m => $"{m.Name}({m.Date:M/d})")
                .ToList();
            card.Subtitle = more.Count > 0
                ? $"之后：{string.Join(" · ", more)}"
                : $"{today:M月d日} {snap.WeekdayText} · {next.KindLabel}";
            return;
        }

        card.PrimaryValue = $"{today:M月d日}";
        card.Unit = snap.WeekdayText;
        card.IsSuccess = false;
        card.IsWarning = false;
        card.TagText = snap.LunarDateText;
        card.Subtitle = "近期暂无节气或节假日";
    }

    private void ShowCalendarSnapshotToast(DateOnly today)
    {
        var snap = ChineseCalendarService.GetSnapshot(today);
        var head = string.IsNullOrEmpty(snap.LunarDateText)
            ? $"{today:M月d日} {snap.WeekdayText}"
            : $"{today:M月d日} {snap.WeekdayText}({snap.LunarDateText})";
        var parts = new List<string>(4);
        if (snap.TodayMilestone is { } hit)
            parts.Add($"今日{hit.Name}");
        foreach (var m in snap.Upcoming.Take(3))
            parts.Add($"{m.Name} {m.DaysUntil}天后");
        ShowToast(parts.Count > 0 ? $"{head}｜{string.Join(" · ", parts)}" : head);
    }

    private static void PopulateCustomCard(OverviewCardViewModel card)
    {
        var cfg = card.Config;
        card.Title = string.IsNullOrWhiteSpace(cfg.Title) ? "自定义卡片" : cfg.Title.Trim();
        card.Glyph = "\uF02E";
        card.IsWarning = string.Equals(cfg.AccentKind, "warn", StringComparison.OrdinalIgnoreCase);
        card.IsSuccess = string.Equals(cfg.AccentKind, "ok", StringComparison.OrdinalIgnoreCase);
        card.IsInteractive = PlatformUrlValidator.TryGetSafeWebUri(cfg.TargetUrl, out _);

        if (TryFormatCountdown(cfg.TargetDate, DateTime.Today, out var countValue, out var countUnit, out var countTag))
        {
            card.PrimaryValue = countValue;
            card.Unit = countUnit;
            card.TagText = string.IsNullOrWhiteSpace(cfg.TagText) ? countTag : cfg.TagText.Trim();
            card.Subtitle = string.IsNullOrWhiteSpace(cfg.Subtitle)
                ? $"目标日期：{cfg.TargetDate}"
                : cfg.Subtitle.Trim();
        }
        else
        {
            card.PrimaryValue = string.IsNullOrWhiteSpace(cfg.Value) ? "—" : cfg.Value.Trim();
            card.Unit = cfg.Unit.Trim();
            card.TagText = cfg.TagText.Trim();
            card.Subtitle = cfg.Subtitle.Trim();
        }
    }

    /// <summary>把 <c>yyyy-MM-dd</c> 目标日期格式化为倒计时数值与标签（便于单元测试）。</summary>
    internal static bool TryFormatCountdown(
        string? targetDateText,
        DateTime today,
        out string value,
        out string unit,
        out string tag)
    {
        value = string.Empty;
        unit = string.Empty;
        tag = string.Empty;
        if (string.IsNullOrWhiteSpace(targetDateText)) return false;

        if (!DateTime.TryParseExact(
                targetDateText.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var target))
        {
            return false;
        }

        var diff = (target.Date - today.Date).Days;
        if (diff > 0)
        {
            value = diff.ToString(CultureInfo.InvariantCulture);
            unit = "天后";
            tag = "倒计时";
        }
        else if (diff == 0)
        {
            value = "就是今天";
            unit = string.Empty;
            tag = "今日目标";
        }
        else
        {
            value = Math.Abs(diff).ToString(CultureInfo.InvariantCulture);
            unit = "天前";
            tag = "已过目标";
        }

        return true;
    }
}
