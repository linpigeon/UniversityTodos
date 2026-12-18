using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniversityTodos.Services;

namespace UniversityTodos.ViewModels;

public partial class MainViewModel
{
    private readonly CloudNotificationClient _cloudNotificationClient = new();
    private readonly CloudNotificationCursorStore _cloudNotificationCursorStore = new();
    private static WeakReference<MainViewModel>? _activeInstanceForPush;
    private bool _suppressCloudPushHooks;

    /// <summary>由 Android MainActivity.OnResume 调用：从系统电池设置页返回时立即刷新后台优化提示并补拉离线通知。</summary>
    public static void NotifyPlatformResumed()
    {
        if (_activeInstanceForPush is { } weak && weak.TryGetTarget(out var vm))
        {
            Dispatcher.UIThread.Post(() =>
            {
                vm.RefreshAndroidPushHealthUi();
                if (vm.CloudPushEnabled && vm.CloudSyncEnabled && vm._cloudSyncToken.Length >= 32)
                    _ = vm.PullCloudNotificationsAsync(silent: true);
            });
        }
    }

    [ObservableProperty]
    private bool _cloudPushEnabled = true;

    [ObservableProperty]
    private bool _isPullingCloudNotifications;

    [ObservableProperty]
    private string _cloudPushStatusText = "已开启 · 在线秒级提醒；手机退后台后自动定时拉取云端通知，课表与截止提醒由本机闹钟准时触发";

    public bool ShowAndroidPushControls => PlatformServices?.SupportsBackgroundPush == true;

    public bool ShowAndroidBatteryOptimizeHint =>
        PlatformServices?.SupportsBackgroundPush == true && PlatformServices.IsBatteryOptimizationIgnored == false;

    public string CloudPushBatteryStatusText =>
        PlatformServices?.SupportsBackgroundPush != true
            ? string.Empty
            : PlatformServices.IsBatteryOptimizationIgnored
                ? "电池优化已放行，后台提醒更稳定"
                : "系统当前启用了省电限制，退后台后云端通知可能延迟";

    private void InitCloudPushFromSettings()
    {
        _activeInstanceForPush = new WeakReference<MainViewModel>(this);
        _suppressCloudPushHooks = true;
        try
        {
            CloudPushEnabled = AppSettings.Current.CloudPushEnabled;
        }
        finally
        {
            _suppressCloudPushHooks = false;
        }
        UpdateCloudPushSummaryText();
    }

    private async Task InitializeCloudPushAsync()
    {
        RefreshBackgroundReminders();
        if (!CloudPushEnabled || !CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            UpdateCloudPushSummaryText();
            return;
        }

        if (PlatformServices?.SupportsBackgroundPush == true)
        {
            _ = SyncAndroidPushDeviceRegistrationAsync(enabled: true);
        }
        await PullCloudNotificationsAsync(silent: true).ConfigureAwait(true);
    }

    partial void OnCloudPushEnabledChanged(bool value)
    {
        if (_suppressCloudPushHooks) return;
        var s = AppSettings.Current;
        if (s.CloudPushEnabled != value)
        {
            s.CloudPushEnabled = value;
            s.Save();
        }
        RefreshBackgroundReminders();
        UpdateCloudPushSummaryText();

        if (CloudSyncEnabled && _cloudSyncToken.Length >= 32)
        {
            if (PlatformServices?.SupportsBackgroundPush == true)
                _ = SyncAndroidPushDeviceRegistrationAsync(enabled: value);
            if (value)
                _ = PullCloudNotificationsAsync(silent: true);
        }
    }

    /// <summary>
    /// 供 SSE 实时监听器调用：收到服务端广播的 <c>event: notification</c> 时去重并立即弹出系统通知。
    /// </summary>
    private async Task HandleSseNotificationEventAsync(CloudSyncEventPayload payload)
    {
        if (!CloudPushEnabled || payload.Items is not { Count: > 0 }) return;
        try
        {
            var fresh = await _cloudNotificationCursorStore
                .FilterAndRecordAsync(payload.Items)
                .ConfigureAwait(false);
            if (fresh.Count == 0) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!Notifier.IsAvailable) return;
                foreach (var item in fresh)
                {
                    Notifier.Show(new AppNotification(
                        string.IsNullOrWhiteSpace(item.Title) ? "大学事项综合待办" : item.Title,
                        item.Body,
                        "云端实时推送"));
                }
                CloudPushStatusText = $"最近收到实时推送：{DateTime.Now:HH:mm:ss}（{fresh[^1].Title}）";
            });
        }
        catch
        {
            // 实时通知异常不影响主同步链路
        }
    }

    /// <summary>
    /// 重新规划未来 48 小时本机精准闹钟（课表/DDL/逾期汇总）并同步给平台调度器（Android AlarmManager + JobScheduler）。
    /// </summary>
    public void RefreshBackgroundReminders()
    {
        if (App.DeferInitialLoad || Avalonia.Application.Current is null) return;
        try
        {
            var settings = AppSettings.Current;
            var alarms = LocalAlarmPlanner.Plan(_scheduleFile, _reminderTodos, settings, DateTimeOffset.Now);
            var cloudPullEnabled = settings.CloudSyncEnabled
                                   && settings.CloudPushEnabled
                                   && _cloudSyncToken.Length >= 32;
            var interval = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(
                settings.CloudPushBackgroundIntervalMinutes);
            PlatformServices?.SyncBackgroundReminders(alarms, cloudPullEnabled, interval);
        }
        catch
        {
            // 平台调度失败不阻塞主界面
        }
        RefreshAndroidPushHealthUi();
    }

    public void RefreshAndroidPushHealthUi()
    {
        OnPropertyChanged(nameof(ShowAndroidPushControls));
        OnPropertyChanged(nameof(ShowAndroidBatteryOptimizeHint));
        OnPropertyChanged(nameof(CloudPushBatteryStatusText));
        UpdateCloudPushSummaryText();
    }

    private void UpdateCloudPushSummaryText()
    {
        if (!CloudPushEnabled)
        {
            CloudPushStatusText = "已关闭云端推送（本机课表与截止提醒仍按上方开关工作）";
            return;
        }
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            CloudPushStatusText = PlatformServices?.SupportsBackgroundPush == true
                ? "本地精准闹钟已就绪；登录云账号并开启云同步后将自动启用云端新作业推送"
                : "登录云账号并开启云同步后，可实时接收云端新作业与水电预警通知";
            return;
        }

        CloudPushStatusText = PlatformServices?.SupportsBackgroundPush == true
            ? "已启用安卓自适应推送：在线秒达 + 退后台定时拉取收件箱 + 本机精准闹钟"
            : (_cloudSyncRealtimeConnected
                ? "已启用 · 实时通知通道在线（SSE 秒级送达）"
                : "已启用 · 等待实时通道重连，启动时自动补拉离线通知");
    }

    /// <summary>
    /// 安卓端自动向统一云服务注册/更新为 <c>android_pull</c> 类别：
    /// 无需华为 Push Token、无需任何第三方 App，服务端轮询后写入离线收件箱 + SSE 广播。
    /// </summary>
    private async Task SyncAndroidPushDeviceRegistrationAsync(bool enabled)
    {
        if (PlatformServices?.SupportsBackgroundPush != true) return;
        var token = _cloudSyncToken;
        var serverUrl = CloudSyncUrl;
        var deviceId = AppSettings.Current.CloudSyncDeviceId;
        if (token.Length < 32 || string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(deviceId))
            return;

        try
        {
            if (!enabled)
            {
                await _cloudNotificationClient.PatchPushDeviceAsync(
                    serverUrl,
                    token,
                    deviceId,
                    new CloudPushDevicePatchRequest { PushEnabled = false }).ConfigureAwait(false);
                return;
            }

            var sessions = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var ykt = await _sessionStore.LoadAsync().ConfigureAwait(false);
                if (ykt is { HasValue: true })
                    sessions["ykt"] = ykt.ToSession().CookieHeader;
            }
            catch { }
            try
            {
                var cx = await _chaoxingStore.LoadAsync().ConfigureAwait(false);
                if (cx is { HasValue: true } && !string.IsNullOrWhiteSpace(cx.CookieHeader))
                    sessions["chaoxing"] = cx.CookieHeader;
            }
            catch { }
            try
            {
                var pg = await _pigaiStore.LoadAsync().ConfigureAwait(false);
                if (pg is { HasValue: true } && !string.IsNullOrWhiteSpace(pg.CookieHeader))
                    sessions["pigai"] = pg.CookieHeader;
            }
            catch { }

            var s = AppSettings.Current;
            var req = new CloudPushDeviceRegisterRequest
            {
                ContractVersion = 3,
                PushEnabled = true,
                PushCategory = "android_pull",
                PushToken = string.Empty,
                EnableSseNotifications = true,
                Sessions = sessions,
                Term = s.Term,
                UniversityId = s.UniversityId,
                TermStartDate = s.TermStartDate ?? string.Empty,
                Utility = new CloudPushDeviceUtilityDto
                {
                    ElectricityAccount = s.ElectricityAccount ?? string.Empty,
                    ElectricityLowThreshold = s.ElectricityLowBalanceThreshold,
                    NotifyElectricityLowBalance = s.NotifyElectricityLowBalance,
                    NotifyWaterBill = true,
                },
                Reminders = new CloudPushDeviceRemindersDto
                {
                    NotifyOnNewHomework = s.NotifyOnNewHomework,
                    NotifyDueSoon = s.NotifyDueSoon,
                    DueSoonMinutes = AppSettings.NormalizeDueSoonMinutes(s.DueSoonMinutes),
                    NotifyOverdue = s.NotifyOverdue,
                    OverdueDigestTime = AppSettings.IsValidDigestTime(s.OverdueDigestTime) ? s.OverdueDigestTime : "08:00",
                    ClassReminderMinutes = AppSettings.NormalizeClassReminderMinutes(s.ClassReminderMinutes),
                },
            };

            await _cloudNotificationClient.RegisterPushDeviceAsync(serverUrl, token, deviceId, req)
                .ConfigureAwait(false);
        }
        catch
        {
            // 服务端未开启推送模块或网络波动时静默降级，不影响云同步与本地闹钟
        }
    }

    [RelayCommand]
    private Task PullCloudNotificationsNowAsync() => PullCloudNotificationsAsync(silent: false);

    private async Task PullCloudNotificationsAsync(bool silent)
    {
        if (IsPullingCloudNotifications) return;
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            if (!silent) CloudPushStatusText = "请先在「账号」页登录云账号并开启云同步";
            return;
        }

        IsPullingCloudNotifications = true;
        try
        {
            var count = await _cloudNotificationClient.PullAndShowAsync(
                CloudSyncUrl,
                _cloudSyncToken,
                Notifier,
                _cloudNotificationCursorStore,
                attribution: "云端推送").ConfigureAwait(true);

            if (!silent)
            {
                CloudPushStatusText = count > 0
                    ? $"已拉取并弹出 {count} 条新的云端通知（{DateTime.Now:HH:mm:ss}）"
                    : $"检查完成，暂无未读云端通知（{DateTime.Now:HH:mm:ss}）";
            }
            else if (count > 0)
            {
                CloudPushStatusText = $"启动补拉 {count} 条离线云端通知（{DateTime.Now:HH:mm:ss}）";
            }
        }
        catch (Exception ex)
        {
            if (!silent) CloudPushStatusText = $"拉取云端通知失败：{ex.Message}";
        }
        finally
        {
            IsPullingCloudNotifications = false;
        }
    }

    [RelayCommand]
    private void OpenBatteryOptimizationSettings()
    {
        var err = PlatformServices?.OpenBatteryOptimizationSettings();
        if (!string.IsNullOrWhiteSpace(err))
            CloudPushStatusText = err;
        else
            CloudPushStatusText = "请在系统页面中将本应用电池策略设为「无限制」，返回后自动生效";
    }
}
