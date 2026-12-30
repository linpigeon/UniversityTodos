using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// Android 端专属设置视图：一级 M3 分组主页 + 点击直达各扁平设置子页（无电脑端折叠下拉框）。
/// 11 个二级子页均存放于资源 DataTemplate 中，仅在首次进入对应子页时按需实例化并缓存挂载。
/// </summary>
public partial class MobileSettingsView : UserControl
{
    private MainViewModel? _attachedVm;
    private readonly Dictionary<MobileSettingsPage, ScrollViewer> _builtSubpages = new();
    private MobileSettingsPage _lastSettingsPage = MobileSettingsPage.Hub;
    private Flyout? _batchGenerateFlyout;
    private Flyout? _activeWeeksFlyout;
    private Flyout? _sharedTimePickerFlyout;
    private TimePickerPresenter? _sharedTimePickerPresenter;
    private PeriodRowViewModel? _editingTimeRow;
    private bool _editingTimeIsStart;

    public MobileSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachVm();
        AttachVm();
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

    private void DetachVm()
    {
        if (_attachedVm is null) return;
        _attachedVm.PropertyChanged -= OnVmPropertyChanged;
        _attachedVm = null;
    }

    private void AttachVm()
    {
        DetachVm();
        if (Vm is not { } vm) return;

        _attachedVm = vm;
        _lastSettingsPage = vm.CurrentMobileSettingsPage;
        vm.PeriodsEditor.CompactMode = true;
        vm.ConfirmUpdateRequested = (title, msg) => SettingsViewActions.ConfirmUpdateAsync(this, title, msg);
        vm.PropertyChanged += OnVmPropertyChanged;
        RefreshHubGroupCorners();
        EnsureSubpageLoaded(vm.CurrentMobileSettingsPage);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ShowUtilityNav)
            or nameof(MainViewModel.SupportsHomeScreenWidgets)
            or nameof(MainViewModel.SettingsOpen))
        {
            RefreshHubGroupCorners();
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentMobileSettingsPage) && Vm is { } vm)
        {
            var prev = _lastSettingsPage;
            var next = vm.CurrentMobileSettingsPage;
            _lastSettingsPage = next;

            if (next == MobileSettingsPage.Hub)
            {
                // 返回设置主页时释放重型二级子页视觉树，避免访问多个子页后托管堆持续累加。
                ReleaseSubpages();
                if (IsLoaded && prev != MobileSettingsPage.Hub)
                    ViewMotionHelper.PlayEntrance(MobileSettingsHubScroller, offsetX: -22, offsetY: 0, durationMs: 190);
            }
            else
            {
                ReleaseSubpages(keep: next);
                var scroller = EnsureSubpageLoaded(next);
                if (scroller is not null) scroller.Offset = new Vector(0, 0);
                if (next == MobileSettingsPage.Timetable)
                    vm.PeriodsEditor.CompactMode = true;

                if (IsLoaded && prev != next)
                {
                    ViewMotionHelper.PlayEntrance(MobileSubpageHeader, offsetX: 18, offsetY: 0, durationMs: 190);
                    ViewMotionHelper.PlayEntrance(MobileSubpagesHost, offsetX: 34, offsetY: 0, durationMs: 210);
                }
            }
        }
    }

    /// <summary>按每组当前实际可见的行动态分配 m3-single / m3-first / m3-middle / m3-last 圆角，避免末项隐藏时露出 4dp 尖底角。</summary>
    private void RefreshHubGroupCorners()
    {
        UpdateGroupCorners(HubGroupAccountPanel);
        UpdateGroupCorners(HubGroupCampusPanel);
        UpdateGroupCorners(HubGroupExperiencePanel);
        UpdateGroupCorners(HubGroupAppPanel);
    }

    private static void UpdateGroupCorners(StackPanel panel)
    {
        var visible = new List<Border>();
        foreach (var child in panel.Children)
        {
            if (child is Border b && b.Classes.Contains("m3-group-item") && b.IsVisible)
                visible.Add(b);
        }

        for (var i = 0; i < visible.Count; i++)
        {
            var item = visible[i];
            item.Classes.Set("m3-single", visible.Count == 1);
            item.Classes.Set("m3-first", visible.Count > 1 && i == 0);
            item.Classes.Set("m3-middle", visible.Count > 2 && i > 0 && i < visible.Count - 1);
            item.Classes.Set("m3-last", visible.Count > 1 && i == visible.Count - 1);
        }
    }

    private ScrollViewer? EnsureSubpageLoaded(MobileSettingsPage page)
    {
        if (page == MobileSettingsPage.Hub) return null;
        if (_builtSubpages.TryGetValue(page, out var existing)) return existing;

        var key = $"SubpageTemplate_{page}";
        if (!Resources.TryGetValue(key, out var raw) || raw is not IDataTemplate template)
            return null;

        if (template.Build(Vm) is not ScrollViewer scroller)
            return null;

        _builtSubpages[page] = scroller;
        MobileSubpagesHost.Children.Add(scroller);
        return scroller;
    }

    /// <summary>释放不再展示的设置二级子页视觉树（默认全部释放，可指定保留当前页），压低常驻内存。</summary>
    public void ReleaseSubpages(MobileSettingsPage? keep = null)
    {
        if (_builtSubpages.Count == 0) return;
        List<MobileSettingsPage>? toRemove = null;
        foreach (var kv in _builtSubpages)
        {
            if (keep is { } k && kv.Key == k) continue;
            MobileSubpagesHost.Children.Remove(kv.Value);
            toRemove ??= new List<MobileSettingsPage>();
            toRemove.Add(kv.Key);
        }
        if (toRemove is null) return;
        foreach (var key in toRemove)
            _builtSubpages.Remove(key);
    }

    private T? FindInSubpage<T>(MobileSettingsPage page, string name) where T : Control
    {
        if (!_builtSubpages.TryGetValue(page, out var scroller)) return null;
        if (NameScope.GetNameScope(scroller)?.Find<T>(name) is { } scoped)
            return scoped;
        return scroller.GetLogicalDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
    }

    // ---------------- 主页直达跳转与返回 ----------------

    private void OnSubpageBackClick(object? sender, RoutedEventArgs e) => Vm?.CloseSettingsSubpage();

    private void OnHubRowTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { Tag: string raw } && Enum.TryParse<MobileSettingsPage>(raw, out var page))
            vm.OpenMobileSettingsPage(page);
    }

    private void OnGoPlatformAccountsClick(object? sender, RoutedEventArgs e) =>
        Vm?.OpenMobileSettingsPage(MobileSettingsPage.PlatformAccounts);

    private void OnArchiveDaysPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { Tag: string raw } && int.TryParse(raw, out var days))
            vm.SetCompletedAutoArchiveDays(days);
    }

    private void OnOpenTimetableClick(object? sender, RoutedEventArgs e) => Vm?.OpenTimetable();

    private void OnOpenJwImportClick(object? sender, RoutedEventArgs e) => Vm?.OpenJwImport();

    // ---------------- 外观 / 提醒快捷预设 ----------------

    private void OnSelectThemeSegmentClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { Tag: string raw } && int.TryParse(raw, out var idx))
            vm.ThemeModeIndex = idx;
    }

    private async void OnPickWallpaperClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await SettingsViewActions.PickWallpaperAsync(this, vm);
    }

    private void OnClearWallpaperClick(object? sender, RoutedEventArgs e) => Vm?.ClearWallpaper();

    // ---------------- 账号与凭据 ----------------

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
        if (Vm is { } vm && FindInSubpage<TextBox>(MobileSettingsPage.PlatformAccounts, "YktShareCookieInput") is { } input)
            await SettingsViewActions.ImportYktSessionFromClipboardAsync(this, vm, input);
    }

    private async void OnImportYktSessionInputClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && FindInSubpage<TextBox>(MobileSettingsPage.PlatformAccounts, "YktShareCookieInput") is { } input)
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

    private async void OnSaveJwUrlClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.SaveJwLoginUrlAsync(); }
        catch (Exception) { }
    }

    // ---------------- 节次时间表 ----------------

    private void OnOpenBatchGenerateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;
        if (_batchGenerateFlyout is null
            && Resources.TryGetValue("FlyoutTemplate_BatchGenerate", out var raw)
            && raw is IDataTemplate template)
        {
            _batchGenerateFlyout = new Flyout
            {
                Placement = PlacementMode.BottomEdgeAlignedLeft,
                Content = template.Build(Vm),
            };
        }
        _batchGenerateFlyout?.ShowAt(anchor);
    }

    private void OnOpenActiveWeeksClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;
        if (_activeWeeksFlyout is null
            && Resources.TryGetValue("FlyoutTemplate_ActiveWeeks", out var raw)
            && raw is IDataTemplate template)
        {
            _activeWeeksFlyout = new Flyout
            {
                Placement = PlacementMode.BottomEdgeAlignedLeft,
                Content = template.Build(Vm),
            };
        }
        _activeWeeksFlyout?.ShowAt(anchor);
    }

    private void OnPeriodTimeButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PeriodRowViewModel row, Tag: string which } btn)
            return;

        _editingTimeRow = row;
        _editingTimeIsStart = string.Equals(which, "start", StringComparison.Ordinal);

        if (_sharedTimePickerFlyout is null || _sharedTimePickerPresenter is null)
        {
            var presenter = new TimePickerPresenter
            {
                ClockIdentifier = "24HourClock",
                UseSeconds = false,
                MinuteIncrement = 1,
            };
            var flyout = new Flyout
            {
                Placement = PlacementMode.Bottom,
                Content = presenter,
            };
            presenter.Confirmed += (_, _) =>
            {
                if (_editingTimeRow is { } target)
                {
                    if (_editingTimeIsStart) target.StartTimeValue = presenter.Time;
                    else target.EndTimeValue = presenter.Time;
                }
                flyout.Hide();
            };
            presenter.Dismissed += (_, _) => flyout.Hide();

            _sharedTimePickerPresenter = presenter;
            _sharedTimePickerFlyout = flyout;
        }

        var initial = (_editingTimeIsStart ? row.StartTimeValue : row.EndTimeValue) ?? new TimeSpan(8, 0, 0);
        _sharedTimePickerPresenter.Time = initial;
        _sharedTimePickerFlyout.ShowAt(btn);
    }

    private void OnAddPeriodProfileClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.AddProfile();

    private void OnDeletePeriodProfileClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.DeleteSelectedProfile();

    private void OnGeneratePeriodsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.PeriodsEditor.GeneratePeriods();
        if (!vm.PeriodsEditor.StatusIsError)
            _batchGenerateFlyout?.Hide();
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

    // ---------------- 更新与备份 ----------------

    private void OnOpenUpdatePageClick(object? sender, RoutedEventArgs e) => Vm?.OpenUpdatePage();

    private async void OnExportBackupClick(object? sender, RoutedEventArgs e) =>
        await SettingsViewActions.ExportBackupAsync(this, Vm);

    private async void OnRestoreBackupClick(object? sender, RoutedEventArgs e) =>
        await SettingsViewActions.RestoreBackupAsync(this, Vm);
}
