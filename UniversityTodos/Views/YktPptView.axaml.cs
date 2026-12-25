using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using UniversityTodos.Services;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

public partial class YktPptView : UserControl
{
    public static readonly StyledProperty<bool> CompactModeProperty =
        AvaloniaProperty.Register<YktPptView, bool>(nameof(CompactMode));

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    public static readonly StyledProperty<bool> EmbeddedModeProperty =
        AvaloniaProperty.Register<YktPptView, bool>(nameof(EmbeddedMode));

    /// <summary>嵌入到「雨课堂 → 课堂课件」小项时隐藏自身顶标题并收紧上边距。</summary>
    public bool EmbeddedMode
    {
        get => GetValue(EmbeddedModeProperty);
        set => SetValue(EmbeddedModeProperty, value);
    }

    private bool _stackedLayout;

    public YktPptView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        AttachedToVisualTree += (_, _) =>
        {
            ApplyResponsiveLayout();
            UpdateFolderExportVisibility();
        };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty || change.Property == EmbeddedModeProperty)
            ApplyResponsiveLayout(force: true);
    }

    private void UpdateFolderExportVisibility()
    {
        var top = TopLevel.GetTopLevel(this);
        var canPick = top?.StorageProvider?.CanPickFolder == true;
        ExportImagesButton.IsVisible = canPick;
        BatchSeparatePptxButton.IsVisible = canPick;
        BatchSeparatePdfButton.IsVisible = canPick;
    }

    private void ApplyResponsiveLayout(bool force = false)
    {
        var width = Bounds.Width;
        var stacked = CompactMode || (width > 0 && width < 760);
        if (!force && stacked == _stackedLayout && width > 0) return;
        _stackedLayout = stacked;

        if (stacked)
        {
            HeaderGrid.Margin = new Thickness(14, 12, 14, 8);
            MainBodyGrid.Margin = EmbeddedMode ? new Thickness(14, 2, 14, 10) : new Thickness(14, 2, 14, 14);
            CourseComboBox.MinWidth = 140;
            CourseComboBox.MaxWidth = 280;
            LessonSearchBox.MinWidth = 130;
            LessonSearchBox.MaxWidth = 220;

            SplitGrid.ColumnDefinitions = new ColumnDefinitions("*");
            SplitGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetColumn(LessonListCard, 0);
            Grid.SetRow(LessonListCard, 0);
            Grid.SetColumn(PreviewCard, 0);
            Grid.SetRow(PreviewCard, 1);

            LessonListHost.MaxHeight = 230;
            PreviewInnerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            AdaptiveOuterScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else
        {
            HeaderGrid.Margin = new Thickness(24, 18, 24, 10);
            MainBodyGrid.Margin = EmbeddedMode ? new Thickness(22, 2, 22, 16) : new Thickness(24, 4, 24, 20);
            CourseComboBox.MinWidth = 200;
            CourseComboBox.MaxWidth = 360;
            LessonSearchBox.MinWidth = 170;
            LessonSearchBox.MaxWidth = 260;

            SplitGrid.ColumnDefinitions = new ColumnDefinitions("310,*");
            SplitGrid.RowDefinitions = new RowDefinitions("*");
            Grid.SetColumn(LessonListCard, 0);
            Grid.SetRow(LessonListCard, 0);
            Grid.SetColumn(PreviewCard, 1);
            Grid.SetRow(PreviewCard, 0);

            LessonListHost.MaxHeight = double.PositiveInfinity;
            PreviewInnerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            AdaptiveOuterScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }
    }

    private void OnGoLoginClick(object? sender, RoutedEventArgs e) => Vm?.OpenAccountSettings();

    private async void OnRefreshCoursesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.RefreshYktPptCoursesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"刷新课程失败：{ex.Message}";
        }
    }

    private async void OnIncludeArchivedClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.RefreshYktPptCoursesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"切换归档课程失败：{ex.Message}";
        }
    }

    private async void OnLessonItemTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<CheckBox>() is not null)
            return;
        if (Vm is not { } vm) return;
        if (sender is not Border { DataContext: YktPptLessonOption option }) return;
        try
        {
            await vm.YktPpt.SelectLessonAsync(option).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"加载课堂 PPT 失败：{ex.Message}";
        }
    }

    private void OnLessonCheckClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not { } vm) return;
        if (sender is not CheckBox { DataContext: YktPptLessonOption option } cb) return;
        vm.YktPpt.SetLessonChecked(option, cb.IsChecked == true);
    }

    private void OnToggleSelectAllClick(object? sender, RoutedEventArgs e)
        => Vm?.YktPpt.ToggleCheckAllVisibleLessons();

    private void OnClearCheckedClick(object? sender, RoutedEventArgs e)
        => Vm?.YktPpt.ClearCheckedLessons();

    private async void OnPresentationClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is not Button { DataContext: YktPptPresentationOption option }) return;
        try
        {
            await vm.YktPpt.SelectPresentationAsync(option).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"切换 PPT 失败：{ex.Message}";
        }
    }

    private async void OnPrevSlideClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.YktPpt.PrevSlideAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.SlideErrorText = ex.Message;
        }
    }

    private async void OnNextSlideClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        try
        {
            await vm.YktPpt.NextSlideAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.SlideErrorText = ex.Message;
        }
    }

    private async void OnSlideChipClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (sender is not Button { DataContext: YktPptSlideChip chip }) return;
        try
        {
            await vm.YktPpt.GoToSlidePageAsync(chip.PageNumber).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            vm.YktPpt.SlideErrorText = ex.Message;
        }
    }

    private async void OnExportPptxClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp || !sp.CanSave)
        {
            vm.YktPpt.StatusMessage = "当前平台不支持文件保存对话框。";
            return;
        }

        try
        {
            var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出历史课堂课件为 PPTX",
                SuggestedFileName = vm.YktPpt.SuggestedFileNameBase + ".pptx",
                DefaultExtension = "pptx",
                FileTypeChoices =
                [
                    new FilePickerFileType("PowerPoint 演示文稿") { Patterns = ["*.pptx"] },
                ],
            }).ConfigureAwait(true);
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
            var result = await vm.YktPpt.ExportCurrentPptxAsync(stream, ConvertNonStandardToPng).ConfigureAwait(true);
            if (result.Success)
                vm.ShowToast($"已导出 PPTX（{result.PageCount} 页）");
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"导出 PPTX 失败：{ex.Message}";
        }
    }

    private async void OnBatchMergePptxClick(object? sender, RoutedEventArgs e)
        => await RunBatchMergeAsync(asPptx: true).ConfigureAwait(true);

    private async void OnBatchMergePdfClick(object? sender, RoutedEventArgs e)
        => await RunBatchMergeAsync(asPptx: false).ConfigureAwait(true);

    private async System.Threading.Tasks.Task RunBatchMergeAsync(bool asPptx)
    {
        if (Vm is not { } vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp || !sp.CanSave)
        {
            vm.YktPpt.StatusMessage = "当前平台不支持文件保存对话框。";
            return;
        }

        var format = asPptx ? "PPTX" : "PDF";
        var ext = asPptx ? "pptx" : "pdf";
        var fileType = asPptx
            ? new FilePickerFileType("PowerPoint 演示文稿") { Patterns = ["*.pptx"] }
            : new FilePickerFileType("PDF 文档") { Patterns = ["*.pdf"] };

        try
        {
            var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"将已勾选课堂合并为 {format}",
                SuggestedFileName = $"{vm.YktPpt.SuggestedBatchFileNameBase}.{ext}",
                DefaultExtension = ext,
                FileTypeChoices = [fileType],
            }).ConfigureAwait(true);
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
            var result = asPptx
                ? await vm.YktPpt.ExportBatchMergedPptxAsync(stream, ConvertNonStandardToPng).ConfigureAwait(true)
                : await vm.YktPpt.ExportBatchMergedPdfAsync(stream, DecodeNonJpegToRgb24).ConfigureAwait(true);
            if (result.Success)
                vm.ShowToast($"已合并 {result.LessonCount} 课为 {format}（{result.PageCount} 页）");
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"批量合并 {format} 失败：{ex.Message}";
        }
    }

    private async void OnBatchSeparatePptxClick(object? sender, RoutedEventArgs e)
        => await RunBatchSeparateAsync(asPptx: true).ConfigureAwait(true);

    private async void OnBatchSeparatePdfClick(object? sender, RoutedEventArgs e)
        => await RunBatchSeparateAsync(asPptx: false).ConfigureAwait(true);

    private async System.Threading.Tasks.Task RunBatchSeparateAsync(bool asPptx)
    {
        if (Vm is not { } vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp || !sp.CanPickFolder)
        {
            vm.YktPpt.StatusMessage = "当前平台不支持目录选择，请改用「合并为 PPTX / PDF」。";
            return;
        }

        var format = asPptx ? "PPTX" : "PDF";
        try
        {
            var folders = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"选择逐课批量导出 {format} 的保存文件夹",
                AllowMultiple = false,
            }).ConfigureAwait(true);
            var folderPath = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(folderPath)) return;

            var result = await vm.YktPpt.ExportBatchSeparateFilesAsync(
                folderPath,
                asPptx,
                DecodeNonJpegToRgb24,
                ConvertNonStandardToPng).ConfigureAwait(true);
            if (result.Success)
                vm.ShowToast($"已批量导出 {result.FileCount} 份 {format}（共 {result.TotalPages} 页）");
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"逐课批量导出 {format} 失败：{ex.Message}";
        }
    }

    private async void OnExportPdfClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp || !sp.CanSave)
        {
            vm.YktPpt.StatusMessage = "当前平台不支持文件保存对话框。";
            return;
        }

        try
        {
            var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出历史课堂 PPT 为 PDF",
                SuggestedFileName = vm.YktPpt.SuggestedFileNameBase + ".pdf",
                DefaultExtension = "pdf",
                FileTypeChoices =
                [
                    new FilePickerFileType("PDF 文档") { Patterns = ["*.pdf"] },
                ],
            }).ConfigureAwait(true);
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
            var result = await vm.YktPpt.ExportCurrentPdfAsync(stream, DecodeNonJpegToRgb24).ConfigureAwait(true);
            if (result.Success)
                vm.ShowToast($"已导出 PDF（{result.PageCount} 页）");
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"导出 PDF 失败：{ex.Message}";
        }
    }

    private async void OnExportImagesClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } sp || !sp.CanPickFolder)
        {
            vm.YktPpt.StatusMessage = "当前平台不支持目录选择，请改用「导出为 PDF…」。";
            return;
        }

        try
        {
            var folders = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择幻灯片图片保存文件夹",
                AllowMultiple = false,
            }).ConfigureAwait(true);
            var folderPath = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(folderPath)) return;

            var result = await vm.YktPpt.ExportCurrentImagesAsync(folderPath).ConfigureAwait(true);
            if (result.Success)
                vm.ShowToast($"已批量保存 {result.PageCount} 张幻灯片");
        }
        catch (Exception ex)
        {
            vm.YktPpt.StatusMessage = $"批量存图失败：{ex.Message}";
        }
    }

    private void OnCancelExportClick(object? sender, RoutedEventArgs e) => Vm?.YktPpt.CancelExport();

    private void OnOpenInWebClick(object? sender, RoutedEventArgs e) => Vm?.OpenCurrentYktLessonInWeb();

    /// <summary>非 JPEG/PNG 图片（如 WebP）转为标准 PNG，供 <see cref="SimplePptxBuilder"/> 无损嵌入。</summary>
    private static byte[]? ConvertNonStandardToPng(byte[] bytes)
    {
        try
        {
            using var src = new MemoryStream(bytes, writable: false);
            using var bmp = new Bitmap(src);
            using var dst = new MemoryStream();
            bmp.Save(dst, PngBitmapEncoderOptions.Default);
            return dst.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 非 JPEG 图片（PNG/WebP 等）回退解码器：借助 Avalonia WriteableBitmap 解码为白底 RGB24 字节数组，
    /// 供 <see cref="SimplePdfBuilder"/> 以 FlateDecode 写入 PDF。
    /// </summary>
    private static RawRgbImage? DecodeNonJpegToRgb24(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var wb = WriteableBitmap.Decode(ms);
            using var fb = wb.Lock();

            var width = fb.Size.Width;
            var height = fb.Size.Height;
            if (width <= 0 || height <= 0) return null;

            var isBgra = fb.Format == PixelFormats.Bgra8888;
            var isRgba = fb.Format == PixelFormats.Rgba8888;
            if (!isBgra && !isRgba) return null;

            var rgb = new byte[width * height * 3];
            var rowBuffer = new byte[fb.RowBytes];
            var dst = 0;

            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(fb.Address, y * fb.RowBytes), rowBuffer, 0, rowBuffer.Length);
                for (var x = 0; x < width; x++)
                {
                    var src = x * 4;
                    byte r, g, b, a;
                    if (isBgra)
                    {
                        b = rowBuffer[src];
                        g = rowBuffer[src + 1];
                        r = rowBuffer[src + 2];
                        a = rowBuffer[src + 3];
                    }
                    else
                    {
                        r = rowBuffer[src];
                        g = rowBuffer[src + 1];
                        b = rowBuffer[src + 2];
                        a = rowBuffer[src + 3];
                    }

                    // 透明像素合成到白底，防止黑底失真。
                    if (a < 255)
                    {
                        var inv = 255 - a;
                        r = (byte)((r * a + 255 * inv) / 255);
                        g = (byte)((g * a + 255 * inv) / 255);
                        b = (byte)((b * a + 255 * inv) / 255);
                    }

                    rgb[dst++] = r;
                    rgb[dst++] = g;
                    rgb[dst++] = b;
                }
            }

            return new RawRgbImage(width, height, rgb);
        }
        catch
        {
            return null;
        }
    }
}
