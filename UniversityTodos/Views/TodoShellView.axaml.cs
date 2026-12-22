using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// Fluent 2 桌面外壳：48px 一体化居中搜索标题栏 + 左侧 Mica 导航 + 右侧 Layer-on-Mica 主工作区。
/// 右侧详情面板采用「按需展开」策略：未选中事项时收起为 0，主列表铺满整个 Layer；
/// 选中待办或课程后平滑展开，并在窄窗口下自动夹紧宽度防止溢出。
/// </summary>
public partial class TodoShellView : UserControl
{
    private MainViewModel? _vm;
    private TodoDetailView? _detailView;
    private SettingsView? _settingsView;
    private TimetableView? _timetableView;
    private ElectricityView? _electricityView;
    private ExamInfoView? _examInfoView;
    private YktPptView? _yktPptView;
    private JwImportView? _jwImportView;
    private string? _activeLoginProvider;

    private ColumnDefinition SidebarCol => ShellGrid.ColumnDefinitions[0];
    private ColumnDefinition DetailSplitterCol => TodoPane.ColumnDefinitions[1];
    private ColumnDefinition DetailCol => TodoPane.ColumnDefinitions[2];

    public TodoShellView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        AttachedToVisualTree += (_, _) =>
        {
            SyncCaptionSpacer();
            ApplyWidths();
        };
        SizeChanged += (_, _) => ApplyWidths();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm = null;
        }
        LoginContentHost.Content = null;
        _activeLoginProvider = null;
    }

    public void FocusSearchBox()
    {
        TitleSearchBox.Focus();
        TitleSearchBox.SelectAll();
    }

    private void SyncCaptionSpacer()
    {
        var isExtended = TopLevel.GetTopLevel(this) is Window { ExtendClientAreaToDecorationsHint: true };
        CaptionSpacer.Width = isExtended ? 148 : 0;
    }

    private void Attach(MainViewModel? vm)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;

        _vm = vm;
        if (_vm is null) return;

        _vm.PropertyChanged += OnVmPropertyChanged;
        SyncLazyViews();
        ApplyWidths();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SidebarColumnWidth):
            case nameof(MainViewModel.ListColumnWidth):
                ApplyWidths();
                break;
            case nameof(MainViewModel.HasDetailSelection):
                EnsureDetailView();
                ApplyWidths();
                break;
            case nameof(MainViewModel.SettingsOpen):
                EnsureSettingsView();
                break;
            case nameof(MainViewModel.TimetableOpen):
                EnsureTimetableView();
                break;
            case nameof(MainViewModel.ElectricityOpen):
                EnsureElectricityView();
                break;
            case nameof(MainViewModel.ExamInfoOpen):
                EnsureExamInfoView();
                break;
            case nameof(MainViewModel.YktPptOpen):
                EnsureYktPptView();
                break;
            case nameof(MainViewModel.JwImportOpen):
                EnsureJwImportView();
                break;
            case nameof(MainViewModel.LoginPageOpen):
                UpdateLoginPage();
                break;
        }
    }

    private void SyncLazyViews()
    {
        EnsureDetailView();
        EnsureSettingsView();
        EnsureTimetableView();
        EnsureElectricityView();
        EnsureExamInfoView();
        EnsureYktPptView();
        EnsureJwImportView();
        UpdateLoginPage();
    }

    private void EnsureDetailView()
    {
        if (_vm?.HasDetailSelection != true) return;
        _detailView ??= new TodoDetailView();
        if (!ReferenceEquals(DetailContentHost.Content, _detailView))
            DetailContentHost.Content = _detailView;
    }

    private void EnsureSettingsView()
    {
        if (_vm?.SettingsOpen != true) return;
        _settingsView ??= new SettingsView();
        if (!ReferenceEquals(SettingsContentHost.Content, _settingsView))
            SettingsContentHost.Content = _settingsView;
    }

    private void EnsureTimetableView()
    {
        if (_vm?.TimetableOpen != true) return;
        _timetableView ??= new TimetableView();
        if (!ReferenceEquals(TimetableContentHost.Content, _timetableView))
            TimetableContentHost.Content = _timetableView;
    }

    private void EnsureElectricityView()
    {
        if (_vm?.ElectricityOpen != true) return;
        _electricityView ??= new ElectricityView();
        if (!ReferenceEquals(ElectricityContentHost.Content, _electricityView))
            ElectricityContentHost.Content = _electricityView;
    }

    private void EnsureExamInfoView()
    {
        if (_vm?.ExamInfoOpen != true) return;
        _examInfoView ??= new ExamInfoView();
        if (!ReferenceEquals(ExamInfoContentHost.Content, _examInfoView))
            ExamInfoContentHost.Content = _examInfoView;
    }

    private void EnsureYktPptView()
    {
        if (_vm?.YktPptOpen != true) return;
        _yktPptView ??= new YktPptView();
        if (!ReferenceEquals(YktPptContentHost.Content, _yktPptView))
            YktPptContentHost.Content = _yktPptView;
    }

    private void EnsureJwImportView()
    {
        if (_vm?.JwImportOpen != true) return;
        _jwImportView ??= new JwImportView();
        if (!ReferenceEquals(JwImportContentHost.Content, _jwImportView))
            JwImportContentHost.Content = _jwImportView;
    }

    private void UpdateLoginPage()
    {
        var provider = _vm?.LoginPageOpen;
        if (string.Equals(_activeLoginProvider, provider, StringComparison.Ordinal))
            return;

        _activeLoginProvider = provider;
        LoginContentHost.Content = provider switch
        {
            "ykt" => new LoginView(),
            "chaoxing" => new ChaoxingLoginView(),
            "pigai" => new PigaiLoginView(),
            "water" => new WaterLoginView(),
            _ => null,
        };
    }

    private void ApplyWidths()
    {
        if (_vm is null) return;
        SidebarCol.Width = _vm.SidebarColumnWidth;

        if (!_vm.HasDetailSelection)
        {
            DetailSplitterCol.Width = new GridLength(0);
            DetailCol.MinWidth = 0;
            DetailCol.Width = new GridLength(0);
            return;
        }

        var sidebarPx = _vm.SidebarCollapsed ? 0 : SidebarCol.Width.Value;
        var available = Bounds.Width > 1 ? Math.Max(0, Bounds.Width - sidebarPx - 8) : 900;
        var maxDetail = Math.Max(280, available - 310);
        var targetDetail = Math.Clamp(_vm.DetailPaneWidth, 280, maxDetail);

        DetailSplitterCol.Width = new GridLength(0);
        DetailCol.MinWidth = 280;
        DetailCol.Width = new GridLength(targetDetail);
    }

    private void OnSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        double? detailWidth = _vm?.HasDetailSelection == true && DetailCol.Width.GridUnitType == GridUnitType.Pixel
            ? DetailCol.Width.Value
            : null;
        _vm?.PersistPaneWidths(SidebarCol.Width, new GridLength(400), detailWidth);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // 点在交互控件（按钮 / 输入框）上时不抢拖动。
        if (e.Source is Visual v
            && (v.FindAncestorOfType<Button>() is not null || v.FindAncestorOfType<TextBox>() is not null))
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is not Window window) return;

        if (e.ClickCount == 2)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        window.BeginMoveDrag(e);
    }

    private void OnToggleSidebarClick(object? sender, RoutedEventArgs e) => _vm?.ToggleSidebar();

    private void OnSearchGotFocus(object? sender, RoutedEventArgs e) =>
        SearchInputFrame.Classes.Set("focused", true);

    private void OnSearchLostFocus(object? sender, RoutedEventArgs e) =>
        SearchInputFrame.Classes.Set("focused", false);

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        _vm?.ClearSearch();
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm?.FlushSearchNow();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _vm?.IsSearching == true)
        {
            _vm.ClearSearch();
            e.Handled = true;
        }
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm) return;
        try
        {
            await vm.RefreshCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            SidebarView.ReportHandlerFailure(vm, "同步", ex);
        }
    }

    private void OnCloseDetailClick(object? sender, RoutedEventArgs e) => _vm?.CloseDetail();

    private void OnLoginBackClick(object? sender, RoutedEventArgs e) => _vm?.CloseLoginPage();
}
