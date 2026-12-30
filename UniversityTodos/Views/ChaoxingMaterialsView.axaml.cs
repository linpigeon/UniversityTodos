using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

public partial class ChaoxingMaterialsView : UserControl
{
    public static readonly StyledProperty<bool> CompactModeProperty =
        AvaloniaProperty.Register<ChaoxingMaterialsView, bool>(nameof(CompactMode));

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    public static readonly StyledProperty<bool> EmbeddedModeProperty =
        AvaloniaProperty.Register<ChaoxingMaterialsView, bool>(nameof(EmbeddedMode));

    public bool EmbeddedMode
    {
        get => GetValue(EmbeddedModeProperty);
        set => SetValue(EmbeddedModeProperty, value);
    }

    public ChaoxingMaterialsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        AttachedToVisualTree += (_, _) => ApplyResponsiveLayout();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty || change.Property == EmbeddedModeProperty)
            ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        var compact = CompactMode || (Bounds.Width > 0 && Bounds.Width < 640);
        if (compact)
        {
            MainBodyGrid.Margin = new Thickness(14, 2, 14, 12);
            CourseComboBox.MinWidth = 140;
            CourseComboBox.MaxWidth = 280;
            SearchBox.MinWidth = 130;
            SearchBox.MaxWidth = 220;
        }
        else
        {
            MainBodyGrid.Margin = EmbeddedMode ? new Thickness(22, 2, 22, 16) : new Thickness(24, 6, 24, 20);
            CourseComboBox.MinWidth = 200;
            CourseComboBox.MaxWidth = 360;
            SearchBox.MinWidth = 170;
            SearchBox.MaxWidth = 260;
        }
    }

    private void OnGoLoginClick(object? sender, RoutedEventArgs e) => Vm?.OpenAccountSettings();

    private void OnRefreshCoursesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        _ = vm.ChaoxingMaterials.LoadCoursesAsync(forceRefresh: true);
    }

    private void OnRefreshFolderClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        _ = vm.ChaoxingMaterials.RefreshCurrentFolderAsync();
    }

    private void OnOpenCurrentWebClick(object? sender, RoutedEventArgs e) =>
        Vm?.OpenChaoxingMaterialInWeb();

    private void OnNavigateUpClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        _ = vm.ChaoxingMaterials.NavigateUpAsync();
    }

    private void OnBreadcrumbClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is Control { DataContext: ChaoxingMaterialBreadcrumb crumb })
            _ = vm.ChaoxingMaterials.NavigateToBreadcrumbAsync(crumb);
    }

    private void OnCancelDownloadClick(object? sender, RoutedEventArgs e) =>
        Vm?.ChaoxingMaterials.CancelDownload();

    private void OnMaterialRowTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is not Control { DataContext: ChaoxingMaterialOption option }) return;
        // 若点击落在行内按钮上，由按钮 Click 事件处理，避免双触发。
        if (e.Source is Visual v && FindAncestorButton(v) is not null) return;

        if (option.IsFolder)
            _ = vm.ChaoxingMaterials.EnterFolderAsync(option);
        else
            _ = vm.DownloadAndOpenChaoxingMaterialAsync(option);
    }

    private void OnMaterialPrimaryActionClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not { } vm) return;
        if (sender is not Control { DataContext: ChaoxingMaterialOption option }) return;

        if (option.IsFolder)
            _ = vm.ChaoxingMaterials.EnterFolderAsync(option);
        else
            _ = vm.DownloadAndOpenChaoxingMaterialAsync(option);
    }

    private async void OnMaterialSaveAsClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not { } vm) return;
        if (sender is not Control { DataContext: ChaoxingMaterialOption option }) return;

        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { CanSave: true } provider)
        {
            // 移动端或不提供保存框的平台自动退回「下载并打开」
            await vm.DownloadAndOpenChaoxingMaterialAsync(option);
            return;
        }

        await vm.SaveChaoxingMaterialToStreamAsync(option, async suggestedFileName =>
        {
            var ext = Path.GetExtension(suggestedFileName).TrimStart('.');
            var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存学习通课程资料",
                SuggestedFileName = suggestedFileName,
                DefaultExtension = string.IsNullOrEmpty(ext) ? null : ext,
            });
            if (file is null) return null;
            return await file.OpenWriteAsync();
        });
    }

    private static Button? FindAncestorButton(Visual source)
    {
        Visual? cur = source;
        while (cur is not null)
        {
            if (cur is Button b) return b;
            cur = cur.GetVisualParent();
        }
        return null;
    }
}
