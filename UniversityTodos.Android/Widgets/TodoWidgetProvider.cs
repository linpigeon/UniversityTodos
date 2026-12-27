using System;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Views;
using Android.Widget;
using UniversityTodos.Services;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// 「待办清单 (4×2)」安卓原生桌面小组件。
/// 采用 <c>ListView + RemoteViewsService</c> 支持多条待办原生上下滑动，支持点左侧圆圈直接勾选完成及右上角快速新建。
/// </summary>
[BroadcastReceiver(
    Name = "com.CompanyName.UniversityTodos.TodoWidgetProvider",
    Label = "@string/widget_todo_label",
    Exported = true)]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_todo_info")]
public sealed class TodoWidgetProvider : AppWidgetProvider
{
    internal const string ActionItemClick = "com.CompanyName.UniversityTodos.action.TODO_ITEM_CLICK";
    internal const string ActionCompleteItem = "com.CompanyName.UniversityTodos.action.TODO_COMPLETE_ITEM";
    internal const string ActionRefresh = "com.CompanyName.UniversityTodos.action.TODO_REFRESH";
    internal const string ExtraItemId = "utodo_widget_item_id";
    internal const string ExtraItemAction = "utodo_widget_item_action";
    internal const string ItemActionComplete = "complete";
    internal const string ItemActionOpen = "open";

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetManager is null || appWidgetIds is null || appWidgetIds.Length == 0)
            return;

        var appCtx = context.ApplicationContext ?? context;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                await RenderWidgetsAsync(appCtx, appWidgetManager, appWidgetIds).ConfigureAwait(false);
                AndroidWidgetUpdater.SyncMidnightAlarm(appCtx, hasAnyWidget: true);
            }
            catch (Exception)
            {
                // 吞掉异常防止系统桌面弹错。
            }
            finally
            {
                try { pending?.Finish(); } catch { }
            }
        });
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        base.OnReceive(context, intent);
        if (context is null || intent is null) return;

        var action = intent.Action;
        if (action is not (ActionItemClick or ActionCompleteItem or ActionRefresh))
            return;

        var appCtx = context.ApplicationContext ?? context;
        if (action == ActionItemClick
            && string.Equals(intent.GetStringExtra(ExtraItemAction), ItemActionOpen, StringComparison.Ordinal))
        {
            var launch = new Intent(appCtx, typeof(MainActivity));
            launch.SetAction($"com.CompanyName.UniversityTodos.widget.launch.{AndroidWidgetUpdater.TargetMyDay}");
            launch.PutExtra(AndroidWidgetUpdater.ExtraLaunchTarget, AndroidWidgetUpdater.TargetMyDay);
            launch.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            try { appCtx.StartActivity(launch); } catch { }
            return;
        }

        var itemId = intent.GetStringExtra(ExtraItemId);
        var isComplete = action == ActionCompleteItem
            || (action == ActionItemClick
                && string.Equals(intent.GetStringExtra(ExtraItemAction), ItemActionComplete, StringComparison.Ordinal));

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                if (isComplete && !string.IsNullOrWhiteSpace(itemId))
                {
                    await AndroidWidgetDataBuilder
                        .MarkTodoDoneFromWidgetAsync(itemId)
                        .ConfigureAwait(false);
                }

                var manager = AppWidgetManager.GetInstance(appCtx);
                if (manager is null) return;
                var allIds = AndroidWidgetUpdater.GetWidgetIds(appCtx, manager, typeof(TodoWidgetProvider));
                var miniIds = AndroidWidgetUpdater.GetWidgetIds(appCtx, manager, typeof(TodoMiniWidgetProvider));
                if (allIds.Length > 0 || miniIds.Length > 0)
                {
                    var sharedSnapshot = await AndroidWidgetDataBuilder
                        .LoadTodoSnapshotAsync(DateTimeOffset.Now, maxRows: AndroidWidgetDataBuilder.MaxScrollableTodoRows)
                        .ConfigureAwait(false);
                    if (allIds.Length > 0)
                        await RenderWidgetsAsync(appCtx, manager, allIds, sharedSnapshot).ConfigureAwait(false);
                    if (miniIds.Length > 0)
                        await TodoMiniWidgetProvider.RenderWidgetsAsync(appCtx, manager, miniIds, sharedSnapshot).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 广播回调不抛未捕获异常。
            }
            finally
            {
                try { pending?.Finish(); } catch { }
            }
        });
    }

    public override void OnDeleted(Context? context, int[]? appWidgetIds)
    {
        base.OnDeleted(context, appWidgetIds);
        if (context is not null)
            AndroidWidgetUpdater.SyncMidnightAlarm(context);
    }

    public override void OnDisabled(Context? context)
    {
        base.OnDisabled(context);
        if (context is not null)
            AndroidWidgetUpdater.SyncMidnightAlarm(context);
    }

    internal static async Task RenderWidgetsAsync(
        Context context,
        AppWidgetManager manager,
        int[] widgetIds,
        TodoWidgetSnapshot? preloadedSnapshot = null)
    {
        if (widgetIds.Length == 0) return;

        var snapshot = preloadedSnapshot
            ?? await AndroidWidgetDataBuilder
                .LoadTodoSnapshotAsync(DateTimeOffset.Now, maxRows: AndroidWidgetDataBuilder.MaxScrollableTodoRows)
                .ConfigureAwait(false);

        foreach (var widgetId in widgetIds)
        {
            var views = BuildRemoteViews(context, widgetId, snapshot);
            manager.UpdateAppWidget(widgetId, views);
        }

        // 通知原生 ListView 数据源刷新，使新增/完成/修改的待办即时反映在可滚动列表里。
#pragma warning disable CA1422 // 兼容 API 23~35 原生 RemoteViewsService 列表小组件刷新
        manager.NotifyAppWidgetViewDataChanged(widgetIds, Resource.Id.widget_todo_list);
#pragma warning restore CA1422
    }

    private static RemoteViews BuildRemoteViews(Context context, int widgetId, TodoWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_todo);

        views.SetTextViewText(Resource.Id.widget_title, snapshot.Title);
        views.SetTextViewText(Resource.Id.widget_summary_badge, snapshot.SummaryBadge);

        if (snapshot.OverdueCount > 0 && !string.IsNullOrWhiteSpace(snapshot.OverdueBadge))
        {
            views.SetViewVisibility(Resource.Id.widget_overdue_badge, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.widget_overdue_badge, snapshot.OverdueBadge);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_overdue_badge, ViewStates.Gone);
        }

        views.SetTextViewText(Resource.Id.widget_empty_title, snapshot.EmptyTitle);
        views.SetTextViewText(Resource.Id.widget_empty_subtitle, snapshot.EmptySubtitle);

        var serviceIntent = new Intent(context, typeof(TodoWidgetRemoteViewsService));
        serviceIntent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
        serviceIntent.SetData(global::Android.Net.Uri.Parse(serviceIntent.ToUri(IntentUriType.Scheme)));
#pragma warning disable CA1422 // 兼容 API 23~35 原生 ListView 小组件绑定
        views.SetRemoteAdapter(Resource.Id.widget_todo_list, serviceIntent);
#pragma warning restore CA1422
        views.SetEmptyView(Resource.Id.widget_todo_list, Resource.Id.widget_empty_container);

        var itemTemplatePi = BuildItemTemplateActivity(context, widgetId);
        if (itemTemplatePi is not null)
            views.SetPendingIntentTemplate(Resource.Id.widget_todo_list, itemTemplatePi);

        var openMyDayPi = AndroidWidgetUpdater.BuildLaunchPendingIntent(
            context, AndroidWidgetUpdater.TargetMyDay, 50000 + widgetId);
        if (openMyDayPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_root, openMyDayPi);

        var quickAddPi = AndroidWidgetUpdater.BuildLaunchPendingIntent(
            context, AndroidWidgetUpdater.TargetQuickAdd, 51000 + widgetId);
        if (quickAddPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_quick_add, quickAddPi);

        var refreshPi = BuildRefreshBroadcast(context, widgetId);
        if (refreshPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_refresh, refreshPi);

        return views;
    }

    private static PendingIntent? BuildRefreshBroadcast(Context context, int widgetId)
    {
        var intent = new Intent(context, typeof(TodoWidgetProvider));
        intent.SetAction(ActionRefresh);
        intent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
        return PendingIntent.GetBroadcast(
            context,
            52000 + widgetId,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    private static PendingIntent? BuildItemTemplateActivity(Context context, int widgetId)
    {
        var intent = new Intent(context, typeof(TodoWidgetTrampolineActivity));
        intent.SetAction(ActionItemClick);
        intent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
        // SetPendingIntentTemplate 在 Android 12+ 必须使用 Mutable 才能合并 FillInIntent 中的行 ID；
        // 使用显式组件（TodoWidgetTrampolineActivity）同时满足 Android 14+ 禁止隐式 Mutable PendingIntent 和 BAL 合规。
        var flags = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Mutable
            : PendingIntentFlags.UpdateCurrent;
        return PendingIntent.GetActivity(context, 53000 + widgetId, intent, flags);
    }
}
