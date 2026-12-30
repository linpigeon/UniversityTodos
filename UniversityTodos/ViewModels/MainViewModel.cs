using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

/// <summary>应用整体状态。</summary>
public enum AppState
{
    /// <summary>没有可用登录态，显示登录页。</summary>
    NeedsLogin,

    /// <summary>正在同步。</summary>
    Syncing,

    /// <summary>已有数据。</summary>
    Ready,

    /// <summary>出错（通常是登录态失效）。</summary>
    Error,
}

/// <summary>
/// 应用外壳：负责登录、同步、筛选，并把列表暴露给视图。
/// </summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly ISessionStore _sessionStore;
    private readonly ILocalStateStore _localStateStore;
    private readonly ITodoCacheStore _todoCacheStore;
    private readonly ManualTodoCoordinator _manualTodoCoordinator = new();
    private CancellationTokenSource? _searchFilterCts;

    /// <summary>
    /// 供 <see cref="ReminderService"/> 读取的事项快照（UI 线程重建、后台线程读取）。
    /// 直接传 <c>_cache</c> 会在后台枚举时撞上 UI 线程的增删，所以用不可变快照。
    /// </summary>
    private IReadOnlyList<TodoItem> _reminderTodos = [];

    /// <summary>上次同步落盘的待办缓存（todos.json 的内存副本），增量同步的比对基准。</summary>
    private TodoCacheFile? _cacheFile;
    private readonly YktLoginService _loginService = new();

    /// <summary>
    /// 仅用于下载头像；待办数据一律走 <see cref="IYktApi"/>。
    /// 进程级共享实例：HttpClient 虽实现 IDisposable，但本就为复用设计，
    /// 每个实例各自 new/Dispose 会在高并发下耗尽套接字（socket 残留 TIME_WAIT），
    /// 微软官方推荐整个进程共用一个静态实例。这里一个 ViewModel 一个实例虽不至于出错，
    /// 但静态共享更简单也更符合推荐做法。
    /// </summary>
    private static readonly System.Net.Http.HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private YktSession? _session;
    private SessionFile? _sessionFile;
    private IYktApi? _api;
    private Action<YktSession>? _yktRefreshHandler;
    private LocalState _localState = new();

    /// <summary>
    /// 本地状态版本号：用户每次勾选/全部已读自增。
    /// <para>
    /// 同步在后台加载 local-state.json 的快照，而学习通/批改网阶段可能耗时数秒；
    /// 应用结果时若直接拿快照整体覆盖，同步期间用户的勾选会被回滚，
    /// 下一次勾选还会把这个旧集合写回磁盘（永久丢失）。版本号用来识别这种变化：
    /// 只有版本没变才采用快照。
    /// </para>
    /// </summary>
    private int _localStateVersion;
    private SyncResult? _lastResult;

    /// <summary>同步后的全量事项，筛选只从这里取，切换导航不再打网络。</summary>
    private readonly List<TodoItemViewModel> _cache = [];

    private CancellationTokenSource? _syncCts;

    /// <summary>手动同步与自动同步的互斥锁：同一时刻最多一个同步在用 <see cref="_api"/>。</summary>
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    /// <summary>取消正在等待的登录检测（自动检测可被「重新检测登录」打断）。</summary>
    private CancellationTokenSource? _loginCts;

    /// <summary>
    /// 是否有同步正在进行。
    /// <para>
    /// 刻意与 <see cref="IsBusy"/> 分开：<see cref="IsBusy"/> 是给界面看的（登录检测也会置位），
    /// 而同步的重入判断必须只看同步自己。早先 <see cref="RefreshAsync"/> 用 <c>IsBusy</c> 判断，
    /// 导致「登录成功后立刻同步」时（此时 IsBusy 仍为 true）同步直接把自己取消掉，
    /// 界面永远停在「同步中」且列表为空。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private bool _isSyncing;

    /// <summary>
    /// 正在进行的耗时操作数量。<see cref="IsBusy"/> 由它派生：
    /// 登录与同步会重叠，用单个布尔量会互相把对方的「忙碌」清掉。
    /// </summary>
    private int _busyScope;

    private void EnterBusy()
    {
        _busyScope++;
        IsBusy = _busyScope > 0;
    }

    private void ExitBusy()
    {
        _busyScope = Math.Max(0, _busyScope - 1);
        IsBusy = _busyScope > 0;
    }

    public MainViewModel() : this(new SessionStore(), new LocalStateStore())
    {
    }

    public MainViewModel(ISessionStore sessionStore, ILocalStateStore localStateStore, ITodoCacheStore? todoCacheStore = null)
    {
        _sessionStore = sessionStore;
        _localStateStore = localStateStore;
        _todoCacheStore = todoCacheStore ?? new TodoCacheStore();

        NavItems =
        [
            new NavItem("myday", "我的一天", "\uF185", "今天到期与已过期的事项", "任务视图"),
            new NavItem("planned", "计划内", "\uF133", "全平台有截止时间的未完成待办与自建事项"),
            new NavItem("completed", "已完成", "\uF058", "全平台已完成与已勾选的待办事项"),

            // 按学习平台分栏：各平台内部再用顶部小项 Tab 细分作业 / 公告 / 课件 / 考试 / 网课任务点。
            new NavItem(NavKeyYkt, "雨课堂", "\uF19D", "雨课堂作业、课程公告与历史课堂课件", "学习平台"),
            new NavItem(NavKeyChaoxing, "学习通", "\uF02D", "学习通作业、考试、网课任务点与课程公告"),
            new NavItem(NavKeyPigai, "批改网", "\uF304", "批改网待完成与已完成英语作文"),

            // 校园工具
            new NavItem("timetable", "课表", "\uF51B", "周课表（可从教务系统一键导入）", "校园工具"),
            new NavItem("exam-info", "考试", "\uF073", "教务考试安排、学分与成绩"),
            new NavItem("electricity", "水电费", "\uF0E7", "宿舍电费与水费总览"),
        ];

        _selectedNav = NavItems[0];
        UtilityUsage = new UtilityUsageViewModel(Electricity, Water);

        // CanShowCourseDetail 是跨对象合成属性，必须转发 List 上的变化才会重求值。
        List.PropertyChanged += OnListPropertyChanged;

        // 课表周次变化时重算网格（数据在 MainViewModel 手里，Timetable 只负责摆放）。
        Timetable.RebuildRequested = RebuildTimetable;

        // 节次时间表编辑器：保存通道接到这里（编辑器只管校验与编辑，落盘与刷新归 ViewModel）。
        PeriodsEditor.SaveRequested = SavePeriodsAsync;
        PeriodsEditor.SaveProfilesRequested = SavePeriodSchedulesAsync;
        PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        InitializeSmartParseSettings();
        SyncStatus = "尚未同步";

        // 外观：主题、壁纸与背景透明度（持久化在 settings.json）。
        // 先设 ThemeModeIndex 再 ApplyTheme：RequestedThemeVariant 要在窗口显示前就位。
        var settings = AppSettings.Current;
        _themeModeIndex = settings.ThemeModeIndex;
        _wallpaperOpacityPercent = settings.WallpaperOpacityPercent;
        InitCampusFromSettings();
        InitCloudSyncFromSettings();
        InitYktPpt();
        InitChaoxingMaterials();
        _listGroupModeIndex = AppSettings.NormalizeListGroupMode(settings.ListGroupModeIndex);
        _listSortModeIndex = AppSettings.NormalizeListSortMode(settings.ListSortModeIndex);
        if (Avalonia.Application.Current is { } appForTheme)
            appForTheme.ActualThemeVariantChanged += OnAppActualThemeVariantChanged;
        ApplyTheme();
        // 启动阶段异步解码壁纸，避免 4K/8K 原图在构造函数里阻塞首帧渲染；无界面自检或显式延迟加载时保持跳过/同步可控。
        if (!string.IsNullOrWhiteSpace(settings.WallpaperPath))
            LoadWallpaperInBackground(settings.WallpaperPath);

        // 自动同步：定时在后台跑同步，发现新作业时发系统通知。
        AutoSync = new AutoSyncService(SyncForAutoAsync, Notifier);
        if (!Notifier.IsAvailable && !string.IsNullOrEmpty(Notifier.UnavailableReason))
        {
            SyncStatus = $"系统通知不可用：{Notifier.UnavailableReason}";
        }

        // 上课提醒：轮询课表，在「上课前 N 分钟」发通知。
        // 读的是不可变课表快照，避免后台轮询与 UI 线程修改 List<T> 撞出 CollectionModified。
        UpdateScheduleSnapshot();
        ClassReminder = new ClassReminderService(
            () => _scheduleSnapshot,
            () => CurrentTermStartDate,
            () => AppSettings.Current.ClassReminderMinutes,
            Notifier,
            // 学期过滤：换学期后 schedule.json 里仍留着旧学期条目（合并导入从不删除），
            // 不过滤就会拿旧课在新学期继续提醒。
            term: () => AppSettings.ResolveDisplayTerm(AppSettings.Current.Term));
        if (ClassReminderEnabled) _ = ClassReminder.StartAsync();

        AndroidWidgetDataBuilder.WidgetTodoMarkedDone += OnWidgetTodoMarkedDoneInProcess;

        // 截止提醒：临近截止 + 自建事项的显式提醒 + 每日逾期汇总。
        // 与上课提醒分开成两个服务：两者数据源、去重身份、开关都不同。
        Reminder = new ReminderService(() => _reminderTodos, Notifier);

        ElectricityReminder = new ElectricityReminderService(
            RefreshElectricityCoreAsync,
            () => Electricity.LowBalanceThreshold,
            () => Electricity.NotifyLowBalance,
            Notifier);
        JwKeepAlive.StatusChanged += OnJwKeepAliveStatusChanged;
        PortalKeepAlive.StatusChanged += OnPortalKeepAliveStatusChanged;
        Electricity.SettingsChanged += changed => _ = RestartElectricityReminderAsync(changed);

        Electricity.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ElectricityViewModel.SelectedRoom)
                or nameof(ElectricityViewModel.Rooms)
                or nameof(ElectricityViewModel.LastUpdated)
                or nameof(ElectricityViewModel.SelectedRoomLowBalance))
                RefreshOverviewCards();
        };
        Water.BillsChanged += RefreshOverviewCards;
        ExamInfo.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ExamInfoViewModel.Items)
                or nameof(ExamInfoViewModel.HasItems))
                RefreshOverviewCards();
        };
        ExamInfo.ExamsChanged += OnExamsChanged;
        InitializeOverviewCards();
    }

    /// <summary>
    /// 上课提醒是否具备工作条件：提前量大于 0、且设了学期第一周。
    /// <para>
    /// 课表只有周次，没有学期基准就算不出「今天第几节是几点」，也就无从提醒。
    /// </para>
    /// </summary>
    private bool ClassReminderEnabled =>
        AppSettings.Current.ClassReminderMinutes > 0
        && !string.IsNullOrWhiteSpace(CurrentTermStartDate);

    /// <summary>
    /// 自动同步用的同步入口：在后台线程上被 <see cref="AutoSyncService"/> 的循环调用。
    /// 只负责把数据拉回来并落到界面；「新作业」的判定与通知由
    /// <see cref="AutoSyncService.Observe"/> 统一负责（手动同步也走它）。
    /// </summary>
    private async Task<SyncResult?> SyncForAutoAsync(CancellationToken ct)
    {
        // 与手动同步互斥：手动同步在途时跳过本轮、等下一个间隔，
        // 不并发跑同一个 _api。
        if (!await _syncGate.WaitAsync(0, ct).ConfigureAwait(false)) return null;

        try
        {
            var api = _api;
            if (api is null && _chaoxingCookie is null && _pigaiCookie is null) return null;

            var localStateVersion = Volatile.Read(ref _localStateVersion);
            var localStateTask = _localStateStore.LoadAsync(ct);
            var timetableNames = GetCurrentTermTimetableCourseNames();
            var syncTask = Task.Run(
                () => SourceSyncCoordinator.SyncAsync(
                    api, _cacheFile, _chaoxingCookie, _pigaiCookie, null, ct,
                    timetableCourseNames: timetableNames), ct);
            await Task.WhenAll(syncTask, localStateTask).ConfigureAwait(false);

            var batch = syncTask.Result;
            ct.ThrowIfCancellationRequested();

            // 自动同步没有 UI 同步上下文，账号状态、会话落盘与 ObservableCollection 统一回 UI 线程更新。
            // 即便雨课堂 401 失效，学习通/批改网本轮拉回的新数据仍应正常合并落盘。
            var yktOutcomeAccepted = await Dispatcher.UIThread.InvokeAsync(
                () => ApplySyncResult(batch, localStateTask.Result, localStateVersion, api));
            if (CloudSyncEnabled)
                await Dispatcher.UIThread.InvokeAsync(() => SyncCloudAsync(silent: true));
            if (yktOutcomeAccepted && batch.YktAuthFailure is { } yktFailure)
            {
                await Dispatcher.UIThread.InvokeAsync(() => RecordSessionAuthFailureAsync(yktFailure)).ConfigureAwait(false);
                if (_chaoxingCookie is null && _pigaiCookie is null)
                {
                    _ = AutoSync.StopAsync();
                    return batch.Result;
                }
            }
            else if (yktOutcomeAccepted && batch.YktAuthFailure is null)
            {
                await Dispatcher.UIThread.InvokeAsync(RecordSessionValidatedAsync).ConfigureAwait(false);
            }
            return batch.Result;
        }
        catch (YktAuthExpiredException ex)
        {
            // 与手动同步一致：仅当当前 _api 仍是发起本轮同步的旧实例时才标失效，避免误杀并发重登的新会话。
            var shouldStopAutoSync = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_api is null) return false;
                await RecordSessionAuthFailureAsync(ex).ConfigureAwait(true);
                LoginStatusText = ex.ErrorCode == 401000 ? "会话已失效" : "登录已过期";
                AuthWarning = FormatYktAuthFailureWarning(ex.ErrorCode);
                ReplaceYktApi(null);
                NotifyAccountChanged();
                return _chaoxingCookie is null && _pigaiCookie is null;
            }).ConfigureAwait(false);
            if (shouldStopAutoSync) _ = AutoSync.StopAsync();
            throw;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    // ---------------- 外观：壁纸与背景透明度 ----------------

    /// <summary>当前壁纸（null = 不用壁纸，窗口显示桌面磨砂）。</summary>
    [ObservableProperty]
    private Bitmap? _wallpaperImage;

    /// <summary>侧边栏是否收起（宽屏手动切换；移动端不用列宽收起，用覆盖式抽屉）。</summary>
    [ObservableProperty]
    private bool _sidebarCollapsed;

    /// <summary>移动端的覆盖式抽屉是否展开（宽屏下恒为 false）。</summary>
    [ObservableProperty]
    private bool _drawerOpen;

    /// <summary>
    /// 侧边栏列宽：收起时归零，展开时取记忆的宽度。
    /// 注意不用绑定驱动 ColumnDefinition.Width——GridSplitter 拖动会用 SetValue
    /// 覆盖本地值，把绑定顶掉；宽度由 TodoShellView 代码后置显式应用。
    /// </summary>
    public Avalonia.Controls.GridLength SidebarColumnWidth =>
        SidebarCollapsed
            ? new Avalonia.Controls.GridLength(0)
            : new Avalonia.Controls.GridLength(AppSettings.Current.SidebarWidth);

    /// <summary>待办列表栏宽（详情栏按需展开时参考）。同样由视图代码后置应用。</summary>
    public Avalonia.Controls.GridLength ListColumnWidth =>
        new(AppSettings.Current.ListWidth);

    /// <summary>右侧按需详情面板是否打开（选中待办或课程时自动展开，未选中时收起避免大面积留白）。</summary>
    public bool HasDetailSelection => SelectedItem is not null || CanShowCourseDetail;

    /// <summary>移动端详情全屏二级页是否可见：严格与设置/课表/电费/考试/课件页互斥，防止全屏详情覆层（RowSpan=2）与设置页同时出现盖住底部导航栏。</summary>
    public bool ShowMobileDetailOverlay => HasDetailSelection && ShowTodoPane;

    /// <summary>右侧按需详情面板记忆宽度。</summary>
    public double DetailPaneWidth => Math.Clamp(AppSettings.Current.DetailWidth, 300, 560);

    /// <summary>主动收起右侧按需详情面板。</summary>
    public void CloseDetail()
    {
        SelectedItem = null;
        List.ClearCourseSelection();
    }

    partial void OnSidebarCollapsedChanged(bool value) => OnPropertyChanged(nameof(SidebarColumnWidth));

    /// <summary>切换侧边栏收起/展开（宽屏）。</summary>
    public void ToggleSidebar()
    {
        // 被分隔条拖到 0 的情况：直接恢复记忆宽度，而不是先「收起」一轮。
        if (!SidebarCollapsed && AppSettings.Current.SidebarWidth < 1)
        {
            AppSettings.Current.SidebarWidth = 240;
            OnPropertyChanged(nameof(SidebarColumnWidth));
            return;
        }
        SidebarCollapsed = !SidebarCollapsed;
    }

    /// <summary>
    /// GridSplitter 拖动结束后由视图调用：把当前栏宽记入设置。
    /// 侧边栏收起态（0）与过小值不落盘，避免把「隐藏」误存为宽度。
    /// </summary>
    public void PersistPaneWidths(Avalonia.Controls.GridLength sidebar, Avalonia.Controls.GridLength list, double? detailWidth = null)
    {
        var changed = false;
        if (!SidebarCollapsed
            && sidebar.GridUnitType == Avalonia.Controls.GridUnitType.Pixel
            && sidebar.Value >= 180
            && Math.Abs(sidebar.Value - AppSettings.Current.SidebarWidth) > 0.5)
        {
            AppSettings.Current.SidebarWidth = Math.Clamp(sidebar.Value, 180, 340);
            changed = true;
        }

        if (list.GridUnitType == Avalonia.Controls.GridUnitType.Pixel
            && list.Value >= 220
            && Math.Abs(list.Value - AppSettings.Current.ListWidth) > 0.5)
        {
            AppSettings.Current.ListWidth = list.Value;
            changed = true;
        }

        if (detailWidth is { } dw
            && dw >= 300
            && Math.Abs(dw - AppSettings.Current.DetailWidth) > 0.5)
        {
            AppSettings.Current.DetailWidth = Math.Clamp(dw, 300, 560);
            changed = true;
        }

        if (changed) SaveSettingsDebounced();
    }

    [ObservableProperty]
    private bool _hasWallpaper;

    /// <summary>白色遮罩的不透明度（1 = 完全不透），由滑块百分比换算，最低 0.15。</summary>
    [ObservableProperty]
    private double _veilOpacity = 0.7;

    /// <summary>背景透明度滑块值（0–85，越大越透）。</summary>
    [ObservableProperty]
    private double _wallpaperOpacityPercent;

    // 三个面板的画刷随滑块与主题联动：透明度越高，面板越透，壁纸/桌面磨砂透得越多。
    // 纯色文字与徽标不受影响，保证可读性。
    [ObservableProperty]
    private SolidColorBrush _sidebarBrush = Translucent(PanelSidebarLight, 0.7);

    [ObservableProperty]
    private SolidColorBrush _listBrush = Translucent(PanelListLight, 0.7);

    [ObservableProperty]
    private SolidColorBrush _surfaceBrush = Translucent(PanelSurfaceLight, 0.7);

    /// <summary>遮罩画刷：浅色主题用白、深色主题用黑（不透明度由滑块控制）。</summary>
    [ObservableProperty]
    private SolidColorBrush _veilBrush = SolidColorBrush.Parse("#FFFFFF");

    /// <summary>主题：0 = 浅色，1 = 深色，2 = 跟随系统。</summary>
    [ObservableProperty]
    private int _themeModeIndex = 2;

    // ---------------- 课表（教务系统导入） ----------------

    private readonly IScheduleStore _scheduleStore = new ScheduleStore();
    private readonly JwProfileStore _jwProfileStore = new JwProfileStore();

    /// <summary>课表文件（条目 + 节次时间表）。字段初始化不能引用实例成员，故此处先留空，
    /// 由 <see cref="InitializeAsync"/> 读盘时填入（读不到时 store 会给出默认值）。</summary>
    private ScheduleFile _scheduleFile = new() { Items = [], Periods = [] };

    /// <summary>教务系统配置（只存网址）。</summary>
    private JwProfile _jwProfile = new();

    /// <summary>课表周视图的状态。</summary>
    public TimetableViewModels Timetable { get; } = new();

    public ExamInfoViewModel ExamInfo { get; } = new();
    public GradeInfoViewModel GradeInfo { get; } = new();
    public AdaptFeedbackViewModel AdaptFeedback { get; } = new();

    [ObservableProperty]
    private int _examSectionIndex;

    public bool ExamScheduleActive => ExamSectionIndex == 0;
    public bool GradeActive => ExamSectionIndex == 1;

    partial void OnExamSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ExamScheduleActive));
        OnPropertyChanged(nameof(GradeActive));
    }

    [ObservableProperty]
    private bool _examInfoOpen;

    /// <summary>是否显示课表页（与设置页同款：整页覆盖，不是弹窗）。</summary>
    [ObservableProperty]
    private bool _timetableOpen;

    public ElectricityViewModel Electricity { get; } = new();

    public WaterViewModel Water { get; } = new();

    public UtilityUsageViewModel UtilityUsage { get; }

    public bool ShowWaterHistory
    {
        get => Water.ShowHistory;
        set
        {
            if (Water.ShowHistory == value) return;
            Water.ShowHistory = value;
            OnPropertyChanged();
            if (value && EnableZcstCampusServices && !Water.IsLoading) _ = RefreshWaterAsync();
        }
    }

    public static Func<Avalonia.Controls.NativeWebView?>? WaterWebViewAccessor { get; set; }
    public static PageReadyGate? WaterPageGate { get; set; }

    private CancellationTokenSource? _waterQueryCts;

    public ElectricityReminderService ElectricityReminder { get; }

    /// <summary>教务系统 10 分钟轻量滑动保活服务（纯 HttpClient，不触发滑块，302 即熔断）。</summary>
    public JwKeepAliveService JwKeepAlive { get; } = new();

    /// <summary>珠海科技学院信息门户（my.zcst.edu.cn）与统一认证（sos.zcst.edu.cn）双层保活服务。</summary>
    public PortalKeepAliveService PortalKeepAlive { get; } = new();

    [ObservableProperty]
    private string _portalSessionStatus = "信息门户：未保存登录状态";

    [ObservableProperty]
    private bool _electricityOpen;

    /// <summary>
    /// 待办区（列表 + 详情）是否可见。
    /// <para>
    /// **必须是合成条件**：设置页、课表页与电费页都是整页覆盖，任一打开时待办区都要让位。
    /// 只门控其中一个会漏——实测踩到过两次同类问题（先只判 <c>SettingsOpen</c>，
    /// 加了课表页之后待办列表就透在课表下面）。这类「各判各的」只要新增一个覆盖页就会再犯，
    /// 所以统一收在一个属性里表达。
    /// </para>
    /// </summary>
    public bool ShowTodoPane => !SettingsOpen && !TimetableOpen && !ElectricityOpen && !JwImportOpen && !ExamInfoOpen && !YktPptOpen;

    /// <summary>桌面标题栏右侧是否铺不透明底色：课表、考试与水电页与待办一致采用半透明玻璃层，仅设置/导入/课件页保留实底。</summary>
    public bool ShowOpaqueTitleBarRight => SettingsOpen || JwImportOpen || YktPptOpen;

    internal void NotifyTodoPaneVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowTodoPane));
        OnPropertyChanged(nameof(ShowOpaqueTitleBarRight));
        OnPropertyChanged(nameof(ShowMobileDetailOverlay));
    }

    partial void OnExamInfoOpenChanged(bool value) => NotifyTodoPaneVisibilityChanged();

    partial void OnTimetableOpenChanged(bool value) => NotifyTodoPaneVisibilityChanged();

    partial void OnElectricityOpenChanged(bool value) => NotifyTodoPaneVisibilityChanged();

    partial void OnSettingsOpenChanged(bool value) => NotifyTodoPaneVisibilityChanged();

    partial void OnJwImportOpenChanged(bool value) => NotifyTodoPaneVisibilityChanged();

    /// <summary>课表页的状态/结果提示（导入结果、错误原因等）。</summary>
    [ObservableProperty]
    private string _timetableStatus = string.Empty;

    private CancellationTokenSource? _timetableStatusDismissCts;

    partial void OnTimetableStatusChanged(string value)
    {
        var prev = Interlocked.Exchange(ref _timetableStatusDismissCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }

        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0) return;

        // 正在进行中的进度提示（以省略号结尾）或错误/阻塞提示不自动消失（仍可点右侧 × 手动关闭）；
        // 其余瞬态操作反馈（如「已删除课程」「课表已更新」「已导入 X 门课」）4.5 秒后自动收起。
        var isOngoing = trimmed.EndsWith("…", StringComparison.Ordinal) || trimmed.EndsWith("...", StringComparison.Ordinal);
        var isError = trimmed.Contains("失败", StringComparison.Ordinal)
                      || trimmed.Contains("出错", StringComparison.Ordinal)
                      || trimmed.Contains("无效", StringComparison.Ordinal)
                      || trimmed.Contains("必须", StringComparison.Ordinal)
                      || trimmed.Contains("未打开", StringComparison.Ordinal)
                      || trimmed.Contains("请先", StringComparison.Ordinal);
        if (isOngoing || isError) return;

        var cts = new CancellationTokenSource();
        _timetableStatusDismissCts = cts;
        var expected = value;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4.5), cts.Token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cts.IsCancellationRequested && string.Equals(TimetableStatus, expected, StringComparison.Ordinal))
                        TimetableStatus = string.Empty;
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    [RelayCommand]
    private void DismissTimetableStatus() => TimetableStatus = string.Empty;

    /// <summary>教务系统登录页网址（设置页可编辑）。</summary>
    [ObservableProperty]
    private string _jwLoginUrlInput = string.Empty;

    [ObservableProperty]
    private string _jwSessionStatus = "教务系统：未保存登录状态";

    public PlatformCredentialViewModel ChaoxingCredential { get; } = new("chaoxing-credentials.json");
    public PlatformCredentialViewModel PigaiCredential { get; } = new("pigai-credentials.json");
    public PlatformCredentialViewModel JwCredential { get; } = new("jw-credentials.json");

    /// <summary>打开教务登录页时是否允许在无验证码/滑块的情况下自动提交凭据。</summary>
    public bool JwAutoSubmitCredentials { get; set; }

    [ObservableProperty]
    private string _jwLoginStatusMessage = string.Empty;

    private readonly CredentialStore _waterCredentialStore = new("water-credentials.json");
    private readonly WaterSessionStore _waterSessionStore = new();
    private CredentialFile? _waterCredential;

    [ObservableProperty]
    private string _waterAccountInput = string.Empty;

    [ObservableProperty]
    private string _waterPasswordInput = string.Empty;

    [ObservableProperty]
    private string _waterCredentialStatus = "未保存登录凭据";

    public bool HasWaterCredentials => _waterCredential is not null;

    /// <summary>学期第一周的周一，通过日期选择控件修改并立即落盘。</summary>
    [ObservableProperty]
    private DateTime? _termStartDate = CreateTermStartDate(AppSettings.Current.TermStartDate);

    private static DateTime? CreateTermStartDate(string? value) =>
        Services.Timetable.ParseDate(value) is { } date
            ? date.ToDateTime(TimeOnly.MinValue)
            : null;

    partial void OnTermStartDateChanged(DateTime? value)
    {
        var normalized = value?.ToString("yyyy-MM-dd");
        if (AppSettings.Current.TermStartDate == normalized) return;

        AppSettings.Current.TermStartDate = normalized;
        AppSettings.Current.Save();
        // 仅改开学第一周时绝不携带本地课程列表，避免未拉过课表的设备用空课表覆写云端已有课程
        EnqueueCloudScheduleUpsert(includeCourses: false);
        RebuildTimetable();
        RefreshTodayClasses();
        RaiseClassReminderHint();
        RefreshBackgroundReminders();
        NotifyHomeWidgetsDirty();
        if (ClassReminderEnabled) _ = ClassReminder.StartAsync();
        else _ = ClassReminder.StopAsync();
    }

    [RelayCommand]
    private void ClearTermStartDate() => TermStartDate = null;

    /// <summary>是否已配置教务网址（决定「导入课表」能否直接打开窗口）。</summary>
    public bool HasJwProfile => !string.IsNullOrWhiteSpace(_jwProfile.LoginUrl);

    /// <summary>
    /// 教务系统登录页地址的**权威值**（优先用户正在编辑的输入框，回落到已保存值）。
    /// <para>
    /// 两者可能不一致：设置页没打开过时输入框应等于已保存值（<see cref="InitializeAsync"/> 会赋值），
    /// 但初始化异常、或用户清了输入框却没保存时就会分叉。导入窗口要的是「一个能用的地址」，
    /// 所以这里取输入框的当前值、为空再回落到已保存值——否则会出现「窗口开了但一直空白、
    /// 也没有任何提示」这种最难排查的状态。
    /// </para>
    /// </summary>
    public string JwEffectiveLoginUrl
    {
        get
        {
            var raw = string.IsNullOrWhiteSpace(JwLoginUrlInput) ? _jwProfile.LoginUrl ?? string.Empty : JwLoginUrlInput.Trim();
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && IsValidJwHost(uri.Host))
                return raw;
            return string.Empty;
        }
    }

    private static readonly Color PanelSidebarLight = Color.Parse("#EEF2F7");
    private static readonly Color PanelListLight = Color.Parse("#F9FAFC");
    private static readonly Color PanelSurfaceLight = Color.Parse("#FFFFFF");
    private static readonly Color PanelSidebarDark = Color.Parse("#1C2026");
    private static readonly Color PanelListDark = Color.Parse("#24272D");
    private static readonly Color PanelSurfaceDark = Color.Parse("#2B2F36");

    private static bool IsDark =>
        (Avalonia.Application.Current?.ActualThemeVariant ?? Avalonia.Styling.ThemeVariant.Light)
        == Avalonia.Styling.ThemeVariant.Dark;

    public bool IsThemeLight => ThemeModeIndex == 0;
    public bool IsThemeDark => ThemeModeIndex == 1;
    public bool IsThemeSystem => ThemeModeIndex == 2;

    partial void OnThemeModeIndexChanged(int value)
    {
        AppSettings.Current.ThemeModeIndex = value;
        SaveSettingsDebounced();
        ApplyTheme();
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(SettingsThemeSummary));
    }

    /// <summary>应用当前主题设置，并重算面板/遮罩画刷。</summary>
    private void ApplyTheme()
    {
        if (Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = ThemeModeIndex switch
            {
                0 => Avalonia.Styling.ThemeVariant.Light,
                1 => Avalonia.Styling.ThemeVariant.Dark,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };
        }
        RefreshAppearanceBrushes();
    }

    private void OnAppActualThemeVariantChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshAppearanceBrushes();
        else
            Dispatcher.UIThread.Post(RefreshAppearanceBrushes);
    }

    /// <summary>按当前主题与透明度重算四个外观画刷。</summary>
    private void RefreshAppearanceBrushes()
    {
        var dark = IsDark;
        if (TodoItemViewModel.UpdateTheme(dark))
        {
            if (_cache.Count > 0)
            {
                for (var i = 0; i < _cache.Count; i++)
                    _cache[i].NotifyThemeBrushesChanged();
            }
            else if (List.Items.Count > 0)
            {
                for (var i = 0; i < List.Items.Count; i++)
                    List.Items[i].NotifyThemeBrushesChanged();
            }
        }
        var w = PercentToVeil(WallpaperOpacityPercent);
        VeilOpacity = HasWallpaper ? w : Math.Min(w, 0.35);
        // 无壁纸时侧边栏尽量轻薄以透出 Win11 原生 Mica；有壁纸时随透明度滑块柔和透底。
        var sidebarAlpha = HasWallpaper ? Math.Min(w, 0.86) : Math.Min(w, 0.52);
        var listAlpha = Math.Min(0.96, w + (HasWallpaper ? 0.08 : 0.18));
        var surfaceAlpha = Math.Min(0.98, w + 0.22);
        SidebarBrush = Translucent(dark ? PanelSidebarDark : PanelSidebarLight, sidebarAlpha);
        ListBrush = Translucent(dark ? PanelListDark : PanelListLight, listAlpha);
        SurfaceBrush = Translucent(dark ? PanelSurfaceDark : PanelSurfaceLight, surfaceAlpha);
        VeilBrush = SolidColorBrush.Parse(dark ? "#16191F" : "#F3F6FA");
        ScheduleMobileWallpaperBake();
    }

    /// <summary>滑块百分比换算成「白度」（面板与遮罩共用的不透明度，最低 0.15）。</summary>
    private static double PercentToVeil(double percent) =>
        Math.Max(0.15, 1.0 - Math.Clamp(percent, 0, 85) / 100.0);

    private static SolidColorBrush Translucent(Color c, double whiteness) =>
        new(new Color((byte)Math.Round(Math.Clamp(whiteness, 0.15, 1.0) * 255), c.R, c.G, c.B));

    partial void OnWallpaperOpacityPercentChanged(double value)
    {
        AppSettings.Current.WallpaperOpacityPercent = value;
        RefreshAppearanceBrushes();
        SaveSettingsDebounced();
    }

    /// <summary>设置页「外观与材质」卡片内的壁纸操作反馈。</summary>
    [ObservableProperty]
    private string _wallpaperStatus = string.Empty;

    /// <summary>设置壁纸（视图在文件选择后调用）；加载失败保持原状并提示。</summary>
    public void SetWallpaper(string path)
    {
        if (!LoadWallpaper(path))
        {
            WallpaperStatus = "壁纸加载失败：文件不存在或图片格式不受支持";
            SyncStatus = WallpaperStatus;
            return;
        }
        AppSettings.Current.WallpaperPath = path;
        AppSettings.Current.Save();
        WallpaperStatus = "壁纸已更新，返回待办列表即可查看效果";
        SyncStatus = "壁纸已更新";
        ShowToast("壁纸已更新");
    }

    /// <summary>清除壁纸，回到桌面磨砂背景。</summary>
    public void ClearWallpaper()
    {
        AppSettings.Current.WallpaperPath = null;
        AppSettings.Current.Save();
        LoadWallpaper(null);
        WallpaperStatus = "已清除壁纸";
        SyncStatus = "已清除壁纸";
        ShowToast("已清除壁纸");
    }

    partial void OnHasWallpaperChanged(bool value) => RefreshAppearanceBrushes();

    private int _wallpaperLoadVersion;
    private int _wallpaperBakeVersion;
    private CancellationTokenSource? _wallpaperBakeCts;
    private Bitmap? _bakedWallpaperImage;

    /// <summary>移动端优先使用的已烘焙遮罩壁纸（无遮罩叠加层，单层 1:1 不透明绘制）；烘焙中回退原始壁纸。</summary>
    public Bitmap? EffectiveMobileWallpaper => _bakedWallpaperImage ?? WallpaperImage;

    /// <summary>移动端是否需要显示动态半透明遮罩层（壁纸已烘焙完成时关闭，消除滚动期间每帧全屏 Alpha Blend）。</summary>
    public bool ShowDynamicMobileVeil => HasWallpaper && _bakedWallpaperImage is null;

    partial void OnWallpaperImageChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(EffectiveMobileWallpaper));
        if (value is null)
            ClearBakedWallpaper();
        else
            ScheduleMobileWallpaperBake(immediate: true);
    }

    private void ClearBakedWallpaper()
    {
        Interlocked.Increment(ref _wallpaperBakeVersion);
        var prevCts = Interlocked.Exchange(ref _wallpaperBakeCts, null);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
        var prev = _bakedWallpaperImage;
        if (prev is null) return;
        _bakedWallpaperImage = null;
        OnPropertyChanged(nameof(EffectiveMobileWallpaper));
        OnPropertyChanged(nameof(ShowDynamicMobileVeil));
        prev.Dispose();
    }

    private void ScheduleMobileWallpaperBake(bool immediate = false)
    {
        if (!OperatingSystem.IsAndroid()) return;
        var source = WallpaperImage;
        if (!HasWallpaper || source is null || Avalonia.Application.Current is null || App.DeferInitialLoad)
        {
            ClearBakedWallpaper();
            return;
        }

        // 拖动透明度滑块时先回退动态遮罩即时预览，松手 220ms 后再烘焙单层不透明位图。
        if (!immediate && _bakedWallpaperImage is not null)
            ClearBakedWallpaper();

        var version = Interlocked.Increment(ref _wallpaperBakeVersion);
        var prevCts = Interlocked.Exchange(ref _wallpaperBakeCts, new CancellationTokenSource());
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
        var cts = _wallpaperBakeCts!;
        var veilColor = VeilBrush.Color;
        var veilOpacity = Math.Clamp(VeilOpacity, 0.0, 1.0);

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                    await Task.Delay(220, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || Volatile.Read(ref _wallpaperBakeVersion) != version)
                    return;

                var baked = BakeWallpaperWithVeil(source, veilColor, veilOpacity);
                if (baked is null) return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (Volatile.Read(ref _wallpaperBakeVersion) != version || !ReferenceEquals(WallpaperImage, source))
                    {
                        baked.Dispose();
                        return;
                    }
                    var prev = _bakedWallpaperImage;
                    _bakedWallpaperImage = baked;
                    OnPropertyChanged(nameof(EffectiveMobileWallpaper));
                    OnPropertyChanged(nameof(ShowDynamicMobileVeil));
                    prev?.Dispose();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        });
    }

    private static WriteableBitmap? BakeWallpaperWithVeil(Bitmap source, Color veilColor, double veilOpacity)
    {
        var size = source.PixelSize;
        if (size.Width <= 0 || size.Height <= 0) return null;

        var format = source.Format ?? Avalonia.Platform.PixelFormats.Bgra8888;
        var isBgra = format == Avalonia.Platform.PixelFormats.Bgra8888;
        var isRgba = format == Avalonia.Platform.PixelFormats.Rgba8888;
        if (!isBgra && !isRgba) return null;

        var wb = new WriteableBitmap(size, source.Dpi, format, Avalonia.Platform.AlphaFormat.Opaque);
        using (var fb = wb.Lock())
        {
            var byteCount = fb.RowBytes * size.Height;
            source.CopyPixels(new Avalonia.PixelRect(size), fb.Address, byteCount, fb.RowBytes);

            var alpha = (int)Math.Round(Math.Clamp(veilOpacity, 0.0, 1.0) * 256.0);
            if (alpha > 0)
            {
                var invAlpha = 256 - alpha;
                var vr = veilColor.R * alpha;
                var vg = veilColor.G * alpha;
                var vb = veilColor.B * alpha;
                var rowBuf = new byte[fb.RowBytes];

                for (var y = 0; y < size.Height; y++)
                {
                    var rowPtr = IntPtr.Add(fb.Address, y * fb.RowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(rowPtr, rowBuf, 0, rowBuf.Length);
                    var limit = size.Width * 4;
                    if (isBgra)
                    {
                        for (var x = 0; x < limit; x += 4)
                        {
                            rowBuf[x] = (byte)((rowBuf[x] * invAlpha + vb) >> 8);
                            rowBuf[x + 1] = (byte)((rowBuf[x + 1] * invAlpha + vg) >> 8);
                            rowBuf[x + 2] = (byte)((rowBuf[x + 2] * invAlpha + vr) >> 8);
                            rowBuf[x + 3] = 255;
                        }
                    }
                    else
                    {
                        for (var x = 0; x < limit; x += 4)
                        {
                            rowBuf[x] = (byte)((rowBuf[x] * invAlpha + vr) >> 8);
                            rowBuf[x + 1] = (byte)((rowBuf[x + 1] * invAlpha + vg) >> 8);
                            rowBuf[x + 2] = (byte)((rowBuf[x + 2] * invAlpha + vb) >> 8);
                            rowBuf[x + 3] = 255;
                        }
                    }
                    System.Runtime.InteropServices.Marshal.Copy(rowBuf, 0, rowPtr, rowBuf.Length);
                }
            }
        }
        return wb;
    }

    private static Bitmap DecodeWallpaperBitmap(string path)
    {
        using var fs = File.OpenRead(path);
        if (OperatingSystem.IsAndroid())
        {
            // 按 720px 宽度封顶解码（叠遮罩并衬于不透明卡片后肉眼无差别，较 1080px 位图与 GPU 纹理内存直降 56%）。
            return Bitmap.DecodeToWidth(fs, 720);
        }

        // 桌面端对大图（> 1MB）按 2560px 宽度封顶解码，既不放大普通小图，也避免 4K/8K 原图占用数十 MB 显存与首帧卡顿。
        return fs.Length > 1024 * 1024
            ? Bitmap.DecodeToWidth(fs, 2560)
            : new Bitmap(fs);
    }

    private void LoadWallpaperInBackground(string path)
    {
        var version = Interlocked.Increment(ref _wallpaperLoadVersion);
        if (Avalonia.Application.Current is null || App.DeferInitialLoad)
        {
            LoadWallpaper(path);
            return;
        }

        _ = Task.Run(() =>
        {
            Bitmap? decoded = null;
            try
            {
                if (File.Exists(path))
                    decoded = DecodeWallpaperBitmap(path);
            }
            catch (Exception)
            {
                // 启动壁纸丢失或损坏时静默回退到磨砂背景
            }

            if (decoded is null) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _wallpaperLoadVersion) != version)
                {
                    decoded.Dispose();
                    return;
                }
                var previous = WallpaperImage;
                WallpaperImage = decoded;
                HasWallpaper = true;
                previous?.Dispose();
            });
        });
    }

    private bool LoadWallpaper(string? path)
    {
        Interlocked.Increment(ref _wallpaperLoadVersion);
        if (string.IsNullOrWhiteSpace(path))
        {
            var previous = WallpaperImage;
            WallpaperImage = null;
            HasWallpaper = false;
            previous?.Dispose();
            return true;
        }
        try
        {
            var next = DecodeWallpaperBitmap(path);
            var previous = WallpaperImage;
            WallpaperImage = next;
            HasWallpaper = true;
            previous?.Dispose();
            return true;
        }
        catch (Exception)
        {
            // 文件丢失/损坏/格式不支持：保留当前状态（初始化阶段本就为 null，
            // 手动换壁纸失败时则按 SetWallpaper 契约保持原有壁纸不变）。
            return false;
        }
    }

    // 滑块拖动会连续触发变更，防抖后再落盘，避免每帧写 settings.json。
    private CancellationTokenSource? _settingsSaveCts;

    private void SaveSettingsDebounced()
    {
        _settingsSaveCts?.Cancel();
        var cts = _settingsSaveCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, cts.Token).ConfigureAwait(false);
                AppSettings.Current.Save();
            }
            catch (OperationCanceledException)
            {
                // 被下一次变更取代，由那一轮负责保存。
            }
        });
    }

    // ---------------- 暴露给视图的状态 ----------------

    public IReadOnlyList<NavItem> NavItems { get; }

    public TodoListViewModel List { get; } = new();

    /// <summary>「计划内 / 作业」的分组方式：0 不分组，1 按来源，2 按课程（持久化在 settings.json）。</summary>
    [ObservableProperty]
    private int _listGroupModeIndex;

    /// <summary>「计划内 / 作业」的排序方式：0 按时间，1 按优先级（持久化在 settings.json）。</summary>
    [ObservableProperty]
    private int _listSortModeIndex;

    /// <summary>分组按钮上的当前值（点击后弹出菜单选择；平台页已单来源隔离，来源分组自动视为无分组）。</summary>
    public string ListGroupButtonText => ListGroupModeIndex switch
    {
        1 when !IsPlatformView => "分组：来源",
        2 => "分组：科目",
        _ => "分组：无",
    };

    /// <summary>排序按钮上的当前值。</summary>
    public string ListSortButtonText => ListSortModeIndex == 1 ? "排序：优先级" : "排序：时间";

    /// <summary>
    /// 把 <see cref="List"/> 上会影响 <see cref="CanShowCourseDetail"/> 的变化转发上来。
    /// <para>
    /// 该属性是跨对象合成（<c>List.ShowCourseList &amp;&amp; List.HasSelectedCourse</c>），
    /// 绑定时只会订阅到 <c>List</c> 这一个属性名——嵌套属性变了不会自动重求值，
    /// 必须显式转发，否则课程详情面板的显隐会滞后一拍。
    /// </para>
    /// </summary>
    private void OnListPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TodoListViewModel.ShowCourseList)
            or nameof(TodoListViewModel.HasSelectedCourse))
        {
            OnPropertyChanged(nameof(CanShowCourseDetail));
            OnPropertyChanged(nameof(HasDetailSelection));
        OnPropertyChanged(nameof(ShowMobileDetailOverlay));
        }

        if (e.PropertyName is nameof(TodoListViewModel.Count)
            or nameof(TodoListViewModel.HasAnyContent))
        {
            RefreshOverviewCards();
        }
    }

    [ObservableProperty]
    private AppState _state = AppState.NeedsLogin;

    [ObservableProperty]
    private NavItem _selectedNav;

    /// <summary>
    /// 选中导航项变化时记下「上一个不是课表的项」。
    /// <para>
    /// <b>必须在变化的那一刻记，不能等 <see cref="OpenTimetable"/></b>：用户点「课表」时
    /// <c>SelectedNav</c> 已经变成课表了，那时再取「上一个」只会拿到课表自己，
    /// 于是关闭时无从恢复（实测栽在这里）。这个钩子在赋值瞬间触发，拿到的才是真正的来路。
    /// </para>
    /// </summary>
    partial void OnSelectedNavChanged(NavItem value)
    {
        if (value?.Key != "timetable") _navBeforeTimetable = value;
        if (value?.Key != "electricity") _navBeforeElectricity = value;
        if (value?.Key != "exam-info") _navBeforeExamInfo = value;
    }

    private NavItem? _navBeforeElectricity;
    private NavItem? _navBeforeExamInfo;

    /// <summary>
    /// 打开课表前选中的导航项；关闭课表时回到它。
    /// <para>
    /// <b>为什么需要它</b>：侧边栏「课表」是导航项，<see cref="OpenTimetable"/> 是靠
    /// <c>SelectedNav.Key == "timetable"</c> 触发的。关闭时只把 <c>TimetableOpen</c> 置回 false
    /// 的话，<c>SelectedNav</c> 仍停在「课表」——列表于是显示一个空的课表筛选，
    /// 看起来就像「按了返回却毫无反应」（实测在 Android 上就栽在这里）。
    /// </para>
    /// </summary>
    private NavItem? _navBeforeTimetable;

    [ObservableProperty]
    private TodoItemViewModel? _selectedItem;

    [ObservableProperty]
    private string _syncStatus = string.Empty;

    /// <summary>首屏列表来自本地缓存时的提示（后台同步完成前保持显示）。</summary>
    [ObservableProperty]
    private string _cacheNote = string.Empty;

    [ObservableProperty]
    private string _statusDetail = string.Empty;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>
    /// 是否正在「用户主动发起的」登录检测。
    /// <para>
    /// 与 <see cref="IsBusy"/> 分开是必要的：自动检测也会长时间占用 <see cref="IsBusy"/>，
    /// 而按钮曾经绑定 <c>!IsBusy</c> 作为可点条件——自动检测一开始按钮就被禁用，
    /// 用户点上去毫无反应（表现为「按钮点不动」）。自动检测属于后台行为，不该禁用按钮。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private bool _isCheckingLogin;

    /// <summary>正在后台自动检测登录态（用于提示文案，不禁用任何东西）。</summary>
    [ObservableProperty]
    private bool _isAutoDetecting;

    /// <summary>登录按钮文案：检测中给出反馈，否则提示可重新检测。</summary>
    public string LoginButtonText => IsCheckingLogin ? "检测中…" : "重新检测登录";

    [ObservableProperty]
    private bool _hasWarnings;

    [ObservableProperty]
    private string _warningText = string.Empty;

    [ObservableProperty]
    private string _loginStatusText = "尚未登录";

    /// <summary>用户名（实名，拿不到时退回占位）。</summary>
    [ObservableProperty]
    private string _userName = "未登录";

    /// <summary>用户副标题：学校 · 学号。</summary>
    [ObservableProperty]
    private string _userSubtitle = string.Empty;

    /// <summary>头像地址；为空时界面显示姓名首字。</summary>
    [ObservableProperty]
    private string? _userAvatarUrl;

    /// <summary>
    /// 已解码的头像位图。
    /// <para>
    /// 不直接把 URL 绑给 <c>Image.Source</c>：那种写法由控件在渲染时才去异步加载位图，
    /// 首帧必然是空的（离屏渲染截图里永远是空白），而且加载失败没有任何反馈。
    /// 这里自己下载并解码，成功后才让界面显示图片；失败则回落到姓名首字。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private Avalonia.Media.Imaging.Bitmap? _userAvatar;

    /// <summary>是否有头像可显示（决定界面用图片还是首字占位）。</summary>
    public bool HasAvatar => UserAvatar is not null;

    /// <summary>无头像时显示的首字。</summary>
    public string UserInitial => string.IsNullOrWhiteSpace(UserName) ? "作" : UserName[..1];

    partial void OnUserAvatarChanged(Avalonia.Media.Imaging.Bitmap? value)
        => OnPropertyChanged(nameof(HasAvatar));

    partial void OnUserNameChanged(string value) => OnPropertyChanged(nameof(UserInitial));

    [ObservableProperty]
    private string _unreadBadge = string.Empty;

    [ObservableProperty]
    private bool _showUnreadBadge;

    /// <summary>是否改用「粘贴 Cookie」兜底登录（扫码窗口不可用时）。</summary>
    [ObservableProperty]
    private bool _showCookieInput;

    /// <summary>
    /// 当前登录提供方："ykt"（雨课堂）/ "chaoxing"（学习通）/
    /// "pigai"（批改网）/ "water"（统一认证）/ null（关闭）。与覆盖层显隐分开，后台登录期间 WebView 继续存活。
    /// </summary>
    [ObservableProperty]
    private string? _loginPageOpen;

    [ObservableProperty]
    private bool _loginBackground;

    public bool LoginOverlayVisible => LoginPageOpen is not null && !LoginBackground;
    public bool LoginHostVisible => LoginPageOpen is not null;
    public double LoginOverlayOffsetX => LoginOverlayVisible ? 0 : -10000;
    public bool YktLoginOpen => LoginPageOpen == "ykt";
    public bool ChaoxingLoginOpen => LoginPageOpen == "chaoxing";
    public bool PigaiLoginOpen => LoginPageOpen == "pigai";
    public bool WaterLoginOpen => LoginPageOpen == "water";
    public bool PigaiPreferWeChat { get; private set; }
    public bool PigaiAutoSubmitCredentials { get; private set; }
    public bool ChaoxingAutoSubmitCredentials { get; private set; }
    public bool LoginBackgroundRequested { get; private set; }

    partial void OnLoginPageOpenChanged(string? value)
    {
        if (value is null) LoginBackground = false;
        OnPropertyChanged(nameof(YktLoginOpen));
        OnPropertyChanged(nameof(ChaoxingLoginOpen));
        OnPropertyChanged(nameof(PigaiLoginOpen));
        OnPropertyChanged(nameof(WaterLoginOpen));
        OnPropertyChanged(nameof(LoginOverlayVisible));
        OnPropertyChanged(nameof(LoginHostVisible));
        OnPropertyChanged(nameof(LoginOverlayOffsetX));
    }

    partial void OnLoginBackgroundChanged(bool value)
    {
        OnPropertyChanged(nameof(LoginOverlayVisible));
        OnPropertyChanged(nameof(LoginOverlayOffsetX));
    }

    private DateTimeOffset _lastLoginOpenAt = DateTimeOffset.MinValue;

    private void OpenLogin(string provider, bool background)
    {
        // 防连点：同类登录覆盖层已打开或 350ms 内重复触发时直接忽略，避免 Android 原生 WebView 反复重建卡死。
        var now = DateTimeOffset.UtcNow;
        if (string.Equals(LoginPageOpen, provider, StringComparison.Ordinal)
            && LoginBackground == (background && OperatingSystem.IsWindows()))
            return;
        if ((now - _lastLoginOpenAt).TotalMilliseconds < 350 && LoginPageOpen is not null)
            return;
        _lastLoginOpenAt = now;

        _loginCts?.Cancel();
        LoginBackgroundRequested = background && OperatingSystem.IsWindows();
        LoginBackground = provider == "water"
            ? background && WaterPageGate?.HasCompletedNavigation == true
            : LoginBackgroundRequested;
        LoginPageOpen = provider;
    }

    public void OpenYktLogin() => OpenLogin("ykt", background: false);

    public void OpenWaterLogin() => OpenLogin("water", background: false);

    public void OpenChaoxingLogin(bool background = false)
    {
        ChaoxingAutoSubmitCredentials = background;
        OpenLogin("chaoxing", background);
    }

    public void OpenPigaiLogin()
    {
        PigaiPreferWeChat = false;
        PigaiAutoSubmitCredentials = false;
        OpenLogin("pigai", background: false);
    }

    public void ShowManualLogin(string provider, string message)
    {
        if (LoginPageOpen != provider) return;
        LoginBackground = false;
        switch (provider)
        {
            case "ykt": LoginStatusText = message; break;
            case "chaoxing": ChaoxingStatusText = message; break;
            case "pigai": PigaiStatusText = message; break;
            case "water": Water.StatusMessage = message; break;
            case "jw": JwLoginStatusMessage = message; break;
        }
    }

    [RelayCommand]
    private Task SaveJwCredentialsAsync() => JwCredential.SaveAsync();

    [RelayCommand]
    private async Task ClearJwCredentialsAsync()
    {
        JwKeepAlive.Stop();
        await JwCredential.ClearAsync().ConfigureAwait(true);
        await new JwSessionStore().ClearAsync().ConfigureAwait(true);
        JwSessionStatus = "教务系统：未保存登录状态";
        ShowToast("已清除教务凭据与登录状态");
    }

    private async Task<bool> EnsureJwUrlReadyForLoginAsync()
    {
        var input = (JwLoginUrlInput ?? string.Empty).Trim();
        if (input.Length > 0 && !string.Equals(input, _jwProfile.LoginUrl, StringComparison.Ordinal))
            await SaveJwLoginUrlAsync().ConfigureAwait(true);
        if (PlatformUrlValidator.TryGetSafeWebUri(JwEffectiveLoginUrl, out _))
            return true;
        TimetableStatus = "请先填写并保存有效的教务系统登录页网址（https://…）。";
        ShowToast("请先填写教务系统登录页网址");
        return false;
    }

    [RelayCommand]
    private async Task OpenJwLoginAsync()
    {
        if (!await EnsureJwUrlReadyForLoginAsync().ConfigureAwait(true)) return;
        JwAutoSubmitCredentials = false;
        JwLoginStatusMessage = JwCredential.HasCredential
            ? "已保存教务凭据，加载完成后将自动填充学号与密码。"
            : "请在下方页面登录教务系统，成功后将自动保存会话并保活。";
        OpenLogin("jw", background: false);
    }

    [RelayCommand]
    private async Task OpenJwCredentialLoginAsync()
    {
        if (!await EnsureJwUrlReadyForLoginAsync().ConfigureAwait(true)) return;
        if (!await JwCredential.SaveAsync().ConfigureAwait(true)) return;
        JwAutoSubmitCredentials = true;
        JwLoginStatusMessage = "正在打开教务登录页并尝试凭据自动登录…";
        OpenLogin("jw", background: false);
    }

    /// <summary>教务登录 WebView 确认已登录后回写会话状态、启动保活并关闭登录层。</summary>
    public async Task CompleteJwLoginAsync(Uri? currentUri, bool sessionSaved)
    {
        var targetUrl = JwEffectiveLoginUrl;
        if (!string.IsNullOrWhiteSpace(targetUrl))
            await RememberVerifiedJwUrlAsync(targetUrl).ConfigureAwait(true);

        if (sessionSaved)
        {
            JwSessionStatus = "教务系统：登录状态有效（已加密保存并保活）";
            JwKeepAlive.Start(targetUrl, probeImmediately: false);
        }
        else if (OperatingSystem.IsAndroid())
        {
            JwSessionStatus = "教务系统：已在应用内 WebView 登录";
        }
        else
        {
            JwSessionStatus = currentUri is not null
                ? "教务系统：已确认登录（未检测到 JSESSIONID，请按需在导入页复核）"
                : "教务系统：已确认登录";
        }

        if (LoginPageOpen == "jw")
            CloseLoginPage();
        ShowToast("教务系统登录成功");
    }

    [RelayCommand]
    private Task SaveChaoxingCredentialsAsync() => ChaoxingCredential.SaveAsync();

    [RelayCommand]
    private Task ClearChaoxingCredentialsAsync() => ChaoxingCredential.ClearAsync();

    [RelayCommand]
    private async Task OpenChaoxingCredentialLoginAsync()
    {
        if (!await ChaoxingCredential.SaveAsync().ConfigureAwait(true)) return;
        ChaoxingStatusText = "正在静默登录…";
        var result = await ChaoxingDirectLoginService.LoginAsync(
            ChaoxingCredential.AccountInput, ChaoxingCredential.PasswordInput).ConfigureAwait(true);
        if (result.Success)
        {
            ChaoxingStatusText = result.Message;
            await RestoreChaoxingAsync().ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            return;
        }

        ChaoxingStatusText = OperatingSystem.IsWindows()
            ? $"{result.Message} 正在后台尝试官方登录页…"
            : result.Message;
        OpenChaoxingLogin(background: true);
    }

    [RelayCommand]
    private Task SavePigaiCredentialsAsync() => PigaiCredential.SaveAsync();

    [RelayCommand]
    private Task ClearPigaiCredentialsAsync() => PigaiCredential.ClearAsync();

    [RelayCommand]
    private async Task OpenPigaiCredentialLoginAsync()
    {
        if (!await PigaiCredential.SaveAsync().ConfigureAwait(true)) return;
        PigaiStatusText = "正在静默登录…";
        var result = await PigaiDirectLoginService.LoginAsync(
            PigaiCredential.AccountInput, PigaiCredential.PasswordInput).ConfigureAwait(true);
        if (result.Success)
        {
            PigaiStatusText = result.Message;
            await RestorePigaiAsync().ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            return;
        }

        PigaiStatusText = OperatingSystem.IsWindows()
            ? $"{result.Message} 正在后台尝试官方登录页…"
            : result.Message;
        PigaiPreferWeChat = false;
        PigaiAutoSubmitCredentials = true;
        OpenLogin("pigai", background: true);
    }

    [RelayCommand]
    private void OpenPigaiWeChatLogin()
    {
        PigaiPreferWeChat = true;
        PigaiAutoSubmitCredentials = false;
        PigaiStatusText = "请在打开的页面中点击“微信授权登录”，再在微信中允许授权…";
        OpenLogin("pigai", background: false);
    }

    /// <summary>取消登录等待并关闭覆盖层；已加载页面仅在成功或用户取消时丢弃。</summary>
    public void CloseLoginPage()
    {
        _loginCts?.Cancel();
        _waterQueryCts?.Cancel();
        LoginBackground = false;
        LoginBackgroundRequested = false;
        LoginPageOpen = null;
        PigaiPreferWeChat = false;
        PigaiAutoSubmitCredentials = false;
        ChaoxingAutoSubmitCredentials = false;
        // 用户在网页加载中途取消返回时，恢复真实登录状态文案，避免设置页长期残留「正在打开…登录页」。
        if (LoginStatusText.StartsWith("正在打开", StringComparison.Ordinal)
            || LoginStatusText.StartsWith("正在检测", StringComparison.Ordinal)
            || LoginStatusText.StartsWith("正在等待", StringComparison.Ordinal)
            || LoginStatusText.StartsWith("请在上方", StringComparison.Ordinal))
        {
            LoginStatusText = _api is not null ? "已登录" : "未登录";
        }
    }

    /// <summary>雨课堂登录态失效时的提示（列表顶部横幅）。</summary>
    [ObservableProperty]
    private string _authWarning = string.Empty;

    /// <summary>是否还没有雨课堂账号（列表显示「去登录」引导）。</summary>
    public bool NoYktAccount => _api is null;

    /// <summary>会话/API 实例变化后刷新「去登录」引导的可见性。</summary>
    private void NotifyAccountChanged()
    {
        OnPropertyChanged(nameof(NoYktAccount));
        YktPpt.BindApi(_api);
    }

    /// <summary>打开设置页并切到「账号」选项卡（移动端直达学习平台与校园账号页）。</summary>
    public void OpenAccountSettings()
    {
        ExitSearchForNavigation();
        CloseDetail();
        SettingsTabIndex = 1;
        CurrentMobileSettingsPage = MobileSettingsPage.PlatformAccounts;
        SettingsOpen = true;
        TimetableOpen = false;
        ExamInfoOpen = false;
        YktPptOpen = false;
        ElectricityOpen = false;
        JwImportOpen = false;
        DrawerOpen = false;
        NotifySettingsHubSummaries();
    }

    // ---------------- 学习通（超星） ----------------

    // ---------------- 批改网（pigai.org） ----------------

    private readonly PigaiSessionStore _pigaiStore = new();

    /// <summary>当前批改网会话的整条 Cookie（同步用）。null = 未登录。</summary>
    private string? _pigaiCookie;

    [ObservableProperty]
    private string _pigaiStatusText = "未登录";

    /// <summary>是否已有批改网登录态。</summary>
    [ObservableProperty]
    private bool _hasPigaiSession;

    /// <summary>登录成功：保存批改网会话并关闭登录覆盖层。</summary>
    public async Task AdoptPigaiSessionAsync(PigaiSessionFile session)
    {
        PigaiLoginService.Log($"adopt: 保存会话 account={session.Account}");
        await _pigaiStore.SaveAsync(session).ConfigureAwait(true);
        _pigaiCookie = session.CookieHeader;
        HasPigaiSession = true;
        PigaiStatusText = $"已登录（{session.Account} · {session.SavedAt:MM-dd HH:mm}）";
        LoginBackground = false;
        LoginBackgroundRequested = false;
        PigaiPreferWeChat = false;
        PigaiAutoSubmitCredentials = false;
        LoginPageOpen = null;
        NotifyAccountChanged();
        ScheduleCloudPushRegistrationSync();
        // 登录成功顺手同步一次，让未完成作文立刻出现在列表里。
        await RefreshAsync().ConfigureAwait(true);
        PigaiLoginService.Log($"adopt: 同步完成 State={State} SyncStatus={SyncStatus}");
    }

    /// <summary>退出批改网：清本地会话文件，并尽力清掉 WebView 里的 pigai Cookie。</summary>
    public async Task LogoutPigaiAsync()
    {
        await _pigaiStore.ClearAsync().ConfigureAwait(true);
        _pigaiCookie = null;
        HasPigaiSession = false;
        PigaiStatusText = "未登录";

        // 必须清批改网自己的 WebView：三个登录页共用同一个 Cookie 存储，
        // 只删会话文件的话，重新打开登录页会被自动捕获立刻接管回来。
        try
        {
            await PigaiLoginService.ClearCookiesAsync(PigaiWebViewAccessor?.Invoke()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            PigaiStatusText = $"已退出登录（但 WebView Cookie 未清干净：{ex.Message}）";
        }

        // 条目本身也要从列表与缓存里移除：自动同步在三个来源都为空时直接跳过，
        // 不会再用空结果覆盖列表，不清就会永久残留（重启也在）。
        await PurgeSourceItemsAsync("hw-pg-").ConfigureAwait(true);
    }

    /// <summary>启动时恢复批改网登录态的状态行。</summary>
    private async Task RestorePigaiAsync()
    {
        var saved = await _pigaiStore.LoadAsync().ConfigureAwait(true);
        PigaiLoginService.Log($"restore: 会话文件={_pigaiStore.Location} 读到={saved is not null}");
        if (saved is { HasValue: true })
        {
            _pigaiCookie = saved.CookieHeader;
            HasPigaiSession = true;
            PigaiStatusText = $"已登录（{saved.Account} · {saved.SavedAt:MM-dd HH:mm}）";
        }
    }

    // ---------------- 学习通（超星） ----------------

    private readonly ChaoxingSessionStore _chaoxingStore = new();

    /// <summary>当前学习通会话的整条 Cookie（同步用）。null = 未登录。</summary>
    private string? _chaoxingCookie;

    [ObservableProperty]
    private string _chaoxingStatusText = "未登录";

    /// <summary>是否已有学习通登录态。</summary>
    [ObservableProperty]
    private bool _hasChaoxingSession;

    /// <summary>登录成功：保存学习通会话并关闭登录覆盖层。</summary>
    public async Task AdoptChaoxingSessionAsync(ChaoxingSessionFile session)
    {
        await _chaoxingStore.SaveAsync(session).ConfigureAwait(true);
        _chaoxingCookie = session.CookieHeader;
        ChaoxingMaterials.BindCookie(_chaoxingCookie);
        HasChaoxingSession = true;
        ChaoxingStatusText = $"已登录（uid {session.Uid} · {session.SavedAt:MM-dd HH:mm}）";
        LoginBackground = false;
        LoginBackgroundRequested = false;
        ChaoxingAutoSubmitCredentials = false;
        LoginPageOpen = null;
        NotifyAccountChanged();
        ScheduleCloudPushRegistrationSync();
        // 登录成功顺手同步一次，让学习通作业立刻出现在列表里。
        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>退出学习通：清本地会话文件，并尽力清掉 WebView 里的 chaoxing Cookie。</summary>
    public async Task LogoutChaoxingAsync()
    {
        // 不用 async void：SettingsView 只在点击时 await 一次即可，
        // async void 会让这里的 IO / CookieManager 异常无法被调用方捕获，
        // 逃逸到 UI 线程后直接终止进程（本应用没有全局 UI 异常处理器）。
        await _chaoxingStore.ClearAsync().ConfigureAwait(true);
        _chaoxingCookie = null;
        ChaoxingMaterials.BindCookie(null);
        HasChaoxingSession = false;
        ChaoxingStatusText = "未登录";

        // 必须清学习通自己的 WebView，不能用 WebViewAccessor（那个指向雨课堂的
        // LoginWebView）。两个登录页共用同一个 WebView2 Cookie 存储：只删会话文件
        // 而留着超星 cookie 的话，重新打开登录页会被 TryCaptureAsync 立刻接管回来，
        // 等于退出登录没生效——正是雨课堂路径在 LogoutAsync 里专门注释警告过的坑。
        try
        {
            await ChaoxingLoginService.ClearCookiesAsync(ChaoxingWebViewAccessor?.Invoke()).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // 清 Cookie 失败不影响已经清掉的本地会话；如实告知而不是静默。
            ChaoxingStatusText = $"已退出登录（但 WebView Cookie 未清干净：{ex.Message}）";
        }

        await PurgeSourceItemsAsync("hw-cx-").ConfigureAwait(true);
    }

    /// <summary>启动时恢复学习通登录态的状态行。</summary>
    private async Task RestoreChaoxingAsync()
    {
        var saved = await _chaoxingStore.LoadAsync().ConfigureAwait(true);
        if (saved is { HasValue: true })
        {
            _chaoxingCookie = saved.CookieHeader;
            ChaoxingMaterials.BindCookie(_chaoxingCookie);
            HasChaoxingSession = true;
            ChaoxingStatusText = $"已登录（uid {saved.Uid} · {saved.SavedAt:MM-dd HH:mm}）";
        }
    }

    public void OpenElectricity()
    {
        ExitSearchForNavigation();
        CloseDetail();
        SettingsOpen = false;
        TimetableOpen = false;
        ExamInfoOpen = false;
        YktPptOpen = false;
        JwImportOpen = false;
        ElectricityOpen = true;
    }

    [RelayCommand]
    private void CloseElectricity()
    {
        var restore = _navBeforeElectricity;
        _navBeforeElectricity = null;
        if (restore is not null && !ReferenceEquals(restore, SelectedNav)) SelectedNav = restore;
        else if (SelectedNav?.Key == "electricity") SelectedNav = NavItems[0];

        CancelWaterQuery();
        ElectricityOpen = false;
        OnNavChanged();
    }

    [RelayCommand]
    private async Task RefreshElectricityAsync()
    {
        var rooms = await RefreshElectricityCoreAsync(CancellationToken.None).ConfigureAwait(true);
        if (rooms is not null)
            await ElectricityReminder.ObserveAsync(rooms).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task SaveElectricityAccountAsync() => Electricity.SaveAccountAsync();

    [RelayCommand]
    private async Task RefreshWaterAsync()
    {
        if (Water.IsLoading) return;
        var cts = new CancellationTokenSource();
        _waterQueryCts = cts;
        Water.IsLoading = true;
        if (!WaterLoginOpen && !OperatingSystem.IsWindows()) OpenWaterLogin();
        var silent = OperatingSystem.IsWindows() && !WaterLoginOpen;
        if (silent) OpenLogin("water", background: true);
        else LoginBackground = false;
        try
        {
            Avalonia.Controls.NativeWebView? webView = null;
            for (var i = 0; i < 150 && webView?.AdapterInfo is null; i++)
            {
                webView = WaterWebViewAccessor?.Invoke();
                if (webView?.AdapterInfo is null) await Task.Delay(100, cts.Token).ConfigureAwait(true);
            }
            if (webView?.AdapterInfo is null)
            {
                if (silent) OpenWaterLogin();
                Water.StatusMessage = "统一认证页面尚未就绪，请稍后重试";
                return;
            }

            var progress = new Progress<string>(message => Water.StatusMessage = message);
            var navigate = WaterPageGate?.HasCompletedNavigation != true;
            if (navigate)
            {
                Water.StatusMessage = "正在恢复统一认证登录状态…";
                await WaterSessionService.RestoreAsync(webView).ConfigureAwait(true);
            }
            var includeHistory = Water.ShowHistory;
            IReadOnlyList<WaterBill>? bills;
            try
            {
                bills = await WaterService.WaitForLatestAsync(
                    webView, progress,
                    timeout: silent ? TimeSpan.FromSeconds(45) : null,
                    account: _waterCredential?.Account,
                    password: _waterCredential?.Password,
                    navigate: navigate,
                    semesterStart: Services.Timetable.ParseDate(AppSettings.Current.TermStartDate),
                    semesterEnd: null,
                    pageGate: WaterPageGate,
                    includeHistory: includeHistory,
                    ct: cts.Token).ConfigureAwait(true);
            }
            catch (Exception) when (silent && !cts.IsCancellationRequested)
            {
                bills = null;
            }

            if (bills is null && silent && !cts.IsCancellationRequested)
            {
                OpenLogin("water", background: false);
                Water.StatusMessage = "后台获取未完成，请在统一认证页面手动登录…";
                bills = await WaterService.WaitForLatestAsync(
                    webView, progress,
                    account: _waterCredential?.Account,
                    password: _waterCredential?.Password,
                    navigate: false,
                    semesterStart: Services.Timetable.ParseDate(AppSettings.Current.TermStartDate),
                    semesterEnd: null,
                    pageGate: WaterPageGate,
                    includeHistory: includeHistory,
                    ct: cts.Token).ConfigureAwait(true);
            }

            if (bills is null)
            {
                Water.StatusMessage = "水费查询失败，已保留上次数据，请重试";
                return;
            }

            if (await WaterSessionService.SaveAsync(webView).ConfigureAwait(true))
            {
                WaterCredentialStatus = "登录状态已加密保存，主动查询时在后台恢复";
                OnCampusPortalSessionSaved();
            }
            await Water.SaveAsync(bills, cts.Token, includeHistory).ConfigureAwait(true);
            Water.StatusMessage = includeHistory
                ? $"已缓存 {Water.LatestBills.Count} 条当期账单和 {Water.MonthlyHistoryGroups.Count} 个月历史水费"
                : Water.HasData
                    ? $"已更新当期账单，合计 {Water.TotalFee:F2} 元（人均 {Water.PerPersonTotalFee:F2} 元）"
                    : "本学期暂无水费账单";
            if (WaterLoginOpen)
            {
                CloseLoginPage();
                OpenElectricity();
            }
        }
        catch (OperationCanceledException)
        {
            Water.StatusMessage = "已取消水费查询，保留上次数据";
        }
        catch (Exception ex)
        {
            Water.StatusMessage = $"水费查询失败：{ex.Message}，已保留上次数据";
        }
        finally
        {
            LoginBackground = false;
            Water.IsLoading = false;
            _waterQueryCts = null;
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void CancelWaterQuery()
    {
        _waterQueryCts?.Cancel();
        if (LoginBackground && WaterLoginOpen) CloseLoginPage();
        else LoginBackground = false;
    }

    private async Task<IReadOnlyList<ElectricityRoom>?> RefreshElectricityCoreAsync(CancellationToken ct)
    {
        return await Dispatcher.UIThread
            .InvokeAsync(async () =>
            {
                var success = await Electricity.RefreshAsync(ct).ConfigureAwait(true);
                return success ? (IReadOnlyList<ElectricityRoom>)Electricity.Rooms.ToList() : null;
            })
            .ConfigureAwait(false);
    }

    private async Task RestartElectricityReminderAsync(bool accountChanged)
    {
        await ElectricityReminder.StopAsync().ConfigureAwait(true);
        if (accountChanged)
            await ElectricityReminder.ResetBaselineAsync().ConfigureAwait(true);

        if (!App.DeferInitialLoad && State == AppState.Ready
            && !string.IsNullOrWhiteSpace(Electricity.Account))
        {
            await ElectricityReminder.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
        }
    }

    /// <summary>收集当前学期课表里的去重课程名，供学习通智能筛选活跃课程使用（读不可变快照，线程安全）。</summary>
    private IReadOnlyList<string> GetCurrentTermTimetableCourseNames()
    {
        var snapshot = _scheduleSnapshot;
        var items = Services.Timetable.ForTerm(snapshot.Items, CurrentTerm);
        return items
            .Select(i => i.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>打开课程表（按当前日期定位到本周）。</summary>
    public void OpenTimetable()
    {
        ExitSearchForNavigation();
        CloseDetail();
        SettingsOpen = false;
        ElectricityOpen = false;
        ExamInfoOpen = false;
        YktPptOpen = false;
        JwImportOpen = false;
        GotoCurrentTimetableWeek();
        TimetableOpen = true;
    }

    public void OpenExamInfo()
    {
        ExitSearchForNavigation();
        CloseDetail();
        SelectedNav = NavItems.First(item => item.Key == "exam-info");
        SettingsOpen = false;
        ElectricityOpen = false;
        TimetableOpen = false;
        YktPptOpen = false;
        JwImportOpen = false;
        ExamInfoOpen = true;
    }

    public void CloseExamInfo()
    {
        _navBeforeExamInfo = null;
        ExamInfoOpen = false;
        TimetableOpen = false;
        SettingsOpen = false;
        ElectricityOpen = false;
        YktPptOpen = false;
        JwImportOpen = false;
        SelectedNav = NavItems.FirstOrDefault(item => item.Key == "myday") ?? NavItems[0];
        OnNavChanged();
    }

    /// <summary>
    /// 关闭课表，回到打开它之前的那个列表。
    /// <para>
    /// 必须一并把 <c>SelectedNav</c> 从「课表」挪走：只关页面的话列表会停在一个空的课表筛选上，
    /// 用户看到的是「按了返回/关闭却什么都没变」。
    /// </para>
    /// </summary>
    public void CloseTimetable()
    {
        var restore = _navBeforeTimetable;
        _navBeforeTimetable = null;

        // 先切导航项再关页面。这里必须真的把 SelectedNav 从「课表」挪走：
        // 下面的 OnNavChanged 看到 key == "timetable" 就会**重新把课表打开**，
        // 于是「关闭」表现为毫无反应（实测栽在这里）。
        if (restore is not null && !ReferenceEquals(restore, SelectedNav)) SelectedNav = restore;
        else if (SelectedNav?.Key == "timetable")
        {
            // 没记录到来路（例如直接落在课表页）→ 退回第一个列表，别停在课表上。
            SelectedNav = NavItems[0];
        }

        TimetableOpen = false;
        TimetableStatus = string.Empty;
        OnNavChanged();
    }

    /// <summary>周次加减（1 基，夹在 1..<see cref="Services.Timetable.MaxWeek"/>）。</summary>
    public void ShiftTimetableWeek(int delta)
    {
        var next = Math.Clamp(Timetable.WeekNumber + delta, 1, Services.Timetable.MaxWeek);
        if (next == Timetable.WeekNumber) return;
        Timetable.WeekNumber = next;
    }

    /// <summary>跳到当前日期所在的周（未配置学期第一周时回到第 1 周）。</summary>
    public void GotoCurrentTimetableWeek()
    {
        var week = Services.Timetable.ComputeWeekNumber(
            DateTime.Now.ToString("yyyy-MM-dd"), CurrentTermStartDate);
        var target = Math.Clamp(week ?? 1, 1, Services.Timetable.MaxWeek);

        // 已经显示同一周且网格有数据时直接复用，避免每次切到课表都把整张网格重建两遍。
        if (Timetable.WeekNumber == target && Timetable.DayHeaders.Count > 0) return;

        var previous = Timetable.WeekNumber;
        Timetable.WeekNumber = target;

        // 周次不变但还没有表头，说明是首次进入且默认周次恰好相同；
        // 这时赋值不会触发 OnWeekNumberChanged，必须显式重建一次。
        if (previous == target) RebuildTimetable();
    }

    /// <summary>
    /// 按当前周次重建网格。
    /// <para>
    /// 未配置「学期第一周」时不编造日期，只按周次展示——见 <see cref="TimetableViewModels.Rebuild"/>。
    /// </para>
    /// </summary>
    /// <summary>当前查看周次正在生效的时间表名称（有多套时间表时便于核对）。</summary>
    public string ActiveWeekPeriodScheduleName =>
        Services.Timetable.ResolveProfileForWeek(_scheduleFile.PeriodSchedules, Timetable.WeekNumber)?.Name ?? "标准作息";

    private void RebuildTimetable()
    {
        Timetable.Rebuild(
            Services.Timetable.ForTerm(_scheduleFile.Items, AppSettings.ResolveDisplayTerm(AppSettings.Current.Term)),
            Timetable.WeekNumber, CurrentTermStartDate,
            _scheduleFile.PeriodSchedules, _scheduleFile.Periods, IsDark,
            // 没设学期第一周时按「本周为第 1 周」估算日期，至少能预览这周的课；
            // 提示条仍会显示，说明这是估算值。
            estimatedAnchor: CurrentTermStartDate is null,
            overrides: _scheduleFile.Overrides);
        OnPropertyChanged(nameof(ActiveWeekPeriodScheduleName));
    }

    /// <summary>学期第一周周一（yyyy-MM-dd）；未配置返回 null。</summary>
    private static string? CurrentTermStartDate =>
        string.IsNullOrWhiteSpace(AppSettings.Current.TermStartDate) ? null : AppSettings.Current.TermStartDate;

    /// <summary>课表条目数（导航角标用）。</summary>
    public int ScheduleItemCount => _scheduleFile.Items.Count;

    /// <summary>
    /// 节次时间表编辑器（设置 → 课表）。
    /// <para>
    /// 时间表是周视图、待办、提醒三处时间的唯一来源，所以校验与落盘都放在
    /// <see cref="SavePeriods"/> 里统一把关：**先校验、再落盘**，非法就抛出具体原因。
    /// </para>
    /// </summary>
    public PeriodsEditorViewModel PeriodsEditor { get; } = new();

    /// <summary>
    /// 保存节次时间表（由编辑器在校验通过后调用）。
    /// <para>
    /// 会再校验一次：编辑器那条路径可能被绕过（以后的批量导入、脚本），
    /// 而写坏时间表会让**整张课表的时间全错**，这道关不能只放在界面层。
    /// </para>
    /// </summary>
    /// <returns>给用户看的结果文案。</returns>
    private async Task<string> SavePeriodsAsync(IReadOnlyList<PeriodSlot> periods)
    {
        Services.Timetable.ValidatePeriods(periods);
        var normalized = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        normalized[0].Periods = Services.Timetable.ClonePeriods(periods);
        return await SavePeriodSchedulesAsync(normalized).ConfigureAwait(true);
    }

    /// <summary>保存全部多套命名时间表（按周启用），重算课表时间、刷新周视图/今日课并落盘。</summary>
    private async Task<string> SavePeriodSchedulesAsync(IReadOnlyList<PeriodScheduleProfile> profiles)
    {
        Services.Timetable.ValidatePeriodSchedules(profiles);

        _scheduleFile.PeriodSchedules = Services.Timetable.NormalizePeriodSchedules(profiles, _scheduleFile.Periods);
        _scheduleFile.Periods = Services.Timetable.ClonePeriods(
            Services.Timetable.GetDefaultPeriods(_scheduleFile.PeriodSchedules, _scheduleFile.Periods));

        // 时间表变了，按每门课的起始周 + 星期 + 教室重算兜底起止时间，避免课块与导出残留旧时间。
        foreach (var item in _scheduleFile.Items)
        {
            var time = Services.Timetable.ResolveSessionTime(
                item, item.StartWeek, _scheduleFile.PeriodSchedules, _scheduleFile.Periods);
            item.StartTime = time.StartTime;
            item.EndTime = time.EndTime;
        }

        UpdateScheduleSnapshot();
        RebuildTimetable();
        RefreshTodayClasses();
        RefreshBackgroundReminders();
        NotifyHomeWidgetsDirty();

        try
        {
            await _scheduleStore.SaveAsync(_scheduleFile).ConfigureAwait(true);
            // 仅修改作息时间表时只同步作息，避免空课表设备反写覆盖云端课程
            EnqueueCloudScheduleUpsert(includeCourses: false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"写入课表文件失败（改动只在本次运行内有效）：{ex.Message}", ex);
        }

        return _scheduleFile.PeriodSchedules.Count == 1
            ? $"时间表已保存：共 {_scheduleFile.Periods.Count} 节。"
            : $"已保存 {_scheduleFile.PeriodSchedules.Count} 套时间表，将按教室、星期与周次自动匹配生效。";
    }

    private async Task LoadCredentialsAsync()
    {
        _waterCredential = await _waterCredentialStore.LoadAsync().ConfigureAwait(true);
        var waterSession = await _waterSessionStore.LoadAsync().ConfigureAwait(true);
        if (_waterCredential is not null)
        {
            WaterAccountInput = _waterCredential.Account;
            WaterPasswordInput = _waterCredential.Password;
            WaterCredentialStatus = waterSession is null
                ? $"凭据已加密保存（{_waterCredential.SavedAt:MM-dd HH:mm}）"
                : "凭据与登录状态均已加密保存";
        }
        else if (waterSession is not null)
        {
            WaterCredentialStatus = "登录状态已加密保存，主动查询时在后台恢复";
        }
        await ChaoxingCredential.LoadAsync().ConfigureAwait(true);
        await PigaiCredential.LoadAsync().ConfigureAwait(true);
        await JwCredential.LoadAsync().ConfigureAwait(true);
        OnPropertyChanged(nameof(HasWaterCredentials));
    }

    private static Task<CredentialFile> SaveCredentialCoreAsync(
        CredentialStore store, string account, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password))
            throw new ArgumentException("学号和密码都不能为空");
        var file = new CredentialFile { Account = account.Trim(), Password = password };
        return store.SaveAsync(file, ct).ContinueWith(
            _ => file, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    [RelayCommand]
    private async Task SaveWaterCredentialsAsync()
    {
        try
        {
            _waterCredential = await SaveCredentialCoreAsync(
                    _waterCredentialStore, WaterAccountInput, WaterPasswordInput)
                .ConfigureAwait(true);
            WaterCredentialStatus = "凭据已加密保存";
            OnPropertyChanged(nameof(HasWaterCredentials));
        }
        catch (Exception ex)
        {
            WaterCredentialStatus = $"保存失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ClearWaterCredentialsAsync()
    {
        PortalKeepAlive.Stop();
        PortalSessionStatus = "信息门户：未保存登录状态";
        await _waterCredentialStore.ClearAsync().ConfigureAwait(true);
        await _waterSessionStore.ClearAsync().ConfigureAwait(true);
        _waterCredential = null;
        WaterAccountInput = string.Empty;
        WaterPasswordInput = string.Empty;
        WaterCredentialStatus = "已清除凭据与登录状态";
        OnPropertyChanged(nameof(HasWaterCredentials));
    }

    [RelayCommand]
    private async Task OpenWaterLoginAsync()
    {
        OpenWaterLogin();
        await RefreshWaterAsync().ConfigureAwait(true);
    }

    /// <summary>打开课表导入页（默认进入全国高校索引，同时支持手动输入教务网址、WakeUp 与 ICS 兜底）。</summary>
    public void OpenJwImport()
    {
        JwImportForExam = false;
        JwImportForGrades = false;
        PrepareSchoolIndexForImport();
        JwImportOpen = true;
        TimetableStatus = string.Empty;
    }

    public void OpenExamInfoImport()
    {
        JwImportForExam = true;
        JwImportForGrades = false;
        if (HasJwProfile)
            ActivateDirectJwWebSession(JwEffectiveLoginUrl);
        else
            PrepareSchoolIndexForImport();
        JwImportOpen = true;
        TimetableStatus = string.Empty;
    }

    public void OpenGradeInfoImport()
    {
        JwImportForExam = false;
        JwImportForGrades = true;
        if (HasJwProfile)
            ActivateDirectJwWebSession(JwEffectiveLoginUrl);
        else
            PrepareSchoolIndexForImport();
        JwImportOpen = true;
        TimetableStatus = string.Empty;
    }

    [ObservableProperty]
    private bool _jwImportForExam;

    [ObservableProperty]
    private bool _jwImportForGrades;

    public bool IsJwImportForTimetable => !JwImportForExam && !JwImportForGrades;
    public string JwImportTitle => JwImportForGrades ? "获取成绩与学分" : JwImportForExam ? "获取教务考试信息" : "导入教务课表";
    public string JwImportDescription => JwImportForGrades
        ? "支持正方自动读取与强智/树维/URP/金智/任意教务成绩单表格识别；登录进入成绩查询页后点悬浮球即可抓取"
        : JwImportForExam
            ? "支持正方自动读取与强智/树维/URP/金智/任意教务考试安排表识别；登录进入考试查询页后点悬浮球即可抓取"
            : ShowSchoolIndexPicker
                ? "按高校名称搜索并调用开源适配库一键导入，或自行输入本校教务系统网址自动识别兜底"
                : HasActiveSchoolAdapter
                    ? $"已选高校适配：{ActiveSchoolAdapterHeader}；登录进入课表页后点窗口右下角按钮或下方按钮执行导入"
                    : "教务窗口已打开；支持正方 / 强智 / 树维 / URP / 青果 / 金智自动识别，也支持自定义 JS 脚本";
    public string JwImportGuide => JwImportForGrades
        ? "在教务窗口里完成登录并进入「成绩查询 / 全部成绩」页面，然后点窗口右下角「一键读取成绩单」悬浮球（或下方按钮）；正方教务会自动翻页统计，其它教务会自动按表头语义识别表格。"
        : JwImportForExam
            ? "在教务窗口里完成登录并进入「考试安排 / 考试信息查询」页面，然后点窗口右下角「一键读取考试信息」悬浮球（或下方按钮）；支持主流及任意教务 HTML 表格识别。"
            : "在教务窗口里完成登录并进入课表查询页，然后：\n① 点窗口右下角的「一键获取课表」（自动识别主流教务）；\n② 或回到这里点「抓取当前页课表」，也可用下方 WakeUp / ICS / JS 脚本导入。";
    public string JwFetchButtonText => JwImportForGrades ? "读取成绩与学分" : JwImportForExam ? "读取考试信息" : "抓取当前页课表";
    public string JwReturnButtonText => JwImportForGrades ? "返回学分与成绩" : JwImportForExam ? "返回考试信息" : "返回课表";

    partial void OnJwImportForExamChanged(bool value) => NotifyJwImportModeChanged();
    partial void OnJwImportForGradesChanged(bool value) => NotifyJwImportModeChanged();

    private void NotifyJwImportModeChanged()
    {
        OnPropertyChanged(nameof(IsJwImportForTimetable));
        OnPropertyChanged(nameof(JwImportTitle));
        OnPropertyChanged(nameof(JwImportDescription));
        OnPropertyChanged(nameof(JwImportGuide));
        OnPropertyChanged(nameof(JwFetchButtonText));
        OnPropertyChanged(nameof(JwReturnButtonText));
    }

    /// <summary>教务导入页是否打开。</summary>
    [ObservableProperty]
    private bool _jwImportOpen;

    private CancellationTokenSource? _examFetchCts;

    /// <summary>关闭教务导入页。</summary>
    public void CloseJwImport()
    {
        _examFetchCts?.Cancel();
        JwWebSessionActive = false;
        JwImportOpen = false;
        JwDialogAccessor = null;
    }

    /// <summary>
    /// 教务页弹窗的访问器（由 <see cref="Views.JwImportView"/> 在弹窗创建后注入）。
    /// <para>
    /// 用独立弹窗（<c>NativeWebDialog</c>）而不是内嵌控件：与「长江雨课堂登录」同款形态，
    /// 弹窗浮在应用之上，不与应用内容挤在同一块区域——内嵌时实测会与待办列表重叠、
    /// 原生面还会被外层容器裁切。
    /// </para>
    /// 抓取与悬浮球注入都通过它，ViewModel 不直接依赖视图。
    /// </summary>
    public static Func<JwWebViewHandle?>? JwDialogAccessor { get; set; }

    /// <summary>
    /// 教务弹窗的页面就绪闸门（由 <see cref="Views.JwImportView"/> 在弹窗创建后注入）。
    /// <para>
    /// 存在的理由：WebView 在任何页面加载完成之前执行脚本必定失败
    /// （<c>InvalidOperationException: Unable to invoke script before any page was loaded</c>），
    /// 而「抓取当前页课表」按钮在弹窗刚打开时就能被点到。先问闸门一句，
    /// 把「页面还没加载好」变成一句明确的提示，而不是一次注定失败的调用。
    /// </para>
    /// <para>
    /// 与 <see cref="JwDialogAccessor"/> 同生命周期：由视图在创建/关闭弹窗时一并设置。
    /// </para>
    /// </summary>
    public static PageReadyGate? JwPageGate { get; set; }


    /// <summary>当前课表文件（教务抓取流程读取条目与节次表）。</summary>
    public ScheduleFile CurrentSchedule => _scheduleFile;

    /// <summary>
    /// 直接用给定课表覆盖当前数据并重建网格（**不落盘**）。
    /// <para>
    /// 给桌面自检用：课表页要看的是「真实数据摆出来对不对」，
    /// 而正常路径要求先登录教务系统把课表抓下来——那样就永远无法在无人值守环境里回归界面。
    /// </para>
    /// </summary>
    public void LoadScheduleForCheck(ScheduleFile file)
    {
        Timetable.WeekNumber = Services.Timetable.ComputeWeekNumber(
            DateTime.Now.ToString("yyyy-MM-dd"), CurrentTermStartDate) ?? 1;
        SetScheduleFile(file);
    }

    /// <summary>
    /// 课表的**唯一**写入口：换课表文件 + 刷新所有依赖它的派生状态。
    /// <para>
    /// 为什么必须收敛成一处：课表有三个写入点（启动读盘、教务导入、自检注入），
    /// 各自漏刷一个通知就会出现「程序里明明有课表，设置里却说没有」这类自相矛盾的状态——
    /// 实测踩过：启动读盘漏了 <see cref="RaiseClassReminderHint"/>，
    /// 于是上课提醒一直显示「还没有课表」。
    /// </para>
    /// </summary>
    private volatile ScheduleFile _scheduleSnapshot = new();

    private void UpdateScheduleSnapshot()
    {
        _scheduleSnapshot = new ScheduleFile
        {
            SchemaVersion = _scheduleFile.SchemaVersion,
            Items = CloneScheduleItems(_scheduleFile.Items),
            Overrides = CloneScheduleOverrides(_scheduleFile.Overrides),
            TotalWeeks = _scheduleFile.TotalWeeks,
            Periods = Services.Timetable.ClonePeriods(_scheduleFile.Periods),
            PeriodSchedules = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods),
            ActiveTimetableId = _scheduleFile.ActiveTimetableId,
            Timetables = CloneNamedTimetables(_scheduleFile.Timetables),
        };
    }

    internal async Task StopBackgroundServicesForRestoreAsync()
    {
        StopCloudSyncForRestore();
        try { await AutoSync.StopAsync().ConfigureAwait(true); } catch { }
        try { await ClassReminder.StopAsync().ConfigureAwait(true); } catch { }
        try { await Reminder.StopAsync().ConfigureAwait(true); } catch { }
        try { await ElectricityReminder.StopAsync().ConfigureAwait(true); } catch { }
    }

    private void SetScheduleFile(ScheduleFile file)
    {
        _scheduleFile = file;
        // 先把顶层最新 Items/Overrides/TotalWeeks 同步回当前激活的 NamedTimetable，
        // 避免 RefreshTimetableCollections -> NormalizeTimetables 在原课表非空时用旧快照覆盖刚导入/编辑的数据。
        ScheduleStore.SyncActiveTimetable(_scheduleFile);
        UpdateScheduleSnapshot();
        RefreshTimetableCollections();
        OnPropertyChanged(nameof(ScheduleItemCount));
        RebuildTimetable();
        RefreshTodayClasses();
        RaiseClassReminderHint();
        RefreshBackgroundReminders();
        NotifyHomeWidgetsDirty();
    }

    // ---------------- 今天的课（我的一天） ----------------

    /// <summary>今天要上的课（来自课表展开），只在「我的一天」视图顶部展示。</summary>
    public ObservableCollection<ClassSessionViewModel> TodayClasses { get; } = [];

    /// <summary>是否展示「今天的课」数据存在标志（供课程卡片刷新使用）。</summary>
    public bool ShowTodayClasses => !IsSearching && SelectedNav?.Key == "myday" && TodayClasses.Count > 0;
    public bool ShowEmptyState => !ShowEmbeddedYktPpt && !ShowEmbeddedChaoxingMaterials && !ShowPlannedCalendar && !List.HasAnyContent;

    /// <summary>重算今天的课程（课表变化、跨天时调用）。</summary>
    private void RefreshTodayClasses()
    {
        TodayClasses.Clear();
        if (!string.IsNullOrWhiteSpace(CurrentTermStartDate))
        {
            var items = Services.Timetable.ForTerm(_scheduleFile.Items, AppSettings.ResolveDisplayTerm(AppSettings.Current.Term));
            var sessions = Services.Timetable.Expand(
                items, CurrentTermStartDate, _scheduleFile.PeriodSchedules, _scheduleFile.Periods,
                fromDate: DateTime.Today.ToString("yyyy-MM-dd"), days: 1,
                overrides: _scheduleFile.Overrides);
            foreach (var session in sessions)
                TodayClasses.Add(new ClassSessionViewModel(session));
        }

        OnPropertyChanged(nameof(ShowTodayClasses));
        OnPropertyChanged(nameof(ShowEmptyState));
        RefreshOverviewCards();
        RefreshCalendar();
    }

    /// <summary>当前学期标识（导入时写入条目；设置为 0=自动时按当前日期推算默认学年学期）。</summary>
    public int CurrentTerm => AppSettings.ResolveDisplayTerm(AppSettings.Current.Term);

    /// <summary>
    /// 导入成功后落盘并刷新周视图。
    /// <para>由教务导入视图在抓取成功后调用：视图负责 WebView，ViewModel 负责数据与界面状态。</para>
    /// </summary>
    public async Task ApplyImportedScheduleAsync(ScheduleFile file, ScheduleMergeResult result)
    {
        if (file.PeriodSchedules.Count == 0 && _scheduleFile.PeriodSchedules.Count > 0)
            file.PeriodSchedules = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        foreach (var item in file.Items)
        {
            var time = Services.Timetable.ResolveSessionTime(item, item.StartWeek, file.PeriodSchedules, file.Periods);
            item.StartTime = time.StartTime;
            item.EndTime = time.EndTime;
        }

        SetScheduleFile(file);
        try
        {
            await _scheduleStore.SaveAsync(_scheduleFile).ConfigureAwait(true);
            // 刚导入课表立刻推送到云端，防止其他设备在防抖窗口内以旧版本反向覆写
            EnqueueCloudScheduleUpsert(includeCourses: true, immediate: true);
        }
        catch (Exception ex)
        {
            TimetableStatus = $"课表已更新，但保存失败：{ex.Message}";
        }

        _jwProfile.LastFetchAt = DateTimeOffset.Now;
        _jwProfile.LastFetchSummary = result.ToString();
        try
        {
            await _jwProfileStore.SaveAsync(_jwProfile).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 抓取记录写不进去不影响课表本身。
        }
    }

    /// <summary>打开课表管理（手工增删改 + CSV 导入）；由视图传入 owner 窗口。</summary>
    public async Task OpenScheduleManagerAsync(Avalonia.Controls.Window owner)
    {
        var result = await Views.ScheduleManagerWindow.ShowAsync(owner, _scheduleFile, CurrentTerm)
            .ConfigureAwait(true);
        if (result is null) return;

        SetScheduleFile(result);

        try
        {
            await _scheduleStore.SaveAsync(_scheduleFile).ConfigureAwait(true);
            EnqueueCloudScheduleUpsert(includeCourses: true, immediate: true);
            TimetableStatus = "课表已更新。";
        }
        catch (Exception ex)
        {
            TimetableStatus = $"课表已更新，但保存失败：{ex.Message}";
        }
    }

    /// <summary>设置课表页的状态提示（教务导入视图反馈结果用）。</summary>
    public void SetTimetableStatus(string message) => TimetableStatus = message;

    /// <summary>教务弹窗的状态文案（由视图维护）。</summary>
    [ObservableProperty]
    private string _jwWindowStateText = "正在打开教务系统窗口…";

    /// <summary>
    /// 手动抓取当前页课表。
    /// <para>
    /// 是悬浮球之外的**备用路径**：万一注入被页面结构挡住，用户仍有办法抓取。
    /// </para>
    /// </summary>
    public async Task FetchJwScheduleNowAsync()
    {
        var dialog = JwDialogAccessor?.Invoke();
        if (dialog is null)
        {
            TimetableStatus = "教务窗口未打开，请点「重新打开教务窗口」。";
            return;
        }

        // 页面还没加载完成时执行脚本必定失败（WebView 的硬约束），先给出可操作的提示，
        // 而不是让用户看到一次注定失败的抓取。服务层还有一道闸门兜着同一个条件。
        var gate = JwPageGate;
        if (gate is null || !gate.IsReady)
        {
            TimetableStatus = "教务页面还在加载中，请等页面显示出来后再抓取。";
            return;
        }

        try
        {
            var result = await JwCaptureService.FetchAndImportAsync(
                dialog,
                gate,
                () => CurrentSchedule,
                (file, merge) => ApplyImportedScheduleAsync(file, merge),
                CurrentTerm).ConfigureAwait(true);
            TimetableStatus = result.Message;
        }
        catch (Exception ex)
        {
            TimetableStatus = $"抓取出错：{ex.Message}";
        }
    }

    public async Task FetchJwExamsNowAsync()
    {
        if (ExamInfo.IsLoading) return;
        var dialog = JwDialogAccessor?.Invoke();
        var gate = JwPageGate;
        if (dialog is null || gate is null)
        {
            TimetableStatus = "教务窗口未打开，请点「重新打开教务窗口」。";
            return;
        }
        if (!gate.HasCompletedNavigation)
        {
            TimetableStatus = "教务页面还在加载中，请稍候。";
            return;
        }

        var cts = new CancellationTokenSource();
        _examFetchCts = cts;
        ExamInfo.IsLoading = true;
        JwSessionStatus = "教务系统：正在后台读取考试信息…";
        var progress = new Progress<string>(message =>
        {
            TimetableStatus = message;
            ExamInfo.StatusMessage = message;
        });
        try
        {
            var result = await ExamService.FetchExamsAsync(
                dialog, gate, ExamInfo.AcademicYear, ExamInfo.Semester,
                progress: progress, ct: cts.Token).ConfigureAwait(true);
            if (!result.Success)
            {
                TimetableStatus = result.Message;
                ExamInfo.StatusMessage = result.Message;
                JwSessionStatus = "教务系统：获取失败，请检查登录状态";
                return;
            }

            await ExamInfo.SaveAsync(result.Items, cts.Token).ConfigureAwait(true);
            ExamInfo.StatusMessage = result.Message;
            TimetableStatus = result.Message;
            JwSessionStatus = "教务系统：登录状态有效，考试信息已更新";
            ExamSectionIndex = 0;
            ExamInfoOpen = true;
            CloseJwImport();
        }
        catch (OperationCanceledException)
        {
            if (JwImportOpen) TimetableStatus = "已取消考试信息读取。";
        }
        catch (Exception ex)
        {
            TimetableStatus = $"考试信息获取失败：{ex.Message}";
            ExamInfo.StatusMessage = "获取失败，已保留本地考试缓存";
            JwSessionStatus = "教务系统：获取失败，已保留本地考试缓存";
        }
        finally
        {
            if (ReferenceEquals(_examFetchCts, cts)) _examFetchCts = null;
            ExamInfo.IsLoading = false;
            cts.Dispose();
        }
    }

    public async Task FetchJwGradesNowAsync()
    {
        if (GradeInfo.IsLoading) return;
        var dialog = JwDialogAccessor?.Invoke();
        var gate = JwPageGate;
        if (dialog is null || gate is null)
        {
            TimetableStatus = "教务窗口未打开，请点「重新打开教务窗口」。";
            return;
        }
        if (!gate.HasCompletedNavigation)
        {
            TimetableStatus = "教务页面还在加载中，请稍候。";
            return;
        }

        var cts = new CancellationTokenSource();
        _examFetchCts = cts;
        GradeInfo.IsLoading = true;
        var progress = new Progress<string>(message =>
        {
            TimetableStatus = message;
            GradeInfo.StatusMessage = message;
        });
        try
        {
            var result = await GradeService.FetchAsync(
                dialog, gate, JwEffectiveLoginUrl, GradeInfo.AcademicYear, GradeInfo.Semester,
                progress: progress, ct: cts.Token).ConfigureAwait(true);
            if (!result.Success)
            {
                TimetableStatus = result.Message;
                GradeInfo.StatusMessage = result.Message;
                return;
            }

            await GradeInfo.SaveAsync(result.Grades, result.Stats, cts.Token).ConfigureAwait(true);
            GradeInfo.StatusMessage = result.Message;
            TimetableStatus = result.Message;
            ExamSectionIndex = 1;
            ExamInfoOpen = true;
            CloseJwImport();
        }
        catch (OperationCanceledException)
        {
            if (JwImportOpen) TimetableStatus = "已取消成绩与学分读取。";
        }
        catch (Exception ex)
        {
            TimetableStatus = $"成绩与学分获取失败：{ex.Message}";
            GradeInfo.StatusMessage = "获取失败，已保留本地成绩缓存";
        }
        finally
        {
            if (ReferenceEquals(_examFetchCts, cts)) _examFetchCts = null;
            GradeInfo.IsLoading = false;
            cts.Dispose();
        }
    }

    /// <summary>保存教务系统网址（设置页调用）。</summary>
    public async Task SaveJwLoginUrlAsync()
    {
        var url = (JwLoginUrlInput ?? string.Empty).Trim();
        if (url.Length > 0 && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // 只允许 https：教务页要输账号口令，明文 http 不可接受。
            TimetableStatus = "教务系统网址必须以 https:// 开头。";
            return;
        }

        _jwProfile.LoginUrl = url;
        await _jwProfileStore.SaveAsync(_jwProfile).ConfigureAwait(true);
        OnPropertyChanged(nameof(HasJwProfile));
        TimetableStatus = url.Length > 0 ? "教务系统网址已保存。" : "已清空教务系统网址。";
    }

    // ---------------- 个人信息（用户名即显示昵称，头像来自本地选图与云端同步） ----------------

    /// <summary>主内容是否可见。启动即进主界面（登录已迁入设置页），恒为 true。</summary>
    public bool ShowContent => true;

    /// <summary>当前列表的标题，用于中间栏顶部。</summary>
    public string ListTitle => IsSearching
        ? $"搜索「{SearchText.Trim()}」"
        : (SelectedNav?.Label ?? "待办");

    /// <summary>当前列表的说明文字。</summary>
    public string ListSubtitle
    {
        get
        {
            if (ShowPlannedCalendar)
                return string.Empty;
            if (IsSearching)
            {
                var matched = List.Count;
                if (matched == 0) return "全站未找到匹配事项";
                var filterNote = QuickSourceFilter switch
                {
                    "urgent" => " · 仅紧急",
                    "ykt" => " · 雨课堂",
                    "chaoxing" => " · 学习通",
                    "pigai" => " · 批改网",
                    "manual" => " · 自建",
                    _ => string.Empty,
                };
                return $"全站共找到 {matched} 项匹配{filterNote}";
            }

            if (IsPlatformView)
                return BuildPlatformSubtitle();

            var count = List.Count;
            var overdue = List.OverdueCount;
            var headText = $"{count} 项";
            if (ShowListLayoutControls && ListGroupModeIndex is 1 or 2)
                headText += ListGroupModeIndex == 1 ? " · 按来源分组" : " · 按课程分组";
            if (SelectedNav?.Key == "myday")
                return overdue > 0 ? $"{headText} · 其中 {overdue} 项已过期" : headText;
            return headText;
        }
    }

    /// <summary>
    /// 是否显示「隐藏已完成」开关（雨课堂作业、学习通作业与考试，非搜索态）。
    /// </summary>
    public bool ShowHideDoneToggle =>
        !IsSearching
        && ((SelectedNav?.Key == NavKeyYkt && _yktSubTab == SubTabHomework)
            || (SelectedNav?.Key == NavKeyChaoxing && _chaoxingSubTab is SubTabHomework or SubTabExam));

    /// <summary>
    /// 是否显示「分组 / 排序」下拉框（计划内、雨课堂作业、学习通作业与考试，非搜索态）。
    /// </summary>
    public bool ShowListLayoutControls =>
        !IsSearching
        && !ShowPlannedCalendar
        && (SelectedNav?.Key == "planned"
            || (SelectedNav?.Key == NavKeyYkt && _yktSubTab == SubTabHomework)
            || (SelectedNav?.Key == NavKeyChaoxing && _chaoxingSubTab is SubTabHomework or SubTabExam));

    /// <summary>
    /// 是否显示课程详情面板。
    /// <para>
    /// **必须同时要求「在课程视图」且「已选中课程」**：课程详情与待办详情各绑一个
    /// 独立属性（<c>List.SelectedCourse</c> / <c>SelectedItem</c>），两者并不天然互斥。
    /// 只判「已选中课程」的话，用户先选课程、再切到待办视图选一条作业时，
    /// 两块详情会**叠加渲染**（实际踩过这个 bug）。
    /// </para>
    /// </summary>
    public bool CanShowCourseDetail => List.ShowCourseList && List.HasSelectedCourse;

    // ---------------- 生命周期 ----------------

    /// <summary>
    /// 让「随时间变化」的展示重新求值（剩余时间、逾期标红、我的一天、导航角标）。
    /// <para>
    /// 这些值都是读取时现算 <see cref="DateTimeOffset.Now"/> 的派生属性，但
    /// <see cref="ApplyFilter"/> / <see cref="RefreshNavState"/> 原先只在
    /// 导航点击、缓存载入、同步成功这三处被调用。于是只要同步没成功——关掉自动同步
    /// （<c>AutoRefreshMinutes=0</c> 是官方支持的设置）、断网、或登录态失效——
    /// 「剩 3.5 天」和逾期红色就会冻结在上次同步的时刻一直错下去；
    /// 含 <c>DueAt.Date &lt;= Now.Date</c> 的「我的一天」跨过午夜也不会重算，
    /// 昨天的列表会一直留到用户点一次左侧导航。
    /// </para>
    /// <para>
    /// 计时器只做「重新通知」这一件事，数据本身仍以最后一次同步为准。
    /// </para>
    /// </summary>
    private Avalonia.Threading.DispatcherTimer? _clockTimer;
    private bool _clockPaused;

    /// <summary>上次刷新时所在的日期，用于判断是否需要重算按天分组的筛选（我的一天 / 今天到期）。</summary>
    private DateOnly _lastClockDate;

    private void StartClockTimer()
    {
        if (_clockTimer is not null) return;

        _lastClockDate = DateOnly.FromDateTime(DateTimeOffset.Now.Date);
        _clockTimer = new Avalonia.Threading.DispatcherTimer
        {
            // 一分钟粒度足够：最短的剩余时间文案是「剩 N 分钟」。
            Interval = TimeSpan.FromMinutes(1),
        };
        _clockTimer.Tick += (_, _) => RefreshTimeDependentState();
        if (!_clockPaused) _clockTimer.Start();
    }

    /// <summary>窗口隐藏到托盘或 Android 退至后台时暂停分钟时钟；恢复前台后立即补刷一次。</summary>
    public void SetClockPaused(bool paused)
    {
        if (_clockPaused == paused) return;
        _clockPaused = paused;
        if (_clockTimer is null) return;

        if (paused)
        {
            _clockTimer.Stop();
        }
        else
        {
            RefreshTimeDependentState();
            _clockTimer.Start();
        }
    }

    /// <summary>重新通知时间相关的派生属性；跨天时额外重算筛选与角标。</summary>
    private void RefreshTimeDependentState()
    {
        // 通常只差量更新实际变动的文本，不重建集合；跨过 3/5/7 天边界时还要重排优先级视图。
        var priorityChanged = false;
        var anyDynamicChanged = false;
        var now = DateTimeOffset.Now;
        var examStatusTransitioned = false;
        foreach (var item in _cache)
        {
            if (item.Kind == TodoKind.Exam && !item.IsEffectivelyCompleted)
            {
                if ((item.Model.Status == TodoStatus.NotStarted && item.Model.EffectiveDueAt is { } start && now >= start)
                    || (item.Model.EndAt is { } end && now >= end))
                {
                    examStatusTransitioned = true;
                }
            }
            if (item.IsEffectivelyCompleted || item.Model.EffectiveDueAt is null) continue;
            var previousPriority = item.Model.EffectivePriority;
            var previousMeta = item.CardMetaLine;
            item.Refresh();
            priorityChanged |= previousPriority != item.Model.EffectivePriority;
            anyDynamicChanged |= !string.Equals(previousMeta, item.CardMetaLine, StringComparison.Ordinal);
        }

        if (examStatusTransitioned)
        {
            OnExamsChanged(fromCloudOrLoad: true);
            return;
        }

        var today = DateOnly.FromDateTime(DateTimeOffset.Now.Date);
        if (today == _lastClockDate)
        {
            if (priorityChanged && ListSortModeIndex == 1 && ShowListLayoutControls)
                ApplyFilter();
            if (anyDynamicChanged || priorityChanged)
                OnPropertyChanged(nameof(ListSubtitle));
            if (ShowOverviewStrip)
                RefreshOverviewCards(force: true);
            else
                _overviewCardsDirty = true;
            return;
        }

        // 跨天：「我的一天」的成员资格与导航角标都会变，需要整表重算。
        _lastClockDate = today;
        RefreshTodayClasses();
        ApplyFilter();
        RefreshNavState();
        OnPropertyChanged(nameof(ListTitle));
        OnPropertyChanged(nameof(ListSubtitle));
        OnPropertyChanged(nameof(ShowHideDoneToggle));
    }

    /// <summary>
    /// 数据文件版本高于当前程序时进入只读：界面横幅提示，所有 Store 的保存都会被拒绝。
    /// </summary>
    public bool IsDataReadOnly => DataCompatibility.IsReadOnly;

    /// <summary>只读模式的原因（给用户看）。</summary>
    public string DataReadOnlyWarning => DataCompatibility.ReadOnlyReason ?? string.Empty;

    /// <summary>初始化末尾调用：把只读状态刷新到界面。</summary>
    private void RefreshDataCompatibilityState()
    {
        OnPropertyChanged(nameof(IsDataReadOnly));
        OnPropertyChanged(nameof(DataReadOnlyWarning));
    }

    public async Task InitializeAsync()
    {
        // 时间相关文案的周期性刷新：与登录态无关，任何状态下都该跑。
        StartClockTimer();

        // 个人信息展示一律来自设置页的手动填写。
        ApplyCustomProfile();
        MaybeOpenFirstRunOnboarding();
        // 必须 await：RestoreChaoxingAsync / RestorePigaiAsync 要读盘 + 解密，
        // 若与下面的 RefreshAsync 并发，首次同步会因 cookie 仍为 null 而跳过该来源。
        // 两者互不依赖，并发加载以缩短冷启动等待。
        await Task.WhenAll(RestoreChaoxingAsync(), RestorePigaiAsync()).ConfigureAwait(true);

        if (App.ForceLoginPage)
        {
            // 自检模式：直接打开雨课堂登录覆盖层。
            State = AppState.Ready;
            LoginPageOpen = "ykt";
            return;
        }

        // 首屏所需的核心本地文件与其余子模块缓存并发发起 I/O，减少冷启动串行等待。
        var localStateTask = _localStateStore.LoadAsync();
        var manualTodoTask = _manualTodoCoordinator.LoadAsync();
        var todoCacheTask = _todoCacheStore.LoadAsync();
        var sessionLoadTask = _sessionStore.LoadAsync();
        var scheduleTask = LoadScheduleSafeAsync();
        var jwProfileTask = LoadJwProfileSafeAsync();
        var jwSessionTask = new JwSessionStore().LoadAsync();
        var waterSessionTask = _waterSessionStore.LoadAsync();
        var examLoadTask = ExamInfo.LoadAsync();
        var gradeLoadTask = GradeInfo.LoadAsync();
        var electricityLoadTask = Electricity.LoadAsync();
        var credentialsLoadTask = LoadCredentialsAsync();
        var waterLoadTask = Water.LoadAsync();

        await Task.WhenAll(localStateTask, manualTodoTask, todoCacheTask).ConfigureAwait(true);
        _localState = localStateTask.Result;

        // 待办先上缓存：首屏列表秒开，网络同步在后台追平。
        // 缓存加载时已做合法性校验（坏条目在 TodoCacheStore 里被丢弃）。
        //
        // 刻意放在「是否有雨课堂会话」的判断之外：只登录学习通/批改网的用户同样有缓存，
        // 放在雨课堂分支里会让他们的冷启动永远是空列表。
        _cacheFile = todoCacheTask.Result;
        if (_cacheFile is { } cachedFile
            && (cachedFile.Homework.Count > 0 || cachedFile.Chaoxing.Count > 0
                || cachedFile.Pigai.Count > 0 || cachedFile.Announcements.Count > 0
                || cachedFile.ChaoxingAnnouncements.Count > 0
                || cachedFile.ChaoxingCourses.Count > 0))
        {
            BuildCache(new SyncResult
            {
                // 学习通条目按上次同步算出的绝对截止时间展示；若同步后过了很久，
                // 紧随其后的网络同步会立刻用新的相对时间纠正。
                Homework = MergeCachedHomework(cachedFile),
                Announcements = cachedFile.Announcements
                    .Concat(cachedFile.ChaoxingAnnouncements)
                    .DistinctBy(a => a.Id)
                    .OrderBy(a => a.IsRead)
                    .ThenByDescending(a => a.PublishedAt ?? DateTimeOffset.MinValue)
                    .ToList(),
                ChaoxingAnnouncementsForCache = cachedFile.ChaoxingAnnouncements,
                CourseCount = cachedFile.CourseCount,
                ActivityCount = cachedFile.ActivityCount,
                UnreadNotificationCount = cachedFile.UnreadNotificationCount,
                SyncedAt = cachedFile.SyncedAt,
            });

            // 课程汇总同样从缓存先上，否则「课程」视图在后台同步完成前是空的。
            List.ReplaceCourseModels(cachedFile.ChaoxingCourses
                .OrderByDescending(c => c.PendingTaskPoints > 0)
                .ThenByDescending(c => c.PendingTaskPoints)
                .ThenBy(c => c.CourseName, StringComparer.CurrentCulture));

            ApplyFilter();
            RefreshNavState();
            SyncStatus = $"本地缓存 · 上次同步于 {cachedFile.SyncedAt:MM-dd HH:mm}";
            // SyncStatus 马上会被后台同步的进度文本覆盖，缓存提示单独放一条，
            // 在新数据到达前一直可见。
            CacheNote = $"列表是 {cachedFile.SyncedAt:MM-dd HH:mm} 的本地缓存，正在后台同步…";
        }
        else if (_manualTodoCoordinator.Items.Count > 0)
        {
            // 纯自建待办用户（未登录任何学习平台且无平台缓存）冷启动也需立即可见并纳入提醒快照。
            BuildCache(new SyncResult());
            ApplyFilter();
            RefreshNavState();
        }

        // 等待其余子模块本地缓存并应用到 UI。
        await Task.WhenAll(
            scheduleTask,
            jwProfileTask,
            jwSessionTask,
            examLoadTask,
            gradeLoadTask,
            electricityLoadTask,
            credentialsLoadTask,
            waterLoadTask,
            sessionLoadTask).ConfigureAwait(true);

        if (jwProfileTask.Result is { } loadedJwProfile)
        {
            _jwProfile = loadedJwProfile;
            JwLoginUrlInput = _jwProfile.LoginUrl;
        }
        if (scheduleTask.Result is { } loadedSchedule)
        {
            // 先按当前周建好网格：这样用户点「课表」时不会看到一瞬间的空白。
            // 走统一的写入口——它会一并刷新上课提醒的前提提示。
            SetScheduleFile(loadedSchedule);
        }

        // 等本地课表、教务配置与考试缓存全部加载完毕后再启动桌面端云同步，
        // 避免冷启动同步拿到空课表/空配置，或后完成的本地读盘反冲刚拉下来的云端课表。
        if (!OperatingSystem.IsAndroid() || App.DeferInitialLoad)
            _ = InitializeCloudSyncAsync();

        var jwSession = jwSessionTask.Result;
        if (jwSession is not null)
        {
            JwSessionStatus = "教务系统：登录状态已加密保存，等待校验并启动保活…";
        }

        var campusSsoSession = await waterSessionTask.ConfigureAwait(true);
        if (campusSsoSession is not null && EnableZcstCampusServices)
        {
            PortalSessionStatus = "信息门户：统一认证会话已加密保存，等待校验并启动保活…";
        }

        var saved = sessionLoadTask.Result;
        SessionDiagnostics.Write("restore-read", saved);
        if (saved is { HasValue: true }) _sessionFile = saved;

        if (saved is { HasValue: true } && saved.ToSession().IsExpired)
        {
            SessionDiagnostics.Write("restore-skip-expired", saved);
            LoginStatusText = $"登录已于 {saved.ExpiresAt?.ToLocalTime():yyyy-MM-dd HH:mm} 到期";
            AuthWarning = "雨课堂登录态已到期，请到 设置 → 账号 重新登录。";
            saved = null;
        }
        else if (saved is { HasValue: true, HasUnrecoveredAuthFailure: true })
        {
            SessionDiagnostics.Write("restore-skip-auth-failed", saved);
            LoginStatusText = saved.LastAuthFailureCode == 401000 ? "会话已被顶掉" : "登录已失效";
            AuthWarning = FormatYktAuthFailureWarning(saved.LastAuthFailureCode);
            saved = null;
        }

        // Android 冷启动错峰：先让首屏缓存视图与手势完全就绪，延迟 1.2 秒再启动云同步、教务保活与三平台全量网络拉取，
        // 避免首帧渲染与 17 门课程并发网络解析争抢主线程与 CPU。
        if (OperatingSystem.IsAndroid() && !App.DeferInitialLoad)
        {
            State = AppState.Ready;
            await Task.Delay(1200).ConfigureAwait(true);
            _ = InitializeCloudSyncAsync();
        }

        if (jwSession is not null && !App.DeferInitialLoad && !string.IsNullOrWhiteSpace(JwEffectiveLoginUrl))
            JwKeepAlive.Start(JwEffectiveLoginUrl, probeImmediately: true);

        if (campusSsoSession is not null && EnableZcstCampusServices && !App.DeferInitialLoad)
            PortalKeepAlive.Start(probeImmediately: true);

        if (saved is { HasValue: true })
        {
            // 启动时登录页会先显示，其「后台自动检测」轮询可能已在跑；
            // 会话既已恢复就必须停掉它，否则它会继续把「仍在等待扫码…」写进主界面状态栏。
            _loginCts?.Cancel();

            _session = saved.ToSession();
            PlatformServices?.SyncYktWebViewSession(_session);
            ReplaceYktApi(new YktApiClient(_session));
            NotifyAccountChanged();
            State = AppState.Syncing;
            LoginStatusText = "已登录";

            // RunRefreshCoreAsync 自己负责把耗时工作挪到后台线程，这里直接等待即可。
            await RunRefreshCoreAsync().ConfigureAwait(true);

            // 首次同步成功才启动自动同步：失败（如登录态失效）时 _api 已置空，
            // 不启动可避免循环每个间隔都空转报错。
            // RefreshAsync 内部已把首次结果交给 Observe 建立基线，
            // 不会把「首次看到的全部作业」当成新作业通知一遍。
            if (State == AppState.Ready)
                await AutoSync.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
        }
        else
        {
            // 没有雨课堂会话也直进主界面：登录入口在设置页。
            State = AppState.Ready;
            if (string.IsNullOrEmpty(AuthWarning)) LoginStatusText = "未登录";

            // 但可能只登录了学习通/批改网：此时必须同步一次，否则列表永远停在缓存上
            // （RefreshAsync 开头就允许「只有附加数据源账号」这种情况）。
            if (_chaoxingCookie is not null || _pigaiCookie is not null)
            {
                await RefreshAsync().ConfigureAwait(true);
                if (State == AppState.Ready)
                    await AutoSync.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
            }
        }

        // 截止提醒与是否登录无关：自建事项同样需要提醒。
        // 自检/离屏渲染模式（DeferInitialLoad=true）只验证界面，不启动提醒，
        // 否则跑一次自检可能弹出真实的截止通知。
        if (!App.DeferInitialLoad)
        {
            await Reminder.StartAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(Electricity.Account))
                await ElectricityReminder.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
        }

        // 安装路径可能变过（用户挪了目录）：按设置重写一次启动项，保证指向当前 exe。
        if (AppSettings.Current.LaunchAtLogin && PlatformServices is { SupportsAutoLaunch: true } autostart)
        {
            var error = autostart.SetAutoLaunch(true);
            if (error is not null) SyncStatus = $"开机自启设置失败：{error}";
        }

        RefreshDataCompatibilityState();
    }

    private async Task<ScheduleFile?> LoadScheduleSafeAsync()
    {
        try
        {
            return await _scheduleStore.LoadAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<JwProfile?> LoadJwProfileSafeAsync()
    {
        try
        {
            return await _jwProfileStore.LoadAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void SetUserAvatar(Bitmap? next)
    {
        var previous = UserAvatar;
        if (ReferenceEquals(previous, next)) return;
        UserAvatar = next;
        previous?.Dispose();
    }

    /// <summary>
    /// 下载并解码头像（http(s) 链接或本地路径）。纯展示信息，任何失败都只是回落到姓名首字。
    /// </summary>
    private async Task LoadAvatarAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            SetUserAvatar(null);
            return;
        }

        try
        {
            if (File.Exists(url))
            {
                await using var fs = File.OpenRead(url);
                SetUserAvatar(new Avalonia.Media.Imaging.Bitmap(fs));
                return;
            }
            var bytes = await s_http.GetByteArrayAsync(url).ConfigureAwait(true);
            using var ms = new MemoryStream(bytes);
            SetUserAvatar(new Avalonia.Media.Imaging.Bitmap(ms));
        }
        catch (Exception)
        {
            SetUserAvatar(null);
        }
    }

    // ---------------- 登录 ----------------

    /// <summary>
    /// 等待 WebView 中完成登录；成功后建立会话并立即同步一次。
    /// </summary>
    /// <param name="isAutoDetect">
    /// true 表示这是登录页出现后的后台自动检测：它会占用 <see cref="IsBusy"/>，
    /// 但不会让按钮变成不可点，否则用户会觉得「按钮点不动」。
    /// 用户主动点击时传 false，会先取消正在进行的自动检测。
    /// </param>
    /// <param name="quickProbe">true 时先立即探测一次：页面里已有登录态就直接接管并同步。</param>
    public async Task CompleteLoginAsync(
        Avalonia.Controls.NativeWebView webView,
        bool isAutoDetect = false,
        bool quickProbe = false,
        PageReadyGate? pageGate = null)
    {
        // 用户主动点击可以打断后台自动检测——这是按钮必须始终可点的原因。
        if (isAutoDetect && IsBusy) return;
        if (!isAutoDetect) _loginCts?.Cancel();

        _loginCts = new CancellationTokenSource();
        var loginCts = _loginCts;
        var ct = loginCts.Token;
        EnterBusy();
        IsAutoDetecting = isAutoDetect;
        IsCheckingLogin = !isAutoDetect;
        ErrorMessage = string.Empty;
        try
        {
            var progress = new Progress<LoginStatus>(s => LoginStatusText = s.Message);

            if (quickProbe && await TryAdoptExistingSessionAsync(webView, pageGate).ConfigureAwait(true))
            {
                return;
            }

            var session = await _loginService
                .WaitForLoginAsync(webView, progress, pageGate: pageGate, ct: ct)
                .ConfigureAwait(true);

            if (session is null)
            {
                if (!ct.IsCancellationRequested)
                    LoginStatusText = "尚未检测到登录，请扫码后重试";
                return;
            }

            await AdoptSessionAsync(session).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 被新的检测取代，状态由新的那一轮负责。
        }
        catch (Exception ex)
        {
            if (LoginBackground) LoginBackground = false;
            LoginStatusText = $"登录过程出错：{ex.Message}";
        }
        finally
        {
            // ExitBusy 必须**无条件**执行：它是本次调用自己 EnterBusy 的配额，
            // 与「共享标志该不该复位」无关。曾经把它一起放进 ReferenceEquals 里，
            // 结果「自动检测进行中用户点重新检测」时旧调用被取消、_loginCts 已被替换，
            // 旧调用跳过 ExitBusy，_busyScope 永久 +1 —— 忙碌条常驻、
            // 设置页「切换学期」永久禁用，只能重启恢复。
            ExitBusy();

            // 共享标志只在仍是自己那一轮时才复位：用户点击后旧的自动检测会走到这里，
            // 不能把新一轮的 IsAutoDetecting / IsCheckingLogin 清掉。
            if (ReferenceEquals(_loginCts, loginCts))
            {
                IsAutoDetecting = false;
                IsCheckingLogin = false;
                _loginCts = null;
            }

            loginCts.Dispose();
        }
    }

    /// <summary>
    /// 快速路径：WebView 里若已经有可用的登录态就直接接管并同步。
    /// 用于「重新检测登录」——此时页面通常已经加载好，没必要再等一个轮询间隔。
    /// </summary>
    private async Task<bool> TryAdoptExistingSessionAsync(
        Avalonia.Controls.NativeWebView webView, PageReadyGate? pageGate = null)
    {
        LoginStatusText = "正在检测登录状态…";

        var status = await YktLoginService.TryProbeAsync(webView, pageGate: pageGate).ConfigureAwait(true);
        if (status != "200") return false;

        var session = await YktLoginService
            .ReadSessionAsync(webView,
                universityId: 0,
                term: _session?.Term ?? AppSettings.Current.Term)
            .ConfigureAwait(true);

        if (session is null) return false;

        LoginStatusText = "检测到已有登录态，正在同步…";
        await AdoptSessionAsync(session).ConfigureAwait(true);
        return true;
    }

    /// <summary>是否展开「雨课堂跨端共享会话」面板。</summary>
    [ObservableProperty]
    private bool _showYktSharePanel;

    /// <summary>跨端共享会话区的状态反馈。</summary>
    [ObservableProperty]
    private string _yktShareStatus = string.Empty;

    [ObservableProperty]
    private bool _yktShareStatusIsError;

    public bool HasYktShareStatus => YktShareStatus.Length > 0;

    partial void OnYktShareStatusChanged(string value) => OnPropertyChanged(nameof(HasYktShareStatus));

    public void ToggleYktSharePanel() => ShowYktSharePanel = !ShowYktSharePanel;

    /// <summary>导出当前雨课堂共享会话串（供电脑端与安卓端共用同一 sessionid，避免互踢）。</summary>
    public string? GetYktShareText() => _session?.ExportShareText();

    /// <summary>导入另一台设备复制过来的雨课堂共享会话串并立即验证生效。</summary>
    public async Task<bool> ImportYktShareTextAsync(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            YktShareStatusIsError = true;
            YktShareStatus = "会话内容为空，请先复制另一台设备的雨课堂会话。";
            return false;
        }

        try
        {
            var session = YktSession.ParseCookieString(rawText);
            YktShareStatusIsError = false;
            YktShareStatus = "正在验证并同步共享会话…";

            var ok = await AdoptSessionAsync(session).ConfigureAwait(true);
            if (ok && _api is not null)
            {
                YktShareStatusIsError = false;
                YktShareStatus = "已导入共用会话并验证通过，双端现共用同一登录态。";
                ShowToast("已导入雨课堂共享会话");
                return true;
            }

            YktShareStatusIsError = true;
            YktShareStatus = string.IsNullOrWhiteSpace(AuthWarning)
                ? "导入的会话未能通过雨课堂校验，请确认来源设备仍处于已登录状态。"
                : AuthWarning;
            return false;
        }
        catch (ArgumentException ex)
        {
            YktShareStatusIsError = true;
            YktShareStatus = ex.Message;
            return false;
        }
    }

    /// <summary>侧栏「打开雨课堂」下方的常用平台二级快捷菜单是否展开（默认收起）。</summary>
    [ObservableProperty]
    private bool _quickLinksExpanded;

    public string QuickLinksChevronGlyph => QuickLinksExpanded ? "\uF078" : "\uF054";

    partial void OnQuickLinksExpandedChanged(bool value) => OnPropertyChanged(nameof(QuickLinksChevronGlyph));

    public void ToggleQuickLinks() => QuickLinksExpanded = !QuickLinksExpanded;

    /// <summary>在应用内免登打开当前配置的雨课堂主页，避免去外部浏览器重新扫码触发单端互踢。</summary>
    public void OpenYuketangHome()
    {
        var baseUrl = _session?.BaseUrl ?? AppSettings.Current.YktBaseUrl;
        OpenPortalSite(YktUrls.HomeUrl(baseUrl), YktUrls.GetEditionName(baseUrl), syncYktSession: true);
    }

    /// <summary>快捷打开学习通主页（应用内复用已登录会话）。</summary>
    public void OpenChaoxingHome() =>
        OpenPortalSite("https://i.chaoxing.com", "学习通");

    /// <summary>快捷打开批改网主页（应用内复用已登录会话）。</summary>
    public void OpenPigaiHome() =>
        OpenPortalSite("https://www.pigai.org/", "批改网");

    /// <summary>快捷打开教务系统（优先使用设置页已保存的网址；通用模式未配置时引导前往账号设置填写）。</summary>
    public void OpenJwPortal()
    {
        var configured = JwEffectiveLoginUrl;
        if (PlatformUrlValidator.TryGetSafeWebUri(configured, out var parsed))
        {
            OpenPortalSite(parsed.AbsoluteUri, "教务系统");
            return;
        }
        if (IsCampusZcst)
        {
            OpenPortalSite(AppSettings.ZcstJwLoginUrl, "教务系统");
            return;
        }
        TimetableStatus = "请先在「设置 → 账号」填写本校正方教务系统登录页网址";
        OpenAccountSettings();
    }

    /// <summary>快捷打开本校信息门户（未配置时：珠科预设回落珠科门户，通用模式引导前往设置填写）。</summary>
    public void OpenSchoolOa()
    {
        var configured = AppSettings.Current.SchoolOaUrl;
        var isLegacy = string.IsNullOrWhiteSpace(configured)
            || configured.Trim().TrimEnd('/').Equals(AppSettings.LegacySchoolOaUrl, StringComparison.OrdinalIgnoreCase);
        if (!isLegacy && PlatformUrlValidator.TryGetSafeWebUri(configured, out var parsed))
        {
            OpenPortalSite(parsed.AbsoluteUri, IsCampusZcst ? "珠海科技学院信息门户" : "学校信息门户");
            return;
        }
        if (IsCampusZcst || EnableZcstCampusServices)
        {
            OpenPortalSite(AppSettings.ZcstSchoolOaUrl, "珠海科技学院信息门户");
            return;
        }
        SchoolOaStatus = "请先填写本校信息门户网址并保存";
        OnPropertyChanged(nameof(HasSchoolOaStatus));
        OpenSettings();
    }

    /// <summary>在桌面端打开一个新的应用内浏览器窗口（供工具栏多开按钮或页面 target="_blank" 调用）。</summary>
    internal void RequestInAppWeb(string url, string? title)
    {
        if (!PlatformUrlValidator.TryGetSafeWebUri(url, out var safeUri)) return;
        var target = safeUri.AbsoluteUri;
        if (InAppWebRequested is { } openInApp)
        {
            openInApp(target, title);
            return;
        }
        PlatformServices?.OpenUrl(target);
    }

    private void OpenPortalSite(string url, string title, bool syncYktSession = false)
    {
        if (!PlatformUrlValidator.TryGetSafeWebUri(url, out var safeUri)) return;
        var target = safeUri.AbsoluteUri;

        if (OperatingSystem.IsAndroid())
        {
            if (syncYktSession && _session is not null)
                PlatformServices?.SyncYktWebViewSession(_session);
            ExamWebUrl = target;
            return;
        }

        if (InAppWebRequested is { } openInApp)
        {
            openInApp(target, title);
            return;
        }

        PlatformServices?.OpenUrl(target);
    }

    internal static string FormatYktAuthFailureWarning(int? errorCode) => errorCode == 401000
        ? "雨课堂服务端会话已失效（可能因服务端定期回收，或在其他浏览器/微信端重新登录被顶掉），请到 设置 → 账号 或应用内雨课堂窗口重新登录。"
        : "雨课堂登录态已失效，请到 设置 → 账号 或应用内雨课堂窗口重新登录。";

    /// <summary>
    /// 兜底登录：直接使用粘贴的 cookie 字符串建立会话。
    /// 适用于 WebView2 运行时缺失、扫码窗口无法显示的机器。
    /// </summary>
    public async Task<bool> UseCookieAsync(string rawCookie)
    {
        try
        {
            var session = YktSession.ParseCookieString(rawCookie);
            return await AdoptSessionAsync(session).ConfigureAwait(true);
        }
        catch (ArgumentException ex)
        {
            LoginStatusText = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 统一替换/释放当前雨课堂 API 实例：先退订旧实例的 <see cref="IYktApi.SessionRefreshed"/> 再释放，
    /// 配合回调中的实例引用比对彻底杜绝旧会话的迟到 <c>Set-Cookie</c> 覆写新登录会话。
    /// </summary>
    internal void ReplaceYktApi(IYktApi? next)
    {
        var old = _api;
        if (ReferenceEquals(old, next)) return;

        _api = next;
        YktPpt.BindApi(next);
        if (old is not null)
        {
            if (_yktRefreshHandler is not null)
                old.SessionRefreshed -= _yktRefreshHandler;
            _yktRefreshHandler = null;
            old.Dispose();
        }
        if (next is not null)
        {
            Action<YktSession> handler = refreshed => OnYktSessionRefreshed(next, refreshed);
            _yktRefreshHandler = handler;
            next.SessionRefreshed += handler;
        }
    }

    internal bool TryApplyYktSessionRefreshOnUiThread(IYktApi source, YktSession refreshed)
    {
        if (!ReferenceEquals(_api, source) || _session is null) return false;
        _session = refreshed;
        if (refreshed.UniversityId > 0 && refreshed.UniversityId != AppSettings.Current.UniversityId)
        {
            AppSettings.Current.UniversityId = refreshed.UniversityId;
            AppSettings.Current.Save();
        }
        return true;
    }

    private void OnYktSessionRefreshed(IYktApi source, YktSession refreshed)
    {
        // Set-Cookie 回调来自网络线程池，统一回 UI 线程校验来源实例后更新内存会话并落盘。
        Dispatcher.UIThread.Post(async void () =>
        {
            try
            {
                if (!TryApplyYktSessionRefreshOnUiThread(source, refreshed)) return;
                await SaveSessionStateAsync("session-refreshed", validated: true).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                SessionDiagnostics.Write("session-refresh-save-failed", _sessionFile, ex.GetType().Name);
            }
        });
    }

    private async Task SaveSessionStateAsync(
        string eventName,
        bool newLogin = false,
        bool validated = false,
        YktAuthExpiredException? authFailure = null)
    {
        if (_session is null) return;

        var previous = _sessionFile;
        var now = DateTimeOffset.Now;
        var file = SessionFile.From(_session);
        file.SavedAt = newLogin ? now : previous?.SavedAt ?? now;
        file.LastValidatedAt = newLogin || validated ? now : previous?.LastValidatedAt;
        file.LastAuthFailureAt = newLogin || validated
            ? null
            : authFailure is not null ? now : previous?.LastAuthFailureAt;
        file.LastAuthFailureCode = newLogin || validated
            ? null
            : authFailure?.ErrorCode ?? previous?.LastAuthFailureCode;

        if (!newLogin && previous is not null)
        {
            file.UserName = previous.UserName;
            file.UserSubtitle = previous.UserSubtitle;
            file.UserAvatarUrl = previous.UserAvatarUrl;
        }

        _sessionFile = file;
        await _sessionStore.SaveAsync(file).ConfigureAwait(true);
        SessionDiagnostics.Write(eventName, file, authFailure?.FormatDiagnosticDetail());
        if (newLogin || eventName is "refreshed" or "shared-import")
            ScheduleCloudPushRegistrationSync();
    }

    private async Task RecordSessionValidatedAsync()
    {
        try
        {
            await SaveSessionStateAsync("validated", validated: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SessionDiagnostics.Write("state-save-failed", _sessionFile, ex.GetType().Name);
        }
    }

    private async Task RecordSessionAuthFailureAsync(YktAuthExpiredException ex)
    {
        try
        {
            await SaveSessionStateAsync("auth-failed", authFailure: ex).ConfigureAwait(true);
        }
        catch (Exception saveError)
        {
            SessionDiagnostics.Write("state-save-failed", _sessionFile, saveError.GetType().Name);
        }
    }

    private async Task<bool> AdoptSessionAsync(YktSession session)
    {
        // 登录页可能在「后台自动检测」轮询：会话一经接管，那套轮询就是僵尸循环，
        // 会继续把「仍在等待扫码…」写进状态栏（主界面里也看得到）。必须取消。
        // 从 CompleteLoginAsync 自己走进来时这是「取消自己」，无害：
        // 循环已经越过 WaitForLoginAsync，finally 的 ReferenceEquals 判断不受影响。
        _loginCts?.Cancel();

        _session = session;
        if (session.UniversityId > 0 && session.UniversityId != AppSettings.Current.UniversityId)
        {
            AppSettings.Current.UniversityId = session.UniversityId;
            AppSettings.Current.Save();
        }
        PlatformServices?.SyncYktWebViewSession(session);

        // 先停自动同步：它的循环可能正用着旧 _api（自动同步不走 _isSyncing，
        // 仅靠下面的 WaitForSyncToStopAsync 等不到它）。
        await AutoSync.StopAsync().ConfigureAwait(true);

        // 上一轮同步可能还在跑且正用着旧 _api：先取消并等它彻底结束再换。
        // 直接 Dispose 在途的 YktApiClient，下一个节流请求会撞上已释放的
        // SemaphoreSlim，界面报「发生未预期的错误：Cannot access a disposed object」；
        // 而且此时 RefreshAsync 的 _isSyncing 守卫会把新同步降级成「取消」，
        // 最终卡在登录页（State=Error/NeedsLogin）却显示已登录。
        await WaitForSyncToStopAsync().ConfigureAwait(true);

        ReplaceYktApi(new YktApiClient(session));
        NotifyAccountChanged();

        await SaveSessionStateAsync("login-saved", newLogin: true).ConfigureAwait(true);

        ShowCookieInput = false;
        ErrorMessage = string.Empty;
        AuthWarning = string.Empty;
        LoginPageOpen = null; // 从设置页的登录覆盖层进来的，登录完成后收起它。
        State = AppState.Syncing;
        LoginStatusText = "已登录";
        await RunRefreshCoreAsync().ConfigureAwait(true);

        // 登录成功即启动自动同步（与 InitializeAsync 恢复会话的路径一致），
        // 否则本次会话收不到新作业通知；失败则保持停止，避免空转报错。
        if (State == AppState.Ready)
            await AutoSync.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);

        return State == AppState.Ready;
    }

    /// <summary>取消当前同步并等它收尾完成（手动与自动都不在途），供替换/销毁 _api 前调用。</summary>
    private async Task WaitForSyncToStopAsync()
    {
        if (IsSyncing)
        {
            _syncCts?.Cancel();
            // 同步在 Task.Run 里跑、finally 回到 UI 线程收尾；这里 await 让出，
            // 不会死锁。取消在请求间隙生效，通常 200ms 节流间隔内就会停。
            while (IsSyncing)
                await Task.Delay(50).ConfigureAwait(true);
        }

        // 自动同步不走 _isSyncing：拿到互斥锁才确认没有任何同步在途。
        await _syncGate.WaitAsync().ConfigureAwait(true);
        _syncGate.Release();
    }

    /// <summary>
    /// 平台相关操作（打开 URL 等），由各平台头在启动时注入
    /// （Desktop 见 Program.Main 里的 DesktopPlatformServices）。
    /// 静态注入与 <see cref="WebViewAccessor"/> 同款：项目没有 DI 容器，
    /// ViewModel 由 App 直接 new。未注入的平台（Android/Browser/iOS 尚未接入）
    /// 调用会被静默忽略——与原先 Process.Start 失败被吞掉的行为一致。
    /// </summary>
    public static IPlatformServices? PlatformServices { get; set; }

    /// <summary>
    /// 「为安装更新而退出应用」的钩子，由平台头指派（桌面头指到 <c>MainWindow.QuitForReal</c>）。
    /// <para>
    /// 为什么不直接在 <see cref="IPlatformServices"/> 的实现里写 <c>Shutdown()</c>：
    /// 桌面头退出前还要做收尾（<c>PrepareForShutdown</c> 持久化小组件位置），
    /// 绕过它会让小组件位置丢失。而这个钩子必须由桌面头自己接，
    /// 因为共享项目拿不到桌面头的 <c>MainWindow</c> 类型。
    /// </para>
    /// <para>未指派时 <see cref="DesktopPlatformServices"/> 会退回直接关停应用。</para>
    /// </summary>
    public static Action? ExitForUpdate { get; set; }

    /// <summary>
    /// 提供当前登录页里的 WebView，用于退出登录时清除它内部的 Cookie。
    /// 用委托是因为 ViewModel 不该直接依赖视图控件。
    /// </summary>
    public static Func<Avalonia.Controls.NativeWebView?>? WebViewAccessor { get; set; }

    /// <summary>
    /// 学习通登录页里的 WebView（<see cref="WebViewAccessor"/> 是雨课堂那个）。
    /// 两个登录页各有自己的 WebView，退出登录必须清对应的那个。
    /// </summary>
    public static Func<Avalonia.Controls.NativeWebView?>? ChaoxingWebViewAccessor { get; set; }

    /// <summary>批改网登录页里的 WebView（同上，三者互不相同）。</summary>
    public static Func<Avalonia.Controls.NativeWebView?>? PigaiWebViewAccessor { get; set; }

    /// <summary>
    /// 系统通知实现。由平台头在启动时注入（桌面端为 <c>WindowsNotifier</c>），
    /// 未注入时退化为 <see cref="NullNotifier"/>，非 Windows 平台也能正常跑。
    /// </summary>
    public static INotifier Notifier { get; set; } = new NullNotifier();

    /// <summary>自动同步与「新作业」通知。</summary>
    public AutoSyncService AutoSync { get; }

    /// <summary>上课提醒（「上课前 N 分钟」发系统通知）。</summary>
    public ClassReminderService ClassReminder { get; }

    /// <summary>截止提醒与逾期汇总（生命周期由应用退出路径统一收尾）。</summary>
    public ReminderService Reminder { get; }

    /// <summary>
    /// 同步后的全量事项，供桌面小组件复用。
    /// 小组件据此渲染，不再单独请求网络，从而与主界面始终一致。
    /// </summary>
    public IReadOnlyList<TodoItemViewModel> WidgetSource => _cache;

    /// <summary>
    /// 同步完成（或退出登录清空数据）后触发，供小组件刷新（由桌面头订阅）。
    /// 契约：始终在 UI 线程触发，订阅方可以直接操作窗口与控件。
    /// </summary>
    public event EventHandler? Synced;

    /// <summary>
    /// 桌面端请求在应用内浏览器窗口打开平台 URL（由 MainWindow 订阅并管理 InAppWebWindow）。
    /// </summary>
    public event Action<string, string?>? InAppWebRequested;

    /// <summary>桌面端是否在应用内窗口打开三源页面（自动复用并续期登录态）。</summary>
    [ObservableProperty]
    private bool _openLinksInApp = AppSettings.Current.OpenLinksInApp;

    partial void OnOpenLinksInAppChanged(bool value)
    {
        AppSettings.Current.OpenLinksInApp = value;
        AppSettings.Current.Save();
        OnPropertyChanged(nameof(OpenSourceTooltip));
    }

    /// <summary>
    /// 用户切换了「显示桌面小组件」。由桌面头订阅并负责真正的显示/隐藏——
    /// 共享项目不该直接操作窗口。
    /// </summary>
    public event EventHandler? WidgetVisibilityRequested;

    /// <summary>小组件是否已启用（持久化在 settings.json）。</summary>
    [ObservableProperty]
    private bool _widgetEnabled = AppSettings.Current.WidgetVisible;

    /// <summary>设置页开关改动（设置页双向绑定 → 走统一的切换路径）。</summary>
    partial void OnWidgetEnabledChanged(bool value)
    {
        if (value != AppSettings.Current.WidgetVisible) SetWidgetEnabled(value);
    }

    /// <summary>点窗口「关闭」的行为（0 = 最小化到托盘，1 = 直接退出；仅桌面生效）。</summary>
    [ObservableProperty]
    private int _closeBehaviorIndex = AppSettings.Current.CloseBehaviorIndex;

    partial void OnCloseBehaviorIndexChanged(int value)
    {
        AppSettings.Current.CloseBehaviorIndex = value;
        AppSettings.Current.Save();
    }

    /// <summary>发现新作业时是否发系统通知（持久化在 settings.json）。</summary>
    [ObservableProperty]
    private bool _notifyOnNewHomework = AppSettings.Current.NotifyOnNewHomework;

    partial void OnNotifyOnNewHomeworkChanged(bool value)
    {
        AppSettings.Current.NotifyOnNewHomework = value;
        AppSettings.Current.Save();
    }

    /// <summary>是否在截止前发「即将截止」提醒。</summary>
    [ObservableProperty]
    private bool _notifyDueSoon = AppSettings.Current.NotifyDueSoon;

    partial void OnNotifyDueSoonChanged(bool value)
    {
        AppSettings.Current.NotifyDueSoon = value;
        AppSettings.Current.Save();
        RefreshBackgroundReminders();
    }

    /// <summary>临近截止提醒提前量（分钟）。</summary>
    [ObservableProperty]
    private int _dueSoonMinutes = AppSettings.Current.DueSoonMinutes;

    partial void OnDueSoonMinutesChanged(int value)
    {
        var minutes = AppSettings.NormalizeDueSoonMinutes(value);
        AppSettings.Current.DueSoonMinutes = minutes;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(DueSoonMinutes)); // 夹取后回写界面
        RefreshBackgroundReminders();
    }

    /// <summary>是否每天发一条逾期汇总。</summary>
    [ObservableProperty]
    private bool _notifyOverdue = AppSettings.Current.NotifyOverdue;

    partial void OnNotifyOverdueChanged(bool value)
    {
        AppSettings.Current.NotifyOverdue = value;
        AppSettings.Current.Save();
        RefreshBackgroundReminders();
    }

    /// <summary>逾期汇总发送时刻（HH:mm）。</summary>
    [ObservableProperty]
    private string _overdueDigestTime = AppSettings.Current.OverdueDigestTime;

    public TimeSpan? OverdueDigestTimeValue
    {
        get => TimeSpan.TryParse(OverdueDigestTime, out var value) ? value : null;
        set
        {
            if (value is null) return;
            OverdueDigestTime = $"{value.Value.Hours:00}:{value.Value.Minutes:00}";
        }
    }

    partial void OnOverdueDigestTimeChanged(string value)
    {
        var text = (value ?? string.Empty).Trim();
        if (!AppSettings.IsValidDigestTime(text)) return;
        AppSettings.Current.OverdueDigestTime = text;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(OverdueDigestTimeValue));
        RefreshBackgroundReminders();
    }

    /// <summary>当前平台是否支持开机自启（桌面 Windows 支持）。</summary>
    public bool SupportsAutoLaunch => PlatformServices?.SupportsAutoLaunch == true;

    /// <summary>是否随系统开机自动启动。</summary>
    [ObservableProperty]
    private bool _launchAtLogin = AppSettings.Current.LaunchAtLogin;

    partial void OnLaunchAtLoginChanged(bool value)
    {
        AppSettings.Current.LaunchAtLogin = value;
        AppSettings.Current.Save();

        // 平台不支持时不要留下「设置里是开、系统里没生效」的假象。
        if (PlatformServices is not { SupportsAutoLaunch: true } services)
        {
            if (value) SyncStatus = "当前平台不支持开机自启。";
            return;
        }

        var error = services.SetAutoLaunch(value);
        if (error is not null)
            SyncStatus = $"开机自启设置失败：{error}";
    }

    /// <summary>桌面平台专属的设置项（关闭行为、桌面小组件）是否显示。</summary>
    public bool ShowDesktopSettings => OperatingSystem.IsWindows();

    /// <summary>设置页是否打开（主界面内嵌页面，替代原外观浮层）。</summary>
    [ObservableProperty]
    private bool _settingsOpen;

    // ---------------- 同步与学期设置（设置页） ----------------

    /// <summary>
    /// 自动同步间隔（分钟，0 = 关闭）。改动即保存；已登录时立刻重启定时同步让新间隔生效。
    /// NumericUpDown 已在界面限定了范围，这里仍过一次归一化兜底（手改 settings.json 的路径）。
    /// </summary>
    [ObservableProperty]
    private int _autoRefreshMinutes = AppSettings.Current.AutoRefreshMinutes;

    [ObservableProperty]
    private int _completedAutoArchiveDays = AppSettings.NormalizeCompletedAutoArchiveDays(AppSettings.Current.CompletedAutoArchiveDays);

    private bool _viewingArchivedCompleted;
    private const int ArchivedCompletedPageSize = 25;
    private int _archivedCompletedLimit = ArchivedCompletedPageSize;

    public bool ViewingArchivedCompleted
    {
        get => _viewingArchivedCompleted;
        set
        {
            if (SetProperty(ref _viewingArchivedCompleted, value))
            {
                _archivedCompletedLimit = ArchivedCompletedPageSize;
                OnPropertyChanged(nameof(ShowCompletedArchiveBar));
                OnPropertyChanged(nameof(HasMoreArchivedCompleted));
                OnPropertyChanged(nameof(LoadMoreArchivedButtonText));
                ApplyFilter();
            }
        }
    }

    public bool HasMoreArchivedCompleted =>
        !IsSearching
        && SelectedNav?.Key == "completed"
        && _viewingArchivedCompleted
        && ArchivedCompletedCount > _archivedCompletedLimit;

    public string LoadMoreArchivedButtonText =>
        $"加载更多已归档（剩余 {Math.Max(0, ArchivedCompletedCount - _archivedCompletedLimit)} 项）";

    public void LoadMoreArchivedCompleted()
    {
        if (!HasMoreArchivedCompleted) return;
        _archivedCompletedLimit += ArchivedCompletedPageSize;
        ApplyFilter();
    }

    private void ResetViewingArchivedCompletedSilently()
    {
        _archivedCompletedLimit = ArchivedCompletedPageSize;
        if (!_viewingArchivedCompleted) return;
        _viewingArchivedCompleted = false;
        OnPropertyChanged(nameof(ViewingArchivedCompleted));
        OnPropertyChanged(nameof(ShowCompletedArchiveBar));
        OnPropertyChanged(nameof(HasMoreArchivedCompleted));
        OnPropertyChanged(nameof(LoadMoreArchivedButtonText));
    }

    [ObservableProperty]
    private int _recentCompletedCount;

    [ObservableProperty]
    private int _archivedCompletedCount;

    public bool IsArchiveDaysOff => CompletedAutoArchiveDays <= 0;
    public bool IsArchiveDays7 => CompletedAutoArchiveDays == 7;
    public bool IsArchiveDays14 => CompletedAutoArchiveDays == 14;
    public bool IsArchiveDays30 => CompletedAutoArchiveDays == 30;
    public bool IsArchiveDays60 => CompletedAutoArchiveDays == 60;

    public bool ShowCompletedArchiveBar =>
        !IsSearching && SelectedNav?.Key == "completed"
        && (RecentCompletedCount + ArchivedCompletedCount > 0 || ViewingArchivedCompleted);

    public string RecentCompletedTabText => $"近期 ({RecentCompletedCount})";

    public string ArchivedCompletedTabText => $"已归档 ({ArchivedCompletedCount})";

    public bool HasArchivedCompleted => ArchivedCompletedCount > 0;

    public string CompletedArchiveDaysButtonText =>
        CompletedAutoArchiveDays <= 0 ? "自动归档：关闭" : $"超 {CompletedAutoArchiveDays} 天归档";

    public string CompletedArchiveRuleHint =>
        CompletedAutoArchiveDays <= 0
            ? "当前展示全部已完成记录（自动归档已关闭）"
            : $"超过 {CompletedAutoArchiveDays} 天的已完成事项自动收入归档，加快列表加载（全局搜索仍可检索）";

    partial void OnCompletedAutoArchiveDaysChanged(int value)
    {
        var normalized = AppSettings.NormalizeCompletedAutoArchiveDays(value);
        if (normalized != value)
        {
            CompletedAutoArchiveDays = normalized;
            return;
        }

        AppSettings.Current.CompletedAutoArchiveDays = normalized;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(IsArchiveDaysOff));
        OnPropertyChanged(nameof(IsArchiveDays7));
        OnPropertyChanged(nameof(IsArchiveDays14));
        OnPropertyChanged(nameof(IsArchiveDays30));
        OnPropertyChanged(nameof(IsArchiveDays60));
        OnPropertyChanged(nameof(CompletedArchiveDaysButtonText));
        OnPropertyChanged(nameof(CompletedArchiveRuleHint));
        OnPropertyChanged(nameof(SettingsReminderSummary));
        if (normalized <= 0 && ViewingArchivedCompleted)
            ViewingArchivedCompleted = false;
        ApplyFilter();
        RefreshNavState();
    }

    partial void OnRecentCompletedCountChanged(int value)
    {
        OnPropertyChanged(nameof(RecentCompletedTabText));
        OnPropertyChanged(nameof(ShowCompletedArchiveBar));
    }

    partial void OnArchivedCompletedCountChanged(int value)
    {
        OnPropertyChanged(nameof(ArchivedCompletedTabText));
        OnPropertyChanged(nameof(HasArchivedCompleted));
        OnPropertyChanged(nameof(ShowCompletedArchiveBar));
    }

    public void SetCompletedAutoArchiveDays(int days) =>
        CompletedAutoArchiveDays = AppSettings.NormalizeCompletedAutoArchiveDays(days);

    public void SetViewingArchivedCompleted(bool archived)
    {
        if (archived && ArchivedCompletedCount <= 0)
        {
            ViewingArchivedCompleted = false;
            return;
        }
        ViewingArchivedCompleted = archived;
    }

    /// <summary>
    /// 判定一条已完成事项是否已超过自动归档阈值。
    /// 基准时间按「结束时间 → 截止时间 → 发布时间」依次取首个非空值；均为空（无日期自建事项）时不强制归档。
    /// </summary>
    internal static bool IsCompletedItemArchived(TodoItem model, int archiveDays, DateTimeOffset now)
    {
        if (archiveDays <= 0) return false;
        var referenceTime = model.EndAt ?? model.EffectiveDueAt ?? model.PublishedAt;
        if (referenceTime is not { } t) return false;
        return t < now.AddDays(-archiveDays);
    }

    public bool IsAutoSyncOff => AutoRefreshMinutes == 0;
    public bool IsAutoSync15 => AutoRefreshMinutes == 15;
    public bool IsAutoSync30 => AutoRefreshMinutes == 30;
    public bool IsAutoSync60 => AutoRefreshMinutes == 60;

    partial void OnAutoRefreshMinutesChanged(int value)
    {
        var minutes = AppSettings.NormalizeRefreshMinutes(value);
        AppSettings.Current.AutoRefreshMinutes = minutes;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(IsAutoSyncOff));
        OnPropertyChanged(nameof(IsAutoSync15));
        OnPropertyChanged(nameof(IsAutoSync30));
        OnPropertyChanged(nameof(IsAutoSync60));
        OnPropertyChanged(nameof(SettingsReminderSummary));
        // 只重启正在跑/该跑的自动同步：未登录或同步未就绪时不碰，避免空转。
        // 不能只看 _api：只登录学习通/批改网的用户 _api 恒为 null，而自动同步是跑着的
        // （InitializeAsync/RefreshAsync 在任一附加来源存在时都会启动它）——
        // 那样把间隔改成 0 也不会停、改成别的值也不会生效，要重启才生效。
        var hasAnySource = _api is not null || _chaoxingCookie is not null || _pigaiCookie is not null;
        if (State == AppState.Ready && (hasAnySource || AutoSync.IsRunning) && AutoSync.IntervalMinutes != minutes)
            _ = AutoSync.StartAsync(minutes);

        if (!App.DeferInitialLoad && State == AppState.Ready
            && (!string.IsNullOrWhiteSpace(Electricity.Account) || ElectricityReminder.IsRunning)
            && ElectricityReminder.IntervalMinutes != minutes)
        {
            _ = ElectricityReminder.StartAsync(minutes);
        }
    }

    /// <summary>
    /// 上课前多少分钟提醒（0 = 不提醒）。改动即保存，并立刻按新值启停提醒轮询。
    /// <para>NumericUpDown 已在界面限定范围，这里仍过一次归一化兜底（手改 settings.json 的路径）。</para>
    /// </summary>
    [ObservableProperty]
    private int _classReminderMinutes = AppSettings.Current.ClassReminderMinutes;

    public bool IsClassRemindOff => ClassReminderMinutes == 0;
    public bool IsClassRemind10 => ClassReminderMinutes == 10;
    public bool IsClassRemind15 => ClassReminderMinutes == 15;
    public bool IsClassRemind30 => ClassReminderMinutes == 30;

    partial void OnClassReminderMinutesChanged(int value)
    {
        var minutes = AppSettings.NormalizeClassReminderMinutes(value);
        AppSettings.Current.ClassReminderMinutes = minutes;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(IsClassRemindOff));
        OnPropertyChanged(nameof(IsClassRemind10));
        OnPropertyChanged(nameof(IsClassRemind15));
        OnPropertyChanged(nameof(IsClassRemind30));
        OnPropertyChanged(nameof(SettingsReminderSummary));

        // 按新值启停：0 或「没设学期基准」都不跑，避免空转。
        if (ClassReminderEnabled) _ = ClassReminder.StartAsync();
        else _ = ClassReminder.StopAsync();
        RefreshBackgroundReminders();
    }

    /// <summary>
    /// 上课提醒为什么没生效（有原因才显示给用户）。
    /// <para>
    /// 光有「提前 N 分钟」的输入框不够——没设学期第一周时它一点用都没有，
    /// 必须把原因说出来，否则用户只会觉得提醒坏了。
    /// </para>
    /// </summary>
    public string? ClassReminderHint
    {
        get
        {
            if (AppSettings.Current.ClassReminderMinutes <= 0) return null;
            if (string.IsNullOrWhiteSpace(CurrentTermStartDate))
                return "上课提醒需要「学期第一周的周一」才能算出今天几点上课，请在上面的「学期」里填写。";
            if (_scheduleFile.Items.Count == 0)
                return "还没有课表，导入后上课提醒才会生效。";
            if (!Notifier.IsAvailable)
                return $"系统通知不可用：{Notifier.UnavailableReason}";
            return null;
        }
    }

    /// <summary>是否显示上课提醒的提示。</summary>
    public bool HasClassReminderHint => ClassReminderHint is not null;

    private void RaiseClassReminderHint()
    {
        OnPropertyChanged(nameof(ClassReminderHint));
        OnPropertyChanged(nameof(HasClassReminderHint));
    }

    /// <summary>学年起始年（学期代码 = 年 × 100 + 学期序号，如 202601 = 2026-2027 学年第一学期）。</summary>
    [ObservableProperty]
    private int _termYear = AppSettings.ResolveDisplayTerm(AppSettings.Current.Term) / 100;

    /// <summary>学期序号下标：0 = 第一学期，1 = 第二学期。</summary>
    [ObservableProperty]
    private int _termHalfIndex = Math.Clamp(AppSettings.ResolveDisplayTerm(AppSettings.Current.Term) % 100 - 1, 0, 1);

    /// <summary>
    /// 切换学期。课程列表按学期过滤，跨学期的增量签名没有意义，因此切换后
    /// 丢掉待办缓存基准、全量重拉一次。未登录时只保存设置，登录后生效。
    /// </summary>
    [RelayCommand]
    private async Task ApplyTermAsync()
    {
        var term = TermYear * 100 + TermHalfIndex + 1;
        if (term == AppSettings.Current.Term)
        {
            SyncStatus = "学期未变化";
            return;
        }

        AppSettings.Current.Term = term;
        AppSettings.Current.Save();
        RebuildTimetable();
        RefreshTodayClasses();
        RaiseClassReminderHint();
        RefreshBackgroundReminders();
        NotifyHomeWidgetsDirty();

        if (_session is null)
        {
            SyncStatus = "学期设置已保存，登录后生效";
            return;
        }

        // 与换账号同理：先停自动同步、等在途同步收尾，再换 API 实例。
        await AutoSync.StopAsync().ConfigureAwait(true);
        await WaitForSyncToStopAsync().ConfigureAwait(true);

        var old = _session;
        _session = new YktSession
        {
            SessionId = old.SessionId,
            CsrfToken = old.CsrfToken,
            LoginType = old.LoginType,
            ExpiresAt = old.ExpiresAt,
            UniversityId = old.UniversityId,
            Term = term,
        };
        ReplaceYktApi(new YktApiClient(_session));
        NotifyAccountChanged();
        await SaveSessionStateAsync("term-changed").ConfigureAwait(true);

        // 清掉增量同步基准：旧学期的签名与按课全量时间戳对新学期无意义。
        _cacheFile = null;

        await RunRefreshCoreAsync().ConfigureAwait(true);
        if (State == AppState.Ready)
            await AutoSync.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
    }

    /// <summary>设置页的选项卡：0 = 设置，1 = 账号，2 = 课表，3 = 关于。</summary>
    [ObservableProperty]
    private int _settingsTabIndex;

    public bool SettingsTab0Active => SettingsTabIndex == 0;
    public bool SettingsTab1Active => SettingsTabIndex == 1;
    public bool SettingsTab2Active => SettingsTabIndex == 2;
    public bool SettingsTab3Active => SettingsTabIndex == 3;

    partial void OnSettingsTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SettingsTab0Active));
        OnPropertyChanged(nameof(SettingsTab1Active));
        OnPropertyChanged(nameof(SettingsTab2Active));
        OnPropertyChanged(nameof(SettingsTab3Active));
    }

    /// <summary>移动端设置页当前所在页面：Hub 为分组主页，其余为直达扁平子页（无电脑端折叠下拉框）。</summary>
    [ObservableProperty]
    private MobileSettingsPage _currentMobileSettingsPage = MobileSettingsPage.Hub;

    public bool SettingsMobileAtHub => CurrentMobileSettingsPage == MobileSettingsPage.Hub;
    public bool SettingsMobileInSubpage => CurrentMobileSettingsPage != MobileSettingsPage.Hub;

    public bool IsMobileSettingsCloudAccount => CurrentMobileSettingsPage == MobileSettingsPage.CloudAccount;
    public bool IsMobileSettingsPlatformAccounts => CurrentMobileSettingsPage == MobileSettingsPage.PlatformAccounts;
    public bool IsMobileSettingsCampus => CurrentMobileSettingsPage == MobileSettingsPage.Campus;
    public bool IsMobileSettingsTimetable => CurrentMobileSettingsPage == MobileSettingsPage.Timetable;
    public bool IsMobileSettingsUtility => CurrentMobileSettingsPage == MobileSettingsPage.Utility;
    public bool IsMobileSettingsAppearance => CurrentMobileSettingsPage == MobileSettingsPage.Appearance;
    public bool IsMobileSettingsSyncReminder => CurrentMobileSettingsPage == MobileSettingsPage.SyncReminder;
    public bool IsMobileSettingsCloudPush => CurrentMobileSettingsPage == MobileSettingsPage.CloudPush;
    public bool IsMobileSettingsWidgets => CurrentMobileSettingsPage == MobileSettingsPage.Widgets;
    public bool IsMobileSettingsUpdateAbout => CurrentMobileSettingsPage == MobileSettingsPage.UpdateAbout;
    public bool IsMobileSettingsBackupStatus => CurrentMobileSettingsPage == MobileSettingsPage.BackupStatus;
    public bool IsMobileSettingsSmartParse => CurrentMobileSettingsPage == MobileSettingsPage.SmartParse;

    public string SettingsMobileSubpageTitle => CurrentMobileSettingsPage switch
    {
        MobileSettingsPage.CloudAccount => "云账号与配置云同步",
        MobileSettingsPage.PlatformAccounts => "学习平台与校园账号",
        MobileSettingsPage.Campus => "校园环境与功能模块",
        MobileSettingsPage.Timetable => "课程表与作息",
        MobileSettingsPage.Utility => UtilitySectionTitle,
        MobileSettingsPage.Appearance => "外观与壁纸",
        MobileSettingsPage.SyncReminder => "同步、提醒与归档",
        MobileSettingsPage.CloudPush => "云推送与实况通知",
        MobileSettingsPage.Widgets => "桌面小组件",
        MobileSettingsPage.UpdateAbout => "应用更新与关于",
        MobileSettingsPage.BackupStatus => "数据备份与运行状态",
        MobileSettingsPage.SmartParse => "群消息智能识别",
        _ => "设置",
    };

    partial void OnCurrentMobileSettingsPageChanged(MobileSettingsPage value)
    {
        OnPropertyChanged(nameof(SettingsMobileAtHub));
        OnPropertyChanged(nameof(SettingsMobileInSubpage));
        OnPropertyChanged(nameof(SettingsMobileSubpageTitle));
        OnPropertyChanged(nameof(IsMobileSettingsCloudAccount));
        OnPropertyChanged(nameof(IsMobileSettingsPlatformAccounts));
        OnPropertyChanged(nameof(IsMobileSettingsCampus));
        OnPropertyChanged(nameof(IsMobileSettingsTimetable));
        OnPropertyChanged(nameof(IsMobileSettingsUtility));
        OnPropertyChanged(nameof(IsMobileSettingsAppearance));
        OnPropertyChanged(nameof(IsMobileSettingsSyncReminder));
        OnPropertyChanged(nameof(IsMobileSettingsCloudPush));
        OnPropertyChanged(nameof(IsMobileSettingsWidgets));
        OnPropertyChanged(nameof(IsMobileSettingsUpdateAbout));
        OnPropertyChanged(nameof(IsMobileSettingsBackupStatus));
        OnPropertyChanged(nameof(IsMobileSettingsSmartParse));
    }

    public string SettingsThemeSummary
    {
        get
        {
            var theme = ThemeModeIndex switch
            {
                0 => "浅色主题",
                1 => "深色主题",
                _ => "跟随系统",
            };
            return HasWallpaper ? $"{theme} · 自定义壁纸" : theme;
        }
    }

    public string SettingsCloudAccountSummary
    {
        get
        {
            if (IsCloudAccountSignedIn && !string.IsNullOrWhiteSpace(CloudAccountUserId))
                return $"@{CloudAccountUserId} · {(CloudSyncEnabled ? CloudSyncStateLabel : "未开启配置同步")}";
            if (HasPendingCloudRegistration)
                return "注册申请等待管理员审批";
            return "登录云账号，多端同步待办与全部配置";
        }
    }

    public string SettingsPlatformAccountsSummary
    {
        get
        {
            var connected = new List<string>();
            if (!NoYktAccount) connected.Add("雨课堂");
            if (HasChaoxingSession) connected.Add("学习通");
            if (HasPigaiSession) connected.Add("批改网");
            return connected.Count > 0
                ? $"已连接 {string.Join(" · ", connected)}"
                : "雨课堂 · 学习通 · 批改网 · 教务系统";
        }
    }

    public string SettingsAccountSummary
    {
        get
        {
            var connected = new List<string>();
            if (IsCloudAccountSignedIn && !string.IsNullOrWhiteSpace(CloudAccountUserId))
                connected.Add($"云账号 @{CloudAccountUserId}");
            else if (HasPendingCloudRegistration)
                connected.Add("云账号待审批");
            if (!NoYktAccount) connected.Add("雨课堂");
            if (HasChaoxingSession) connected.Add("学习通");
            if (HasPigaiSession) connected.Add("批改网");
            return connected.Count > 0
                ? $"已连接 {string.Join(" · ", connected)}"
                : "云账号 · 雨课堂 · 学习通 · 批改网";
        }
    }

    public string SettingsCampusSummary =>
        $"{(IsCampusZcst ? "珠海科技学院预设" : "全国高校通用")} · {YktEditionName}";

    public string SettingsTimetableSummary =>
        $"{PeriodsEditor.ProfilesSummary} · {ScheduleItemCount} 门课程";

    public string SettingsReminderSummary =>
        (AutoRefreshMinutes <= 0 ? "手动同步" : $"每 {AutoRefreshMinutes} 分钟同步")
        + " · "
        + (ClassReminderMinutes <= 0 ? "关闭课前提醒" : $"课前 {ClassReminderMinutes} 分钟")
        + " · "
        + (CompletedAutoArchiveDays <= 0 ? "不自动归档" : $"超 {CompletedAutoArchiveDays} 天归档");

    public string SettingsCloudPushSummary
    {
        get
        {
            var push = CloudPushEnabled ? "云推送已开启" : "云推送未开启";
            if (!ShowAndroidLiveClassControls) return push;
            var live = AndroidLiveClassEnabled ? "课程实况已开启" : "课程实况未开启";
            return $"{push} · {live}";
        }
    }

    public string SettingsUtilitySummary =>
        string.IsNullOrWhiteSpace(Electricity.Account)
            ? "未绑定完美校园学号"
            : $"学号 {Electricity.Account} · 低于 {Electricity.LowBalanceThreshold:0} 度预警";

    public void NotifySettingsHubSummaries()
    {
        OnPropertyChanged(nameof(SettingsThemeSummary));
        OnPropertyChanged(nameof(SettingsCloudAccountSummary));
        OnPropertyChanged(nameof(SettingsPlatformAccountsSummary));
        OnPropertyChanged(nameof(SettingsAccountSummary));
        OnPropertyChanged(nameof(SettingsCampusSummary));
        OnPropertyChanged(nameof(SettingsTimetableSummary));
        OnPropertyChanged(nameof(SettingsReminderSummary));
        OnPropertyChanged(nameof(SettingsCloudPushSummary));
        OnPropertyChanged(nameof(SettingsUtilitySummary));
    }

    /// <summary>切换桌面端设置页选项卡（0 = 设置，1 = 账号，2 = 课表，3 = 关于），同步映射移动端对应直达页。</summary>
    public void ShowSettingsTab(int index)
    {
        SettingsTabIndex = index;
        CurrentMobileSettingsPage = index switch
        {
            0 => MobileSettingsPage.Appearance,
            1 => MobileSettingsPage.PlatformAccounts,
            2 => MobileSettingsPage.Timetable,
            3 => MobileSettingsPage.UpdateAbout,
            _ => MobileSettingsPage.Hub,
        };

        // 进课表选项卡时把编辑器刷成当前全部时间表：上次编辑没保存的残留不该带进来。
        if (index == 2) PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
    }

    /// <summary>移动端直达指定设置子页（扁平无下拉框，直接展示目标卡片）。</summary>
    public void OpenMobileSettingsPage(MobileSettingsPage page)
    {
        SettingsTabIndex = page switch
        {
            MobileSettingsPage.CloudAccount or MobileSettingsPage.PlatformAccounts => 1,
            MobileSettingsPage.Timetable => 2,
            MobileSettingsPage.UpdateAbout or MobileSettingsPage.BackupStatus => 3,
            _ => 0,
        };
        if (page == MobileSettingsPage.Timetable)
            PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        CurrentMobileSettingsPage = page;
        NotifySettingsHubSummaries();
    }

    /// <summary>移动端从设置二级页返回 M3 分组主页。</summary>
    public void CloseSettingsSubpage()
    {
        CurrentMobileSettingsPage = MobileSettingsPage.Hub;
        NotifySettingsHubSummaries();
    }

    /// <summary>打开设置页（侧边栏齿轮按钮 / 移动底部导航「设置」）。</summary>
    public void OpenSettings()
    {
        ExitSearchForNavigation();
        CloseDetail();
        CurrentMobileSettingsPage = MobileSettingsPage.Hub;
        SettingsOpen = true;
        // 设置与课表都是整页覆盖，同时打开会互相遮挡。
        TimetableOpen = false;
        ExamInfoOpen = false;
        YktPptOpen = false;
        ElectricityOpen = false;
        JwImportOpen = false;
        DrawerOpen = false;
        NotifySettingsHubSummaries();
    }

    /// <summary>通知桌面设置页滚动定位到「同步与上课提醒」配置卡片。</summary>
    public event Action? ScrollToSyncSettingsRequested;

    /// <summary>通知桌面设置页滚动定位到「宿舍水电费」配置卡片。</summary>
    public event Action? ScrollToUtilitySettingsRequested;

    /// <summary>兼容旧跳转调用：桌面端切标签并滚动，移动端直达对应扁平子页。</summary>
    public void OpenSettingsSubpage(int index, string? section = null)
    {
        if (section == "sync")
        {
            SettingsTabIndex = 0;
            CurrentMobileSettingsPage = MobileSettingsPage.SyncReminder;
            ScrollToSyncSettingsRequested?.Invoke();
            return;
        }
        if (section == "utility")
        {
            SettingsTabIndex = 0;
            CurrentMobileSettingsPage = MobileSettingsPage.Utility;
            ScrollToUtilitySettingsRequested?.Invoke();
            return;
        }
        if (section == "widget")
        {
            SettingsTabIndex = 0;
            CurrentMobileSettingsPage = MobileSettingsPage.Widgets;
            return;
        }
        if (section == "cloud")
        {
            SettingsTabIndex = 1;
            CurrentMobileSettingsPage = MobileSettingsPage.CloudAccount;
            return;
        }
        ShowSettingsTab(index);
    }

    /// <summary>从水电费页快捷进入设置页（桌面端滚至水电费卡片，移动端直达宿舍水电费子页）。</summary>
    [RelayCommand]
    private void OpenUtilitySettings()
    {
        OpenSettings();
        OpenSettingsSubpage(0, "utility");
    }

    /// <summary>打开/关闭设置页（桌面端没有返回键，再点一次齿轮退出设置页）。</summary>
    public void ToggleSettings()
    {
        if (SettingsOpen) SettingsOpen = false;
        else OpenSettings();
    }

    // ---------------- 关于与更新检查 ----------------

    /// <summary>当前版本号（设置页「关于」显示）。</summary>
    public string AppVersionText => $"v{UpdateService.CurrentVersion}";

    /// <summary>当前数据目录（安装版为「安装目录\Data」，兼容模式为 %LOCALAPPDATA%\UniversityTodos）。</summary>
    public string DataDirectoryText => AppPaths.DataDirectory;

    /// <summary>数据存放模式说明，迁移时用来确认装的是哪种模式。</summary>
    public string DataStorageModeText => AppPaths.IsPortable
        ? "安装/便携模式：数据与 WebView2 缓存都在程序目录下（Data / Cache）。"
        : "兼容模式：数据仍在上一个版本的用户目录（exe 旁没有 portable.flag）。";

    /// <summary>在资源管理器中打开数据目录（设置页「关于」使用）。</summary>
    public void OpenDataDirectory() => PlatformServices?.OpenFolder(AppPaths.DataDirectory);

    [ObservableProperty]
    private bool _isCheckingUpdate;

    /// <summary>检查更新的结果文案。</summary>
    [ObservableProperty]
    private string _updateStatus = string.Empty;

    /// <summary>发现新版本时最新 release 的下载页地址（null = 无更新或未检查）。</summary>
    [ObservableProperty]
    private string? _updateUrl;

    /// <summary>是否显示「前往下载」按钮。</summary>
    public bool HasUpdateUrl => UpdateUrl is not null;

    partial void OnUpdateUrlChanged(string? value) => OnPropertyChanged(nameof(HasUpdateUrl));

    // ---------------- 直接下载并更新 ----------------

    /// <summary>
    /// 挑中的更新包（可能多个源各一个；第一个失败会自动换下一个）。
    /// 空 = 当前没有可下载的更新。
    /// </summary>
    private readonly List<UpdateService.PackageChoice> _updatePackages = [];

    /// <summary>下载校验后的包期（含 SHA256 与是否已校验）。</summary>
    private UpdateService.DownloadResult? _downloaded;

    /// <summary>下载中（按钮禁用、显示进度）。</summary>
    [ObservableProperty]
    private bool _isDownloadingUpdate;

    /// <summary>下载进度文案（如「已下载 42%」）。</summary>
    [ObservableProperty]
    private string _updateDownloadProgress = string.Empty;

    /// <summary>正在下载安装包（与「下载并更新」互不影响）。</summary>
    [ObservableProperty]
    private bool _isDownloadingInstaller;

    /// <summary>安装包下载进度（百分比 / 已下载 MB）。</summary>
    [ObservableProperty]
    private string _installerDownloadProgress = string.Empty;

    /// <summary>安装包下载结果/引导文案。</summary>
    [ObservableProperty]
    private string _installerDownloadStatus = string.Empty;

    /// <summary>最近一次下载成功的安装包路径（用于「打开下载文件夹」）。</summary>
    [ObservableProperty]
    private string? _downloadedInstallerPath;

    public bool HasDownloadedInstaller => !string.IsNullOrWhiteSpace(DownloadedInstallerPath);

    partial void OnDownloadedInstallerPathChanged(string? value) =>
        OnPropertyChanged(nameof(HasDownloadedInstaller));

    /// <summary>是否允许点「下载并更新」。</summary>
    [ObservableProperty]
    private bool _canDownloadUpdate;

    partial void OnCanDownloadUpdateChanged(bool value) => OnPropertyChanged(nameof(ShowUpdateActions));

    /// <summary>是否显示下载/更新相关按钮。</summary>
    public bool ShowUpdateActions => CanDownloadUpdate;

    /// <summary>手动选择的更新源偏好（auto / gitea / github，写入 settings.json 并纳入配置云同步）。</summary>
    public string UpdateSource
    {
        get => UpdateService.NormalizeSourcePreference(AppSettings.Current.UpdateSource);
        set
        {
            var normalized = UpdateService.NormalizeSourcePreference(value);
            if (string.Equals(AppSettings.Current.UpdateSource, normalized, StringComparison.Ordinal)) return;
            AppSettings.Current.UpdateSource = normalized;
            AppSettings.Current.Save();
            NotifyUpdateSourceChanged();
            CanDownloadUpdate = false;
            UpdateUrl = null;
            _updatePackages.Clear();
            UpdateStatus = normalized switch
            {
                UpdateService.SourceGitea => "已切换更新源为：Gitea 镜像。点击「检查更新」立即使用该源。",
                UpdateService.SourceGitHub => "已切换更新源为：GitHub 官方。点击「检查更新」立即使用该源。",
                _ => "已切换更新源为：自动（双源并发，下载失败自动切换）。",
            };
        }
    }

    public bool IsUpdateSourceAuto => UpdateSource == UpdateService.SourceAuto;
    public bool IsUpdateSourceGitea => UpdateSource == UpdateService.SourceGitea;
    public bool IsUpdateSourceGitHub => UpdateSource == UpdateService.SourceGitHub;

    public string UpdateSourceSummary => UpdateSource switch
    {
        UpdateService.SourceGitea => "当前更新源：仅 Gitea 镜像（git.pigeon-lin.top，国内直连更快）",
        UpdateService.SourceGitHub => "当前更新源：仅 GitHub 官方（github.com）",
        _ => "当前更新源：自动（并发查询 Gitea 与 GitHub，下载失败自动切换）",
    };

    [RelayCommand]
    private void SelectUpdateSource(string? source)
    {
        UpdateSource = source ?? UpdateService.SourceAuto;
    }

    private void NotifyUpdateSourceChanged()
    {
        OnPropertyChanged(nameof(UpdateSource));
        OnPropertyChanged(nameof(IsUpdateSourceAuto));
        OnPropertyChanged(nameof(IsUpdateSourceGitea));
        OnPropertyChanged(nameof(IsUpdateSourceGitHub));
        OnPropertyChanged(nameof(UpdateSourceSummary));
    }

    /// <summary>
    /// 是否接收预发布版更新（写入 settings.json）。默认关闭：
    /// 预发布版是给测试用的，不该推给正式版用户。
    /// </summary>
    public bool IncludePrereleaseUpdates
    {
        get => AppSettings.Current.IncludePrereleaseUpdates;
        set
        {
            if (AppSettings.Current.IncludePrereleaseUpdates == value) return;
            AppSettings.Current.IncludePrereleaseUpdates = value;
            AppSettings.Current.Save();
            OnPropertyChanged();
            // 通道变了，之前那次检查结论就不作数了，提示用户重新检查。
            UpdateStatus = value
                ? "已开启接收预发布版更新。重新点「检查更新」查看预发布版。"
                : "已关闭接收预发布版更新。重新点「检查更新」只看正式版。";
            CanDownloadUpdate = false;
            _updatePackages.Clear();
        }
    }

    /// <summary>
    /// 「发现有新版本，是否现在更新」——由视图订阅并弹确认框，返回用户是否同意。
    /// <para>
    /// 用委托而不是在 ViewModel 里直接弹窗：弹窗需要一个 Window 作为 owner，
    /// 而 ViewModel 不该持有窗口。视图未订阅时（无头自检等）**默认不同意**，
    /// 也就不会在没有用户确认的情况下擅自更新——这个默认值是安全的那一侧。
    /// </para>
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmUpdateRequested { get; set; }

    /// <summary>
    /// 检查到新版本后询问用户并（在同意时）执行更新。
    /// 抽成一个方法是为了让 GUI 与命令行自检走**完全相同**的路径，
    /// 避免「测过的路径」和「用户实际走的路径」不是同一条。
    /// </summary>
    /// <param name="tag">远端版本 tag。</param>
    /// <param name="source">来源名（GitHub / Gitea）。</param>
    /// <param name="targetExeOverride">仅供命令行自检：覆盖替换目标（沙箱演练用）。</param>
    public async Task<bool> ConfirmAndApplyUpdateAsync(
        string tag, string source, string? targetExeOverride = null)
    {
        if (_updatePackages.Count == 0)
        {
            UpdateStatus = $"发现新版本 {tag}，但没有适用于本平台的更新包，请前往 release 页手动下载。";
            return false;
        }

        var applyDescription = OperatingSystem.IsAndroid()
            ? "更新过程会：下载 APK → 校验完整性 → 调起系统安装器，由你确认安装。\n"
            : "更新过程会：下载新版本 → 校验完整性 → 自动重启应用。\n";
        var confirmed = ConfirmUpdateRequested is { } confirm
            && await confirm(
                "发现新版本",
                $"发现新版本 {tag}（来自 {source}），当前版本 {AppVersionText}。\n\n"
                + "现在下载并更新吗？\n"
                + applyDescription
                + "你的待办数据与各平台登录状态都会保留。").ConfigureAwait(true);

        if (!confirmed)
        {
            UpdateStatus = $"已跳过更新（新版本 {tag}）。可随时再次点「检查更新」。";
            return false;
        }

        return await DownloadAndApplyAsync(targetExeOverride).ConfigureAwait(true);
    }

    /// <summary>
    /// 下载更新包并校验。校验不通过时**不会**进入替换流程（宁可失败也不装坏包）。
    /// </summary>
    [RelayCommand]
    private Task DownloadUpdateAsync() => DownloadAndApplyAsync();

    /// <summary>
    /// 下载 Windows 安装包（不自动运行：安装程序会检测到本进程正在运行而拒绝替换，
    /// 所以这里只负责下载、校验并引导用户退出后手动运行）。
    /// <para>
    /// 依次尝试各个源：GitHub 的 releases/download 在国内经常连不通，
    /// 失败后继续用 Gitea，和更新检查的双源策略一致。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task DownloadInstallerAsync()
    {
        if (IsDownloadingInstaller) return;

        IsDownloadingInstaller = true;
        DownloadedInstallerPath = null;
        InstallerDownloadProgress = string.Empty;
        InstallerDownloadStatus = "正在查找最新安装包…";
        try
        {
            var choices = await UpdateService
                .FindInstallersAsync(IncludePrereleaseUpdates, UpdateSource)
                .ConfigureAwait(true);
            if (choices.Count == 0)
            {
                InstallerDownloadStatus = "没有找到安装包：最新 release 里没有 *-Setup.exe。";
                return;
            }

            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);

            var failures = new List<string>();
            foreach (var choice in choices)
            {
                try
                {
                    InstallerDownloadStatus = $"正在从 {choice.Source} 下载 {choice.Asset.Name}…";

                    // 复用更新包的下载/校验逻辑：把清单的 installer 条目包装成
                    // UpdateManifest，DownloadAsync 就会按同一套规则校验哈希与大小。
                    var manifest = choice.Manifest?.Installer is { } installer
                        ? new UpdateManifest
                        {
                            Version = choice.Version,
                            File = installer.File,
                            Sha256 = installer.Sha256,
                            Size = installer.Size,
                        }
                        : null;

                    var progress = new Progress<UpdateService.DownloadProgress>(p =>
                    {
                        InstallerDownloadProgress = p.Percent is { } pct
                            ? $"下载中 {pct}%（{p.Received / 1048576.0:0.0} MB"
                              + (p.Total > 0 ? $" / {p.Total / 1048576.0:0.0} MB" : string.Empty) + "）"
                            : $"已下载 {p.Received / 1048576.0:0.0} MB";
                    });

                    var result = await UpdateService.DownloadAsync(
                            new UpdateService.PackageChoice(choice.Asset, manifest, choice.Source),
                            downloads, progress)
                        .ConfigureAwait(true);

                    DownloadedInstallerPath = result.FilePath;
                    InstallerDownloadProgress = string.Empty;
                    InstallerDownloadStatus = result.HashVerified
                        ? $"已下载并校验通过：{result.FilePath}\n请先退出本程序，再运行安装包（向导可迁移当前数据）。"
                        : $"已下载：{result.FilePath}\n该 release 未提供安装包哈希，未能校验；请先退出本程序再运行。";
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add($"{choice.Source}: {UpdateService.DescribeFailure(ex)}");
                    InstallerDownloadProgress = string.Empty;
                }
            }

            InstallerDownloadStatus = "安装包下载失败：" + string.Join("；", failures);
        }
        catch (OperationCanceledException)
        {
            InstallerDownloadStatus = "安装包下载已取消。";
        }
        catch (Exception ex)
        {
            InstallerDownloadStatus = "安装包下载失败：" + UpdateService.DescribeFailure(ex);
        }
        finally
        {
            IsDownloadingInstaller = false;
        }
    }

    /// <summary>打开最近下载的安装包所在目录。</summary>
    [RelayCommand]
    private void OpenInstallerFolder()
    {
        if (DownloadedInstallerPath is not { Length: > 0 } path) return;
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
            PlatformServices?.OpenFolder(dir);
    }

    /// <summary>下载并校验更新包，再按平台启动 Windows 替换器或 Android 系统安装器。</summary>
    private async Task<bool> DownloadAndApplyAsync(string? targetExeOverride = null)
    {
        if (IsDownloadingUpdate || _updatePackages.Count == 0) return false;

        // 用户从「安装未知应用」系统设置返回后，直接复用已校验的 APK。
        if (OperatingSystem.IsAndroid()
            && _downloaded is { FilePath: { Length: > 0 } previousApk }
            && File.Exists(previousApk))
        {
            return OpenDownloadedApk(previousApk);
        }

        IsDownloadingUpdate = true;
        UpdateDownloadProgress = "开始下载…";
        try
        {
            Exception? lastError = null;
            string? lastReason = null;

            foreach (var package in _updatePackages.ToList())
            {
                try
                {
                    UpdateApplier.CleanDownloadDirectory();

                    UpdateStatus = $"正在从 {package.Source} 下载…";
                    var progress = new Progress<UpdateService.DownloadProgress>(p =>
                    {
                        UpdateDownloadProgress = p.Percent is { } pct
                            ? $"已下载 {pct}%（{p.Received / 1024 / 1024.0:0.0} / {p.Total / 1024 / 1024.0:0.0} MB）"
                            : $"已下载 {p.Received / 1024 / 1024.0:0.0} MB";
                    });

                    _downloaded = await UpdateService.DownloadAsync(
                        package, UpdateApplier.DownloadDirectory, progress).ConfigureAwait(true);

                    // 强制 SHA256 清单校验：防止清单超时或镜像被篡改时静默执行未校验的 exe/APK。
                    if (!_downloaded.HashVerified)
                    {
                        UpdateApplier.CleanDownloadDirectory();
                        throw new InvalidDataException(
                            package.ManifestFetchFailed
                                ? "更新清单拉取失败，无法校验 SHA256 完整性，已拒绝自动安装"
                                : "该更新源未提供 SHA256 校验清单，为保障安全已拒绝自动安装");
                    }

                    if (OperatingSystem.IsAndroid())
                        return OpenDownloadedApk(_downloaded.FilePath);

                    UpdateDownloadProgress = "正在校验更新包…";
                    var staged = await UpdateApplier.StageAsync(_downloaded.FilePath).ConfigureAwait(true);

                    var shaNote = _downloaded.HashVerified
                        ? "SHA256 校验通过"
                        : package.ManifestFetchFailed
                            ? "更新清单拉取失败，未校验哈希"
                            : "无清单，未校验哈希";
                    UpdateDownloadProgress = $"已下载并校验完成（{shaNote}）。";

                    var plan = UpdateApplier.StartReplacement(
                        staged.ExePath,
                        staged.Sha256,
                        restart: true,
                        targetExeOverride: targetExeOverride);
                    if (!plan.Ready)
                    {
                        UpdateStatus = plan.Message;
                        UpdateDownloadProgress = string.Empty;
                        return false;
                    }

                    UpdateStatus = plan.Message;
                    UpdateDownloadProgress = "即将退出以完成替换…";
                    await Task.Delay(600).ConfigureAwait(true);
                    PlatformServices?.RequestExitForUpdate();
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    lastReason = $"{package.Source}：{UpdateService.DescribeFailure(ex)}";
                    _downloaded = null;
                    UpdateDownloadProgress = "下载失败，正在尝试下一个源…";
                }
            }

            UpdateDownloadProgress = string.Empty;
            UpdateStatus = lastError is null
                ? "更新失败：没有可用的更新包"
                : $"更新失败：{lastReason}";
            return false;
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    private bool OpenDownloadedApk(string filePath)
    {
        UpdateDownloadProgress = $"下载路径：{filePath}";
        var error = PlatformServices?.InstallApk(filePath)
            ?? "当前平台没有提供 APK 安装能力";
        if (error is not null)
        {
            UpdateStatus = error;
            return false;
        }

        UpdateStatus = _downloaded?.HashVerified == true
            ? "APK 已下载并通过 SHA256 校验，已调起系统安装器。请按系统提示确认安装。"
            : "APK 已下载并调起系统安装器；该 release 未提供可用的 Android 哈希，未能校验完整性。";
        return true;
    }

    /// <summary>取消下载/放弃本次更新：清掉临时文件，回到「检查更新」状态。</summary>
    [RelayCommand]
    private void CancelUpdate()
    {
        if (IsDownloadingUpdate) return;
        UpdateApplier.CleanDownloadDirectory();
        _downloaded = null;
        UpdateDownloadProgress = string.Empty;
        UpdateStatus = "已取消本次更新。";
    }

    /// <summary>
    /// 检查更新：并行查询 GitHub 与 Gitea 的最新 release，取较新的对比。
    /// <para>
    /// 发现新版本时**询问用户**是否现在更新；用户点「是」才下载并拉起替换流程。
    /// 用户拒绝不写任何持久化状态——下次点「检查更新」会再问一次，
    /// 而不是「问过一次就永远静默」，避免用户后悔了却找不到入口。
    /// </para>
    /// </summary>
    [RelayCommand]
    private Task CheckUpdateAsync() => RunUpdateCheckAsync(null, null);

    /// <summary>
    /// 检查更新的实现（<see cref="CheckUpdateAsync"/> 与命令行自检共用）。
    /// </summary>
    /// <param name="autoConfirmSource">
    /// 供命令行自检使用：非 null 时跳过弹窗，直接视为「用户已同意」。
    /// 这样 GUI 与自检走的是同一条更新路径，不会「测过的路径 ≠ 用户走的路径」。
    /// </param>
    /// <param name="targetExeOverride">供命令行自检使用：覆盖替换目标（沙箱演练用）。</param>
    public async Task RunUpdateCheckAsync(string? autoConfirmSource = null, string? targetExeOverride = null)
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        UpdateStatus = "正在检查更新…";
        UpdateUrl = null;
        CanDownloadUpdate = false;
        _updatePackages.Clear();
        _downloaded = null;
        UpdateDownloadProgress = string.Empty;
        try
        {
            var outcome = await UpdateService
                .CheckAsync(AppSettings.Current.IncludePrereleaseUpdates, UpdateSource)
                .ConfigureAwait(true);
            var errors = outcome.Errors.ToList();

            if (outcome.Best is { Release: { TagName: { } tag } release } best)
            {
                if (!UpdateService.IsNewer(tag))
                {
                    UpdateStatus = $"已是最新版本（{AppVersionText}；远端最新 {tag}，来自 {best.Source}）。";
                    if (errors.Count > 0)
                        UpdateStatus += $"（另一更新源不可达：{string.Join("；", errors)}）";
                    return;
                }

                UpdateUrl = release.HtmlUrl;
                UpdateStatus = $"发现新版本 {tag}（{best.Source}），当前 {AppVersionText}。";

                // 为这个 tag 收集**所有源**的包：下载失败时按序换源。
                // 只取 Outcome.Best 一条时，两个源同版本会永远选 GitHub，
                // 而 github.com 的 releases/download 在部分网络下不可达 → 更新永远失败。
                var choices = UpdateService.ChoosePackages(outcome, tag, OperatingSystem.IsAndroid());
                if (choices.Count > 0)
                {
                    _updatePackages.Clear();
                    _updatePackages.AddRange(choices);
                    CanDownloadUpdate = true;
                    if (choices.Count > 1)
                        UpdateStatus += $"（已准备 {choices.Count} 个更新源，下载失败会自动切换）";
                }

                // 另一个源不可达也要如实告知，免得用户以为两边都查了没问题。
                if (errors.Count > 0)
                    UpdateStatus += $"（另一更新源不可达：{string.Join("；", errors)}）";

                if (choices.Count == 0)
                {
                    UpdateStatus += " 未找到适用于本平台的更新包，请前往 release 页手动下载。";
                    return;
                }

                // ---- 由用户决定是否更新 ----
                IsCheckingUpdate = false;   // 弹窗期间允许重试/取消，不把界面锁在「检查中」
                if (autoConfirmSource is not null)
                {
                    // 自检路径：视为用户已同意，直接走下载与替换。
                    await DownloadAndApplyAsync(targetExeOverride).ConfigureAwait(true);
                }
                else
                {
                    await ConfirmAndApplyUpdateAsync(tag, best.Source, targetExeOverride).ConfigureAwait(true);
                }
                return;
            }

            UpdateStatus = $"检查更新失败：{string.Join("；", errors)}";
        }
        catch (Exception ex)
        {
            // 走统一的翻译：绝不把 .NET 的英文原文抛到界面上（用户截图里那句
            // "The request was canceled due to the configured HttpClient.Timeout..." 就是它）。
            UpdateStatus = $"检查更新失败：{UpdateService.DescribeFailure(ex)}";
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    /// <summary>打开最新 release 的下载页（由平台头注入的浏览器打开）。</summary>
    public void OpenUpdatePage()
    {
        if (UpdateUrl is { } url) PlatformServices?.OpenUrl(url);
    }

    /// <summary>托盘菜单与界面调用：切换小组件显示。</summary>
    public void SetWidgetEnabled(bool enabled)
    {
        WidgetEnabled = enabled;
        AppSettings.Current.WidgetVisible = enabled;
        AppSettings.Current.Save();
        WidgetVisibilityRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 托盘「立即同步一次」的入口。菜单语义是「发起同步」，与界面按钮的
    /// 「再点一次 = 取消」区分开：手动同步在途时直接忽略这次点击。
    /// </summary>
    public void RequestManualSync()
    {
        if (IsSyncing) return;
        _ = RefreshCommand.ExecuteAsync(null);
    }

    /// <summary>上一次退出登录时 WebView Cookie 的清理结果，便于排查「退出后仍在登录」。</summary>
    [ObservableProperty]
    private string _logoutCookieReport = string.Empty;

    [RelayCommand]
    private async Task LogoutAsync()
    {
        _loginCts?.Cancel();
        // 先停自动同步并清掉基线：否则循环会因 _api 为 null 每个间隔空转报错，
        // 残留的「已见」集合还会污染下一个账号的首次通知。
        await AutoSync.StopAsync().ConfigureAwait(true);
        AutoSync.ResetBaseline();
        // 与 AdoptSessionAsync 同理：等同步彻底停下再 Dispose _api。
        await WaitForSyncToStopAsync().ConfigureAwait(true);
        ReplaceYktApi(null);
        SessionDiagnostics.Write("logout", _sessionFile);
        _session = null;
        _sessionFile = null;
        NotifyAccountChanged();

        static bool IsYktId(string id) =>
            (id.StartsWith("hw-", StringComparison.Ordinal)
             && !id.StartsWith("hw-cx-", StringComparison.Ordinal)
             && !id.StartsWith("hw-pg-", StringComparison.Ordinal))
            || (id.StartsWith("ann-", StringComparison.Ordinal)
                && !id.StartsWith("ann-cx-", StringComparison.Ordinal));

        // 只清理雨课堂来源的缓存与本地标记，保留学习通、批改网与自建事项。
        _cache.RemoveAll(i => IsYktId(i.Model.Id));
        if (SelectedItem is { } sel && IsYktId(sel.Id))
            SelectedItem = null;

        if (_cacheFile is { } cacheFile)
        {
            cacheFile.Homework.Clear();
            cacheFile.Announcements.RemoveAll(a => IsYktId(a.Id));
            cacheFile.CourseCount = 0;
            cacheFile.ActivityCount = 0;
            cacheFile.UnreadNotificationCount = 0;
            cacheFile.CourseSignatures.Clear();
            cacheFile.CourseFullSyncedAt.Clear();
            var hasOtherSources = cacheFile.Chaoxing.Count > 0
                                  || cacheFile.Pigai.Count > 0
                                  || cacheFile.ChaoxingAnnouncements.Count > 0
                                  || cacheFile.ChaoxingCourses.Count > 0;
            if (hasOtherSources)
                await _todoCacheStore.SaveAsync(cacheFile).ConfigureAwait(true);
            else
            {
                _cacheFile = null;
                await _todoCacheStore.ClearAsync().ConfigureAwait(true);
            }
        }

        if (_lastResult is { } lastRes)
        {
            _lastResult = new SyncResult
            {
                Homework = lastRes.Homework.Where(h => !IsYktId(h.Id)).ToList(),
                HomeworkForCache = [],
                ChaoxingForCache = lastRes.ChaoxingForCache,
                ChaoxingAnnouncementsForCache = lastRes.ChaoxingAnnouncementsForCache,
                PigaiForCache = lastRes.PigaiForCache,
                ChaoxingCourses = lastRes.ChaoxingCourses,
                Announcements = lastRes.Announcements.Where(a => !IsYktId(a.Id)).ToList(),
                CourseCount = 0,
                ActivityCount = 0,
                UnreadNotificationCount = 0,
                SyncedAt = lastRes.SyncedAt,
                Warnings = [],
            };
        }

        _localState.Done.RemoveWhere(IsYktId);
        _localState.ReadAnnouncements.RemoveWhere(IsYktId);
        _localState.Starred.RemoveWhere(IsYktId);
        _localState.InMyDay.RemoveWhere(IsYktId);
        _localStateVersion++;
        await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
        await _sessionStore.ClearAsync().ConfigureAwait(true);

        RebuildAfterManualChange(SelectedItem?.Id);
        RefreshBackgroundReminders();
        ScheduleCloudPushRegistrationSync();

        // 关键：WebView 有自己的持久化 Cookie 存储，与应用会话文件是两套。
        // Android 端通过 CookieClearOverride 直接操作全局 CookieManager，即使登录页尚未创建或已销毁也必须执行清理。
        var webView = WebViewAccessor?.Invoke();
        if (webView is not null || YktLoginService.CookieClearOverride is not null)
        {
            var cleared = await YktLoginService.ClearCookiesAsync(webView).ConfigureAwait(true);
            // 记录结果而不是吞掉：清不掉时登录页会继续停在雨课堂内，必须能看出原因。
            LogoutCookieReport = cleared.Ok
                ? $"已清除 WebView 内 {cleared.Deleted} 个雨课堂 Cookie"
                : $"WebView Cookie 未清干净（原有 {cleared.Found}，剩余 {cleared.Remaining}）：{cleared.Error ?? "未知原因"}";
        }
        else
        {
            LogoutCookieReport = "登录页尚未创建，未清理 WebView Cookie";
        }

        State = AppState.Ready;
        LoginStatusText = "未登录";
        AuthWarning = string.Empty;
        SyncStatus = "尚未同步";
        CacheNote = string.Empty;
        StatusDetail = string.Empty;
        HasWarnings = false;
        ErrorMessage = string.Empty;
        ShowUnreadBadge = false;
        ShowCookieInput = false;
    }

    // ---------------- 同步 ----------------

    /// <summary>取消当前同步。</summary>
    [RelayCommand]
    private void CancelSync() => _syncCts?.Cancel();

    /// <summary>
    /// 同步一次。
    /// <para>
    /// 网络与解析全部在后台线程完成（<see cref="Task.Run(Func{Task})"/>），
    /// 只有「把结果写进 ObservableCollection」这一步回到 UI 线程。
    /// 早期版本在所有 await 上用 <c>ConfigureAwait(true)</c>，导致约 50 次带节流的
    /// HTTP 请求的续体全部排队到 UI 线程上执行，窗口因此长时间无响应。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsSyncing)
        {
            // 按钮再次触发表示「取消当前同步」。
            _syncCts?.Cancel();
            return;
        }
        await RunRefreshCoreAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 供按钮、启动恢复、重登及应用内窗口回写统一调用的同步执行体（不含“运行中再点即取消”的按钮语义）。
    /// </summary>
    private async Task RunRefreshCoreAsync()
    {
        if (_api is null && _chaoxingCookie is null && _pigaiCookie is null)
        {
            // 三个账号都没登录时刷新按钮无意义：状态栏提示去设置页登录。
            State = AppState.Ready;
            SyncStatus = "未登录雨课堂，请到 设置 → 账号 登录";
            return;
        }

        if (IsSyncing)
            await WaitForSyncToStopAsync().ConfigureAwait(true);

        IsSyncing = true;
        EnterBusy();
        State = AppState.Syncing;
        ErrorMessage = string.Empty;
        _syncCts = new CancellationTokenSource();
        var syncCts = _syncCts;
        var ct = syncCts.Token;

        // 与自动同步互斥：它可能正占着 _api 跑网络，等它这一轮结束再开始。
        // 等待本身可被取消（同步中再点一次按钮）。
        var gateAcquired = false;
        IYktApi? yktApi = null;
        try
        {
            await _syncGate.WaitAsync(ct).ConfigureAwait(true);
            gateAcquired = true;

            // Progress<T> 会捕获创建时的同步上下文，因此即使从后台线程汇报，
            // 回调仍会在 UI 线程上执行——进度文本可以安全更新。
            var progress = new Progress<string>(s => SyncStatus = s);

            var localStateVersion = _localStateVersion;
            var localStateTask = _localStateStore.LoadAsync(ct);
            yktApi = _api;
            var timetableNames = GetCurrentTermTimetableCourseNames();
            var syncTask = Task.Run(
                () => SourceSyncCoordinator.SyncAsync(
                    yktApi, _cacheFile, _chaoxingCookie, _pigaiCookie, progress, ct,
                    timetableCourseNames: timetableNames), ct);
            await Task.WhenAll(syncTask, localStateTask).ConfigureAwait(true);

            var batch = syncTask.Result;
            ct.ThrowIfCancellationRequested();
            var yktOutcomeAccepted = ApplySyncResult(batch, localStateTask.Result, localStateVersion, yktApi);
            if (yktOutcomeAccepted && batch.YktAuthFailure is { } yktFailure)
                await RecordSessionAuthFailureAsync(yktFailure).ConfigureAwait(true);
            else if (yktOutcomeAccepted && batch.YktAuthFailure is null)
                await RecordSessionValidatedAsync().ConfigureAwait(true);

            // 手动同步也要喂给「新作业」基线：否则启动后、首次自动同步之前
            // 手动刷出的新作业会被那次同步的「首次只建基线」静默吞掉，永远收不到通知。
            var fresh = AutoSync.Observe(batch.Result);
            if (fresh.Count > 0 && AppSettings.Current.NotifyOnNewHomework)
                AutoSync.Notify(fresh);

            // 启动时同步失败（如断网）不会启动定时同步；手动重试成功后在这里补上
            // （issue #1）。StartAsync 幂等于重启——只在没在跑时才调用，间隔 0 时内部自停。
            if (!AutoSync.IsRunning)
                await AutoSync.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
            if (CloudSyncEnabled)
                _ = SyncCloudAsync(silent: true);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // 同步被取消/被新一轮登录取代。ObjectDisposedException 是防御网：
            // 正常路径下 WaitForSyncToStopAsync 已保证不会 Dispose 在途的 _api。
            SyncStatus = "同步已取消";
            State = AppState.Ready;
        }
        catch (YktAuthExpiredException ex)
        {
            if (yktApi is not null && ReferenceEquals(_api, yktApi))
            {
                await RecordSessionAuthFailureAsync(ex).ConfigureAwait(true);
                LoginStatusText = ex.ErrorCode == 401000 ? "会话已失效" : "登录已过期";
                AuthWarning = FormatYktAuthFailureWarning(ex.ErrorCode);
                ErrorMessage = string.Empty;
                ReplaceYktApi(null);
                NotifyAccountChanged();
            }
        }
        catch (YktApiException ex)
        {
            State = AppState.Ready;
            SyncStatus = $"同步失败：{ex.Message}";
        }
        catch (Exception ex)
        {
            State = AppState.Ready;
            SyncStatus = $"发生未预期的错误：{ex.Message}";
        }
        finally
        {
            ExitBusy();
            IsSyncing = false;
            syncCts.Dispose();
            if (ReferenceEquals(_syncCts, syncCts)) _syncCts = null;
            if (gateAcquired) _syncGate.Release();
        }
    }

    /// <summary>
    /// 用设置页手动填写的个人信息刷新侧栏显示（姓名/学校学号/头像）。
    /// 个人信息不再从雨课堂接口拉取——接口给的头像时好时坏，学校信息也不一定准。
    /// </summary>
    private void ApplyCustomProfile()
    {
        var s = AppSettings.Current;
        UserName = IsCloudAccountSignedIn && !string.IsNullOrWhiteSpace(CloudAccountUserId)
            ? CloudAccountUserId
            : "未登录";
        UserSubtitle = string.Empty;
        UserAvatarUrl = string.IsNullOrWhiteSpace(s.CustomAvatarUrl) ? null : s.CustomAvatarUrl;
        _ = LoadAvatarAsync(UserAvatarUrl);
    }

    /// <summary>
    /// 把一次同步的结果落到界面上。
    /// <para>
    /// 手动同步与自动同步共用这一段，保证两条路径的界面表现一致
    /// （导航角标、未读徽标、警告条、统计行）。必须在 UI 线程上调用。
    /// </para>
    /// </summary>
    internal bool ApplySyncResult(
        SourceSyncBatch batch,
        LocalState localState,
        int localStateVersionAtLoad,
        IYktApi? syncedYktApi)
    {
        var result = batch.Result;
        _lastResult = result;

        if (batch.ChaoxingAuthExpired)
        {
            _chaoxingCookie = null;
            ChaoxingMaterials.BindCookie(null);
            HasChaoxingSession = false;
            ChaoxingStatusText = "登录已过期，请到 设置 → 账号 重新登录";
        }
        if (batch.PigaiAuthExpired)
        {
            _pigaiCookie = null;
            HasPigaiSession = false;
            PigaiStatusText = "登录已过期，请到 设置 → 账号 重新登录";
        }

        // 同步期间用户可能刚勾选/取消勾选：后台加载到的快照已经过期。
        // 版本没变才采用快照；变了就保留内存里的（用户操作优先）——
        // 否则勾选会回退，且下一次勾选会把旧集合写回磁盘，造成永久丢失。
        if (localStateVersionAtLoad == _localStateVersion)
            _localState = localState;

        var yktOutcomeAccepted = syncedYktApi is not null && ReferenceEquals(_api, syncedYktApi);
        if (yktOutcomeAccepted && batch.YktAuthFailure is { } yktAuthFailure)
        {
            LoginStatusText = yktAuthFailure.ErrorCode == 401000 ? "会话已失效" : "登录已过期";
            AuthWarning = FormatYktAuthFailureWarning(yktAuthFailure.ErrorCode);
            ErrorMessage = string.Empty;
            ReplaceYktApi(null);
            NotifyAccountChanged();
        }
        else if (yktOutcomeAccepted && batch.YktAuthFailure is null)
        {
            // 雨课堂同步成功说明会话有效：清掉「登录已过期」横幅。
            AuthWarning = string.Empty;
        }

        // 落盘待办缓存：下次启动秒开列表 + 作为下次增量同步的比对基准。
        // 注意用合并前（HomeworkForCache）的列表：合并会丢课堂归属，被并掉的课程下次无法增量复用。
        // 学习通 / 批改网分别写入 ChaoxingForCache / PigaiForCache，
        // 避免冷启动合并三路缓存时重复计数。
        _cacheFile = new TodoCacheFile
        {
            SyncedAt = result.SyncedAt,
            Homework = result.HomeworkForCache.ToList(),
            Chaoxing = result.ChaoxingForCache.ToList(),
            Pigai = result.PigaiForCache.ToList(),
            ChaoxingCourses = result.ChaoxingCourses.ToList(),
            ChaoxingAnnouncements = result.ChaoxingAnnouncementsForCache.ToList(),
            Announcements = result.Announcements
                .Where(a => !a.Id.StartsWith("ann-cx-", StringComparison.Ordinal))
                .ToList(),
            CourseSignatures = new Dictionary<long, string>(result.CourseSignatures),
            CourseFullSyncedAt = new Dictionary<long, DateTimeOffset>(result.CourseFullSyncedAt),
            CourseCount = result.CourseCount,
            ActivityCount = result.ActivityCount,
            UnreadNotificationCount = result.UnreadNotificationCount,
        };
        _ = _todoCacheStore.SaveAsync(_cacheFile);

        BuildCache(result);

        // 课程维度汇总：与待办分开一条通道（见 TodoListViewModel.Courses）。
        // 有未完成任务点的排前面，其次按未完成数降序，最后按课程名。
        List.ReplaceCourseModels(result.ChaoxingCourses
            .OrderByDescending(c => c.PendingTaskPoints > 0)
            .ThenByDescending(c => c.PendingTaskPoints)
            .ThenBy(c => c.CourseName, StringComparer.CurrentCulture));

        ApplyFilter();
        // 数据到达后必须刷新导航角标：OnNavChanged 只在点击导航时触发，
        // 首次同步完成时没有人调用它。
        RefreshNavState();

        SyncStatus = $"同步于 {result.SyncedAt:HH:mm}";
        CacheNote = string.Empty;

        // 未读统计必须和列表同口径：列表里 IsDone = 服务器 IsRead ∪ 本地 ReadAnnouncements。
        // 只数服务器 IsRead 的话，点过「全部已读」后下一次同步徽标又会冒出来，
        // 与列表/导航角标（用 _cache 的 IsDone）自相矛盾。
        var unread = result.Announcements.Count(a =>
            !a.IsRead && !_localState.ReadAnnouncements.Contains(a.Id));
        ShowUnreadBadge = unread > 0;
        UnreadBadge = unread > 99 ? "99+" : unread.ToString();

        HasWarnings = result.Warnings.Count > 0;
        WarningText = string.Join("\n", result.Warnings);

        var pending = result.PendingHomework.Count();
        var taskPoints = result.ChaoxingCourses.Sum(c => c.PendingTaskPoints);
        StatusDetail =
            $"{result.CourseCount} 门课程 · {result.ActivityCount} 条日志 · " +
            $"{result.Homework.Count} 项作业（待完成 {pending}） · {result.Announcements.Count} 条公告" +
            (result.ChaoxingCourses.Count > 0
                ? $" · 学习通 {result.ChaoxingCourses.Count} 门课"
                  + (taskPoints > 0 ? $"（{taskPoints} 个任务点未完成）" : "（任务点已完成）")
                : "") +
            (result.ReusedCourses > 0 ? $" · {result.ReusedCourses} 门课走增量校验" : "") +
            (result.ArchivedCourses > 0 ? $" · 含 {result.ArchivedCourses} 门已归档课程" : "");

        State = AppState.Ready;

        // 通知小组件刷新（数据已就绪）。
        Synced?.Invoke(this, EventArgs.Empty);
        return yktOutcomeAccepted;
    }

    /// <summary>
    /// 把冷启动缓存里的三路作业合并成首屏列表，并按稳定 Id 去重。
    /// <para>
    /// 为什么要去重：v1.4.2 及更早的版本会把学习通/批改网条目**同时**写进
    /// <c>Homework</c> 与 <c>Chaoxing</c>/<c>Pigai</c>，这里再三段拼接就会让这些作业
    /// 在首屏出现两份、导航角标翻倍（离线时整个会话都错）。写入侧已经改掉
    /// （见 <c>MergeExtraSources</c>），这个函数负责兜住用户机器上的旧缓存。
    /// </para>
    /// </summary>
    internal static List<TodoItem> MergeCachedHomework(TodoCacheFile cache) =>
        cache.Homework
            .Concat(cache.Chaoxing)
            .Concat(cache.Pigai)
            .DistinctBy(i => i.Id)
            .ToList();

    /// <summary>
    /// 退出某个附加数据源（学习通/批改网）后，把它的条目从列表与缓存里移除。
    /// <para>
    /// 只清 cookie 与会话文件是不够的：条目仍在 <c>_cache</c> 与 <c>todos.json</c> 里，
    /// 而自动同步在「三个来源都为空」时直接跳过，永远不会走到 ApplySyncResult
    /// 去替换列表——这些作业会一直留在界面上，重启也还在。
    /// </para>
    /// </summary>
    /// <param name="idPrefix">该来源条目的稳定 Id 前缀（<c>hw-cx-</c> / <c>hw-pg-</c>）。</param>
    private async Task PurgeSourceItemsAsync(string idPrefix)
    {
        var isChaoxing = idPrefix == "hw-cx-";
        bool Matches(string id) =>
            id.StartsWith(idPrefix, StringComparison.Ordinal)
            || (isChaoxing && id.StartsWith("ann-cx-", StringComparison.Ordinal));

        var removed = _cache.RemoveAll(i => Matches(i.Model.Id));

        if (_cacheFile is { } cache)
        {
            cache.Homework.RemoveAll(h => Matches(h.Id));
            cache.Chaoxing.RemoveAll(h => Matches(h.Id));
            cache.Pigai.RemoveAll(h => Matches(h.Id));
            if (isChaoxing)
            {
                cache.ChaoxingCourses.Clear();
                cache.ChaoxingAnnouncements.Clear();
                cache.Announcements.RemoveAll(a => a.Id.StartsWith("ann-cx-", StringComparison.Ordinal));
            }
            await _todoCacheStore.SaveAsync(cache).ConfigureAwait(true);
        }

        if (isChaoxing) List.ReplaceCourseModels([]);
        if (_lastResult is { } last)
        {
            _lastResult = new SyncResult
            {
                Homework = last.Homework.Where(h => !Matches(h.Id)).ToList(),
                HomeworkForCache = last.HomeworkForCache,
                ChaoxingForCache = isChaoxing ? [] : last.ChaoxingForCache,
                ChaoxingAnnouncementsForCache = isChaoxing ? [] : last.ChaoxingAnnouncementsForCache,
                PigaiForCache = isChaoxing ? last.PigaiForCache : [],
                ChaoxingCourses = isChaoxing ? [] : last.ChaoxingCourses,
                Announcements = isChaoxing
                    ? last.Announcements.Where(a => !a.Id.StartsWith("ann-cx-", StringComparison.Ordinal)).ToList()
                    : last.Announcements,
                CourseCount = last.CourseCount,
                ActivityCount = last.ActivityCount,
                UnreadNotificationCount = last.UnreadNotificationCount,
                SyncedAt = last.SyncedAt,
                Warnings = last.Warnings,
                CourseSignatures = last.CourseSignatures,
                CourseFullSyncedAt = last.CourseFullSyncedAt,
                ReusedCourses = last.ReusedCourses,
                ArchivedCourses = last.ArchivedCourses,
            };
        }

        if (SelectedItem is { } sel && Matches(sel.Model.Id))
            SelectedItem = null;

        RefreshReminderSnapshot();
        RefreshBackgroundReminders();
        ApplyFilter();
        RefreshNavState();
        NotifyHomeWidgetsDirty();
        if (removed > 0) Synced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把同步结果展开成扁平的 ViewModel 缓存。</summary>
    private void BuildCache(SyncResult result)
    {
        // 记住最近一次用于展示的结果：增删自建事项后要按它重建列表，
        // 否则冷启动尚未同步时新增一条自建事项会把缓存里的平台条目弄丢。
        _lastResult = result;
        var selectedId = SelectedItem?.Id;
        var reconciled = TodoCacheCoordinator.Reconcile(
            _cache, result, _manualTodoCoordinator.Items, _localState, ExamInfo.AllItems);
        _cache.Clear();
        _cache.AddRange(reconciled.Items);

        if (selectedId is not null)
            SelectedItem = _cache.FirstOrDefault(i => i.Id == selectedId);
        RefreshReminderSnapshot();
    }

    /// <summary>
    /// 重建提醒服务读取的快照（UI 线程调用）。
    /// 已完成/已本地勾掉/公告不参与截止提醒；自建事项照常参与。
    /// </summary>
    private void RefreshReminderSnapshot()
    {
        _reminderTodos = _cache
            .Where(i => !i.IsDone && !i.IsCompletedOnServer && i.Kind != TodoKind.Announcement)
            .Select(i => i.Model)
            .ToList();
        RefreshBackgroundReminders();
    }

    private enum SearchReturnPage
    {
        None,
        Settings,
        Timetable,
        Electricity,
        ExamInfo,
        YktPpt,
        JwImport,
    }

    private SearchReturnPage _searchReturnPage;
    private bool _wasSearching;
    private bool _suppressSearchRestore;

    /// <summary>当前是否正在搜索（列表标题/空态据此调整）。</summary>
    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>
    /// 列表搜索关键词。空 = 不过滤；匹配标题、课程、学科、备注与标签。
    /// 在课表/设置/水电费/考试/课程等其他页面输入时，自动切出搜索结果页并在清空搜索后返回原页面。
    /// </summary>
    [ObservableProperty]
    private string _searchText = string.Empty;

    partial void OnSearchTextChanged(string value)
    {
        var nowSearching = !string.IsNullOrWhiteSpace(value);
        var enteredSearch = nowSearching && !_wasSearching;
        _wasSearching = nowSearching;

        _searchFilterCts?.Cancel();

        if (nowSearching)
        {
            if (!ShowTodoPane)
            {
                if (_searchReturnPage == SearchReturnPage.None)
                    _searchReturnPage = CaptureCurrentOverlayPage();
                SettingsOpen = false;
                TimetableOpen = false;
                ElectricityOpen = false;
                ExamInfoOpen = false;
                YktPptOpen = false;
                JwImportOpen = false;
                QuickSourceFilter = "all";
            }

            if (enteredSearch)
            {
                List.ClearCourseSelection();
                if (IsChaoxingCourseSubView || IsPlatformView)
                    QuickSourceFilter = "all";
            }

            NotifySearchHeaderProperties();

            // 首次进入搜索立即展示结果，避免从其他页面切入时看到 300ms 旧内容闪烁；后续连续输入做 120ms 防抖。
            if (enteredSearch)
            {
                ApplyFilter();
                return;
            }

            var cts = _searchFilterCts = new CancellationTokenSource();
            _ = DebounceApplyFilterAsync(cts);
            return;
        }

        // 清空搜索：若最初是从覆盖页（课表/设置/水电费/考试/教务导入）发起的搜索，自动还原回原页面。
        if (!_suppressSearchRestore && _searchReturnPage != SearchReturnPage.None)
        {
            var pageToRestore = _searchReturnPage;
            _searchReturnPage = SearchReturnPage.None;
            RestoreOverlayPage(pageToRestore);
        }

        NotifySearchHeaderProperties();
        ApplyFilter();
        FlushOverviewCardsIfDirty();
    }

    /// <summary>立即刷新当前搜索结果（用于搜索框按 Enter 跳过防抖）。</summary>
    public void FlushSearchNow()
    {
        _searchFilterCts?.Cancel();
        if (IsSearching && !ShowTodoPane)
        {
            if (_searchReturnPage == SearchReturnPage.None)
                _searchReturnPage = CaptureCurrentOverlayPage();
            SettingsOpen = false;
            TimetableOpen = false;
            ElectricityOpen = false;
            ExamInfoOpen = false;
            YktPptOpen = false;
            JwImportOpen = false;
        }
        NotifySearchHeaderProperties();
        ApplyFilter();
        FlushOverviewCardsIfDirty();
    }

    /// <summary>退出搜索态（清空关键词并在需要时返回原覆盖页）。</summary>
    public void ClearSearch()
    {
        if (!string.IsNullOrEmpty(SearchText))
            SearchText = string.Empty;
    }

    /// <summary>用户主动点击导航项或打开其他页面时，静默退出搜索态且不再还原旧覆盖页。</summary>
    private void ExitSearchForNavigation()
    {
        _searchReturnPage = SearchReturnPage.None;
        if (string.IsNullOrEmpty(SearchText)) return;
        _suppressSearchRestore = true;
        try
        {
            SearchText = string.Empty;
        }
        finally
        {
            _suppressSearchRestore = false;
        }
    }

    private SearchReturnPage CaptureCurrentOverlayPage()
    {
        if (JwImportOpen) return SearchReturnPage.JwImport;
        if (SettingsOpen) return SearchReturnPage.Settings;
        if (TimetableOpen) return SearchReturnPage.Timetable;
        if (ElectricityOpen) return SearchReturnPage.Electricity;
        if (ExamInfoOpen) return SearchReturnPage.ExamInfo;
        if (YktPptOpen) return SearchReturnPage.YktPpt;
        return SearchReturnPage.None;
    }

    private void RestoreOverlayPage(SearchReturnPage page)
    {
        switch (page)
        {
            case SearchReturnPage.Settings:
                SettingsOpen = true;
                break;
            case SearchReturnPage.Timetable:
                TimetableOpen = true;
                break;
            case SearchReturnPage.Electricity:
                ElectricityOpen = true;
                break;
            case SearchReturnPage.ExamInfo:
                ExamInfoOpen = true;
                break;
            case SearchReturnPage.YktPpt:
                YktPptOpen = true;
                break;
            case SearchReturnPage.JwImport:
                JwImportOpen = true;
                break;
        }
    }

    private void NotifySearchHeaderProperties()
    {
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(ListTitle));
        OnPropertyChanged(nameof(ListSubtitle));
        OnPropertyChanged(nameof(ShowOverviewStrip));
        OnPropertyChanged(nameof(ShowEmptyOverviewHint));
        OnPropertyChanged(nameof(ShowMyDayLowElectricityBanner));
        OnPropertyChanged(nameof(ShowTodayClasses));
        OnPropertyChanged(nameof(ShowQuickAddBar));
        OnPropertyChanged(nameof(ShowQuickFilterChips));
        OnPropertyChanged(nameof(ShowAnnouncementFilters));
        OnPropertyChanged(nameof(ShowDesktopFilterBar));
        OnPropertyChanged(nameof(ShowHideDoneToggle));
        OnPropertyChanged(nameof(ShowListLayoutControls));
        OnPropertyChanged(nameof(IsPlatformView));
        OnPropertyChanged(nameof(ShowPlatformTabs));
        OnPropertyChanged(nameof(ShowEmbeddedYktPpt));
        OnPropertyChanged(nameof(ShowEmbeddedChaoxingMaterials));
        OnPropertyChanged(nameof(ShowPlannedViewSwitch));
        OnPropertyChanged(nameof(ShowPlannedCalendar));
        OnPropertyChanged(nameof(ShowMarkAllReadButton));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private async Task DebounceApplyFilterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(120, cts.Token).ConfigureAwait(true);
            if (!cts.IsCancellationRequested) ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // 被后续输入取代。
        }
        finally
        {
            if (ReferenceEquals(_searchFilterCts, cts)) _searchFilterCts = null;
            cts.Dispose();
        }
    }

    /// <summary>关键词匹配：标题/课程/学科/备注/标签任一命中即可。</summary>
    private static bool MatchesKeyword(TodoItemViewModel item, string keyword)
    {
        static bool Has(string? text, string kw) =>
            text is { Length: > 0 } && text.Contains(kw, StringComparison.CurrentCultureIgnoreCase);

        return Has(item.Title, keyword)
               || Has(item.CourseName, keyword)
               || Has(item.Model.Subject, keyword)
               || Has(item.Model.Note, keyword)
               || item.Model.Tags.Any(t => Has(t, keyword));
    }

    private void ApplyFilter()
    {
        var keyword = (SearchText ?? string.Empty).Trim();
        var isSearching = keyword.Length > 0;
        // 「学习通 → 网课」走课程汇总通道，「雨课堂 → 课堂课件」走内嵌课件视图；
        // 全局搜索态下均切回待办列表展示全部匹配事项。
        var isCourseView = !isSearching && SelectedNav?.Key == NavKeyChaoxing && _chaoxingSubTab == SubTabCourse;
        var isEmbeddedPpt = !isSearching && SelectedNav?.Key == NavKeyYkt && _yktSubTab == SubTabPpt;
        var isEmbeddedMaterials = !isSearching && SelectedNav?.Key == NavKeyChaoxing && _chaoxingSubTab == SubTabMaterials;

        IEnumerable<TodoItemViewModel> source = _cache;
        if (isSearching)
            source = source.Where(i => MatchesKeyword(i, keyword));
        if (ShowQuickFilterChips && QuickSourceFilter != "all")
            source = source.Where(MatchesQuickSourceFilter);

        var now = DateTimeOffset.Now;
        var archiveDays = CompletedAutoArchiveDays;
        var recentCompleted = 0;
        var archivedCompleted = 0;
        foreach (var item in _cache)
        {
            if (item.Kind == TodoKind.Announcement || !item.IsEffectivelyCompleted) continue;
            if (IsCompletedItemArchived(item.Model, archiveDays, now)) archivedCompleted++;
            else recentCompleted++;
        }
        RecentCompletedCount = recentCompleted;
        ArchivedCompletedCount = archivedCompleted;
        if (ViewingArchivedCompleted && archivedCompleted == 0)
            ResetViewingArchivedCompletedSilently();
        OnPropertyChanged(nameof(ShowCompletedArchiveBar));

        IEnumerable<TodoItemViewModel> query = isSearching
            // 全局搜索：跨所有分类（未完成待办/作业置顶 → 公告 → 已完成事项），不受当前侧栏标签局限。
            ? source
                .OrderBy(i => !i.IsEffectivelyCompleted && i.Kind != TodoKind.Announcement ? 0
                    : i.Kind == TodoKind.Announcement ? 1
                    : 2)
                .ThenBy(i => i.IsEffectivelyCompleted
                    ? DateTimeOffset.MaxValue
                    : (i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue))
                .ThenByDescending(i => i.Model.EffectiveDueAt ?? i.Model.PublishedAt ?? DateTimeOffset.MinValue)
            : isCourseView || isEmbeddedPpt || isEmbeddedMaterials
                ? []
                : SelectedNav?.Key switch
        {
            // 「我的一天」= 自动（今日到期/逾期）∪ 用户手动加入；已完成（含自建/本地勾选）自动移出；星标项置顶。
            "myday" => source
                .Where(i => i.Kind != TodoKind.Announcement && !i.IsEffectivelyCompleted)
                .Where(i => i.InMyDay
                            || i.IsOverdue
                            || (i.Model.EffectiveDueAt is { } d && d.Date <= DateTimeOffset.Now.Date))
                .OrderByDescending(i => i.IsStarred)
                .ThenByDescending(i => i.InMyDay)
                .ThenBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue),

            "planned" => OrderPlanned(
                source.Where(i => i.Model.EffectiveDueAt is not null && !i.IsEffectivelyCompleted)),

            // 「已完成」默认只加载未归档的近期记录，避免数百条历史完成项拖慢首屏；点「已归档」按每批 25 条分批加载。
            "completed" => ApplyCompletedArchiveBatching(
                source
                    .Where(i => i.Kind != TodoKind.Announcement && i.IsEffectivelyCompleted)
                    .Where(i => ViewingArchivedCompleted
                        ? IsCompletedItemArchived(i.Model, archiveDays, now)
                        : !IsCompletedItemArchived(i.Model, archiveDays, now))
                    .OrderByDescending(i => i.Model.EndAt ?? i.Model.EffectiveDueAt ?? i.Model.PublishedAt ?? DateTimeOffset.MinValue)),

            // 雨课堂专页：作业 / 公告 / 课堂课件
            NavKeyYkt => _yktSubTab switch
            {
                SubTabAnnouncement => FilterPlatformAnnouncements(source, TodoSource.Ykt),
                _ => OrderHomework(source.Where(i =>
                    i.Model.Source == TodoSource.Ykt && i.Kind == TodoKind.Homework)),
            },

            // 学习通专页：作业（含分组与讨论）/ 考试 / 网课任务点 / 公告
            NavKeyChaoxing => _chaoxingSubTab switch
            {
                SubTabExam => OrderHomework(source.Where(i =>
                    i.Kind == TodoKind.Homework && IsChaoxingExam(i))),
                SubTabAnnouncement => FilterPlatformAnnouncements(source, TodoSource.Chaoxing),
                _ => OrderHomework(source.Where(i =>
                    i.Model.Source == TodoSource.Chaoxing
                    && i.Kind == TodoKind.Homework
                    && !IsChaoxingExam(i))),
            },

            // 批改网专页：待完成 / 已完成
            NavKeyPigai => _pigaiSubTab switch
            {
                SubTabCompleted => source
                    .Where(i => i.Model.Source == TodoSource.Pigai && i.IsEffectivelyCompleted)
                    .OrderByDescending(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MinValue),
                _ => OrderHomework(source.Where(i =>
                    i.Model.Source == TodoSource.Pigai && !i.IsEffectivelyCompleted)),
            },

            _ => source
                .Where(i => !(i.Kind != TodoKind.Announcement && i.IsEffectivelyCompleted))
                .OrderByDescending(i => i.IsStarred)
                .ThenBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue)
                .ThenBy(i => i.Kind),
        };

        var noYkt = _api is null;
        List.EmptyMessage = isSearching
            ? $"没有匹配「{keyword}」的事项。"
            : IsPlatformView
                ? BuildPlatformEmptyMessage(noYkt)
                : SelectedNav?.Key switch
                {
                    "myday" => noYkt
                        ? "还没有登录学习平台。到 设置 → 账号 登录后，这里会显示今天到期的事项。"
                        : "今天没有到期的事项，轻松一下。",
                    "planned" => noYkt
                        ? "还没有登录学习平台。到 设置 → 账号 登录后，这里会按截止时间排序。"
                        : "没有带截止时间的事项。",
                    "completed" => ViewingArchivedCompleted
                        ? "当前没有已归档的已完成事项。"
                        : archivedCompleted > 0
                            ? $"最近 {archiveDays} 天内没有已完成事项（另有 {archivedCompleted} 项已自动归档，可点击上方「已归档」查看）。"
                            : "还没有已完成的事项。",
                    _ => "这里没有待办事项。",
                };

        // 视图据此在「待办列表」与「课程列表」之间切换。
        List.ShowCourseList = isCourseView;
        List.IsCompletedView = !isSearching
            && (SelectedNav?.Key == "completed"
                || (SelectedNav?.Key == NavKeyPigai && _pigaiSubTab == SubTabCompleted));
        List.IsSearchView = isSearching;

        // 平台公告支持按科目 / 按公告分类分组；作业/计划内沿用原分组设置且平台页内自动忽略「按来源」。
        TodoGroupMode effectiveGroupMode;
        if (ShowAnnouncementFilters)
        {
            effectiveGroupMode = AnnouncementGroupModeIndex switch
            {
                1 => TodoGroupMode.Course,
                2 => TodoGroupMode.AnnouncementCategory,
                _ => TodoGroupMode.None,
            };
        }
        else
        {
            effectiveGroupMode = ShowListLayoutControls
                ? (TodoGroupMode)Math.Clamp(ListGroupModeIndex, 0, 2)
                : TodoGroupMode.None;
            if (IsPlatformView && effectiveGroupMode == TodoGroupMode.Source)
                effectiveGroupMode = TodoGroupMode.None;
        }
        List.GroupMode = effectiveGroupMode;

        List.Replace(query);
        OnPropertyChanged(nameof(ListTitle));
        OnPropertyChanged(nameof(ListSubtitle));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowMarkAllReadButton));
        OnPropertyChanged(nameof(HasMoreArchivedCompleted));
        OnPropertyChanged(nameof(LoadMoreArchivedButtonText));
        RefreshCalendar();
    }

    private IEnumerable<TodoItemViewModel> ApplyCompletedArchiveBatching(IEnumerable<TodoItemViewModel> ordered) =>
        _viewingArchivedCompleted ? ordered.Take(_archivedCompletedLimit) : ordered;

    /// <summary>
    /// 「计划内」排序：星标项优先置顶，其下按时间升序或有效优先级降序排列。
    /// </summary>
    private IEnumerable<TodoItemViewModel> OrderPlanned(IEnumerable<TodoItemViewModel> items)
    {
        var byStar = items.OrderByDescending(i => i.IsStarred);
        return ListSortModeIndex == 1
            ? byStar.ThenByDescending(i => (int)i.Model.EffectivePriority)
                    .ThenBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue)
            : byStar.ThenBy(i => i.Model.EffectiveDueAt)
                    .ThenByDescending(i => (int)i.Model.EffectivePriority);
    }

    /// <summary>
    /// 「作业」排序：已完成（含平台完成与本地勾选）的永远排在后面，未完成内部星标项优先置顶，再按时间或有效优先级排。
    /// </summary>
    private IEnumerable<TodoItemViewModel> OrderHomework(IEnumerable<TodoItemViewModel> items)
    {
        var byStatus = items
            .OrderBy(i => i.IsEffectivelyCompleted ? 1 : 0)
            .ThenByDescending(i => !i.IsEffectivelyCompleted && i.IsStarred);
        return ListSortModeIndex == 1
            ? byStatus.ThenByDescending(i => (int)i.Model.EffectivePriority)
                      .ThenBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue)
            : byStatus.ThenBy(i => i.Model.EffectiveDueAt ?? DateTimeOffset.MaxValue);
    }

    // ---------------- 交互 ----------------

    /// <summary>
    /// 由 View 在导航项被点击时调用。视图直接改 <see cref="SelectedNav"/>，
    /// 派生状态（列表标题、角标、筛选结果）统一在这里刷新。
    /// </summary>
    public void OnNavChanged()
    {
        ExitSearchForNavigation();
        SettingsOpen = false;
        JwImportOpen = false;

        // 「课表」是整页覆盖（网格需要宽度），不是列表筛选：切到它时打开课表页，
        // 切到别的导航项时自动关掉，避免它盖住待办列表。
        if (SelectedNav?.Key == "timetable") OpenTimetable();
        else TimetableOpen = false;

        if (SelectedNav?.Key == "exam-info") OpenExamInfo();
        else ExamInfoOpen = false;

        YktPptOpen = false;
        if (ShowEmbeddedYktPpt) EnsureYktPptEmbeddedLoaded();
        else YktPpt.CancelExport();
        if (ShowEmbeddedChaoxingMaterials) EnsureChaoxingMaterialsEmbeddedLoaded();
        else ChaoxingMaterials.CancelDownload();
        NotifyPlannedCalendarChanged();
        if (ShowPlannedCalendar) RefreshCalendar(force: true);

        if (SelectedNav?.Key == "electricity") OpenElectricity();
        else
        {
            CancelWaterQuery();
            ElectricityOpen = false;
        }

        // 两个详情面板的选中态都要清：它们各绑一个属性，
        // 只清一个会让「先选课程、再选待办」时两块详情叠加显示（实际踩过）。
        SelectedItem = null;
        List.ClearCourseSelection();
        QuickSourceFilter = "all";
        _announcementCategoryFilter = AnnouncementClassifier.KeyAll;
        SyncActivePlatformTabs();
        // 切离「已完成」视图时自动复位回默认近期列表，保证下次点进「已完成」秒开。
        if (SelectedNav?.Key != "completed" && ViewingArchivedCompleted)
            ResetViewingArchivedCompletedSilently();
        OnPropertyChanged(nameof(ShowCompletedArchiveBar));

        var isFullPageTool = SelectedNav?.Key is "timetable" or "exam-info" or "electricity";
        if (!isFullPageTool)
            ApplyFilter();
        RefreshNavState();
        NotifyPlatformViewProperties();
        OnPropertyChanged(nameof(ShowTodayClasses));
        OnPropertyChanged(nameof(QuickAddPlaceholder));
        OnPropertyChanged(nameof(ShowMyDayLowElectricityBanner));
    }

    /// <summary>刷新导航项的选中态与计数角标（单遍零分配扫描）。</summary>
    private void RefreshNavState()
    {
        var now = DateTimeOffset.Now;
        var today = now.Date;
        var archiveDays = CompletedAutoArchiveDays;
        var myDay = 0;
        var planned = 0;
        var completedCount = 0;
        var yktBadge = 0;
        var chaoxingBadge = List.CoursesWithPending;
        var pigaiBadge = 0;

        foreach (var item in _cache)
        {
            var kind = item.Kind;
            if (kind == TodoKind.Announcement)
            {
                if (!item.IsDone)
                {
                    if (item.Model.Source == TodoSource.Ykt) yktBadge++;
                    else if (item.Model.Source == TodoSource.Chaoxing) chaoxingBadge++;
                }
                continue;
            }

            if (item.IsEffectivelyCompleted)
            {
                if (!IsCompletedItemArchived(item.Model, archiveDays, now))
                    completedCount++;
                continue;
            }

            var due = item.Model.EffectiveDueAt;
            if (item.InMyDay || item.IsOverdue || (due is { } d && d.Date <= today))
                myDay++;

            if (due is not null && (kind == TodoKind.Homework || kind == TodoKind.Custom || kind == TodoKind.Exam))
                planned++;

            if (kind == TodoKind.Homework)
            {
                switch (item.Model.Source)
                {
                    case TodoSource.Ykt:
                        yktBadge++;
                        break;
                    case TodoSource.Chaoxing:
                        chaoxingBadge++;
                        break;
                    case TodoSource.Pigai:
                        pigaiBadge++;
                        break;
                }
            }
        }

        foreach (var nav in NavItems)
        {
            nav.IsSelected = ReferenceEquals(nav, SelectedNav);

            var count = nav.Key switch
            {
                "myday" => myDay,
                "planned" => planned,
                "completed" => completedCount,
                NavKeyYkt => yktBadge,
                NavKeyChaoxing => chaoxingBadge,
                NavKeyPigai => pigaiBadge,
                _ => 0,
            };

            nav.BadgeText = count > 0 ? (count > 99 ? "99+" : count.ToString()) : string.Empty;
        }
        RefreshPlatformTabBadges();
        OnPropertyChanged(nameof(ShowEmptyState));
        RefreshOverviewCards();
    }

    // 注意：这里刻意不监听 SelectedNav 的变化。导航状态由视图在点击时统一调用
    // OnNavChanged 刷新，避免「绑定写入 + 显式调用」导致同一套派生逻辑跑两遍。


    partial void OnListGroupModeIndexChanged(int value)
    {
        var normalized = AppSettings.NormalizeListGroupMode(value);
        if (normalized != value)
        {
            ListGroupModeIndex = normalized;
            return;
        }

        AppSettings.Current.ListGroupModeIndex = normalized;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(ListGroupButtonText));
        ApplyFilter();
    }

    partial void OnListSortModeIndexChanged(int value)
    {
        var normalized = AppSettings.NormalizeListSortMode(value);
        if (normalized != value)
        {
            ListSortModeIndex = normalized;
            return;
        }

        AppSettings.Current.ListSortModeIndex = normalized;
        SaveSettingsDebounced();
        OnPropertyChanged(nameof(ListSortButtonText));
        ApplyFilter();
    }

    partial void OnSelectedItemChanged(TodoItemViewModel? oldValue, TodoItemViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
        {
            // 选中待办时清掉课程选中：两个详情面板各绑一个属性，
            // 不清会让「先选课程、再选待办」时两块详情叠加显示（实际踩过）。
            List.ClearCourseSelection();
            newValue.IsSelected = true;

            if (newValue.Kind == TodoKind.Announcement)
                _ = EnsureAnnouncementDetailLoadedAsync(newValue);
        }
        OnPropertyChanged(nameof(HasDetailSelection));
        OnPropertyChanged(nameof(ShowMobileDetailOverlay));
    }

    partial void OnIsCheckingLoginChanged(bool value) => OnPropertyChanged(nameof(LoginButtonText));

    /// <summary>由 View 在复选框被点击时调用，持久化本地勾选并按「已完成」口径刷新视图。</summary>
    public async Task ToggleDoneAsync(TodoItemViewModel item)
    {
        if (item.IsCompletedOnServer) return;

        item.IsDone = !item.IsDone;

        if (item.Kind == TodoKind.Announcement)
        {
            if (item.IsDone) _localState.ReadAnnouncements.Add(item.Id);
            else _localState.ReadAnnouncements.Remove(item.Id);
        }
        else
        {
            if (item.IsDone) _localState.Done.Add(item.Id);
            else _localState.Done.Remove(item.Id);
        }

        // 版本自增：让在途同步知道「内存里的本地状态比它加载的快照新」。
        _localStateVersion++;
        await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
        EnqueueCloudLocalFlag(item.Kind == TodoKind.Announcement ? "read" : "done", item.Id, item.IsDone);
        if (item.Kind == TodoKind.Announcement)
        {
            var unreadCount = _cache.Count(i => i.Kind == TodoKind.Announcement && !i.IsDone);
            ShowUnreadBadge = unreadCount > 0;
            UnreadBadge = unreadCount > 99 ? "99+" : unreadCount.ToString();
        }
        RefreshReminderSnapshot();
        RefreshBackgroundReminders();
        ApplyFilter();
        RefreshNavState();
        RefreshOverviewCards();
        OnPropertyChanged(nameof(ListSubtitle));
        NotifyHomeWidgetsDirty();
        Synced?.Invoke(this, EventArgs.Empty);
    }

    // ---------------- 自建待办与本地标记 ----------------

    /// <summary>自建待办编辑对话框的回传内容。</summary>
    public sealed record ManualTodoDraft(
        string Title,
        DateTimeOffset? DueAt,
        TodoPriority Priority,
        IReadOnlyList<string> Tags,
        string? Note,
        DateTimeOffset? RemindAt,
        string? Location = null,
        DateTimeOffset? EndAt = null);

    /// <summary>新建自建事项。返回新事项的 id（标题为空时返回 null）。</summary>
    public async Task<string?> AddManualTodoAsync(ManualTodoDraft draft)
    {
        var id = await _manualTodoCoordinator.AddAsync(draft).ConfigureAwait(true);
        if (id is not null)
        {
            EnqueueCloudManualUpsert(_manualTodoCoordinator.FindById(id), isNew: true);
            RebuildAfterManualChange(id);
        }
        return id;
    }

    /// <summary>编辑自建事项（平台事项不从这里改）。</summary>
    public async Task UpdateManualTodoAsync(TodoItem item, ManualTodoDraft draft)
    {
        if (!item.IsManual) return;
        if (await _manualTodoCoordinator.UpdateAsync(item.Id, draft).ConfigureAwait(true))
        {
            EnqueueCloudManualUpsert(_manualTodoCoordinator.FindById(item.Id));
            RebuildAfterManualChange(item.Id);
        }
    }

    /// <summary>删除自建事项，并清掉它在本地状态里的标记。</summary>
    public async Task DeleteManualTodoAsync(TodoItem item)
    {
        if (!await _manualTodoCoordinator.DeleteAsync(item.Id).ConfigureAwait(true)) return;

        _localState.Done.Remove(item.Id);
        _localState.Starred.Remove(item.Id);
        _localState.InMyDay.Remove(item.Id);
        _localStateVersion++;
        await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
        EnqueueCloudManualDelete(item.Id);
        RebuildAfterManualChange(null);
    }

    /// <summary>增删改自建事项后重建列表与提醒快照。</summary>
    private void RebuildAfterManualChange(string? selectId)
    {
        BuildCache(_lastResult ?? new SyncResult());
        ApplyFilter();
        RefreshNavState();
        // 桌面端自动选中新建/修改项；移动端若原本就在查看该项详情（编辑场景），也同步刷新 SelectedItem 为最新对象，
        // 而新建待办时 SelectedItem 原为空，仍留在列表页不强行弹详情页。
        if (selectId is not null && ((App.MobileThemeHook is null && ShowTodoPane) || SelectedItem?.Id == selectId))
            SelectedItem = _cache.FirstOrDefault(i => i.Id == selectId);
        NotifyHomeWidgetsDirty();
        Synced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>考试缓存变更（本地加载 / 教务获取 / 手动增删 / 云端拉取 / 跨开考或结束时刻）后同步重建待办投影、提醒与小组件。</summary>
    private void OnExamsChanged(bool fromCloudOrLoad)
    {
        BuildCache(_lastResult ?? new SyncResult());
        ApplyFilter();
        RefreshNavState();
        RefreshOverviewCards(force: true);
        NotifyHomeWidgetsDirty();
        Synced?.Invoke(this, EventArgs.Empty);
        if (!fromCloudOrLoad)
            TriggerCloudAppConfigSync();
    }

    /// <summary>从待办详情页一键跳转至「考试与成绩」页查看完整考场与学期安排。</summary>
    public void OpenExamInfoFromTodoDetail()
    {
        SelectedItem = null;
        List.ClearCourseSelection();
        ExamSectionIndex = 0;
        OpenExamInfo();
    }

    /// <summary>切换星标（本地标记，不影响平台数据；实时置顶并刷新星标筛选）。</summary>
    public async Task ToggleStarAsync(TodoItemViewModel item)
    {
        item.IsStarred = !item.IsStarred;
        if (item.IsStarred) _localState.Starred.Add(item.Id);
        else _localState.Starred.Remove(item.Id);

        _localStateVersion++;
        ApplyFilter();
        await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
        EnqueueCloudLocalFlag("star", item.Id, item.IsStarred);
        NotifyHomeWidgetsDirty();
    }

    /// <summary>加入/移出「我的一天」。</summary>
    public async Task ToggleMyDayAsync(TodoItemViewModel item)
    {
        item.InMyDay = !item.InMyDay;
        if (item.InMyDay) _localState.InMyDay.Add(item.Id);
        else _localState.InMyDay.Remove(item.Id);

        _localStateVersion++;
        await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
        EnqueueCloudLocalFlag("myday", item.Id, item.InMyDay);
        ApplyFilter();
        RefreshNavState();
        OnPropertyChanged(nameof(ListSubtitle));
        NotifyHomeWidgetsDirty();
        Synced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>「打开」按钮的提示文案。</summary>
    public string OpenSourceTooltip => OperatingSystem.IsAndroid()
        ? "在雨课堂 App 中打开（未安装则回落浏览器）"
        : OpenLinksInApp
            ? "在应用内窗口打开（自动复用本应用登录态，免重复登录）"
            : "在浏览器中打开：作业直达答题页，公告直达公告详情页";

    /// <summary>应用内 WebView 打开的答题页地址（Android；null = 不显示 WebView 页）。</summary>
    [ObservableProperty]
    private string? _examWebUrl;

    /// <summary>关闭应用内答题页。</summary>
    public void CloseExamWeb() => ExamWebUrl = null;

    /// <summary>打开前将当前三源会话 Cookie 写入桌面应用内 WebView2。</summary>
    /// <summary>教务会话保存成功后立即激活/重置 10 分钟滑动保活。</summary>
    internal void OnJwSessionSaved()
    {
        JwSessionStatus = $"教务系统：已登录，后台每 {(int)JwKeepAliveService.DefaultInterval.TotalMinutes} 分钟自动保活";
        if (!App.DeferInitialLoad && !string.IsNullOrWhiteSpace(JwEffectiveLoginUrl))
            JwKeepAlive.Start(JwEffectiveLoginUrl, probeImmediately: false);
    }

    private void OnJwKeepAliveStatusChanged(JwKeepAliveProbeResult result)
    {
        Dispatcher.UIThread.Post(() => JwSessionStatus = result.Message);
    }

    /// <summary>信息门户或水费统一认证会话保存成功后立即激活/重置双层保活。</summary>
    internal void OnCampusPortalSessionSaved()
    {
        PortalSessionStatus = $"信息门户：已登录，后台每 {(int)PortalKeepAliveService.DefaultInterval.TotalMinutes} 分钟自动保活（支持统一认证无感续期）";
        if (!App.DeferInitialLoad && EnableZcstCampusServices)
            PortalKeepAlive.Start(probeImmediately: false);
    }

    private void OnPortalKeepAliveStatusChanged(PortalKeepAliveProbeResult result)
    {
        Dispatcher.UIThread.Post(() => PortalSessionStatus = result.Message);
    }

    public Task<int> SyncSessionCookiesToWebViewAsync(Avalonia.Controls.NativeWebView webView, string url) =>
        InAppWebSessionBridge.InjectForUrlAsync(
            webView, url, _session, _chaoxingCookie, _pigaiCookie, JwEffectiveLoginUrl);

    /// <summary>
    /// 从应用内 WebView 回读可能已被服务端续期/轮换的 Cookie，回写到本地加密会话文件。
    /// 若用户原本会话已过期但在应用内页面完成了重新登录，也会一并自动恢复应用登录态。
    /// </summary>
    public async Task CaptureSessionFromWebViewAsync(Avalonia.Controls.NativeWebView webView, string currentUrl)
    {
        try
        {
            var platform = InAppWebSessionBridge.DetectPlatform(currentUrl, JwEffectiveLoginUrl);
            if (platform == InAppWebPlatform.Yuketang)
            {
                var fresh = await YktLoginService.ReadSessionAsync(
                    webView,
                    universityId: 0,
                    term: _session?.Term ?? AppSettings.Current.Term).ConfigureAwait(true);
                if (fresh is null) return;
                await AdoptInAppYktSessionAsync(fresh).ConfigureAwait(true);
            }
            else if (platform == InAppWebPlatform.Chaoxing)
            {
                var fresh = await ChaoxingLoginService.CaptureAsync(webView).ConfigureAwait(true);
                if (fresh is { HasValue: true }
                    && !string.Equals(fresh.CookieHeader, _chaoxingCookie, StringComparison.Ordinal))
                {
                    _chaoxingCookie = fresh.CookieHeader;
                    ChaoxingMaterials.BindCookie(_chaoxingCookie);
                    HasChaoxingSession = true;
                    ChaoxingStatusText = $"已登录（uid {fresh.Uid}）";
                    await _chaoxingStore.SaveAsync(fresh).ConfigureAwait(true);
                    NotifyAccountChanged();
                    ScheduleCloudPushRegistrationSync();
                }
            }
            else if (platform == InAppWebPlatform.Pigai)
            {
                // 必须经过服务端/页面核验，防止未登录访问批改网时种下的匿名 PHPSESSID 被误存为已登录会话。
                var (fresh, _) = await PigaiLoginService.TryVerifyNowAsync(webView).ConfigureAwait(true);
                if (fresh is { HasValue: true }
                    && !string.Equals(fresh.CookieHeader, _pigaiCookie, StringComparison.Ordinal))
                {
                    _pigaiCookie = fresh.CookieHeader;
                    HasPigaiSession = true;
                    PigaiStatusText = string.IsNullOrWhiteSpace(fresh.Account)
                        ? "已登录"
                        : $"已登录（{fresh.Account}）";
                    await _pigaiStore.SaveAsync(fresh).ConfigureAwait(true);
                    NotifyAccountChanged();
                    ScheduleCloudPushRegistrationSync();
                }
            }
            else if (platform == InAppWebPlatform.Jw && !string.IsNullOrWhiteSpace(JwEffectiveLoginUrl))
            {
                if (await JwSessionService.SaveAsync(webView, JwEffectiveLoginUrl, currentUrl).ConfigureAwait(true))
                    OnJwSessionSaved();
            }
            else if (platform == InAppWebPlatform.CampusPortal)
            {
                if (await WaterSessionService.SaveAsync(webView, currentUrl).ConfigureAwait(true))
                    OnCampusPortalSessionSaved();
            }
        }
        catch (Exception)
        {
            // 应用内浏览回写是尽力而为的保活手段，失败不干扰页面交互。
        }
    }

    /// <summary>
    /// 接管应用内雨课堂窗口回读到的新会话：
    /// <list type="bullet">
    /// <item>若 WebView 仍残留上次已报 401000 失效的旧 <c>sessionid</c>，直接跳过等待用户完成重登；</item>
    /// <item>若仅延长了有效期或刷新了 csrftoken（且当前已健康登录），静默落盘不打断同步；</item>
    /// <item>若是重新登录或替换了 <c>sessionid</c>，按与 <see cref="AdoptSessionAsync"/> 一致的闭环执行：
    /// 先停自动同步与在途同步 → 替换 <c>_api</c> → 落盘 → 立即刷新一次 → 确保恢复自动同步。</item>
    /// </list>
    /// </summary>
    internal async Task<bool> AdoptInAppYktSessionAsync(
        YktSession fresh,
        Func<YktSession, IYktApi>? apiFactory = null,
        Func<Task>? refreshOverride = null,
        Func<Task>? startAutoSyncOverride = null)
    {
        if (_api is null
            && _sessionFile is { HasUnrecoveredAuthFailure: true } failedFile
            && string.Equals(failedFile.SessionId, fresh.SessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!InAppWebSessionBridge.ShouldUpdateYktSession(_session, fresh))
            return false;

        var sessionChanged = _session is null
            || !string.Equals(_session.SessionId, fresh.SessionId, StringComparison.Ordinal);
        var needsActivation = _api is null || sessionChanged || !string.IsNullOrEmpty(AuthWarning);

        if (!needsActivation)
        {
            _session = fresh;
            await SaveSessionStateAsync("inapp-webview-refreshed", validated: true).ConfigureAwait(true);
            return true;
        }

        await AutoSync.StopAsync().ConfigureAwait(true);
        await WaitForSyncToStopAsync().ConfigureAwait(true);

        _session = fresh;
        ReplaceYktApi(apiFactory is not null ? apiFactory(fresh) : new YktApiClient(fresh));
        LoginStatusText = "已登录";
        AuthWarning = string.Empty;
        ErrorMessage = string.Empty;
        NotifyAccountChanged();

        await SaveSessionStateAsync("inapp-webview-refreshed", validated: true).ConfigureAwait(true);

        if (refreshOverride is not null)
            await refreshOverride().ConfigureAwait(true);
        else
            await RunRefreshCoreAsync().ConfigureAwait(true);

        if (State == AppState.Ready && !AutoSync.IsRunning)
        {
            if (startAutoSyncOverride is not null)
                await startAutoSyncOverride().ConfigureAwait(true);
            else
                await AutoSync.StartAsync(AppSettings.Current.AutoRefreshMinutes).ConfigureAwait(true);
        }

        return true;
    }

    /// <summary>尝试解析待办事项对应的源平台链接；自建事项返回 null，绝不误跳雨课堂。</summary>
    private string? TryResolveSourceUrl(TodoItemViewModel item)
    {
        if (item.IsManual) return null;
        if (!string.IsNullOrWhiteSpace(item.SourceUrl)) return item.SourceUrl;
        if (!item.IsSourceYkt || item.ClassroomId <= 0) return null;
        return YktUrls.CourseLog(item.ClassroomId, _session?.UniversityId ?? AppSettings.Current.UniversityId, _session?.BaseUrl);
    }

    /// <summary>打开待办事项对应的平台原页面（桌面默认走应用内免登窗口，可在设置切换回外部浏览器）。</summary>
    public void OpenSource(TodoItemViewModel item)
    {
        var url = TryResolveSourceUrl(item);
        if (string.IsNullOrWhiteSpace(url))
        {
            // 自建事项无外部平台页面：直接在主界面选中展开右侧详情。
            FocusItemInMain(item);
            return;
        }

        // Android：试卷类作业在应用内 WebView 打开移动答题页（cookie 全局共享、
        // 直接带着登录态），比拉起雨课堂 App 首页的体验好得多。
        if (OperatingSystem.IsAndroid() && TryBuildMobileExamUrl(url) is { } mobileUrl)
        {
            ExamWebUrl = mobileUrl;
            return;
        }

        // 桌面端：开启「应用内打开」且属于三源平台时，直接复用 App WebView2 免登打开。
        if (!OperatingSystem.IsAndroid()
            && OpenLinksInApp
            && InAppWebSessionBridge.IsSupportedPlatformUrl(url)
            && InAppWebRequested is { } openInApp)
        {
            openInApp(url, item.Title);
            return;
        }

        if (PlatformServices is { } ps)
        {
            if (!ps.OpenInPlatformApp(item.Model.Source, url) && !ps.OpenInYktApp(url))
                ps.OpenUrl(url);
        }
    }

    /// <summary>当前平台是否支持直接拉起雨课堂 / 学习通 / 批改网原生 App。</summary>
    public bool SupportsNativePlatformApps => PlatformServices?.SupportsNativePlatformApps == true;

    /// <summary>
    /// 直接拉起待办对应平台的原生客户端 App（雨课堂 / 学习通 / 批改网）。
    /// 未安装对应 App 时自动回落到应用内网页或系统浏览器，并给出提示。
    /// </summary>
    public void OpenInNativePlatformApp(TodoItemViewModel item)
    {
        if (item.IsManual)
        {
            FocusItemInMain(item);
            return;
        }

        var url = TryResolveSourceUrl(item);
        if (PlatformServices is { } ps && ps.OpenInPlatformApp(item.Model.Source, url))
            return;

        SyncStatus = $"未检测到{item.SourceBadgeText} App，已改为网页打开";
        OpenSource(item);
    }

    /// <summary>直接拉起学习通原生 App 查看网课；未安装时回落网页。</summary>
    public void OpenChaoxingCourseInApp(ChaoxingCourseViewModel course)
    {
        if (PlatformServices is { } ps && ps.OpenInPlatformApp(TodoSource.Chaoxing, course.CourseUrl))
            return;

        SyncStatus = "未检测到学习通 App，已改为网页打开";
        OpenChaoxingCourse(course);
    }

    /// <summary>从桌面小组件或其他入口切回主界面待办列表并选中指定事项。</summary>
    public void FocusItemInMain(TodoItemViewModel item)
    {
        SettingsOpen = false;
        TimetableOpen = false;
        ElectricityOpen = false;
        ExamInfoOpen = false;
        YktPptOpen = false;
        JwImportOpen = false;
        SelectedItem = item;
    }

    /// <summary>强制使用系统默认浏览器打开待办原页面。</summary>
    public void OpenSourceExternal(TodoItemViewModel item)
    {
        var url = TryResolveSourceUrl(item);
        if (string.IsNullOrWhiteSpace(url)) return;
        PlatformServices?.OpenUrl(url);
    }

    /// <summary>
    /// 打开学习通课程首页。
    /// 桌面端开启「应用内打开」时走应用内免登窗口；Android 沿用内嵌 WebView。
    /// </summary>
    public void OpenChaoxingCourse(ChaoxingCourseViewModel course)
    {
        if (course.CourseUrl is not { } url) return;

        if (OperatingSystem.IsAndroid() && TryBuildMobileExamUrl(url) is { } mobileUrl)
        {
            ExamWebUrl = mobileUrl;
            return;
        }

        if (!OperatingSystem.IsAndroid()
            && OpenLinksInApp
            && InAppWebSessionBridge.IsSupportedPlatformUrl(url)
            && InAppWebRequested is { } openInApp)
        {
            openInApp(url, course.CourseName);
            return;
        }

        PlatformServices?.OpenUrl(url);
    }

    /// <summary>强制使用系统默认浏览器打开学习通课程首页。</summary>
    public void OpenChaoxingCourseExternal(ChaoxingCourseViewModel course)
    {
        if (course.CourseUrl is { } url) PlatformServices?.OpenUrl(url);
    }

    /// <summary>
    /// 能在应用内 WebView 打开的页面：v2 web 的试卷/章节作业（同域 cookie），
    /// 以及学习通的作业/考试/课程页（WebView 与登录页共享 cookie 存储）。
    /// 不是这类链接时返回 null（走拉起雨课堂 App / 浏览器）。
    /// 注意不能换成 changjiang-exam 的旧考试系统地址：它是独立 token 会话（401）。
    /// </summary>
    private static string? TryBuildMobileExamUrl(string url)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(url, @"/v2/web/(?:cloud/student/)?(exam|exercise)/"))
            return url;
        if (url.Contains("chaoxing.com", StringComparison.OrdinalIgnoreCase))
            return url;
        return null;
    }

    /// <summary>「全部标记为已读」的结果。</summary>
    /// <param name="LocalApplied">本应用的已读状态是否已落地。</param>
    /// <param name="RemoteSynced">雨课堂服务端是否也接受了这次反写。</param>
    /// <param name="RemoteFailureReason">未接受时的具体原因（原样来自接口层）。</param>
    /// <param name="AuthExpired">原因是否为登录态失效（要重新登录，不是重试）。</param>
    public sealed record MarkAllReadResult(
        bool LocalApplied, bool RemoteSynced, string? RemoteFailureReason, bool AuthExpired);

    /// <summary>
    /// 把公告全部标记为已读。
    /// <para>
    /// 顺序很重要：**先落地本应用、再尽力同步雨课堂**。公告的已读判据是
    /// 「本地 <c>ReadAnnouncements</c> ∪ 学习日志 <c>hasRead</c>」（见 SyncService），
    /// 与通知中心的 <c>user_read_all</c> 接口无关；后者只是顺手替用户把雨课堂的
    /// 通知中心也清掉，而且它的响应格式从未被验证过（docs/ykt-api.md）。
    /// 因此远程成败不该决定用户能不能清掉自己的未读——原先却是「远程失败就整体失败」，
    /// 结果用户点了没反应，只看到一句无从下手的报错。
    /// </para>
    /// </summary>
    public async Task<MarkAllReadResult> MarkAllReadAsync(CancellationToken ct = default)
    {
        var announcementVms = _cache.Where(i => i.Kind == TodoKind.Announcement).ToList();
        if (_api is null && announcementVms.Count == 0)
            return new MarkAllReadResult(false, false, "未登录", false);

        // ① 本地先落地（覆盖雨课堂与学习通全部公告，纯学习通用户也能正常全部标为已读）。
        var markedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in _lastResult?.Announcements ?? [])
        {
            _localState.ReadAnnouncements.Add(a.Id);
            markedIds.Add(a.Id);
        }
        foreach (var i in announcementVms)
        {
            _localState.ReadAnnouncements.Add(i.Id);
            markedIds.Add(i.Id);
            i.IsDone = true;
        }

        _localStateVersion++;
        await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
        EnqueueCloudLocalFlagsBatch("read", markedIds, true);

        List.Rebuild();
        ShowUnreadBadge = false;
        UnreadBadge = "0";
        RefreshNavState();
        RefreshOverviewCards();
        OnPropertyChanged(nameof(ListSubtitle));
        NotifyHomeWidgetsDirty();
        Synced?.Invoke(this, EventArgs.Empty);

        // ② 若已登录雨课堂，再尽力同步到雨课堂；未登录雨课堂（纯学习通）则本地落地即视为成功。
        if (_api is null)
            return new MarkAllReadResult(true, true, null, false);

        try
        {
            var ok = await _api.MarkAllReadAsync(ct).ConfigureAwait(true);
            return new MarkAllReadResult(true, ok, ok ? null : "接口未返回成功", false);
        }
        catch (YktAuthExpiredException ex)
        {
            return new MarkAllReadResult(true, false, ex.Message, true);
        }
        catch (YktApiException ex)
        {
            return new MarkAllReadResult(true, false, ex.Message, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new MarkAllReadResult(true, false, $"{ex.GetType().Name}: {ex.Message}", false);
        }
    }

    private static string Tail(string s) => s.Length <= 6 ? s : s[^6..];
}
