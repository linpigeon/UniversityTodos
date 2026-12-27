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
        // 不依赖 Android Context 的静态委托在构造函数先就位
        App.MobileShellFactory = () => new UniversityTodos.Views.MobileShellView();
        App.MobileThemeHook = UniversityTodos.Views.MobileMaterialTheme.Apply;
    }

    public override void OnCreate()
    {
        base.OnCreate();
        // 必须在 base.OnCreate() 之后初始化：此时 Application.Context 已完成 AttachBaseContext，
        // 避免新装首次启动时 AndroidNotifier 创建通知渠道抛 NRE 被静默吞掉。
        AndroidPlatformHooks.Register();
        ViewModels.MainViewModel.PlatformServices = new AndroidPlatformServices();
        ViewModels.MainViewModel.Notifier = new AndroidNotifier();
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        // TrimMemory 枚举值：RunningModerate=5, RunningLow=10, RunningCritical=15, UiHidden=20, Background=40, Moderate=60, Complete=80。
        // 仅在真正前台危急（RunningCritical）或系统后台明显施压（>= Background）时才激进释放隐藏课表缓存，
        // 避免每次正常退后台（UiHidden=20）误命中 >= RunningLow(10) 而反复重建课表树。
        var foregroundPressure = level is TrimMemory.RunningLow or TrimMemory.RunningCritical;
        if (foregroundPressure || level >= TrimMemory.UiHidden)
        {
            var aggressive = level == TrimMemory.RunningCritical || level >= TrimMemory.Background;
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
