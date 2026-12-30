using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>待办详情（宽屏右列与窄屏二级页共用）的交互。</summary>
public partial class TodoDetailView : UserControl
{
    public static readonly Avalonia.StyledProperty<bool> CompactModeProperty =
        Avalonia.AvaloniaProperty.Register<TodoDetailView, bool>(nameof(CompactMode));

    public static readonly Avalonia.StyledProperty<bool> ShowDesktopChromeProperty =
        Avalonia.AvaloniaProperty.Register<TodoDetailView, bool>(nameof(ShowDesktopChrome), defaultValue: !OperatingSystem.IsAndroid());

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    public bool ShowDesktopChrome
    {
        get => GetValue(ShowDesktopChromeProperty);
        private set => SetValue(ShowDesktopChromeProperty, value);
    }

    /// <summary>移动端（非桌面 Window 宿主）点击「编辑」自建待办时触发，由 MobileShellView 弹出全屏编辑器。</summary>
    public event EventHandler<Models.TodoItem>? EditManualRequested;

    public TodoDetailView()
    {
        InitializeComponent();
        ApplyCompactMode();
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty) ApplyCompactMode();
    }

    private void ApplyCompactMode()
    {
        var showDesktopChrome = !OperatingSystem.IsAndroid() && !CompactMode;
        ShowDesktopChrome = showDesktopChrome;
        var showNativeAppBtn = MainViewModel.PlatformServices?.SupportsNativePlatformApps == true;
        CourseDetailDesktopHeader.IsVisible = showDesktopChrome;
        TodoDetailDesktopHeader.IsVisible = showDesktopChrome;
        ExternalOpenButton.IsVisible = showDesktopChrome;
        ExternalCourseOpenButton.IsVisible = showDesktopChrome;
        CloseTodoDetailButton.IsVisible = showDesktopChrome;
        CloseCourseDetailButton.IsVisible = showDesktopChrome;
        OpenNativeAppButton.IsVisible = showNativeAppBtn;
        OpenChaoxingAppButton.IsVisible = showNativeAppBtn;
        // 移动端同时出现「直跳 App」和「网页查看」时，把网页按钮降为次级 M3 Tonal 胶囊，主次分明。
        OpenSourceWebButton.Classes.Set("primary", !showNativeAppBtn);
        OpenSourceWebButton.Classes.Set("m3-tonal-btn", showNativeAppBtn);
    }

    private void OnCloseDetailClick(object? sender, RoutedEventArgs e) => Vm?.CloseDetail();

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnCheckboxClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        if (sender is Avalonia.Controls.Primitives.ToggleButton cb && cb.DataContext is TodoItemViewModel item)
        {
            e.Handled = true;
            _ = vm.ToggleDoneAsync(item);
            cb.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, item.IsCheckedForDisplay);
        }
    }

    private async void OnToggleStarClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var item = (sender as Control)?.DataContext as TodoItemViewModel ?? vm.SelectedItem;
            if (item is not null) await vm.ToggleStarAsync(item);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "星标", ex);
        }
    }

    private async void OnToggleMyDayClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var item = (sender as Control)?.DataContext as TodoItemViewModel ?? vm.SelectedItem;
            if (item is not null) await vm.ToggleMyDayAsync(item);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "加入我的一天", ex);
        }
    }

    private async void OnEditManualClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (vm.SelectedItem is not { IsManual: true } item) return;
            if (TopLevel.GetTopLevel(this) is Window owner)
            {
                var draft = await TodoEditorWindow.ShowAsync(owner, item.Model);
                if (draft is null) return;
                await vm.UpdateManualTodoAsync(item.Model, draft);
            }
            else
            {
                EditManualRequested?.Invoke(this, item.Model);
            }
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "编辑待办", ex);
        }
    }

    private async void OnDeleteManualClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (vm.SelectedItem is not { IsManual: true } item) return;

            if (!await SettingsViewActions.ConfirmAsync(this, "删除待办",
                    $"确定删除「{item.Title}」吗？此操作不可撤销。", confirmLabel: "删除"))
                return;

            var model = item.Model;
            vm.SelectedItem = null;
            await vm.DeleteManualTodoAsync(model);
            vm.ShowToast("已删除待办");
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "删除待办", ex);
        }
    }

    private void OnOpenExamInfoClick(object? sender, RoutedEventArgs e)
    {
        Vm?.OpenExamInfoFromTodoDetail();
    }

    private async void OnRetryAnnouncementDetailClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { SelectedItem: { } item } vm) return;
        try
        {
            await vm.EnsureAnnouncementDetailLoadedAsync(item, forceRefresh: true);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "加载公告详情", ex);
        }
    }

    private async void OnOpenAttachmentClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { SelectedItem: { } item } vm) return;
        if ((sender as Control)?.DataContext is not Models.TodoAttachment attachment) return;
        try
        {
            await vm.DownloadAndOpenAttachmentAsync(item, attachment, openFolderOnly: false);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "打开附件", ex);
        }
    }

    private async void OnRevealAttachmentFolderClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { SelectedItem: { } item } vm) return;
        if ((sender as Control)?.DataContext is not Models.TodoAttachment attachment) return;
        try
        {
            await vm.DownloadAndOpenAttachmentAsync(item, attachment, openFolderOnly: true);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "打开附件目录", ex);
        }
    }

    private void OnOpenInNativeAppClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var item = (sender as Control)?.DataContext as TodoItemViewModel ?? vm.SelectedItem;
        if (item is not null) vm.OpenInNativePlatformApp(item);
    }

    private void OnOpenSourceClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var item = (sender as Control)?.DataContext as TodoItemViewModel ?? vm.SelectedItem;
        if (item is not null) vm.OpenSource(item);
    }

    private void OnOpenSourceExternalClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var item = (sender as Control)?.DataContext as TodoItemViewModel ?? vm.SelectedItem;
        if (item is not null) vm.OpenSourceExternal(item);
    }

    private void OnOpenChaoxingCourseMaterialsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var course = (sender as Control)?.DataContext as ChaoxingCourseViewModel
                     ?? vm.List.SelectedCourse;
        vm.OpenChaoxingCourseMaterials(course);
    }

    private void OnOpenChaoxingAppClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var course = (sender as Control)?.DataContext as ChaoxingCourseViewModel
                     ?? vm.List.SelectedCourse;
        if (course is not null) vm.OpenChaoxingCourseInApp(course);
    }

    private void OnOpenChaoxingCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var course = (sender as Control)?.DataContext as ChaoxingCourseViewModel
                     ?? vm.List.SelectedCourse;
        if (course is not null) vm.OpenChaoxingCourse(course);
    }

    private void OnOpenChaoxingCourseExternalClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var course = (sender as Control)?.DataContext as ChaoxingCourseViewModel
                     ?? vm.List.SelectedCourse;
        if (course is not null) vm.OpenChaoxingCourseExternal(course);
    }
}
