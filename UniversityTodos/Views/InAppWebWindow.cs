using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 桌面端应用内浏览器窗口：复用本应用的 WebView2 会话打开雨课堂 / 学习通 / 批改网页面。
/// <para>
/// 打开前自动将当前三源会话 Cookie 同步写入 WebView2（兼容扫码、静默账密直登与粘贴 Cookie）；
/// 浏览完成后反向读取刷新过的 Cookie 回写到本地加密会话，形成「免重复登录 + 自动续期保活」闭环。
/// </para>
/// </summary>
public sealed class InAppWebWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly NativeWebView _webView;
    private readonly Button _backButton;
    private readonly Button _forwardButton;
    private readonly TextBlock _titleText;
    private readonly TextBlock _urlText;
    private readonly TextBlock _statusText;

    private bool _adapterReady;
    private string? _pendingUrl;
    private string _currentUrl = string.Empty;

    public InAppWebWindow(MainViewModel vm)
    {
        _vm = vm;
        Title = "应用内浏览";
        Width = 1180;
        Height = 780;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = MessageBox.LoadIcon();
        Background = Res("TodoDialogBackground", "#FAF9F8");
        _webView = new NativeWebView();

        _backButton = MakeNavButton("\uF060", "后退");
        _backButton.Click += (_, _) =>
        {
            if (_adapterReady && _webView.CanGoBack) _webView.GoBack();
        };

        _forwardButton = MakeNavButton("\uF061", "前进");
        _forwardButton.Click += (_, _) =>
        {
            if (_adapterReady && _webView.CanGoForward) _webView.GoForward();
        };

        var refreshButton = MakeNavButton("\uF021", "刷新");
        refreshButton.Click += (_, _) =>
        {
            if (_adapterReady) _webView.Refresh();
        };

        var duplicateButton = MakeNavButton("\uF24D", "在新窗口中多开当前页面");
        duplicateButton.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_currentUrl))
                _vm.RequestInAppWeb(_currentUrl, _titleText?.Text);
        };

        var openExternalButton = new Button
        {
            Content = "在浏览器打开",
            Padding = new Thickness(10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        openExternalButton.Classes.Add("outline");
        openExternalButton.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_currentUrl))
                MainViewModel.PlatformServices?.OpenUrl(_currentUrl);
        };

        _titleText = new TextBlock
        {
            Text = "正在打开…",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res("TodoTextPrimary", "#201F1E"),
        };
        _urlText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res("TodoTextTertiary", "#605E5C"),
        };
        _statusText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Foreground = Res("TodoTextSecondary", "#605E5C"),
        };

        var navButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        navButtons.Children.Add(_backButton);
        navButtons.Children.Add(_forwardButton);
        navButtons.Children.Add(refreshButton);

        var titleStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0),
            Spacing = 1,
        };
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_urlText);

        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightStack.Children.Add(_statusText);
        rightStack.Children.Add(duplicateButton);
        rightStack.Children.Add(openExternalButton);

        var toolbarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(10, 6, 10, 6),
        };
        Grid.SetColumn(navButtons, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(rightStack, 2);
        toolbarGrid.Children.Add(navButtons);
        toolbarGrid.Children.Add(titleStack);
        toolbarGrid.Children.Add(rightStack);

        var toolbarBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Res("TodoBorderSubtle", "#E1DFDD"),
            Background = Res("TodoDialogBackground", "#FAF9F8"),
            Child = toolbarGrid,
        };

        _webView.AdapterCreated += (_, _) =>
        {
            _adapterReady = true;
            if (_pendingUrl is { } url)
            {
                _pendingUrl = null;
                _ = NavigateWithSessionAsync(url);
            }
        };
        _webView.AdapterDestroyed += (_, _) => _adapterReady = false;
        _webView.NavigationStarted += (_, e) =>
        {
            _statusText.Text = "加载中…";
            if (e.Request is { } req) UpdateUrlDisplay(req.AbsoluteUri);
        };
        _webView.NavigationCompleted += (_, e) =>
        {
            _statusText.Text = e.IsSuccess ? string.Empty : "加载未完成";
            if (e.Request is { } req) UpdateUrlDisplay(req.AbsoluteUri);
            UpdateNavButtons();
            if (e.IsSuccess && !string.IsNullOrWhiteSpace(_currentUrl))
                _ = _vm.CaptureSessionFromWebViewAsync(_webView, _currentUrl);
        };
        _webView.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.Request is { } req && PlatformUrlValidator.TryGetSafeWebUri(req.AbsoluteUri, out var safe))
            {
                // 同源或受支持的学习/校内平台新开链接直接多开新的应用内窗口，保持会话互通。
                var sameHost = Uri.TryCreate(_currentUrl, UriKind.Absolute, out var cur)
                               && string.Equals(cur.Host, safe.Host, StringComparison.OrdinalIgnoreCase);
                if (sameHost || InAppWebSessionBridge.IsSupportedPlatformUrl(safe.AbsoluteUri, _vm.JwEffectiveLoginUrl))
                    _vm.RequestInAppWeb(safe.AbsoluteUri, _titleText.Text);
                else
                    MainViewModel.PlatformServices?.OpenUrl(safe.AbsoluteUri);
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
        };
        Grid.SetRow(toolbarBorder, 0);
        Grid.SetRow(_webView, 1);
        root.Children.Add(toolbarBorder);
        root.Children.Add(_webView);

        Content = root;
        UpdateNavButtons();

        Closing += (_, _) =>
        {
            if (_adapterReady && !string.IsNullOrWhiteSpace(_currentUrl))
                _ = _vm.CaptureSessionFromWebViewAsync(_webView, _currentUrl);
        };
    }

    /// <summary>打开指定平台 URL（若窗口已开着则直接切换并前置）。</summary>
    public void Open(string url, string? pageTitle = null)
    {
        if (!PlatformUrlValidator.TryGetSafeWebUri(url, out var safe)) return;

        var title = string.IsNullOrWhiteSpace(pageTitle) ? "应用内浏览" : pageTitle;
        Title = $"{title} - 大学事项综合待办";
        _titleText.Text = title;
        UpdateUrlDisplay(safe.AbsoluteUri);

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        if (!_adapterReady)
        {
            _pendingUrl = safe.AbsoluteUri;
            _statusText.Text = "正在初始化浏览组件…";
            return;
        }

        _ = NavigateWithSessionAsync(safe.AbsoluteUri);
    }

    private async Task NavigateWithSessionAsync(string url)
    {
        try
        {
            _statusText.Text = "正在同步登录态…";
            await _vm.SyncSessionCookiesToWebViewAsync(_webView, url).ConfigureAwait(true);
            _statusText.Text = "加载中…";
            _webView.Navigate(new Uri(url));
        }
        catch (Exception)
        {
            _statusText.Text = "无法加载页面，可点击右侧在浏览器打开";
        }
    }

    private void UpdateUrlDisplay(string url)
    {
        _currentUrl = url;
        _urlText.Text = url;
    }

    private void UpdateNavButtons()
    {
        _backButton.IsEnabled = _adapterReady && _webView.CanGoBack;
        _forwardButton.IsEnabled = _adapterReady && _webView.CanGoForward;
    }

    private static Button MakeNavButton(string iconGlyph, string tooltip)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = iconGlyph,
                FontSize = 13,
                Classes = { "icon" },
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            },
            Width = 30,
            Height = 28,
            Padding = new Thickness(0),
        };
        btn.Classes.Add("tool");
        ToolTip.SetTip(btn, tooltip);
        return btn;
    }

    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var v) == true && v is IBrush b)
            return b;
        return SolidColorBrush.Parse(fallback);
    }
}
