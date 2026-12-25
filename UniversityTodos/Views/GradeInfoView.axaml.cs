using Avalonia.Controls;
using Avalonia.Interactivity;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Views;

public partial class GradeInfoView : UserControl
{
    public GradeInfoView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateKpiColumns();
    }

    private void UpdateKpiColumns()
    {
        var cols = Bounds.Width >= 580 ? 3 : 2;
        if (GradeKpiGrid.Columns != cols)
            GradeKpiGrid.Columns = cols;
    }

    private void OnImportClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.OpenGradeInfoImport();
    }
}
