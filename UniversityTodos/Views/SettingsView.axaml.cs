using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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

        ProfileFieldsGrid.ColumnDefinitions = new ColumnDefinitions(wide ? "*,*" : "*");
        Grid.SetRow(ProfileSubtitleField, wide ? 0 : 1);
        Grid.SetColumn(ProfileSubtitleField, wide ? 1 : 0);
        Grid.SetRow(ProfileAvatarField, wide ? 1 : 2);
        Grid.SetColumn(ProfileAvatarField, 0);
        Grid.SetColumnSpan(ProfileAvatarField, wide ? 2 : 1);

        SetTwoFieldGrid(CxCredGrid, CxPasswordField, wide);
        SetTwoFieldGrid(PgCredGrid, PgPasswordField, wide);
        SetTwoFieldGrid(WaterCredGrid, WaterPasswordField, wide);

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
            _attachedVm = null;
        }
        if (Vm is { } vm)
        {
            vm.ConfirmUpdateRequested = ConfirmUpdateAsync;
            vm.ScrollToUtilitySettingsRequested += OnScrollToUtilitySettingsRequested;
            _attachedVm = vm;
        }
    }

    private void OnScrollToUtilitySettingsRequested()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => UtilitySettingsCard?.BringIntoView(),
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>弹确认框问用户是否现在更新。</summary>
    private async Task<bool> ConfirmUpdateAsync(string title, string message)
    {
        // 没有可用的窗口时**返回 false**（不同意）——更新属于「不该在没人确认时擅自发生」的操作。
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        try
        {
            return await MessageBox.ConfirmAsync(owner, title, message);
        }
        catch (Exception)
        {
            // 弹窗失败不能让更新流程把异常抛到界面外，按「不同意」处理。
            return false;
        }
    }

    private MainViewModel? Vm => DataContext as MainViewModel;
    private bool _trackingTabSwipe;
    private Avalonia.Point _tabSwipeStart;

    private void OnTabSwipePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CompactMode || !e.Pointer.IsPrimary) return;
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
                    },
                ],
            });

            if (files.Count == 0 || files[0] is not { } file) return;

            // 复制到应用数据目录再设置：Android 的 SAF 返回 content://（没有本地路径，
            // TryGetLocalPath 为 null）；桌面端同理受益——源文件被移动/删除后壁纸仍在。
            var ext = System.IO.Path.GetExtension(file.Name);
            if (string.IsNullOrEmpty(ext)) ext = ".png";
            var dest = System.IO.Path.Combine(AppPaths.DataDirectory, "wallpaper" + ext);
            await using (var src = await file.OpenReadAsync())
            await using (var dst = System.IO.File.Create(dest))
            {
                await src.CopyToAsync(dst);
            }
            vm.SetWallpaper(dest);
        }
        catch (Exception ex)
        {
            vm.SyncStatus = $"壁纸读取失败：{ex.Message}";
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

    // ---------------- 节次时间表编辑器 ----------------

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

    private void OnSaveProfileClick(object? sender, RoutedEventArgs e)
    {
        Vm?.SaveProfile();
    }

    private void OnYktLoginClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenYktLogin();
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
}
