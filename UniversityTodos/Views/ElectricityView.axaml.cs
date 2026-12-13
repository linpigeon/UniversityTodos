using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

public partial class ElectricityView : UserControl
{
    public static readonly StyledProperty<bool> CompactModeProperty =
        AvaloniaProperty.Register<ElectricityView, bool>(nameof(CompactMode));

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    private bool? _twoColumns;
    private bool? _compactHeader;

    public ElectricityView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        ApplyCompactMode();
        UpdateResponsiveLayout();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty) ApplyCompactMode();
    }

    private void ApplyCompactMode()
    {
        CloseElectricityButton.IsVisible = !CompactMode;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void UpdateResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) width = 960;

        var twoColumns = width >= 740;
        if (_twoColumns != twoColumns)
        {
            _twoColumns = twoColumns;

            HeroGrid.ColumnDefinitions = new ColumnDefinitions(twoColumns ? "*,*" : "*");
            HeroGrid.RowDefinitions = new RowDefinitions(twoColumns ? "Auto" : "Auto,Auto");
            Grid.SetColumn(WaterHeroCard, twoColumns ? 1 : 0);
            Grid.SetRow(WaterHeroCard, twoColumns ? 0 : 1);

            ChartsGrid.ColumnDefinitions = new ColumnDefinitions(twoColumns ? "*,*" : "*");
            ChartsGrid.RowDefinitions = new RowDefinitions(twoColumns ? "Auto" : "Auto,Auto");
            Grid.SetColumn(WaterChartCard, twoColumns ? 1 : 0);
            Grid.SetRow(WaterChartCard, twoColumns ? 0 : 1);
        }

        var compactHeader = width < 560;
        if (_compactHeader != compactHeader)
        {
            _compactHeader = compactHeader;

            HeaderGrid.Margin = compactHeader ? new Thickness(16, 12, 16, 0) : new Thickness(24, 18, 24, 0);
            UtilityScrollViewer.Margin = compactHeader ? new Thickness(16, 12, 16, 18) : new Thickness(24, 14, 24, 22);

            HeaderGrid.ColumnDefinitions = new ColumnDefinitions(compactHeader ? "*" : "*,Auto");
            Grid.SetColumn(HeaderActions, compactHeader ? 0 : 1);
            Grid.SetRow(HeaderActions, compactHeader ? 1 : 0);

            ChartHeaderGrid.ColumnDefinitions = new ColumnDefinitions(compactHeader ? "*" : "*,Auto");
            Grid.SetColumn(ChartModeToggle, compactHeader ? 0 : 1);
            Grid.SetRow(ChartModeToggle, compactHeader ? 1 : 0);

            FooterTipGrid.ColumnDefinitions = new ColumnDefinitions(compactHeader ? "*" : "*,Auto");
            Grid.SetColumn(FooterSettingsButton, compactHeader ? 0 : 1);
            Grid.SetRow(FooterSettingsButton, compactHeader ? 1 : 0);
        }
    }

    private void OnDailyModeClick(object? sender, RoutedEventArgs e)
    {
        Vm?.UtilityUsage.SetDailyMode();
    }

    private void OnMonthlyModeClick(object? sender, RoutedEventArgs e)
    {
        Vm?.UtilityUsage.SetMonthlyMode();
    }
}
