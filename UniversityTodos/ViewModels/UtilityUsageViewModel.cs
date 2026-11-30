using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace UniversityTodos.ViewModels;

public sealed class UtilityUsageViewModel : ViewModelBase
{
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

    public ObservableCollection<UtilityWeeklyUsagePoint> WeeklyPoints { get; } = [];

    private void Rebuild()
    {
        var today = DateTimeOffset.Now.LocalDateTime.Date;
        var values = Enumerable.Range(0, 7)
            .Select(offset => today.AddDays(offset - 6))
            .Select(date => (Date: date, Electricity: _electricity.GetDailyUsage(date), Water: _water.GetDailyUsage(date)))
            .ToList();
        var electricityMax = values.Select(v => v.Electricity ?? 0).DefaultIfEmpty(0).Max();
        var waterMax = values.Select(v => v.Water ?? 0).DefaultIfEmpty(0).Max();

        WeeklyPoints.Clear();
        foreach (var value in values)
        {
            WeeklyPoints.Add(new UtilityWeeklyUsagePoint(
                value.Date, value.Electricity, value.Water, electricityMax, waterMax));
        }
    }
}

public sealed class UtilityWeeklyUsagePoint
{
    public UtilityWeeklyUsagePoint(
        DateTime date, double? electricity, double? water, double electricityMax, double waterMax)
    {
        DayLabel = date.ToString("MM-dd");
        Electricity = electricity;
        Water = water;
        ElectricityPercent = electricity is { } e && electricityMax > 0 ? e / electricityMax * 100 : 0;
        WaterPercent = water is { } w && waterMax > 0 ? w / waterMax * 100 : 0;
    }

    public string DayLabel { get; }
    public double? Electricity { get; }
    public double? Water { get; }
    public double ElectricityPercent { get; }
    public double WaterPercent { get; }
    public string ElectricityText => Electricity is { } value ? value.ToString("0.##") : "—";
    public string WaterText => Water is { } value ? value.ToString("0.##") : "—";
    public string ElectricityTip => Electricity is { } value ? $"电 {value:0.##} 度" : "暂无可计算的电量差值";
    public string WaterTip => Water is { } value ? $"水 {value:0.##} m³（账期日均估算）" : "当天没有账单覆盖";
}
