using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using UniversityTodos.Models;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>待办列表（桌面主工作区与移动端全屏列表共用）的交互。</summary>
public partial class TodoListView : UserControl
{
    private readonly ITemplate<Panel?> _overviewDesktopPanelTemplate;
    private static readonly ITemplate<Panel?> OverviewMobilePanelTemplate =
        new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 });

    private bool _mobileSearchExpanded;
    private YktPptView? _embeddedYktPptView;
    private ChaoxingMaterialsView? _embeddedChaoxingMaterialsView;
    private CalendarMonthView? _plannedCalendarView;
    private MainViewModel? _hookedVm;
    private PropertyChangedEventHandler? _vmHandler;
    private string _activeHostMode = "list";
    private string? _lastNavKey;

    public TodoListView()
    {
        InitializeComponent();
        _overviewDesktopPanelTemplate = OverviewCardsItems.ItemsPanel;
        DataContextChanged += (_, _) => HookVm(DataContext as MainViewModel);
        UpdateScrollLayout();
        SizeChanged += (_, _) => UpdateResponsiveOverviewLayout();
    }

    /// <summary>顶部 Bento 卡片自适应列数：窄屏 1 列、中等 2 列、宽屏 3 列。</summary>
    public static readonly StyledProperty<int> OverviewColumnsProperty =
        AvaloniaProperty.Register<TodoListView, int>(nameof(OverviewColumns), 3);

    public int OverviewColumns
    {
        get => GetValue(OverviewColumnsProperty);
        set => SetValue(OverviewColumnsProperty, value);
    }

    private void UpdateScrollLayout()
    {
        // 桌面端与移动端统一让 TodoItemsControl 留在有限高度的 TodoItemsScroller 中，
        // 保证 VirtualizingStackPanel 在 Android 上也真正按视口虚拟化（零 ListBoxItem 封装开销）。
        TodoItemsScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        UpdateScrollHostVisibility();
        OverviewCardsItems.ItemsPanel = DrawerMode
            ? OverviewMobilePanelTemplate
            : _overviewDesktopPanelTemplate;
        if (_embeddedYktPptView is not null)
            _embeddedYktPptView.CompactMode = DrawerMode;
        if (_embeddedChaoxingMaterialsView is not null)
            _embeddedChaoxingMaterialsView.CompactMode = DrawerMode;
        if (_plannedCalendarView is not null)
            _plannedCalendarView.CompactMode = DrawerMode;
        UpdateMobileSearchVisibility();
        UpdateResponsiveOverviewLayout();
    }

    private void UpdateScrollHostVisibility(bool animate = false)
    {
        var showPpt = Vm?.ShowEmbeddedYktPpt == true;
        var showMaterials = Vm?.ShowEmbeddedChaoxingMaterials == true;
        var showCal = Vm?.ShowPlannedCalendar == true;
        var nextMode = showPpt ? "ppt" : (showMaterials ? "materials" : (showCal ? "cal" : "list"));
        var prevMode = _activeHostMode;
        _activeHostMode = nextMode;

        TodoListHost.IsVisible = !showPpt && !showMaterials && !showCal;
        if (showPpt)
            EnsureEmbeddedYktPptView();
        if (showMaterials)
            EnsureEmbeddedChaoxingMaterialsView();
        if (showCal)
            EnsurePlannedCalendarView();

        if (!animate || !IsLoaded || string.Equals(prevMode, nextMode, StringComparison.Ordinal))
            return;

        if (nextMode == "cal")
            ViewMotionHelper.PlayEntrance(PlannedCalendarHost, offsetX: 18, offsetY: 0, durationMs: 190);
        else if (nextMode == "ppt")
            ViewMotionHelper.PlayEntrance(EmbeddedYktPptHost, offsetX: 0, offsetY: 10, durationMs: 190);
        else if (nextMode == "materials")
            ViewMotionHelper.PlayEntrance(EmbeddedChaoxingMaterialsHost, offsetX: 0, offsetY: 10, durationMs: 190);
        else if (prevMode == "cal")
            ViewMotionHelper.PlayEntrance(TodoListHost, offsetX: -18, offsetY: 0, durationMs: 190);
        else
            ViewMotionHelper.PlayEntrance(TodoListHost, offsetX: 0, offsetY: 8, durationMs: 170);
    }

    private void EnsurePlannedCalendarView()
    {
        if (Vm?.ShowPlannedCalendar != true) return;
        if (_plannedCalendarView is null)
        {
            _plannedCalendarView = new CalendarMonthView
            {
                CompactMode = DrawerMode,
            };
            _plannedCalendarView.AddTodoForDateRequested += OnCalendarAddTodoForDateRequested;
        }
        _plannedCalendarView.CompactMode = DrawerMode;
        if (!ReferenceEquals(PlannedCalendarHost.Content, _plannedCalendarView))
            PlannedCalendarHost.Content = _plannedCalendarView;
    }

    private async void OnCalendarAddTodoForDateRequested(object? sender, DateOnly date)
    {
        if (Vm is not { } vm) return;
        var defaultDueAt = new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)));
        try
        {
            if (DrawerMode)
            {
                AddTodoForDateRequested?.Invoke(this, defaultDueAt);
                return;
            }

            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var draft = await TodoEditorWindow.ShowAsync(owner, null, defaultDueAt);
            if (draft is null) return;
            await vm.AddManualTodoAsync(draft);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "新建待办", ex);
        }
    }

    private void OnPlannedListModeClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetPlannedCalendarMode(false);

    private void OnPlannedCalendarModeClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetPlannedCalendarMode(true);

    private void OnShowRecentCompletedClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || !vm.ViewingArchivedCompleted) return;
        vm.SetViewingArchivedCompleted(false);
        if (IsLoaded && TodoListHost.IsVisible)
            ViewMotionHelper.PlayEntrance(TodoListHost, offsetX: -14, offsetY: 0, durationMs: 175);
    }

    private void OnShowArchivedCompletedClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.ViewingArchivedCompleted) return;
        vm.SetViewingArchivedCompleted(true);
        if (IsLoaded && TodoListHost.IsVisible)
            ViewMotionHelper.PlayEntrance(TodoListHost, offsetX: 14, offsetY: 0, durationMs: 175);
    }

    private void OnQuickArchiveDaysClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { Tag: string raw } && int.TryParse(raw, out var days))
            vm.SetCompletedAutoArchiveDays(days);
    }

    private void OnLoadMoreArchivedClick(object? sender, RoutedEventArgs e) =>
        Vm?.LoadMoreArchivedCompleted();

    private void EnsureEmbeddedYktPptView()
    {
        if (Vm?.ShowEmbeddedYktPpt != true) return;
        _embeddedYktPptView ??= new YktPptView
        {
            EmbeddedMode = true,
            CompactMode = DrawerMode,
        };
        _embeddedYktPptView.CompactMode = DrawerMode;
        if (!ReferenceEquals(EmbeddedYktPptHost.Content, _embeddedYktPptView))
            EmbeddedYktPptHost.Content = _embeddedYktPptView;
    }

    private void EnsureEmbeddedChaoxingMaterialsView()
    {
        if (Vm?.ShowEmbeddedChaoxingMaterials != true) return;
        _embeddedChaoxingMaterialsView ??= new ChaoxingMaterialsView
        {
            EmbeddedMode = true,
            CompactMode = DrawerMode,
        };
        _embeddedChaoxingMaterialsView.CompactMode = DrawerMode;
        if (!ReferenceEquals(EmbeddedChaoxingMaterialsHost.Content, _embeddedChaoxingMaterialsView))
            EmbeddedChaoxingMaterialsHost.Content = _embeddedChaoxingMaterialsView;
    }

    private void UpdateResponsiveOverviewLayout()
    {
        TodayOverviewPanel.Margin = DrawerMode ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 0);

        foreach (var scroller in TodayOverviewPanel.GetLogicalDescendants().OfType<ScrollViewer>())
        {
            scroller.VerticalScrollBarVisibility = DrawerMode
                ? ScrollBarVisibility.Disabled
                : ScrollBarVisibility.Auto;
            scroller.HorizontalScrollBarVisibility = DrawerMode
                ? ScrollBarVisibility.Hidden
                : ScrollBarVisibility.Disabled;
        }

        var width = Bounds.Width;
        var cols = DrawerMode || (width > 1 && width < 520)
            ? 1
            : width > 1 && width < 760
                ? 2
                : 3;
        if (OverviewColumns != cols)
            OverviewColumns = cols;

        if (DrawerMode)
        {
            OverviewCardsScroller.MaxHeight = double.PositiveInfinity;
            return;
        }

        var totalHeight = Bounds.Height > 1 ? Bounds.Height : 700;
        OverviewCardsScroller.MaxHeight = Math.Clamp(totalHeight * 0.28, 120, 230);
    }

    private void HookVm(MainViewModel? vm)
    {
        UnhookVm();
        if (vm is null)
        {
            UpdateMobileSearchVisibility();
            return;
        }

        _hookedVm = vm;
        _lastNavKey = vm.SelectedNav?.Key;
        _vmHandler = (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsSearching) or nameof(MainViewModel.SearchText))
                UpdateMobileSearchVisibility();
            if (e.PropertyName is nameof(MainViewModel.ShowEmbeddedYktPpt)
                or nameof(MainViewModel.ShowEmbeddedChaoxingMaterials)
                or nameof(MainViewModel.ShowPlannedCalendar)
                or nameof(MainViewModel.IsSearching))
            {
                UpdateScrollHostVisibility(animate: true);
            }
            else if (e.PropertyName == nameof(MainViewModel.SelectedNav))
            {
                var nextKey = vm.SelectedNav?.Key;
                if (!string.Equals(_lastNavKey, nextKey, StringComparison.Ordinal))
                {
                    _lastNavKey = nextKey;
                    if (IsLoaded && vm.ShowTodoPane && TodoListHost.IsVisible)
                        ViewMotionHelper.PlayEntrance(TodoListHost, offsetX: 0, offsetY: 8, durationMs: 165, startOpacity: 0.25);
                }
            }
        };
        vm.PropertyChanged += _vmHandler;
        UpdateMobileSearchVisibility();
        UpdateScrollHostVisibility(animate: false);
    }

    private void UnhookVm()
    {
        if (_hookedVm is not null && _vmHandler is not null)
            _hookedVm.PropertyChanged -= _vmHandler;
        _hookedVm = null;
        _vmHandler = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        UnhookVm();
    }

    private void UpdateMobileSearchVisibility()
    {
        var open = DrawerMode && (_mobileSearchExpanded || Vm?.IsSearching == true);
        MobileSearchPanel.IsVisible = open;
        MobileSearchToggleButton.Classes.Set("active", open);
    }

    /// <summary>供移动外壳系统返回键调用：若搜索栏处于展开态则先收起并清空搜索词。</summary>
    public bool CollapseMobileSearchIfOpen()
    {
        if (!DrawerMode || (!MobileSearchPanel.IsVisible && Vm?.IsSearching != true))
            return false;

        _mobileSearchExpanded = false;
        if (Vm is { } vm && !string.IsNullOrEmpty(vm.SearchText))
            vm.SearchText = string.Empty;
        UpdateMobileSearchVisibility();
        return true;
    }

    /// <summary>
    /// true = 移动端宿主：头部按钮切覆盖式抽屉；false（默认）= 宽屏：切侧边栏收起。
    /// 由宿主的 axaml 设置（移动端 MobileShellView 置 true），与布局切换逻辑解耦。
    /// </summary>
    public static readonly StyledProperty<bool> DrawerModeProperty =
        AvaloniaProperty.Register<TodoListView, bool>(nameof(DrawerMode));

    public bool DrawerMode
    {
        get => GetValue(DrawerModeProperty);
        set => SetValue(DrawerModeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DrawerModeProperty) UpdateScrollLayout();
    }

    public event EventHandler? AddTodoRequested;
    public event EventHandler<DateTimeOffset>? AddTodoForDateRequested;
    public event EventHandler<string?>? SmartImportRequested;

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnToggleSidebarClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (DrawerMode) vm.DrawerOpen = !vm.DrawerOpen;
        else vm.ToggleSidebar();
    }

    // ---------------- 可自定义顶部 Bento 卡片交互 ----------------

    private void OnOverviewCardTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>() is not null)
            return;
        if (Vm is not { } vm) return;
        if (sender is Border { DataContext: OverviewCardViewModel card })
            vm.InvokeOverviewCard(card);
    }

    private void OnRemoveCardButtonClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: OverviewCardViewModel card })
            vm.RemoveOverviewCard(card.Id);
    }

    private void OnRemoveCardClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: OverviewCardViewModel card })
            vm.RemoveOverviewCard(card.Id);
    }

    private void OnMoveCardLeftClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: OverviewCardViewModel card })
            vm.MoveOverviewCard(card.Id, -1);
    }

    private void OnMoveCardRightClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: OverviewCardViewModel card })
            vm.MoveOverviewCard(card.Id, 1);
    }

    private void OnAddPresetPendingClick(object? sender, RoutedEventArgs e) =>
        Vm?.AddPresetOverviewCard(OverviewCardConfig.KindPending);

    private void OnAddPresetNextClassClick(object? sender, RoutedEventArgs e) =>
        Vm?.AddPresetOverviewCard(OverviewCardConfig.KindNextClass);

    private void OnAddPresetUtilityClick(object? sender, RoutedEventArgs e) =>
        Vm?.AddPresetOverviewCard(OverviewCardConfig.KindUtility);

    private void OnAddPresetExamsClick(object? sender, RoutedEventArgs e) =>
        Vm?.AddPresetOverviewCard(OverviewCardConfig.KindExams);

    private void OnAddPresetAnnouncementsClick(object? sender, RoutedEventArgs e) =>
        Vm?.AddPresetOverviewCard(OverviewCardConfig.KindAnnouncements);

    private void OnAddPresetCalendarClick(object? sender, RoutedEventArgs e) =>
        Vm?.AddPresetOverviewCard(OverviewCardConfig.KindCalendar);

    private void OnResetOverviewCardsClick(object? sender, RoutedEventArgs e) =>
        Vm?.ResetDefaultOverviewCards();

    private void OnGoElectricityClick(object? sender, RoutedEventArgs e) =>
        Vm?.OpenElectricity();

    private void OnDismissLowElectricityClick(object? sender, RoutedEventArgs e) =>
        Vm?.DismissMyDayLowElectricityBanner();

    // ---------------- 来源与星标筛选胶囊 ----------------

    private void OnFilterAllClick(object? sender, RoutedEventArgs e) => Vm?.SetQuickSourceFilter("all");
    private void OnFilterStarredClick(object? sender, RoutedEventArgs e) => Vm?.ToggleStarredQuickFilter();
    private void OnToggleStarredFilterClick(object? sender, RoutedEventArgs e) => Vm?.ToggleStarredQuickFilter();
    private void OnFilterUrgentClick(object? sender, RoutedEventArgs e) => Vm?.SetQuickSourceFilter("urgent");
    private void OnFilterYktClick(object? sender, RoutedEventArgs e) => Vm?.SetQuickSourceFilter("ykt");
    private void OnFilterChaoxingClick(object? sender, RoutedEventArgs e) => Vm?.SetQuickSourceFilter("chaoxing");
    private void OnFilterPigaiClick(object? sender, RoutedEventArgs e) => Vm?.SetQuickSourceFilter("pigai");
    private void OnFilterManualClick(object? sender, RoutedEventArgs e) => Vm?.SetQuickSourceFilter("manual");

    private async void OnAddCustomCardClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var config = await OverviewCardEditorWindow.ShowAsync(owner);
            if (config is null) return;
            vm.AddCustomOverviewCard(config);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "添加自定义卡片", ex);
        }
    }

    // ---------------- 待办列表原有交互 ----------------

    private async void OnMarkAllReadClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        try
        {
            if (!await SettingsViewActions.ConfirmAsync(
                    this,
                    "全部标记为已读",
                    "将把当前所有未读公告标记为已读（若已登录雨课堂，也会同步清空雨课堂通知中心未读）。继续吗？",
                    "全部已读",
                    "取消"))
                return;

            var result = await vm.MarkAllReadAsync();

            if (!result.LocalApplied)
            {
                await SettingsViewActions.NotifyAsync(this, vm, "标记已读失败",
                    $"本应用的已读状态未能更新：{result.RemoteFailureReason ?? "未知原因"}");
                return;
            }

            if (result.RemoteSynced)
            {
                vm.ShowToast("已全部标记为已读");
                return;
            }

            if (result.AuthExpired)
            {
                await SettingsViewActions.NotifyAsync(this, vm, "已标记，但雨课堂未同步",
                    $"本应用内已标记为已读。但雨课堂登录态已失效（{result.RemoteFailureReason}），"
                    + "那边的通知中心没有清掉。到「设置 → 账号」重新登录后可再试一次。");
                return;
            }

            vm.SyncStatus = $"已在本地标记为已读；雨课堂未接受同步：{result.RemoteFailureReason}";
            vm.ShowToast("已在本地全部标为已读（雨课堂同步未成功）");
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "标记已读", ex);
        }
    }

    private void OnCheckCircleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: TodoItemViewModel item })
        {
            e.Handled = true;
            if (item.CanToggleDone)
                _ = vm.ToggleDoneAsync(item);
        }
    }

    private async void OnStarTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (sender is Control { DataContext: TodoItemViewModel item })
            {
                e.Handled = true;
                await vm.ToggleStarAsync(item);
            }
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "星标", ex);
        }
    }

    private async void OnAddTodoClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        // 在月历模式下点击右下角悬浮 + 号，自动预填当前选中的月历日期
        DateTimeOffset? defaultDue = vm.ShowPlannedCalendar
            ? new DateTimeOffset(vm.Calendar.SelectedDate.ToDateTime(new TimeOnly(21, 0)))
            : null;
        try
        {
            if (DrawerMode)
            {
                if (defaultDue is { } due)
                    AddTodoForDateRequested?.Invoke(this, due);
                else
                    AddTodoRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var draft = await TodoEditorWindow.ShowAsync(owner, null, defaultDue);
            if (draft is null) return;
            await vm.AddManualTodoAsync(draft);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "新建待办", ex);
        }
    }

    private async void OnSmartImportClick(object? sender, RoutedEventArgs e)
    {
        await OpenSmartImportAsync(initialText: null);
    }

    private async void OnOpenClipboardSmartImportClick(object? sender, RoutedEventArgs e)
    {
        var text = Vm?.ClipboardBannerRawText;
        await OpenSmartImportAsync(initialText: string.IsNullOrWhiteSpace(text) ? null : text);
    }

    private async System.Threading.Tasks.Task OpenSmartImportAsync(string? initialText)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (DrawerMode)
            {
                SmartImportRequested?.Invoke(this, initialText);
                return;
            }

            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var entries = await SmartImportWindow.ShowAsync(owner, vm, initialText);
            if (entries is { Count: > 0 })
                await vm.ImportSmartParsedEntriesAsync(entries);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "群消息智能识别", ex);
        }
    }

    private void OnToggleMobileSearchClick(object? sender, RoutedEventArgs e)
    {
        if (!DrawerMode) return;
        if (_mobileSearchExpanded || Vm?.IsSearching == true)
        {
            _mobileSearchExpanded = false;
            if (Vm is { } vm && !string.IsNullOrEmpty(vm.SearchText))
                vm.SearchText = string.Empty;
            UpdateMobileSearchVisibility();
            return;
        }

        _mobileSearchExpanded = true;
        UpdateMobileSearchVisibility();
        MobileSearchBox.Focus();
    }

    private void OnToggleHideDoneClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            vm.List.HideLocallyDone = !vm.List.HideLocallyDone;
    }

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.SearchText = string.Empty;
        if (DrawerMode)
        {
            _mobileSearchExpanded = false;
            UpdateMobileSearchVisibility();
        }
    }

    private void OnCourseTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is not Border { DataContext: ChaoxingCourseViewModel course }) return;
        vm.List.SelectedCourse = course;
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is not Border { DataContext: TodoItemViewModel item }) return;

        if (e.Source is Visual v
            && (v.FindAncestorOfType<CheckBox>() is not null || v.FindAncestorOfType<Button>() is not null))
            return;

        vm.SelectedItem = item;
    }

    private void OnOpenSourceClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var item = (sender as Control)?.DataContext as TodoItemViewModel ?? vm.SelectedItem;
        if (item is not null) vm.OpenSource(item);
    }

    private void OnGoLoginClick(object? sender, RoutedEventArgs e) => Vm?.OpenAccountSettings();

    private void OnGroupNoneClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.ListGroupModeIndex = 0;
    }

    private void OnGroupSourceClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.ListGroupModeIndex = 1;
    }

    private void OnGroupCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.ListGroupModeIndex = 2;
    }

    private void OnSortTimeClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.ListSortModeIndex = 0;
    }

    private void OnSortPriorityClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.ListSortModeIndex = 1;
    }

    private void OnPlatformSubTabClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: PlatformSubTab tab })
            vm.SelectPlatformSubTab(tab.Key);
    }

    private void OnAnnCatAllClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetAnnouncementCategoryFilter(AnnouncementClassifier.KeyAll);

    private void OnAnnCatScheduleClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetAnnouncementCategoryFilter(AnnouncementClassifier.KeySchedule);

    private void OnAnnCatExamClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetAnnouncementCategoryFilter(AnnouncementClassifier.KeyExam);

    private void OnAnnCatMaterialClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetAnnouncementCategoryFilter(AnnouncementClassifier.KeyMaterial);

    private void OnAnnCatCourseClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetAnnouncementCategoryFilter(AnnouncementClassifier.KeyCourse);

    private void OnAnnCatSystemClick(object? sender, RoutedEventArgs e) =>
        Vm?.SetAnnouncementCategoryFilter(AnnouncementClassifier.KeySystem);

    private void OnAnnGroupNoneClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.AnnouncementGroupModeIndex = 0;
    }

    private void OnAnnGroupCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.AnnouncementGroupModeIndex = 1;
    }

    private void OnAnnGroupCategoryClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.AnnouncementGroupModeIndex = 2;
    }

    private void OnToggleAnnUnreadOnlyClick(object? sender, RoutedEventArgs e) =>
        Vm?.ToggleAnnouncementUnreadOnly();
}
