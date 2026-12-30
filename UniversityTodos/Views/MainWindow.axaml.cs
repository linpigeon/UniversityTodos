using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 应用主窗口。启动即进主界面（雨课堂登录已迁入设置页）。
/// <para>
/// 点「关闭」的行为由设置决定（设置页可改）：默认最小化到系统托盘继续运行
/// （<see cref="Hide"/> 后窗口从任务栏消失，只剩托盘图标），也可选直接退出程序。
/// </para>
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>主界面尺寸，与 MainWindow.axaml 中的声明保持一致。</summary>
    private const double MainWidth = 1180;
    private const double MainHeight = 760;
    private const double MainMinWidth = 840;
    private const double MainMinHeight = 520;

    /// <summary>隐藏到托盘前记录窗口状态，恢复时保持最大化而不会被强制缩小。</summary>
    private WindowState _stateBeforeHide = WindowState.Normal;

    /// <summary>托盘菜单「退出」等路径要求真正关闭时置位，跳过关闭行为拦截。</summary>
    private bool _allowRealClose;

    private MainViewModel? _vm;

    /// <summary>桌面小组件窗口。按需创建（用户从不开启就不必付出初始化成本）。</summary>
    private WidgetWindow? _widget;

    /// <summary>应用内浏览器窗口集合（支持多开独立窗口，共享同一 WebView2 会话目录与 Cookie）。</summary>
    private readonly List<InAppWebWindow> _inAppWebWindows = [];

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Activated += OnWindowActivated;
        Closing += OnWindowClosing;
        KeyDown += OnWindowKeyDown;
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        Attach(DataContext as MainViewModel);
    }

    private async void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_vm is not { } vm || !vm.SmartParseAutoDetectClipboard) return;
        try
        {
            var clipboard = Clipboard;
            if (clipboard is null) return;
            var text = await clipboard.TryGetTextAsync();
            vm.TryInspectClipboardText(text);
        }
        catch
        {
            // 其他程序短暂锁住 Windows 剪贴板时静默忽略
        }
    }

    /// <summary>打开群消息智能识别弹窗，自动带入当前剪贴板文本（供快捷键与托盘菜单调用）。</summary>
    public async void OpenSmartImportFromClipboard()
    {
        ShowFromTray();
        if (_vm is not { } vm) return;
        string? clipText = null;
        try
        {
            if (Clipboard is { } cb)
                clipText = await cb.TryGetTextAsync();
        }
        catch
        {
        }

        try
        {
            var entries = await SmartImportWindow.ShowAsync(this, vm, clipText);
            if (entries is { Count: > 0 })
                await vm.ImportSmartParsedEntriesAsync(entries);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "群消息智能识别", ex);
        }
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        ClampToWorkingArea();
    }

    /// <summary>
    /// 在低分辨率或高 DPI 缩放屏幕上自动夹紧初始宽高与位置，
    /// 保证顶部标题栏始终落在屏幕工作区内、绝不被顶出屏幕外导致点不到。
    /// </summary>
    private void ClampToWorkingArea()
    {
        if (WindowState == WindowState.Maximized) return;

        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;

        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var work = screen.WorkingArea;
        var maxW = Math.Max(480, work.Width / scaling - 16);
        var maxH = Math.Max(360, work.Height / scaling - 16);

        if (MinWidth > maxW) MinWidth = maxW;
        if (MinHeight > maxH) MinHeight = maxH;
        if (Width > maxW) Width = maxW;
        if (Height > maxH) Height = maxH;

        var winPxW = (int)Math.Round(Width * scaling);
        var winPxH = (int)Math.Round(Height * scaling);
        var clampedX = Math.Clamp(Position.X, work.X, Math.Max(work.X, work.Right - winPxW));
        var clampedY = Math.Clamp(Position.Y, work.Y, Math.Max(work.Y, work.Bottom - winPxH));
        if (clampedX != Position.X || clampedY != Position.Y)
            Position = new Avalonia.PixelPoint(clampedX, clampedY);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            DesktopShell.FocusSearchBox();
            e.Handled = true;
        }
        else if (e.Key == Key.V
                 && e.KeyModifiers.HasFlag(KeyModifiers.Control)
                 && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            OpenSmartImportFromClipboard();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _vm?.OnboardingOpen == true)
        {
            _vm.CloseOnboarding();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _vm?.HasDetailSelection == true)
        {
            _vm.CloseDetail();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _vm?.IsSearching == true)
        {
            _vm.ClearSearch();
            e.Handled = true;
        }
    }

    /// <summary>真正退出程序（托盘「退出」、关闭行为「直接退出」用）：结束进程。</summary>
    public void QuitForReal()
    {
        _allowRealClose = true;
        PrepareForShutdown();
        // 只 Close() 本窗口不够：小组件窗口还开着时进程不会退出（托盘图标也还在），
        // 之后点托盘 Show() 一个已关闭的窗口会直接崩。Shutdown 会以 ApplicationShutdown
        // 原因关闭所有窗口（小组件的 Closing 拦截对 ApplicationShutdown 放行）。
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Close();
    }

    /// <summary>从托盘恢复窗口（保持最大化状态，仅在最小化时还原）。</summary>
    public void ShowFromTray()
    {
        var wasVisible = IsVisible;
        if (!wasVisible)
            Show();

        if (WindowState == WindowState.Minimized)
        {
            WindowState = _stateBeforeHide == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
        }
        else if (!wasVisible && _stateBeforeHide == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }

        Activate();
        _vm?.SetClockPaused(false);
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowRealClose) return;

        // 关闭行为由设置决定：最小化到托盘（默认）或直接退出。
        e.Cancel = true;
        if (AppSettings.Current.CloseBehaviorIndex == 1)
        {
            QuitForReal();
        }
        else
        {
            if (WindowState != WindowState.Minimized)
                _stateBeforeHide = WindowState;
            Hide();
            _vm?.SetClockPaused(true);
        }
    }

    private void Attach(MainViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.Synced -= OnSynced;
            _vm.WidgetVisibilityRequested -= OnWidgetVisibilityRequested;
            _vm.InAppWebRequested -= OnInAppWebRequested;
        }

        _vm = vm;
        if (_vm is null) return;

        _vm.Synced += OnSynced;
        _vm.WidgetVisibilityRequested += OnWidgetVisibilityRequested;
        _vm.InAppWebRequested += OnInAppWebRequested;

        SyncWidgetWithSetting();
    }

    private void OnInAppWebRequested(string url, string? title)
    {
        if (_vm is null) return;
        var win = new InAppWebWindow(_vm);

        // 已打开其他应用内浏览器窗口时轻微错位展开，避免新窗口完全叠在旧窗口正上方让人误以为没打开。
        var existingCount = _inAppWebWindows.Count;
        if (existingCount > 0 && _inAppWebWindows[^1] is { IsVisible: true } lastWin)
        {
            var offset = ((existingCount - 1) % 6 + 1) * 28;
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Position = new Avalonia.PixelPoint(
                lastWin.Position.X + offset,
                lastWin.Position.Y + offset);
        }

        _inAppWebWindows.Add(win);
        win.Closed += (_, _) => _inAppWebWindows.Remove(win);
        win.Open(url, title);
    }

    /// <summary>同步完成后刷新小组件内容（数据复用主界面缓存，不额外请求）。</summary>
    private void OnSynced(object? sender, EventArgs e) => _widget?.RefreshFromMain();
    private void OnWidgetVisibilityRequested(object? sender, EventArgs e) => SyncWidgetWithSetting();

    /// <summary>
    /// 让小组件的显示状态与设置一致。按需创建，避免用户从不使用也付出初始化成本。
    /// </summary>
    private void SyncWidgetWithSetting()
    {
        if (_vm is null) return;

        if (!_vm.WidgetEnabled)
        {
            _widget?.HideWidget();
            return;
        }

        if (_widget is null)
        {
            _widget = new WidgetWindow(_vm);
            // 点小组件里的「打开主界面」→ 还原主窗口。
            _widget.OpenMainRequested += (_, _) => ShowFromTray();
        }

        _widget.RefreshFromMain();
        _widget.ShowWidget();
    }

    /// <summary>窗口真正退出前收尾（保存小组件位置、停止教务保活并关闭所有已多开的应用内浏览器窗口）。</summary>
    public void PrepareForShutdown()
    {
        _vm?.JwKeepAlive.Stop();
        _vm?.PortalKeepAlive.Stop();
        _widget?.PersistPositionForShutdown();
        foreach (var win in _inAppWebWindows.ToArray())
        {
            try { win.Close(); }
            catch { }
        }
        _inAppWebWindows.Clear();
    }
}
