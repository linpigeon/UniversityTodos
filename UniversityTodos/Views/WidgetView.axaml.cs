using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 桌面小组件的交互。
/// <para>
/// 拖动与「打开主界面」「关闭小组件」都通过事件回传给宿主窗口
/// （<c>WidgetWindow</c>），因为只有窗口才能改自己的位置和可见性。
/// </para>
/// </summary>
public partial class WidgetView : UserControl
{
    public WidgetView()
    {
        InitializeComponent();
    }

    /// <summary>请求打开主界面。</summary>
    public event EventHandler? OpenMainRequested;

    /// <summary>请求关闭小组件。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>行上按下：交给宿主开始拖动（点在勾选框上除外）。</summary>
    public event EventHandler<PointerPressedEventArgs>? DragRequested;

    private WidgetViewModel? Vm => DataContext as WidgetViewModel;

    private void OnOpenMainClick(object? sender, RoutedEventArgs e)
        => OpenMainRequested?.Invoke(this, EventArgs.Empty);

    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnSyncClick(object? sender, RoutedEventArgs e)
        => Vm?.RequestSync();

    private void OnCustomizeCardsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || Vm is not { } vm) return;

        var flyout = new MenuFlyout();

        void AddToggle(string kind, string label)
        {
            var active = vm.HasMiniCardKind(kind);
            var item = new MenuItem { Header = active ? $"✓ {label}" : $"    {label}" };
            item.Click += (_, _) => vm.ToggleMiniCardKind(kind);
            flyout.Items.Add(item);
        }

        AddToggle(Models.OverviewCardConfig.KindNextClass, "当前 / 下节课程");
        AddToggle(Models.OverviewCardConfig.KindPending, "待办进度");
        AddToggle(Models.OverviewCardConfig.KindExams, "近期考试");
        AddToggle(Models.OverviewCardConfig.KindAnnouncements, "未读公告");
        AddToggle(Models.OverviewCardConfig.KindCalendar, "节气与节假日");
        if (vm.CanToggleUtilityMiniCard)
            AddToggle(Models.OverviewCardConfig.KindUtility, vm.UtilityCardTitle);

        flyout.Items.Add(new Separator());

        var clearAll = new MenuItem { Header = "隐藏全部迷你卡片" };
        clearAll.Click += (_, _) => vm.ClearAllMiniCards();
        flyout.Items.Add(clearAll);

        var reset = new MenuItem { Header = "恢复默认卡片" };
        reset.Click += (_, _) => vm.ResetDefaultMiniCards();
        flyout.Items.Add(reset);

        flyout.ShowAt(anchor);
    }

    private void OnMiniCardTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>() is not null)
            return;
        if (sender is not Control { DataContext: OverviewCardViewModel card } || Vm is null)
            return;
        Vm.InvokeMiniCard(card);
        OpenMainRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnRemoveMiniCardClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: OverviewCardViewModel card })
            Vm?.RemoveMiniCard(card.Id);
    }

    private void OnQuickAddGotFocus(object? sender, RoutedEventArgs e)
        => WidgetQuickAddFrame.Classes.Set("focused", true);

    private void OnQuickAddLostFocus(object? sender, RoutedEventArgs e)
        => WidgetQuickAddFrame.Classes.Set("focused", false);

    private async void OnQuickAddKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (Vm is not { } vm) return;

        var raw = WidgetQuickAddBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return;

        try
        {
            if (await vm.QuickAddAsync(raw))
                WidgetQuickAddBox.Text = string.Empty;
        }
        catch (Exception)
        {
            // 快捷新建失败不崩溃小组件
        }
    }

    private async void OnCheckboxClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Primitives.ToggleButton cb
            || cb.DataContext is not TodoItemViewModel item
            || Vm is not { } vm)
            return;

        e.Handled = true;
        try
        {
            await vm.ToggleAsync(item);
        }
        catch (Exception)
        {
            // 勾选没落盘只是这次没记住，下次刷新会以真实状态为准。
        }
        finally
        {
            cb.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, item.IsCheckedForDisplay);
        }
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        // 点在勾选框上时不触发拖动：勾选由 CheckBox 自己的 Click 处理。
        if (e.Source is Visual v && v.FindAncestorOfType<CheckBox>() is not null) return;

        // 其余区域按下即视为拖动窗口。Handled 阻止冒泡到 RootPanel 重复触发。
        DragRequested?.Invoke(this, e);
        e.Handled = true;
    }

    private void OnPanelPressed(object? sender, PointerPressedEventArgs e)
    {
        // 整面板都可拖动，但交互控件（勾选框、按钮、下拉框、输入框、迷你卡片、滚动条）留给它们自己。
        if (e.Source is Visual v &&
            (v.FindAncestorOfType<CheckBox>() is not null ||
             v.FindAncestorOfType<Button>() is not null ||
             v.FindAncestorOfType<ComboBox>() is not null ||
             v.FindAncestorOfType<TextBox>() is not null ||
             v.FindAncestorOfType<ScrollBar>() is not null ||
             IsInsideMiniCard(v)))
            return;

        DragRequested?.Invoke(this, e);
        e.Handled = true;
    }

    private bool IsInsideMiniCard(Visual visual)
    {
        for (Visual? cur = visual; cur is not null; cur = cur.GetVisualParent())
        {
            if (ReferenceEquals(cur, MiniCardsStrip))
                return true;
        }
        return false;
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: TodoItemViewModel item }) return;
        if (Vm is null) return;
        if (!Vm.Open(item))
            OpenMainRequested?.Invoke(this, EventArgs.Empty);
    }
}
