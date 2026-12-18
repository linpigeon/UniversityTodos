using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Models;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private readonly CloudSyncTokenStore _cloudSyncTokenStore = new();
    private readonly CloudSyncEngine _cloudSyncEngine = new();
    private CancellationTokenSource? _cloudSyncDebounceCts;
    private CancellationTokenSource? _cloudSyncPeriodicCts;
    private CancellationTokenSource? _cloudSyncRealtimeCts;
    private string _cloudSyncToken = string.Empty;
    private bool _suppressCloudSyncHooks;
    private bool _cloudSyncLastFailed;
    private bool _cloudSyncFollowUpRequested;
    private bool _cloudSyncRealtimeConnected;

    [ObservableProperty]
    private bool _cloudSyncEnabled;

    [ObservableProperty]
    private string _cloudSyncUrl = CloudSyncProtocol.DefaultServerUrl;

    [ObservableProperty]
    private string _cloudSyncTokenInput = string.Empty;

    [ObservableProperty]
    private int _cloudSyncIntervalMinutes = 5;

    [ObservableProperty]
    private bool _cloudSyncManualTodos = true;

    [ObservableProperty]
    private bool _cloudSyncPeriodSchedules = true;

    [ObservableProperty]
    private bool _cloudSyncOverviewCards = true;

    [ObservableProperty]
    private bool _cloudSyncOnNewItem = true;

    [ObservableProperty]
    private bool _isCloudSyncing;

    [ObservableProperty]
    private string _cloudSyncStatusText = "未启用（开启后可在 Windows / Android / 鸿蒙之间同步自建事项、课程时间表与 Bento 卡片）";

    [ObservableProperty]
    private string _cloudSyncStateLabel = "未启用";

    [ObservableProperty]
    private string _cloudSyncMetaText = string.Empty;

    [ObservableProperty]
    private string _cloudSyncTooltipText = "云同步：未启用\n点击前往设置开启三端云同步";

    public string CloudSyncDeviceIdText => AppSettings.Current.CloudSyncDeviceId;

    public bool IsCloudSyncStateOk => CloudSyncEnabled && !IsCloudSyncing && !_cloudSyncLastFailed && _cloudSyncToken.Length >= 32 && _cloudSyncEngine.PendingCount == 0 && _cloudSyncEngine.LastSyncedAtMs > 0;
    public bool IsCloudSyncStatePending => CloudSyncEnabled && !IsCloudSyncing && !_cloudSyncLastFailed && (_cloudSyncEngine.PendingCount > 0 || (_cloudSyncToken.Length >= 32 && _cloudSyncEngine.LastSyncedAtMs == 0));
    public bool IsCloudSyncStateError => CloudSyncEnabled && !IsCloudSyncing && (_cloudSyncLastFailed || _cloudSyncToken.Length < 32);
    public bool IsCloudSyncStateIdle => !CloudSyncEnabled && !IsCloudSyncing;

    public bool IsCloudSyncInterval0 => CloudSyncIntervalMinutes == 0;
    public bool IsCloudSyncInterval1 => CloudSyncIntervalMinutes == 1;
    public bool IsCloudSyncInterval5 => CloudSyncIntervalMinutes == 5;
    public bool IsCloudSyncInterval15 => CloudSyncIntervalMinutes == 15;
    public bool IsCloudSyncInterval30 => CloudSyncIntervalMinutes == 30;

    public string SettingsCloudSyncSummary
    {
        get
        {
            if (!CloudSyncEnabled) return "云同步未启用 · 检查更新与数据备份";
            if (IsCloudSyncing) return "云同步进行中… · 检查更新与备份";
            if (_cloudSyncLastFailed) return "云同步异常，点击查看 · 更新与备份";
            var interval = CloudSyncIntervalMinutes > 0 ? $"每 {CloudSyncIntervalMinutes} 分钟" : "仅手动/变更时";
            return $"云同步 #{_cloudSyncEngine.CursorRev}（{interval}）· 更新与备份";
        }
    }

    private CloudSyncScope CurrentCloudSyncScope => new(
        ManualTodos: CloudSyncManualTodos,
        PeriodSchedules: CloudSyncPeriodSchedules,
        OverviewCards: CloudSyncOverviewCards);

    private void InitCloudSyncFromSettings()
    {
        var s = AppSettings.Current;
        _suppressCloudSyncHooks = true;
        try
        {
            CloudSyncEnabled = s.CloudSyncEnabled;
            CloudSyncUrl = string.IsNullOrWhiteSpace(s.CloudSyncUrl)
                ? CloudSyncProtocol.DefaultServerUrl
                : s.CloudSyncUrl.Trim();
            CloudSyncIntervalMinutes = AppSettings.NormalizeCloudSyncIntervalMinutes(s.CloudSyncIntervalMinutes);
            CloudSyncManualTodos = s.CloudSyncManualTodos;
            CloudSyncPeriodSchedules = s.CloudSyncPeriodSchedules;
            CloudSyncOverviewCards = s.CloudSyncOverviewCards;
            CloudSyncOnNewItem = s.CloudSyncOnNewItem;
        }
        finally
        {
            _suppressCloudSyncHooks = false;
        }

        if (string.IsNullOrWhiteSpace(s.CloudSyncDeviceId))
        {
            var prefix = OperatingSystem.IsAndroid() ? "android" : "win";
            s.CloudSyncDeviceId = $"{prefix}-{Guid.NewGuid():N}"[..20];
            s.Save();
        }
        OnPropertyChanged(nameof(CloudSyncDeviceIdText));
        InitCloudAccountFromSettings();
        InitCloudPushFromSettings();
        RefreshCloudSyncStatusIndicators();
    }

    private async Task InitializeCloudSyncAsync()
    {
        try
        {
            await _cloudSyncEngine.LoadAsync().ConfigureAwait(true);
            _cloudSyncToken = await _cloudSyncTokenStore.LoadAsync().ConfigureAwait(true);
            CloudSyncTokenInput = _cloudSyncToken;
            await InitializeCloudAccountAsync().ConfigureAwait(true);
            RefreshCloudSyncStatusIndicators();
            RestartCloudSyncPeriodicTimer();
            RestartCloudSyncRealtimeListener();
            await InitializeCloudPushAsync().ConfigureAwait(true);

            if (CloudSyncEnabled && _cloudSyncToken.Length >= 32)
                _ = SyncCloudAsync(silent: true);
        }
        catch (Exception ex)
        {
            _cloudSyncLastFailed = true;
            CloudSyncStatusText = $"初始化云同步失败：{ex.Message}";
            RefreshCloudSyncStatusIndicators();
        }
    }

    partial void OnCloudSyncEnabledChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        var s = AppSettings.Current;
        if (s.CloudSyncEnabled != value)
        {
            s.CloudSyncEnabled = value;
            s.Save();
        }
        _cloudSyncLastFailed = false;
        RefreshCloudSyncStatusIndicators();
        RestartCloudSyncPeriodicTimer();
        RestartCloudSyncRealtimeListener();
        RefreshBackgroundReminders();
        if (value && _cloudSyncToken.Length >= 32)
        {
            _ = SyncCloudAsync(silent: true);
            if (CloudPushEnabled)
            {
                if (PlatformServices?.SupportsBackgroundPush == true)
                    _ = SyncAndroidPushDeviceRegistrationAsync(enabled: true);
                _ = PullCloudNotificationsAsync(silent: true);
            }
        }
    }

    partial void OnCloudSyncIntervalMinutesChanged(int value)
    {
        var normalized = AppSettings.NormalizeCloudSyncIntervalMinutes(value);
        if (normalized != value)
        {
            CloudSyncIntervalMinutes = normalized;
            return;
        }
        NotifyCloudSyncIntervalChips();
        if (_suppressCloudSyncHooks) return;

        var s = AppSettings.Current;
        if (s.CloudSyncIntervalMinutes != normalized)
        {
            s.CloudSyncIntervalMinutes = normalized;
            s.Save();
        }
        RefreshCloudSyncStatusIndicators();
        RestartCloudSyncPeriodicTimer();
    }

    partial void OnCloudSyncManualTodosChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        AppSettings.Current.CloudSyncManualTodos = value;
        AppSettings.Current.Save();
        if (value && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
            _ = SyncCloudAsync(silent: true);
    }

    partial void OnCloudSyncPeriodSchedulesChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        AppSettings.Current.CloudSyncPeriodSchedules = value;
        AppSettings.Current.Save();
        if (value && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
        {
            EnqueueCloudScheduleUpsert();
            _ = SyncCloudAsync(silent: true);
        }
    }

    partial void OnCloudSyncOverviewCardsChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        AppSettings.Current.CloudSyncOverviewCards = value;
        AppSettings.Current.Save();
        if (value && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
        {
            EnqueueCloudOverviewCardsUpsert();
            _ = SyncCloudAsync(silent: true);
        }
    }

    partial void OnCloudSyncOnNewItemChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        AppSettings.Current.CloudSyncOnNewItem = value;
        AppSettings.Current.Save();
        RestartCloudSyncRealtimeListener();
        RefreshCloudSyncStatusIndicators();
    }

    partial void OnIsCloudSyncingChanged(bool value) => RefreshCloudSyncStatusIndicators();

    private void NotifyCloudSyncIntervalChips()
    {
        OnPropertyChanged(nameof(IsCloudSyncInterval0));
        OnPropertyChanged(nameof(IsCloudSyncInterval1));
        OnPropertyChanged(nameof(IsCloudSyncInterval5));
        OnPropertyChanged(nameof(IsCloudSyncInterval15));
        OnPropertyChanged(nameof(IsCloudSyncInterval30));
    }

    [RelayCommand]
    private void SetCloudSyncInterval(string? minutesText)
    {
        if (int.TryParse(minutesText, out var minutes))
            CloudSyncIntervalMinutes = AppSettings.NormalizeCloudSyncIntervalMinutes(minutes);
    }

    private void RestartCloudSyncPeriodicTimer()
    {
        var prev = Interlocked.Exchange(ref _cloudSyncPeriodicCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        // 无界面单元测试、自检模式或未启用/关闭定时时不启循环定时器
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        if (!CloudSyncEnabled || CloudSyncIntervalMinutes <= 0 || _cloudSyncToken.Length < 32) return;

        var cts = new CancellationTokenSource();
        _cloudSyncPeriodicCts = cts;
        var interval = TimeSpan.FromMinutes(CloudSyncIntervalMinutes);

        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(interval);
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    if (!CloudSyncEnabled || _cloudSyncToken.Length < 32) break;
                    await Dispatcher.UIThread.InvokeAsync(() => SyncCloudAsync(silent: true));
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void RestartCloudSyncRealtimeListener()
    {
        var prev = Interlocked.Exchange(ref _cloudSyncRealtimeCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        _cloudSyncRealtimeConnected = false;

        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        if (!CloudSyncEnabled || !CloudSyncOnNewItem || _cloudSyncToken.Length < 32) return;

        var cts = new CancellationTokenSource();
        _cloudSyncRealtimeCts = cts;
        var token = _cloudSyncToken;
        var serverUrl = CloudSyncUrl;
        var deviceId = AppSettings.Current.CloudSyncDeviceId;

        _ = Task.Run(async () =>
        {
            var backoffSeconds = new[] { 2, 5, 15, 30 };
            var attempt = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await _cloudSyncEngine.ListenEventsAsync(
                        serverUrl,
                        token,
                        deviceId,
                        connected =>
                        {
                            _cloudSyncRealtimeConnected = connected;
                            if (connected) attempt = 0;
                            Dispatcher.UIThread.Post(() =>
                            {
                                RefreshCloudSyncStatusIndicators();
                                UpdateCloudPushSummaryText();
                            });
                        },
                        async (eventName, payload) =>
                        {
                            if (cts.IsCancellationRequested) return;
                            if (eventName == "notification")
                            {
                                await HandleSseNotificationEventAsync(payload).ConfigureAwait(false);
                                return;
                            }
                            if (eventName == "profile_update")
                            {
                                await Dispatcher.UIThread.InvokeAsync(() => RefreshCloudAccountProfileAsync(forceAvatarCheck: true));
                                return;
                            }
                            if (eventName is "sync_update" or "connected"
                                && payload.ServerRev > _cloudSyncEngine.CursorRev
                                && !string.Equals(payload.UpdatedBy, deviceId, StringComparison.Ordinal))
                            {
                                await Dispatcher.UIThread.InvokeAsync(() => SyncCloudAsync(silent: true));
                            }
                        },
                        cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // 网络波动/代理超时后按退避自动重连
                }

                if (cts.IsCancellationRequested) break;
                var delay = backoffSeconds[Math.Min(attempt, backoffSeconds.Length - 1)];
                attempt++;
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delay), cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });
    }

    private void RefreshCloudSyncStatusIndicators()
    {
        if (IsCloudSyncing)
        {
            CloudSyncStateLabel = "同步中…";
        }
        else if (!CloudSyncEnabled)
        {
            CloudSyncStateLabel = "未启用";
            CloudSyncStatusText = "未启用（开启后可在 Windows / Android / 鸿蒙之间同步自建事项、课程时间表与 Bento 卡片）";
        }
        else if (_cloudSyncToken.Length < 32)
        {
            CloudSyncStateLabel = "待配置";
            CloudSyncStatusText = "已开启，但尚未填写有效的同步 Token（至少 32 位）";
        }
        else if (_cloudSyncLastFailed)
        {
            CloudSyncStateLabel = "同步异常";
        }
        else if (_cloudSyncEngine.PendingCount > 0)
        {
            CloudSyncStateLabel = $"待推送 {_cloudSyncEngine.PendingCount} 条";
        }
        else if (_cloudSyncEngine.LastSyncedAtMs > 0)
        {
            CloudSyncStateLabel = "已同步";
        }
        else
        {
            CloudSyncStateLabel = "等待首次同步";
        }

        var parts = new List<string>();
        if (_cloudSyncEngine.CursorRev > 0)
            parts.Add($"云端版本 #{_cloudSyncEngine.CursorRev}");
        if (_cloudSyncEngine.LastSyncedAtMs > 0)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(_cloudSyncEngine.LastSyncedAtMs).ToLocalTime();
            parts.Add($"上次 {dt:MM-dd HH:mm:ss}");
        }
        parts.Add(CloudSyncIntervalMinutes > 0 ? $"定时 每 {CloudSyncIntervalMinutes} 分钟" : "定时 已关闭");
        if (CloudSyncEnabled && CloudSyncOnNewItem)
            parts.Add(_cloudSyncRealtimeConnected ? "实时推送在线" : "实时推送重连中");
        if (!string.IsNullOrWhiteSpace(AppSettings.Current.CloudSyncDeviceId))
            parts.Add($"设备 {AppSettings.Current.CloudSyncDeviceId}");
        CloudSyncMetaText = string.Join(" · ", parts);

        var lastSyncLine = _cloudSyncEngine.LastSyncedAtMs > 0
            ? $"最近同步：{DateTimeOffset.FromUnixTimeMilliseconds(_cloudSyncEngine.LastSyncedAtMs).ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : "最近同步：尚未同步";
        var intervalLine = CloudSyncIntervalMinutes > 0
            ? $"定期同步：每 {CloudSyncIntervalMinutes} 分钟"
            : "定期同步：已关闭";
        var realtimeTag = CloudSyncOnNewItem
            ? (_cloudSyncRealtimeConnected ? " · 实时推送在线" : " · 实时推送重连中")
            : string.Empty;

        if (!CloudSyncEnabled)
        {
            CloudSyncTooltipText = "云同步：未启用\n点击前往设置开启三端云同步";
        }
        else if (IsCloudSyncing)
        {
            CloudSyncTooltipText = $"云同步：正在同步…\n{lastSyncLine}";
        }
        else if (_cloudSyncToken.Length < 32)
        {
            CloudSyncTooltipText = "云同步：尚未配置 Token\n点击前往设置完成配置";
        }
        else if (_cloudSyncLastFailed)
        {
            CloudSyncTooltipText = $"云同步：同步异常\n{lastSyncLine}\n{CloudSyncStatusText}\n点击重试同步";
        }
        else if (_cloudSyncEngine.PendingCount > 0)
        {
            CloudSyncTooltipText = $"云同步：待推送 {_cloudSyncEngine.PendingCount} 条变更（版本 #{_cloudSyncEngine.CursorRev}）\n{lastSyncLine}\n{intervalLine}{realtimeTag} · 点击立即同步";
        }
        else
        {
            CloudSyncTooltipText = $"云同步：已同步（版本 #{_cloudSyncEngine.CursorRev}）\n{lastSyncLine}\n{intervalLine}{realtimeTag} · 点击立即同步";
        }

        OnPropertyChanged(nameof(IsCloudSyncStateOk));
        OnPropertyChanged(nameof(IsCloudSyncStatePending));
        OnPropertyChanged(nameof(IsCloudSyncStateError));
        OnPropertyChanged(nameof(IsCloudSyncStateIdle));
        OnPropertyChanged(nameof(SettingsCloudSyncSummary));
        OnPropertyChanged(nameof(CloudAccountHeaderSubtitle));
        OnPropertyChanged(nameof(CloudAccountDeviceSummary));
    }

    [RelayCommand]
    private async Task SaveAndTestCloudSyncAsync()
    {
        if (IsCloudSyncing) return;
        IsCloudSyncing = true;
        _cloudSyncLastFailed = false;
        try
        {
            var normalizedUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
            var token = (CloudSyncTokenInput ?? string.Empty).Trim();
            if (token.Length < 32)
            {
                _cloudSyncLastFailed = true;
                CloudSyncStatusText = "同步 Token 至少需要 32 个字符";
                return;
            }

            CloudSyncStatusText = "正在测试云同步连接…";
            var health = await _cloudSyncEngine.CheckHealthAsync(normalizedUrl, token).ConfigureAwait(true);

            CloudSyncUrl = normalizedUrl;
            CloudAuthServerUrlInput = normalizedUrl;
            _cloudSyncToken = token;
            await _cloudSyncTokenStore.SaveAsync(token).ConfigureAwait(true);

            var s = AppSettings.Current;
            s.CloudSyncUrl = normalizedUrl;
            s.CloudSyncEnabled = true;
            s.Save();
            _suppressCloudSyncHooks = true;
            try
            {
                CloudSyncEnabled = true;
            }
            finally
            {
                _suppressCloudSyncHooks = false;
            }

            IsCloudAccountSignedIn = true;
            if (!string.IsNullOrWhiteSpace(health.UserId))
            {
                CloudAccountUserId = health.UserId!;
                s.CloudAccountUserId = health.UserId!;
                s.Save();
            }
            _ = RefreshCloudAccountProfileAsync(forceAvatarCheck: false);

            RestartCloudSyncPeriodicTimer();
            RestartCloudSyncRealtimeListener();
            CloudSyncStatusText = $"连接成功（账号 {health.UserId} · 云端版本 #{health.ServerRev}），正在同步…";
            IsCloudSyncing = false;
            await SyncCloudAsync(silent: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _cloudSyncLastFailed = true;
            CloudSyncStatusText = $"连接失败：{ex.Message}";
        }
        finally
        {
            IsCloudSyncing = false;
            RefreshCloudSyncStatusIndicators();
        }
    }

    [RelayCommand]
    private Task SyncCloudNowAsync() => SyncCloudAsync(silent: false);

    [RelayCommand]
    private async Task CloudSyncActionAsync()
    {
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            OpenSettings();
            OpenSettingsSubpage(1);
            return;
        }
        await SyncCloudAsync(silent: false).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ResetCloudSyncCursorAsync()
    {
        if (IsCloudSyncing) return;
        await _cloudSyncEngine.ResetCursorAsync().ConfigureAwait(true);
        CloudSyncStatusText = "已重置同步游标，正在重新全量合并…";
        RefreshCloudSyncStatusIndicators();
        await SyncCloudAsync(silent: false).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DisconnectCloudSyncAsync()
    {
        if (IsCloudSyncing) return;
        _cloudSyncToken = string.Empty;
        CloudSyncTokenInput = string.Empty;
        _cloudSyncTokenStore.Clear();
        await _cloudSyncEngine.ClearLocalStateAsync().ConfigureAwait(true);
        _cloudSyncLastFailed = false;

        _suppressCloudSyncHooks = true;
        try
        {
            CloudSyncEnabled = false;
        }
        finally
        {
            _suppressCloudSyncHooks = false;
        }
        var s = AppSettings.Current;
        s.CloudSyncEnabled = false;
        s.Save();
        ResetCloudAccountSignedOutState();
        RestartCloudSyncPeriodicTimer();
        RestartCloudSyncRealtimeListener();
        RefreshCloudSyncStatusIndicators();
        CloudSyncStatusText = "已清除本机云同步 Token 与游标（本地待办和课表未受影响）";
    }

    public string? TryBuildCloudSyncPairingUri(out string error)
    {
        error = string.Empty;
        try
        {
            var token = !string.IsNullOrWhiteSpace(CloudSyncTokenInput) ? CloudSyncTokenInput.Trim() : _cloudSyncToken;
            return CloudSyncProtocol.BuildPairingUri(CloudSyncUrl, token);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public async Task<string> ImportCloudSyncPairingUriAsync(string? raw)
    {
        return await ImportCloudAccountPairingAsync(raw).ConfigureAwait(true);
    }

    private void EnqueueCloudManualUpsert(TodoItem? item, bool isNew = false)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos || item is null || !item.IsManual) return;
        _ = Task.Run(async () =>
        {
            await _cloudSyncEngine.RecordManualUpsertAsync(item).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
            if (isNew && CloudSyncOnNewItem)
                TriggerImmediateCloudSync();
            else
                ScheduleDebouncedCloudSync();
        });
    }

    private void EnqueueCloudManualDelete(string id)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos || string.IsNullOrWhiteSpace(id)) return;
        _ = Task.Run(async () =>
        {
            await _cloudSyncEngine.RecordManualDeleteAsync(id).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
            ScheduleDebouncedCloudSync();
        });
    }

    private void EnqueueCloudLocalFlag(string bucket, string targetId, bool enabled)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos || string.IsNullOrWhiteSpace(targetId)) return;
        _ = Task.Run(async () =>
        {
            await _cloudSyncEngine.RecordLocalFlagAsync(bucket, targetId, enabled).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
            ScheduleDebouncedCloudSync();
        });
    }

    private void EnqueueCloudLocalFlagsBatch(string bucket, IEnumerable<string> targetIds, bool enabled)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos) return;
        var ids = targetIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (ids.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var id in ids)
                await _cloudSyncEngine.RecordLocalFlagAsync(bucket, id, enabled).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
            ScheduleDebouncedCloudSync();
        });
    }

    internal void EnqueueCloudScheduleUpsert()
    {
        if (_suppressCloudSyncHooks || !CloudSyncPeriodSchedules) return;
        var termStart = AppSettings.Current.TermStartDate;
        var periods = Services.Timetable.ClonePeriods(_scheduleFile.Periods);
        var profiles = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        _ = Task.Run(async () =>
        {
            await _cloudSyncEngine.RecordScheduleUpsertAsync(termStart, periods, profiles).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
            ScheduleDebouncedCloudSync();
        });
    }

    internal void EnqueueCloudOverviewCardsUpsert()
    {
        if (_suppressCloudSyncHooks || !CloudSyncOverviewCards) return;
        var cards = OverviewCards.Select(c => c.Config).ToList();
        _ = Task.Run(async () =>
        {
            await _cloudSyncEngine.RecordOverviewCardsUpsertAsync(cards).ConfigureAwait(false);
            Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
            ScheduleDebouncedCloudSync();
        });
    }

    private void TriggerImmediateCloudSync() => ScheduleDebouncedCloudSync(delayMs: 350);

    private void ScheduleDebouncedCloudSync(int delayMs = 2500)
    {
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32) return;
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;

        var prev = Interlocked.Exchange(ref _cloudSyncDebounceCts, new CancellationTokenSource());
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        var cts = _cloudSyncDebounceCts;
        if (cts is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (IsCloudSyncing)
                    {
                        _cloudSyncFollowUpRequested = true;
                        return Task.CompletedTask;
                    }
                    return SyncCloudAsync(silent: true);
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    public async Task SyncCloudAsync(bool silent = false)
    {
        if (!CloudSyncEnabled)
        {
            if (!silent) CloudSyncStatusText = "请先开启自建云同步或点击「测试并保存」";
            RefreshCloudSyncStatusIndicators();
            return;
        }
        var token = !string.IsNullOrWhiteSpace(_cloudSyncToken) ? _cloudSyncToken : CloudSyncTokenInput.Trim();
        if (token.Length < 32)
        {
            if (!silent) CloudSyncStatusText = "同步 Token 至少需要 32 个字符";
            RefreshCloudSyncStatusIndicators();
            return;
        }
        if (IsCloudSyncing)
        {
            _cloudSyncFollowUpRequested = true;
            return;
        }

        IsCloudSyncing = true;
        _cloudSyncLastFailed = false;
        if (!silent) CloudSyncStatusText = "正在云同步…";

        try
        {
            var serverUrl = CloudSyncProtocol.NormalizeServerUrl(CloudSyncUrl);
            var deviceId = AppSettings.Current.CloudSyncDeviceId;
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                deviceId = $"{(OperatingSystem.IsAndroid() ? "android" : "win")}-{Guid.NewGuid():N}"[..20];
                AppSettings.Current.CloudSyncDeviceId = deviceId;
                AppSettings.Current.Save();
                OnPropertyChanged(nameof(CloudSyncDeviceIdText));
            }

            var bag = new CloudSyncDataBag
            {
                ManualTodos = _manualTodoCoordinator.Items.ToList(),
                LocalState = new LocalState
                {
                    SchemaVersion = _localState.SchemaVersion,
                    Done = [.. _localState.Done],
                    ReadAnnouncements = [.. _localState.ReadAnnouncements],
                    Starred = [.. _localState.Starred],
                    InMyDay = [.. _localState.InMyDay],
                },
                TermStartDate = AppSettings.Current.TermStartDate,
                Periods = Services.Timetable.ClonePeriods(_scheduleFile.Periods),
                PeriodSchedules = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods),
                OverviewCards = OverviewCards.Select(c => c.Config).ToList(),
            };
            var scope = CurrentCloudSyncScope;
            var versionBefore = _localStateVersion;

            var outcome = await Task.Run(
                () => _cloudSyncEngine.SyncOnceAsync(serverUrl, token, deviceId, bag, scope))
                .ConfigureAwait(true);

            var needListRebuild = false;

            if (outcome.ManualTodosChanged)
            {
                await _manualTodoCoordinator.ReplaceAllAsync(bag.ManualTodos).ConfigureAwait(true);
                needListRebuild = true;
            }

            if (outcome.LocalStateChanged)
            {
                if (versionBefore == _localStateVersion)
                {
                    _localState = bag.LocalState;
                }
                else
                {
                    foreach (var id in bag.LocalState.Done) _localState.Done.Add(id);
                    foreach (var id in bag.LocalState.ReadAnnouncements) _localState.ReadAnnouncements.Add(id);
                    foreach (var id in bag.LocalState.Starred) _localState.Starred.Add(id);
                    foreach (var id in bag.LocalState.InMyDay) _localState.InMyDay.Add(id);
                }
                _localStateVersion++;
                await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
                needListRebuild = true;
            }

            if (outcome.ScheduleChanged)
            {
                await ApplyPulledCloudScheduleAsync(bag).ConfigureAwait(true);
            }

            if (outcome.OverviewCardsChanged)
            {
                ApplyPulledCloudOverviewCards(bag.OverviewCards);
            }

            if (needListRebuild)
            {
                RebuildAfterManualChange(SelectedItem?.Id);
            }

            CloudSyncStatusText = outcome.Message;
        }
        catch (Exception ex)
        {
            _cloudSyncLastFailed = true;
            CloudSyncStatusText = $"云同步失败：{ex.Message}";
        }
        finally
        {
            IsCloudSyncing = false;
            var needFollowUp = _cloudSyncFollowUpRequested || _cloudSyncEngine.PendingCount > 0;
            _cloudSyncFollowUpRequested = false;
            RefreshCloudSyncStatusIndicators();
            if (needFollowUp && !_cloudSyncLastFailed && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
                TriggerImmediateCloudSync();
        }
    }

    private async Task ApplyPulledCloudScheduleAsync(CloudSyncDataBag bag)
    {
        _suppressCloudSyncHooks = true;
        try
        {
            if (bag.PeriodSchedules.Count > 0 || bag.Periods.Count > 0)
            {
                _scheduleFile.PeriodSchedules = Services.Timetable.NormalizePeriodSchedules(bag.PeriodSchedules, bag.Periods);
                _scheduleFile.Periods = Services.Timetable.ClonePeriods(
                    Services.Timetable.GetDefaultPeriods(_scheduleFile.PeriodSchedules, bag.Periods));
                foreach (var item in _scheduleFile.Items)
                {
                    var time = Services.Timetable.ResolveSessionTime(
                        item, item.StartWeek, _scheduleFile.PeriodSchedules, _scheduleFile.Periods);
                    item.StartTime = time.StartTime;
                    item.EndTime = time.EndTime;
                }
                PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
                await _scheduleStore.SaveAsync(_scheduleFile).ConfigureAwait(true);
            }

            var normalizedDate = string.IsNullOrWhiteSpace(bag.TermStartDate) ? null : bag.TermStartDate.Trim();
            if (!string.Equals(AppSettings.Current.TermStartDate, normalizedDate, StringComparison.Ordinal))
            {
                AppSettings.Current.TermStartDate = normalizedDate;
                AppSettings.Current.Save();
                TermStartDate = CreateTermStartDate(normalizedDate);
            }

            RebuildTimetable();
            RefreshTodayClasses();
            RaiseClassReminderHint();
            RefreshOverviewCards();
        }
        finally
        {
            _suppressCloudSyncHooks = false;
        }
    }

    private void ApplyPulledCloudOverviewCards(List<OverviewCardConfig> cards)
    {
        _suppressCloudSyncHooks = true;
        try
        {
            var normalized = NormalizeOverviewConfigs(cards);
            AppSettings.Current.OverviewCards = normalized;
            AppSettings.Current.Save();

            OverviewCards.Clear();
            foreach (var cfg in normalized)
                OverviewCards.Add(new OverviewCardViewModel(cfg));
            RefreshOverviewCards();
        }
        finally
        {
            _suppressCloudSyncHooks = false;
        }
    }
}
