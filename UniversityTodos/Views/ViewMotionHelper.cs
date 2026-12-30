using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;

namespace UniversityTodos.Views;

/// <summary>
/// 轻量跨端动效辅助类（桌面端 Fluent 2 + 移动端 Material 3 统一手感）：
/// <list type="bullet">
///   <item><see cref="PlayEntrance"/>：仅驱动合成层友好的 <c>Opacity</c> + <c>TranslateTransform</c>，支持快速连点抢占取消，终态恒定可见不留半透明残影。</item>
///   <item><see cref="SmoothExpandProperty"/>：附加在 <c>Expander.settings-expander</c> 上，基于 <c>TopLevel.RequestAnimationFrame</c> 按屏幕刷新率同步展开/收起高度、透明度与微位移，结束后自动释放 <c>MaxHeight</c> 防止内部动态控件被裁切。</item>
/// </list>
/// </summary>
public sealed class ViewMotionHelper : AvaloniaObject
{
    private sealed class EntranceState
    {
        public int Generation;
    }

    private sealed class ExpanderMotionState
    {
        public Border? ContentBorder;
        public int Generation;
        public bool Hooked;
        public bool IsAnimating;
        public double CurrentHeight;
    }

    private static readonly ConditionalWeakTable<Visual, EntranceState> EntranceStates = new();
    private static readonly ConditionalWeakTable<Expander, ExpanderMotionState> ExpanderStates = new();

    public static readonly AttachedProperty<bool> SmoothExpandProperty =
        AvaloniaProperty.RegisterAttached<ViewMotionHelper, Expander, bool>("SmoothExpand");

    static ViewMotionHelper()
    {
        SmoothExpandProperty.Changed.AddClassHandler<Expander>(OnSmoothExpandChanged);
    }

    public static bool GetSmoothExpand(Expander element) => element.GetValue(SmoothExpandProperty);
    public static void SetSmoothExpand(Expander element, bool value) => element.SetValue(SmoothExpandProperty, value);

    /// <summary>
    /// 播放页面/视图入场动效（微位移 + 淡入，默认 190ms CubicEaseOut）。
    /// 仅在目标已可见且位于真实宿主窗口中时触发动画；离线渲染或未挂载时直接保持终态。
    /// </summary>
    public static void PlayEntrance(
        Visual? target,
        double offsetX = 0,
        double offsetY = 10,
        int durationMs = 190,
        double startOpacity = 0.0)
    {
        if (target is null) return;
        var state = EntranceStates.GetOrCreateValue(target);
        var gen = ++state.Generation;

        if (!target.IsVisible || TopLevel.GetTopLevel(target) is null)
        {
            ResetEntranceImmediate(target);
            return;
        }

        // 先无过渡设到起手姿态，下一渲染帧挂上 CubicEaseOut 过渡推向终态（与抽屉动画同一合成管线）。
        target.Transitions = null;
        var transform = new TranslateTransform(offsetX, offsetY);
        target.RenderTransform = transform;
        target.Opacity = Math.Clamp(startOpacity, 0, 1);

        var dur = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 80, 400));
        var fadeDur = TimeSpan.FromMilliseconds(Math.Max(80, durationMs - 20));

        Dispatcher.UIThread.Post(() =>
        {
            if (state.Generation != gen || !target.IsVisible) return;

            target.Transitions =
            [
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = fadeDur,
                    Easing = new CubicEaseOut(),
                }
            ];

            if (Math.Abs(offsetX) > 0.1 || Math.Abs(offsetY) > 0.1)
            {
                var tList = new Transitions();
                if (Math.Abs(offsetX) > 0.1)
                {
                    tList.Add(new DoubleTransition
                    {
                        Property = TranslateTransform.XProperty,
                        Duration = dur,
                        Easing = new CubicEaseOut(),
                    });
                }
                if (Math.Abs(offsetY) > 0.1)
                {
                    tList.Add(new DoubleTransition
                    {
                        Property = TranslateTransform.YProperty,
                        Duration = dur,
                        Easing = new CubicEaseOut(),
                    });
                }
                transform.Transitions = tList;
            }

            target.Opacity = 1;
            transform.X = 0;
            transform.Y = 0;
        }, DispatcherPriority.Render);
    }

    public static void ResetEntranceImmediate(Visual? target)
    {
        if (target is null) return;
        var state = EntranceStates.GetOrCreateValue(target);
        ++state.Generation;
        target.Transitions = null;
        target.Opacity = 1;
        if (target.RenderTransform is TranslateTransform t)
        {
            t.Transitions = null;
            t.X = 0;
            t.Y = 0;
        }
    }

    // ---------------- Expander 平滑展开 / 收起 ----------------

    private static void OnSmoothExpandChanged(Expander expander, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;

        var state = ExpanderStates.GetOrCreateValue(expander);
        if (state.Hooked) return;
        state.Hooked = true;

        expander.TemplateApplied += OnExpanderTemplateApplied;
        expander.PropertyChanged += OnExpanderPropertyChanged;
        expander.DetachedFromVisualTree += OnExpanderDetached;
    }

    private static void OnExpanderTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (sender is not Expander expander) return;
        var state = ExpanderStates.GetOrCreateValue(expander);
        state.ContentBorder = e.NameScope.Find<Border>("PART_ContentBorder");
        if (state.ContentBorder is { } border)
        {
            // 首次应用模板直接同步静态终态，不播动画，避免打开设置页时所有默认展开项齐刷刷闪动。
            ++state.Generation;
            state.IsAnimating = false;
            ApplyExpanderFinalState(border, expander.IsExpanded);
        }
    }

    private static void OnExpanderDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Expander expander) return;
        if (!ExpanderStates.TryGetValue(expander, out var state)) return;
        ++state.Generation;
        state.IsAnimating = false;
        if (state.ContentBorder is { } border)
            ApplyExpanderFinalState(border, expander.IsExpanded);
    }

    private static void OnExpanderPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Expander.IsExpandedProperty) return;
        if (sender is not Expander expander) return;
        if (!ExpanderStates.TryGetValue(expander, out var state) || state.ContentBorder is not { } border)
            return;

        var expanded = expander.IsExpanded;
        var topLevel = TopLevel.GetTopLevel(expander);
        if (!expander.IsLoaded || topLevel is null)
        {
            ++state.Generation;
            state.IsAnimating = false;
            ApplyExpanderFinalState(border, expanded);
            return;
        }

        AnimateExpander(expander, border, state, topLevel, expanded);
    }

    private static void AnimateExpander(
        Expander expander,
        Border border,
        ExpanderMotionState state,
        TopLevel topLevel,
        bool expanding)
    {
        var gen = ++state.Generation;

        var currentVisibleHeight = border.IsVisible
            ? (state.IsAnimating ? state.CurrentHeight : border.Bounds.Height)
            : 0.0;
        var currentOpacity = border.IsVisible ? border.Opacity : 0.0;

        double fromHeight;
        double toHeight;
        double fromOpacity;
        double toOpacity;
        double fromY;
        double toY;
        double durationMs;

        if (expanding)
        {
            border.IsVisible = true;
            border.MaxHeight = double.PositiveInfinity;

            var measureWidth = expander.Bounds.Width > 2
                ? Math.Max(1, expander.Bounds.Width - expander.BorderThickness.Left - expander.BorderThickness.Right)
                : double.PositiveInfinity;
            border.Measure(new Size(measureWidth, double.PositiveInfinity));
            var targetHeight = border.DesiredSize.Height;

            if (double.IsNaN(targetHeight) || double.IsInfinity(targetHeight) || targetHeight <= 1)
            {
                state.IsAnimating = false;
                ApplyExpanderFinalState(border, expanded: true);
                return;
            }

            fromHeight = Math.Clamp(currentVisibleHeight, 0, targetHeight);
            toHeight = targetHeight;
            fromOpacity = Math.Clamp(currentOpacity, 0, 1);
            toOpacity = 1.0;
            fromY = state.IsAnimating ? GetTranslateY(border) : -6.0;
            toY = 0.0;
            durationMs = 220.0;
        }
        else
        {
            if (!border.IsVisible || currentVisibleHeight <= 1)
            {
                state.IsAnimating = false;
                ApplyExpanderFinalState(border, expanded: false);
                return;
            }

            fromHeight = currentVisibleHeight;
            toHeight = 0.0;
            fromOpacity = Math.Clamp(currentOpacity, 0, 1);
            toOpacity = 0.0;
            fromY = GetTranslateY(border);
            toY = -4.0;
            durationMs = 180.0;
        }

        state.IsAnimating = true;
        state.CurrentHeight = fromHeight;

        var transform = border.RenderTransform as TranslateTransform ?? new TranslateTransform(0, fromY);
        transform.Transitions = null;
        border.RenderTransform = transform;
        border.MaxHeight = fromHeight;
        border.Opacity = fromOpacity;
        transform.Y = fromY;

        var sw = Stopwatch.StartNew();

        void Step(TimeSpan _)
        {
            if (state.Generation != gen) return;

            var rawT = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            // CubicEaseOut: 1 - (1 - t)^3
            var inv = 1.0 - rawT;
            var eased = 1.0 - (inv * inv * inv);

            var h = fromHeight + ((toHeight - fromHeight) * eased);
            state.CurrentHeight = h;
            border.MaxHeight = Math.Max(0, h);
            border.Opacity = fromOpacity + ((toOpacity - fromOpacity) * eased);
            transform.Y = fromY + ((toY - fromY) * eased);

            if (rawT < 1.0)
            {
                topLevel.RequestAnimationFrame(Step);
                return;
            }

            state.IsAnimating = false;
            ApplyExpanderFinalState(border, expanding);
        }

        topLevel.RequestAnimationFrame(Step);
    }

    private static double GetTranslateY(Visual v) =>
        v.RenderTransform is TranslateTransform t ? t.Y : 0.0;

    private static void ApplyExpanderFinalState(Border border, bool expanded)
    {
        border.IsVisible = expanded;
        border.MaxHeight = double.PositiveInfinity;
        border.Opacity = 1.0;
        if (border.RenderTransform is TranslateTransform t)
            t.Y = 0;
    }
}
