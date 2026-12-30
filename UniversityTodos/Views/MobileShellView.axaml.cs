using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// Android 外壳（抽屉式移动布局）的交互。
/// <para>
/// 位于共享项目（而非 Android 头）：界面遮挡审计 <c>--androidcheck</c> 在桌面头
/// 离屏渲染手机尺寸，必须编译**同一个**外壳才能验到真实的层叠与返回栏。
/// 唯一平台专属的那句（铺答题页 cookie）已抽成
/// <see cref="Services.IPlatformServices.PrepareExamWebSession"/>。
/// </para>
/// </summary>
public partial class MobileShellView : UserControl
{
    public MobileShellView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => HookVm(DataContext as MainViewModel);
        MobileTodoList.AddTodoRequested += (_, _) => OpenManualEditor();
        MobileTodoList.AddTodoForDateRequested += (_, dueAt) => OpenManualEditor(existing: null, defaultDueAt: dueAt);
        MobileTodoList.SmartImportRequested += (_, text) => OpenSmartImportOverlay(text);
        MobileTodoList.AddHandler(PointerPressedEvent, OnTodoPointerPressed, RoutingStrategies.Tunnel);
        MobileTodoList.AddHandler(PointerReleasedEvent, OnTodoPointerReleased, RoutingStrategies.Tunnel);
        DrawerPanel.AddHandler(PointerPressedEvent, OnDrawerPointerPressed, RoutingStrategies.Tunnel);
        DrawerPanel.AddHandler(PointerReleasedEvent, OnDrawerPointerReleased, RoutingStrategies.Tunnel);
    }

    private NativeWebView? _examWebView;
    private TimetableView? _timetableView;
    private ElectricityView? _electricityView;
    private MobileSettingsView? _settingsView;
    private ExamInfoView? _examInfoView;
    private YktPptView? _yktPptView;
    private JwImportView? _jwImportView;
    private TodoDetailView? _detailView;
    private SidebarView? _sidebarView;
    private bool _examWebReady;
    private bool _trackingDrawerGesture;
    private Avalonia.Point _drawerGestureStart;
    private bool _trackingDrawerCloseGesture;
    private Avalonia.Point _drawerCloseStart;
    private int _loginDestroyGeneration;
    private int _gcRequestGeneration;
    private int _drawerAnimGeneration;
    private bool _closingManualEditor;

    /// <summary>当前挂上的 PropertyChanged 处理器；退订必须用同一个委托实例。</summary>
    private System.ComponentModel.PropertyChangedEventHandler? _vmHandler;
    private EventHandler<string>? _launchTargetHandler;

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>
    /// 订阅主界面的属性变化。
    /// <para>
    /// 必须能在视图销毁时退订，且不能重复订阅：<c>MainViewModel</c> 是应用级单例，
    /// 而 <c>IActivityApplicationLifetime.MainViewFactory</c> 每次 Activity 重建/旋转
    /// 都会 new 一个新的 MobileShellView。原先用匿名 lambda 订阅且从不退订，
    /// 于是每个已销毁的外壳（连同整棵可视树与 NativeWebView）都被永久持有，
    /// 处理器还会累积——一次 ExamWebUrl 变化会在所有僵尸 WebView 上跑 NavigateExamWeb。
    /// </para>
    /// </summary>
    private void HookVm(MainViewModel? vm)
    {
        UnhookVm();
        if (vm is null) return;

        _vmHandler = (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ExamWebUrl))
            {
                NavigateExamWeb();
            }
            else if (e.PropertyName == nameof(MainViewModel.LoginPageOpen))
            {
                UpdateLoginPage();
            }
            else if (e.PropertyName == nameof(MainViewModel.DrawerOpen))
            {
                UpdateDrawerContent();
                AnimateDrawer(vm.DrawerOpen, instant: false);
            }
            else if (e.PropertyName == nameof(MainViewModel.ShowTodoPane))
            {
                if (vm.ShowTodoPane && IsLoaded)
                    ViewMotionHelper.PlayEntrance(MobileTodoList, offsetX: 0, offsetY: 10, durationMs: 185);
            }
            else if (e.PropertyName == nameof(MainViewModel.TimetableOpen))
            {
                UpdateTimetablePage(animate: true);
                SyncMobileNav();
            }
            else if (e.PropertyName == nameof(MainViewModel.ElectricityOpen))
            {
                UpdateElectricityPage(animate: true);
                SyncMobileNav();
            }
            else if (e.PropertyName == nameof(MainViewModel.SettingsOpen))
            {
                UpdateSettingsPage(animate: true);
                SyncMobileNav();
            }
            else if (e.PropertyName == nameof(MainViewModel.ExamInfoOpen))
            {
                UpdateExamInfoPage(animate: true);
            }
            else if (e.PropertyName == nameof(MainViewModel.YktPptOpen))
            {
                UpdateYktPptPage(animate: true);
            }
            else if (e.PropertyName == nameof(MainViewModel.JwImportOpen))
            {
                UpdateJwImportPage(animate: true);
            }
            else if (e.PropertyName is nameof(MainViewModel.SelectedItem)
                     or nameof(MainViewModel.HasDetailSelection)
                     or nameof(MainViewModel.ShowMobileDetailOverlay))
            {
                UpdateDetailPage(animate: e.PropertyName == nameof(MainViewModel.ShowMobileDetailOverlay));
            }
            else if (e.PropertyName is nameof(MainViewModel.SelectedNav)
                     or nameof(MainViewModel.EnableJwAcademic)
                     or nameof(MainViewModel.ShowUtilityNav))
            {
                // 底部导航的选中态与动态列宽只跟随这几个属性，没有额外的导航状态。
                SyncMobileNav();
            }
        };
        _hookedVm = vm;
        vm.PropertyChanged += _vmHandler;
        SyncMobileNav();
        UpdateTimetablePage();
        UpdateElectricityPage();
        UpdateSettingsPage();
        UpdateExamInfoPage();
        UpdateYktPptPage();
        UpdateJwImportPage();
        UpdateDetailPage();
        UpdateDrawerContent();
        AnimateDrawer(vm.DrawerOpen, instant: true);
        UpdateLoginPage();
        if (vm.ExamWebUrl is not null) NavigateExamWeb();
        HookLaunchTarget();
        ConsumePendingLaunchTarget();
    }

    private MainViewModel? _hookedVm;

    private void UnhookVm()
    {
        ++_drawerAnimGeneration;
        UnhookLaunchTarget();
        if (_vmHandler is null) return;
        if (_hookedVm is not null)
        {
            _hookedVm.PropertyChanged -= _vmHandler;
            _hookedVm = null;
        }
        else if (DataContext is MainViewModel vm)
        {
            vm.PropertyChanged -= _vmHandler;
        }
        _vmHandler = null;
    }

    private EventHandler<string>? _smartImportHandler;

    private void HookLaunchTarget()
    {
        UnhookLaunchTarget();
        _launchTargetHandler = (_, target) => HandleLaunchTarget(target);
        MainViewModel.MobileLaunchTargetRequested += _launchTargetHandler;
        _smartImportHandler = (_, text) => HandleSmartImportText(text);
        MainViewModel.SmartImportRequested += _smartImportHandler;
    }

    private void UnhookLaunchTarget()
    {
        if (_launchTargetHandler is not null)
        {
            MainViewModel.MobileLaunchTargetRequested -= _launchTargetHandler;
            _launchTargetHandler = null;
        }
        if (_smartImportHandler is not null)
        {
            MainViewModel.SmartImportRequested -= _smartImportHandler;
            _smartImportHandler = null;
        }
    }

    private void ConsumePendingLaunchTarget()
    {
        if (MainViewModel.ConsumePendingMobileLaunchTarget() is { } target)
            HandleLaunchTarget(target);
        if (MainViewModel.ConsumePendingSmartImportText() is { } text)
            HandleSmartImportText(text);
    }

    private void HandleSmartImportText(string rawText)
    {
        if (Vm is not { } vm) return;
        _ = MainViewModel.ConsumePendingSmartImportText();

        CloseManualEditor();
        if (vm.OnboardingOpen) vm.CloseOnboarding();
        if (vm.LoginPageOpen is not null) vm.CloseLoginPage();
        if (vm.ExamWebUrl is not null) vm.CloseExamWeb();
        vm.DrawerOpen = false;
        if (vm.SettingsOpen) vm.SettingsOpen = false;
        if (vm.ExamInfoOpen) vm.CloseExamInfo();
        if (vm.YktPptOpen) vm.CloseYktPpt();
        if (vm.JwImportOpen) vm.CloseJwImport();
        if (vm.ElectricityOpen) vm.CloseElectricityCommand.Execute(null);
        if (vm.TimetableOpen) vm.TimetableOpen = false;

        OpenSmartImportOverlay(rawText);
    }

    private void HandleLaunchTarget(string target)
    {
        if (Vm is not { } vm) return;

        // 先消费掉可能残留的挂起标记，避免附加可视树时二次触发。
        _ = MainViewModel.ConsumePendingMobileLaunchTarget();

        CloseManualEditor();
        if (vm.OnboardingOpen) vm.CloseOnboarding();
        if (vm.LoginPageOpen is not null) vm.CloseLoginPage();
        if (vm.ExamWebUrl is not null) vm.CloseExamWeb();
        vm.DrawerOpen = false;
        vm.SelectedItem = null;
        vm.List.ClearCourseSelection();
        if (vm.SettingsOpen) vm.SettingsOpen = false;
        if (vm.ExamInfoOpen) vm.CloseExamInfo();
        if (vm.YktPptOpen) vm.CloseYktPpt();
        if (vm.JwImportOpen) vm.CloseJwImport();
        if (vm.ElectricityOpen) vm.CloseElectricityCommand.Execute(null);

        if (target == "timetable")
        {
            var nav = vm.NavItems.FirstOrDefault(n => n.Key == "timetable");
            if (nav is not null)
            {
                vm.SelectedNav = nav;
                vm.OnNavChanged();
            }
            else
            {
                vm.OpenTimetable();
            }
        }
        else
        {
            if (vm.TimetableOpen) vm.CloseTimetable();
            var nav = vm.NavItems.FirstOrDefault(n => n.Key == "myday")
                      ?? vm.NavItems.FirstOrDefault();
            if (nav is not null)
            {
                vm.SelectedNav = nav;
                vm.OnNavChanged();
            }
            if (target == "quick_add")
                OpenManualEditor();
        }

        SyncMobileNav();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        UnhookVm();
        UnhookBackRequested();
        UnhookSystemInsets();
        UnhookTrimMemory();
        CancelDrawerPrewarm();
        CloseExamWebView();
        TimetableContentHost.Content = null;
        _timetableView = null;
        ElectricityContentHost.Content = null;
        _electricityView = null;
        SettingsContentHost.Content = null;
        _settingsView = null;
        ExamInfoContentHost.Content = null;
        _examInfoView = null;
        YktPptContentHost.Content = null;
        _yktPptView = null;
        JwImportContentHost.Content = null;
        _jwImportView = null;
        DetailContentHost.Content = null;
        _detailView = null;
        DrawerContentHost.Content = null;
        _sidebarView = null;
        LoginContentHost.Content = null;
    }

    private Avalonia.Controls.TopLevel? _hookedTopLevel;
    private static readonly object InsetsGate = new();
    private static Thickness _platformSafeAreaPadding;
    private static double _platformImeExtraBottom;
    private static event Action? PlatformInsetsChanged;

    /// <summary>
    /// 由 Android MainActivity 的原生 WindowInsetsListener 调用：
    /// 传入已按 DisplayMetrics.Density 换算为准确 DIP 的系统栏/挖孔安全区与软键盘额外底距，
    /// 绕开 Avalonia 12 AndroidInsetsManager 的旧版 Translucent 灰条与像素单位换算偏差。
    /// </summary>
    public static void UpdatePlatformSystemInsets(Thickness safeAreaDip, double imeExtraBottomDip)
    {
        lock (InsetsGate)
        {
            if (_platformSafeAreaPadding == safeAreaDip
                && Math.Abs(_platformImeExtraBottom - imeExtraBottomDip) < 0.5)
                return;
            _platformSafeAreaPadding = safeAreaDip;
            _platformImeExtraBottom = imeExtraBottomDip;
        }
        Dispatcher.UIThread.Post(() => PlatformInsetsChanged?.Invoke());
    }

    private Action? _insetsChangedHandler;
    private Action<bool>? _trimMemoryHandler;
    private System.Threading.CancellationTokenSource? _drawerPrewarmCts;
    private static event Action<bool>? PlatformTrimMemoryRequested;

    /// <summary>由 AndroidApp.OnTrimMemory 调用：退后台或低内存时释放当前不可见的缓存子页，降低常驻 PSS。</summary>
    public static void NotifyPlatformTrimMemory(bool aggressive)
    {
        Dispatcher.UIThread.Post(() => PlatformTrimMemoryRequested?.Invoke(aggressive));
    }

    /// <summary>
    /// 接管系统返回键（<see cref="Avalonia.Controls.TopLevel.BackRequested"/>）：
    /// 由内到外关掉一层全屏覆盖，都关完了才让系统处理（退出应用）。
    /// <para>
    /// <b>为什么必须接管</b>：课表页是整页覆盖，会把抽屉（进设置的唯一入口）一起盖住。
    /// 不接管的话，用户在课表页按返回会直接退出应用——既回不到列表，也进不了设置。
    /// 桌面端有表头上的返回按钮，手机端返回键才是主要返回方式。
    /// </para>
    /// <para>
    /// 必须在 <c>AttachedToVisualTree</c> 里挂：构造函数执行时还没挂上可视树，
    /// <c>TopLevel.GetTopLevel(this)</c> 拿不到宿主窗口。
    /// </para>
    /// </summary>
    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // DataContext 可能在构造之后才由父级传下来；这里补一次同步，订阅仍只走 HookVm。
        SyncMobileNav();
        UnhookBackRequested();
        UnhookSystemInsets();
        if (Avalonia.Controls.TopLevel.GetTopLevel(this) is { } top)
        {
            _hookedTopLevel = top;
            top.BackRequested += OnBackRequested;
        }
        HookSystemInsets();
        HookTrimMemory();
        ScheduleDrawerPrewarm();
        ConsumePendingLaunchTarget();
    }

    private void ScheduleDrawerPrewarm()
    {
        if (App.DeferInitialLoad || _sidebarView is not null) return;
        CancelDrawerPrewarm();
        var cts = _drawerPrewarmCts = new System.Threading.CancellationTokenSource();
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(900, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (cts.IsCancellationRequested || _sidebarView is not null || Vm is null) return;
                    _sidebarView = new SidebarView();
                    DrawerContentHost.Content = _sidebarView;
                }, DispatcherPriority.Background);
            }
            catch (System.OperationCanceledException) { }
        });
    }

    private void CancelDrawerPrewarm()
    {
        var prev = System.Threading.Interlocked.Exchange(ref _drawerPrewarmCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
    }

    private void HookTrimMemory()
    {
        UnhookTrimMemory();
        _trimMemoryHandler = TrimHiddenSubpages;
        PlatformTrimMemoryRequested += _trimMemoryHandler;
    }

    private void UnhookTrimMemory()
    {
        if (_trimMemoryHandler is null) return;
        PlatformTrimMemoryRequested -= _trimMemoryHandler;
        _trimMemoryHandler = null;
    }

    private void TrimHiddenSubpages(bool aggressive)
    {
        var vm = Vm;
        if (vm is null) return;

        // 保留当前正在看的页面，释放不可见的重量级缓存子页视觉树以归还 Mono/Skia 内存。
        if (!vm.SettingsOpen && _settingsView is not null)
        {
            SettingsContentHost.Content = null;
            _settingsView = null;
        }
        if (!vm.ElectricityOpen && _electricityView is not null)
        {
            ElectricityContentHost.Content = null;
            _electricityView = null;
        }
        if (!vm.ExamInfoOpen && _examInfoView is not null)
        {
            ExamInfoContentHost.Content = null;
            _examInfoView = null;
        }
        if (!vm.YktPptOpen && _yktPptView is not null)
        {
            YktPptContentHost.Content = null;
            _yktPptView = null;
        }
        if (!vm.JwImportOpen && _jwImportView is not null)
        {
            JwImportContentHost.Content = null;
            _jwImportView = null;
        }
        if (!vm.HasDetailSelection && _detailView is not null)
        {
            DetailContentHost.Content = null;
            _detailView = null;
        }
        if (aggressive && !vm.TimetableOpen && _timetableView is not null)
        {
            TimetableContentHost.Content = null;
            _timetableView = null;
        }
    }

    private void HookSystemInsets()
    {
        _insetsChangedHandler = ApplySystemInsets;
        PlatformInsetsChanged += _insetsChangedHandler;
        ApplySystemInsets();
    }

    private void UnhookSystemInsets()
    {
        if (_insetsChangedHandler is not null)
        {
            PlatformInsetsChanged -= _insetsChangedHandler;
            _insetsChangedHandler = null;
        }
    }

    /// <summary>
    /// 按层精细分发全面屏安全区（顶部状态栏/挖孔区 + 底部小白条/三键导航栏 + 软键盘）：
    /// 页面底色与底部导航栏底色无缝延伸至屏幕边缘，而所有可交互内容与文字严格留在安全区内。
    /// </summary>
    private void ApplySystemInsets()
    {
        Thickness safe;
        double imeExtra;
        lock (InsetsGate)
        {
            safe = _platformSafeAreaPadding;
            imeExtra = _platformImeExtraBottom;
        }

        var left = Math.Max(0, safe.Left);
        var top = Math.Max(0, safe.Top);
        var right = Math.Max(0, safe.Right);
        var bottom = Math.Max(0, safe.Bottom);
        imeExtra = Math.Max(0, imeExtra);

        // 顶部内容区（底栏位于 Grid.Row=1 承接底部安全区；软键盘弹出时为含弹窗/输入框的页面补底避让）
        var topSurfacePad = new Thickness(left, top, right, 0);
        var tabImeBottom = imeExtra > 0 ? Math.Max(0, imeExtra - 68) : 0;
        var tabImePad = new Thickness(left, top, right, tabImeBottom);
        MobileTodoList.Padding = topSurfacePad;
        TimetableContentHost.Padding = tabImePad;
        ElectricityContentHost.Padding = tabImePad;
        ExamInfoContentHost.Padding = tabImePad;
        YktPptContentHost.Padding = topSurfacePad;
        SettingsContentHost.Padding = tabImePad;

        // 底部导航栏：背景延伸到底部小白条下方，图标与文字整体上移避让手势条
        MobileNavBar.Padding = new Thickness(left, 4, right, 4 + bottom);

        // 全屏覆盖层（Grid.RowSpan=2）：不透明底色铺满全面屏，内部内容区四边避让安全区与软键盘
        var overlayBottom = bottom + imeExtra;
        var fullSafePad = new Thickness(left, top, right, overlayBottom);
        JwImportContentHost.Padding = fullSafePad;
        DetailOverlayGrid.Margin = new Thickness(left, top, right, bottom);
        ExamWebGrid.Margin = fullSafePad;
        LoginOverlayGrid.Margin = fullSafePad;
        ManualEditorOverlay.Padding = fullSafePad;

        // 侧边抽屉：底色延伸到顶部状态栏与底部手势条，内部导航项避让左上/底安全区
        DrawerContentHost.Padding = new Thickness(left, top, 0, bottom);
        MobileToastHost.Margin = new Thickness(16 + left, 0, 16 + right, 80 + bottom + imeExtra);
    }

    private void UnhookBackRequested()
    {
        if (_hookedTopLevel is null) return;
        _hookedTopLevel.BackRequested -= OnBackRequested;
        _hookedTopLevel = null;
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        // 顺序与视觉叠放层次严格一致（后加的在上）：新手向导 → 编辑器 → 抽屉 → 登录页 → 答题页 → 教务导入 → 设置 → 详情 → 课表/考试/课件/电费。
        if (vm.OnboardingOpen) { vm.CloseOnboarding(); e.Handled = true; return; }
        if (ManualEditorOverlay.IsVisible) { CloseManualEditor(); e.Handled = true; return; }
        if (vm.DrawerOpen) { vm.DrawerOpen = false; e.Handled = true; return; }
        if (vm.LoginPageOpen is not null) { vm.CloseLoginPage(); e.Handled = true; return; }
        if (vm.ExamWebUrl is not null) { vm.CloseExamWeb(); e.Handled = true; return; }
        if (vm.JwImportOpen)
        {
            if (vm.AdaptFeedback.IsOpen) vm.AdaptFeedback.Close();
            else if (_jwImportView?.TryHandleAndroidBack() == true) { /* 由内嵌教务 WebView 消费返回 */ }
            else vm.CloseJwImport();
            e.Handled = true;
            return;
        }
        if (vm.SettingsOpen)
        {
            if (vm.SettingsMobileInSubpage) vm.CloseSettingsSubpage();
            else vm.SettingsOpen = false;
            e.Handled = true;
            return;
        }
        if (vm.HasDetailSelection)
        {
            vm.SelectedItem = null;
            vm.List.ClearCourseSelection();
            e.Handled = true;
            return;
        }
        if (vm.YktPptOpen) { vm.CloseYktPpt(); e.Handled = true; return; }
        if (vm.ExamInfoOpen)
        {
            if (_examInfoView?.CloseOverlaysIfOpen() == true) { e.Handled = true; return; }
            vm.CloseExamInfo();
            e.Handled = true;
            return;
        }
        if (vm.TimetableOpen)
        {
            if (_timetableView?.CloseOverlaysIfOpen() == true) { e.Handled = true; return; }
            if (vm.Timetable.HasSelection) vm.Timetable.SelectedBlock = null;
            else vm.CloseTimetable();
            e.Handled = true;
            return;
        }
        if (vm.ElectricityOpen) { vm.CloseElectricityCommand.Execute(null); e.Handled = true; return; }
        if (MobileTodoList.CollapseMobileSearchIfOpen()) { e.Handled = true; }
    }

    private void UpdateTimetablePage(bool animate = false)
    {
        if (Vm?.TimetableOpen != true) return;

        // 首次打开时懒创建并保持挂载，切换标签只走 IsVisible，避免每次切课表都整树卸载重建。
        _timetableView ??= new TimetableView { CompactMode = true };
        if (!ReferenceEquals(TimetableContentHost.Content, _timetableView))
            TimetableContentHost.Content = _timetableView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(TimetablePageContainer, offsetX: 0, offsetY: 12, durationMs: 190);
    }

    private void UpdateElectricityPage(bool animate = false)
    {
        if (Vm?.ElectricityOpen != true) return;

        _electricityView ??= new ElectricityView { CompactMode = true };
        if (!ReferenceEquals(ElectricityContentHost.Content, _electricityView))
            ElectricityContentHost.Content = _electricityView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(ElectricityPageContainer, offsetX: 0, offsetY: 12, durationMs: 190);
    }

    private void UpdateSettingsPage(bool animate = false)
    {
        if (Vm?.SettingsOpen != true)
        {
            // 离开设置标签页时释放已打开的重型二级子页（保留轻量的设置主页目录，兼顾切换速度与内存）。
            if (_settingsView is not null)
            {
                _settingsView.ReleaseSubpages();
                ScheduleIdleGc();
            }
            return;
        }
        _settingsView ??= new MobileSettingsView();
        if (!ReferenceEquals(SettingsContentHost.Content, _settingsView))
            SettingsContentHost.Content = _settingsView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(SettingsPageContainer, offsetX: 0, offsetY: 12, durationMs: 190);
    }

    private void UpdateExamInfoPage(bool animate = false)
    {
        if (Vm?.ExamInfoOpen != true)
        {
            if (_examInfoView is not null)
            {
                ExamInfoContentHost.Content = null;
                _examInfoView = null;
                ScheduleIdleGc();
            }
            return;
        }
        _examInfoView ??= new ExamInfoView();
        if (!ReferenceEquals(ExamInfoContentHost.Content, _examInfoView))
            ExamInfoContentHost.Content = _examInfoView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(ExamInfoPageContainer, offsetX: 0, offsetY: 12, durationMs: 190);
    }

    private void UpdateYktPptPage(bool animate = false)
    {
        if (Vm?.YktPptOpen != true)
        {
            if (_yktPptView is not null)
            {
                YktPptContentHost.Content = null;
                _yktPptView = null;
                ScheduleIdleGc();
            }
            return;
        }
        _yktPptView ??= new YktPptView { CompactMode = true };
        if (!ReferenceEquals(YktPptContentHost.Content, _yktPptView))
            YktPptContentHost.Content = _yktPptView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(YktPptPageContainer, offsetX: 0, offsetY: 12, durationMs: 190);
    }

    private void UpdateJwImportPage(bool animate = false)
    {
        if (Vm?.JwImportOpen != true)
        {
            if (_jwImportView is not null)
            {
                JwImportContentHost.Content = null;
                _jwImportView = null;
                ScheduleIdleGc();
            }
            return;
        }
        _jwImportView ??= new JwImportView();
        if (!ReferenceEquals(JwImportContentHost.Content, _jwImportView))
            JwImportContentHost.Content = _jwImportView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(JwImportPageContainer, offsetX: 34, offsetY: 0, durationMs: 210);
    }

    private void UpdateDetailPage(bool animate = false)
    {
        if (Vm?.ShowMobileDetailOverlay != true)
        {
            if (_detailView is not null)
            {
                DetailContentHost.Content = null;
                _detailView = null;
            }
            return;
        }
        if (_detailView is null)
        {
            _detailView = new TodoDetailView { CompactMode = true };
            _detailView.EditManualRequested += (_, model) => OpenManualEditor(model);
        }
        if (!ReferenceEquals(DetailContentHost.Content, _detailView))
            DetailContentHost.Content = _detailView;
        if (animate && IsLoaded)
            ViewMotionHelper.PlayEntrance(DetailPageContainer, offsetX: 34, offsetY: 0, durationMs: 210);
    }

    /// <summary>卸载重型覆盖层后延迟 700ms 触发一次非阻塞优化 GC，促使 Mono SGen 及时回收空闲托管页而不打断切页动画。</summary>
    private void ScheduleIdleGc()
    {
        if (!OperatingSystem.IsAndroid()) return;
        var gen = System.Threading.Interlocked.Increment(ref _gcRequestGeneration);
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(700).ConfigureAwait(false);
            if (System.Threading.Volatile.Read(ref _gcRequestGeneration) != gen) return;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        });
    }

    private void UpdateDrawerContent()
    {
        if (Vm?.DrawerOpen != true) return;
        _sidebarView ??= new SidebarView();
        if (!ReferenceEquals(DrawerContentHost.Content, _sidebarView))
            DrawerContentHost.Content = _sidebarView;
    }

    private void AnimateDrawer(bool open, bool instant)
    {
        const double drawerWidth = 316.0;
        var gen = ++_drawerAnimGeneration;

        if (instant)
        {
            DrawerScrim.Transitions = null;
            DrawerScrim.Opacity = open ? 1 : 0;
            DrawerScrim.IsVisible = open;
            DrawerScrim.IsHitTestVisible = open;

            DrawerPanel.RenderTransform = new TranslateTransform(open ? 0 : -drawerWidth, 0);
            DrawerPanel.IsVisible = open;
            DrawerPanel.IsHitTestVisible = open;
            return;
        }

        if (open)
        {
            var startX = DrawerPanel.IsVisible && DrawerPanel.RenderTransform is TranslateTransform existingT
                ? existingT.X
                : -drawerWidth;
            var startOpacity = DrawerScrim.IsVisible ? DrawerScrim.Opacity : 0.0;

            DrawerScrim.Transitions = null;
            DrawerScrim.Opacity = startOpacity;
            DrawerScrim.IsVisible = true;
            DrawerScrim.IsHitTestVisible = true;

            var transform = new TranslateTransform(startX, 0);
            DrawerPanel.RenderTransform = transform;
            DrawerPanel.IsVisible = true;
            DrawerPanel.IsHitTestVisible = true;

            Dispatcher.UIThread.Post(() =>
            {
                if (gen != _drawerAnimGeneration) return;
                DrawerScrim.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = Visual.OpacityProperty,
                        Duration = TimeSpan.FromMilliseconds(210),
                        Easing = new CubicEaseOut(),
                    }
                ];
                DrawerScrim.Opacity = 1;

                transform.Transitions =
                [
                    new DoubleTransition
                    {
                        Property = TranslateTransform.XProperty,
                        Duration = TimeSpan.FromMilliseconds(230),
                        Easing = new CubicEaseOut(),
                    }
                ];
                transform.X = 0;
            }, DispatcherPriority.Render);
        }
        else
        {
            if (!DrawerPanel.IsVisible && !DrawerScrim.IsVisible) return;

            // 收起瞬间归还底层列表触摸，用户无需等待 190ms 滑出完成即可操作。
            DrawerScrim.IsHitTestVisible = false;
            DrawerPanel.IsHitTestVisible = false;

            var curX = DrawerPanel.RenderTransform is TranslateTransform existingT ? existingT.X : 0.0;
            var transform = new TranslateTransform(curX, 0);
            DrawerPanel.RenderTransform = transform;

            DrawerScrim.Transitions =
            [
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(180),
                    Easing = new CubicEaseOut(),
                }
            ];
            transform.Transitions =
            [
                new DoubleTransition
                {
                    Property = TranslateTransform.XProperty,
                    Duration = TimeSpan.FromMilliseconds(190),
                    Easing = new CubicEaseOut(),
                }
            ];

            DrawerScrim.Opacity = 0;
            transform.X = -drawerWidth;

            _ = HideDrawerAfterDelayAsync(gen, 205);
        }
    }

    private async Task HideDrawerAfterDelayAsync(int gen, int delayMs)
    {
        await Task.Delay(delayMs).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            if (gen != _drawerAnimGeneration || Vm?.DrawerOpen == true) return;
            DrawerScrim.IsVisible = false;
            DrawerPanel.IsVisible = false;
        }, DispatcherPriority.Background);
    }

    private void UpdateLoginPage()
    {
        if (Vm is not { } vm) return;

        var gen = ++_loginDestroyGeneration;
        var provider = vm.LoginPageOpen;
        if (provider is null)
        {
            // 关闭登录覆盖层时，外层 Border 已由 LoginHostVisible=false 立刻隐藏并归还底层全部触摸；
            // Android 上延迟 260ms 再卸载 NativeWebView，避免用户在 WebView Adapter 初始化半途立刻返回时
            // 同步拆卸原生 android.webkit.WebView 引发主线程卡死。
            if (OperatingSystem.IsAndroid() && LoginContentHost.Content is not null)
            {
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(260).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_loginDestroyGeneration == gen && Vm?.LoginPageOpen is null)
                            LoginContentHost.Content = null;
                    }, DispatcherPriority.Background);
                });
            }
            else
            {
                LoginContentHost.Content = null;
            }
            return;
        }

        // 若延迟卸载队列中仍是同一种登录视图且尚未销毁，直接复用避免反复重建原生 WebView。
        if ((provider == "ykt" && LoginContentHost.Content is LoginView)
            || (provider == "chaoxing" && LoginContentHost.Content is ChaoxingLoginView)
            || (provider == "pigai" && LoginContentHost.Content is PigaiLoginView)
            || (provider == "water" && LoginContentHost.Content is WaterLoginView)
            || (provider == "jw" && LoginContentHost.Content is JwLoginView))
        {
            return;
        }

        LoginContentHost.Content = provider switch
        {
            "ykt" => new LoginView(),
            "chaoxing" => new ChaoxingLoginView(),
            "pigai" => new PigaiLoginView(),
            "water" => new WaterLoginView(),
            "jw" => new JwLoginView(),
            _ => null,
        };
    }

    private void EnsureExamWebView()
    {
        if (_examWebView is not null) return;

        var webView = new NativeWebView();
        webView.AdapterCreated += (_, _) =>
        {
            _examWebReady = true;
            NavigateExamWeb();
        };
        webView.AdapterDestroyed += (_, _) => _examWebReady = false;
        webView.NavigationCompleted += async (_, _) =>
        {
            // 页面是桌面布局，手机屏放不下：固定布局视口后整体缩放。
            try
            {
                await webView.InvokeScript(
                    "(()=>{var m=document.querySelector('meta[name=\"viewport\"]');" +
                    "if(!m){m=document.createElement('meta');m.name='viewport';(document.head||document.documentElement).appendChild(m);}" +
                    "m.setAttribute('content','width=1000');" +
                    "var h=document.getElementById('ie-hint');if(h)h.style.display='none';" +
                    "return 'ok';})()");
            }
            catch (Exception) { /* 视觉退化不影响使用 */ }
        };

        _examWebView = webView;
        ExamWebHost.Children.Add(webView);
    }

    private void CloseExamWebView()
    {
        _examWebReady = false;
        if (_examWebView is not null) ExamWebHost.Children.Remove(_examWebView);
        _examWebView = null;
    }

    /// <summary>打开应用内答题页：先把会话 cookie 铺到 exam 子域，再导航。</summary>
    private void NavigateExamWeb()
    {
        if (Vm?.ExamWebUrl is not { } url)
        {
            CloseExamWebView();
            return;
        }

        EnsureExamWebView();
        // WebView 适配器异步创建，未就绪时等 AdapterCreated 再导航。
        if (!_examWebReady || _examWebView is not { } webView) return;

        MainViewModel.PlatformServices?.PrepareExamWebSession();
        webView.Navigate(new Uri(url));
    }

    /// <summary>
    /// 底部导航点击：待办统一映射到 NavItems 的 key=myday，
    /// 课表/电费/设置复用原逻辑；不复制筛选逻辑，也不新增业务导航状态。
    /// </summary>
    private void OnMobileNavClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if ((sender as Button)?.Tag is not string key || string.IsNullOrEmpty(key)) return;

        if (key == "settings")
        {
            // 课表打开时用户仍能从底栏进设置。先按正常语义关闭课表
            // （恢复打开课表前的列表），否则返回后 SelectedNav 会停在 timetable，
            // 而课表页已经关掉，底栏与列表内容对不上。
            if (vm.TimetableOpen) vm.CloseTimetable();
            if (vm.ExamInfoOpen) vm.CloseExamInfo();
            if (vm.YktPptOpen) vm.CloseYktPpt();
            if (vm.ElectricityOpen) vm.CloseElectricityCommand.Execute(null);
            vm.OpenSettings();
        }
        else
        {
            var navKey = key == "todo" ? "myday" : key;
            var nav = vm.NavItems.FirstOrDefault(n => n.Key == navKey);
            if (nav is null) return;
            vm.SelectedNav = nav;
            vm.OnNavChanged();
        }

        SyncMobileNav();
    }

    /// <summary>
    /// 把四个底部按钮的 selected class 与当前状态对齐。
    /// <para>
    /// 设置页打开时高亮“设置”；课表/电费页打开时高亮各自入口；其余任何列表筛选
    /// （myday / homework / planned / all 等）都高亮“待办”。只改 class，
    /// 不维护第二份导航状态。
    /// </para>
    /// </summary>
    private void SyncMobileNav()
    {
        var vm = Vm;
        if (MobileNavGrid.ColumnDefinitions.Count == 4)
        {
            var star = new GridLength(1, GridUnitType.Star);
            var zero = new GridLength(0, GridUnitType.Pixel);
            MobileNavGrid.ColumnDefinitions[1].Width = vm?.EnableJwAcademic != false ? star : zero;
            MobileNavGrid.ColumnDefinitions[2].Width = vm?.ShowUtilityNav == true ? star : zero;
        }

        var key = vm?.SettingsOpen == true
            ? "settings"
            : vm?.TimetableOpen == true
                ? "timetable"
                : vm?.ElectricityOpen == true
                    ? "electricity"
                    : "todo";

        TodoNavButton.Classes.Set("selected", key == "todo");
        TimetableNavButton.Classes.Set("selected", key == "timetable");
        ElectricityNavButton.Classes.Set("selected", key == "electricity");
        SettingsNavButton.Classes.Set("selected", key == "settings");
    }

    private void OpenManualEditor(Models.TodoItem? existing = null, DateTimeOffset? defaultDueAt = null)
    {
        if (Vm is null) return;

        _closingManualEditor = false;
        CloseManualEditorImmediate();
        var form = new TodoEditorForm(existing, mobile: true, defaultDueAt: defaultDueAt);
        ManualEditorOverlay.Child = form.View;
        ManualEditorOverlay.Opacity = 1;
        ManualEditorOverlay.IsHitTestVisible = true;
        ManualEditorOverlay.IsVisible = true;
        form.Completed += async (_, _) =>
        {
            if (_closingManualEditor) return;
            _closingManualEditor = true;
            var draft = form.Result;

            // 先挡住同坐标上的连续快速点击（约 180ms 内吞掉残留连点，避免穿透命中右下角底栏「设置」键），
            // 再移除覆盖层。
            CloseManualEditorDeferred();
            if (draft is null || Vm is not { } vm) return;

            try
            {
                if (existing is null)
                {
                    await vm.AddManualTodoAsync(draft);
                    vm.ShowToast("已添加待办");
                }
                else
                {
                    await vm.UpdateManualTodoAsync(existing, draft);
                    vm.ShowToast("已保存修改");
                }
            }
            catch (Exception ex)
            {
                SidebarView.ReportHandlerFailure(vm, existing is null ? "新建待办" : "编辑待办", ex);
            }
        };
    }

    private void OpenSmartImportOverlay(string? initialText = null)
    {
        if (Vm is not { } currentVm) return;

        _closingManualEditor = false;
        CloseManualEditorImmediate();
        var form = new SmartImportForm(currentVm, mobile: true, initialText: initialText);
        ManualEditorOverlay.Child = form.View;
        ManualEditorOverlay.Opacity = 1;
        ManualEditorOverlay.IsHitTestVisible = true;
        ManualEditorOverlay.IsVisible = true;
        form.Completed += async (_, _) =>
        {
            if (_closingManualEditor) return;
            _closingManualEditor = true;
            var entries = form.Result;
            CloseManualEditorDeferred();
            if (entries is not { Count: > 0 } || Vm is not { } vm) return;

            try
            {
                await vm.ImportSmartParsedEntriesAsync(entries);
            }
            catch (Exception ex)
            {
                SidebarView.ReportHandlerFailure(vm, "群消息智能识别", ex);
            }
        };
    }

    private void CloseManualEditor() => CloseManualEditorImmediate();

    private void CloseManualEditorImmediate()
    {
        _closingManualEditor = false;
        ManualEditorOverlay.Opacity = 1;
        ManualEditorOverlay.IsVisible = false;
        ManualEditorOverlay.Child = null;
    }

    private void CloseManualEditorDeferred()
    {
        // 视觉上立刻退回列表（Opacity=0 零闪烁），同时保持 180ms 透明护盾吸收连点「保存」残留触摸，防止穿透点到底栏。
        ManualEditorOverlay.Opacity = 0;
        ManualEditorOverlay.Child = null;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(180).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (ManualEditorOverlay.Child is null)
                {
                    ManualEditorOverlay.IsVisible = false;
                    ManualEditorOverlay.Opacity = 1;
                    _closingManualEditor = false;
                }
            }, DispatcherPriority.Input);
        });
    }

    private void OnTodoPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Pointer.IsPrimary || Vm is not { } vm || vm.DrawerOpen
            || vm.SettingsOpen || vm.TimetableOpen || vm.ElectricityOpen || vm.JwImportOpen || vm.HasDetailSelection)
            return;

        // 避开横向可滚动容器（如「我的一天」顶部横向 Bento 卡片）与文本输入控件，防止横滑卡片误触抽屉。
        if (IsInsideHorizontalScrollOrInput(e.Source as Visual, MobileTodoList))
            return;

        _trackingDrawerGesture = true;
        _drawerGestureStart = e.GetCurrentPoint(MobileTodoList).Position;
    }

    private void OnTodoPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_trackingDrawerGesture || !e.Pointer.IsPrimary) return;
        _trackingDrawerGesture = false;
        if (Vm is not { } vm || vm.DrawerOpen) return;

        var end = e.GetCurrentPoint(MobileTodoList).Position;
        var dx = end.X - _drawerGestureStart.X;
        var dy = Math.Abs(end.Y - _drawerGestureStart.Y);
        if (dy > 52) return;

        // 支持主列表任意非边缘区域向右滑呼出抽屉（规避全面屏系统左边缘返回手势），并兼容原有向左滑手势。
        if ((dx >= 56 && dx > dy * 1.35) || (dx <= -60 && -dx > dy * 1.35))
        {
            vm.DrawerOpen = true;
            e.Handled = true;
        }
    }

    private void OnDrawerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Pointer.IsPrimary || Vm is not { DrawerOpen: true }) return;
        _trackingDrawerCloseGesture = true;
        _drawerCloseStart = e.GetCurrentPoint(DrawerPanel).Position;
    }

    private void OnDrawerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_trackingDrawerCloseGesture || !e.Pointer.IsPrimary) return;
        _trackingDrawerCloseGesture = false;
        if (Vm is not { DrawerOpen: true } vm) return;

        var end = e.GetCurrentPoint(DrawerPanel).Position;
        var dx = end.X - _drawerCloseStart.X;
        var dy = Math.Abs(end.Y - _drawerCloseStart.Y);
        if (dx <= -52 && -dx > dy * 1.35)
        {
            vm.DrawerOpen = false;
            e.Handled = true;
        }
    }

    private static bool IsInsideHorizontalScrollOrInput(Visual? source, Visual stopAt)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is TextBox or Slider)
                return true;
            if (current is ScrollViewer sv
                && sv.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled
                && sv.Extent.Width > sv.Viewport.Width + 2)
                return true;
            current = current.GetVisualParent();
        }
        return false;
    }

    /// <summary>点抽屉遮罩：收起抽屉。</summary>
    private void OnDrawerScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is { } vm) vm.DrawerOpen = false;
    }

    /// <summary>详情二级页的返回键。</summary>
    private void OnDetailBackClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.SelectedItem = null;
        vm.List.ClearCourseSelection();
    }

    /// <summary>设置页的返回键。</summary>
    private void OnSettingsBackClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.SettingsOpen = false;
    }

    /// <summary>应用内答题页的返回键。</summary>
    private void OnExamWebBackClick(object? sender, RoutedEventArgs e)
    {
        Vm?.CloseExamWeb();
    }

    /// <summary>登录覆盖层的返回键。</summary>
    private void OnLoginBackClick(object? sender, RoutedEventArgs e)
    {
        Vm?.CloseLoginPage();
    }
}
