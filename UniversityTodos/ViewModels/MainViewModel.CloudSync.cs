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
    private bool _appSettingsSavedHooked;
    private CancellationTokenSource? _cloudConfigDiffDebounceCts;
    private string _lastEnqueuedCloudAppConfigJson = string.Empty;
    private readonly object _cloudEnqueueGate = new();
    private Task _cloudEnqueueChain = Task.CompletedTask;
    private long _localScheduleMutationSeq;

    /// <summary>远端云同步拉取并应用了应用配置或小组件迷你卡配置后触发。</summary>
    public event Action? CloudConfigPulled;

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
    private string _cloudSyncStatusText = "登录后开启配置云同步，可在 Windows / Android / 鸿蒙之间同步自建事项、课表作息与全部软件配置";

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

    public string SettingsCloudSyncSummary => "检查应用更新、高校规则热更新与本地备份";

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
        if (!_appSettingsSavedHooked)
        {
            _appSettingsSavedHooked = true;
            AppSettings.Saved += OnAppSettingsSavedForCloudSync;
        }
        _lastEnqueuedCloudAppConfigJson = SerializeCloudAppConfig(BuildCurrentCloudAppConfig());
        OnPropertyChanged(nameof(CloudSyncDeviceIdText));
        InitCloudAccountFromSettings();
        InitCloudPushFromSettings();
        RefreshCloudSyncStatusIndicators();
    }

    private void TriggerCloudAppConfigSync() => OnAppSettingsSavedForCloudSync();

    private void OnAppSettingsSavedForCloudSync()
    {
        if (_suppressCloudSyncHooks || !CloudSyncEnabled || _cloudSyncToken.Length < 32) return;
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;

        // 将整份云配置 JSON 序列化与 diff 挪到 300ms 后台防抖，避免每次保存设置都在 UI 线程阻塞序列化。
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var prev = Interlocked.Exchange(ref _cloudConfigDiffDebounceCts, cts);
        try { prev?.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _suppressCloudSyncHooks || !CloudSyncEnabled || _cloudSyncToken.Length < 32)
                    return;

                var current = BuildCurrentCloudAppConfig();
                var json = SerializeCloudAppConfig(current);
                if (string.Equals(json, _lastEnqueuedCloudAppConfigJson, StringComparison.Ordinal))
                    return;

                _lastEnqueuedCloudAppConfigJson = json;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_suppressCloudSyncHooks || !CloudSyncEnabled || _cloudSyncToken.Length < 32) return;
                    EnqueueCloudOverviewCardsUpsert();
                    ScheduleCloudPushRegistrationSync();
                });
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                cts.Dispose();
            }
        });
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
                if (ShouldRegisterCloudPushDevice())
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
        {
            _ = ResetCursorAndSyncOnScopeEnabledAsync();
        }
    }

    partial void OnCloudSyncPeriodSchedulesChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        AppSettings.Current.CloudSyncPeriodSchedules = value;
        AppSettings.Current.Save();
        if (value && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
        {
            _ = ResetCursorAndSyncOnScopeEnabledAsync();
        }
    }

    partial void OnCloudSyncOverviewCardsChanged(bool value)
    {
        if (_suppressCloudSyncHooks) return;
        AppSettings.Current.CloudSyncOverviewCards = value;
        AppSettings.Current.Save();
        if (value && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
        {
            _ = ResetCursorAndSyncOnScopeEnabledAsync();
        }
    }

    private async Task ResetCursorAndSyncOnScopeEnabledAsync()
    {
        try
        {
            await _cloudSyncEngine.ResetCursorAsync().ConfigureAwait(true);
            await SyncCloudAsync(silent: true).ConfigureAwait(true);
        }
        catch { }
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
        try { prev?.Cancel(); } catch { }

        // 无界面单元测试、自检模式或未启用/关闭定时时不启循环定时器
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        if (!CloudSyncEnabled || CloudSyncIntervalMinutes <= 0 || _cloudSyncToken.Length < 32) return;

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cloudSyncPeriodicCts = cts;
        var interval = TimeSpan.FromMinutes(CloudSyncIntervalMinutes);

        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(interval);
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (!CloudSyncEnabled || _cloudSyncToken.Length < 32) break;
                    await Dispatcher.UIThread.InvokeAsync(() => SyncCloudAsync(silent: true));
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                cts.Dispose();
            }
        });
    }

    private void RestartCloudSyncRealtimeListener()
    {
        var prev = Interlocked.Exchange(ref _cloudSyncRealtimeCts, null);
        try { prev?.Cancel(); } catch { }
        _cloudSyncRealtimeConnected = false;
        CloudSseCoordinator.SetAppSseRunning(false);

        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        if (!CloudSyncEnabled || !CloudSyncOnNewItem || _cloudSyncToken.Length < 32) return;

        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        _cloudSyncRealtimeCts = cts;
        var token = _cloudSyncToken;
        var serverUrl = CloudSyncUrl;
        var deviceId = AppSettings.Current.CloudSyncDeviceId;
        CloudSseCoordinator.SetAppSseRunning(true);

        _ = Task.Run(async () =>
        {
            var backoffSeconds = new[] { 2, 5, 15, 30 };
            var attempt = 0;
            try
            {
                while (!ct.IsCancellationRequested)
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
                                CloudSseCoordinator.SetAppSseConnected(connected);
                                if (connected) attempt = 0;
                                Dispatcher.UIThread.Post(() =>
                                {
                                    RefreshCloudSyncStatusIndicators();
                                    UpdateCloudPushSummaryText();
                                });
                            },
                            async (eventName, payload) =>
                            {
                                if (ct.IsCancellationRequested) return;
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
                            ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (System.Net.Http.HttpRequestException ex)
                        when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        // 令牌已失效/被吊销：停止无意义重连循环并在界面提示重新登录。
                        Dispatcher.UIThread.Post(() =>
                        {
                            _cloudSyncLastFailed = true;
                            CloudSyncStatusText = "云账号会话已失效，请重新登录云账号";
                            RefreshCloudSyncStatusIndicators();
                        });
                        break;
                    }
                    catch
                    {
                        // 网络波动/代理超时后按退避自动重连
                    }
                    finally
                    {
                        CloudSseCoordinator.SetAppSseConnected(false);
                    }

                    if (ct.IsCancellationRequested) break;
                    var delay = backoffSeconds[Math.Min(attempt, backoffSeconds.Length - 1)];
                    attempt++;
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_cloudSyncRealtimeCts, cts))
                    CloudSseCoordinator.SetAppSseRunning(false);
                cts.Dispose();
            }
        });
    }

    internal void StopCloudSyncForRestore()
    {
        try { Interlocked.Exchange(ref _cloudConfigDiffDebounceCts, null)?.Cancel(); } catch { }
        try { Interlocked.Exchange(ref _cloudSyncDebounceCts, null)?.Cancel(); } catch { }
        try { Interlocked.Exchange(ref _cloudSyncPeriodicCts, null)?.Cancel(); } catch { }
        try { Interlocked.Exchange(ref _cloudSyncRealtimeCts, null)?.Cancel(); } catch { }
        CloudSseCoordinator.SetAppSseConnected(false);
        CloudSseCoordinator.SetAppSseRunning(false);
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
            OpenSettingsSubpage(1, "cloud");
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

    private void QueueCloudMutation(Func<Task> work, bool triggerImmediate = false)
    {
        lock (_cloudEnqueueGate)
        {
            var prev = _cloudEnqueueChain;
            _cloudEnqueueChain = Task.Run(async () =>
            {
                try { await prev.ConfigureAwait(false); } catch { }
                try
                {
                    await work().ConfigureAwait(false);
                    Dispatcher.UIThread.Post(RefreshCloudSyncStatusIndicators);
                    if (triggerImmediate)
                        TriggerImmediateCloudSync();
                    else
                        ScheduleDebouncedCloudSync();
                }
                catch { }
            });
        }
    }

    private Task DrainCloudEnqueueQueueAsync()
    {
        Task tail;
        lock (_cloudEnqueueGate) tail = _cloudEnqueueChain;
        return tail;
    }

    private static TodoItem CloneManualTodo(TodoItem item) => new()
    {
        Id = item.Id,
        Kind = item.Kind,
        Title = item.Title,
        CourseName = item.CourseName,
        Status = item.Status,
        DueAt = item.DueAt,
        RemindAt = item.RemindAt,
        Priority = item.Priority,
        Tags = item.Tags is { Count: > 0 } ? item.Tags.ToList() : [],
        Note = item.Note,
    };

    private static OverviewCardConfig CloneOverviewCardConfig(OverviewCardConfig c) => new()
    {
        Id = c.Id,
        Kind = c.Kind,
        Title = c.Title,
        Value = c.Value,
        Unit = c.Unit,
        Subtitle = c.Subtitle,
        TagText = c.TagText,
        TargetDate = c.TargetDate,
        TargetUrl = c.TargetUrl,
        AccentKind = c.AccentKind,
    };

    private void EnqueueCloudManualUpsert(TodoItem? item, bool isNew = false)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos || item is null || !item.IsManual) return;
        var snapshot = CloneManualTodo(item);
        QueueCloudMutation(
            () => _cloudSyncEngine.RecordManualUpsertAsync(snapshot),
            triggerImmediate: isNew && CloudSyncOnNewItem);
    }

    private void EnqueueCloudManualDelete(string id)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos || string.IsNullOrWhiteSpace(id)) return;
        QueueCloudMutation(() => _cloudSyncEngine.RecordManualDeleteAsync(id));
    }

    private void EnqueueCloudLocalFlag(string bucket, string targetId, bool enabled)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos || string.IsNullOrWhiteSpace(targetId)) return;
        QueueCloudMutation(() => _cloudSyncEngine.RecordLocalFlagAsync(bucket, targetId, enabled));
    }

    private void EnqueueCloudLocalFlagsBatch(string bucket, IEnumerable<string> targetIds, bool enabled)
    {
        if (_suppressCloudSyncHooks || !CloudSyncManualTodos) return;
        var ids = targetIds.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (ids.Count == 0) return;
        QueueCloudMutation(async () =>
        {
            foreach (var id in ids)
                await _cloudSyncEngine.RecordLocalFlagAsync(bucket, id, enabled).ConfigureAwait(false);
        });
    }

    internal void EnqueueCloudScheduleUpsert(bool includeCourses = true, bool immediate = false)
    {
        if (_suppressCloudSyncHooks || !CloudSyncPeriodSchedules) return;
        Interlocked.Increment(ref _localScheduleMutationSeq);
        ScheduleStore.SyncActiveTimetable(_scheduleFile);
        var termStart = AppSettings.Current.TermStartDate;
        var periods = Services.Timetable.ClonePeriods(_scheduleFile.Periods);
        var profiles = Services.Timetable.NormalizePeriodSchedules(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
        List<ScheduleItem>? items = includeCourses ? CloneScheduleItems(_scheduleFile.Items) : null;
        List<ScheduleOverride>? overrides = includeCourses ? CloneScheduleOverrides(_scheduleFile.Overrides) : null;
        int? totalWeeks = includeCourses ? _scheduleFile.TotalWeeks : null;
        string? activeId = includeCourses ? _scheduleFile.ActiveTimetableId : null;
        List<NamedTimetable>? timetables = includeCourses ? CloneNamedTimetables(_scheduleFile.Timetables) : null;
        QueueCloudMutation(
            () => _cloudSyncEngine.RecordScheduleUpsertAsync(
                termStart, periods, profiles,
                items, overrides, totalWeeks, activeId, timetables),
            triggerImmediate: immediate);
    }

    private static List<ScheduleItem> CloneScheduleItems(IEnumerable<ScheduleItem> source) =>
        source.Select(i => new ScheduleItem
        {
            Id = i.Id,
            Name = i.Name,
            Teacher = i.Teacher,
            Location = i.Location,
            Weekday = i.Weekday,
            StartPeriod = i.StartPeriod,
            EndPeriod = i.EndPeriod,
            StartWeek = i.StartWeek,
            EndWeek = i.EndWeek,
            WeekParity = i.WeekParity,
            StartTime = i.StartTime,
            EndTime = i.EndTime,
            Term = i.Term,
            CustomColor = i.CustomColor,
            Credit = i.Credit,
            Note = i.Note,
        }).ToList();

    private static List<ScheduleOverride> CloneScheduleOverrides(IEnumerable<ScheduleOverride> source) =>
        source.Select(o => new ScheduleOverride
        {
            Id = o.Id,
            Date = o.Date,
            Kind = o.Kind,
            ScheduleItemId = o.ScheduleItemId,
            SubstituteWeekday = o.SubstituteWeekday,
            OverrideLocation = o.OverrideLocation,
            OverrideStartPeriod = o.OverrideStartPeriod,
            OverrideEndPeriod = o.OverrideEndPeriod,
            Note = o.Note,
        }).ToList();

    private static List<NamedTimetable> CloneNamedTimetables(IEnumerable<NamedTimetable> source) =>
        source.Select(t => new NamedTimetable
        {
            Id = t.Id,
            Name = t.Name,
            Term = t.Term,
            TermStartDate = t.TermStartDate,
            TotalWeeks = t.TotalWeeks,
            Items = CloneScheduleItems(t.Items),
            Overrides = CloneScheduleOverrides(t.Overrides),
        }).ToList();

    internal void EnqueueCloudOverviewCardsUpsert()
    {
        if (_suppressCloudSyncHooks || !CloudSyncEnabled || !CloudSyncOverviewCards) return;
        var cards = OverviewCards.Select(c => CloneOverviewCardConfig(c.Config)).ToList();
        var appConfig = BuildCurrentCloudAppConfig();
        var widgetMiniCards = AppSettings.Current.WidgetMiniCards?.ToList();
        _lastEnqueuedCloudAppConfigJson = SerializeCloudAppConfig(appConfig);
        QueueCloudMutation(() => _cloudSyncEngine
            .RecordOverviewCardsUpsertAsync(cards, appConfig, widgetMiniCards));
    }

    private void TriggerImmediateCloudSync() => ScheduleDebouncedCloudSync(delayMs: 350);

    private void ScheduleDebouncedCloudSync(int delayMs = 2500)
    {
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32) return;
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var prev = Interlocked.Exchange(ref _cloudSyncDebounceCts, cts);
        try { prev?.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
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
            finally
            {
                cts.Dispose();
            }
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

            // 先排空本地入队队列，确保刚发生的修改已写入 Pending 再发 /v1/sync。
            await DrainCloudEnqueueQueueAsync().ConfigureAwait(true);
            var scheduleSeqBeforeSync = Volatile.Read(ref _localScheduleMutationSeq);

            ScheduleStore.SyncActiveTimetable(_scheduleFile);
            var bag = new CloudSyncDataBag
            {
                ManualTodos = _manualTodoCoordinator.Items.Select(CloneManualTodo).ToList(),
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
                ScheduleItems = CloneScheduleItems(_scheduleFile.Items),
                ScheduleOverrides = CloneScheduleOverrides(_scheduleFile.Overrides),
                TotalWeeks = _scheduleFile.TotalWeeks,
                ActiveTimetableId = _scheduleFile.ActiveTimetableId,
                NamedTimetables = CloneNamedTimetables(_scheduleFile.Timetables),
                OverviewCards = OverviewCards.Select(c => CloneOverviewCardConfig(c.Config)).ToList(),
                WidgetMiniCards = AppSettings.Current.WidgetMiniCards?.ToList(),
                AppConfig = BuildCurrentCloudAppConfig(),
            };
            var scope = CurrentCloudSyncScope;

            var outcome = await Task.Run(
                () => _cloudSyncEngine.SyncOnceAsync(serverUrl, token, deviceId, bag, scope))
                .ConfigureAwait(true);

            var needListRebuild = false;

            if (outcome.ManualTodosChanged && outcome.AppliedManualDeltas is { Count: > 0 } manualDeltas)
            {
                if (await _manualTodoCoordinator.ApplyRemoteDeltasAsync(manualDeltas).ConfigureAwait(true))
                    needListRebuild = true;
            }

            if (outcome.LocalStateChanged && outcome.AppliedFlagDeltas is { Count: > 0 } flagDeltas)
            {
                var appliedAnyFlag = false;
                foreach (var delta in flagDeltas)
                {
                    if (CloudSyncEngine.ApplyRemoteLocalFlagDelta(_localState, delta))
                        appliedAnyFlag = true;
                }
                if (appliedAnyFlag)
                {
                    _localStateVersion++;
                    await _localStateStore.SaveAsync(_localState).ConfigureAwait(true);
                    needListRebuild = true;
                }
            }

            if (outcome.ScheduleChanged)
            {
                // 若本轮网络同步在途期间用户又修改/删除/导入了本地课表，绝不用滞后的远端快照反冲本地，
                // 交由下一轮紧随其后的同步把最新本地变更推上云端。
                if (Volatile.Read(ref _localScheduleMutationSeq) == scheduleSeqBeforeSync)
                {
                    await ApplyPulledCloudScheduleAsync(bag).ConfigureAwait(true);
                }
                else
                {
                    _cloudSyncFollowUpRequested = true;
                }
            }

            if (outcome.OverviewCardsChanged)
            {
                ApplyPulledCloudOverviewCards(bag.OverviewCards);
            }

            if (outcome.AppConfigChanged && (bag.AppConfig is not null || bag.WidgetMiniCards is not null))
            {
                await ApplyPulledCloudAppConfigAsync(
                    bag.AppConfig, bag.WidgetMiniCards, skipTermStartDate: outcome.ScheduleChanged).ConfigureAwait(true);
            }

            if (needListRebuild)
            {
                RebuildAfterManualChange(SelectedItem?.Id);
            }

            CloudSyncStatusText = outcome.Message;
        }
        catch (System.Net.Http.HttpRequestException ex)
            when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _cloudSyncLastFailed = true;
            CloudSyncStatusText = "云账号登录态已失效，请重新登录云账号";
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
            var scheduleFileDirty = false;

            if (bag.RemoteIncludedScheduleCourses)
            {
                if (bag.ScheduleItems is not null)
                    _scheduleFile.Items = CloneScheduleItems(bag.ScheduleItems);
                if (bag.ScheduleOverrides is not null)
                    _scheduleFile.Overrides = CloneScheduleOverrides(bag.ScheduleOverrides);
                if (bag.TotalWeeks is > 0)
                    _scheduleFile.TotalWeeks = Math.Clamp(bag.TotalWeeks.Value, 1, Services.Timetable.MaxWeek);
                if (!string.IsNullOrWhiteSpace(bag.ActiveTimetableId))
                    _scheduleFile.ActiveTimetableId = bag.ActiveTimetableId.Trim();
                if (bag.NamedTimetables is { Count: > 0 })
                    _scheduleFile.Timetables = CloneNamedTimetables(bag.NamedTimetables);
                // 若远端携带了 NamedTimetables 但未携带顶层 Items，用 NormalizeTimetables 取出激活表，避免拿旧本地顶层覆盖远端。
                if (bag.NamedTimetables is { Count: > 0 } && bag.ScheduleItems is null)
                    ScheduleStore.NormalizeTimetables(_scheduleFile);
                else
                    ScheduleStore.SyncActiveTimetable(_scheduleFile);
                scheduleFileDirty = true;
            }

            if (bag.PeriodSchedules.Count > 0 || bag.Periods.Count > 0)
            {
                _scheduleFile.PeriodSchedules = Services.Timetable.NormalizePeriodSchedules(bag.PeriodSchedules, bag.Periods);
                _scheduleFile.Periods = Services.Timetable.ClonePeriods(
                    Services.Timetable.GetDefaultPeriods(_scheduleFile.PeriodSchedules, bag.Periods));
                PeriodsEditor.LoadProfiles(_scheduleFile.PeriodSchedules, _scheduleFile.Periods);
                scheduleFileDirty = true;
            }

            if (scheduleFileDirty)
            {
                foreach (var item in _scheduleFile.Items)
                {
                    var time = Services.Timetable.ResolveSessionTime(
                        item, item.StartWeek, _scheduleFile.PeriodSchedules, _scheduleFile.Periods);
                    item.StartTime = time.StartTime;
                    item.EndTime = time.EndTime;
                }
                ScheduleStore.SyncActiveTimetable(_scheduleFile);
                await _scheduleStore.SaveAsync(_scheduleFile).ConfigureAwait(true);
            }

            var normalizedDate = string.IsNullOrWhiteSpace(bag.TermStartDate) ? null : bag.TermStartDate.Trim();
            if (!string.Equals(AppSettings.Current.TermStartDate, normalizedDate, StringComparison.Ordinal))
            {
                AppSettings.Current.TermStartDate = normalizedDate;
                AppSettings.Current.Save();
                TermStartDate = CreateTermStartDate(normalizedDate);
                _lastEnqueuedCloudAppConfigJson = SerializeCloudAppConfig(BuildCurrentCloudAppConfig());
            }

            UpdateScheduleSnapshot();
            RefreshTimetableCollections();
            OnPropertyChanged(nameof(ScheduleItemCount));
            RebuildTimetable();
            RefreshTodayClasses();
            RaiseClassReminderHint();
            RefreshOverviewCards();
            RefreshBackgroundReminders();
            NotifyHomeWidgetsDirty();
        }
        finally
        {
            _suppressCloudSyncHooks = false;
        }
    }

    private CloudSyncAppConfigPayload BuildCurrentCloudAppConfig()
    {
        var s = AppSettings.Current;
        return new CloudSyncAppConfigPayload
        {
            CampusProfile = s.CampusProfile,
            YktBaseUrl = s.YktBaseUrl,
            UniversityId = s.UniversityId,
            Term = s.Term,
            TermStartDate = s.TermStartDate,
            SchoolOaUrl = s.SchoolOaUrl,
            JwLoginUrl = _jwProfile.LoginUrl,
            EnableChaoxing = s.EnableChaoxing,
            EnablePigai = s.EnablePigai,
            EnableJwAcademic = s.EnableJwAcademic,
            EnableUtilityModule = s.EnableUtilityModule,
            EnableZcstCampusServices = s.EnableZcstCampusServices,
            ThemeModeIndex = s.ThemeModeIndex,
            WallpaperOpacityPercent = Math.Round(s.WallpaperOpacityPercent, 1),
            OpenLinksInApp = s.OpenLinksInApp,
            ListGroupModeIndex = s.ListGroupModeIndex,
            ListSortModeIndex = s.ListSortModeIndex,
            CompletedAutoArchiveDays = s.CompletedAutoArchiveDays,
            AutoRefreshMinutes = s.AutoRefreshMinutes,
            ClassReminderMinutes = s.ClassReminderMinutes,
            NotifyOnNewHomework = s.NotifyOnNewHomework,
            NotifyDueSoon = s.NotifyDueSoon,
            DueSoonMinutes = s.DueSoonMinutes,
            NotifyOverdueDaily = s.NotifyOverdue,
            OverdueDailyTime = s.OverdueDigestTime,
            // CloudPushEnabled 属于单设备独立开关（电脑端 / 安卓端各自控制），不参与跨端配置覆盖
            CloudPushEnabled = null,
            ElectricityAccount = s.ElectricityAccount,
            ElectricityRoomLabel = s.NotifyElectricityLowBalance ? "1" : "0",
            ElectricityLowThreshold = s.ElectricityLowBalanceThreshold,
            UpdateSource = UpdateService.NormalizeSourcePreference(s.UpdateSource),
            ExamCache = ExamInfo.AllItems.Count > 0 ? ExamInfo.ExportCacheSnapshot() : null,
        };
    }

    private static string SerializeCloudAppConfig(CloudSyncAppConfigPayload cfg) =>
        System.Text.Json.JsonSerializer.Serialize(cfg, AppJsonContext.Default.CloudSyncAppConfigPayload);

    private async Task ApplyPulledCloudAppConfigAsync(
        CloudSyncAppConfigPayload? remote,
        List<string>? widgetMiniCards,
        bool skipTermStartDate = false)
    {
        _suppressCloudSyncHooks = true;
        try
        {
            var s = AppSettings.Current;
            if (widgetMiniCards is not null)
                s.WidgetMiniCards = widgetMiniCards.ToList();

            if (remote is not null)
            {
                if (!string.IsNullOrWhiteSpace(remote.CampusProfile))
                    s.CampusProfile = remote.CampusProfile.Trim();
                if (!string.IsNullOrWhiteSpace(remote.YktBaseUrl))
                    s.YktBaseUrl = YktUrls.NormalizeBaseUrl(remote.YktBaseUrl);
                if (remote.UniversityId is { } uid && uid >= 0)
                    s.UniversityId = uid;
                if (remote.Term is { } term && term >= 0)
                    s.Term = term;
                if (!skipTermStartDate && remote.TermStartDate is not null)
                {
                    var normalizedDate = string.IsNullOrWhiteSpace(remote.TermStartDate) ? null : remote.TermStartDate.Trim();
                    if (normalizedDate is null || Services.Timetable.ParseDate(normalizedDate) is not null)
                        s.TermStartDate = normalizedDate;
                }
                if (remote.SchoolOaUrl is not null)
                    s.SchoolOaUrl = remote.SchoolOaUrl.Trim();
                if (remote.EnableChaoxing is { } ec) s.EnableChaoxing = ec;
                if (remote.EnablePigai is { } ep) s.EnablePigai = ep;
                if (remote.EnableJwAcademic is { } ej) s.EnableJwAcademic = ej;
                if (remote.EnableUtilityModule is { } eu) s.EnableUtilityModule = eu;
                if (remote.EnableZcstCampusServices is { } ez) s.EnableZcstCampusServices = ez;
                if (remote.ThemeModeIndex is { } theme) s.ThemeModeIndex = Math.Clamp(theme, 0, 2);
                if (remote.WallpaperOpacityPercent is { } op) s.WallpaperOpacityPercent = Math.Clamp(op, 0, 85);
                if (remote.OpenLinksInApp is { } olia) s.OpenLinksInApp = olia;
                if (remote.ListGroupModeIndex is { } grp) s.ListGroupModeIndex = AppSettings.NormalizeListGroupMode(grp);
                if (remote.ListSortModeIndex is { } srt) s.ListSortModeIndex = AppSettings.NormalizeListSortMode(srt);
                if (remote.CompletedAutoArchiveDays is { } arch) s.CompletedAutoArchiveDays = AppSettings.NormalizeCompletedAutoArchiveDays(arch);
                if (remote.AutoRefreshMinutes is { } arm) s.AutoRefreshMinutes = AppSettings.NormalizeRefreshMinutes(arm);
                if (remote.ClassReminderMinutes is { } crm) s.ClassReminderMinutes = AppSettings.NormalizeClassReminderMinutes(crm);
                if (remote.NotifyOnNewHomework is { } nnh) s.NotifyOnNewHomework = nnh;
                if (remote.NotifyDueSoon is { } nds) s.NotifyDueSoon = nds;
                if (remote.DueSoonMinutes is { } dsm) s.DueSoonMinutes = AppSettings.NormalizeDueSoonMinutes(dsm);
                if (remote.NotifyOverdueDaily is { } nod) s.NotifyOverdue = nod;
                if (AppSettings.IsValidDigestTime(remote.OverdueDailyTime))
                    s.OverdueDigestTime = remote.OverdueDailyTime!;
                // 刻意不从远端配置覆盖 s.CloudPushEnabled：确保电脑端与安卓端的云推送开关相互独立
                if (remote.ElectricityAccount is not null) s.ElectricityAccount = remote.ElectricityAccount.Trim();
                if (remote.ElectricityRoomLabel is "0" or "1")
                    s.NotifyElectricityLowBalance = remote.ElectricityRoomLabel == "1";
                if (remote.ElectricityLowThreshold is { } elt && elt >= 0) s.ElectricityLowBalanceThreshold = elt;
                if (!string.IsNullOrWhiteSpace(remote.UpdateSource))
                    s.UpdateSource = UpdateService.NormalizeSourcePreference(remote.UpdateSource);

                if (remote.JwLoginUrl is not null && !string.Equals(_jwProfile.LoginUrl, remote.JwLoginUrl.Trim(), StringComparison.Ordinal))
                {
                    _jwProfile.LoginUrl = remote.JwLoginUrl.Trim();
                    JwLoginUrlInput = _jwProfile.LoginUrl;
                    await _jwProfileStore.SaveAsync(_jwProfile).ConfigureAwait(true);
                    OnPropertyChanged(nameof(HasJwProfile));
                }

                if (remote.ExamCache is not null)
                {
                    await ExamInfo.ApplyCloudSnapshotAsync(remote.ExamCache).ConfigureAwait(true);
                }
            }

            s.Save();
            _lastEnqueuedCloudAppConfigJson = SerializeCloudAppConfig(BuildCurrentCloudAppConfig());

            // 同步刷回内存可观察属性（界面立即生效）
            ThemeModeIndex = s.ThemeModeIndex;
            WallpaperOpacityPercent = s.WallpaperOpacityPercent;
            OpenLinksInApp = s.OpenLinksInApp;
            ListGroupModeIndex = s.ListGroupModeIndex;
            ListSortModeIndex = s.ListSortModeIndex;
            CompletedAutoArchiveDays = s.CompletedAutoArchiveDays;
            AutoRefreshMinutes = s.AutoRefreshMinutes;
            ClassReminderMinutes = s.ClassReminderMinutes;
            NotifyOnNewHomework = s.NotifyOnNewHomework;
            NotifyDueSoon = s.NotifyDueSoon;
            DueSoonMinutes = s.DueSoonMinutes;
            NotifyOverdue = s.NotifyOverdue;
            OverdueDigestTime = s.OverdueDigestTime;
            TermStartDate = CreateTermStartDate(s.TermStartDate);
            Electricity.SyncSettingsFromAppSettings();
            NotifyUpdateSourceChanged();
            InitCampusFromSettings();
            RebuildTimetable();
            RefreshTodayClasses();
            RaiseClassReminderHint();
            RefreshOverviewCards();
            NotifySettingsHubSummaries();
            RefreshBackgroundReminders();
            NotifyHomeWidgetsDirty();
            CloudConfigPulled?.Invoke();
            Synced?.Invoke(this, EventArgs.Empty);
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
