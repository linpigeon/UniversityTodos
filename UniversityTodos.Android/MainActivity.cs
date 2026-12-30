using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using AndroidX.Core.View;
using Avalonia.Android;
using Avalonia.Styling;
using UniversityTodos.Android.Widgets;

namespace UniversityTodos.Android;

/// <summary>
/// Android 入口 Activity。
/// <para>
/// 系统返回键**不在这里处理**：用 Avalonia 的
/// <see cref="Avalonia.Controls.TopLevel.BackRequested"/>（见
/// <see cref="UniversityTodos.Views.MobileShellView"/>）。实测这里 override
/// <c>OnBackPressed</c> 拿不到返回键——键被 Avalonia 在更上层消费掉了，
/// 覆盖方法根本不会被调用。
/// </para>
/// <para>
/// 移动外壳已移入共享项目（<c>UniversityTodos.Views.MobileShellView</c>），
/// 这样桌面头的界面遮挡审计（<c>--androidcheck</c>）能编译并渲染同一份外壳。
/// </para>
/// </summary>
[Activity(
    // 启动器上显示的就是这个 Label（Activity 的 label 覆盖 application 的）。
    // 原先保持模板默认值 "HomeworkReminder.Android"，桌面图标下面会原样显示这串。
    Label = "大学事项综合待办",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
[IntentFilter(
    [Intent.ActionSend],
    Categories = [Intent.CategoryDefault],
    DataMimeType = "text/plain",
    Label = "识别为大学待办")]
[IntentFilter(
    [Intent.ActionProcessText],
    Categories = [Intent.CategoryDefault],
    DataMimeType = "text/plain",
    Label = "识别为待办")]
public class MainActivity : AvaloniaMainActivity
{
    private static WeakReference<Activity>? _currentActivity;
    private EventHandler? _themeChangedHandler;

    /// <summary>当前处于前台的 Activity（用于弹出原生 AlertDialog 确认框）。</summary>
    internal static Activity? CurrentActivity =>
        _currentActivity is { } weak
        && weak.TryGetTarget(out var activity)
        && !activity.IsFinishing
        && !activity.IsDestroyed
            ? activity
            : null;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _currentActivity = new WeakReference<Activity>(this);
        ConfigureEdgeToEdge();
        HookAppThemeChanges();
        HandleWidgetLaunchIntent(Intent);

        // Android 13+ 首次运行请求通知权限；已授予时系统不会重复弹框。
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 1001);
        }

#if DEBUG
        // 设备通知链路自检：adb 启动时附带 --ez notification_probe true 才会发送。
        // 仅存在于 Debug 构建，正式包没有这个测试入口。
        if (Intent?.GetBooleanExtra("notification_probe", false) == true)
        {
            var error = global::UniversityTodos.ViewModels.MainViewModel.Notifier.Show(
                new global::UniversityTodos.Services.AppNotification(
                    "大学事项综合待办",
                    "系统通知链路测试",
                    "点击应回到应用"));
            System.Console.WriteLine(error is null ? "NOTIFICATION_PROBE OK" : $"NOTIFICATION_PROBE {error}");
        }
#endif
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        HandleWidgetLaunchIntent(intent);
    }

    private static void HandleWidgetLaunchIntent(Intent? intent)
    {
        if (intent is null) return;

        var action = intent.Action;
        if (string.Equals(action, Intent.ActionSend, StringComparison.Ordinal))
        {
            var shared = intent.GetStringExtra(Intent.ExtraText);
            if (!string.IsNullOrWhiteSpace(shared))
            {
                global::UniversityTodos.ViewModels.MainViewModel.RequestSmartImportText(shared);
                return;
            }
        }
        else if (string.Equals(action, Intent.ActionProcessText, StringComparison.Ordinal))
        {
            var selected = intent.GetCharSequenceExtra(Intent.ExtraProcessText)?.ToString();
            if (!string.IsNullOrWhiteSpace(selected))
            {
                global::UniversityTodos.ViewModels.MainViewModel.RequestSmartImportText(selected);
                return;
            }
        }

        var target = intent.GetStringExtra(AndroidWidgetUpdater.ExtraLaunchTarget);
        if (!string.IsNullOrWhiteSpace(target))
        {
            global::UniversityTodos.ViewModels.MainViewModel.RequestMobileLaunchTarget(target);
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        _currentActivity = new WeakReference<Activity>(this);
        SyncSystemBarAppearance();
        global::UniversityTodos.ViewModels.MainViewModel.NotifyPlatformResumed();
        ScheduleClipboardAutoCheck();
    }

    /// <summary>
    /// Android 10+ 仅在窗口获得焦点后才允许读剪贴板；先通过 <c>PrimaryClipDescription</c> 判断是否为纯文本，
    /// 避免不必要的读取触发系统提示。
    /// </summary>
    private void ScheduleClipboardAutoCheck()
    {
        if (!global::UniversityTodos.Services.AppSettings.Current.SmartParseAutoDetectClipboard)
            return;

        Window?.DecorView?.PostDelayed(() =>
        {
            try
            {
                if (IsFinishing || IsDestroyed || !HasWindowFocus) return;
                if (!global::UniversityTodos.Services.AppSettings.Current.SmartParseAutoDetectClipboard) return;
                if (GetSystemService(ClipboardService) is not ClipboardManager cm) return;
                if (!cm.HasPrimaryClip) return;
                var desc = cm.PrimaryClipDescription;
                if (desc is null || (!desc.HasMimeType(ClipDescription.MimetypeTextPlain) && !desc.HasMimeType(ClipDescription.MimetypeTextHtml)))
                    return;

                var clip = cm.PrimaryClip;
                var item = clip is { ItemCount: > 0 } ? clip.GetItemAt(0) : null;
                var text = item?.CoerceToText(this)?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                    global::UniversityTodos.ViewModels.MainViewModel.NotifyClipboardTextForSmartParse(text);
            }
            catch
            {
                // 剪贴板不可访问时静默忽略
            }
        }, 350);
    }

    protected override void OnStop()
    {
        base.OnStop();
        global::UniversityTodos.ViewModels.MainViewModel.NotifyPlatformBackgrounded();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) SyncSystemBarAppearance();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        SyncSystemBarAppearance();
        Widgets.AndroidWidgetUpdater.RefreshAll(this);
    }

    protected override void OnDestroy()
    {
        UnhookAppThemeChanges();
        if (Window?.DecorView is { } decor)
            ViewCompat.SetOnApplyWindowInsetsListener(decor, null);
        if (_currentActivity is { } weak && weak.TryGetTarget(out var act) && ReferenceEquals(act, this))
            _currentActivity = null;
        base.OnDestroy();
    }

    /// <summary>启用全面屏 Edge-to-Edge：透明状态栏与导航条、延伸至挖孔/刘海区、取消小白条灰底蒙层。</summary>
    private void ConfigureEdgeToEdge()
    {
        var window = Window;
        if (window is null) return;

        WindowCompat.SetDecorFitsSystemWindows(window, false);
        // 显式清除旧版 TranslucentStatus/TranslucentNavigation 标志，防止 Android 10-14 绘制半透明灰条
#pragma warning disable CA1422
        window.ClearFlags(WindowManagerFlags.TranslucentStatus | WindowManagerFlags.TranslucentNavigation);
#pragma warning restore CA1422
        window.AddFlags(WindowManagerFlags.DrawsSystemBarBackgrounds);
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
#pragma warning disable CA1422
            window.SetStatusBarColor(global::Android.Graphics.Color.Transparent);
            window.SetNavigationBarColor(global::Android.Graphics.Color.Transparent);
#pragma warning restore CA1422
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(28) && window.Attributes is { } attrs)
        {
            attrs.LayoutInDisplayCutoutMode = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? LayoutInDisplayCutoutMode.Always
                : LayoutInDisplayCutoutMode.ShortEdges;
            window.Attributes = attrs;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
#pragma warning disable CA1422
                window.StatusBarContrastEnforced = false;
#pragma warning restore CA1422
            }
            window.NavigationBarContrastEnforced = false;
        }

        if (window.DecorView is { } decor)
        {
            ViewCompat.SetOnApplyWindowInsetsListener(decor, new EdgeToEdgeInsetsListener(this));
            ViewCompat.RequestApplyInsets(decor);
        }

        SyncSystemBarAppearance();
    }

    internal void PublishWindowInsets(WindowInsetsCompat insets)
    {
        var density = Resources?.DisplayMetrics?.Density ?? 1f;
        if (density <= 0.1f) density = 1f;

        var barTypes = WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout();
        var bars = insets.GetInsets(barTypes);
        var ime = insets.GetInsets(WindowInsetsCompat.Type.Ime());
        if (bars is null) return;

        var safeDip = new Avalonia.Thickness(
            Math.Max(0, bars.Left) / density,
            Math.Max(0, bars.Top) / density,
            Math.Max(0, bars.Right) / density,
            Math.Max(0, bars.Bottom) / density);
        var imeBottom = ime?.Bottom ?? 0;
        var imeExtraDip = Math.Max(0, (imeBottom - bars.Bottom) / density);

        global::UniversityTodos.Views.MobileShellView.UpdatePlatformSystemInsets(safeDip, imeExtraDip);
    }

    private sealed class EdgeToEdgeInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly WeakReference<MainActivity> _owner;

        public EdgeToEdgeInsetsListener(MainActivity owner) => _owner = new WeakReference<MainActivity>(owner);

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets is not null && _owner.TryGetTarget(out var act))
                act.PublishWindowInsets(insets);
            return v is not null && insets is not null
                ? ViewCompat.OnApplyWindowInsets(v, insets)
                : insets;
        }
    }

    private void HookAppThemeChanges()
    {
        UnhookAppThemeChanges();
        if (Avalonia.Application.Current is not { } app) return;
        _themeChangedHandler = (_, _) => RunOnUiThread(SyncSystemBarAppearance);
        app.ActualThemeVariantChanged += _themeChangedHandler;
    }

    private void UnhookAppThemeChanges()
    {
        if (_themeChangedHandler is null) return;
        if (Avalonia.Application.Current is { } app)
            app.ActualThemeVariantChanged -= _themeChangedHandler;
        _themeChangedHandler = null;
    }

    /// <summary>按当前浅色/深色主题同步状态栏时间图标与底部小白条对比度，避免白底白字或黑底黑字。</summary>
    private void SyncSystemBarAppearance()
    {
        var window = Window;
        if (window?.DecorView is null) return;

#pragma warning disable CA1422
        window.ClearFlags(WindowManagerFlags.TranslucentStatus | WindowManagerFlags.TranslucentNavigation);
#pragma warning restore CA1422

        var isDark = IsEffectiveDarkTheme();
        var controller = WindowCompat.GetInsetsController(window, window.DecorView);
        if (controller is not null)
        {
            controller.AppearanceLightStatusBars = !isDark;
            controller.AppearanceLightNavigationBars = !isDark;
        }
    }

    private bool IsEffectiveDarkTheme()
    {
        if (Avalonia.Application.Current?.ActualThemeVariant is { } variant)
            return variant == ThemeVariant.Dark;
        var uiMode = Resources?.Configuration?.UiMode ?? UiMode.NightUndefined;
        return (uiMode & UiMode.NightMask) == UiMode.NightYes;
    }
}
