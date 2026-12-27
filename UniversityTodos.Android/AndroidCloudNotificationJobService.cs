using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.App.Job;
using UniversityTodos.Services;

namespace UniversityTodos.Android;

/// <summary>
/// 安卓系统原生 <see cref="JobService"/>（零第三方依赖、国内外所有安卓 ROM 通用）：
/// 在应用退后台或被清理后，按设定周期（默认 15 分钟）静默唤醒一次，
/// 向 <c>cloud-server</c> 轻量拉取 <c>GET /v1/notifications?since=...</c> 离线收件箱，
/// 若有新作业、水电预警或会话过期提醒则直接调用 <see cref="AndroidNotifier"/> 弹出本应用原生通知。
/// </summary>
[Service(
    Name = "com.CompanyName.UniversityTodos.CloudNotificationJobService",
    Permission = "android.permission.BIND_JOB_SERVICE",
    Exported = false)]
internal sealed class AndroidCloudNotificationJobService : JobService
{
    private CancellationTokenSource? _cts;
    private int _stoppedBySystem;

    public override bool OnStartJob(JobParameters? @params)
    {
        if (@params is null) return false;

        Interlocked.Exchange(ref _stoppedBySystem, 0);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var prev = Interlocked.Exchange(ref _cts, cts);
        try { prev?.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            var shouldReschedule = false;
            try
            {
                AndroidPlatformHooks.Register();
                var settings = AppSettings.Current;
                if (!settings.CloudSyncEnabled || !settings.CloudPushEnabled)
                    return;

                var serverUrl = string.IsNullOrWhiteSpace(settings.CloudSyncUrl)
                    ? CloudSyncProtocol.DefaultServerUrl
                    : settings.CloudSyncUrl.Trim();

                var tokenStore = new CloudSyncTokenStore();
                var authToken = await tokenStore.LoadAsync(token).ConfigureAwait(false);
                if (authToken.Length < 32)
                    return;

                var notifier = new AndroidNotifier();
                if (!notifier.IsAvailable)
                    return;

                using var client = new CloudNotificationClient();
                var cursorStore = new CloudNotificationCursorStore();
                await client.PullAndShowAsync(
                    serverUrl,
                    authToken,
                    notifier,
                    cursorStore,
                    attribution: "云端后台提醒",
                    deviceId: settings.CloudSyncDeviceId,
                    ct: token).ConfigureAwait(false);
                await Widgets.AndroidWidgetUpdater.RefreshAllAsync(this).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                shouldReschedule = true;
            }
            catch (Exception)
            {
                // 网络瞬断等情况交由下一个周期任务自然重试，避免异常风暴耗电。
            }
            finally
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                cts.Dispose();
                if (Volatile.Read(ref _stoppedBySystem) == 0)
                {
                    try { JobFinished(@params, shouldReschedule); } catch { }
                }
            }
        });

        return true;
    }

    public override bool OnStopJob(JobParameters? @params)
    {
        Interlocked.Exchange(ref _stoppedBySystem, 1);
        var prev = Interlocked.Exchange(ref _cts, null);
        try { prev?.Cancel(); } catch { }
        return true;
    }
}
