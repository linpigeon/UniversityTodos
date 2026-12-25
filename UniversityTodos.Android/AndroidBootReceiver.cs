using System;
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
        if (context is null) return;
        try
        {
            AndroidPlatformHooks.Register();
            AndroidBackgroundPushManager.RestoreAfterBoot(context);
            AndroidLiveClassService.Sync(context);
            Widgets.AndroidWidgetUpdater.RefreshAll(context);
        }
        catch (Exception)
        {
            // 开机恢复失败不影响系统启动。
        }
    }
}
