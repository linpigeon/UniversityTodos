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
    private static readonly string[] CloudPushChannelTypes =
        [string.Empty, "ntfy", "bark", "gotify", "dengdeng", "wecom", "feishu", "dingtalk", "webhook"];

    private static readonly int[] CloudPushIntervalOptions = [15, 30, 60];
    private static readonly int[] LiveClassLeadOptions = [30, 45, 60, 90];

    private readonly CloudNotificationClient _cloudNotificationClient = new();
    private readonly CloudNotificationCursorStore _cloudNotificationCursorStore = new();
    private static WeakReference<MainViewModel>? _activeInstanceForPush;
    private CancellationTokenSource? _pushRegisterDebounceCts;
    private bool _suppressCloudPushHooks;

    /// <summary>由 Android MainActivity.OnResume 调用：从系统设置页返回时恢复时钟、刷新健康提示、对账小组件勾选、同步实况并补拉离线通知。</summary>
    public static void NotifyPlatformResumed()
    {
        if (_activeInstanceForPush is { } weak && weak.TryGetTarget(out var vm))
        {
            Dispatcher.UIThread.Post(() =>
            {
                vm.SetClockPaused(false);
                vm.RefreshAndroidPushHealthUi();
                _ = vm.ReconcileLocalStateFromDiskAsync();
                vm.NotifyHomeWidgetsDirty();
                PlatformServices?.SyncLiveClassNotification();
                if (vm.CloudPushEnabled && vm.CloudSyncEnabled && vm._cloudSyncToken.Length >= 32)
                    _ = vm.PullCloudNotificationsAsync(silent: true);
            });
        }
    }

    /// <summary>由 Android MainActivity.OnStop 调用：退至后台后暂停 UI 分钟时钟减少空转。</summary>
    public static void NotifyPlatformBackgrounded()
    {
        if (_activeInstanceForPush is { } weak && weak.TryGetTarget(out var vm))
        {
            Dispatcher.UIThread.Post(() => vm.SetClockPaused(true));
        }
    }

    [ObservableProperty]
    private bool _cloudPushEnabled = true;

    [ObservableProperty]
    private bool _isPullingCloudNotifications;

    [ObservableProperty]
    private bool _isTestingCloudPush;

    [ObservableProperty]
    private bool _isTriggeringCloudPoll;

    [ObservableProperty]
    private bool _isSavingCloudPushChannel;

    [ObservableProperty]
    private string _cloudPushStatusText = "已开启 · 在线秒级提醒；手机退后台后自动定时拉取云端通知，课表与截止提醒由本机闹钟准时触发";

    [ObservableProperty]
    private string _cloudPushServerSummaryText = string.Empty;

    [ObservableProperty]
    private int _cloudPushBackgroundIntervalIndex;

    [ObservableProperty]
    private int _cloudPushBackgroundIntervalMinutes = 15;

    [ObservableProperty]
    private int _cloudPushChannelTypeIndex;

    [ObservableProperty]
    private string _cloudPushChannelUrl = string.Empty;

    [ObservableProperty]
    private string _cloudPushChannelToken = string.Empty;

    [ObservableProperty]
    private bool _androidLiveClassEnabled;

    [ObservableProperty]
    private int _androidLiveClassLeadMinutesIndex = 1;

    [ObservableProperty]
    private int _androidLiveClassLeadMinutes = LiveClassNotificationPlanner.DefaultLeadMinutes;

    [ObservableProperty]
    private bool _androidLiveClassKeepAliveSse = true;

    public bool ShowAndroidPushControls => PlatformServices?.SupportsBackgroundPush == true;

    public bool ShowAndroidLiveClassControls => PlatformServices?.SupportsLiveClassNotification == true;

    public string CloudPushDeviceBadgeText
    {
        get
        {
            var devId = (AppSettings.Current.CloudSyncDeviceId ?? string.Empty).Trim();
            var identity = CloudDeviceIdentity.DetectCurrent();
            var devName = !string.IsNullOrWhiteSpace(CloudAccountDeviceName)
                ? CloudAccountDeviceName
                : identity.DeviceName;
            var roleLabel = ShowAndroidPushControls
                ? "安卓自适应推送（本机独立开关）"
                : "桌面端 SSE 实时接收（本机独立开关）";
            return devId.Length > 0
                ? $"当前推送设备：{devName}（{devId}）· {roleLabel}"
                : $"当前推送设备：{devName} · {roleLabel}";
        }
    }

    public bool HasCloudPushServerSummary => !string.IsNullOrWhiteSpace(CloudPushServerSummaryText);

    partial void OnCloudPushServerSummaryTextChanged(string value) =>
        OnPropertyChanged(nameof(HasCloudPushServerSummary));

    public bool ShowAndroidBatteryOptimizeHint =>
        PlatformServices?.SupportsBackgroundPush == true && PlatformServices.IsBatteryOptimizationIgnored == false;

    public bool ShowAndroid16LivePermissionButton =>
        ShowAndroidLiveClassControls
        && PlatformServices?.IsAndroid16LiveUpdatesSupported == true
        && PlatformServices.CanPostPromotedLiveUpdates == false;

    public bool CloudPushHasExternalChannel => CloudPushChannelTypeIndex > 0;

    public bool CloudPushChannelNeedsToken =>
        CloudPushChannelTypeIndex is 1 or 2 or 3 or 4 or 8; // ntfy / bark / gotify / dengdeng / webhook

    public string CloudPushChannelUrlPlaceholder => GetSelectedExternalChannelType() switch
    {
        "ntfy" => "例如：https://ntfy.sh/my-university-todo",
        "bark" => "例如：https://api.day.app/push",
        "gotify" => "例如：https://gotify.example.com/message",
        "dengdeng" => "例如：https://dengdeng.example.com/push",
        "wecom" => "例如：https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=...",
        "feishu" => "例如：https://open.feishu.cn/open-apis/bot/v2/hook/...",
        "dingtalk" => "例如：https://oapi.dingtalk.com/robot/send?access_token=...",
        "webhook" => "例如：https://your-server.example.com/hook",
        _ => "未启用外部通道（留空）",
    };

    public string CloudPushBatteryStatusText =>
        PlatformServices?.SupportsBackgroundPush != true
            ? string.Empty
            : PlatformServices.IsBatteryOptimizationIgnored
                ? "电池优化已放行，后台提醒更稳定"
                : "系统当前启用了省电限制，退后台后云端通知可能延迟";

    public string AndroidLiveClassStatusText
    {
        get
        {
            if (!ShowAndroidLiveClassControls) return string.Empty;
            if (!AndroidLiveClassEnabled)
                return "关闭状态 · 开启后会在锁屏和通知栏顶部实时显示当前上课进度条与下节课倒计时";
            if (PlatformServices?.IsAndroid16LiveUpdatesSupported == true)
            {
                return PlatformServices.CanPostPromotedLiveUpdates
                    ? "已就绪 · Android 16 原生实况胶囊已启用，有课时自动置顶并展示进度"
                    : "运行在 Android 16+，建议授予「实况通知」权限以升级为状态栏实况胶囊";
            }
            return AndroidLiveClassKeepAliveSse && CloudPushEnabled && CloudSyncEnabled
                ? "通用课程实况已启用（锁屏/通知栏置顶进度条 + 云推送 SSE 长连保活）"
                : "通用课程实况已启用（有课时在锁屏与通知栏置顶展示倒计时与进度条，无课自动收起）";
        }
    }

    private void InitCloudPushFromSettings()
    {
        _activeInstanceForPush = new WeakReference<MainViewModel>(this);
        var s = AppSettings.Current;
        _suppressCloudPushHooks = true;
        try
        {
            CloudPushEnabled = s.CloudPushEnabled;
            CloudPushBackgroundIntervalMinutes = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(s.CloudPushBackgroundIntervalMinutes);
            CloudPushBackgroundIntervalIndex = MapIntervalToIndex(CloudPushBackgroundIntervalMinutes);

            var normalizedType = AppSettings.NormalizeExternalPushChannelType(s.CloudPushExternalChannelType);
            var typeIdx = Array.IndexOf(CloudPushChannelTypes, normalizedType);
            CloudPushChannelTypeIndex = typeIdx >= 0 ? typeIdx : 0;
            CloudPushChannelUrl = s.CloudPushExternalChannelUrl ?? string.Empty;
            CloudPushChannelToken = s.CloudPushExternalChannelToken ?? string.Empty;

            AndroidLiveClassEnabled = s.AndroidLiveClassNotificationEnabled;
            AndroidLiveClassLeadMinutes = LiveClassNotificationPlanner.NormalizeLeadMinutes(s.AndroidLiveClassLeadMinutes);
            AndroidLiveClassLeadMinutesIndex = MapLeadMinutesToIndex(AndroidLiveClassLeadMinutes);
            AndroidLiveClassKeepAliveSse = s.AndroidLiveClassKeepAliveSse;
        }
        finally
        {
            _suppressCloudPushHooks = false;
        }
        NotifyExternalChannelProperties();
        UpdateCloudPushSummaryText();
        OnPropertyChanged(nameof(CloudPushDeviceBadgeText));
        OnPropertyChanged(nameof(AndroidLiveClassStatusText));
    }

    private async Task InitializeCloudPushAsync()
    {
        RefreshBackgroundReminders();
        PlatformServices?.SyncLiveClassNotification();
        if (!CloudPushEnabled || !CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            UpdateCloudPushSummaryText();
            return;
        }

        if (ShouldRegisterCloudPushDevice())
        {
            await SyncAndroidPushDeviceRegistrationAsync(enabled: true).ConfigureAwait(true);
            _ = RefreshCloudPushDeviceStatusAsync();
        }
        await PullCloudNotificationsAsync(silent: true).ConfigureAwait(true);
    }

    private bool ShouldRegisterCloudPushDevice() =>
        PlatformServices?.SupportsBackgroundPush == true
        || !string.IsNullOrWhiteSpace(AppSettings.NormalizeExternalPushChannelType(AppSettings.Current.CloudPushExternalChannelType));

    /// <summary>会话重新登录或提醒/水电设置更新后，防抖 2 秒自动将最新凭据与配置同步到云推送服务端。</summary>
    internal void ScheduleCloudPushRegistrationSync()
    {
        if (!CloudPushEnabled || !CloudSyncEnabled || _cloudSyncToken.Length < 32) return;
        if (!ShouldRegisterCloudPushDevice()) return;

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var prev = Interlocked.Exchange(ref _pushRegisterDebounceCts, cts);
        try { prev?.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                    await SyncAndroidPushDeviceRegistrationAsync(enabled: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                cts.Dispose();
            }
        });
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
        PlatformServices?.SyncLiveClassNotification();
        UpdateCloudPushSummaryText();
        OnPropertyChanged(nameof(AndroidLiveClassStatusText));

        if (CloudSyncEnabled && _cloudSyncToken.Length >= 32)
        {
            if (ShouldRegisterCloudPushDevice() || (!value && HasCloudPushServerSummary))
                _ = SyncAndroidPushDeviceRegistrationAsync(enabled: value);
            if (value)
                _ = PullCloudNotificationsAsync(silent: true);
        }
    }

    partial void OnCloudPushBackgroundIntervalIndexChanged(int value)
    {
        if (_suppressCloudPushHooks) return;
        var minutes = CloudPushIntervalOptions[Math.Clamp(value, 0, CloudPushIntervalOptions.Length - 1)];
        CloudPushBackgroundIntervalMinutes = minutes;
    }

    partial void OnCloudPushBackgroundIntervalMinutesChanged(int value)
    {
        var normalized = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(value);
        if (normalized != value)
        {
            CloudPushBackgroundIntervalMinutes = normalized;
            return;
        }
        if (_suppressCloudPushHooks) return;
        var s = AppSettings.Current;
        if (s.CloudPushBackgroundIntervalMinutes != normalized)
        {
            s.CloudPushBackgroundIntervalMinutes = normalized;
            s.Save();
        }
        RefreshBackgroundReminders();
        UpdateCloudPushSummaryText();
    }

    partial void OnCloudPushChannelTypeIndexChanged(int value)
    {
        NotifyExternalChannelProperties();
        if (_suppressCloudPushHooks) return;
        if (value == 0)
        {
            // 切回「不启用外部通道」时立即落盘并同步回 android_pull
            var s = AppSettings.Current;
            s.CloudPushExternalChannelType = string.Empty;
            s.Save();
            UpdateCloudPushSummaryText();
            ScheduleCloudPushRegistrationSync();
        }
    }

    partial void OnAndroidLiveClassEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(AndroidLiveClassStatusText));
        OnPropertyChanged(nameof(ShowAndroid16LivePermissionButton));
        if (_suppressCloudPushHooks) return;
        var s = AppSettings.Current;
        if (s.AndroidLiveClassNotificationEnabled != value)
        {
            s.AndroidLiveClassNotificationEnabled = value;
            s.Save();
        }
        PlatformServices?.SyncLiveClassNotification();
    }

    partial void OnAndroidLiveClassLeadMinutesIndexChanged(int value)
    {
        if (_suppressCloudPushHooks) return;
        var minutes = LiveClassLeadOptions[Math.Clamp(value, 0, LiveClassLeadOptions.Length - 1)];
        AndroidLiveClassLeadMinutes = minutes;
    }

    partial void OnAndroidLiveClassLeadMinutesChanged(int value)
    {
        var normalized = LiveClassNotificationPlanner.NormalizeLeadMinutes(value);
        if (normalized != value)
        {
            AndroidLiveClassLeadMinutes = normalized;
            return;
        }
        if (_suppressCloudPushHooks) return;
        var s = AppSettings.Current;
        if (s.AndroidLiveClassLeadMinutes != normalized)
        {
            s.AndroidLiveClassLeadMinutes = normalized;
            s.Save();
        }
        PlatformServices?.SyncLiveClassNotification();
    }

    partial void OnAndroidLiveClassKeepAliveSseChanged(bool value)
    {
        OnPropertyChanged(nameof(AndroidLiveClassStatusText));
        if (_suppressCloudPushHooks) return;
        var s = AppSettings.Current;
        if (s.AndroidLiveClassKeepAliveSse != value)
        {
            s.AndroidLiveClassKeepAliveSse = value;
            s.Save();
        }
        PlatformServices?.SyncLiveClassNotification();
    }

    private void NotifyExternalChannelProperties()
    {
        OnPropertyChanged(nameof(CloudPushHasExternalChannel));
        OnPropertyChanged(nameof(CloudPushChannelNeedsToken));
        OnPropertyChanged(nameof(CloudPushChannelUrlPlaceholder));
    }

    private string GetSelectedExternalChannelType() =>
        CloudPushChannelTypes[Math.Clamp(CloudPushChannelTypeIndex, 0, CloudPushChannelTypes.Length - 1)];

    private static int MapIntervalToIndex(int minutes)
    {
        var normalized = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(minutes);
        if (normalized <= 20) return 0;
        if (normalized <= 45) return 1;
        return 2;
    }

    private static int MapLeadMinutesToIndex(int minutes)
    {
        var normalized = LiveClassNotificationPlanner.NormalizeLeadMinutes(minutes);
        if (normalized <= 35) return 0;
        if (normalized <= 52) return 1;
        if (normalized <= 75) return 2;
        return 3;
    }

    /// <summary>
    /// 供 SSE 实时监听器调用：收到服务端广播的 <c>event: notification</c> 时去重并立即弹出系统通知。
    /// </summary>
    private async Task HandleSseNotificationEventAsync(CloudSyncEventPayload payload)
    {
        if (!CloudPushEnabled || payload.Items is not { Count: > 0 }) return;
        try
        {
            var selfDeviceId = AppSettings.Current.CloudSyncDeviceId;
            var maxSeq = 0L;
            var relevant = new List<CloudNotificationItem>(payload.Items.Count);
            foreach (var item in payload.Items)
            {
                if (item is null) continue;
                if (item.Seq > maxSeq) maxSeq = item.Seq;
                if (string.IsNullOrWhiteSpace(item.SourceDeviceId) && !string.IsNullOrWhiteSpace(payload.SourceDeviceId))
                    item.SourceDeviceId = payload.SourceDeviceId;
                if (CloudNotificationClient.ShouldDeliverToDevice(item, selfDeviceId))
                    relevant.Add(item);
            }

            var fresh = await _cloudNotificationCursorStore
                .FilterAndRecordAsync(relevant, maxSeq)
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
    /// 重新规划未来 48 小时本机精准闹钟（课表/DDL/逾期汇总）并同步给平台调度器（Android AlarmManager + JobScheduler + LiveClass）。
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
            PlatformServices?.SyncLiveClassNotification();
        }
        catch
        {
            // 平台调度失败不阻塞主界面
        }
        NotifyHomeWidgetsDirty();
        RefreshAndroidPushHealthUi();
    }

    public void RefreshAndroidPushHealthUi()
    {
        OnPropertyChanged(nameof(ShowAndroidPushControls));
        OnPropertyChanged(nameof(ShowAndroidLiveClassControls));
        OnPropertyChanged(nameof(ShowAndroidBatteryOptimizeHint));
        OnPropertyChanged(nameof(ShowAndroid16LivePermissionButton));
        OnPropertyChanged(nameof(CloudPushBatteryStatusText));
        OnPropertyChanged(nameof(CloudPushDeviceBadgeText));
        OnPropertyChanged(nameof(AndroidLiveClassStatusText));
        OnPropertyChanged(nameof(SettingsCloudPushSummary));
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

        var extType = AppSettings.NormalizeExternalPushChannelType(AppSettings.Current.CloudPushExternalChannelType);
        var hasExt = extType.Length > 0 && !string.IsNullOrWhiteSpace(AppSettings.Current.CloudPushExternalChannelUrl);
        if (PlatformServices?.SupportsBackgroundPush == true)
        {
            var interval = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(
                AppSettings.Current.CloudPushBackgroundIntervalMinutes);
            CloudPushStatusText = hasExt
                ? $"已启用双保险推送：外部通道（{extType}）+ 后台每 {interval} 分钟收件箱 + 本机精准闹钟"
                : $"已启用安卓自适应推送：在线秒达 + 退后台每 {interval} 分钟拉收件箱 + 本机精准闹钟";
            return;
        }

        CloudPushStatusText = hasExt
            ? $"已启用 · 实时 SSE + 外部推送通道（{extType}）"
            : (_cloudSyncRealtimeConnected
                ? "已启用 · 实时通知通道在线（SSE 秒级送达）"
                : "已启用 · 等待实时通道重连，启动时自动补拉离线通知");
    }

    /// <summary>按当前运行平台与外部通道配置解析应上报给服务端的推送类别，避免桌面端被误识别为安卓自适应。</summary>
    internal static string ResolvePushCategory(bool supportsBackgroundPush, bool hasExternalChannels) =>
        hasExternalChannels
            ? "auto"
            : (supportsBackgroundPush ? "android_pull" : "sse_only");

    /// <summary>构造当前外部通道列表（供设备注册与单元测试复用）。</summary>
    internal static List<CloudPushChannelConfig> BuildExternalPushChannels(AppSettings s, bool? isAndroid = null)
    {
        var type = AppSettings.NormalizeExternalPushChannelType(s.CloudPushExternalChannelType);
        var url = (s.CloudPushExternalChannelUrl ?? string.Empty).Trim();
        if (type.Length == 0 || url.Length == 0)
            return [];

        var androidSide = isAndroid ?? (PlatformServices?.SupportsBackgroundPush == true || OperatingSystem.IsAndroid());
        var labelPrefix = androidSide ? "安卓端" : "电脑端";
        return
        [
            new CloudPushChannelConfig
            {
                Type = type,
                Url = url,
                Token = (s.CloudPushExternalChannelToken ?? string.Empty).Trim(),
                Name = $"{labelPrefix} {type}",
                Enabled = true,
            },
        ];
    }

    /// <summary>
    /// 向统一云服务注册/更新设备推送配置：
    /// - 安卓端无外部通道时使用 <c>android_pull</c>（离线收件箱 + SSE）；
    /// - 桌面端无外部通道时使用 <c>sse_only</c>（仅在线 SSE 实时通知）；
    /// - 任一端配置了外部通道时自动切为 <c>auto</c>（外部通道 + 离线收件箱 + SSE 并行投递）。
    /// </summary>
    private async Task<CloudPushDeviceRegisterResponse?> SyncAndroidPushDeviceRegistrationAsync(bool enabled)
    {
        var token = _cloudSyncToken;
        var serverUrl = CloudSyncUrl;
        var deviceId = AppSettings.Current.CloudSyncDeviceId;
        if (token.Length < 32 || string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(deviceId))
            return null;

        try
        {
            if (!enabled)
            {
                await _cloudNotificationClient.PatchPushDeviceAsync(
                    serverUrl,
                    token,
                    deviceId,
                    new CloudPushDevicePatchRequest { PushEnabled = false }).ConfigureAwait(false);
                return null;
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
            var isAndroid = PlatformServices?.SupportsBackgroundPush == true;
            var channels = BuildExternalPushChannels(s, isAndroid);
            var pushCategory = ResolvePushCategory(isAndroid, channels.Count > 0);
            var resolvedTerm = AppSettings.ResolveDisplayTerm(s.Term);
            var resolvedUniversityId = s.UniversityId > 0 ? s.UniversityId : AppSettings.ZcstUniversityId;

            var req = new CloudPushDeviceRegisterRequest
            {
                ContractVersion = 3,
                PushEnabled = true,
                PushCategory = pushCategory,
                PushToken = string.Empty,
                EnableSseNotifications = true,
                Channels = channels,
                Sessions = sessions,
                Term = resolvedTerm,
                UniversityId = resolvedUniversityId,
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

            return await _cloudNotificationClient.RegisterPushDeviceAsync(serverUrl, token, deviceId, req)
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task RefreshCloudPushDeviceStatusAsync()
    {
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32) return;
        var deviceId = AppSettings.Current.CloudSyncDeviceId;
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        try
        {
            var status = await _cloudNotificationClient.GetPushDeviceStatusAsync(
                CloudSyncUrl, _cloudSyncToken, deviceId).ConfigureAwait(true);
            if (status is null)
            {
                CloudPushServerSummaryText = string.Empty;
                return;
            }

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(status.AllocationLabel))
                parts.Add($"云端通道：{status.AllocationLabel}");
            if (status.ActiveChannelCount > 0)
                parts.Add($"外部通道 {status.ActiveChannelCount} 个");
            if (status.LastPollAt > 0)
            {
                var pollTime = DateTimeOffset.FromUnixTimeMilliseconds(status.LastPollAt).ToLocalTime();
                parts.Add($"上次云端轮询 {pollTime:MM-dd HH:mm}");
            }
            if (!string.IsNullOrWhiteSpace(status.LastPollError))
                parts.Add($"轮询提示：{status.LastPollError}");
            else if (!string.IsNullOrWhiteSpace(status.LastPushError))
                parts.Add($"推送提示：{status.LastPushError}");

            CloudPushServerSummaryText = string.Join(" · ", parts);
        }
        catch
        {
            // 查询状态失败不影响主功能
        }
    }

    [RelayCommand]
    private async Task SaveCloudPushChannelAsync()
    {
        if (IsSavingCloudPushChannel) return;
        var type = GetSelectedExternalChannelType();
        var url = (CloudPushChannelUrl ?? string.Empty).Trim();
        var token = (CloudPushChannelToken ?? string.Empty).Trim();

        if (type.Length > 0)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                CloudPushStatusText = "外部推送通道地址必须以 https:// 开头";
                return;
            }
        }

        IsSavingCloudPushChannel = true;
        try
        {
            var s = AppSettings.Current;
            s.CloudPushExternalChannelType = type;
            s.CloudPushExternalChannelUrl = type.Length > 0 ? url : string.Empty;
            s.CloudPushExternalChannelToken = type.Length > 0 ? token : string.Empty;
            s.Save();

            UpdateCloudPushSummaryText();
            if (CloudPushEnabled && CloudSyncEnabled && _cloudSyncToken.Length >= 32)
            {
                var resp = await SyncAndroidPushDeviceRegistrationAsync(enabled: true).ConfigureAwait(true);
                await RefreshCloudPushDeviceStatusAsync().ConfigureAwait(true);
                CloudPushStatusText = resp?.Ok == true
                    ? (type.Length > 0
                        ? $"外部推送通道（{type}）已保存并同步到云端，可点击「发送测试推送」验证"
                        : "已停用外部通道并切回内建自适应推送")
                    : "已保存到本地（请确认云账号已登录且服务端推送模块已启用）";
            }
            else
            {
                CloudPushStatusText = type.Length > 0
                    ? $"已保存外部通道（{type}），登录云账号并开启云同步后自动生效"
                    : "已停用外部推送通道";
            }
        }
        catch (Exception ex)
        {
            CloudPushStatusText = $"保存推送通道失败：{ex.Message}";
        }
        finally
        {
            IsSavingCloudPushChannel = false;
        }
    }

    [RelayCommand]
    private async Task SendCloudPushTestAsync()
    {
        if (IsTestingCloudPush) return;
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            CloudPushStatusText = "请先在「账号」页登录云账号并开启云同步";
            return;
        }
        if (!CloudPushEnabled)
        {
            CloudPushStatusText = "请先开启「接收云端推送与后台提醒」开关";
            return;
        }

        IsTestingCloudPush = true;
        try
        {
            CloudPushStatusText = "正在同步设备配置并请求云端发送测试推送…";
            var reg = await SyncAndroidPushDeviceRegistrationAsync(enabled: true).ConfigureAwait(true);
            if (reg is null)
            {
                CloudPushStatusText = "设备注册失败：请检查网络连接或确认云服务已开启推送模块";
                return;
            }

            var res = await _cloudNotificationClient.SendTestPushAsync(
                CloudSyncUrl, _cloudSyncToken, AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);
            // 立即顺带补拉一次收件箱，确保即使 SSE 短暂未连也能看到测试弹窗
            var pulled = await _cloudNotificationClient.PullAndShowAsync(
                CloudSyncUrl, _cloudSyncToken, Notifier, _cloudNotificationCursorStore,
                attribution: "云端测试推送", deviceId: AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);
            await RefreshCloudPushDeviceStatusAsync().ConfigureAwait(true);

            CloudPushStatusText = res.Ok
                ? (pulled > 0
                    ? $"测试推送已送达并弹出通知（{DateTime.Now:HH:mm:ss}）"
                    : $"云端已投递测试推送（通道：{res.AllocatedService ?? reg.AllocatedService ?? "已分配"}，{DateTime.Now:HH:mm:ss}）")
                : $"测试推送失败：{res.Error ?? "未知错误"}";
        }
        catch (Exception ex)
        {
            CloudPushStatusText = $"发送测试推送失败：{ex.Message}";
        }
        finally
        {
            IsTestingCloudPush = false;
        }
    }

    [RelayCommand]
    private async Task TriggerCloudPollNowAsync()
    {
        if (IsTriggeringCloudPoll) return;
        if (!CloudSyncEnabled || _cloudSyncToken.Length < 32)
        {
            CloudPushStatusText = "请先在「账号」页登录云账号并开启云同步";
            return;
        }
        if (!CloudPushEnabled)
        {
            CloudPushStatusText = "请先开启「接收云端推送与后台提醒」开关";
            return;
        }

        IsTriggeringCloudPoll = true;
        try
        {
            CloudPushStatusText = "正在上传最新学习平台登录态并触发云端立即轮询…";
            await SyncAndroidPushDeviceRegistrationAsync(enabled: true).ConfigureAwait(true);
            var poll = await _cloudNotificationClient.TriggerCloudPollAsync(
                CloudSyncUrl, _cloudSyncToken, AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);
            var pulled = await _cloudNotificationClient.PullAndShowAsync(
                CloudSyncUrl, _cloudSyncToken, Notifier, _cloudNotificationCursorStore,
                attribution: "云端推送", deviceId: AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);
            await RefreshCloudPushDeviceStatusAsync().ConfigureAwait(true);

            if (!string.IsNullOrWhiteSpace(poll.Error))
                CloudPushStatusText = $"云端轮询完成，但出现提示：{poll.Error}";
            else if (poll.Skipped)
                CloudPushStatusText = $"云端轮询已跳过：{poll.Reason ?? "无需重复轮询"}";
            else
                CloudPushStatusText = $"云端轮询完成：发现 {poll.NewHomeworkCount} 条新动态，本机弹出 {pulled} 条（{DateTime.Now:HH:mm:ss}）";
        }
        catch (Exception ex)
        {
            CloudPushStatusText = $"触发云端轮询失败：{ex.Message}";
        }
        finally
        {
            IsTriggeringCloudPoll = false;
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
                attribution: "云端推送",
                deviceId: AppSettings.Current.CloudSyncDeviceId).ConfigureAwait(true);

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

    [RelayCommand]
    private void OpenLiveUpdatesPermission()
    {
        var err = PlatformServices?.OpenLiveUpdatesPermissionSettings();
        if (!string.IsNullOrWhiteSpace(err))
            CloudPushStatusText = err;
    }
}
