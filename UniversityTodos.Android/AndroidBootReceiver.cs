using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;

namespace UniversityTodos.Android;

/// <summary>
/// 系统重启或应用覆盖更新完成后，自动恢复本地精准闹钟与云端离线收件箱定时拉取任务。
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = true, DirectBootAware = false)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
internal sealed class AndroidBootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        if (intent.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced))
            return;

        var appCtx = context.ApplicationContext ?? context;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                await AndroidBackgroundPushManager.RestoreAfterBootAsync(appCtx).ConfigureAwait(false);
                // Android 15+ (API 35+) 禁止在 BOOT_COMPLETED 广播中直接启动 dataSync 前台服务，避免 ForegroundServiceStartNotAllowedException
                if (!OperatingSystem.IsAndroidVersionAtLeast(35))
                    AndroidLiveClassService.Sync(appCtx);
                await Widgets.AndroidWidgetUpdater.RefreshAllAsync(appCtx).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 开机恢复失败不影响系统启动。
            }
            finally
            {
                try { pending?.Finish(); } catch { }
            }
        });
    }
}
