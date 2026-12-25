using System;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace UniversityTodos.Views;

/// <summary>移动端手势后的短距离位移动画，终值始终回到 0，不改变布局。</summary>
internal static class SwipeTransition
{
    public static void Play(Control target, double fromX, int durationMs = 180)
    {
        // 先不挂 Transitions 直接落到起始偏移，避免首帧画在 0 后又跳到 fromX 造成闪动。
        var transform = new TranslateTransform(fromX, 0);
        target.RenderTransform = transform;

        Dispatcher.UIThread.Post(() =>
        {
            // 若期间触发了新的滑移动画，放弃陈旧的回调。
            if (!ReferenceEquals(target.RenderTransform, transform)) return;
            transform.Transitions =
            [
                new DoubleTransition
                {
                    Property = TranslateTransform.XProperty,
                    Duration = TimeSpan.FromMilliseconds(durationMs),
                    Easing = new CubicEaseOut(),
                },
            ];
            transform.X = 0;
        }, DispatcherPriority.Render);
    }
}
