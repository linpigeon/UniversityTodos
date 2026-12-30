using System;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 教务数据导入：在**独立弹窗**里打开教务系统；课表通过悬浮球抓取，考试信息进入查询页后直接读取 JSON。
/// <para>
/// <b>为什么用 <see cref="NativeWebDialog"/> 而不是内嵌 <see cref="NativeWebView"/></b>：
/// 实测内嵌方案有两个问题——弹窗与会话内容挤在同一块区域（与待办列表重叠），
/// 且原生面被外层容器裁切。独立弹窗与「长江雨课堂登录」是同款形态：浮在应用之上、不占应用版面。
/// </para>
/// <para>
/// <b>二级页在同一窗口内跳转</b>：教务系统大量用 <c>target="_blank"</c> / <c>window.open</c>
/// 打开功能页（如「个人课表查询」）。默认行为会另开窗口或什么都不发生，
/// 所以拦截 <c>NewWindowRequested</c>（置 <c>Handled = true</c>）并改为在本弹窗导航。
/// </para>
/// </summary>
public partial class JwImportView : UserControl
{
    /// <summary>教务系统常用的窗口尺寸（课表页较宽，默认窗口会挤）。</summary>
    private const int WindowWidth = 1180;

    private const int WindowHeight = 820;

    private NativeWebDialog? _dialog;
    private NativeWebView? _androidWebView;
    private int _androidDetachGeneration;
    private bool _running;
    private bool _adapterCreated;
    private bool _dialogShown;
    private CancellationTokenSource? _ballCts;

    private JwWebViewHandle? ActiveWebView =>
        _androidWebView is not null ? new JwWebViewHandle(_androidWebView)
        : _dialog is not null ? new JwWebViewHandle(_dialog)
        : null;

    /// <summary>
    /// 页面就绪闸门。**这是修掉「Unable to invoke script before any page was loaded」的关键**：
    /// 弹窗刚 <c>Show()</c> 时还没有任何页面加载完成，此刻 <c>InvokeScript</c> 必定失败
    /// （实测记录见 <see cref="PageReadyGate"/>）。注入循环读它，在此之前一个脚本都不发。
    /// </summary>
    private readonly PageReadyGate _pageGate = new();

    /// <summary>
    /// 是否已经为本弹窗发起过首次导航。
    /// <para>
    /// 首次导航必须同时等 <c>AdapterCreated</c> 与 <c>Show()</c> 完成：
    /// Android 实测 AdapterCreated 早于 Show 返回，在 Show 之前 Navigate 会丢失，
    /// 页面一直空白且没有 NavigationStarted/Completed。
    /// </para>
    /// </summary>
    private bool _initialNavigationStarted;
    private bool _sessionPrepared;
    private string? _lastCredentialFillUrl;

    public JwImportView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>
    /// 首次导航必须同时满足：适配器已创建且弹窗已经 Show 完成。
    /// Android 实测 AdapterCreated 会早于 Show 返回；在 Show 之前 Navigate 会丢失，
    /// 页面停在空白，也不会有 NavigationStarted/Completed。
    /// </summary>
    private void TryNavigateInitial(MainViewModel vm)
    {
        if (!_adapterCreated || !_dialogShown || _sessionPrepared) return;
        var active = ActiveWebView;
        if (active is null) return;
        _sessionPrepared = true;
        _ = RestoreAndNavigateAsync(vm, active);
    }

    private string ResolveTargetUrl(MainViewModel vm) =>
        !string.IsNullOrWhiteSpace(vm.JwActiveTargetUrl)
            ? vm.JwActiveTargetUrl.Trim()
            : vm.JwEffectiveLoginUrl;

    private static string ResolveDialogTitle(MainViewModel vm) =>
        vm.JwImportForGrades
            ? "教务系统 · 成绩与执行计划"
            : vm.JwImportForExam
                ? "教务系统 · 考试信息查询"
                : vm.HasActiveSchoolAdapter
                    ? $"课表导入 · {vm.ActiveSchoolAdapterHeader}"
                    : "教务系统 · 登录并进入课表查询页";

    private async Task RestoreAndNavigateAsync(MainViewModel vm, JwWebViewHandle webView)
    {
        var targetUrl = ResolveTargetUrl(vm);
        if (!string.IsNullOrWhiteSpace(targetUrl))
            await JwSessionService.RestoreAsync(webView, targetUrl).ConfigureAwait(true);
        var current = ActiveWebView;
        if (current is not null && (current.Wraps(webView.View) || current.Wraps(webView.Dialog)))
            NavigateToLoginPage(vm);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Vm is { } vm)
        {
            vm.PropertyChanged += OnVmPropertyChanged;
            // 仅在真正激活教务 WebView 会话时弹窗；处于高校索引选择页时不提前弹窗。
            if (vm.JwImportOpen && vm.JwWebSessionActive) OpenDialog();
        }
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Vm is { } vm) vm.PropertyChanged -= OnVmPropertyChanged;
        CloseDialog();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainViewModel.JwImportOpen) or nameof(MainViewModel.JwWebSessionActive)))
            return;

        if (Vm is { JwImportOpen: true, JwWebSessionActive: true }) OpenDialog();
        else CloseDialog();
    }

    // ---------------- 弹窗生命周期 ----------------

    private void OpenDialog()
    {
        var vm = Vm;
        if (vm is null) return;

        if (OperatingSystem.IsAndroid())
        {
            OpenAndroidEmbeddedWebView(vm);
            return;
        }

        if (_dialog is not null)
        {
            // 已经开着：只聚焦，不重建（重建会丢掉用户已登录的会话状态）。
            try { _dialog.Focus(); } catch (Exception ex) { JwCaptureService.Log($"Focus 失败: {ex.Message}"); }
            return;
        }

        NativeWebDialog dialog;
        try
        {
            dialog = new NativeWebDialog
            {
                Title = ResolveDialogTitle(vm),
                CanUserResize = true,
                ShowFocused = true,
            };
            // 属性与尺寸必须在 Show 之前设置，Show 之后不再生效。
            dialog.Resize(WindowWidth, WindowHeight);
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"无法创建教务窗口：{ex.Message}");
            JwCaptureService.Log($"创建弹窗失败: {ex.Message}");
            return;
        }

        // 每次重开都是新弹窗：首次导航与页面就绪状态都要跟着重置，
        // 否则会带着上一个弹窗的「已就绪」状态去撞新页面的加载期。
        _initialNavigationStarted = false;
        _sessionPrepared = false;
        _adapterCreated = false;
        _dialogShown = false;
        _pageGate.Reset();

        _dialog = dialog;
        MainViewModel.JwDialogAccessor = () => _dialog is not null ? new JwWebViewHandle(_dialog) : null;
        MainViewModel.JwPageGate = _pageGate;

        dialog.AdapterCreated += (_, _) =>
        {
            _adapterCreated = true;
            JwCaptureService.Log("AdapterCreated");
            vm.SetTimetableStatus(string.Empty);
            _pageGate.MarkAdapterCreated();

            // 适配器可能早于 Show 就绪：这里只记录，真正 Navigate 等 Show 完成后再发。
            TryNavigateInitial(vm);
        };
        dialog.AdapterDestroyed += (_, _) => JwCaptureService.Log("AdapterDestroyed");

        // 跳转开始 → 关闸（此刻在飞的脚本会被销毁上下文，以 TaskCanceledException 结束，
        // 已由 JwCaptureService 收敛）；加载完成 → 开闸，注入循环随即补上悬浮球。
        dialog.NavigationStarted += (_, _) => _pageGate.MarkNavigating();

        dialog.NavigationCompleted += (_, e) =>
        {
            JwCaptureService.Log($"NavigationCompleted success={e.IsSuccess} url={e.Request}");
            vm.JwWindowStateText = e.IsSuccess
                ? $"当前页面：{e.Request}"
                : $"页面加载失败（{e.Request}）：请确认网址与网络后重试。";
            _pageGate.MarkReady();
            if (e.IsSuccess)
            {
                _ = SaveJwSessionAndKeepAliveAsync(dialog, vm, e.Request);
                var verifiedUrl = !string.IsNullOrWhiteSpace(vm.JwActiveTargetUrl)
                    ? vm.JwActiveTargetUrl
                    : e.Request?.AbsoluteUri;
                _ = vm.RememberVerifiedJwUrlAsync(verifiedUrl);
                _ = TryAutoFillJwCredentialsAsync(new JwWebViewHandle(dialog), vm, e.Request);
            }
            // 页面每次加载完成后悬浮球都会被清掉，这里立刻重启循环（内部会重新注入）。
            StartBallLoop();
            if (vm.JwImportForExam && e.IsSuccess && ExamService.IsExamPage(e.Request))
                _ = FetchExamInfoAsync(vm);
            if (vm.JwImportForGrades && e.IsSuccess && GradeService.IsGradePage(e.Request))
                _ = FetchGradeInfoAsync(vm);
        };

        // 二级页在同一窗口内跳转：教务菜单多以新窗口打开功能页。
        dialog.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            JwCaptureService.Log($"NewWindowRequested → 改为同窗口导航: {e.Request}");
            try
            {
                if (e.Request is not null) _dialog?.Navigate(e.Request);
            }
            catch (Exception ex)
            {
                JwCaptureService.Log($"同窗口导航失败: {ex.Message}");
            }
        };

        dialog.Closing += (_, _) =>
        {
            // 用户直接关掉弹窗：若在课表高校索引模式下则退回高校索引，考试/成绩则收起导入面板。
            JwCaptureService.Log("弹窗被用户关闭");
            StopBallLoop();
            _ = SaveJwSessionAndKeepAliveAsync(dialog, vm, null);
            _dialog = null;
            MainViewModel.JwDialogAccessor = null;
            MainViewModel.JwPageGate = null;
            if (Vm is { IsJwImportForTimetable: true } cur)
                cur.BackToSchoolIndex();
            else
                Vm?.CloseJwImport();
        };

        try
        {
            var owner = TopLevel.GetTopLevel(this);
            if (owner is null)
            {
                // 还没挂上可视树就没有 owner 可依附；交给下次可视化时再开。
                vm.SetTimetableStatus("界面尚未就绪，请稍后重试。");
                _dialogShown = false;
                _adapterCreated = false;
                _dialog = null;
                MainViewModel.JwDialogAccessor = null;
                MainViewModel.JwPageGate = null;
                return;
            }
            dialog.Show(owner);
            _dialogShown = true;
        }
        catch (Exception ex)
        {
            _dialogShown = false;
            _adapterCreated = false;
            vm.SetTimetableStatus($"无法打开教务窗口：{ex.Message}");
            JwCaptureService.Log($"Show 失败: {ex.Message}");
            _dialog = null;
            MainViewModel.JwDialogAccessor = null;
            MainViewModel.JwPageGate = null;
            return;
        }

        vm.JwWindowStateText = "窗口已打开，正在加载登录页…";
        TryNavigateInitial(vm);

        // 这里就把注入循环启起来（它会在闸门关闭期间按兵不动），
        // 于是「适配器没建好」「页面没加载完」这些阶段也都还有状态可看、可诊断。
        StartBallLoop();
    }

    /// <summary>
    /// Android 专用内嵌教务 WebView：挂载在当前前台 MainActivity 的可视树中，
    /// 使 Android WebView 使用前台 Activity Context，原生 HTML &lt;select&gt; 下拉框、日期选择器与弹窗可正常弹出。
    /// </summary>
    private void OpenAndroidEmbeddedWebView(MainViewModel vm)
    {
        if (_androidWebView is not null)
        {
            AndroidWebTitleText.Text = ResolveDialogTitle(vm);
            AndroidWebOverlay.IsVisible = true;
            return;
        }

        _androidDetachGeneration++;
        _initialNavigationStarted = false;
        _sessionPrepared = false;
        _adapterCreated = false;
        _dialogShown = false;
        _pageGate.Reset();

        var webView = new NativeWebView();
        _androidWebView = webView;
        MainViewModel.JwDialogAccessor = () => _androidWebView is not null ? new JwWebViewHandle(_androidWebView) : null;
        MainViewModel.JwPageGate = _pageGate;
        AndroidWebTitleText.Text = ResolveDialogTitle(vm);

        webView.AdapterCreated += (_, _) =>
        {
            if (!ReferenceEquals(_androidWebView, webView)) return;
            _adapterCreated = true;
            JwCaptureService.Log("Android NativeWebView AdapterCreated");
            vm.SetTimetableStatus(string.Empty);
            _pageGate.MarkAdapterCreated();
            TryNavigateInitial(vm);
        };
        webView.AdapterDestroyed += (_, _) => JwCaptureService.Log("Android NativeWebView AdapterDestroyed");
        webView.NavigationStarted += (_, _) =>
        {
            if (!ReferenceEquals(_androidWebView, webView)) return;
            _pageGate.MarkNavigating();
        };
        webView.NavigationCompleted += (_, e) =>
        {
            if (!ReferenceEquals(_androidWebView, webView)) return;
            JwCaptureService.Log($"Android NavigationCompleted success={e.IsSuccess} url={e.Request}");
            vm.JwWindowStateText = e.IsSuccess
                ? $"当前页面：{e.Request}"
                : $"页面加载失败（{e.Request}）：请确认网址与网络后重试。";
            _pageGate.MarkReady();
            if (e.IsSuccess)
            {
                _ = SaveJwSessionAndKeepAliveAsync(webView, vm, e.Request);
                var verifiedUrl = !string.IsNullOrWhiteSpace(vm.JwActiveTargetUrl)
                    ? vm.JwActiveTargetUrl
                    : e.Request?.AbsoluteUri;
                _ = vm.RememberVerifiedJwUrlAsync(verifiedUrl);
                _ = TryAutoFillJwCredentialsAsync(new JwWebViewHandle(webView), vm, e.Request);
            }
            StartBallLoop();
            if (vm.JwImportForExam && e.IsSuccess && ExamService.IsExamPage(e.Request))
                _ = FetchExamInfoAsync(vm);
            if (vm.JwImportForGrades && e.IsSuccess && GradeService.IsGradePage(e.Request))
                _ = FetchGradeInfoAsync(vm);
        };
        webView.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            JwCaptureService.Log($"Android NewWindowRequested → 同视图导航: {e.Request}");
            try
            {
                if (e.Request is not null && ReferenceEquals(_androidWebView, webView))
                    webView.Navigate(e.Request);
            }
            catch (Exception ex)
            {
                JwCaptureService.Log($"Android 同视图导航失败: {ex.Message}");
            }
        };

        AndroidWebHost.Children.Clear();
        AndroidWebHost.Children.Add(webView);
        AndroidWebOverlay.IsVisible = true;
        _dialogShown = true;

        vm.JwWindowStateText = "页面已打开，正在加载登录页…";
        TryNavigateInitial(vm);
        StartBallLoop();
    }

    /// <summary>供 MobileShellView 在系统返回键按下时优先处理内嵌教务网页的返回。</summary>
    public bool TryHandleAndroidBack()
    {
        if (!OperatingSystem.IsAndroid() || _androidWebView is null || !AndroidWebOverlay.IsVisible)
            return false;

        if (_androidWebView.CanGoBack)
        {
            try { _androidWebView.GoBack(); } catch { }
            return true;
        }

        ExitAndroidWebSession();
        return true;
    }

    private void ExitAndroidWebSession()
    {
        CloseDialog();
        if (Vm is { IsJwImportForTimetable: true } cur)
            cur.BackToSchoolIndex();
        else
            Vm?.CloseJwImport();
    }

    private void OnAndroidWebBackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_androidWebView?.CanGoBack == true)
        {
            try { _androidWebView.GoBack(); } catch { }
            return;
        }
        ExitAndroidWebSession();
    }

    private void OnAndroidWebRefreshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try { _androidWebView?.Refresh(); } catch { }
    }

    private void OnAndroidWebCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        ExitAndroidWebSession();

    /// <summary>
    /// 打开教务登录页。<b>只能在 AdapterCreated 且 Show() 完成后调用</b>——抢跑会丢掉这次导航，
    /// 页面停在空白，脚本能力也就无从谈起。由 <see cref="TryNavigateInitial"/> 统一把关。
    /// </summary>
    private void NavigateToLoginPage(MainViewModel vm)
    {
        if (_initialNavigationStarted) return;

        var url = ResolveTargetUrl(vm);
        if (url.Length == 0)
        {
            // 走到这里说明连已保存的网址都没有，窗口只会是一片空白——必须给出原因。
            vm.SetTimetableStatus("尚未选择高校或填写教务网址，请先在高校索引中选择学校或手动输入教务登录页网址。");
            JwCaptureService.Log("Navigate 跳过：没有可用的教务网址");
            return;
        }

        Uri target;
        try
        {
            var isZf = UniversalAcademicParser.IsLikelyZhengfangUrl(url);
            target = new Uri(vm.JwImportForGrades && isZf ? GradeService.BuildGradePageUrl(url)
                : vm.JwImportForExam && isZf ? ExamService.BuildExamPageUrl(url) : url);
        }
        catch (UriFormatException ex)
        {
            vm.SetTimetableStatus($"教务系统网址无法识别：{ex.Message}");
            JwCaptureService.Log($"网址解析失败: {ex.Message}");
            return;
        }

        try
        {
            var target2 = ActiveWebView;
            if (target2 is null)
            {
                // 正常路径不会走到这里（ActiveWebView 在注册事件之前就赋值了）。
                // 真走到了就说明顺序被改坏了——宁可报出来，也不要留一个永远空白的窗口。
                vm.SetTimetableStatus("教务窗口尚未就绪，无法打开登录页。");
                JwCaptureService.Log("Navigate 跳过：ActiveWebView 为空");
                return;
            }

            _initialNavigationStarted = true;
            target2.Navigate(target);
            JwCaptureService.Log($"Navigate → {target}");
        }
        catch (Exception ex)
        {
            // 失败就放开标志：导航事件如果后来又来了，还能再试一次。
            _initialNavigationStarted = false;
            vm.SetTimetableStatus($"无法打开教务系统页面：{ex.Message}");
            JwCaptureService.Log($"Navigate 失败: {ex.Message}");
        }
    }

    private async Task TryAutoFillJwCredentialsAsync(JwWebViewHandle webView, MainViewModel vm, Uri? currentUri)
    {
        if (!vm.JwCredential.HasCredential || currentUri is null) return;
        var urlKey = currentUri.GetLeftPart(UriPartial.Path);
        if (string.Equals(_lastCredentialFillUrl, urlKey, StringComparison.OrdinalIgnoreCase)) return;

        await Task.Delay(300).ConfigureAwait(true);
        var active = ActiveWebView;
        if (active is null || (!active.Wraps(webView.View) && !active.Wraps(webView.Dialog))) return;

        var res = (await JwCaptureService.TryEvalAsync(
            active,
            JwCaptureService.BuildJwCredentialLoginScript(
                vm.JwCredential.AccountInput,
                vm.JwCredential.PasswordInput,
                allowAutoSubmit: true)).ConfigureAwait(true))
            ?.Trim().Trim('"');

        if (string.IsNullOrEmpty(res)) return;
        _lastCredentialFillUrl = urlKey;
        if (res == "submitted")
            vm.JwWindowStateText = "已使用保存的教务凭据自动提交登录…";
        else if (res == "captcha")
            vm.JwWindowStateText = "已自动填充学号与密码，请在页面中完成验证码/滑块后登录。";
    }

    private void CloseDialog()
    {
        StopBallLoop();
        var dialog = _dialog;
        var androidView = _androidWebView;
        var active = ActiveWebView;
        var adapterWasCreated = _adapterCreated;
        var loginUrl = Vm is { } vmForSave ? ResolveTargetUrl(vmForSave) : null;
        if (active is not null && adapterWasCreated && !string.IsNullOrWhiteSpace(loginUrl) && Vm is { } vm)
            _ = SaveJwSessionAndKeepAliveAsync(active, vm, null);
        _dialogShown = false;
        _adapterCreated = false;
        _initialNavigationStarted = false;
        _sessionPrepared = false;
        _lastCredentialFillUrl = null;
        _dialog = null;
        _androidWebView = null;
        MainViewModel.JwDialogAccessor = null;
        MainViewModel.JwPageGate = null;

        if (androidView is not null)
        {
            AndroidWebOverlay.IsVisible = false;
            if (adapterWasCreated)
            {
                AndroidWebHost.Children.Remove(androidView);
            }
            else
            {
                // Android 上若用户在 WebView Adapter 初始化半途立刻返回，延迟 260ms 再卸载避免 UI 死锁。
                var gen = ++_androidDetachGeneration;
                _ = Task.Delay(260).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_androidDetachGeneration != gen) return;
                    AndroidWebHost.Children.Remove(androidView);
                }), TaskScheduler.Default);
            }
        }

        if (dialog is null) return;

        try { dialog.Close(); } catch (Exception ex) { JwCaptureService.Log($"Close 失败: {ex.Message}"); }
        try { dialog.Dispose(); } catch (Exception ex) { JwCaptureService.Log($"Dispose 失败: {ex.Message}"); }
    }

    // ---------------- 悬浮球轮询 ----------------

    private void StartBallLoop()
    {
        if (_running || ActiveWebView is null) return;
        if (Vm is not { JwImportOpen: true, JwWebSessionActive: true } vm) return;
        if (string.IsNullOrWhiteSpace(ResolveTargetUrl(vm)))
        {
            vm.SetTimetableStatus("请先在高校索引中选择学校，或在上方手动填写教务登录页网址。");
            return;
        }

        _running = true;
        var cts = new CancellationTokenSource();
        _ballCts = cts;

        // fire-and-forget：内部自己兜异常（从 async void 逃逸异常会终止进程），并由本轮任务独享释放 cts。
        _ = RunAsync(vm, cts);
    }

    private void StopBallLoop()
    {
        _running = false;
        var cts = _ballCts;
        _ballCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* 已停过 */ }
        // 刻意不在这里 Dispose：释放交给 RunAsync(vm, cts) 自己的 finally。
    }

    private async Task RunAsync(MainViewModel vm, CancellationTokenSource ownedCts)
    {
        var ct = ownedCts.Token;
        // 首次导航不在这里发——必须等 AdapterCreated 与 Show 都完成（见 NavigateToLoginPage 的注释）。
        var active = ActiveWebView;
        if (active is null)
        {
            if (ReferenceEquals(_ballCts, ownedCts))
            {
                _running = false;
                _ballCts = null;
            }
            try { ownedCts.Dispose(); } catch (ObjectDisposedException) { }
            return;
        }

        try
        {
            var ballLabel = vm.JwImportForGrades
                ? "一键读取成绩单"
                : vm.JwImportForExam
                    ? "一键读取考试信息"
                    : JwCaptureService.DefaultLabel;

            await JwCaptureService.RunBallLoopAsync(
                active,
                _pageGate,
                async () =>
                {
                    var d = ActiveWebView;
                    if (d is null) return "教务窗口已关闭";

                    if (vm.JwImportForGrades)
                    {
                        await vm.FetchJwGradesNowAsync().ConfigureAwait(true);
                        return string.IsNullOrWhiteSpace(vm.TimetableStatus) ? "成绩读取已执行" : vm.TimetableStatus;
                    }
                    if (vm.JwImportForExam)
                    {
                        await vm.FetchJwExamsNowAsync().ConfigureAwait(true);
                        return string.IsNullOrWhiteSpace(vm.TimetableStatus) ? "考试读取已执行" : vm.TimetableStatus;
                    }

                    // 若选用了高校适配脚本，悬浮球优先执行拾光桥接适配脚本；否则走通用六大教务自动识别。
                    if (vm.HasActiveSchoolAdapter && !string.IsNullOrWhiteSpace(vm.ActiveSchoolAdapterScript))
                    {
                        var sgResult = await vm.RunActiveSchoolAdapterNowAsync().ConfigureAwait(true);
                        JwCaptureService.Log($"shiguang fetch: success={sgResult.Success} {sgResult.Message}");
                        return sgResult.Message;
                    }

                    var result = await JwCaptureService.FetchAndImportAsync(
                        d,
                        _pageGate,
                        () => vm.CurrentSchedule,
                        (file, merge) => vm.ApplyImportedScheduleAsync(file, merge),
                        vm.CurrentTerm,
                        ct).ConfigureAwait(true);

                    // 结果同时写进面板状态：悬浮球文案只够一句话，回面板还能看到完整说明。
                    vm.SetTimetableStatus(result.Message);
                    JwCaptureService.Log($"fetch: success={result.Success} {result.Message}");
                    return result.Message;
                },
                ct,
                initialLabel: ballLabel,
                onFeedbackClicked: async () =>
                {
                    var d = ActiveWebView;
                    if (d is null) return "教务窗口已关闭";

                    var (url, html) = await JwCaptureService.CaptureDeepPageAsync(d, _pageGate, ct).ConfigureAwait(true);
                    if (string.IsNullOrWhiteSpace(html))
                        html = await JwCaptureService.CapturePageAsync(d, _pageGate, ct).ConfigureAwait(true) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(html))
                        return "读取当前页 HTML 失败，请稍候重试";

                    var categoryIndex = vm.JwImportForGrades ? 2 : vm.JwImportForExam ? 1 : 0;
                    var schoolName = vm.SelectedSchool?.Name;
                    if (string.IsNullOrWhiteSpace(schoolName))
                        schoolName = vm.ActiveSchoolAdapter?.SchoolName;
                    if (string.IsNullOrWhiteSpace(schoolName) && vm.HasActiveSchoolAdapter)
                        schoolName = vm.ActiveSchoolAdapterHeader;
                    var effectiveUrl = string.IsNullOrWhiteSpace(url) ? ResolveTargetUrl(vm) : url;

                    vm.AdaptFeedback.PrepareDirectCapture(schoolName, categoryIndex, effectiveUrl, html, vm.TimetableStatus);
                    var resp = await vm.AdaptFeedback.SubmitAsync(ct: ct).ConfigureAwait(true);
                    if (resp.Ok)
                    {
                        var ticket = string.IsNullOrWhiteSpace(resp.TicketNo) ? "已收到" : resp.TicketNo;
                        vm.ShowToast(resp.AiQueued
                            ? $"适配反馈已提交（{ticket}），AI 正在自动适配…"
                            : $"适配反馈已提交（工单 {ticket}）");
                        vm.SetTimetableStatus(resp.AiQueued
                            ? $"已发送脱敏反馈（工单 {ticket}），DeepSeek 正在自动解析适配…"
                            : $"已一键发送当前页脱敏 HTML 反馈（工单 {ticket}），感谢协助适配！");
                        if (!string.IsNullOrWhiteSpace(resp.TicketNo))
                            StartAiProgressTracking(vm, resp);
                        JwCaptureService.Log($"feedback ball: ok ticket={ticket} aiQueued={resp.AiQueued}");
                        return resp.AiQueued ? $"AI 自动适配中… {ticket}" : $"已发送反馈 ✓ {ticket}";
                    }

                    var errMsg = string.IsNullOrWhiteSpace(resp.Error) ? "提交失败，请稍后重试" : resp.Error;
                    vm.SetTimetableStatus($"一键申请反馈失败：{errMsg}");
                    JwCaptureService.Log($"feedback ball: fail {errMsg}");
                    return $"反馈失败：{errMsg}";
                }).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"ball loop 异常 {ex.GetType().Name}: {ex.Message}");
            vm.SetTimetableStatus($"抓取出错：{ex.Message}");
        }
        finally
        {
            // 仅当本轮 ownedCts 仍是当前激活循环时才复位 _running/_ballCts，防止同步重开后旧任务误关新循环。
            if (ReferenceEquals(_ballCts, ownedCts))
            {
                _running = false;
                _ballCts = null;
            }
            try { ownedCts.Dispose(); } catch (ObjectDisposedException) { /* 已经释放过 */ }
        }
    }

    // ---------------- 面板按钮 ----------------

    private void OnReopenWindowClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        CloseDialog();
        OpenDialog();
    }

    private async void OnManualFetchClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            if (vm.JwImportForGrades) await vm.FetchJwGradesNowAsync();
            else if (vm.JwImportForExam) await vm.FetchJwExamsNowAsync();
            else await vm.FetchJwScheduleNowAsync();
        }
        catch (Exception ex)
        {
            // async void：不能让异常逃逸。
            JwCaptureService.Log($"手动抓取异常: {ex.Message}");
        }
    }

    private static async Task FetchExamInfoAsync(MainViewModel vm)
    {
        try
        {
            await vm.FetchJwExamsNowAsync();
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"自动读取考试信息异常: {ex.Message}");
        }
    }

    private static async Task FetchGradeInfoAsync(MainViewModel vm)
    {
        try
        {
            await vm.FetchJwGradesNowAsync();
        }
        catch (Exception ex)
        {
            JwCaptureService.Log($"自动读取成绩与学分异常: {ex.Message}");
        }
    }

    private static async Task SaveJwSessionAndKeepAliveAsync(JwWebViewHandle webView, MainViewModel vm, Uri? currentUri)
    {
        var url = !string.IsNullOrWhiteSpace(vm.JwActiveTargetUrl) ? vm.JwActiveTargetUrl : vm.JwEffectiveLoginUrl;
        if (!string.IsNullOrWhiteSpace(url)
            && await JwSessionService.SaveAsync(webView, url, currentUri).ConfigureAwait(true))
            vm.OnJwSessionSaved();
    }

    // ---------------- 高校索引与手动网址兜底事件 ----------------

    private async void OnRefreshSchoolIndexClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.RefreshSchoolIndexAsync(); }
        catch (Exception ex) { vm.SetTimetableStatus($"刷新高校索引异常：{ex.Message}"); }
    }

    private void OnCategoryChipClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { Tag: string cat }) return;
        vm.SchoolIndexCategoryFilter = cat;
    }

    private void OnClearSelectedSchoolClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.SelectedSchool = null;
    }

    private async void OnLaunchSchoolAdapterClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: SchoolAdapterEntry adapter }) return;
        try { await vm.LaunchSchoolAdapterAsync(adapter); }
        catch (Exception ex) { vm.SetTimetableStatus($"打开高校适配失败：{ex.Message}"); }
    }

    private async void OnStartManualUrlClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.StartManualUrlJwImportAsync(); }
        catch (Exception ex) { vm.SetTimetableStatus($"打开手动网址失败：{ex.Message}"); }
    }

    private async void OnManualUrlKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter || Vm is not { } vm) return;
        e.Handled = true;
        try { await vm.StartManualUrlJwImportAsync(); }
        catch (Exception ex) { vm.SetTimetableStatus($"打开手动网址失败：{ex.Message}"); }
    }

    private async void OnRunActiveAdapterClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.RunActiveSchoolAdapterNowAsync(); }
        catch (Exception ex) { vm.SetTimetableStatus($"执行高校适配脚本失败：{ex.Message}"); }
    }

    private void OnBackToSchoolIndexClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Vm?.BackToSchoolIndex();

    private void OnToggleAdapterScriptClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.JwAdapterScriptExpanded = !vm.JwAdapterScriptExpanded;
    }

    private async void OnRunAdapterScriptClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.RunJwAdapterScriptAsync(); }
        catch (Exception ex) { vm.SetTimetableStatus($"执行脚本异常：{ex.Message}"); }
    }

    private async void OnLoadAdapterScriptFileClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 JS 课表适配脚本",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("JavaScript 适配脚本")
                    {
                        Patterns = ["*.js", "*.txt"],
                        MimeTypes = ["application/javascript", "text/javascript", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            vm.JwAdapterScriptInput = await reader.ReadToEndAsync();
            vm.JwAdapterScriptExpanded = true;
            vm.SetTimetableStatus($"已载入适配脚本 {file.Name}，确认教务窗口已在课表页后点「在当前教务页运行脚本」。");
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"读取脚本失败：{ex.Message}");
        }
    }

    private async void OnImportWakeUpClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入 WakeUp 课表文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("WakeUp 课表文件")
                    {
                        Patterns = ["*.wakeup_schedule", "*.json", "*.txt"],
                        MimeTypes = ["application/json", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync();
            await vm.ImportWakeUpScheduleAsync(text);
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导入 WakeUp 课表失败：{ex.Message}");
        }
    }

    private async void OnImportIcsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入标准日历 (.ics)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("iCalendar 日历")
                    {
                        Patterns = ["*.ics"],
                        MimeTypes = ["text/calendar", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync();
            await vm.ImportIcsScheduleAsync(text);
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导入 ICS 日历失败：{ex.Message}");
        }
    }

    private async void OnOpenAdaptFeedbackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var categoryIndex = vm.JwImportForGrades ? 2 : vm.JwImportForExam ? 1 : 0;
        var defaultSchool = vm.SelectedSchool?.Name;
        if (string.IsNullOrWhiteSpace(defaultSchool) && vm.HasActiveSchoolAdapter)
            defaultSchool = vm.ActiveSchoolAdapterHeader;
        var fallbackUrl = ResolveTargetUrl(vm);

        vm.AdaptFeedback.Open(defaultSchool, categoryIndex, fallbackUrl, vm.TimetableStatus);

        if (ActiveWebView is not null && _pageGate.HasCompletedNavigation)
        {
            await CaptureDialogIntoFeedbackAsync(vm).ConfigureAwait(true);
        }
        else if (!vm.AdaptFeedback.HasCapturedHtml)
        {
            vm.AdaptFeedback.TryLoadLastCaptureSnapshot();
        }
    }

    private void OnCloseAdaptFeedbackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => Vm?.AdaptFeedback.Close();

    private void OnToggleFeedbackPreviewClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is { } vm)
            vm.AdaptFeedback.PreviewExpanded = !vm.AdaptFeedback.PreviewExpanded;
    }

    private async void OnCaptureForFeedbackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (ActiveWebView is null || !_pageGate.HasCompletedNavigation)
        {
            if (!vm.AdaptFeedback.TryLoadLastCaptureSnapshot())
                vm.AdaptFeedback.StatusMessage = "教务窗口尚未打开或页面未加载完成：请先在教务窗口打开课表/考试/成绩页，或点「从本地导入 .html」。";
            return;
        }
        await CaptureDialogIntoFeedbackAsync(vm).ConfigureAwait(true);
    }

    private async Task CaptureDialogIntoFeedbackAsync(MainViewModel vm)
    {
        if (ActiveWebView is not { } webView) return;
        try
        {
            vm.AdaptFeedback.StatusMessage = "正在抓取当前教务页面与同源框架 HTML…";
            var (url, html) = await JwCaptureService.CaptureDeepPageAsync(webView, _pageGate).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(html))
                html = await JwCaptureService.CapturePageAsync(webView, _pageGate).ConfigureAwait(true) ?? string.Empty;
            vm.AdaptFeedback.ApplyCapturedPage(html, url);
        }
        catch (Exception ex)
        {
            vm.AdaptFeedback.StatusMessage = $"抓取当前教务页失败：{ex.Message}";
        }
    }

    private async void OnLoadLocalHtmlForFeedbackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择保存的教务网页 HTML 文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("HTML 网页文件")
                    {
                        Patterns = ["*.html", "*.htm", "*.txt"],
                        MimeTypes = ["text/html", "text/plain", "*/*"],
                    },
                ],
            }).ConfigureAwait(true);
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync().ConfigureAwait(true);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var html = await reader.ReadToEndAsync().ConfigureAwait(true);
            vm.AdaptFeedback.ApplyCapturedPage(html, vm.AdaptFeedback.PageUrl);
        }
        catch (Exception ex)
        {
            vm.AdaptFeedback.StatusMessage = $"导入 HTML 失败：{ex.Message}";
        }
    }

    private async void OnSubmitAdaptFeedbackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            var resp = await vm.AdaptFeedback.SubmitAsync().ConfigureAwait(true);
            if (resp.Ok)
            {
                vm.ShowToast(resp.AiQueued
                    ? $"适配申请已提交（{resp.TicketNo}），AI 正在自动解析…"
                    : $"适配申请已提交（工单 {resp.TicketNo}）");
                if (!string.IsNullOrWhiteSpace(resp.TicketNo))
                    StartAiProgressTracking(vm, resp);
            }
        }
        catch (Exception ex)
        {
            vm.AdaptFeedback.StatusMessage = $"提交失败：{ex.Message}";
        }
    }

    private void StartAiProgressTracking(MainViewModel vm, AdaptFeedbackResponse resp)
    {
        vm.AdaptFeedback.StartTrackingAiProgress(
            resp.TicketNo,
            resp.AiQueued,
            onPublished: async ver =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    try
                    {
                        await vm.RefreshSchoolIndexAsync();
                        var verLabel = string.IsNullOrWhiteSpace(ver) ? "最新版" : ver;
                        vm.ShowToast($"AI 自动适配完成并已热更新（{verLabel}），可立即重试导入");
                    }
                    catch { }
                });
            });
    }

    private async void OnRefreshAiProgressClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try { await vm.AdaptFeedback.RefreshAiProgressOnceAsync().ConfigureAwait(true); }
        catch { }
    }

    private async void OnApplyPublishedRulesClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.RefreshSchoolIndexAsync().ConfigureAwait(true);
            vm.AdaptFeedback.Close();
            vm.ShowToast("已应用最新 AI 适配规则，请重新尝试导入");
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"刷新适配规则失败：{ex.Message}");
        }
    }

    private void OnDismissAiProgressClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => Vm?.AdaptFeedback.DismissAiProgress();

    private async void OnExportAdaptFeedbackJsonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top || !top.StorageProvider.CanSave)
        {
            vm.AdaptFeedback.StatusMessage = "当前平台不支持保存文件对话框。";
            return;
        }
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出脱敏教务适配样本",
                SuggestedFileName = vm.AdaptFeedback.SuggestedExportFileName,
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON 样本文件") { Patterns = ["*.json"] }],
            }).ConfigureAwait(true);
            if (file is null) return;
            var json = AdaptFeedbackService.SerializeForLocalExport(vm.AdaptFeedback.BuildRequest());
            await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(json).ConfigureAwait(true);
            vm.AdaptFeedback.StatusMessage = $"已导出脱敏样本：{file.Name}";
            vm.ShowToast("已导出脱敏适配样本");
        }
        catch (Exception ex)
        {
            vm.AdaptFeedback.StatusMessage = $"导出失败：{ex.Message}";
        }
    }
}
