using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public sealed class GradeListItemViewModel
{
    public GradeListItemViewModel(GradeInfo item)
    {
        CourseName = item.CourseName;
        CourseCodeText = string.IsNullOrWhiteSpace(item.CourseCode) ? "" : $"课程代码 {item.CourseCode}";
        GradeText = string.IsNullOrWhiteSpace(item.GradeText) ? "暂无成绩" : item.GradeText;
        PercentScoreText = item.PercentScore is { } score ? $"{score:0.##} 分" : GradeText;
        ShowSubGradeText = item.PercentScore is { } numericScore
                           && !string.IsNullOrWhiteSpace(item.GradeText)
                           && !string.Equals(item.GradeText.Trim(), numericScore.ToString("0.##"), StringComparison.OrdinalIgnoreCase)
                           && !string.Equals(item.GradeText.Trim(), PercentScoreText, StringComparison.OrdinalIgnoreCase);
        CreditsText = $"{item.Credits:0.##} 学分";
        GradePointText = $"绩点 {item.GradePoint:0.00}";
        CreditPointText = $"学分绩点 {item.CreditPoint:0.##}";
        CourseNatureText = item.CourseNature;
        AssessmentText = string.IsNullOrWhiteSpace(item.Assessment) ? "考核方式未注明" : item.Assessment;
        TeacherText = string.IsNullOrWhiteSpace(item.Teacher) ? "" : $"教师 {item.Teacher}";
        CollegeText = item.College;
        IsVoid = item.IsVoid;
        IsLowGrade = item.PercentScore is < 60 || item.GradePoint <= 0;

        CreditSummaryLine = $"{CreditsText} · {GradePointText} · {CreditPointText}";
        var metaParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(CollegeText)) metaParts.Add(CollegeText);
        if (!string.IsNullOrWhiteSpace(TeacherText)) metaParts.Add(TeacherText);
        if (!string.IsNullOrWhiteSpace(CourseCodeText)) metaParts.Add(CourseCodeText);
        MetaDetailLine = string.Join(" · ", metaParts);
        HasMetaDetailLine = metaParts.Count > 0;
    }

    public string CourseName { get; }
    public string CourseCodeText { get; }
    public string GradeText { get; }
    public string PercentScoreText { get; }
    public bool ShowSubGradeText { get; }
    public string CreditsText { get; }
    public string GradePointText { get; }
    public string CreditPointText { get; }
    public string CreditSummaryLine { get; }
    public string MetaDetailLine { get; }
    public bool HasMetaDetailLine { get; }
    public string CourseNatureText { get; }
    public string AssessmentText { get; }
    public string TeacherText { get; }
    public string CollegeText { get; }
    public bool IsVoid { get; }
    public bool IsLowGrade { get; }
}

public sealed partial class GradeInfoViewModel : ViewModelBase
{
    private readonly GradeCacheStore _store;
    private List<GradeInfo> _allGrades = [];

    public GradeInfoViewModel(GradeCacheStore? store = null)
    {
        _store = store ?? new GradeCacheStore();
        var term = AppSettings.ResolveDisplayTerm(AppSettings.Current.Term);
        _academicYear = term / 100;
        _semesterIndex = Math.Clamp(term % 100 - 1, 0, 2);
    }

    [ObservableProperty]
    private ObservableCollection<GradeListItemViewModel> _items = [];

    [ObservableProperty]
    private int _academicYear;

    [ObservableProperty]
    private int _semesterIndex;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = "选择学期后，从教务系统获取成绩与学分";

    [ObservableProperty]
    private DateTimeOffset? _lastUpdated;

    [ObservableProperty]
    private AcademicStats _stats = new();

    private double? _termWeightedGradePoint;
    private double? _termAverageScore;
    private double _termEarnedCredits;

    public int Semester => SemesterIndex + 1;
    public bool HasItems => Items.Count > 0;
    public bool ShowEmpty => !IsLoading && !HasItems;
    public string TermText => $"{AcademicYear}-{AcademicYear + 1} 学年第 {Semester} 学期";
    public string CountText => $"{Items.Count} 门";
    public string MinimumGraduationCreditsText => $"{Stats.MinimumGraduationCredits:0.##} 学分";
    public string PlannedCourseCountText => $"{Stats.PlannedCourseCount} 门";
    public string EarnedCreditsText => $"{Stats.EarnedCredits:0.##} 学分";
    public string EarnedCreditsValueText => $"{Stats.EarnedCredits:0.##}";
    public string GraduationTargetSlashText => Stats.MinimumGraduationCredits > 0
        ? $" / {Stats.MinimumGraduationCredits:0.##}"
        : string.Empty;
    public double CreditProgressPercent => Stats.MinimumGraduationCredits > 0
        ? Math.Clamp(Stats.EarnedCredits / Stats.MinimumGraduationCredits * 100.0, 0, 100)
        : 0;
    public string CreditProgressFooterText => Stats.MinimumGraduationCredits > 0
        ? $"距毕业还差 {Math.Max(0, Stats.MinimumGraduationCredits - Stats.EarnedCredits):0.##} 学分"
        : $"最低毕业学分 {Stats.MinimumGraduationCredits:0.##}";
    public string PlanSummaryFooterText => Stats.MinimumGraduationCredits > 0
        ? $"计划 {Stats.PlannedCourseCount} 门 · {CreditProgressPercent:0}%"
        : $"计划 {Stats.PlannedCourseCount} 门";
    public string WeightedGradePointText => Stats.WeightedGradePoint.ToString("0.00");
    public string AverageScoreValueText => $"{Stats.AverageScore:0.##}";
    public string AverageScoreText => $"{Stats.AverageScore:0.##} 分";
    public string TermWeightedGradePointText => _termWeightedGradePoint is { } gp ? gp.ToString("0.00") : "—";
    public string TermAverageScoreValueText => _termAverageScore is { } sc ? $"{sc:0.##}" : "—";
    public bool HasTermAverageScore => _termAverageScore.HasValue;
    public string OverallWeightedGradePointSubText => Stats.WeightedGradePoint > 0
        ? $"累计 {Stats.WeightedGradePoint:0.00}"
        : string.Empty;
    public string OverallAverageScoreSubText => Stats.AverageScore > 0
        ? $"累计 {Stats.AverageScore:0.##} 分"
        : string.Empty;
    public string TermEarnedCreditsSubText => HasItems
        ? $"本学期 {_termEarnedCredits:0.##} 学分"
        : string.Empty;
    public string RemainingCreditsText => $"{Math.Max(0, Stats.MinimumGraduationCredits - Stats.EarnedCredits):0.##} 学分";
    public string LastUpdatedText => LastUpdated is { } time
        ? $"最近获取于 {time:MM-dd HH:mm}"
        : "尚未获取";

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var cache = await _store.LoadAsync(ct).ConfigureAwait(true);
        if (cache.LastAcademicYear is >= 2000 and <= 2100
            && cache.LastSemester is >= 1 and <= 3)
        {
            AcademicYear = cache.LastAcademicYear.Value;
            SemesterIndex = cache.LastSemester.Value - 1;
        }
        else if (cache.Grades
                 .OrderBy(item => item.AcademicYear)
                 .ThenBy(item => item.Semester)
                 .LastOrDefault() is { } last)
        {
            AcademicYear = last.AcademicYear;
            SemesterIndex = Math.Clamp(last.Semester - 1, 0, 2);
        }
        _allGrades = cache.Grades;
        Stats = cache.Stats;
        LastUpdated = cache.SyncedAt;
        ApplyFilter();
        if (HasItems) StatusMessage = "显示本地成绩缓存，可从教务系统更新";
    }

    public async Task SaveAsync(
        IReadOnlyList<GradeInfo> grades, AcademicStats stats, CancellationToken ct = default)
    {
        var now = DateTimeOffset.Now;
        var updated = _allGrades
            .Where(item => item.AcademicYear != AcademicYear || item.Semester != Semester)
            .Concat(grades)
            .ToList();
        await _store.SaveAsync(new GradeCacheFile
        {
            Grades = updated,
            Stats = stats,
            LastAcademicYear = AcademicYear,
            LastSemester = Semester,
            SyncedAt = now,
        }, ct).ConfigureAwait(true);
        _allGrades = updated;
        Stats = stats;
        LastUpdated = now;
        ApplyFilter();
    }

    public void ApplyItemsForCheck(IReadOnlyList<GradeInfo> grades, AcademicStats stats)
    {
        _allGrades = _allGrades
            .Where(item => item.AcademicYear != AcademicYear || item.Semester != Semester)
            .Concat(grades)
            .ToList();
        Stats = stats;
        LastUpdated = DateTimeOffset.Now;
        ApplyFilter();
    }

    partial void OnAcademicYearChanged(int value) => ApplyFilter();
    partial void OnSemesterIndexChanged(int value) => ApplyFilter();
    partial void OnStatsChanged(AcademicStats value)
    {
        OnPropertyChanged(nameof(MinimumGraduationCreditsText));
        OnPropertyChanged(nameof(PlannedCourseCountText));
        OnPropertyChanged(nameof(EarnedCreditsText));
        OnPropertyChanged(nameof(EarnedCreditsValueText));
        OnPropertyChanged(nameof(GraduationTargetSlashText));
        OnPropertyChanged(nameof(CreditProgressPercent));
        OnPropertyChanged(nameof(CreditProgressFooterText));
        OnPropertyChanged(nameof(PlanSummaryFooterText));
        OnPropertyChanged(nameof(WeightedGradePointText));
        OnPropertyChanged(nameof(AverageScoreValueText));
        OnPropertyChanged(nameof(AverageScoreText));
        OnPropertyChanged(nameof(OverallWeightedGradePointSubText));
        OnPropertyChanged(nameof(OverallAverageScoreSubText));
        OnPropertyChanged(nameof(RemainingCreditsText));
    }
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowEmpty));
    partial void OnLastUpdatedChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(LastUpdatedText));

    private void ApplyFilter()
    {
        var termGrades = _allGrades
            .Where(item => item.AcademicYear == AcademicYear && item.Semester == Semester)
            .OrderBy(item => item.CourseCode)
            .ToList();

        var valid = termGrades.Where(item => !item.IsVoid).ToList();
        var creditTotal = valid.Where(item => item.Credits > 0).Sum(item => item.Credits);
        var pointTotal = valid.Where(item => item.Credits > 0)
            .Sum(item => item.CreditPoint > 0 ? item.CreditPoint : item.Credits * item.GradePoint);
        var percentages = valid.Where(item => item.PercentScore.HasValue)
            .Select(item => item.PercentScore!.Value)
            .ToList();

        _termWeightedGradePoint = creditTotal > 0 ? Math.Round(pointTotal / creditTotal, 2) : null;
        _termAverageScore = percentages.Count > 0 ? Math.Round(percentages.Average(), 2) : null;
        _termEarnedCredits = Math.Round(
            valid.Where(item => item.GradePoint > 0 || item.PercentScore is >= 60).Sum(item => item.Credits), 2);

        Items = new ObservableCollection<GradeListItemViewModel>(
            termGrades.Select(item => new GradeListItemViewModel(item)));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(TermText));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(TermWeightedGradePointText));
        OnPropertyChanged(nameof(TermAverageScoreValueText));
        OnPropertyChanged(nameof(HasTermAverageScore));
        OnPropertyChanged(nameof(TermEarnedCreditsSubText));
        if (!IsLoading)
        {
            StatusMessage = HasItems
                ? $"显示 {TermText} 的 {Items.Count} 门课程成绩"
                : $"{TermText}暂无成绩缓存，请从教务获取";
        }
    }
}
