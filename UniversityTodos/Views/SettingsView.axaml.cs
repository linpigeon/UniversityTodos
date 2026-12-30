using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 桌面端设置页交互（四选项卡 + 折叠面板布局；Android 端已独立拆分至 <see cref="MobileSettingsView"/>）。
/// 四个选项卡通过资源 DataTemplate 按需首次实例化并缓存，缩短首次打开设置页的视觉树构造耗时。
/// </summary>
public partial class SettingsView : UserControl
{
    private bool? _accountWideLayout;
    private bool? _timetableWideLayout;
    private MainViewModel? _attachedVm;
    private readonly Dictionary<int, ScrollViewer> _builtTabs = new();
    private int _lastTabIndex = -1;

    public SettingsView()
    {
        InitializeComponent();

        DataContextChanged += (_, _) => AttachVm();
        AttachVm();
        SizeChanged += (_, _) => UpdateAccountResponsiveLayout();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachVm();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachVm();
    }

    private ScrollViewer? EnsureTabLoaded(int tabIndex)
    {
        var normalized = Math.Clamp(tabIndex, 0, 3);
        if (_builtTabs.TryGetValue(normalized, out var existing)) return existing;

        var key = $"SettingsTabTemplate_{normalized}";
        if (!Resources.TryGetValue(key, out var raw) || raw is not IDataTemplate template)
            return null;

        if (template.Build(Vm) is not ScrollViewer scroller)
            return null;

        _builtTabs[normalized] = scroller;
        SettingsContentGrid.Children.Add(scroller);
        if (normalized == 1) _accountWideLayout = null;
        if (normalized == 2) _timetableWideLayout = null;
        UpdateAccountResponsiveLayout();
        return scroller;
    }

    private T? FindInTab<T>(int tabIndex, string name) where T : Control
    {
        if (!_builtTabs.TryGetValue(tabIndex, out var scroller)) return null;
        if (NameScope.GetNameScope(scroller)?.Find<T>(name) is { } scoped)
            return scoped;
        return scroller.GetLogicalDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
    }

    private void UpdateAccountResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) width = 800;
        var wide = width >= 580;

        if (_builtTabs.ContainsKey(1) && _accountWideLayout != wide)
        {
            _accountWideLayout = wide;
            SetHeaderLayout(FindInTab<Grid>(1, "YktHeaderGrid"), FindInTab<Control>(1, "YktHeaderActions"), wide);
            SetHeaderLayout(FindInTab<Grid>(1, "CxHeaderGrid"), FindInTab<Control>(1, "CxHeaderActions"), wide);
            SetHeaderLayout(FindInTab<Grid>(1, "PgHeaderGrid"), FindInTab<Control>(1, "PgHeaderActions"), wide);
            SetHeaderLayout(FindInTab<Grid>(1, "JwHeaderGrid"), FindInTab<Control>(1, "JwHeaderActions"), wide);
            SetHeaderLayout(FindInTab<Grid>(1, "WaterHeaderGrid"), FindInTab<Control>(1, "WaterHeaderActions"), wide);

            SetTwoFieldGrid(FindInTab<Grid>(1, "CloudLoginCredGrid"), FindInTab<Control>(1, "CloudLoginPasswordField"), wide);
            SetTwoFieldGrid(FindInTab<Grid>(1, "CloudRegCredGrid"), FindInTab<Control>(1, "CloudRegPasswordField"), wide);
            SetTwoFieldGrid(FindInTab<Grid>(1, "CloudRegExtraGrid"), FindInTab<Control>(1, "CloudRegNoteField"), wide);

            SetTwoFieldGrid(FindInTab<Grid>(1, "CxCredGrid"), FindInTab<Control>(1, "CxPasswordField"), wide);
            SetTwoFieldGrid(FindInTab<Grid>(1, "PgCredGrid"), FindInTab<Control>(1, "PgPasswordField"), wide);
            SetTwoFieldGrid(FindInTab<Grid>(1, "JwCredGrid"), FindInTab<Control>(1, "JwPasswordField"), wide);
            SetTwoFieldGrid(FindInTab<Grid>(1, "WaterCredGrid"), FindInTab<Control>(1, "WaterPasswordField"), wide);

            if (FindInTab<Grid>(1, "JwUrlGrid") is { } jwUrlGrid
                && FindInTab<Control>(1, "JwSaveButton") is { } jwSaveButton)
            {
                jwUrlGrid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,Auto" : "*");
                Grid.SetRow(jwSaveButton, wide ? 0 : 1);
                Grid.SetColumn(jwSaveButton, wide ? 1 : 0);
            }
        }

        if (_builtTabs.ContainsKey(2) && _timetableWideLayout != wide)
        {
            _timetableWideLayout = wide;
            SetTwoFieldGrid(FindInTab<Grid>(2, "PeriodProfileMetaGrid"), FindInTab<Control>(2, "PeriodProfileWeeksField"), wide);
            SetTwoFieldGrid(FindInTab<Grid>(2, "PeriodProfileConditionGrid"), FindInTab<Control>(2, "PeriodProfileLocationField"), wide);
        }
    }

    private static void SetHeaderLayout(Grid? headerGrid, Control? actions, bool wide)
    {
        if (headerGrid is null || actions is null) return;
        headerGrid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,Auto" : "*");
        Grid.SetRow(actions, wide ? 0 : 1);
        Grid.SetColumn(actions, wide ? 1 : 0);
    }

    private static void SetTwoFieldGrid(Grid? grid, Control? secondField, bool wide)
    {
        if (grid is null || secondField is null) return;
        grid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,*" : "*");
        Grid.SetRow(secondField, wide ? 0 : 1);
        Grid.SetColumn(secondField, wide ? 1 : 0);
    }

    private void DetachVm()
    {
        if (_attachedVm is null) return;
        _attachedVm.PropertyChanged -= OnVmPropertyChanged;
        _attachedVm.ScrollToUtilitySettingsRequested -= OnScrollToUtilitySettingsRequested;
        _attachedVm.ScrollToSyncSettingsRequested -= OnScrollToSyncSettingsRequested;
        _attachedVm = null;
    }

    private void AttachVm()
    {
        DetachVm();
        if (Vm is not { } vm) return;

        vm.PeriodsEditor.CompactMode = false;
        vm.ConfirmUpdateRequested = (title, msg) => SettingsViewActions.ConfirmUpdateAsync(this, title, msg);
        vm.PropertyChanged += OnVmPropertyChanged;
        vm.ScrollToUtilitySettingsRequested += OnScrollToUtilitySettingsRequested;
        vm.ScrollToSyncSettingsRequested += OnScrollToSyncSettingsRequested;
        _attachedVm = vm;
        _lastTabIndex = vm.SettingsTabIndex;
        EnsureTabLoaded(vm.SettingsTabIndex);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SettingsTabIndex) && Vm is { } vm)
        {
            var prev = _lastTabIndex;
            var next = vm.SettingsTabIndex;
            _lastTabIndex = next;
            var scroller = EnsureTabLoaded(next);
            if (scroller is not null && IsLoaded && prev >= 0 && prev != next)
            {
                var offsetX = next > prev ? 20.0 : -20.0;
                ViewMotionHelper.PlayEntrance(scroller, offsetX: offsetX, offsetY: 0, durationMs: 195);
            }
        }
    }

    private void OnArchiveDaysPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { Tag: string raw } && int.TryParse(raw, out var days))
            vm.SetCompletedAutoArchiveDays(days);
    }

    private void OnScrollToSyncSettingsRequested()
    {
        EnsureTabLoaded(0);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (FindInTab<Expander>(0, "SyncReminderCard") is { } card)
            {
                card.IsExpanded = true;
                card.BringIntoView();
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnScrollToUtilitySettingsRequested()
    {
        EnsureTabLoaded(0);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (FindInTab<Expander>(0, "UtilitySettingsCard") is { } card)
            {
                card.IsExpanded = true;
                card.BringIntoView();
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>打开课表管理（手工增删改课程 + CSV 导入）。</summary>
    private async void OnManageScheduleClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            await vm.OpenScheduleManagerAsync(owner);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "管理课表", ex);
        }
    }

    private async void OnExportBackupClick(object? sender, RoutedEventArgs e) =>
        await SettingsViewActions.ExportBackupAsync(this, Vm);

    private async void OnRestoreBackupClick(object? sender, RoutedEventArgs e) =>
        await SettingsViewActions.RestoreBackupAsync(this, Vm);

    private async void OnSaveJwUrlClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.SaveJwLoginUrlAsync(); }
        catch (Exception) { }
    }

    private async void OnPickWallpaperClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.PickWallpaperAsync(this, vm);
    }

    private void OnClearWallpaperClick(object? sender, RoutedEventArgs e) => Vm?.ClearWallpaper();

    private void OnOpenUpdatePageClick(object? sender, RoutedEventArgs e) => Vm?.OpenUpdatePage();

    private void OnOpenDataDirectoryClick(object? sender, RoutedEventArgs e) => Vm?.OpenDataDirectory();

    private void OnShowSettingsTabClick(object? sender, RoutedEventArgs e) => Vm?.ShowSettingsTab(0);

    private void OnShowAccountTabClick(object? sender, RoutedEventArgs e) => Vm?.ShowSettingsTab(1);

    private void OnShowTimetableTabClick(object? sender, RoutedEventArgs e) => Vm?.ShowSettingsTab(2);

    private void OnShowAboutTabClick(object? sender, RoutedEventArgs e) => Vm?.ShowSettingsTab(3);

    // ---------------- 节次时间表编辑器 ----------------

    private void OnAddPeriodProfileClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.AddProfile();

    private void OnDeletePeriodProfileClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.DeleteSelectedProfile();

    private void OnGeneratePeriodsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.PeriodsEditor.GeneratePeriods();
        if (!vm.PeriodsEditor.StatusIsError)
            FindInTab<Button>(2, "BatchGenerateButton")?.Flyout?.Hide();
    }

    private void OnLoadUniversalPeriodsClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.LoadUniversalPeriods();

    private void OnLoadIllustratedBundleClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.LoadIllustratedBundle();

    private void OnAddPresetStandardClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.AddPresetProfile(Timetable.PresetKeyStandard);

    private void OnAddPresetBowenClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.AddPresetProfile(Timetable.PresetKeyBowen);

    private void OnAddPresetHongyiClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.AddPresetProfile(Timetable.PresetKeyHongyi);

    private void OnApplyPresetStandardClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.ApplyPresetToCurrent(Timetable.PresetKeyStandard);

    private void OnApplyPresetBowenClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.ApplyPresetToCurrent(Timetable.PresetKeyBowen);

    private void OnApplyPresetHongyiClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.ApplyPresetToCurrent(Timetable.PresetKeyHongyi);

    private async void OnExportPeriodSchedulesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.ExportPeriodSchedulesAsync(this, vm);
    }

    private async void OnImportPeriodSchedulesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.ImportPeriodSchedulesAsync(this, vm);
    }

    private void OnAddPeriodClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.AddPeriod();

    private void OnRemovePeriodClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.RemoveLast();

    private void OnResetPeriodsClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.ResetToDefault();

    private void OnDisablePeriodClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PeriodRowViewModel row }) Vm?.PeriodsEditor.Disable(row);
    }

    private void OnEnablePeriodClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PeriodRowViewModel row }) Vm?.PeriodsEditor.Enable(row);
    }

    private async void OnSavePeriodsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.SavePeriodsAsync(vm);
    }

    private async void OnPickAvatarClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.PickAvatarAsync(this, vm);
    }

    private async void OnLogoutCloudAccountClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.LogoutCloudAccountAsync(this, vm);
    }

    private void OnYktLoginClick(object? sender, RoutedEventArgs e) => Vm?.OpenYktLogin();

    private void OnOpenYktHomeClick(object? sender, RoutedEventArgs e) => Vm?.OpenYuketangHome();

    private void OnToggleYktShareClick(object? sender, RoutedEventArgs e) => Vm?.ToggleYktSharePanel();

    private async void OnCopyYktSessionClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.CopyYktSessionAsync(this, vm);
    }

    private async void OnImportYktSessionFromClipboardClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && FindInTab<TextBox>(1, "YktShareCookieInput") is { } input)
            await SettingsViewActions.ImportYktSessionFromClipboardAsync(this, vm, input);
    }

    private async void OnImportYktSessionInputClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && FindInTab<TextBox>(1, "YktShareCookieInput") is { } input)
            await SettingsViewActions.ImportYktSessionFromInputAsync(vm, input);
    }

    private async void OnYktLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.LogoutYktAsync(this, vm);
    }

    private void OnChaoxingLoginClick(object? sender, RoutedEventArgs e) => Vm?.OpenChaoxingLogin();

    private async void OnChaoxingLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.LogoutChaoxingAsync(this, vm);
    }

    private void OnPigaiLoginClick(object? sender, RoutedEventArgs e) => Vm?.OpenPigaiLogin();

    private async void OnPigaiLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.LogoutPigaiAsync(this, vm);
    }

    private void OnWeekChipClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Control { DataContext: SelectableSlotChip chip })
            vm.PeriodsEditor.ToggleWeek(chip.Value);
    }

    private void OnWeeksPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Control { Tag: string preset })
            vm.PeriodsEditor.ApplyWeeksPreset(preset);
    }

    private void OnWeekdayChipClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Control { DataContext: SelectableSlotChip chip })
            vm.PeriodsEditor.ToggleWeekday(chip.Value);
    }

    private void OnWeekdaysPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Control { Tag: string preset })
            vm.PeriodsEditor.ApplyWeekdaysPreset(preset);
    }
}
