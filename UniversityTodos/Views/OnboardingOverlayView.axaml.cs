using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

/// <summary>首次启动与随时可重看的 5 步新手向导浮层（桌面与移动端共用，支持 Esc 与方向键切步）。</summary>
public partial class OnboardingOverlayView : UserControl
{
    public OnboardingOverlayView()
    {
        InitializeComponent();
        KeyDown += OnOverlayKeyDown;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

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
