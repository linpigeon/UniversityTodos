using System;
using Avalonia;
using Avalonia.Controls;

namespace UniversityTodos.Views;

public partial class ElectricityView : UserControl
{
    private bool? _twoColumns;
    private bool _showConfig;

    public ElectricityView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateColumns();
        UpdateColumns();
    }

    private void UpdateColumns()
    {
        var twoColumns = Bounds.Width >= 760;
        if (_twoColumns != twoColumns)
        {
            _twoColumns = twoColumns;
            UtilityColumns.ColumnDefinitions = new ColumnDefinitions(twoColumns ? "*,*" : "*");
            UtilityColumns.RowDefinitions = new RowDefinitions(twoColumns ? "Auto" : "Auto,Auto");
            Grid.SetColumn(ConfigColumn, twoColumns ? 1 : 0);
            Grid.SetRow(ConfigColumn, twoColumns ? 0 : 1);
            UsageColumn.Margin = twoColumns ? new Thickness(0, 0, 12, 0) : new Thickness(0);
            ConfigColumn.Margin = twoColumns ? new Thickness(12, 0, 0, 0) : new Thickness(0);
        }
        ViewSwitchPanel.IsVisible = !twoColumns;
        ApplyVisibility();
    }

    private void ApplyVisibility()
    {
        var twoColumns = _twoColumns == true;
        UsageColumn.IsVisible = twoColumns || !_showConfig;
        ConfigColumn.IsVisible = twoColumns || _showConfig;
        UsageViewButton.Classes.Clear();
        UsageViewButton.Classes.Add(_showConfig ? "outline" : "primary");
        ConfigViewButton.Classes.Clear();
        ConfigViewButton.Classes.Add(_showConfig ? "primary" : "outline");
    }

    private void OnShowUsageClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _showConfig = false;
        ApplyVisibility();
        ResetScrollPosition();
    }

    private void OnShowConfigClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _showConfig = true;
        ApplyVisibility();
        ResetScrollPosition();
    }

    private void ResetScrollPosition()
    {
        UtilityScrollViewer.Offset = new Vector(0, 0);
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => UtilityScrollViewer.Offset = new Vector(0, 0),
            Avalonia.Threading.DispatcherPriority.Background);
    }
}
