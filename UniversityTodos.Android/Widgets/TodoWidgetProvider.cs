using System;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using UniversityTodos.Services;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// 「待办清单 (4×2)」安卓原生桌面小组件。
/// 展示星标/逾期/临近截止的 4 条核心待办，支持点左侧圆圈直接勾选完成（无需打开主应用）以及右上角快速新建。
/// </summary>
[BroadcastReceiver(
    Name = "com.CompanyName.UniversityTodos.TodoWidgetProvider",
    Label = "@string/widget_todo_label",
    Exported = true)]
[IntentFilter([
    AppWidgetManager.ActionAppwidgetUpdate,
    ActionCompleteItem,
    ActionRefresh,
])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_todo_info")]
public sealed class TodoWidgetProvider : AppWidgetProvider
{
    internal const string ActionCompleteItem = "com.CompanyName.UniversityTodos.action.TODO_COMPLETE_ITEM";
    internal const string ActionRefresh = "com.CompanyName.UniversityTodos.action.TODO_REFRESH";
    internal const string ExtraItemId = "utodo_widget_item_id";

    private static readonly int[] RowIds =
    [
        Resource.Id.widget_todo_row_0,
        Resource.Id.widget_todo_row_1,
        Resource.Id.widget_todo_row_2,
        Resource.Id.widget_todo_row_3,
    ];

    private static readonly int[] CheckIds =
    [
        Resource.Id.widget_todo_check_0,
        Resource.Id.widget_todo_check_1,
        Resource.Id.widget_todo_check_2,
        Resource.Id.widget_todo_check_3,
    ];

    private static readonly int[] BarIds =
    [
        Resource.Id.widget_todo_bar_0,
        Resource.Id.widget_todo_bar_1,
        Resource.Id.widget_todo_bar_2,
        Resource.Id.widget_todo_bar_3,
    ];

    private static readonly int[] TitleIds =
    [
        Resource.Id.widget_todo_title_0,
        Resource.Id.widget_todo_title_1,
        Resource.Id.widget_todo_title_2,
        Resource.Id.widget_todo_title_3,
    ];

    private static readonly int[] MetaIds =
    [
        Resource.Id.widget_todo_meta_0,
        Resource.Id.widget_todo_meta_1,
        Resource.Id.widget_todo_meta_2,
        Resource.Id.widget_todo_meta_3,
    ];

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
        if (action is not (ActionCompleteItem or ActionRefresh))
            return;

        var appCtx = context.ApplicationContext ?? context;
        var itemId = intent.GetStringExtra(ExtraItemId);
        var pending = GoAsync();

        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                if (action == ActionCompleteItem && !string.IsNullOrWhiteSpace(itemId))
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
                        .LoadTodoSnapshotAsync(DateTimeOffset.Now)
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
                .LoadTodoSnapshotAsync(DateTimeOffset.Now)
                .ConfigureAwait(false);

        foreach (var widgetId in widgetIds)
        {
            var views = BuildRemoteViews(context, widgetId, snapshot);
            manager.UpdateAppWidget(widgetId, views);
        }
    }

    private static RemoteViews BuildRemoteViews(Context context, int widgetId, TodoWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_todo);

        views.SetTextViewText(Resource.Id.widget_title, snapshot.Title);
        views.SetTextViewText(Resource.Id.widget_summary_badge, snapshot.SummaryBadge);
        views.SetTextViewText(Resource.Id.widget_footer, snapshot.FooterText);

        if (snapshot.OverdueCount > 0 && !string.IsNullOrWhiteSpace(snapshot.OverdueBadge))
        {
            views.SetViewVisibility(Resource.Id.widget_overdue_badge, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.widget_overdue_badge, snapshot.OverdueBadge);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_overdue_badge, ViewStates.Gone);
        }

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

        var secondaryColor = new Color(ContextCompat.GetColor(context, Resource.Color.widget_text_secondary));
        var dangerColor = new Color(ContextCompat.GetColor(context, Resource.Color.widget_danger_text));
        var defaultAccent = new Color(ContextCompat.GetColor(context, Resource.Color.widget_accent));

        if (snapshot.Rows.Count == 0)
        {
            views.SetViewVisibility(Resource.Id.widget_rows_container, ViewStates.Gone);
            views.SetViewVisibility(Resource.Id.widget_empty_container, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.widget_empty_title, snapshot.EmptyTitle);
            views.SetTextViewText(Resource.Id.widget_empty_subtitle, snapshot.EmptySubtitle);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_rows_container, ViewStates.Visible);
            views.SetViewVisibility(Resource.Id.widget_empty_container, ViewStates.Gone);

            for (var i = 0; i < RowIds.Length; i++)
            {
                if (i >= snapshot.Rows.Count)
                {
                    views.SetViewVisibility(RowIds[i], ViewStates.Gone);
                    continue;
                }

                var row = snapshot.Rows[i];
                views.SetViewVisibility(RowIds[i], ViewStates.Visible);
                views.SetTextViewText(TitleIds[i], row.DisplayTitle);
                views.SetTextViewText(MetaIds[i], row.MetaText);
                views.SetTextColor(MetaIds[i], row.IsOverdue ? dangerColor : secondaryColor);

                var barColor = AndroidWidgetUpdater.ParseHexColor(row.AccentHex, defaultAccent);
                views.SetInt(BarIds[i], "setColorFilter", barColor.ToArgb());

                var checkPi = BuildCompleteBroadcast(context, widgetId, i, row.Id);
                if (checkPi is not null)
                    views.SetOnClickPendingIntent(CheckIds[i], checkPi);
            }
        }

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

    private static PendingIntent? BuildCompleteBroadcast(Context context, int widgetId, int rowIndex, string itemId)
    {
        var intent = new Intent(context, typeof(TodoWidgetProvider));
        intent.SetAction(ActionCompleteItem);
        var encodedId = Uri.EscapeDataString(itemId);
        intent.SetData(global::Android.Net.Uri.Parse($"utodo://widget/todo/{widgetId}/{rowIndex}/{encodedId}"));
        intent.PutExtra(ExtraItemId, itemId);
        return PendingIntent.GetBroadcast(
            context,
            53000 + widgetId * 10 + rowIndex,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }
}
