using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>设置页的交互（壁纸文件选择、更新确认）。</summary>
public partial class SettingsView : UserControl
{
    public static readonly Avalonia.StyledProperty<bool> CompactModeProperty =
        Avalonia.AvaloniaProperty.Register<SettingsView, bool>(nameof(CompactMode));

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    public SettingsView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnTabSwipePressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnTabSwipeReleased, RoutingStrategies.Tunnel);

        // 发现新版本后的「是否现在更新」确认框。
        // 由视图提供弹窗（需要 Window 作为 owner），ViewModel 只负责问「同不同意」，
        // 两者通过委托解耦。切换 DataContext 时重新挂钩，避免挂到旧的 ViewModel 上。
        DataContextChanged += (_, _) =>
        {
            AttachUpdateConfirm();
            ApplyCompactMode();
        };
        AttachUpdateConfirm();
        ApplyCompactMode();
        SizeChanged += (_, _) => UpdateAccountResponsiveLayout();
        UpdateAccountResponsiveLayout();
    }

    private bool? _accountWideLayout;

    private void UpdateAccountResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) width = CompactMode ? 360 : 800;
        var wide = !CompactMode && width >= 580;
        if (_accountWideLayout == wide) return;
        _accountWideLayout = wide;

        SetHeaderLayout(ProfileHeaderGrid, ProfileHeaderActions, wide);
        SetHeaderLayout(YktHeaderGrid, YktHeaderActions, wide);
        SetHeaderLayout(CxHeaderGrid, CxHeaderActions, wide);
        SetHeaderLayout(PgHeaderGrid, PgHeaderActions, wide);
        SetHeaderLayout(WaterHeaderGrid, WaterHeaderActions, wide);

        SetTwoFieldGrid(CloudLoginCredGrid, CloudLoginPasswordField, wide);
        SetTwoFieldGrid(CloudRegCredGrid, CloudRegPasswordField, wide);
        SetTwoFieldGrid(CloudRegExtraGrid, CloudRegNoteField, wide);

        SetTwoFieldGrid(CxCredGrid, CxPasswordField, wide);
        SetTwoFieldGrid(PgCredGrid, PgPasswordField, wide);
        SetTwoFieldGrid(WaterCredGrid, WaterPasswordField, wide);
        SetTwoFieldGrid(PeriodProfileMetaGrid, PeriodProfileWeeksField, wide);
        SetTwoFieldGrid(PeriodProfileConditionGrid, PeriodProfileLocationField, wide);

        JwUrlGrid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,Auto" : "*");
        Grid.SetRow(JwSaveButton, wide ? 0 : 1);
        Grid.SetColumn(JwSaveButton, wide ? 1 : 0);
    }

    private static void SetHeaderLayout(Grid headerGrid, Control actions, bool wide)
    {
        headerGrid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,Auto" : "*");
        Grid.SetRow(actions, wide ? 0 : 1);
        Grid.SetColumn(actions, wide ? 1 : 0);
    }

    private static void SetTwoFieldGrid(Grid grid, Control secondField, bool wide)
    {
        grid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,*" : "*");
        Grid.SetRow(secondField, wide ? 0 : 1);
        Grid.SetColumn(secondField, wide ? 1 : 0);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty)
        {
            ApplyCompactMode();
            UpdateAccountResponsiveLayout();
        }
    }

    private void ApplyCompactMode()
    {
        if (Vm is { } vm) vm.PeriodsEditor.CompactMode = CompactMode;
        UpdateMobileSettingsMode();
    }

    private void UpdateMobileSettingsMode()
    {
        var mobile = CompactMode;
        var atHub = mobile && (Vm?.SettingsMobileAtHub ?? true);

        DesktopSettingsHeader.IsVisible = !mobile;
        MobileSettingsHubScroller.IsVisible = atHub;
        MobileSubpageHeader.IsVisible = mobile && !atHub;
        SettingsContentGrid.IsVisible = !atHub;
        SettingsContentGrid.Margin = mobile
            ? new Thickness(16, 4, 16, 20)
            : new Thickness(26, 8, 26, 22);

        AppearanceTitleDesktop.IsVisible = !mobile;
        AppearanceTitleMobile.IsVisible = mobile;
        AppearanceSubtitleDesktop.IsVisible = !mobile;
        AppearanceSubtitleMobile.IsVisible = mobile;
        OpacityDescDesktop.IsVisible = !mobile;
        OpacityDescMobile.IsVisible = mobile;
        ThemeComboRow.IsVisible = !mobile;
        ThemeSegmentedRow.IsVisible = mobile;
        AutoSyncPresetBar.IsVisible = mobile;
        ClassRemindPresetBar.IsVisible = mobile;
    }

    private void OnMobileSubpageBackClick(object? sender, RoutedEventArgs e) => Vm?.CloseSettingsSubpage();

    private void OnHubOpenAccountTapped(object? sender, TappedEventArgs e) => Vm?.OpenSettingsSubpage(1);

    private void OnHubOpenAppearanceTapped(object? sender, TappedEventArgs e) => Vm?.OpenSettingsSubpage(0);

    private void OnHubOpenTimetableTapped(object? sender, TappedEventArgs e) => Vm?.OpenSettingsSubpage(2);

    private void OnHubOpenSyncTapped(object? sender, TappedEventArgs e) => Vm?.OpenSettingsSubpage(0, "sync");

    private void OnHubOpenUtilityTapped(object? sender, TappedEventArgs e) => Vm?.OpenSettingsSubpage(0, "utility");

    private void OnHubOpenAboutTapped(object? sender, TappedEventArgs e) => Vm?.OpenSettingsSubpage(3);

    private void OnSelectThemeSegmentClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { Tag: string raw } && int.TryParse(raw, out var idx))
            vm.ThemeModeIndex = idx;
    }

    private void OnAutoSyncPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { Tag: string raw } && int.TryParse(raw, out var minutes))
            vm.AutoRefreshMinutes = minutes;
    }

    private void OnClassRemindPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Button { Tag: string raw } && int.TryParse(raw, out var minutes))
            vm.ClassReminderMinutes = minutes;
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

    /// <summary>导出数据备份（设置/登录态/待办/课表等业务 JSON）。</summary>
    private async void OnExportBackupClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        try
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出数据备份",
                SuggestedFileName = DataBackupService.SuggestedFileName(),
                DefaultExtension = "zip",
                FileTypeChoices =
                [
                    new FilePickerFileType("备份文件") { Patterns = ["*.zip"] },
                ],
            });
            if (file is null) return;

            var count = DataBackupService.CreateBackup(AppPaths.DataDirectory, file.Path.LocalPath);
            await MessageBox.ShowAsync(owner, "备份完成",
                count > 0 ? $"已导出 {count} 个数据文件。" : "没有可备份的数据文件。");
        }
        catch (Exception ex)
        {
            await MessageBox.ShowAsync(owner, "备份失败", ex.Message);
        }
    }

    /// <summary>从备份恢复；恢复前自动把当前数据另存一份。</summary>
    private async void OnRestoreBackupClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        try
        {
            var picked = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择数据备份",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("备份文件") { Patterns = ["*.zip"] },
                ],
            });
            if (picked.Count == 0) return;

            if (!await MessageBox.ConfirmAsync(owner, "从备份恢复",
                    "这会覆盖当前设置、登录态、待办缓存、自建待办与课表。\n"
                    + "恢复前会自动把当前数据另存一份。继续吗？"))
                return;

            var safety = DataBackupService.BackupBeforeRestore(AppPaths.DataDirectory);
            if (safety is null)
            {
                await MessageBox.ShowAsync(owner, "无法恢复",
                    "恢复前的自动备份失败，为保护当前数据，已中止恢复。\n"
                    + "请先手动导出一次备份，确认可写后再重试。");
                return;
            }

            var count = DataBackupService.RestoreBackup(
                picked[0].Path.LocalPath, AppPaths.DataDirectory);

            await MessageBox.ShowAsync(owner, "恢复完成",
                $"已恢复 {count} 个文件。\n\n恢复前的数据已备份到：\n{safety}"
                + "\n\n应用将退出，请重新打开。");
            MainViewModel.PlatformServices?.RequestExitForUpdate();
        }
        catch (Exception ex)
        {
            await MessageBox.ShowAsync(owner, "恢复失败", ex.Message);
        }
    }

    /// <summary>把确认框与滚动事件挂到当前 ViewModel 上。</summary>
    private MainViewModel? _attachedVm;

    private void AttachUpdateConfirm()
    {
        if (_attachedVm is not null)
        {
            _attachedVm.ScrollToUtilitySettingsRequested -= OnScrollToUtilitySettingsRequested;
            _attachedVm.ScrollToSyncSettingsRequested -= OnScrollToSyncSettingsRequested;
            _attachedVm.PropertyChanged -= OnAttachedVmPropertyChanged;
            _attachedVm = null;
        }
        if (Vm is { } vm)
        {
            vm.ConfirmUpdateRequested = ConfirmUpdateAsync;
            vm.ScrollToUtilitySettingsRequested += OnScrollToUtilitySettingsRequested;
            vm.ScrollToSyncSettingsRequested += OnScrollToSyncSettingsRequested;
            vm.PropertyChanged += OnAttachedVmPropertyChanged;
            _attachedVm = vm;
        }
        UpdateMobileSettingsMode();
    }

    private void OnAttachedVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SettingsMobileSubpage) or nameof(MainViewModel.SettingsOpen))
            UpdateMobileSettingsMode();
    }

    private void OnScrollToSyncSettingsRequested()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (SyncReminderCard is not null)
            {
                SyncReminderCard.IsExpanded = true;
                SyncReminderCard.BringIntoView();
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnScrollToUtilitySettingsRequested()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (UtilitySettingsCard is not null)
            {
                UtilitySettingsCard.IsExpanded = true;
                UtilitySettingsCard.BringIntoView();
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>弹确认框问用户是否现在更新（桌面端用 MessageBox，Android 用平台原生 AlertDialog）。</summary>
    private async Task<bool> ConfirmUpdateAsync(string title, string message)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is Window owner)
                return await MessageBox.ConfirmAsync(owner, title, message);

            if (MainViewModel.PlatformServices?.ConfirmAsync(title, message, "立即更新", "稍后再说") is { } platformConfirm)
                return await platformConfirm;

            // 无头自检或未提供确认框的平台返回 false（不擅自更新）。
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private MainViewModel? Vm => DataContext as MainViewModel;
    private bool _trackingTabSwipe;
    private Avalonia.Point _tabSwipeStart;

    private void OnTabSwipePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CompactMode || Vm?.SettingsMobileAtHub == true || !e.Pointer.IsPrimary) return;
        if (e.Source is not Visual visual) return;

        // 输入框、按钮、开关、滑块等控件保留自己的手势，不触发页面切换。
        if (visual.FindAncestorOfType<Button>(true) is not null
            || visual.FindAncestorOfType<ComboBox>(true) is not null
            || visual.FindAncestorOfType<TextBox>(true) is not null
            || visual.FindAncestorOfType<ToggleSwitch>(true) is not null
            || visual.FindAncestorOfType<Slider>(true) is not null
            || visual.FindAncestorOfType<NumericUpDown>(true) is not null)
            return;

        _trackingTabSwipe = true;
        _tabSwipeStart = e.GetCurrentPoint(this).Position;
    }

    private void OnTabSwipeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_trackingTabSwipe || !e.Pointer.IsPrimary) return;
        _trackingTabSwipe = false;

        var end = e.GetCurrentPoint(this).Position;
        var dx = end.X - _tabSwipeStart.X;
        var dy = Math.Abs(end.Y - _tabSwipeStart.Y);
        if (Math.Abs(dx) < 60 || dy > 40 || Vm is not { } vm) return;

        var next = Math.Clamp(vm.SettingsTabIndex + (dx < 0 ? 1 : -1), 0, 3);
        if (next == vm.SettingsTabIndex) return;

        vm.ShowSettingsTab(next);
        var target = next switch
        {
            0 => SettingsTabScroller,
            1 => AccountTabScroller,
            2 => TimetableTabScroller,
            _ => AboutTabScroller,
        };
        SwipeTransition.Play(target, dx < 0 ? 48 : -48);
        e.Handled = true;
    }

    /// <summary>保存教务系统登录页网址（非 https 会在 ViewModel 里被拒绝并给出提示）。</summary>
    private async void OnSaveJwUrlClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.SaveJwLoginUrlAsync();
        }
        catch (Exception)
        {
            // async void：异常逃逸会终止进程。保存失败不影响其它设置。
        }
    }

    private async void OnPickWallpaperClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;

        // try 必须从文件选择器就包住：OpenFilePickerAsync 与 OpenReadAsync 都会抛
        // （存储提供程序不可用、流被关闭等），async void 里逃逸会终止进程。
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择壁纸图片",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("图片")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"],
                        MimeTypes = ["image/*"],
                        AppleUniformTypeIdentifiers = ["public.image"],
                    },
                ],
            });

            if (files.Count == 0 || files[0] is not { } file) return;

            // 复制到应用数据目录再设置：Android 的 SAF 返回 content://（没有本地路径，
            // TryGetLocalPath 为 null）；每次用独立文件名避免覆盖仍被旧 Bitmap 占用的句柄，
            // 加载成功后再清理历史壁纸文件。
            var rawExt = System.IO.Path.GetExtension(file.Name ?? string.Empty).ToLowerInvariant();
            var ext = rawExt is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" ? rawExt : ".img";
            System.IO.Directory.CreateDirectory(AppPaths.DataDirectory);
            var dest = System.IO.Path.Combine(
                AppPaths.DataDirectory,
                $"wallpaper-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}");
            await using (var src = await file.OpenReadAsync())
            await using (var dst = System.IO.File.Create(dest))
            {
                await src.CopyToAsync(dst);
            }
            var prev = AppSettings.Current.WallpaperPath;
            vm.SetWallpaper(dest);
            if (!string.Equals(AppSettings.Current.WallpaperPath, dest, StringComparison.OrdinalIgnoreCase))
            {
                try { System.IO.File.Delete(dest); } catch { }
            }
            else if (!string.IsNullOrWhiteSpace(prev)
                     && !string.Equals(prev, dest, StringComparison.OrdinalIgnoreCase)
                     && prev.StartsWith(AppPaths.DataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                try { if (System.IO.File.Exists(prev)) System.IO.File.Delete(prev); } catch { }
            }
        }
        catch (Exception ex)
        {
            vm.WallpaperStatus = $"壁纸读取失败：{ex.Message}";
            vm.SyncStatus = vm.WallpaperStatus;
        }
    }

    private void OnClearWallpaperClick(object? sender, RoutedEventArgs e)
    {
        Vm?.ClearWallpaper();
    }

    private void OnOpenUpdatePageClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenUpdatePage();
    }

    private void OnOpenDataDirectoryClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenDataDirectory();
    }

    private void OnShowSettingsTabClick(object? sender, RoutedEventArgs e)
    {
        Vm?.ShowSettingsTab(0);
    }

    private void OnShowAccountTabClick(object? sender, RoutedEventArgs e)
    {
        Vm?.ShowSettingsTab(1);
    }

    private void OnShowTimetableTabClick(object? sender, RoutedEventArgs e)
    {
        Vm?.ShowSettingsTab(2);
    }

    private void OnShowAboutTabClick(object? sender, RoutedEventArgs e)
    {
        Vm?.ShowSettingsTab(3);
    }

    // ---------------- 节次时间表编辑器（多时间表 + 预设 + 导入导出） ----------------

    private void OnAddPeriodProfileClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.AddProfile();

    private void OnDeletePeriodProfileClick(object? sender, RoutedEventArgs e) => Vm?.PeriodsEditor.DeleteSelectedProfile();

    private void OnGeneratePeriodsClick(object? sender, RoutedEventArgs e) =>
        Vm?.PeriodsEditor.GeneratePeriods();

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
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            string json;
            try
            {
                json = vm.PeriodsEditor.ExportJson();
            }
            catch (ArgumentException ex)
            {
                vm.PeriodsEditor.Status = $"导出前校验失败：{ex.Message}";
                vm.PeriodsEditor.StatusIsError = true;
                return;
            }

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出节次时间表",
                SuggestedFileName = "period-schedules.json",
                DefaultExtension = "json",
                FileTypeChoices =
                [
                    new FilePickerFileType("时间表 JSON")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json"],
                    },
                ],
            });
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new System.IO.StreamWriter(stream, new System.Text.UTF8Encoding(false));
            await writer.WriteAsync(json);
            await writer.FlushAsync();

            vm.PeriodsEditor.Status = $"已导出 {vm.PeriodsEditor.Profiles.Count} 套时间表到 {file.Name}。";
            vm.PeriodsEditor.StatusIsError = false;
            vm.ShowToast("时间表已导出");
        }
        catch (Exception ex)
        {
            vm.PeriodsEditor.Status = $"导出失败：{ex.Message}";
            vm.PeriodsEditor.StatusIsError = true;
        }
    }

    private async void OnImportPeriodSchedulesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入节次时间表",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("时间表 JSON")
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;

            await using var stream = await file.OpenReadAsync();
            using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = await reader.ReadToEndAsync();
            if (await vm.PeriodsEditor.ImportJsonAsync(json))
                vm.ShowToast("时间表已导入并保存");
        }
        catch (Exception ex)
        {
            vm.PeriodsEditor.Status = $"导入失败：{ex.Message}";
            vm.PeriodsEditor.StatusIsError = true;
        }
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

    /// <summary>
    /// 保存时间表：校验失败会在编辑器里给出具体原因（这里不再弹窗，避免两处提示打架）。
    /// </summary>
    private async void OnSavePeriodsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.PeriodsEditor.SaveAsync();
        }
        catch (Exception ex)
        {
            // async void：异常逃逸会终止进程。
            vm.PeriodsEditor.Status = $"保存失败：{ex.Message}";
            vm.PeriodsEditor.StatusIsError = true;
        }
    }

    private async void OnPickAvatarClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;

        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择自定义头像图片",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("图片")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"],
                        MimeTypes = ["image/*"],
                        AppleUniformTypeIdentifiers = ["public.image"],
                    },
                ],
            });

            if (files.Count == 0 || files[0] is not { } file) return;

            await using var src = await file.OpenReadAsync();
            using var ms = new System.IO.MemoryStream();
            await src.CopyToAsync(ms);
            await vm.ApplyPickedAvatarAsync(ms.ToArray());
        }
        catch (Exception ex)
        {
            vm.AvatarStatusText = $"读取头像图片失败：{ex.Message}";
        }
    }

    private async void OnLogoutCloudAccountClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (TopLevel.GetTopLevel(this) is Window w &&
                !await MessageBox.ConfirmAsync(w, "退出云账号",
                    "将吊销本机云账号令牌并停止云同步，本机已保存的待办、课表和学习平台登录态不会丢失。确定退出吗？"))
                return;
            await vm.LogoutCloudAccountCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            vm.CloudAccountStatusIsError = true;
            vm.CloudAccountStatusText = $"退出云账号失败：{ex.Message}";
        }
    }

    private void OnYktLoginClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenYktLogin();
    }

    private void OnOpenYktHomeClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenYuketangHome();
    }

    private void OnToggleYktShareClick(object? sender, RoutedEventArgs e)
    {
        Vm?.ToggleYktSharePanel();
    }

    private async void OnCopyYktSessionClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var shareText = vm.GetYktShareText();
            if (string.IsNullOrWhiteSpace(shareText))
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "当前尚未登录雨课堂，暂无可复制的会话。";
                return;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "当前环境无法访问剪贴板。";
                return;
            }

            await clipboard.SetTextAsync(shareText);
            vm.YktShareStatusIsError = false;
            vm.YktShareStatus = "已复制雨课堂会话到剪贴板（仅限本人跨设备共用，切勿发给他人）。";
            vm.ShowToast("已复制雨课堂会话");
        }
        catch (Exception ex)
        {
            vm.YktShareStatusIsError = true;
            vm.YktShareStatus = $"复制失败：{ex.Message}";
        }
    }

    private async void OnImportYktSessionFromClipboardClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "当前环境无法读取剪贴板，请直接粘贴到下方输入框后点「导入」。";
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                vm.YktShareStatusIsError = true;
                vm.YktShareStatus = "剪贴板为空，请先在另一台设备点击「复制当前会话」。";
                return;
            }

            if (await vm.ImportYktShareTextAsync(text))
                YktShareCookieInput.Text = string.Empty;
        }
        catch (Exception ex)
        {
            vm.YktShareStatusIsError = true;
            vm.YktShareStatus = $"读取剪贴板失败：{ex.Message}";
        }
    }

    private async void OnImportYktSessionInputClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var text = YktShareCookieInput.Text ?? string.Empty;
            if (await vm.ImportYktShareTextAsync(text))
                YktShareCookieInput.Text = string.Empty;
        }
        catch (Exception ex)
        {
            vm.YktShareStatusIsError = true;
            vm.YktShareStatus = $"导入失败：{ex.Message}";
        }
    }

    private async void OnYktLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (TopLevel.GetTopLevel(this) is Window w &&
                !await MessageBox.ConfirmAsync(w, "退出登录", "将清除本机保存的雨课堂登录态，需要重新扫码。确定吗？"))
                return;
            await vm.LogoutCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            // LogoutAsync 自身没有 try/catch，异常会从 async void 处理器逃逸。
            SidebarView.ReportHandlerFailure(vm, "退出登录", ex);
        }
    }

    private void OnChaoxingLoginClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenChaoxingLogin();
    }

    private async void OnChaoxingLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            // 与雨课堂退出登录一致：会清掉 WebView 里的登录态，属于需要确认的操作。
            if (TopLevel.GetTopLevel(this) is Window w &&
                !await MessageBox.ConfirmAsync(w, "退出学习通", "将清除本机保存的学习通登录态，需要重新登录。确定吗？"))
                return;
            await vm.LogoutChaoxingAsync();
        }
        catch (Exception ex)
        {
            // 处理器是 async void：异常一旦逃逸就会终止进程，这里必须兜住。
            vm.SyncStatus = $"退出学习通失败：{ex.Message}";
        }
    }

    private void OnPigaiLoginClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenPigaiLogin();
    }

    private async void OnPigaiLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            // 与另两个账号一致：会清掉 WebView 里的登录态，属于需要确认的操作。
            if (TopLevel.GetTopLevel(this) is Window w &&
                !await MessageBox.ConfirmAsync(w, "退出批改网", "将清除本机保存的批改网登录态，需要重新登录。确定吗？"))
                return;
            await vm.LogoutPigaiAsync();
        }
        catch (Exception ex)
        {
            vm.SyncStatus = $"退出批改网失败：{ex.Message}";
        }
    }

    private async void OnCopyCloudSyncPairingClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var (uri, message, isError) = await vm.CreateCloudPairingLinkAsync();
            if (string.IsNullOrWhiteSpace(uri))
            {
                vm.CloudSyncStatusText = message;
                vm.CloudAccountStatusIsError = isError;
                vm.CloudAccountStatusText = message;
                return;
            }
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                vm.CloudSyncStatusText = "当前环境无法访问剪贴板。";
                return;
            }
            await clipboard.SetTextAsync(uri);
            vm.CloudSyncStatusText = message;
            vm.CloudAccountStatusIsError = false;
            vm.CloudAccountStatusText = message;
            vm.ShowToast("已复制一次性新设备配对链接");
        }
        catch (Exception ex)
        {
            vm.CloudSyncStatusText = $"复制失败：{ex.Message}";
            vm.CloudAccountStatusIsError = true;
            vm.CloudAccountStatusText = $"复制配对链接失败：{ex.Message}";
        }
    }

    private async void OnImportCloudSyncPairingClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                vm.CloudSyncStatusText = "当前环境无法读取剪贴板，请直接粘贴配对链接到输入框。";
                return;
            }
            var text = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                vm.CloudSyncStatusText = "剪贴板为空，请先在另一台设备点击「复制配对码」。";
                vm.CloudAccountStatusIsError = true;
                vm.CloudAccountStatusText = vm.CloudSyncStatusText;
                return;
            }
            var resultMsg = await vm.ImportCloudAccountPairingAsync(text);
            vm.CloudSyncStatusText = resultMsg;
        }
        catch (Exception ex)
        {
            vm.CloudSyncStatusText = $"导入配对链接失败：{ex.Message}";
            vm.CloudAccountStatusIsError = true;
            vm.CloudAccountStatusText = vm.CloudSyncStatusText;
        }
    }
}
