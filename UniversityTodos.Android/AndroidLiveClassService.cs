using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using UniversityTodos.Android.Widgets;
using UniversityTodos.Services;

namespace UniversityTodos.Android;

/// <summary>
/// 安卓「通用课程实况通知」与可选云推送 SSE 保活前台服务：
/// <list type="bullet">
///   <item>在 Android 16（API 36+）上自动通过 <c>setRequestPromotedOngoing(true)</c> 与 <c>setShortCriticalText</c>
///   升级为原生 Live Updates 状态栏实况胶囊与锁屏顶卡；</item>
///   <item>在 Android 8–15（含 HarmonyOS 4.x）上展示为锁屏与通知栏置顶的实时课程倒计时 / 上课进度条卡片；</item>
///   <item>开启「实况 + 云推送保活」时，前台服务顺带维持 <c>GET /v1/events</c> 轻量 SSE 长连接，
///   在应用退后台后仍可秒级收到云端新作业与水电预警通知。</item>
/// </list>
/// </summary>
[Service(
    Name = "com.CompanyName.UniversityTodos.LiveClassService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
internal sealed class AndroidLiveClassService : Service
{
    internal const string LiveChannelId = "universitytodos.live_class";
    private const string LiveChannelName = "课程实况与云推送保活";
    internal const int LiveNotificationId = 20261225;
    private const string ActionSync = "com.CompanyName.UniversityTodos.action.LIVE_CLASS_SYNC";
    private const string ActionDismiss = "com.CompanyName.UniversityTodos.action.LIVE_CLASS_DISMISS";

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _sseCts;
    private volatile bool _sseOnline;
    private static CancellationTokenSource? _syncDebounceCts;
    private static readonly object ScheduleCacheLock = new();
    private static string? _cachedSchedulePath;
    private static DateTime _cachedScheduleMtimeUtc;
    private static long _cachedScheduleLength = -1;
    private static ScheduleFile? _cachedSchedule;

    private static bool EffectiveSseOnline(bool serviceSseOnline) =>
        serviceSseOnline || CloudSseCoordinator.IsAppSseConnected;

    private static bool TryGetCachedSchedule(out ScheduleFile schedule)
    {
        var store = new ScheduleStore();
        var path = store.Location;
        lock (ScheduleCacheLock)
        {
            if (_cachedSchedule is not null
                && string.Equals(_cachedSchedulePath, path, StringComparison.Ordinal))
            {
                schedule = _cachedSchedule;
                return true;
            }
        }
        schedule = null!;
        return false;
    }

    private static async Task<ScheduleFile> LoadScheduleCachedAsync(CancellationToken ct = default)
    {
        var store = new ScheduleStore();
        var path = store.Location;
        var exists = System.IO.File.Exists(path);
        var mtime = exists ? System.IO.File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        var length = exists ? new System.IO.FileInfo(path).Length : -1L;

        lock (ScheduleCacheLock)
        {
            if (_cachedSchedule is not null
                && string.Equals(_cachedSchedulePath, path, StringComparison.Ordinal)
                && _cachedScheduleMtimeUtc == mtime
                && _cachedScheduleLength == length)
            {
                return _cachedSchedule;
            }
        }

        var loaded = await store.LoadAsync(ct).ConfigureAwait(false);
        lock (ScheduleCacheLock)
        {
            _cachedSchedulePath = path;
            _cachedScheduleMtimeUtc = mtime;
            _cachedScheduleLength = length;
            _cachedSchedule = loaded;
        }
        return loaded;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    /// <summary>当前设备是否运行在支持原生 Live Updates 胶囊升级的 Android 16（API 36+）。</summary>
    public static bool IsAndroid16LiveUpdatesSupported() =>
        (int)Build.VERSION.SdkInt >= 36;

    /// <summary>检查系统是否允许发送 Android 16 原生实况通知（API 36 以下恒返回 true，走通用常驻进度实况）。</summary>
    public static bool CanPostPromotedLiveUpdates(Context ctx)
    {
        if ((int)Build.VERSION.SdkInt < 36) return true;
        try
        {
            var manager = (NotificationManager?)ctx.GetSystemService(Context.NotificationService);
            if (manager is null) return false;
            var method = manager.Class.GetMethod("canPostPromotedNotifications");
            var result = method?.Invoke(manager);
            return result is Java.Lang.Boolean b && b.BooleanValue();
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>打开 Android 16 实况通知权限页，低版本回落至应用通知设置页。</summary>
    public static string? OpenLiveUpdatesPermissionSettings(Context ctx)
    {
        if ((int)Build.VERSION.SdkInt >= 36)
        {
            try
            {
                var promotedIntent = new Intent("android.settings.APP_NOTIFICATION_PROMOTION_SETTINGS");
                promotedIntent.PutExtra("android.provider.extra.APP_PACKAGE", ctx.PackageName);
                promotedIntent.AddFlags(ActivityFlags.NewTask);
                ctx.StartActivity(promotedIntent);
                return null;
            }
            catch (Exception)
            {
                // 部分 ROM 未公开该页，继续回落应用通知设置页
            }
        }

        try
        {
            var intent = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? new Intent(global::Android.Provider.Settings.ActionAppNotificationSettings)
                    .PutExtra(global::Android.Provider.Settings.ExtraAppPackage, ctx.PackageName)
                : new Intent(
                    global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                    global::Android.Net.Uri.Parse($"package:{ctx.PackageName}"));
            intent.AddFlags(ActivityFlags.NewTask);
            ctx.StartActivity(intent);
            return null;
        }
        catch (Exception ex)
        {
            return $"无法打开系统通知设置：{ex.Message}";
        }
    }

    /// <summary>按当前设置与课表状态决定启动、更新或停止实况通知服务（全异步防抖，绝不阻塞 UI 线程读盘）。</summary>
    public static void Sync(Context ctx)
    {
        var appCtx = ctx.ApplicationContext ?? ctx;
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _syncDebounceCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;

                AndroidPlatformHooks.Register();
                var settings = AppSettings.Current;
                if (!settings.AndroidLiveClassNotificationEnabled)
                {
                    Stop(appCtx);
                    return;
                }

                // 后台使用 mtime 缓存快速估算当前是否需要展示；若无课且未开保活则不拉起前台服务，零耗电
                var schedule = await LoadScheduleCachedAsync(cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;

                var snapshot = LiveClassNotificationPlanner.Build(
                    schedule, settings, DateTimeOffset.Now, cloudSseOnline: CloudSseCoordinator.IsAppSseConnected);
                if (snapshot.Phase == LiveClassPhase.None)
                {
                    Stop(appCtx);
                    return;
                }

                var intent = new Intent(appCtx, typeof(AndroidLiveClassService));
                intent.SetAction(ActionSync);
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    appCtx.StartForegroundService(intent);
                else
                    appCtx.StartService(intent);
            }
            catch (System.OperationCanceledException) { }
            catch (Exception)
            {
                // Android 12+ 后台限制拉起前台服务等场景静默降级，不拖垮主流程
            }
        });
    }

    public static void Stop(Context ctx)
    {
        try
        {
            var intent = new Intent(ctx, typeof(AndroidLiveClassService));
            ctx.StopService(intent);
            var manager = (NotificationManager?)ctx.GetSystemService(Context.NotificationService);
            manager?.Cancel(LiveNotificationId);
        }
        catch (Exception) { }
    }

    private volatile bool _destroyed;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (string.Equals(intent?.Action, ActionDismiss, StringComparison.Ordinal))
        {
            _destroyed = true;
            try { Interlocked.Exchange(ref _loopCts, null)?.Cancel(); } catch { }
            StopForegroundSafely();
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        _destroyed = false;
        var promoted = false;
        try
        {
            AndroidPlatformHooks.Register();
            EnsureChannel();

            var settings = AppSettings.Current;
            var sseOnline = EffectiveSseOnline(_sseOnline);
            if (TryGetCachedSchedule(out var cachedSchedule))
            {
                var initial = LiveClassNotificationPlanner.Build(cachedSchedule, settings, DateTimeOffset.Now, sseOnline);
                if (initial.Phase == LiveClassPhase.None)
                {
                    // Android 8+ 通过 StartForegroundService 拉起后必须先调用一次 StartForeground 再退出，避免 ANR
                    var placeholder = BuildNotification(new LiveClassSnapshot(
                        LiveClassPhase.StandbyKeepAlive,
                        "课程实况已收起",
                        "当前时段暂无临近课程",
                        "课程实况",
                        "空闲",
                        0, 0, false, 0));
                    PromoteForeground(placeholder);
                    promoted = true;
                    _destroyed = true;
                    StopForegroundSafely();
                    StopSelf();
                    return StartCommandResult.NotSticky;
                }

                PromoteForeground(BuildNotification(initial));
                promoted = true;
            }
            else
            {
                // 首次无缓存时不在主线程同步读盘，先立即占位 StartForeground 避免 ANR，再由后台循环刷新真实内容
                var loadingPlaceholder = BuildNotification(new LiveClassSnapshot(
                    LiveClassPhase.StandbyKeepAlive,
                    "正在更新课程实况",
                    "正在同步当前课表状态…",
                    "课程实况",
                    "同步中",
                    0, 0, false, 0));
                PromoteForeground(loadingPlaceholder);
                promoted = true;
            }

            RestartLoops();
            return StartCommandResult.Sticky;
        }
        catch (Exception)
        {
            // 兜底满足 Android 8+ StartForegroundService 5 秒内必须调用 StartForeground 的契约，防止 RemoteServiceException
            if (!promoted)
            {
                try
                {
                    EnsureChannel();
                    var fallback = BuildNotification(new LiveClassSnapshot(
                        LiveClassPhase.StandbyKeepAlive,
                        "课程实况已停止",
                        "请稍后重试",
                        "课程实况",
                        "已停止",
                        0, 0, false, 0));
                    PromoteForeground(fallback);
                    StopForegroundSafely();
                }
                catch { }
            }
            _destroyed = true;
            StopSelf();
            return StartCommandResult.NotSticky;
        }
    }

    /// <summary>
    /// Android 15+（API 35+，当前 targetSdkVersion=36）对 <c>dataSync</c> 前台服务有 6 小时/24 小时硬上限；
    /// 必须重写 <see cref="OnTimeout(int, ForegroundService)"/> 立刻退出，避免系统强抛 <c>ForegroundServiceDidNotStopInTimeException</c>。
    /// </summary>
    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        _destroyed = true;
        try { Interlocked.Exchange(ref _loopCts, null)?.Cancel(); } catch { }
        StopForegroundSafely();
        try
        {
            var manager = (NotificationManager?)GetSystemService(Context.NotificationService);
            manager?.Cancel(LiveNotificationId);
        }
        catch { }
        StopSelf(startId);
    }

    public override void OnDestroy()
    {
        _destroyed = true;
        CancelLoops();
        base.OnDestroy();
    }

    private void RestartLoops()
    {
        CancelLoops();
        var loopCts = new CancellationTokenSource();
        _loopCts = loopCts;
        _ = RunRefreshLoopAsync(loopCts.Token);

        var settings = AppSettings.Current;
        if (settings.AndroidLiveClassKeepAliveSse && settings.CloudPushEnabled && settings.CloudSyncEnabled)
        {
            var sseCts = new CancellationTokenSource();
            _sseCts = sseCts;
            _ = RunBackgroundSseLoopAsync(sseCts.Token);
        }
        else
        {
            _sseOnline = false;
        }
    }

    private void CancelLoops()
    {
        var prevLoop = Interlocked.Exchange(ref _loopCts, null);
        try { prevLoop?.Cancel(); prevLoop?.Dispose(); } catch { }

        var prevSse = Interlocked.Exchange(ref _sseCts, null);
        try { prevSse?.Cancel(); prevSse?.Dispose(); } catch { }
        _sseOnline = false;
    }

    private async Task RunRefreshLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var settings = AppSettings.Current;
                if (!settings.AndroidLiveClassNotificationEnabled)
                {
                    StopForegroundSafely();
                    StopSelf();
                    return;
                }

                var schedule = await LoadScheduleCachedAsync(ct).ConfigureAwait(false);
                var snap = LiveClassNotificationPlanner.Build(
                    schedule, settings, DateTimeOffset.Now, EffectiveSseOnline(_sseOnline));
                if (snap.Phase == LiveClassPhase.None)
                {
                    StopForegroundSafely();
                    StopSelf();
                    return;
                }

                var manager = (NotificationManager?)GetSystemService(Context.NotificationService);
                manager?.Notify(LiveNotificationId, BuildNotification(snap));

                var delaySec = Math.Clamp(snap.NextRefreshSeconds, 15, 300);
                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false); }
                catch (System.OperationCanceledException) { return; }
            }
        }
    }

    private async Task RunBackgroundSseLoopAsync(CancellationToken ct)
    {
        var backoffSeconds = 5;
        var cursorStore = new CloudNotificationCursorStore();
        var notifier = new AndroidNotifier();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var settings = AppSettings.Current;
                if (!settings.AndroidLiveClassNotificationEnabled
                    || !settings.AndroidLiveClassKeepAliveSse
                    || !settings.CloudPushEnabled
                    || !settings.CloudSyncEnabled)
                {
                    _sseOnline = false;
                    return;
                }

                // 同进程内主界面 SSE 正在运行时直接复用其通道，避免对服务端建立双 SSE 长连接
                if (CloudSseCoordinator.IsAppSseRunning)
                {
                    _sseOnline = false;
                    UpdateLiveNotificationNow();
                    await WaitForAppSseStoppedAsync(ct).ConfigureAwait(false);
                    continue;
                }

                var token = await new CloudSyncTokenStore().LoadAsync(ct).ConfigureAwait(false);
                var deviceId = (settings.CloudSyncDeviceId ?? string.Empty).Trim();
                if (token.Length < 32 || deviceId.Length == 0)
                {
                    _sseOnline = false;
                    await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    continue;
                }

                var serverUrl = string.IsNullOrWhiteSpace(settings.CloudSyncUrl)
                    ? CloudSyncProtocol.DefaultServerUrl
                    : settings.CloudSyncUrl.Trim();

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                void OnAppSseChanged()
                {
                    if (CloudSseCoordinator.IsAppSseRunning)
                    {
                        try { linkedCts.Cancel(); } catch { }
                    }
                    UpdateLiveNotificationNow();
                }

                CloudSseCoordinator.StateChanged += OnAppSseChanged;
                try
                {
                    if (CloudSseCoordinator.IsAppSseRunning) continue;

                    using var sseClient = new CloudSyncClient();
                    await sseClient.ListenEventsAsync(
                        serverUrl,
                        token,
                        deviceId,
                        connected =>
                        {
                            _sseOnline = connected;
                            if (connected) backoffSeconds = 5;
                            UpdateLiveNotificationNow();
                        },
                        async (eventName, payload) =>
                        {
                            if (!string.Equals(eventName, "notification", StringComparison.OrdinalIgnoreCase))
                                return;
                            if (payload.Items is not { Count: > 0 }) return;
                            var maxSeq = 0L;
                            var relevant = new System.Collections.Generic.List<CloudNotificationItem>(payload.Items.Count);
                            foreach (var item in payload.Items)
                            {
                                if (item is null) continue;
                                if (item.Seq > maxSeq) maxSeq = item.Seq;
                                if (string.IsNullOrWhiteSpace(item.SourceDeviceId) && !string.IsNullOrWhiteSpace(payload.SourceDeviceId))
                                    item.SourceDeviceId = payload.SourceDeviceId;
                                if (CloudNotificationClient.ShouldDeliverToDevice(item, deviceId))
                                    relevant.Add(item);
                            }
                            var fresh = await cursorStore.FilterAndRecordAsync(relevant, maxSeq, ct: linkedCts.Token).ConfigureAwait(false);
                            if (fresh.Count == 0 || !notifier.IsAvailable) return;
                            foreach (var item in fresh)
                            {
                                notifier.Show(new AppNotification(
                                    string.IsNullOrWhiteSpace(item.Title) ? "大学事项综合待办" : item.Title,
                                    item.Body,
                                    "云端实时推送"));
                            }
                            await AndroidWidgetUpdater.RefreshAllAsync(this).ConfigureAwait(false);
                        },
                        linkedCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    CloudSseCoordinator.StateChanged -= OnAppSseChanged;
                }
            }
            catch (System.OperationCanceledException) when (!ct.IsCancellationRequested && CloudSseCoordinator.IsAppSseRunning)
            {
                // 主界面已接管 SSE，回到外层循环进入轻量等待
                _sseOnline = false;
                continue;
            }
            catch (System.OperationCanceledException)
            {
                _sseOnline = false;
                return;
            }
            catch (Exception)
            {
                _sseOnline = false;
                UpdateLiveNotificationNow();
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct).ConfigureAwait(false); }
                catch (System.OperationCanceledException) { return; }
                backoffSeconds = Math.Min(backoffSeconds * 2, 60);
            }
        }
    }

    private async Task WaitForAppSseStoppedAsync(CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler()
        {
            UpdateLiveNotificationNow();
            if (!CloudSseCoordinator.IsAppSseRunning)
                tcs.TrySetResult();
        }

        CloudSseCoordinator.StateChanged += Handler;
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        try
        {
            if (!CloudSseCoordinator.IsAppSseRunning) return;
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            CloudSseCoordinator.StateChanged -= Handler;
        }
    }

    private void UpdateLiveNotificationNow()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var settings = AppSettings.Current;
                var schedule = await LoadScheduleCachedAsync().ConfigureAwait(false);
                var snap = LiveClassNotificationPlanner.Build(
                    schedule, settings, DateTimeOffset.Now, EffectiveSseOnline(_sseOnline));
                if (snap.Phase == LiveClassPhase.None) return;
                if (_destroyed || _loopCts is not { IsCancellationRequested: false })
                    return;
                if (!settings.AndroidLiveClassNotificationEnabled)
                    return;
                var manager = (NotificationManager?)GetSystemService(Context.NotificationService);
                manager?.Notify(LiveNotificationId, BuildNotification(snap));
            }
            catch (Exception) { }
        });
    }

    private void PromoteForeground(Notification notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(LiveNotificationId, notification, ForegroundService.TypeDataSync);
        else
            StartForeground(LiveNotificationId, notification);
    }

    private void StopForegroundSafely()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(24))
                StopForeground(StopForegroundFlags.Remove);
            else
#pragma warning disable CA1422
                StopForeground(true);
#pragma warning restore CA1422
        }
        catch (Exception) { }
    }

    private void EnsureChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var manager = (NotificationManager?)GetSystemService(Context.NotificationService);
        if (manager is null) return;

        var channel = new NotificationChannel(LiveChannelId, LiveChannelName, NotificationImportance.Default)
        {
            Description = "锁屏与通知栏实时显示当前课程进度、下节课倒计时，并可选维持云推送保活",
            LockscreenVisibility = NotificationVisibility.Public,
        };
        channel.SetSound(null, null);
        channel.EnableVibration(false);
        channel.SetShowBadge(false);
        manager.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(LiveClassSnapshot snap)
    {
        var flags = OperatingSystem.IsAndroidVersionAtLeast(23)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            : PendingIntentFlags.UpdateCurrent;

        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        openIntent.PutExtra(AndroidWidgetUpdater.ExtraLaunchTarget, "timetable");
        var openPending = PendingIntent.GetActivity(this, 61001, openIntent, flags);

        var dismissIntent = new Intent(this, typeof(AndroidLiveClassService));
        dismissIntent.SetAction(ActionDismiss);
        var dismissPending = PendingIntent.GetService(this, 61002, dismissIntent, flags);

        using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, LiveChannelId)
            : CreateLegacyBuilder(this);

        builder
            .SetSmallIcon(Resource.Drawable.Icon)
            .SetContentTitle(snap.Title)
            .SetContentText(snap.Body)
            .SetStyle(new Notification.BigTextStyle().BigText(snap.Body))
            .SetContentIntent(openPending)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(false)
            .SetVisibility(NotificationVisibility.Public)
            .SetCategory(Notification.CategoryProgress);

        if (!string.IsNullOrWhiteSpace(snap.SubText))
            builder.SetSubText(snap.SubText);

        if (snap.ProgressMax > 0)
            builder.SetProgress(snap.ProgressMax, snap.Progress, snap.Indeterminate);

        if (OperatingSystem.IsAndroidVersionAtLeast(23) && dismissPending is not null)
        {
            using var dismissAction = new Notification.Action.Builder(null, "收起实况", dismissPending).Build();
            builder.AddAction(dismissAction);
        }

        // Android 16 (API 36+) 原生 Live Updates 自动升级为状态栏胶囊 + 锁屏顶部实况卡片
        TryApplyAndroid16LiveUpdatePromotion(builder, snap.ChipText);

        return builder.Build();
    }

    private static void TryApplyAndroid16LiveUpdatePromotion(Notification.Builder builder, string chipText)
    {
        if ((int)Build.VERSION.SdkInt < 36) return;
        try
        {
            var cls = builder.Class;
            var promoteMethod = cls.GetMethod("setRequestPromotedOngoing", Java.Lang.Boolean.Type!);
            promoteMethod?.Invoke(builder, Java.Lang.Boolean.True!);

            if (!string.IsNullOrWhiteSpace(chipText))
            {
                var shortTextMethod = cls.GetMethod(
                    "setShortCriticalText",
                    Java.Lang.Class.FromType(typeof(Java.Lang.String)));
                shortTextMethod?.Invoke(builder, new Java.Lang.String(chipText.Length > 7 ? chipText[..7] : chipText));
            }
        }
        catch (Exception)
        {
            // 若系统未暴露对应 API，自动保留通用常驻进度通知形态
        }
    }

#pragma warning disable CA1422
    private static Notification.Builder CreateLegacyBuilder(Context context) => new(context);
#pragma warning restore CA1422
}
