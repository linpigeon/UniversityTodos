using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>首次启动与随时可重看的 5 步新手向导浮层（桌面与移动端共用，支持 Esc 与方向键切步及丝滑步骤切换动效）。</summary>
public partial class OnboardingOverlayView : UserControl
{
    private MainViewModel? _hookedVm;
    private int _lastStepIndex = -1;

    public OnboardingOverlayView()
    {
        InitializeComponent();
        KeyDown += OnOverlayKeyDown;
        DataContextChanged += (_, _) => AttachVm();
        AttachVm();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachVm();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachVm();
    }

    private void AttachVm()
    {
        DetachVm();
        if (Vm is not { } vm) return;
        _hookedVm = vm;
        _lastStepIndex = vm.OnboardingStepIndex;
        vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void DetachVm()
    {
        if (_hookedVm is null) return;
        _hookedVm.PropertyChanged -= OnVmPropertyChanged;
        _hookedVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_hookedVm is not { } vm) return;

        if (e.PropertyName == nameof(MainViewModel.OnboardingOpen))
        {
            _lastStepIndex = vm.OnboardingStepIndex;
            if (vm.OnboardingOpen && IsLoaded)
                ViewMotionHelper.PlayEntrance(OnboardingCard, offsetX: 0, offsetY: 14, durationMs: 210);
        }
        else if (e.PropertyName == nameof(MainViewModel.OnboardingStepIndex))
        {
            var prev = _lastStepIndex;
            var next = vm.OnboardingStepIndex;
            _lastStepIndex = next;
            if (vm.OnboardingOpen && IsLoaded && prev >= 0 && prev != next)
            {
                var offsetX = next > prev ? 20.0 : -20.0;
                OnboardingBodyScroller.Offset = new Vector(0, 0);
                ViewMotionHelper.PlayEntrance(OnboardingHeaderGrid, offsetX: offsetX * 0.6, offsetY: 0, durationMs: 185);
                ViewMotionHelper.PlayEntrance(OnboardingBodyScroller, offsetX: offsetX, offsetY: 0, durationMs: 200);
            }
        }
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { OnboardingOpen: true } vm) return;
        switch (e.Key)
        {
            case Key.Escape:
                vm.CloseOnboarding();
                e.Handled = true;
                break;
            case Key.Right:
                vm.OnboardingNext();
                e.Handled = true;
                break;
            case Key.Left:
                vm.OnboardingPrevious();
                e.Handled = true;
                break;
        }
    }

    private void OnStep0Click(object? sender, RoutedEventArgs e) => Vm?.OnboardingGoToStep(0);
    private void OnStep1Click(object? sender, RoutedEventArgs e) => Vm?.OnboardingGoToStep(1);
    private void OnStep2Click(object? sender, RoutedEventArgs e) => Vm?.OnboardingGoToStep(2);
    private void OnStep3Click(object? sender, RoutedEventArgs e) => Vm?.OnboardingGoToStep(3);
    private void OnStep4Click(object? sender, RoutedEventArgs e) => Vm?.OnboardingGoToStep(4);
}
