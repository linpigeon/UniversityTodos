using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;

namespace UniversityTodos.ViewModels;

/// <summary>
/// 「我的一天」顶部可自定义 Bento 卡片的展示模型。
/// </summary>
public sealed partial class OverviewCardViewModel : ViewModelBase
{
    public OverviewCardViewModel(OverviewCardConfig config)
    {
        Config = config;
        Id = config.Id;
        Kind = config.Kind;
        Title = config.Title;
    }

    public OverviewCardConfig Config { get; }
    public string Id { get; }
    public string Kind { get; }
    public bool IsCustom => Kind == OverviewCardConfig.KindCustom;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _glyph = "\uF0AE";

    [ObservableProperty]
    private string _primaryValue = "—";

    [ObservableProperty]
    private string _unit = string.Empty;

    [ObservableProperty]
    private string _secondaryValue = string.Empty;

    [ObservableProperty]
    private string _secondaryUnit = string.Empty;

    [ObservableProperty]
    private bool _showProgressBar;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _subtitle = string.Empty;

    [ObservableProperty]
    private string _tagText = string.Empty;

    [ObservableProperty]
    private bool _isWarning;

    [ObservableProperty]
    private bool _isSuccess;

    [ObservableProperty]
    private bool _isInteractive = true;

    public bool HasUnit => !string.IsNullOrWhiteSpace(Unit);
    public bool HasSecondaryMetric => !string.IsNullOrWhiteSpace(SecondaryValue);
    public bool HasSecondaryUnit => !string.IsNullOrWhiteSpace(SecondaryUnit);
    public bool HasTag => !string.IsNullOrWhiteSpace(TagText);
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    partial void OnUnitChanged(string value) => OnPropertyChanged(nameof(HasUnit));
    partial void OnSecondaryValueChanged(string value) => OnPropertyChanged(nameof(HasSecondaryMetric));
    partial void OnSecondaryUnitChanged(string value) => OnPropertyChanged(nameof(HasSecondaryUnit));
    partial void OnTagTextChanged(string value) => OnPropertyChanged(nameof(HasTag));
    partial void OnSubtitleChanged(string value) => OnPropertyChanged(nameof(HasSubtitle));
}
