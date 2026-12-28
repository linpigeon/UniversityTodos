using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace UniversityTodos.ViewModels;

/// <summary>
/// 宿舍水电用量统计：同时提供「近 7 天（日用量）」与「近 6 个月（月用量）」垂直柱状图数据。
/// </summary>
public sealed partial class UtilityUsageViewModel : ViewModelBase
{
    private const double MaxBarHeight = 112;
    private const double MinPositiveBarHeight = 10;
    private const double EmptyBarHeight = 4;

    private readonly ElectricityViewModel _electricity;
    private readonly WaterViewModel _water;

    public UtilityUsageViewModel(ElectricityViewModel electricity, WaterViewModel water)
    {
        _electricity = electricity;
        _water = water;
        _electricity.UsageHistoryChanged += Rebuild;
        _water.BillsChanged += Rebuild;
        Rebuild();
    }

    /// <summary>近 7 天日用量数据点（兼容历史测试与日柱状图）。</summary>
    public ObservableCollection<UtilityWeeklyUsagePoint> WeeklyPoints { get; } = [];

    /// <summary>近 6 个月月用量数据点（月柱状图）。</summary>
    public ObservableCollection<UtilityWeeklyUsagePoint> MonthlyPoints { get; } = [];

    /// <summary>0 = 按天用量（近 7 天），1 = 按月用量（近 6 个月）。</summary>
    [ObservableProperty]
    private int _periodModeIndex;

    public bool IsDailyMode => PeriodModeIndex == 0;
    public bool IsMonthlyMode => PeriodModeIndex == 1;

    [ObservableProperty]
    private string _electricityDailySummary = "暂无数据";

    [ObservableProperty]
    private string _waterDailySummary = "暂无数据";

    [ObservableProperty]
    private string _electricityMonthlySummary = "暂无数据";

    [ObservableProperty]
    private string _waterMonthlySummary = "暂无数据";

    public string CurrentElectricitySummary => IsDailyMode ? ElectricityDailySummary : ElectricityMonthlySummary;
    public string CurrentWaterSummary => WaterMonthlySummary;
    public string ElectricityHighlightLegend => IsDailyMode ? "今日" : "本月";
    public string WaterHighlightLegend => "本月";
    public string PeriodSubtitle => IsDailyMode
        ? (_electricity.HasDirectDailyHistory
            ? "用电量支持按天 / 按月切换（完美水电每日抄表）；用水量按月抄表，固定按月统计"
            : "用电量支持按天 / 按月切换；用水量按月抄表，固定按月统计")
        : (_electricity.HasDirectDailyHistory
            ? "近 6 个月月度汇总（电费直连完美水电历史日报，水费按抄表月份归组）"
            : "近 6 个月月度汇总（水费按抄表月份归组，可开启往期水费补充历史月份）");
    public string ChartFootnote => _electricity.HasDirectDailyHistory
        ? "— 表示暂无数据；电费历史已直接拉取完美水电每日抄表记录，水费固定仅按月排列统计。"
        : "— 表示暂无数据；电费刷新后将自动尝试拉取完美水电历史日报，水费固定仅按月排列统计。";

    partial void OnPeriodModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsDailyMode));
        OnPropertyChanged(nameof(IsMonthlyMode));
        OnPropertyChanged(nameof(CurrentElectricitySummary));
        OnPropertyChanged(nameof(CurrentWaterSummary));
        OnPropertyChanged(nameof(ElectricityHighlightLegend));
        OnPropertyChanged(nameof(PeriodSubtitle));
    }

    public void SetDailyMode() => PeriodModeIndex = 0;
    public void SetMonthlyMode() => PeriodModeIndex = 1;

    private void Rebuild()
    {
        var today = DateTimeOffset.Now.LocalDateTime.Date;

        // ---- 1. 近 7 天日用量 ----
        var dailyValues = Enumerable.Range(0, 7)
            .Select(offset => today.AddDays(offset - 6))
            .Select(date => (
                Label: date.ToString("MM-dd"),
                FullLabel: date.ToString("yyyy-MM-dd"),
                IsCurrent: date == today,
                Electricity: _electricity.GetDailyUsage(date),
                Water: _water.GetDailyUsage(date)))
            .ToList();

        var dailyElecMax = dailyValues.Select(v => v.Electricity ?? 0).DefaultIfEmpty(0).Max();
        var dailyWaterMax = dailyValues.Select(v => v.Water ?? 0).DefaultIfEmpty(0).Max();

        WeeklyPoints.Clear();
        foreach (var v in dailyValues)
        {
            WeeklyPoints.Add(new UtilityWeeklyUsagePoint(
                v.Label, v.FullLabel, v.Electricity, v.Water, dailyElecMax, dailyWaterMax, isMonthly: false, isCurrent: v.IsCurrent));
        }

        var dailyElecList = dailyValues.Where(v => v.Electricity.HasValue).Select(v => v.Electricity!.Value).ToList();
        var dailyWaterList = dailyValues.Where(v => v.Water.HasValue).Select(v => v.Water!.Value).ToList();
        ElectricityDailySummary = dailyElecList.Count > 0
            ? $"7 日合计 {dailyElecList.Sum():0.##} 度 · 日均 {dailyElecList.Average():0.##} 度"
            : "暂无足够读数差值";
        WaterDailySummary = dailyWaterList.Count > 0
            ? $"7 日合计 {dailyWaterList.Sum():0.##} m³ · 日均 {dailyWaterList.Average():0.##} m³"
            : "近 7 日暂无水费账单覆盖";

        // ---- 2. 近 6 个月月用量 ----
        var thisMonth = new DateTime(today.Year, today.Month, 1);
        var monthlyValues = Enumerable.Range(0, 6)
            .Select(offset => thisMonth.AddMonths(offset - 5))
            .Select(monthStart => (
                Label: $"{monthStart.Month}月",
                FullLabel: monthStart.ToString("yyyy年MM月"),
                IsCurrent: monthStart == thisMonth,
                Electricity: _electricity.GetMonthlyUsage(monthStart.Year, monthStart.Month, today),
                Water: _water.GetMonthlyUsage(monthStart.Year, monthStart.Month, today)))
            .ToList();

        var monthlyElecMax = monthlyValues.Select(v => v.Electricity ?? 0).DefaultIfEmpty(0).Max();
        var monthlyWaterMax = monthlyValues.Select(v => v.Water ?? 0).DefaultIfEmpty(0).Max();

        MonthlyPoints.Clear();
        foreach (var v in monthlyValues)
        {
            MonthlyPoints.Add(new UtilityWeeklyUsagePoint(
                v.Label, v.FullLabel, v.Electricity, v.Water, monthlyElecMax, monthlyWaterMax, isMonthly: true, isCurrent: v.IsCurrent));
        }

        var monthlyElecList = monthlyValues.Where(v => v.Electricity.HasValue).Select(v => v.Electricity!.Value).ToList();
        var monthlyWaterList = monthlyValues.Where(v => v.Water.HasValue).Select(v => v.Water!.Value).ToList();
        ElectricityMonthlySummary = monthlyElecList.Count > 0
            ? $"近 6 月合计 {monthlyElecList.Sum():0.##} 度 · 峰值 {monthlyElecMax:0.##} 度"
            : "暂无月度电量记录";
        WaterMonthlySummary = monthlyWaterList.Count > 0
            ? $"近 6 月合计 {monthlyWaterList.Sum():0.##} m³ · 峰值 {monthlyWaterMax:0.##} m³"
            : "暂无月度水费账单记录";

        OnPropertyChanged(nameof(CurrentElectricitySummary));
        OnPropertyChanged(nameof(CurrentWaterSummary));
        OnPropertyChanged(nameof(ElectricityHighlightLegend));
        OnPropertyChanged(nameof(PeriodSubtitle));
        OnPropertyChanged(nameof(ChartFootnote));
    }

    internal static double ComputeBarHeight(double? value, double max)
    {
        if (value is not { } v || v <= 0 || max <= 0) return EmptyBarHeight;
        return Math.Clamp(v / max * MaxBarHeight, MinPositiveBarHeight, MaxBarHeight);
    }
}

public sealed class UtilityWeeklyUsagePoint
{
    public UtilityWeeklyUsagePoint(
        DateTime date, double? electricity, double? water, double electricityMax, double waterMax)
        : this(
            date.ToString("MM-dd"),
            date.ToString("yyyy-MM-dd"),
            electricity,
            water,
            electricityMax,
            waterMax,
            isMonthly: false,
            isCurrent: date.Date == DateTimeOffset.Now.LocalDateTime.Date)
    {
    }

    public UtilityWeeklyUsagePoint(
        string label,
        string fullLabel,
        double? electricity,
        double? water,
        double electricityMax,
        double waterMax,
        bool isMonthly,
        bool isCurrent = false)
    {
        DayLabel = label;
        FullLabel = fullLabel;
        Electricity = electricity;
        Water = water;
        ElectricityPercent = electricity is { } e && electricityMax > 0 ? e / electricityMax * 100 : 0;
        WaterPercent = water is { } w && waterMax > 0 ? w / waterMax * 100 : 0;
        ElectricityBarHeight = UtilityUsageViewModel.ComputeBarHeight(electricity, electricityMax);
        WaterBarHeight = UtilityUsageViewModel.ComputeBarHeight(water, waterMax);
        HasElectricity = electricity is > 0;
        HasWater = water is > 0;
        IsElectricityPeak = electricity is { } ev && ev > 0 && electricityMax > 0 && Math.Abs(ev - electricityMax) < 0.0001;
        IsWaterPeak = water is { } wv && wv > 0 && waterMax > 0 && Math.Abs(wv - waterMax) < 0.0001;
        IsCurrent = isCurrent;
        IsMonthly = isMonthly;
    }

    public string DayLabel { get; }
    public string FullLabel { get; }
    public bool IsMonthly { get; }
    public bool IsCurrent { get; }
    public double? Electricity { get; }
    public double? Water { get; }
    public double ElectricityPercent { get; }
    public double WaterPercent { get; }
    public double ElectricityBarHeight { get; }
    public double WaterBarHeight { get; }
    public bool HasElectricity { get; }
    public bool HasWater { get; }
    public bool IsElectricityPeak { get; }
    public bool IsWaterPeak { get; }
    public bool IsElectricityHighlighted => IsCurrent && HasElectricity;
    public bool IsWaterHighlighted => IsCurrent && HasWater;
    public string ElectricityText => Electricity is { } value ? (value >= 100 ? value.ToString("0.#") : value.ToString("0.##")) : "—";
    public string WaterText => Water is { } value ? (value >= 100 ? value.ToString("0.#") : value.ToString("0.##")) : "—";
    public string ElectricityTip => Electricity is { } value
        ? $"{FullLabel} · 用电 {value:0.##} 度"
        : $"{FullLabel} · 暂无可计算的电量差值";
    public string WaterTip => Water is { } value
        ? $"{FullLabel} · 用水 {value:0.##} m³（{(IsMonthly ? "月抄表账单合计" : "账期日均估算")}）"
        : $"{FullLabel} · 暂无水费账单记录";
}
