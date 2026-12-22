using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>侧边栏（宽屏 Mica 导航与窄屏抽屉共用）的交互。</summary>
public partial class SidebarView : UserControl
{
    public SidebarView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void OnNavTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is not Border { DataContext: NavItem nav }) return;

        vm.SelectedNav = nav;
        vm.OnNavChanged();
        vm.DrawerOpen = false;
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not { } vm) return;
        try
        {
            await vm.RefreshCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            ReportHandlerFailure(vm, "同步", ex);
        }
    }

    private void OnOpenYktHomeTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>() is not null)
            return;
        if (Vm is not { } vm) return;
        vm.OpenYuketangHome();
        vm.DrawerOpen = false;
    }

    private void OnToggleQuickLinksClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Vm?.ToggleQuickLinks();
    }

    private void OnOpenYktHomeMenuClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.OpenYuketangHome();
        vm.DrawerOpen = false;
    }

    private void OnOpenYktPptMenuClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.OpenYktPpt();
        vm.DrawerOpen = false;
    }

    private void OnOpenChaoxingHomeTapped(object? sender, TappedEventArgs e) => OpenQuickLink(vm => vm.OpenChaoxingHome());
    private void OnOpenChaoxingHomeMenuClick(object? sender, RoutedEventArgs e) => OpenQuickLink(vm => vm.OpenChaoxingHome());

    private void OnOpenPigaiHomeTapped(object? sender, TappedEventArgs e) => OpenQuickLink(vm => vm.OpenPigaiHome());
    private void OnOpenPigaiHomeMenuClick(object? sender, RoutedEventArgs e) => OpenQuickLink(vm => vm.OpenPigaiHome());

    private void OnOpenJwPortalTapped(object? sender, TappedEventArgs e) => OpenQuickLink(vm => vm.OpenJwPortal());
    private void OnOpenJwPortalMenuClick(object? sender, RoutedEventArgs e) => OpenQuickLink(vm => vm.OpenJwPortal());

    private void OnOpenSchoolOaTapped(object? sender, TappedEventArgs e) => OpenQuickLink(vm => vm.OpenSchoolOa());
    private void OnOpenSchoolOaMenuClick(object? sender, RoutedEventArgs e) => OpenQuickLink(vm => vm.OpenSchoolOa());

    private void OpenQuickLink(Action<MainViewModel> open)
    {
        if (Vm is not { } vm) return;
        open(vm);
        vm.DrawerOpen = false;
    }

    private void OnSettingsTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.ToggleSettings();
        vm.DrawerOpen = false;
    }

    private void OnProfileTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual v && v.FindAncestorOfType<Button>() is not null)
            return;
        if (Vm is not { } vm) return;
        vm.OpenAccountSettings();
        vm.DrawerOpen = false;
    }

    /// <summary>
    /// 处理器是 async void：异常一旦逃逸到 UI 线程就会终止进程
    /// （本应用没有全局 UI 异常处理器，只有 AppDomain 级的日志），
    /// 所以每个 async void 处理器都必须自己兜住并给出可见反馈。
    /// </summary>
    internal static void ReportHandlerFailure(MainViewModel vm, string action, Exception ex)
        => vm.SyncStatus = $"{action}失败：{ex.Message}";
}
