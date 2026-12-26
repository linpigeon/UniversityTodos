using Avalonia.Markup.Xaml;

namespace UniversityTodos.Styles;

/// <summary>
/// 桌面小组件专用样式（通过强类型 <c>x:Class</c> 实例化，避免在 <c>PublishTrimmed</c> 裁剪发布下
/// 因动态 <c>StyleInclude(Uri)</c> 被 ILLink 裁掉预编译 XAML 而启动崩溃）。
/// </summary>
public partial class WidgetTheme : Avalonia.Styling.Styles
{
    public WidgetTheme() => AvaloniaXamlLoader.Load(this);
}
