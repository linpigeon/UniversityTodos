using System.Linq;
using Avalonia;
using Material.Styles.Themes;
using Material.Styles.Themes.Base;

namespace UniversityTodos.Views;

/// <summary>
/// Android 端的 Material 主题适配层。
/// <para>
/// 只在平台头（<c>AndroidApp</c>）或离屏审计（<c>AndroidLayoutCheck</c>）里挂到
/// <see cref="App.MobileThemeHook"/> 上；桌面端该钩子保持 null，由桌面头通过
/// <see cref="App.DesktopThemeHook"/> 加载 FluentTheme，两端互不混入多余主题程序集。
/// </para>
/// </summary>
public static class MobileMaterialTheme
{
    public static void Apply(Application app)
    {
        var material = app.Styles.OfType<MaterialTheme>().FirstOrDefault();
        if (material is null)
        {
            material = new MaterialTheme(null!)
            {
                // Inherit：跟随 Application.RequestedThemeVariant（浅色/深色/系统）。
                BaseTheme = BaseThemeMode.Inherit,
            };
            app.Styles.Insert(0, material);
        }

        material.PrimaryColor = Material.Colors.PrimaryColor.Blue;
        material.SecondaryColor = Material.Colors.SecondaryColor.Blue;

        // MobileTheme 只随本钩子加载：桌面端不会拿到卡片边距、底部导航等移动端样式。
        if (!app.Styles.OfType<UniversityTodos.Styles.MobileTheme>().Any())
            app.Styles.Add(new UniversityTodos.Styles.MobileTheme());
    }
}
