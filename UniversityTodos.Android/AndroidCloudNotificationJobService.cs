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

    public override bool OnStartJob(JobParameters? @params)
    {
        if (@params is null) return false;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _cts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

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
                var token = await tokenStore.LoadAsync(cts.Token).ConfigureAwait(false);
                if (token.Length < 32)
                    return;

                var notifier = new AndroidNotifier();
                if (!notifier.IsAvailable)
                    return;

                using var client = new CloudNotificationClient();
                var cursorStore = new CloudNotificationCursorStore();
                await client.PullAndShowAsync(
                    serverUrl,
                    token,
                    notifier,
                    cursorStore,
                    attribution: "云端后台提醒",
                    deviceId: settings.CloudSyncDeviceId,
                    ct: cts.Token).ConfigureAwait(false);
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
                try { JobFinished(@params, shouldReschedule); } catch { }
            }
        }, cts.Token);

        return true;
    }

    public override bool OnStopJob(JobParameters? @params)
    {
        var prev = Interlocked.Exchange(ref _cts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        return true;
    }
}
