using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>「计划内 → 月历」满屏自适应视图（桌面满高双栏、移动单列流式滚动）。</summary>
public partial class CalendarMonthView : UserControl
{
    public static readonly StyledProperty<bool> CompactModeProperty =
        AvaloniaProperty.Register<CalendarMonthView, bool>(nameof(CompactMode));

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    /// <summary>用户双击月历日期格时触发，携带选中日期。</summary>
    public event EventHandler<DateOnly>? AddTodoForDateRequested;

    private MainViewModel? Vm => DataContext as MainViewModel;
    private bool? _isWideLayout;

    public CalendarMonthView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyAdaptiveLayout();
        AttachedToVisualTree += (_, _) => ApplyAdaptiveLayout();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty)
            ApplyAdaptiveLayout();
    }

    private void ApplyAdaptiveLayout()
    {
        var width = Bounds.Width;
        var wide = !CompactMode && width >= 680;
        if (_isWideLayout == wide) return;
        _isWideLayout = wide;

        Classes.Set("wide", wide);

        if (wide)
        {
            RootLayout.Margin = new Thickness(20, 4, 20, 16);
            OuterScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            AgendaScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

            AdaptiveGrid.ColumnDefinitions[0].Width = new GridLength(1.45, GridUnitType.Star);
            AdaptiveGrid.ColumnDefinitions[1].Width = new GridLength(0.85, GridUnitType.Star);
            AdaptiveGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            AdaptiveGrid.RowDefinitions[1].Height = new GridLength(0);

            Grid.SetRow(MonthCard, 0);
            Grid.SetColumn(MonthCard, 0);
            Grid.SetRow(AgendaCard, 0);
            Grid.SetColumn(AgendaCard, 1);
            MonthCard.VerticalAlignment = VerticalAlignment.Stretch;
            AgendaCard.VerticalAlignment = VerticalAlignment.Stretch;
        }
        else
        {
            RootLayout.Margin = new Thickness(12, 2, 12, 12);
            OuterScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            AgendaScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;

            AdaptiveGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            AdaptiveGrid.ColumnDefinitions[1].Width = new GridLength(0);
            AdaptiveGrid.RowDefinitions[0].Height = GridLength.Auto;
            AdaptiveGrid.RowDefinitions[1].Height = GridLength.Auto;

            Grid.SetRow(MonthCard, 0);
            Grid.SetColumn(MonthCard, 0);
            Grid.SetRow(AgendaCard, 1);
            Grid.SetColumn(AgendaCard, 0);
            MonthCard.VerticalAlignment = VerticalAlignment.Top;
            AgendaCard.VerticalAlignment = VerticalAlignment.Top;
        }
    }

    private void OnPrevMonthClick(object? sender, RoutedEventArgs e) => Vm?.Calendar.PreviousMonth();
    private void OnNextMonthClick(object? sender, RoutedEventArgs e) => Vm?.Calendar.NextMonth();
    private void OnGoTodayClick(object? sender, RoutedEventArgs e) => Vm?.Calendar.GoToday();

    private void OnDayCellTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: CalendarDayCellViewModel cell })
            Vm?.Calendar.SelectDate(cell.Date);
    }

    private void OnDayCellDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: CalendarDayCellViewModel cell })
        {
            Vm?.Calendar.SelectDate(cell.Date);
            AddTodoForDateRequested?.Invoke(this, cell.Date);
        }
    }

    private void OnMilestoneChipClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CalendarMilestoneChip chip })
            Vm?.Calendar.SelectDate(chip.Date);
    }

    private void OnAgendaTodoTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control c && c is CheckBox) return;
        if (sender is Control { DataContext: TodoItemViewModel item } && Vm is { } vm)
            vm.SelectedItem = item;
    }

    private async void OnAgendaCheckboxClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: TodoItemViewModel item } && Vm is { } vm)
        {
            if (item.CanToggleDone)
            {
                await vm.ToggleDoneAsync(item);
                vm.RefreshCalendar(force: true);
            }
        }
    }
}
