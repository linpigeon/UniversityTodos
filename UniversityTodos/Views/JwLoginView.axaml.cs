using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 教务系统登录 WebView（账号设置页专用）：
/// 1) 优先恢复已有加密教务 Cookie，若会话仍有效则直接确认登录并保活；
/// 2) 若保存了加密教务凭据，在进入登录页/统一身份认证页后自动填充学号与密码；
///    无验证码/滑块且开启凭据直登时自动提交，检测到验证码/滑块时仅填好账密等待用户完成验证；
/// 3) 登录成功进入教务系统后自动加密保存会话并启动 10 分钟心跳保活。
/// </summary>
public partial class JwLoginView : UserControl
{
    private readonly PageReadyGate _pageGate = new();
    private bool _adapterReady;
    private bool _navigationStarted;
    private bool _completed;
    private bool _disposed;
    private string? _lastAutoFillUrl;

    public JwLoginView()
    {
        InitializeComponent();

        JwWebView.AdapterCreated += (_, _) =>
        {
            if (_disposed) return;
            _adapterReady = true;
            _pageGate.MarkAdapterCreated();
            JwWebView.IsVisible = true;
            WebViewPlaceholder.IsVisible = false;
            TryNavigateInitial();
        };
        JwWebView.AdapterDestroyed += (_, _) =>
        {
            _adapterReady = false;
            JwWebView.IsVisible = false;
            WebViewPlaceholder.IsVisible = true;
            _pageGate.Reset();
        };
        JwWebView.NavigationStarted += (_, _) =>
        {
            if (_disposed) return;
            _pageGate.MarkNavigating();
        };
        JwWebView.NavigationCompleted += (_, e) =>
        {
            if (_disposed || _completed) return;
            _pageGate.MarkReady();
            _ = HandleNavigationCompletedAsync(e.Request, e.IsSuccess);
        };
        JwWebView.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (_disposed || e.Request is null) return;
            try { JwWebView.Navigate(e.Request); } catch { }
        };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _disposed = false;
        TryNavigateInitial();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _disposed = true;
    }

    private void TryNavigateInitial()
    {
        if (!_adapterReady || _navigationStarted || _disposed) return;
        if (Vm is not { } vm) return;

        var targetUrl = vm.JwEffectiveLoginUrl;
        if (!PlatformUrlValidator.TryGetSafeWebUri(targetUrl, out var uri))
        {
            vm.JwLoginStatusMessage = "教务网址无效，请先在账号页填写正确的教务登录页网址。";
            return;
        }

        _navigationStarted = true;
        _ = RestoreAndNavigateAsync(vm, uri);
    }

    private async Task RestoreAndNavigateAsync(MainViewModel vm, Uri targetUri)
    {
        try
        {
            vm.JwLoginStatusMessage = "正在加载教务登录页…";
            await JwSessionService.RestoreAsync(JwWebView, targetUri.AbsoluteUri).ConfigureAwait(true);
            if (_disposed) return;
            JwWebView.Navigate(targetUri);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                vm.JwLoginStatusMessage = $"打开教务页失败：{ex.Message}";
        }
    }

    private async Task HandleNavigationCompletedAsync(Uri? currentUri, bool isSuccess)
    {
        if (_disposed || _completed || Vm is not { } vm) return;
        if (!isSuccess || currentUri is null)
        {
            vm.JwLoginStatusMessage = "页面加载失败，请检查网络或确认教务网址是否正确。";
            return;
        }

        // 等 SPA/Vue 登录页短暂挂载 DOM
        await Task.Delay(350).ConfigureAwait(true);
        if (_disposed || _completed) return;

        var probe = (await JwCaptureService.TryEvalAsync(
            JwWebView, JwCaptureService.BuildJwAuthenticatedProbeScript()).ConfigureAwait(true))
            ?.Trim().Trim('"');

        if (_disposed || _completed) return;

        var isLoginUrl = JwSessionService.IsLoginPageUrl(currentUri);
        var isTargetHost = PlatformUrlValidator.TryGetSafeWebUri(vm.JwEffectiveLoginUrl, out var targetUri)
                           && string.Equals(currentUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase);

        if (!isLoginUrl && isTargetHost && probe == "authed")
        {
            await FinishLoginAsync(vm, currentUri).ConfigureAwait(true);
            return;
        }

        if ((isLoginUrl || probe == "login") && vm.JwCredential.HasCredential)
        {
            var urlKey = currentUri.GetLeftPart(UriPartial.Path);
            if (!string.Equals(_lastAutoFillUrl, urlKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastAutoFillUrl = urlKey;
                await RunCredentialFillAsync(vm, allowAutoSubmit: vm.JwAutoSubmitCredentials).ConfigureAwait(true);
            }
            return;
        }

        if (isLoginUrl || probe == "login")
            vm.JwLoginStatusMessage = "请在下方页面完成登录，成功后将自动保存会话。";
    }

    private async Task RunCredentialFillAsync(MainViewModel vm, bool allowAutoSubmit)
    {
        if (_disposed || _completed || !vm.JwCredential.HasCredential) return;
        var result = (await JwCaptureService.TryEvalAsync(
            JwWebView,
            JwCaptureService.BuildJwCredentialLoginScript(
                vm.JwCredential.AccountInput,
                vm.JwCredential.PasswordInput,
                allowAutoSubmit)).ConfigureAwait(true))
            ?.Trim().Trim('"');

        if (_disposed || _completed) return;
        vm.JwLoginStatusMessage = result switch
        {
            "submitted" => "已用保存的凭据自动提交登录，等待教务页跳转…",
            "captcha" => "已自动填充学号与密码，检测到验证码/滑块，请在下方完成后点击登录。",
            "filled" => "已自动填充学号与密码，请核对后点击登录。",
            _ => "未识别到标准账密输入框，请在下方页面手动登录。",
        };
    }

    private async Task FinishLoginAsync(MainViewModel vm, Uri? currentUri)
    {
        if (_completed || _disposed) return;
        _completed = true;
        var saved = await JwSessionService.SaveAsync(JwWebView, vm.JwEffectiveLoginUrl, currentUri?.AbsoluteUri)
            .ConfigureAwait(true);
        await vm.CompleteJwLoginAsync(currentUri, saved).ConfigureAwait(true);
    }

    private void OnFillCredentialsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            _ = RunCredentialFillAsync(vm, allowAutoSubmit: false);
    }

    private void OnConfirmLoggedInClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            _ = FinishLoginAsync(vm, null);
    }
}
