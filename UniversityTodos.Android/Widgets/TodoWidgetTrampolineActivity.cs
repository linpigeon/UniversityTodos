using System;
using Android.App;
using Android.Content;
using Android.OS;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// 4×2 待办列表小组件的无界面中转 Activity：
/// <para>
/// Android 14–16（targetSdkVersion=36）及国产 ROM 会拦截 <see cref="BroadcastReceiver"/> 在后台直接调用
/// <c>StartActivity</c>（BAL 限制）。将 <c>ListView</c> 的 <c>PendingIntentTemplate</c> 改为指向此
/// <c>Theme.NoDisplay</c> 非导出 Activity 后：
/// 1) 点击待办正文时以合法前台权限直接拉起 <see cref="MainActivity"/>；
/// 2) 点击左侧圆圈勾选时立即转发显式广播给 <see cref="TodoWidgetProvider"/> 并秒级 <see cref="Activity.Finish"/>，无界面闪烁。
/// </para>
/// </summary>
[Activity(
    Name = "com.CompanyName.UniversityTodos.TodoWidgetTrampolineActivity",
    Theme = "@android:style/Theme.NoDisplay",
    Exported = false,
    ExcludeFromRecents = true,
    NoHistory = true,
    TaskAffinity = "")]
public sealed class TodoWidgetTrampolineActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        try
        {
            var action = Intent?.GetStringExtra(TodoWidgetProvider.ExtraItemAction);
            var itemId = Intent?.GetStringExtra(TodoWidgetProvider.ExtraItemId);

            if (string.Equals(action, TodoWidgetProvider.ItemActionComplete, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(itemId))
            {
                var broadcast = new Intent(this, typeof(TodoWidgetProvider));
                broadcast.SetAction(TodoWidgetProvider.ActionCompleteItem);
                broadcast.PutExtra(TodoWidgetProvider.ExtraItemId, itemId);
                SendBroadcast(broadcast);
            }
            else
            {
                var launch = new Intent(this, typeof(MainActivity));
                launch.SetAction($"com.CompanyName.UniversityTodos.widget.launch.{AndroidWidgetUpdater.TargetMyDay}");
                launch.PutExtra(AndroidWidgetUpdater.ExtraLaunchTarget, AndroidWidgetUpdater.TargetMyDay);
                launch.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
                StartActivity(launch);
            }
        }
        catch (Exception)
        {
            // 不向外抛未捕获异常
        }
        finally
        {
            Finish();
        }
    }
}
