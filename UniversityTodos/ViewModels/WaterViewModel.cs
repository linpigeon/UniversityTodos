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

public sealed partial class WaterViewModel : ViewModelBase
{
    private readonly WaterCacheStore _store;

    public event Action? BillsChanged;

    public WaterViewModel(WaterCacheStore? store = null)
    {
        _store = store ?? new WaterCacheStore();
    }

    [ObservableProperty]
    private ObservableCollection<WaterBill> _latestBills = [];

    [ObservableProperty]
    private DateTimeOffset? _lastUpdated;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = "点击「查询水费」，通过统一身份认证后读取本学期账单";

    [ObservableProperty]
    private ObservableCollection<WaterBill> _historyBills = [];

    [ObservableProperty]
    private ObservableCollection<WaterMonthlySummary> _monthlyHistoryGroups = [];

    [ObservableProperty]
    private bool _showHistory;

    public bool HasData => LatestBills.Count > 0;
    public bool HasHistoryBills => MonthlyHistoryGroups.Count > 0;
    public bool ShowHistoryBills => ShowHistory && HasHistoryBills;
    public bool ShowHistoryEmptyHint => ShowHistory && !HasHistoryBills;
    public string HistoryCountText => MonthlyHistoryGroups.Count > 0
        ? $"共 {MonthlyHistoryGroups.Count} 个月 · {HistoryBills.Count} 条明细"
        : "暂无往期月份";
    public string PeriodText => LatestBills.Count == 0
        ? "暂无账期"
        : $"本学期 {LatestBills.Count} 条账单";
    public string RoomText => LatestBills.Count == 0 ? "" : $"房间 {LatestBills[0].RoomNumber}";
    public double TotalFee => LatestBills.Sum(b => b.Fee);
    public double TotalUsage => LatestBills.Sum(b => b.Usage);
    public double PerPersonTotalFee => Math.Round(TotalFee / WaterBill.DefaultShareCount, 2, MidpointRounding.AwayFromZero);
    public double PerPersonTotalUsage => Math.Round(TotalUsage / WaterBill.DefaultShareCount, 2, MidpointRounding.AwayFromZero);
    public string PerPersonSummaryText => $"4人均摊 · 人均 ¥ {PerPersonTotalFee:F2}（{PerPersonTotalUsage:0.##} m³）";
    public string LastUpdatedText => LastUpdated is { } time
        ? $"更新于 {time:MM-dd HH:mm}"
        : "尚未更新";

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var cache = await _store.LoadAsync(ct).ConfigureAwait(true);
        var semesterStart = Services.Timetable.ParseDate(AppSettings.Current.TermStartDate);
        var cachedBills = cache.LatestBills.Concat(cache.HistoryBills).ToList();
        var (latestBills, historyBills) = WaterService.SplitCurrentAndHistory(
            cachedBills, semesterStart, semesterEnd: null);
        ApplyBills(latestBills, cache.SyncedAt);
        ApplyHistoryBills(historyBills, cache.SyncedAt);
        if (HasData || HasHistoryBills) StatusMessage = "显示本地水费缓存，可点击查询更新";
    }

    public async Task SaveAsync(
        IReadOnlyList<WaterBill> bills, CancellationToken ct = default, bool includeHistory = false)
    {
        var now = DateTimeOffset.Now;
        var semesterStart = Services.Timetable.ParseDate(AppSettings.Current.TermStartDate);
        var (latestBills, incomingHistory) = WaterService.SplitCurrentAndHistory(
            bills, semesterStart, semesterEnd: null);
        var cachedHistory = WaterService.FilterHistoryBySemester(
            HistoryBills.Concat(latestBills).ToList(), semesterStart);
        var historyBills = includeHistory
            ? WaterService.MergeBills(incomingHistory.Concat(cachedHistory)).ToList()
            : cachedHistory.ToList();
        await _store.SaveAsync(new WaterCacheFile
        {
            LatestBills = latestBills,
            HistoryBills = historyBills,
            SyncedAt = now
        }, ct).ConfigureAwait(true);
        ApplyBills(latestBills, now);
        ApplyHistoryBills(historyBills, now);
    }

    public void ApplyBills(IReadOnlyList<WaterBill> bills, DateTimeOffset? updated)
    {
        LatestBills = new ObservableCollection<WaterBill>(bills);
        LastUpdated = updated;
        OnPropertyChanged(nameof(HasData));
        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(RoomText));
        OnPropertyChanged(nameof(TotalFee));
        OnPropertyChanged(nameof(TotalUsage));
        OnPropertyChanged(nameof(PerPersonTotalFee));
        OnPropertyChanged(nameof(PerPersonTotalUsage));
        OnPropertyChanged(nameof(PerPersonSummaryText));
        BillsChanged?.Invoke();
    }

    public void ApplyHistoryBills(IReadOnlyList<WaterBill> bills, DateTimeOffset? updated)
    {
        var merged = WaterService.MergeBills(bills);
        HistoryBills = new ObservableCollection<WaterBill>(merged);
        MonthlyHistoryGroups = new ObservableCollection<WaterMonthlySummary>(WaterService.GroupByMonth(merged));
        LastUpdated = updated;
        OnPropertyChanged(nameof(HasHistoryBills));
        OnPropertyChanged(nameof(ShowHistoryBills));
        OnPropertyChanged(nameof(ShowHistoryEmptyHint));
        OnPropertyChanged(nameof(HistoryCountText));
        BillsChanged?.Invoke();
    }

    internal double? GetDailyUsage(DateTime date)
    {
        var day = DateOnly.FromDateTime(date);
        double total = 0;
        var found = false;
        foreach (var bill in LatestBills.Concat(HistoryBills))
        {
            if (!DateOnly.TryParse(bill.StartDate, out var start)
                || !DateOnly.TryParse(bill.EndDate, out var end)
                || day < start || day > end) continue;
            var days = (end.DayNumber - start.DayNumber) + 1;
            if (days <= 0 || !double.IsFinite(bill.Usage)) continue;
            total += bill.Usage / days;
            found = true;
        }
        return found ? total : null;
    }

    /// <summary>
    /// 按水费账单归属月份（读表结束日所在年月）直接汇总当月用水量，避免跨月抄表按天均摊导致失真。
    /// </summary>
    internal double? GetMonthlyUsage(int year, int month, DateTime today)
    {
        var allBills = WaterService.MergeBills(LatestBills.Concat(HistoryBills));
        double total = 0;
        var found = false;
        foreach (var bill in allBills)
        {
            if (WaterService.ResolveBillMonth(bill) is not { } m || m.Year != year || m.Month != month)
                continue;
            if (!double.IsFinite(bill.Usage)) continue;
            total += bill.Usage;
            found = true;
        }
        return found ? Math.Round(total, 2) : null;
    }

    partial void OnShowHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHistoryBills));
        OnPropertyChanged(nameof(ShowHistoryEmptyHint));
    }

    partial void OnLastUpdatedChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(LastUpdatedText));
}
