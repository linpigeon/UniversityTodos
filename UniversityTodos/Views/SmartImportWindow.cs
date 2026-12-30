using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>桌面端的群消息智能识别弹窗；表单主体由 <see cref="SmartImportForm"/> 与移动端共享。</summary>
internal static class SmartImportWindow
{
    public static async Task<IReadOnlyList<MainViewModel.SmartImportEntry>?> ShowAsync(
        Window owner,
        MainViewModel vm,
        string? initialText = null)
    {
        var form = new SmartImportForm(vm, mobile: false, initialText: initialText);
        var window = new Window
        {
            Title = "群消息智能识别",
            Width = 580,
            Height = 660,
            MinWidth = 480,
            MinHeight = 460,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Res("TodoDialogBackground", "#FFFFFF"),
            Icon = MessageBox.LoadIcon(),
            Content = form.View,
        };
        form.Completed += (_, _) => window.Close();

        await window.ShowDialog(owner);
        return form.Result;
    }

    private static IBrush Res(string key, string fallback)
    {
        var app = Application.Current;
        if (app?.TryGetResource(key, app.ActualThemeVariant, out var v) == true && v is IBrush b)
            return b;
        return SolidColorBrush.Parse(fallback);
    }
}
