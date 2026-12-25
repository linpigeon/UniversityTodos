using System;
using Android.App;
using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Media;

namespace UniversityTodos.Android;

/// <summary>
/// Avalonia 12 的 Android 应用入口：App 的初始化从 MainActivity 挪到了这里
/// （AvaloniaMainActivity 不再有泛型参数，CustomizeAppBuilder 也移到了这个类上）。
/// </summary>
[Application]
public class AndroidApp : AvaloniaAndroidApplication<App>
{
    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
        AndroidPlatformHooks.Register();
        // 注入移动端外壳（抽屉式布局）：MainView 用它替换共享项目里的桌面三栏外壳。
        // 外壳本身在共享项目里（UniversityTodos.Views.MobileShellView），
        // 平台的差异通过 IPlatformServices 注入，见 PrepareExamWebSession。
        App.MobileShellFactory = () => new UniversityTodos.Views.MobileShellView();
        // Material 主题：只在 Android 头挂上，桌面端该钩子保持 null（仍用 Fluent）。
        App.MobileThemeHook = UniversityTodos.Views.MobileMaterialTheme.Apply;
        // 平台服务：浏览器、雨课堂 App 跳转与 APK 系统安装器。
        ViewModels.MainViewModel.PlatformServices = new AndroidPlatformServices();
        // 系统通知：Android 原生通知通道；权限由 MainActivity 在 Android 13+ 请求。
        ViewModels.MainViewModel.Notifier = new AndroidNotifier();
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        // 退后台或系统内存吃紧时，释放隐藏的子页面缓存并温和归还 Mono 闲置堆内存
        if (level >= TrimMemory.UiHidden)
        {
            var aggressive = level >= TrimMemory.RunningLow || level >= TrimMemory.Moderate;
            UniversityTodos.Views.MobileShellView.NotifyPlatformTrimMemory(aggressive);
            if (aggressive || level == TrimMemory.UiHidden)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }
        }
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            // 56 MB Skia GPU 资源缓存：兼顾中文列表字形图集命中率与移动端显存占用
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = 56 * 1024 * 1024,
            })
            // 仅在 Android 端嵌入子集化后的 Noto Sans CJK SC Regular（3.39 MB，覆盖完整 GB2312 + 项目全部字符），
            // 通过 FontManager fallback 承担 CJK 字形；不修改任何控件的 FontFamily。
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = new FontFamily(
                            "avares://UniversityTodos.Android/Assets/Fonts/NotoSansCJKsc-Regular.otf#Noto Sans CJK SC"),
                        UnicodeRange = UnicodeRange.Parse(
                            "U+3000-303F,U+3400-4DBF,U+4E00-9FFF,U+F900-FAFF,U+FF00-FFEF"),
                    },
                ],
            });
    }
}
