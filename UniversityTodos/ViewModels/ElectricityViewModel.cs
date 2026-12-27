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

public sealed partial class ElectricityViewModel : ViewModelBase
{
    private readonly IElectricityApi _api;
    private readonly ElectricityCacheStore _store;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private List<ElectricityUsageSnapshot> _usageSnapshots = [];
    private List<ElectricityDailyRecord> _dailyRecords = [];

    private const double DefaultLowBalanceThreshold = 20;

    public ElectricityViewModel(IElectricityApi? api = null, ElectricityCacheStore? store = null)
    {
        _api = api ?? new ElectricityApiClient();
        _store = store ?? new ElectricityCacheStore();
        _account = AppSettings.Current.ElectricityAccount;
        _lowBalanceThresholdInput = AppSettings.Current.ElectricityLowBalanceThreshold;
        _notifyLowBalance = AppSettings.Current.NotifyElectricityLowBalance;
    }

    public event Action<bool>? SettingsChanged;
    public event Action? UsageHistoryChanged;

    [ObservableProperty]
    private string _account;

    [ObservableProperty]
    private ObservableCollection<ElectricityRoom> _rooms = [];

    [ObservableProperty]
    private ElectricityRoom? _selectedRoom;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = "输入学号后查询宿舍电费";

    [ObservableProperty]
    private DateTimeOffset? _lastUpdated;

    [ObservableProperty]
    private double? _lowBalanceThresholdInput;

    [ObservableProperty]
    private bool _notifyLowBalance;

    public double LowBalanceThreshold => LowBalanceThresholdInput is { } value && double.IsFinite(value)
        ? Math.Clamp(value, 0, 100000)
        : DefaultLowBalanceThreshold;

    public bool HasRooms => Rooms.Count > 0;
    public bool HasMultipleRooms => Rooms.Count > 1;
    public bool HasSelectedRoom => SelectedRoom is not null;
    public bool SelectedRoomLowBalance => SelectedRoom is not null && SelectedRoom.Odd < LowBalanceThreshold;
    public string LastUpdatedText => LastUpdated is { } time
        ? $"更新于 {time:MM-dd HH:mm}"
        : "尚未更新";
    public string EmptyMessage => string.IsNullOrWhiteSpace(Account)
        ? "请先到「设置 → 通用 → 宿舍水电费」输入并保存完美校园学号。"
        : "还没有电费数据，点击右上角「立即刷新」查询。";
    public string SelectedRoomName => SelectedRoom?.RoomName ?? string.Empty;
    public string SelectedRoomOverviewName => SelectedRoom?.RoomName ?? "暂无电费数据";
    public string SelectedRoomStatusText => SelectedRoom?.StatusText ?? string.Empty;
    public string SelectedRoomOddText => SelectedRoom?.Odd.ToString("F2") ?? "待查询";
    public string SelectedRoomUseText => SelectedRoom is null ? "0.00 度" : $"{SelectedRoom.Use:F2} 度";
    public string SelectedRoomLowBalanceText => SelectedRoom is null
        ? string.Empty
        : $"电费提醒：{SelectedRoom.RoomName} 剩余电量已低于阈值，请及时充值。";

    public bool HasDirectDailyHistory => SelectedRoom is { } room
        && _dailyRecords.Any(r => r.RoomVerify == room.RoomVerify);

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var cache = await _store.LoadAsync(ct).ConfigureAwait(true);
        _usageSnapshots = cache.UsageSnapshots.Count > 0
            ? CaptureUsageSnapshots(cache.UsageSnapshots, [], DateTimeOffset.Now)
            : cache.SyncedAt is { } syncedAt
                ? CaptureUsageSnapshots([], cache.Rooms, syncedAt)
                : [];
        _dailyRecords = MergeDailyRecords(cache.DailyRecords, [], DateTimeOffset.Now);
        Rooms = new ObservableCollection<ElectricityRoom>(cache.Rooms);
        LastUpdated = cache.SyncedAt;
        SelectedRoom = Rooms.FirstOrDefault();
        StatusMessage = HasRooms ? "显示本地电费缓存，可点击刷新更新" : "输入学号后查询宿舍电费";
        OnPropertyChanged(nameof(HasRooms));
        OnPropertyChanged(nameof(HasDirectDailyHistory));
        UsageHistoryChanged?.Invoke();
    }

    private int _accountGeneration;
    private CancellationTokenSource? _activeRefreshCts;

    /// <summary>由云同步拉取配置后调用，将 AppSettings 中的水电配置同步回内存属性。</summary>
    public void SyncSettingsFromAppSettings()
    {
        var s = AppSettings.Current;
        if (!string.Equals(Account, s.ElectricityAccount, StringComparison.Ordinal))
            Account = s.ElectricityAccount;
        if (Math.Abs(LowBalanceThreshold - s.ElectricityLowBalanceThreshold) > 0.001)
            LowBalanceThresholdInput = s.ElectricityLowBalanceThreshold;
        if (NotifyLowBalance != s.NotifyElectricityLowBalance)
            NotifyLowBalance = s.NotifyElectricityLowBalance;
    }

    public async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        var account = Account.Trim();
        if (string.IsNullOrWhiteSpace(account))
        {
            StatusMessage = "请先输入并保存完美校园学号";
            return false;
        }
        if (!await _queryGate.WaitAsync(0, ct).ConfigureAwait(true)) return false;

        var generation = Volatile.Read(ref _accountGeneration);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Volatile.Write(ref _activeRefreshCts, linkedCts);
        var linkedToken = linkedCts.Token;

        try
        {
            IsLoading = true;
            StatusMessage = "正在查询宿舍电费…";
            var rooms = await _api.GetBoundRoomsAsync(account, linkedToken).ConfigureAwait(true);
            if (generation != Volatile.Read(ref _accountGeneration)) return false;
            if (rooms is null)
            {
                StatusMessage = _api is ElectricityApiClient { LastError: { } reason }
                    ? $"电费查询失败：{reason}，已保留上次数据"
                    : "电费查询失败，已保留上次数据，请稍后重试";
                return false;
            }
            if (rooms.Count == 0)
            {
                StatusMessage = "该学号没有绑定宿舍，已保留上次数据";
                return false;
            }

            var now = DateTimeOffset.Now;
            var today = DateOnly.FromDateTime(now.LocalDateTime.Date);
            var historyStart = new DateOnly(today.Year, today.Month, 1).AddMonths(-5);
            var fetchedDaily = new List<ElectricityDailyRecord>();
            foreach (var room in rooms)
            {
                try
                {
                    var roomHistory = await _api.GetDailyUsageHistoryAsync(
                        account, room.RoomVerify, historyStart, today, linkedToken).ConfigureAwait(true);
                    if (roomHistory is { Count: > 0 })
                        fetchedDaily.AddRange(roomHistory);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 历史电费接口失败不影响实时余额展示，静默保留本地缓存与快照差值。
                }
            }

            if (generation != Volatile.Read(ref _accountGeneration)) return false;

            var snapshots = CaptureUsageSnapshots(_usageSnapshots, rooms, now);
            var dailyRecords = MergeDailyRecords(_dailyRecords, fetchedDaily, now);
            await _store.SaveAsync(new ElectricityCacheFile
            {
                Rooms = rooms,
                UsageSnapshots = snapshots,
                DailyRecords = dailyRecords,
                SyncedAt = now
            }, linkedToken).ConfigureAwait(true);

            if (generation != Volatile.Read(ref _accountGeneration)) return false;

            var selectedId = SelectedRoom?.RoomVerify;
            _usageSnapshots = snapshots;
            _dailyRecords = dailyRecords;
            Rooms = new ObservableCollection<ElectricityRoom>(rooms);
            SelectedRoom = Rooms.FirstOrDefault(r => r.RoomVerify == selectedId) ?? Rooms[0];
            LastUpdated = now;
            StatusMessage = fetchedDaily.Count > 0
                ? $"已更新 {rooms.Count} 个宿舍的电费及 {fetchedDaily.Count} 天历史用电"
                : $"已更新 {rooms.Count} 个宿舍的电费";
            OnPropertyChanged(nameof(HasRooms));
            OnPropertyChanged(nameof(HasDirectDailyHistory));
            UsageHistoryChanged?.Invoke();
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "电费查询已取消";
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"电费查询失败：{ex.Message}，已保留上次数据";
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeRefreshCts, null, linkedCts);
            IsLoading = false;
            _queryGate.Release();
        }
    }

    internal static List<ElectricityUsageSnapshot> CaptureUsageSnapshots(
        IEnumerable<ElectricityUsageSnapshot> previous,
        IEnumerable<ElectricityRoom> rooms,
        DateTimeOffset now)
    {
        var current = rooms.Select(room => new ElectricityUsageSnapshot
        {
            RoomVerify = room.RoomVerify,
            RecordedAt = now,
            Use = room.Use,
        });
        var cutoff = now.Date.AddDays(-200);
        return previous.Concat(current)
            .Where(s => !string.IsNullOrWhiteSpace(s.RoomVerify)
                && double.IsFinite(s.Use) && s.RecordedAt >= cutoff)
            .GroupBy(s => (s.RoomVerify, s.RecordedAt.LocalDateTime.Date))
            .Select(group => group.OrderByDescending(s => s.RecordedAt).First())
            .OrderBy(s => s.RecordedAt)
            .ToList();
    }

    internal static List<ElectricityDailyRecord> MergeDailyRecords(
        IEnumerable<ElectricityDailyRecord> previous,
        IEnumerable<ElectricityDailyRecord> incoming,
        DateTimeOffset now)
    {
        var cutoff = DateOnly.FromDateTime(now.LocalDateTime.Date).AddDays(-220);
        var map = new Dictionary<(string RoomVerify, string Date), ElectricityDailyRecord>();
        foreach (var item in previous.Concat(incoming))
        {
            if (string.IsNullOrWhiteSpace(item.RoomVerify)
                || !DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date)
                || date < cutoff
                || !double.IsFinite(item.DayUse) || item.DayUse < 0)
                continue;
            map[(item.RoomVerify, item.Date)] = item;
        }
        return map.Values
            .OrderBy(r => r.RoomVerify, StringComparer.Ordinal)
            .ThenBy(r => r.Date, StringComparer.Ordinal)
            .ToList();
    }

    internal double? GetDailyUsage(DateTime date)
    {
        if (SelectedRoom is not { } room) return null;

        // 1. 优先使用完美水电 getstroomday 返回的官方每日精准抄表数据。
        var dateKey = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var direct = _dailyRecords.FirstOrDefault(r =>
            r.RoomVerify == room.RoomVerify && string.Equals(r.Date, dateKey, StringComparison.Ordinal));
        if (direct is not null && double.IsFinite(direct.DayUse) && direct.DayUse >= 0)
            return direct.DayUse;

        // 2. 当天尚未结算（23:30 抄表）时，用当前累计读数减去昨日结算累计读数作为今日实时用电。
        if (LastUpdated is { } updated && updated.LocalDateTime.Date == date.Date)
        {
            var prevDateKey = date.Date.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var prevDirect = _dailyRecords.FirstOrDefault(r =>
                r.RoomVerify == room.RoomVerify && string.Equals(r.Date, prevDateKey, StringComparison.Ordinal));
            if (prevDirect?.SumUse is { } prevSum && double.IsFinite(prevSum) && double.IsFinite(room.Use))
            {
                var diff = room.Use - prevSum;
                if (diff >= -0.0001 && diff < 1000)
                    return Math.Round(Math.Max(0, diff), 2);
            }
        }

        // 3. 回退本地查询读数快照差值估算。
        var snapshots = _usageSnapshots
            .Where(s => s.RoomVerify == room.RoomVerify)
            .OrderBy(s => s.RecordedAt)
            .ToList();
        var previous = snapshots.LastOrDefault(s => s.RecordedAt.LocalDateTime.Date < date.Date);
        var current = snapshots.FirstOrDefault(s => s.RecordedAt.LocalDateTime.Date >= date.Date);
        if (current is null || previous is null) return null;

        var days = (current.RecordedAt.LocalDateTime.Date - previous.RecordedAt.LocalDateTime.Date).Days;
        var usage = current.Use - previous.Use;
        if (days <= 0 || !double.IsFinite(usage) || usage < -0.0001) return null;
        return Math.Max(0, usage) / days;
    }

    internal double? GetMonthlyUsage(int year, int month, DateTime today)
    {
        var daysInMonth = DateTime.DaysInMonth(year, month);
        var lastDay = year == today.Year && month == today.Month
            ? Math.Min(daysInMonth, today.Day)
            : daysInMonth;

        double total = 0;
        var found = false;
        for (var day = 1; day <= lastDay; day++)
        {
            if (GetDailyUsage(new DateTime(year, month, day)) is { } daily)
            {
                total += daily;
                found = true;
            }
        }
        return found ? total : null;
    }

    public void ApplyUsageSnapshotsForCheck(IEnumerable<ElectricityUsageSnapshot> snapshots)
    {
        _usageSnapshots = snapshots.OrderBy(s => s.RecordedAt).ToList();
        UsageHistoryChanged?.Invoke();
    }

    public void ApplyDailyRecordsForCheck(IEnumerable<ElectricityDailyRecord> records)
    {
        _dailyRecords = records.OrderBy(r => r.Date, StringComparer.Ordinal).ToList();
        OnPropertyChanged(nameof(HasDirectDailyHistory));
        UsageHistoryChanged?.Invoke();
    }

    public async Task SaveAccountAsync()
    {
        var account = Account.Trim();
        if (string.IsNullOrWhiteSpace(account))
        {
            StatusMessage = "学号不能为空";
            return;
        }

        var changed = !string.Equals(AppSettings.Current.ElectricityAccount, account, StringComparison.Ordinal);
        AppSettings.Current.ElectricityAccount = account;
        AppSettings.Current.Save();
        Account = account;
        StatusMessage = "学号已保存，点击刷新查询电费";

        if (changed)
        {
            // 递增代次并取消在途旧学号查询，避免旧响应回来覆盖新学号的清空状态。
            Interlocked.Increment(ref _accountGeneration);
            try { Volatile.Read(ref _activeRefreshCts)?.Cancel(); } catch { }

            _usageSnapshots = [];
            _dailyRecords = [];
            Rooms.Clear();
            SelectedRoom = null;
            LastUpdated = null;
            await _store.SaveAsync(new ElectricityCacheFile()).ConfigureAwait(true);
            OnPropertyChanged(nameof(HasRooms));
            OnPropertyChanged(nameof(HasDirectDailyHistory));
            UsageHistoryChanged?.Invoke();
        }
        SettingsChanged?.Invoke(changed);
    }

    partial void OnRoomsChanged(ObservableCollection<ElectricityRoom> value)
    {
        OnPropertyChanged(nameof(HasRooms));
        OnPropertyChanged(nameof(HasMultipleRooms));
    }

    partial void OnAccountChanged(string value) => OnPropertyChanged(nameof(EmptyMessage));

    partial void OnSelectedRoomChanged(ElectricityRoom? value)
    {
        OnPropertyChanged(nameof(HasSelectedRoom));
        OnPropertyChanged(nameof(SelectedRoomLowBalance));
        OnPropertyChanged(nameof(SelectedRoomName));
        OnPropertyChanged(nameof(SelectedRoomOverviewName));
        OnPropertyChanged(nameof(SelectedRoomStatusText));
        OnPropertyChanged(nameof(SelectedRoomOddText));
        OnPropertyChanged(nameof(SelectedRoomUseText));
        OnPropertyChanged(nameof(SelectedRoomLowBalanceText));
        OnPropertyChanged(nameof(HasDirectDailyHistory));
        UsageHistoryChanged?.Invoke();
    }

    partial void OnLowBalanceThresholdInputChanged(double? value)
    {
        var normalized = value is { } current && double.IsFinite(current)
            ? Math.Clamp(current, 0, 100000)
            : DefaultLowBalanceThreshold;
        if (value is not null && normalized != value)
        {
            LowBalanceThresholdInput = normalized;
            return;
        }

        AppSettings.Current.ElectricityLowBalanceThreshold = normalized;
        AppSettings.Current.Save();
        OnPropertyChanged(nameof(LowBalanceThreshold));
        OnPropertyChanged(nameof(SelectedRoomLowBalance));
        SettingsChanged?.Invoke(false);
    }

    partial void OnNotifyLowBalanceChanged(bool value)
    {
        AppSettings.Current.NotifyElectricityLowBalance = value;
        AppSettings.Current.Save();
        SettingsChanged?.Invoke(false);
    }

    partial void OnLastUpdatedChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(LastUpdatedText));
}
