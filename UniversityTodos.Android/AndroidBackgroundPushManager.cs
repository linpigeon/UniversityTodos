using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.App.Job;
using Android.Content;
using Android.OS;
using UniversityTodos.Services;

namespace UniversityTodos.Android;

/// <summary>
/// 安卓端「路线一」自适应后台推送管理器（国内外全机型免折腾）：
/// 1) 将课表/作业截止/每日逾期提醒写入原生 <see cref="AlarmManager"/>（离线也能准时弹出）；
/// 2) 将云端离线收件箱拉取写入原生 <see cref="JobScheduler"/>（无需第三方 App、零厂商 SDK）；
/// 3) 提供电池优化状态检测与一键直达系统设置页引导。
/// </summary>
internal static class AndroidBackgroundPushManager
{
    private const int CloudPullJobId = 20261217;
    private const int AlarmRequestCodeBase = 41000;
    private const int MaxAlarmSlots = LocalAlarmPlanner.MaxPlannedAlarms;
    private static readonly object SyncLock = new();
    private static int _scheduledPullMinutes = -1;
    private static CancellationTokenSource? _syncDebounceCts;

    public static bool IsBatteryOptimizationIgnored(Context ctx)
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(23)) return true;
            var pm = (PowerManager?)ctx.GetSystemService(Context.PowerService);
            if (pm is null || string.IsNullOrWhiteSpace(ctx.PackageName)) return true;
            return pm.IsIgnoringBatteryOptimizations(ctx.PackageName);
        }
        catch (Exception)
        {
            return true;
        }
    }

    public static string? OpenBatteryOptimizationSettings(Context ctx)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                // 使用标准系统设置页，无需敏感权限 REQUEST_IGNORE_BATTERY_OPTIMIZATIONS，国内外 ROM 通用。
                var intent = new Intent(global::Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings);
                intent.AddFlags(ActivityFlags.NewTask);
                ctx.StartActivity(intent);
                return null;
            }
        }
        catch (Exception)
        {
            // 部分定制 ROM 裁剪了该页，回落到应用详情页。
        }

        try
        {
            var fallback = new Intent(
                global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                global::Android.Net.Uri.Parse($"package:{ctx.PackageName}"));
            fallback.AddFlags(ActivityFlags.NewTask);
            ctx.StartActivity(fallback);
            return null;
        }
        catch (Exception ex)
        {
            return $"无法打开系统电池设置：{ex.Message}";
        }
    }

    public static void Sync(
        Context ctx,
        IReadOnlyList<LocalAlarmSpec> alarms,
        bool cloudPullEnabled,
        int pullIntervalMinutes)
    {
        var appCtx = ctx.ApplicationContext ?? ctx;
        var snapshot = alarms is LocalAlarmSpec[] arr ? arr : [.. alarms];
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _syncDebounceCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        // 切至后台防抖串行写入并调度系统闹钟，避免在 UI 线程同步写盘与循环跨 JNI 调用 AlarmManager。
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;

                lock (SyncLock)
                {
                    if (cts.IsCancellationRequested) return;
                    try
                    {
                        new LocalAlarmStore().Save(snapshot);
                    }
                    catch (Exception) { }

                    ScheduleAlarms(appCtx, snapshot);
                    SyncPullJob(appCtx, cloudPullEnabled, pullIntervalMinutes);
                }
            }
            catch (System.OperationCanceledException) { }
            catch (Exception) { }
        });
    }

    public static void RestoreAfterBoot(Context ctx)
    {
        lock (SyncLock)
        {
            var stored = new LocalAlarmStore().Load();
            ScheduleAlarms(ctx, stored);

            var settings = AppSettings.Current;
            var hasToken = false;
            try
            {
                var token = new CloudSyncTokenStore().LoadAsync().GetAwaiter().GetResult();
                hasToken = token.Length >= 32;
            }
            catch (Exception) { }

            var pullEnabled = settings.CloudSyncEnabled && settings.CloudPushEnabled && hasToken;
            var interval = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(
                settings.CloudPushBackgroundIntervalMinutes);
            SyncPullJob(ctx, pullEnabled, interval);
        }
    }

    private static void ScheduleAlarms(Context ctx, IReadOnlyList<LocalAlarmSpec> alarms)
    {
        try
        {
            var alarmManager = (AlarmManager?)ctx.GetSystemService(Context.AlarmService);
            if (alarmManager is null) return;

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var canExact = !OperatingSystem.IsAndroidVersionAtLeast(31) || alarmManager.CanScheduleExactAlarms();
            var flags = OperatingSystem.IsAndroidVersionAtLeast(23)
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;

            var slot = 0;
            foreach (var alarm in alarms)
            {
                if (slot >= MaxAlarmSlots) break;
                if (alarm.TriggerAtUnixMs <= nowMs + 5_000) continue;

                var intent = new Intent(ctx, typeof(AndroidLocalAlarmReceiver));
                intent.PutExtra(AndroidLocalAlarmReceiver.ExtraTitle, alarm.Title);
                intent.PutExtra(AndroidLocalAlarmReceiver.ExtraBody, alarm.Body);
                intent.PutExtra(AndroidLocalAlarmReceiver.ExtraAttribution, alarm.Attribution);

                var pending = PendingIntent.GetBroadcast(ctx, AlarmRequestCodeBase + slot, intent, flags);
                if (pending is null) continue;

                try
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(23))
                    {
                        if (canExact)
                            alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUnixMs, pending);
                        else
                            alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUnixMs, pending);
                    }
                    else
                    {
                        alarmManager.SetExact(AlarmType.RtcWakeup, alarm.TriggerAtUnixMs, pending);
                    }
                }
                catch (Java.Lang.SecurityException)
                {
                    // Android 14+ 若精确闹钟权限被用户收回，自动回落为非精确 AllowWhileIdle，绝不崩溃。
                    if (OperatingSystem.IsAndroidVersionAtLeast(23))
                        alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, alarm.TriggerAtUnixMs, pending);
                    else
                        alarmManager.Set(AlarmType.RtcWakeup, alarm.TriggerAtUnixMs, pending);
                }

                slot++;
            }

            // 清理多余的旧槽位，避免已取消或改期的提醒残留触发。
            var cancelFlags = OperatingSystem.IsAndroidVersionAtLeast(23)
                ? PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable
                : PendingIntentFlags.NoCreate;
            for (var i = slot; i < MaxAlarmSlots; i++)
            {
                var emptyIntent = new Intent(ctx, typeof(AndroidLocalAlarmReceiver));
                var existing = PendingIntent.GetBroadcast(ctx, AlarmRequestCodeBase + i, emptyIntent, cancelFlags);
                if (existing is not null)
                {
                    alarmManager.Cancel(existing);
                    existing.Cancel();
                }
            }
        }
        catch (Exception)
        {
            // 闹钟排期异常不影响主界面。
        }
    }

    private static void SyncPullJob(Context ctx, bool enabled, int pullIntervalMinutes)
    {
        try
        {
            var scheduler = (JobScheduler?)ctx.GetSystemService(Context.JobSchedulerService);
            if (scheduler is null) return;

            if (!enabled)
            {
                scheduler.Cancel(CloudPullJobId);
                _scheduledPullMinutes = -1;
                return;
            }

            var minutes = AppSettings.NormalizeCloudPushBackgroundIntervalMinutes(pullIntervalMinutes);
            var existing = OperatingSystem.IsAndroidVersionAtLeast(24)
                ? scheduler.GetPendingJob(CloudPullJobId)
                : null;
            if (existing is not null && _scheduledPullMinutes == minutes)
                return;

            var component = new ComponentName(
                ctx,
                Java.Lang.Class.FromType(typeof(AndroidCloudNotificationJobService)));
            var periodMs = minutes * 60L * 1000L;

            var builder = new JobInfo.Builder(CloudPullJobId, component);
            builder.SetRequiredNetworkType(NetworkType.Any);
            builder.SetPersisted(true);

            if (OperatingSystem.IsAndroidVersionAtLeast(24))
                builder.SetPeriodic(periodMs, Math.Min(5 * 60L * 1000L, periodMs / 3));
            else
                builder.SetPeriodic(periodMs);

            var job = builder.Build();
            if (job is not null && scheduler.Schedule(job) == JobScheduler.ResultSuccess)
            {
                _scheduledPullMinutes = minutes;
            }
        }
        catch (Exception)
        {
            // JobScheduler 异常静默降级，前台 SSE 仍可用。
        }
    }
}
