using System;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Widget;
using AndroidX.Core.Content;
using UniversityTodos.Services;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// 「下节课 (2×2)」小尺寸安卓桌面小组件。
/// 优先显示正在上课或即将开始的课程，今日结课/无课时自动预告明日首节。
/// </summary>
[BroadcastReceiver(
    Name = "com.CompanyName.UniversityTodos.NextClassWidgetProvider",
    Label = "@string/widget_next_class_label",
    Exported = true)]
[IntentFilter([
    AppWidgetManager.ActionAppwidgetUpdate,
])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_next_class_info")]
public sealed class NextClassWidgetProvider : AppWidgetProvider
{
    internal const string ActionRefresh = "com.CompanyName.UniversityTodos.action.NEXT_CLASS_REFRESH";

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
                var ids = AndroidWidgetUpdater.GetWidgetIds(appCtx, manager, typeof(NextClassWidgetProvider));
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
        ScheduleFile? preloadedSchedule = null,
        AppSettings? preloadedSettings = null,
        DateTimeOffset? nowOverride = null,
        Bundle? optionsOverride = null)
    {
        if (widgetIds.Length == 0) return;

        var now = nowOverride ?? DateTimeOffset.Now;
        var snapshot = preloadedSchedule is not null
            ? AndroidWidgetDataBuilder.BuildNextClassSnapshot(preloadedSchedule, preloadedSettings ?? AppSettings.Current, now)
            : await AndroidWidgetDataBuilder.LoadNextClassSnapshotAsync(now).ConfigureAwait(false);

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
        NextClassWidgetSnapshot snapshot,
        Bundle? optionsOverride = null)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_next_class);
        AndroidWidgetUpdater.ApplyCompactSquarePadding(context, manager, widgetId, views, optionsOverride);

        views.SetTextViewText(Resource.Id.widget_nc_badge, snapshot.StatusBadge);
        views.SetTextViewText(Resource.Id.widget_nc_name, snapshot.CourseName);
        views.SetTextViewText(Resource.Id.widget_nc_time, snapshot.TimeRange);
        views.SetTextViewText(Resource.Id.widget_nc_loc, snapshot.Location);
        views.SetTextViewText(Resource.Id.widget_nc_footer, snapshot.FooterText);

        var (bgRes, fgRes) = snapshot.State switch
        {
            WidgetClassState.Ongoing => (Resource.Drawable.widget_badge_ongoing_bg, Resource.Color.widget_badge_ongoing_text),
            WidgetClassState.Finished => (Resource.Drawable.widget_badge_done_bg, Resource.Color.widget_badge_done_text),
            _ => snapshot.IsTomorrow
                ? (Resource.Drawable.widget_pill_bg, Resource.Color.widget_pill_text)
                : (Resource.Drawable.widget_badge_next_bg, Resource.Color.widget_badge_next_text),
        };
        views.SetInt(Resource.Id.widget_nc_badge, "setBackgroundResource", bgRes);
        AndroidWidgetUpdater.SetDynamicTextColor(views, context, Resource.Id.widget_nc_badge, fgRes);

        var defaultAccent = new Color(ContextCompat.GetColor(context, Resource.Color.widget_accent));
        var barColor = snapshot.HasClass
            ? AndroidWidgetUpdater.ParseHexColor(snapshot.AccentHex, defaultAccent)
            : new Color(ContextCompat.GetColor(context, Resource.Color.widget_text_muted));
        views.SetInt(Resource.Id.widget_nc_bar, "setColorFilter", barColor.ToArgb());

        var openTimetablePi = AndroidWidgetUpdater.BuildLaunchPendingIntent(
            context, AndroidWidgetUpdater.TargetTimetable, 60000 + widgetId);
        if (openTimetablePi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_root, openTimetablePi);

        var refreshIntent = new Intent(context, typeof(NextClassWidgetProvider));
        refreshIntent.SetAction(ActionRefresh);
        refreshIntent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
        var refreshPi = PendingIntent.GetBroadcast(
            context,
            61000 + widgetId,
            refreshIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        if (refreshPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_refresh, refreshPi);

        return views;
    }
}
