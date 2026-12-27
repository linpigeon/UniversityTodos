using System;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using UniversityTodos.Services;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// 「待办概览 (2×2)」小尺寸安卓桌面小组件。
/// 展示未完成总数、逾期计数、最紧急的 2 条待办以及右上角快速新建 `+` 入口。
/// </summary>
[BroadcastReceiver(
    Name = "com.CompanyName.UniversityTodos.TodoMiniWidgetProvider",
    Label = "@string/widget_todo_mini_label",
    Exported = true)]
[IntentFilter([
    AppWidgetManager.ActionAppwidgetUpdate,
])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_todo_mini_info")]
public sealed class TodoMiniWidgetProvider : AppWidgetProvider
{
    internal const string ActionRefresh = "com.CompanyName.UniversityTodos.action.TODO_MINI_REFRESH";

    private static readonly int[] RowIds =
    [
        Resource.Id.widget_mini_row_0,
        Resource.Id.widget_mini_row_1,
    ];

    private static readonly int[] BarIds =
    [
        Resource.Id.widget_mini_bar_0,
        Resource.Id.widget_mini_bar_1,
    ];

    private static readonly int[] TitleIds =
    [
        Resource.Id.widget_mini_title_0,
        Resource.Id.widget_mini_title_1,
    ];

    private static readonly int[] DueIds =
    [
        Resource.Id.widget_mini_due_0,
        Resource.Id.widget_mini_due_1,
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
            catch (Exception) { }
            finally
            {
                try { pending?.Finish(); } catch { }
            }
        });
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        base.OnReceive(context, intent);
        if (context is null || intent?.Action != ActionRefresh) return;

        var appCtx = context.ApplicationContext ?? context;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                var manager = AppWidgetManager.GetInstance(appCtx);
                if (manager is null) return;
                var ids = AndroidWidgetUpdater.GetWidgetIds(appCtx, manager, typeof(TodoMiniWidgetProvider));
                if (ids.Length > 0)
                    await RenderWidgetsAsync(appCtx, manager, ids).ConfigureAwait(false);
            }
            catch (Exception) { }
            finally
            {
                try { pending?.Finish(); } catch { }
            }
        });
    }

    public override void OnAppWidgetOptionsChanged(
        Context? context,
        AppWidgetManager? appWidgetManager,
        int appWidgetId,
        Bundle? newOptions)
    {
        base.OnAppWidgetOptionsChanged(context, appWidgetManager, appWidgetId, newOptions);
        if (context is null || appWidgetManager is null) return;

        var appCtx = context.ApplicationContext ?? context;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                await RenderWidgetsAsync(appCtx, appWidgetManager, [appWidgetId], optionsOverride: newOptions)
                    .ConfigureAwait(false);
            }
            catch (Exception) { }
            finally
            {
                try { pending?.Finish(); } catch { }
            }
        });
    }

    public override void OnDeleted(Context? context, int[]? appWidgetIds)
    {
        base.OnDeleted(context, appWidgetIds);
        if (context is not null) AndroidWidgetUpdater.SyncMidnightAlarm(context);
    }

    public override void OnDisabled(Context? context)
    {
        base.OnDisabled(context);
        if (context is not null) AndroidWidgetUpdater.SyncMidnightAlarm(context);
    }

    internal static async Task RenderWidgetsAsync(
        Context context,
        AppWidgetManager manager,
        int[] widgetIds,
        TodoWidgetSnapshot? preloadedSnapshot = null,
        Bundle? optionsOverride = null)
    {
        if (widgetIds.Length == 0) return;

        var snapshot = preloadedSnapshot
            ?? await AndroidWidgetDataBuilder
                .LoadTodoSnapshotAsync(DateTimeOffset.Now)
                .ConfigureAwait(false);

        foreach (var widgetId in widgetIds)
        {
            var views = BuildRemoteViews(context, manager, widgetId, snapshot, optionsOverride);
            manager.UpdateAppWidget(widgetId, views);
        }
    }

    private static RemoteViews BuildRemoteViews(
        Context context,
        AppWidgetManager manager,
        int widgetId,
        TodoWidgetSnapshot snapshot,
        Bundle? optionsOverride = null)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_todo_mini);
        AndroidWidgetUpdater.ApplyCompactSquarePadding(context, manager, widgetId, views, optionsOverride);

        views.SetTextViewText(Resource.Id.widget_mini_count, snapshot.TotalPendingCount.ToString());
        if (snapshot.OverdueCount > 0 && !string.IsNullOrWhiteSpace(snapshot.OverdueBadge))
        {
            views.SetViewVisibility(Resource.Id.widget_mini_overdue, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.widget_mini_overdue, snapshot.OverdueBadge);
        }
        else
        {
            views.SetViewVisibility(Resource.Id.widget_mini_overdue, ViewStates.Gone);
        }

        var openMyDayPi = AndroidWidgetUpdater.BuildLaunchPendingIntent(
            context, AndroidWidgetUpdater.TargetMyDay, 70000 + widgetId);
        if (openMyDayPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_root, openMyDayPi);

        var quickAddPi = AndroidWidgetUpdater.BuildLaunchPendingIntent(
            context, AndroidWidgetUpdater.TargetQuickAdd, 71000 + widgetId);
        if (quickAddPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_quick_add, quickAddPi);

        var defaultAccent = new Color(ContextCompat.GetColor(context, Resource.Color.widget_accent));

        if (snapshot.Rows.Count == 0)
        {
            views.SetViewVisibility(Resource.Id.widget_rows_container, ViewStates.Gone);
            views.SetViewVisibility(Resource.Id.widget_empty_container, ViewStates.Visible);
            views.SetTextViewText(Resource.Id.widget_empty_title, "全部搞定");
            views.SetTextViewText(Resource.Id.widget_empty_subtitle, "点击 + 快速新建");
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
                views.SetTextViewText(DueIds[i], row.DueText);
                AndroidWidgetUpdater.SetDynamicTextColor(
                    views, context, DueIds[i],
                    row.IsOverdue ? Resource.Color.widget_danger_text : Resource.Color.widget_text_secondary);

                var barColor = AndroidWidgetUpdater.ParseHexColor(row.AccentHex, defaultAccent);
                views.SetInt(BarIds[i], "setColorFilter", barColor.ToArgb());
            }
        }

        return views;
    }
}
