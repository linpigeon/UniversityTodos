using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using UniversityTodos.Models;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>
/// 课表页交互：周次切换、显示开关、课块选中、打开教务导入、关闭返回待办。
/// <para>
/// 左侧节次刻度与右侧网格是两个 <see cref="ScrollViewer"/>，纵向必须同步，
/// 否则滚动后「第 3 节」的时间会跟课块错位——这比不滚还糟，所以在这里做联动。
/// </para>
/// </summary>
public partial class TimetableView : UserControl
{
    /// <summary>移动紧凑模式：七列同屏、更小的刻度列与课块；桌面默认 false。</summary>
    public static readonly StyledProperty<bool> CompactModeProperty =
        AvaloniaProperty.Register<TimetableView, bool>(nameof(CompactMode));

    public bool CompactMode
    {
        get => GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    public TimetableView()
    {
        InitializeComponent();

        // 只同步纵向偏移：横向滚动属于「看周六周日」，不该带动节次列。
        PeriodScroll.ScrollChanged += (_, _) => SyncVertical(PeriodScroll, GridScroll);
        GridScroll.ScrollChanged += (_, _) =>
        {
            SyncVertical(GridScroll, PeriodScroll);
            SyncGridHorizontal();
        };

        // 课块是绝对定位的，画布宽高必须随窗口缩放/最大化/侧栏折展同步重算。
        // 不能只读 Viewport（SizeChanged 当下 Viewport 往往滞后一帧），需同时监听
        // SizeChanged、ViewportProperty 与 LayoutUpdated（带 0.5px 防抖），确保宽高实时铺满窗口。
        GridScroll.SizeChanged += (_, _) => SyncGridDimensions();
        TimetableGrid.SizeChanged += (_, _) => SyncGridDimensions();
        SizeChanged += (_, _) => SyncGridDimensions();
        GridScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty) SyncGridDimensions();
        };
        AttachedToVisualTree += (_, _) =>
            Avalonia.Threading.Dispatcher.UIThread.Post(
                SyncGridDimensions, Avalonia.Threading.DispatcherPriority.Loaded);

        // DataContext 可能晚于 CompactMode 到达：两者任一变化都要把紧凑模式同步给 VM。
        DataContextChanged += (_, _) =>
        {
            BindTimetablePropertyChanged();
            ApplyCompactMode();
            UpdateCurrentTimeLinePosition();
        };
        BindTimetablePropertyChanged();
        ApplyCompactMode();

        // 空状态提示与详情面板的边界都按实测值写（原因见 ApplyEmptyStateBounds），
        // 并加一条设备日志：这类几何在真机上出错时，只有实测量能定位。
        LayoutUpdated += (_, _) =>
        {
            if (!IsVisible) return;
            SyncGridDimensions();
            if (Vm?.Timetable.HasSelection == true) ApplyDetailCardWidth();
            else _detailCard = null;
        };

        // **绝对定位必须在这里显式设置**：Canvas.Left/Top 是附加属性，
        // 在 DataTemplate 里绑定它们实测不生效——所有课块都会堆在 (0,0)，
        // 表现为「课表只显示最后一节、上面一片空白」。
        // 容器由 ItemsControl 生成，ContainerPrepared 是我们唯一能可靠拿到它的时机
        //（该事件只给 Container 与 Index，所以用 Index 回查数据项）。
        PeriodItems.ContainerPrepared += (_, e) =>
        {
            var periods = Vm?.Timetable.Periods;
            if (e.Container is Control c && periods is not null && e.Index >= 0 && e.Index < periods.Count)
            {
                // 横向占满刻度列（宽度在 XAML 里定死），内容由内层 StackPanel 居中——
                // ContainerPrepared 触发时 c.Bounds 还是 0，量不到宽度，不能靠它算居中偏移。
                Canvas.SetLeft(c, 0);
                Canvas.SetTop(c, periods[e.Index].Top);
            }
        };
        PeriodGuideItems.ContainerPrepared += (_, e) =>
        {
            var periods = Vm?.Timetable.Periods;
            if (e.Container is Control c && periods is not null && e.Index >= 0 && e.Index < periods.Count)
            {
                Canvas.SetLeft(c, 0);
                Canvas.SetTop(c, periods[e.Index].Top);
            }
        };
        BlockItems.ContainerPrepared += (_, e) =>
        {
            var blocks = Vm?.Timetable.Blocks;
            if (e.Container is Control c && blocks is not null && e.Index >= 0 && e.Index < blocks.Count)
            {
                Canvas.SetLeft(c, blocks[e.Index].X);
                Canvas.SetTop(c, blocks[e.Index].Y);
            }
        };

        // 点空白处收起详情：详情面板本身与网格同级，所以在整个控件上监听。
        AddHandler(PointerPressedEvent, OnSurfacePressed, RoutingStrategies.Tunnel);
        // 周次左右滑动手势：必须传 handledEventsToo: true 并同时追踪 PointerMoved / PointerCaptureLost，
        // 否则 Android 触摸横滑时 ScrollViewer 的 ScrollGestureRecognizer 会抢占指针并取消/吞掉 PointerReleased。
        AddHandler(PointerPressedEvent, OnWeekSwipePressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnWeekSwipeMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnWeekSwipeReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnWeekSwipeCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CompactModeProperty) ApplyCompactMode();
        else if (change.Property == IsVisibleProperty && IsVisible) SyncGridDimensions();
    }

    private void ApplyCompactMode()
    {
        if (Vm is not { } vm) return;
        vm.Timetable.CompactMode = CompactMode;
        SyncGridDimensions();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;
    private TimetableViewModels? _observedTimetable;
    private int? _weekSwipePointerId;
    private Avalonia.Point _weekSwipeStart;
    private Avalonia.Point _weekSwipeLast;
    private double _weekSwipeStartScrollY;
    private bool _weekSwipeTriggered;
    private bool _weekSwipeWasDrag;

    private void BindTimetablePropertyChanged()
    {
        if (_observedTimetable is not null)
            _observedTimetable.PropertyChanged -= OnTimetablePropertyChanged;
        _observedTimetable = Vm?.Timetable;
        if (_observedTimetable is not null)
            _observedTimetable.PropertyChanged += OnTimetablePropertyChanged;
    }

    private void OnTimetablePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TimetableViewModels.ShowCurrentTimeLine)
            or nameof(TimetableViewModels.CurrentTimeLineX)
            or nameof(TimetableViewModels.CurrentTimeLineY)
            or nameof(TimetableViewModels.CurrentTimeLineWidth)
            or nameof(TimetableViewModels.Blocks))
        {
            UpdateCurrentTimeLinePosition();
        }
    }

    private void UpdateCurrentTimeLinePosition()
    {
        if (Vm?.Timetable is not { } tt || !tt.ShowCurrentTimeLine) return;
        Canvas.SetLeft(CurrentTimeLineMarker, Math.Max(0, tt.CurrentTimeLineX - 3.5));
        Canvas.SetTop(CurrentTimeLineMarker, Math.Max(0, tt.CurrentTimeLineY - 4));
        CurrentTimeLineMarker.Width = Math.Max(8, tt.CurrentTimeLineWidth + 3.5);

        Canvas.SetLeft(TodayColumnHighlight, Math.Max(0, tt.CurrentTimeLineX));
        Canvas.SetTop(TodayColumnHighlight, 0);
        TodayColumnHighlight.Width = Math.Max(0, tt.CurrentTimeLineWidth);
    }

    private void OnEmptyShowOtherWeeksClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            vm.Timetable.ShowOtherWeeks = true;
    }

    private Border? _detailCard;

    /// <summary>
    /// 课程详情面板的宽度：同样按实测值写，窄屏要能压窄。
    /// <para>
    /// 写死 296 时，320dp 手机上左边缘落到 -10dp、整块被切（裁剪 4.8dp）；
    /// 改成绑定课块区宽度后与空状态那条一样在真机上不生效。
    /// 这里取「课块区宽度 − 右外边距（34）」，下限 200 保证内容仍可读，
    /// 上限由 XAML 的 <c>MaxWidth=296</c> 兜住（宽屏仍是原设计版式）。
    /// </para>
    /// <para>
    /// 面板在 <c>DataTemplate</c> 里，**<c>x:Name</c> 不会生成字段**（模板是独立命名域），
    /// 所以按样式类 <c>tt-detail</c> 从可视树里找一次并缓存。
    /// </para>
    /// </summary>
    private void ApplyDetailCardWidth()
    {
        if (CompactMode) return;
        _detailCard ??= this.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("tt-detail")
                                 && !b.Classes.Contains("tt-bottom-sheet")
                                 && !b.Classes.Contains("tt-modal"));
        if (_detailCard is null) return;

        var width = Math.Clamp(GridScroll.Bounds.Width - 34, 200, 296);
        if (Math.Abs(_detailCard.Width - width) < 0.5) return;

        _detailCard.Width = width;
        TimetableLayoutTrace($"详情面板宽度: 课块区={GridScroll.Bounds.Width:0.#} → width={width:0.#}");
    }

    private string? _tracePath;
    /// <summary>
    /// 写一条课表布局诊断日志（数据目录下 <c>timetable-layout.log</c>）。
    /// <para>
    /// 存在的理由：手机上没有控制台，而这类「几何量在真机上和预期不符」的问题
    /// 只能靠实测数字定位——本轮就是靠它把「叠加层左边缘 77dp、刻度列 26..94dp」
    /// 这两条实测值拿出来，才判定绑定没生效。日志只在值变化时写，不会刷屏。
    /// </para>
    /// </summary>
    private void TimetableLayoutTrace(string message)
    {
        try
        {
            _tracePath ??= System.IO.Path.Combine(Services.AppPaths.DataDirectory, "timetable-layout.log");
            System.IO.File.AppendAllText(
                _tracePath,
                $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 诊断日志写不进去不该影响界面。
        }
    }

    /// <summary>避免两个 ScrollViewer 互相触发导致抖动。</summary>
    private bool _syncing;

    /// <summary>
    /// 同步课表网格可用宽与高到 ViewModel：
    /// <list type="bullet">
    ///   <item>GridWidth = 课块可视宽 + 当前有效节次列宽（ViewModel 只扣一次）；</item>
    ///   <item>GridViewportHeight = 课块可视区高度（驱动单节行高随窗口缩放平滑拉伸或紧凑排布）。</item>
    /// </list>
    /// 优先采用非滞后的实测尺寸：若滚动条占用了 ≤ 20dp，则采用 Viewport；否则直接用 Bounds，
    /// 避免窗口拖拽缩放、最大化还原或侧边栏展开/收起时课表停留在旧宽度。
    /// </summary>
    private void SyncGridDimensions()
    {
        if (Vm is not { } vm || !IsVisible) return;

        var boundsW = GridScroll.Bounds.Width;
        var vpW = GridScroll.Viewport.Width;
        // 移动端滚动条是 4dp 细条，不能让它显隐导致 availW 抖动 4dp 从而在切周后触发二次重建。
        var availW = boundsW > 0
            ? (!CompactMode && vpW > 0 && vpW <= boundsW && boundsW - vpW <= 20 ? vpW : boundsW)
            : vpW;

        var boundsH = GridScroll.Bounds.Height;
        var vpH = GridScroll.Viewport.Height;
        var availH = boundsH > 0
            ? (!CompactMode && vpH > 0 && vpH <= boundsH && boundsH - vpH <= 20 ? vpH : boundsH)
            : vpH;

        if (availW <= 0 && availH <= 0) return;

        var totalWidth = availW > 0 ? availW + vm.Timetable.VisiblePeriodColumnWidth : 0;
        vm.Timetable.UpdateViewportSize(totalWidth, availH);

        // 移动紧凑模式七列同屏时关闭横向滚动条，避免 ScrollGestureRecognizer 拦截左右切周触摸手势；
        // 若确实因极多并行课导致横向溢出（DaysWidth > availW + 2），仍自动恢复横向滚动。
        var targetHBar = CompactMode && availW > 0 && vm.Timetable.DaysWidth <= availW + 2
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        if (GridScroll.HorizontalScrollBarVisibility != targetHBar)
            GridScroll.HorizontalScrollBarVisibility = targetHBar;
    }

    private void SyncVertical(ScrollViewer source, ScrollViewer target)
    {
        if (_syncing) return;

        var y = source.Offset.Y;
        if (Math.Abs(target.Offset.Y - y) < 0.5) return;   // 已经对齐，别再写回去（否则会互相触发）

        _syncing = true;
        try
        {
            target.Offset = target.Offset.WithY(y);
        }
        catch (Exception)
        {
            // 布局尚未完成时 Offset 可能短暂非法；下一帧会再同步一次。
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// 列头跟着课块一起横向滚动。
    /// <para>
    /// 列头与课块是同一个 <c>DaysWidth</c> 宽的两条独立内容，若不同步，
    /// 网格滚到周六时列头还停在周一，**课块就会落在错误的星期下面**——
    /// 这比「看不见」严重得多（实测：周三的课显示在周一列头下）。
    /// </para>
    /// </summary>
    private void SyncGridHorizontal()
    {
        if (_syncing) return;

        var x = GridScroll.Offset.X;
        if (Math.Abs(DayHeaderScroll.Offset.X - x) < 0.5) return;

        _syncing = true;
        try
        {
            DayHeaderScroll.Offset = DayHeaderScroll.Offset.WithX(x);
        }
        catch (Exception)
        {
            // 同上：布局中途 Offset 可能短暂非法。
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// 点空白处收起详情；课块本身改用 <see cref="OnBlockTapped"/> 响应点击，
    /// 避免在 Android 上手指刚落到课块准备左右划切周就瞬间弹出详情页。
    /// </summary>
    private void OnSurfacePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { } vm || !vm.Timetable.HasSelection) return;
        if (QuickAddCourseOverlay.IsVisible || DeleteCourseOverlay.IsVisible
            || NewTimetableOverlay.IsVisible || SwapOverrideOverlay.IsVisible)
            return;

        // 详情面板内部的点击不收起（必须遍历全部视觉祖先，不能只查最近一个 Border：
        // 按钮模板自带内层 Border，仅查最近一层会把颜色圆点/编辑/删除按钮误判成“点在弹窗外”而在隧道阶段提前清空 SelectedBlock）。
        if (e.Source is Visual visual && visual.GetSelfAndVisualAncestors()
                .OfType<Border>()
                .Any(b => b.Classes.Contains("tt-detail")))
        {
            return;
        }

        vm.Timetable.SelectedBlock = null;
    }

    /// <summary>轻点课块：选中并在详情面板里展示（拖拽/横滑期间不误触）。</summary>
    private void OnBlockTapped(object? sender, TappedEventArgs e)
    {
        if (_weekSwipeWasDrag) return;
        if (sender is not Control { DataContext: TimetableBlockViewModel block }) return;
        if (Vm is not { } vm) return;

        vm.Timetable.SelectedBlock = block;
        e.Handled = true;
    }

    private void OnCloseDetailClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.Timetable.SelectedBlock = null;
    }

    private void OnDetailScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is { } vm) vm.Timetable.SelectedBlock = null;
        e.Handled = true;
    }

    private bool HasBlockingOverlayOpen() =>
        Vm?.Timetable.HasSelection == true
        || QuickAddCourseOverlay.IsVisible
        || DeleteCourseOverlay.IsVisible
        || NewTimetableOverlay.IsVisible
        || SwapOverrideOverlay.IsVisible;

    private void OnWeekSwipePressed(object? sender, PointerPressedEventArgs e)
    {
        _weekSwipeWasDrag = false;
        _weekSwipeTriggered = false;
        _weekSwipePointerId = null;

        if (!CompactMode || !e.Pointer.IsPrimary || HasBlockingOverlayOpen()) return;
        if (e.Source is Visual visual
            && (visual.FindAncestorOfType<Button>(true) is not null
                || visual.FindAncestorOfType<Avalonia.Controls.Primitives.ToggleButton>(true) is not null
                || visual.FindAncestorOfType<TextBox>(true) is not null
                || visual.FindAncestorOfType<ComboBox>(true) is not null
                || visual.FindAncestorOfType<NumericUpDown>(true) is not null))
            return;

        // 若当前确实需要横向滚动且横向可滚，留给 ScrollViewer 处理横向拖动。
        if (GridScroll.HorizontalScrollBarVisibility != Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            && GridScroll.Extent.Width > GridScroll.Viewport.Width + 2)
            return;

        var pos = e.GetCurrentPoint(this).Position;
        _weekSwipePointerId = e.Pointer.Id;
        _weekSwipeStart = pos;
        _weekSwipeLast = pos;
        _weekSwipeStartScrollY = GridScroll.Offset.Y;
    }

    private void OnWeekSwipeMoved(object? sender, PointerEventArgs e)
    {
        if (_weekSwipePointerId != e.Pointer.Id || _weekSwipeTriggered) return;

        var pos = e.GetCurrentPoint(this).Position;
        _weekSwipeLast = pos;
        var dx = pos.X - _weekSwipeStart.X;
        var absX = Math.Abs(dx);
        var absY = Math.Abs(pos.Y - _weekSwipeStart.Y);

        if (absX > 12 || absY > 12)
            _weekSwipeWasDrag = true;

        // 已经在纵向大幅滚动时不再抢成横滑切周。
        if (Math.Abs(GridScroll.Offset.Y - _weekSwipeStartScrollY) > 28)
        {
            _weekSwipePointerId = null;
            return;
        }

        // 清晰水平滑动（≥ 52dp 且水平分量明显大于垂直漂移）：直接触发切周，
        // 避免等待抬手时被 ScrollGestureRecognizer 吃掉 PointerReleased。
        if (absX >= 52 && absX >= absY * 1.45)
        {
            TriggerWeekSwipe(dx);
            e.Handled = true;
        }
    }

    private void OnWeekSwipeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_weekSwipePointerId != e.Pointer.Id) return;

        var pos = e.GetCurrentPoint(this).Position;
        _weekSwipeLast = pos;
        if (!_weekSwipeTriggered)
            TryCompleteWeekSwipe();
        _weekSwipePointerId = null;
    }

    private void OnWeekSwipeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_weekSwipePointerId != e.Pointer.Id) return;

        if (!_weekSwipeTriggered)
            TryCompleteWeekSwipe();
        _weekSwipePointerId = null;
    }

    private void TryCompleteWeekSwipe()
    {
        if (Math.Abs(GridScroll.Offset.Y - _weekSwipeStartScrollY) > 28) return;
        var dx = _weekSwipeLast.X - _weekSwipeStart.X;
        var absX = Math.Abs(dx);
        var absY = Math.Abs(_weekSwipeLast.Y - _weekSwipeStart.Y);
        if (absX >= 44 && absX >= absY * 1.35)
            TriggerWeekSwipe(dx);
    }

    private void TriggerWeekSwipe(double dx)
    {
        _weekSwipeTriggered = true;
        _weekSwipeWasDrag = true;
        _weekSwipePointerId = null;
        var fromX = dx < 0 ? 32 : -32;
        Vm?.ShiftTimetableWeek(dx < 0 ? 1 : -1);
        // 只滑动课块层与表头（背景水平参考线和左侧时间列全程静止，零闪烁）。
        SwipeTransition.Play(DayHeaderItems, fromX, durationMs: 160);
        SwipeTransition.Play(BlocksSlideLayer, fromX, durationMs: 160);
        if (EmptyStateBox.IsVisible) SwipeTransition.Play(EmptyStateBox, fromX, durationMs: 160);
    }

    private void OnPrevWeekClick(object? sender, RoutedEventArgs e) => Vm?.ShiftTimetableWeek(-1);

    private void OnNextWeekClick(object? sender, RoutedEventArgs e) => Vm?.ShiftTimetableWeek(1);

    private void OnCurrentWeekClick(object? sender, RoutedEventArgs e) => Vm?.GotoCurrentTimetableWeek();

    private void OnImportClick(object? sender, RoutedEventArgs e) => Vm?.OpenJwImport();

    /// <summary>若有课表内轻弹窗处于打开状态则收起并返回 true（供移动端返回键调用）。</summary>
    public bool CloseOverlaysIfOpen()
    {
        if (DeleteCourseOverlay.IsVisible)
        {
            DeleteCourseOverlay.IsVisible = false;
            _pendingDeleteCourseId = null;
            return true;
        }
        if (QuickAddCourseOverlay.IsVisible)
        {
            QuickAddCourseOverlay.IsVisible = false;
            _editingCourseId = null;
            return true;
        }
        if (NewTimetableOverlay.IsVisible)
        {
            NewTimetableOverlay.IsVisible = false;
            return true;
        }
        if (SwapOverrideOverlay.IsVisible)
        {
            SwapOverrideOverlay.IsVisible = false;
            return true;
        }
        return false;
    }

    // ---------------- 快速增加 / 编辑课程轻弹窗 ----------------

    /// <summary>null = 新增课程；非空 = 正在编辑的 ScheduleItem.Id。</summary>
    private string? _editingCourseId;

    /// <summary>待二次确认删除的 ScheduleItem.Id。</summary>
    private string? _pendingDeleteCourseId;

    private void OnQuickAddCourseClick(object? sender, RoutedEventArgs e)
    {
        _editingCourseId = null;
        QuickAddTitleText.Text = "快速添加课程";
        QuickAddSubtitleText.Text = "填好课程名与节次周次即可加入当前课表，自动按作息表计算上课时间。";
        QuickAddConfirmButton.Content = "添加课程";

        QuickAddNameBox.Text = string.Empty;
        QuickAddLocationBox.Text = string.Empty;
        QuickAddTeacherBox.Text = string.Empty;
        QuickAddNoteBox.Text = string.Empty;

        var todayIdx = ((int)DateTime.Today.DayOfWeek + 6) % 7; // 0=周一..6=周日
        QuickAddWeekdayCombo.SelectedIndex = todayIdx;
        QuickAddParityCombo.SelectedIndex = 0;

        QuickAddStartPeriodBox.Maximum = Services.Timetable.MaxPeriod;
        QuickAddEndPeriodBox.Maximum = Services.Timetable.MaxPeriod;
        QuickAddStartPeriodBox.Value = 1;
        QuickAddEndPeriodBox.Value = 2;

        QuickAddStartWeekBox.Maximum = Services.Timetable.MaxWeek;
        QuickAddEndWeekBox.Maximum = Services.Timetable.MaxWeek;
        QuickAddStartWeekBox.Value = 1;
        var defaultEndWeek = Vm is { } vm && vm.CurrentSchedule.TotalWeeks is >= 1 and <= Services.Timetable.MaxWeek
            ? Math.Min(vm.CurrentSchedule.TotalWeeks, 16)
            : 16;
        QuickAddEndWeekBox.Value = defaultEndWeek;

        QuickAddErrorText.Text = string.Empty;
        QuickAddErrorText.IsVisible = false;
        QuickAddCourseOverlay.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => QuickAddNameBox.Focus(), Avalonia.Threading.DispatcherPriority.Input);
    }

    private void OnEditSelectedCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Timetable.SelectedBlock is not { } block) return;
        var model = block.Model;

        _editingCourseId = model.Id;
        QuickAddTitleText.Text = "编辑课程";
        QuickAddSubtitleText.Text = "修改后的节次与周次将即时生效，并同步更新上课提醒、桌面小组件与云端课表。";
        QuickAddConfirmButton.Content = "保存修改";

        QuickAddNameBox.Text = model.Name ?? string.Empty;
        QuickAddLocationBox.Text = model.Location ?? string.Empty;
        QuickAddTeacherBox.Text = model.Teacher ?? string.Empty;
        QuickAddNoteBox.Text = model.Note ?? string.Empty;

        QuickAddWeekdayCombo.SelectedIndex = Math.Clamp(model.Weekday - 1, 0, 6);
        QuickAddParityCombo.SelectedIndex = model.WeekParity switch
        {
            WeekParity.Odd => 1,
            WeekParity.Even => 2,
            _ => 0,
        };

        QuickAddStartPeriodBox.Maximum = Services.Timetable.MaxPeriod;
        QuickAddEndPeriodBox.Maximum = Services.Timetable.MaxPeriod;
        QuickAddStartPeriodBox.Value = Math.Clamp(model.StartPeriod, 1, Services.Timetable.MaxPeriod);
        QuickAddEndPeriodBox.Value = Math.Clamp(model.EndPeriod, model.StartPeriod, Services.Timetable.MaxPeriod);

        QuickAddStartWeekBox.Maximum = Services.Timetable.MaxWeek;
        QuickAddEndWeekBox.Maximum = Services.Timetable.MaxWeek;
        QuickAddStartWeekBox.Value = Math.Clamp(model.StartWeek, 1, Services.Timetable.MaxWeek);
        QuickAddEndWeekBox.Value = Math.Clamp(model.EndWeek, model.StartWeek, Services.Timetable.MaxWeek);

        QuickAddErrorText.Text = string.Empty;
        QuickAddErrorText.IsVisible = false;
        QuickAddCourseOverlay.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => QuickAddNameBox.Focus(), Avalonia.Threading.DispatcherPriority.Input);
    }

    private void OnCloseQuickAddCourseOverlay(object? sender, PointerPressedEventArgs e)
    {
        QuickAddCourseOverlay.IsVisible = false;
        _editingCourseId = null;
        e.Handled = true;
    }

    private void OnCloseQuickAddCourseClick(object? sender, RoutedEventArgs e)
    {
        QuickAddCourseOverlay.IsVisible = false;
        _editingCourseId = null;
    }

    private void OnQuickAddStartPeriodChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue is decimal start && QuickAddEndPeriodBox is not null
            && (QuickAddEndPeriodBox.Value ?? 0) < start)
        {
            QuickAddEndPeriodBox.Value = start;
        }
    }

    private void OnQuickAddStartWeekChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue is decimal start && QuickAddEndWeekBox is not null
            && (QuickAddEndWeekBox.Value ?? 0) < start)
        {
            QuickAddEndWeekBox.Value = start;
        }
    }

    private void OnQuickAddInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnConfirmQuickAddCourseClick(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            QuickAddCourseOverlay.IsVisible = false;
        }
    }

    private async void OnConfirmQuickAddCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;

        var name = QuickAddNameBox.Text ?? string.Empty;
        var location = QuickAddLocationBox.Text;
        var teacher = QuickAddTeacherBox.Text;
        var note = QuickAddNoteBox.Text;
        var weekday = Math.Clamp(QuickAddWeekdayCombo.SelectedIndex + 1, 1, 7);
        var parity = QuickAddParityCombo.SelectedIndex switch
        {
            1 => WeekParity.Odd,
            2 => WeekParity.Even,
            _ => WeekParity.Every,
        };
        var startPeriod = (int)Math.Round(QuickAddStartPeriodBox.Value ?? 1m);
        var endPeriod = (int)Math.Round(QuickAddEndPeriodBox.Value ?? startPeriod);
        var startWeek = (int)Math.Round(QuickAddStartWeekBox.Value ?? 1m);
        var endWeek = (int)Math.Round(QuickAddEndWeekBox.Value ?? startWeek);

        try
        {
            var (ok, message) = string.IsNullOrWhiteSpace(_editingCourseId)
                ? await vm.QuickAddCourseAsync(
                    name, weekday, startPeriod, endPeriod, startWeek, endWeek, parity, location, teacher, note)
                : await vm.UpdateCourseAsync(
                    _editingCourseId, name, weekday, startPeriod, endPeriod, startWeek, endWeek, parity, location, teacher, note);
            if (!ok)
            {
                QuickAddErrorText.Text = message;
                QuickAddErrorText.IsVisible = true;
                return;
            }
            QuickAddCourseOverlay.IsVisible = false;
            _editingCourseId = null;
        }
        catch (Exception ex)
        {
            QuickAddErrorText.Text = string.IsNullOrWhiteSpace(_editingCourseId)
                ? $"添加课程失败：{ex.Message}"
                : $"保存课程失败：{ex.Message}";
            QuickAddErrorText.IsVisible = true;
        }
    }

    // ---------------- 删除课程二次确认轻弹窗 ----------------

    private void OnDeleteSelectedCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Timetable.SelectedBlock is not { } block) return;
        var model = block.Model;
        _pendingDeleteCourseId = model.Id;

        var dayLabel = Services.Timetable.WeekdayLabels[Math.Clamp(model.Weekday - 1, 0, 6)];
        var periodLabel = model.StartPeriod == model.EndPeriod
            ? $"第 {model.StartPeriod} 节"
            : $"第 {model.StartPeriod}-{model.EndPeriod} 节";
        var sameNameCount = vm.CountSameNameCoursesInTerm(model.Name);

        if (sameNameCount > 1)
        {
            DeleteCourseMessageText.Text =
                $"确定要删除「{model.Name}」（{dayLabel} {periodLabel}，{model.StartWeek}-{model.EndWeek} 周）吗？"
                + $"该课程在本学期共有 {sameNameCount} 个时段，可选择仅删除此时段或一次删除全部时段。";
            DeleteAllSameNameButton.Content = $"删除全部 {sameNameCount} 个时段";
            DeleteAllSameNameButton.IsVisible = true;
            DeleteSingleCourseButton.Content = "仅删此时段";
        }
        else
        {
            DeleteCourseMessageText.Text =
                $"确定要删除「{model.Name}」（{dayLabel} {periodLabel}，{model.StartWeek}-{model.EndWeek} 周）吗？删除后将自动同步到课表与提醒。";
            DeleteAllSameNameButton.IsVisible = false;
            DeleteSingleCourseButton.Content = "确认删除";
        }

        DeleteCourseOverlay.IsVisible = true;
    }

    private void OnCloseDeleteCourseOverlay(object? sender, PointerPressedEventArgs e)
    {
        DeleteCourseOverlay.IsVisible = false;
        _pendingDeleteCourseId = null;
        e.Handled = true;
    }

    private void OnCloseDeleteCourseClick(object? sender, RoutedEventArgs e)
    {
        DeleteCourseOverlay.IsVisible = false;
        _pendingDeleteCourseId = null;
    }

    private async void OnConfirmDeleteSingleCourseClick(object? sender, RoutedEventArgs e)
    {
        var id = _pendingDeleteCourseId;
        DeleteCourseOverlay.IsVisible = false;
        _pendingDeleteCourseId = null;
        if (Vm is not { } vm || string.IsNullOrWhiteSpace(id)) return;
        try { await vm.DeleteCourseAsync(id, deleteSameNameInTerm: false); }
        catch (Exception ex) { vm.SetTimetableStatus($"删除课程失败：{ex.Message}"); }
    }

    private async void OnConfirmDeleteAllSameNameClick(object? sender, RoutedEventArgs e)
    {
        var id = _pendingDeleteCourseId;
        DeleteCourseOverlay.IsVisible = false;
        _pendingDeleteCourseId = null;
        if (Vm is not { } vm || string.IsNullOrWhiteSpace(id)) return;
        try { await vm.DeleteCourseAsync(id, deleteSameNameInTerm: true); }
        catch (Exception ex) { vm.SetTimetableStatus($"删除课程失败：{ex.Message}"); }
    }

    // ---------------- 导入 / 导出菜单 ----------------

    private async void OnImportWakeUpClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入 WakeUp 课表",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("WakeUp 课表文件")
                    {
                        Patterns = ["*.wakeup_schedule", "*.json", "*.txt"],
                        MimeTypes = ["application/json", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync();
            await vm.ImportWakeUpScheduleAsync(text);
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导入 WakeUp 课表失败：{ex.Message}");
        }
    }

    private async void OnExportWakeUpClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        if (!top.StorageProvider.CanSave)
        {
            vm.SetTimetableStatus("当前平台不支持导出保存文件。");
            return;
        }
        try
        {
            var content = vm.ExportWakeUpScheduleText();
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出 WakeUp 课表",
                SuggestedFileName = $"{vm.ActiveTimetableName}.wakeup_schedule",
                DefaultExtension = "wakeup_schedule",
                FileTypeChoices =
                [
                    new FilePickerFileType("WakeUp 课表文件")
                    {
                        Patterns = ["*.wakeup_schedule"],
                        MimeTypes = ["application/json", "text/plain"],
                    },
                ],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(content);
            await writer.FlushAsync();
            vm.SetTimetableStatus($"已导出 WakeUp 课表到 {file.Name}。");
            vm.ShowToast("WakeUp 课表已导出");
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导出 WakeUp 课表失败：{ex.Message}");
        }
    }

    private async void OnImportIcsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入标准日历 (.ics)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("iCalendar 日历")
                    {
                        Patterns = ["*.ics"],
                        MimeTypes = ["text/calendar", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync();
            await vm.ImportIcsScheduleAsync(text);
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导入 ICS 日历失败：{ex.Message}");
        }
    }

    private async void OnExportIcsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        if (!top.StorageProvider.CanSave)
        {
            vm.SetTimetableStatus("当前平台不支持导出保存文件。");
            return;
        }
        try
        {
            var content = vm.ExportIcsScheduleText();
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出标准日历 (.ics)",
                SuggestedFileName = $"{vm.ActiveTimetableName}.ics",
                DefaultExtension = "ics",
                FileTypeChoices =
                [
                    new FilePickerFileType("iCalendar 日历")
                    {
                        Patterns = ["*.ics"],
                        MimeTypes = ["text/calendar"],
                    },
                ],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(content);
            await writer.FlushAsync();
            vm.SetTimetableStatus($"已导出标准日历到 {file.Name}（可直接导入系统日历）。");
            vm.ShowToast("ICS 日历已导出");
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导出 ICS 失败：{ex.Message}");
        }
    }

    private async void OnImportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入 CSV 课表 (.csv)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("CSV / 制表符课表文件")
                    {
                        Patterns = ["*.csv", "*.tsv", "*.txt"],
                        MimeTypes = ["text/csv", "text/comma-separated-values", "text/tab-separated-values", "text/plain", "*/*"],
                    },
                ],
            });
            if (picked.Count == 0 || picked[0] is not { } file) return;
            await using var stream = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var text = DecodeCsvText(ms.ToArray());
            await vm.ImportCsvScheduleAsync(text);
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导入 CSV 课表失败：{ex.Message}");
        }
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        if (!top.StorageProvider.CanSave)
        {
            vm.SetTimetableStatus("当前平台不支持导出保存文件。");
            return;
        }
        try
        {
            var content = vm.ExportCsvScheduleText();
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出 CSV 课表 (.csv)",
                SuggestedFileName = $"{vm.ActiveTimetableName}.csv",
                DefaultExtension = "csv",
                FileTypeChoices =
                [
                    new FilePickerFileType("CSV 课表文件")
                    {
                        Patterns = ["*.csv"],
                        MimeTypes = ["text/csv", "text/plain"],
                    },
                ],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            // 写入 UTF-8 BOM，确保 Windows Excel 直接双击打开中文不乱码
            await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            await writer.WriteAsync(content);
            await writer.FlushAsync();
            vm.SetTimetableStatus($"已导出 CSV 课表到 {file.Name}（可用 Excel 编辑后重新导入）。");
            vm.ShowToast("CSV 课表已导出");
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"导出 CSV 课表失败：{ex.Message}");
        }
    }

    private static string DecodeCsvText(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        // 优先严格 UTF-8（含 BOM）；若含非 UTF-8 字节（例如 Excel 另存为 GBK/ANSI），尝试系统本地编码回退。
        try
        {
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                return Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    // ---------------- 多课表与节假日调休菜单 ----------------

    private void OnMoreButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || Vm is not { } vm) return;
        var flyout = new MenuFlyout();
        PopulateTimetableAndOverrideMenu(flyout, vm);
        flyout.ShowAt(anchor);
    }

    private void OnMobileMenuButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || Vm is not { } vm) return;
        var flyout = new MenuFlyout();

        var quickAdd = new MenuItem { Header = "＋ 快速添加课程…" };
        quickAdd.Click += OnQuickAddCourseClick;
        flyout.Items.Add(quickAdd);
        flyout.Items.Add(new Separator());

        var jw = new MenuItem { Header = "按高校索引 / 教务网址导入（300+ 高校）" };
        jw.Click += OnImportClick;
        flyout.Items.Add(jw);

        var impCsv = new MenuItem { Header = "导入 CSV 课表 (.csv)…" };
        impCsv.Click += OnImportCsvClick;
        flyout.Items.Add(impCsv);

        flyout.Items.Add(new Separator());

        var expIcs = new MenuItem { Header = "导出标准日历 (.ics)…" };
        expIcs.Click += OnExportIcsClick;
        flyout.Items.Add(expIcs);

        var expWake = new MenuItem { Header = "导出 WakeUp 课表 (.wakeup_schedule)…" };
        expWake.Click += OnExportWakeUpClick;
        flyout.Items.Add(expWake);

        var expCsv = new MenuItem { Header = "导出 CSV 课表 (.csv)…" };
        expCsv.Click += OnExportCsvClick;
        flyout.Items.Add(expCsv);

        flyout.Items.Add(new Separator());
        PopulateTimetableAndOverrideMenu(flyout, vm);
        flyout.ShowAt(anchor);
    }

    private void PopulateTimetableAndOverrideMenu(MenuFlyout flyout, MainViewModel vm)
    {
        var activeId = vm.CurrentSchedule.ActiveTimetableId;
        foreach (var tt in vm.NamedTimetables)
        {
            var isCurrent = string.Equals(tt.Id, activeId, StringComparison.Ordinal);
            var item = new MenuItem
            {
                Header = isCurrent ? $"✓ {tt.Name}（当前）" : $"切换课表：{tt.Name}",
            };
            var targetId = tt.Id;
            item.Click += async (_, _) =>
            {
                try { await vm.SwitchTimetableAsync(targetId); }
                catch (Exception ex) { vm.SetTimetableStatus($"切换课表失败：{ex.Message}"); }
            };
            flyout.Items.Add(item);
        }

        var addTt = new MenuItem { Header = "＋ 新建空白课表…" };
        addTt.Click += (_, _) =>
        {
            NewTimetableNameBox.Text = string.Empty;
            NewTimetableOverlay.IsVisible = true;
        };
        flyout.Items.Add(addTt);

        if (vm.HasMultipleTimetables)
        {
            var delTt = new MenuItem { Header = $"删除当前课表（{vm.ActiveTimetableName}）" };
            delTt.Click += async (_, _) =>
            {
                try { await vm.DeleteTimetableAsync(activeId); }
                catch (Exception ex) { vm.SetTimetableStatus($"删除课表失败：{ex.Message}"); }
            };
            flyout.Items.Add(delTt);
        }

        flyout.Items.Add(new Separator());

        var swapItem = new MenuItem { Header = "节假日按日调休 / 停课管理…" };
        swapItem.Click += (_, _) =>
        {
            SwapDateBox.Text = DateTime.Today.ToString("yyyy-MM-dd");
            SwapTargetCombo.SelectedIndex = 0;
            SwapNoteBox.Text = string.Empty;
            SwapOverrideOverlay.IsVisible = true;
        };
        flyout.Items.Add(swapItem);
    }

    // ---------------- 新建课表 / 调休轻弹窗事件 ----------------

    private void OnCloseNewTimetableOverlay(object? sender, PointerPressedEventArgs e)
    {
        NewTimetableOverlay.IsVisible = false;
        e.Handled = true;
    }

    private void OnCloseNewTimetableOverlayClick(object? sender, RoutedEventArgs e) =>
        NewTimetableOverlay.IsVisible = false;

    private async void OnConfirmCreateTimetableClick(object? sender, RoutedEventArgs e)
    {
        NewTimetableOverlay.IsVisible = false;
        if (Vm is not { } vm) return;
        try { await vm.CreateTimetableAsync(NewTimetableNameBox.Text ?? string.Empty); }
        catch (Exception ex) { vm.SetTimetableStatus($"新建课表失败：{ex.Message}"); }
    }

    private void OnCloseSwapOverlay(object? sender, PointerPressedEventArgs e)
    {
        SwapOverrideOverlay.IsVisible = false;
        e.Handled = true;
    }

    private void OnCloseSwapOverlayClick(object? sender, RoutedEventArgs e) =>
        SwapOverrideOverlay.IsVisible = false;

    private async void OnConfirmSwapOverrideClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var date = (SwapDateBox.Text ?? string.Empty).Trim();
        var subWeekday = Math.Clamp(SwapTargetCombo.SelectedIndex, 0, 7);
        var note = SwapNoteBox.Text;
        try
        {
            await vm.AddWeekdaySwapOverrideAsync(date, subWeekday, note);
            SwapOverrideOverlay.IsVisible = false;
        }
        catch (Exception ex)
        {
            vm.SetTimetableStatus($"保存调休失败：{ex.Message}");
        }
    }

    private async void OnRemoveOverrideItemClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: ScheduleOverride ov }) return;
        try { await vm.RemoveOverrideAsync(ov.Id); }
        catch (Exception ex) { vm.SetTimetableStatus($"撤销调休失败：{ex.Message}"); }
    }

    // ---------------- 课程详情快操作：自定义配色 / 本次停课 ----------------

    private async void OnCourseColorSwatchClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Timetable.SelectedBlock is not { } block) return;
        if (sender is not Control { Tag: string hex }) return;
        try { await vm.SetCourseColorAsync(block.Model.Name, hex); }
        catch (Exception ex) { vm.SetTimetableStatus($"修改课程颜色失败：{ex.Message}"); }
    }

    private async void OnCourseColorResetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Timetable.SelectedBlock is not { } block) return;
        try { await vm.SetCourseColorAsync(block.Model.Name, null); }
        catch (Exception ex) { vm.SetTimetableStatus($"恢复课程颜色失败：{ex.Message}"); }
    }

    private async void OnCancelSingleCourseClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.Timetable.SelectedBlock is not { } block) return;
        if (string.IsNullOrWhiteSpace(block.BlockDate)) return;
        try { await vm.CancelCourseOnDateAsync(block.BlockDate, block.Model.Id, block.Model.Name); }
        catch (Exception ex) { vm.SetTimetableStatus($"单次停课失败：{ex.Message}"); }
    }
}
