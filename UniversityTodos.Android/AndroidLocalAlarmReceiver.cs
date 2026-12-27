using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using UniversityTodos.Services;

namespace UniversityTodos.Android;

/// <summary>
/// 本地精准闹钟接收器（AlarmManager 触发）：
/// 即使应用进程已被划掉，到上课前/作业截止前/每日逾期汇总时刻仍由系统准时唤醒并弹出原生系统通知。
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
internal sealed class AndroidLocalAlarmReceiver : BroadcastReceiver
{
    internal const string ExtraTitle = "utodo_alarm_title";
    internal const string ExtraBody = "utodo_alarm_body";
    internal const string ExtraAttribution = "utodo_alarm_attribution";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        try
        {
            var title = intent.GetStringExtra(ExtraTitle);
            var body = intent.GetStringExtra(ExtraBody);
            var attribution = intent.GetStringExtra(ExtraAttribution);
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
                return;

            var notifier = new AndroidNotifier();
            notifier.Show(new AppNotification(
                string.IsNullOrWhiteSpace(title) ? "大学事项综合待办" : title,
                body ?? string.Empty,
                string.IsNullOrWhiteSpace(attribution) ? "本地精准提醒" : attribution));

            var appCtx = context.ApplicationContext ?? context;
            var pending = GoAsync();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Widgets.AndroidWidgetUpdater.RefreshAllAsync(appCtx).ConfigureAwait(false);
                }
                catch (Exception) { }
                finally
                {
                    try { pending?.Finish(); } catch { }
                }
            });
        }
        catch (Exception)
        {
            // 广播接收器中吞掉意外异常，防止系统弹崩溃框。
        }
    }
}
