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
/// 「今日/明日课表 (4×2)」安卓原生桌面小组件。
/// 支持一键切换今日/明日、自动标出「上课中 / 下节 / 已结束」、零点自动翻回今日并刷新。
/// </summary>
[BroadcastReceiver(
    Name = "com.CompanyName.UniversityTodos.ScheduleWidgetProvider",
    Label = "@string/widget_schedule_label",
    Exported = true)]
[IntentFilter([
    AppWidgetManager.ActionAppwidgetUpdate,
    ActionToggleDay,
    ActionRefresh,
    AndroidWidgetUpdater.ActionMidnightRollover,
])]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_schedule_info")]
public sealed class ScheduleWidgetProvider : AppWidgetProvider
{
    internal const string ActionToggleDay = "com.CompanyName.UniversityTodos.action.SCHEDULE_TOGGLE_DAY";
    internal const string ActionRefresh = "com.CompanyName.UniversityTodos.action.SCHEDULE_REFRESH";

    private const string PrefsName = "utodo_widgets";

    private static readonly int[] RowIds =
    [
        Resource.Id.widget_sched_row_0,
        Resource.Id.widget_sched_row_1,
        Resource.Id.widget_sched_row_2,
        Resource.Id.widget_sched_row_3,
    ];

    private static readonly int[] BarIds =
    [
        Resource.Id.widget_sched_bar_0,
        Resource.Id.widget_sched_bar_1,
        Resource.Id.widget_sched_bar_2,
        Resource.Id.widget_sched_bar_3,
    ];

    private static readonly int[] StartIds =
    [
        Resource.Id.widget_sched_start_0,
        Resource.Id.widget_sched_start_1,
        Resource.Id.widget_sched_start_2,
        Resource.Id.widget_sched_start_3,
    ];

    private static readonly int[] EndIds =
    [
        Resource.Id.widget_sched_end_0,
        Resource.Id.widget_sched_end_1,
        Resource.Id.widget_sched_end_2,
        Resource.Id.widget_sched_end_3,
    ];

    private static readonly int[] NameIds =
    [
        Resource.Id.widget_sched_name_0,
        Resource.Id.widget_sched_name_1,
        Resource.Id.widget_sched_name_2,
        Resource.Id.widget_sched_name_3,
    ];

    private static readonly int[] LocIds =
    [
        Resource.Id.widget_sched_loc_0,
        Resource.Id.widget_sched_loc_1,
        Resource.Id.widget_sched_loc_2,
        Resource.Id.widget_sched_loc_3,
    ];

    private static readonly int[] BadgeIds =
    [
        Resource.Id.widget_sched_badge_0,
        Resource.Id.widget_sched_badge_1,
        Resource.Id.widget_sched_badge_2,
        Resource.Id.widget_sched_badge_3,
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
                // 吞掉意外异常，防止系统桌面反复重试报错。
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
        if (action is not (ActionToggleDay or ActionRefresh or AndroidWidgetUpdater.ActionMidnightRollover))
            return;

        var appCtx = context.ApplicationContext ?? context;
        var widgetId = intent.GetIntExtra(AppWidgetManager.ExtraAppwidgetId, AppWidgetManager.InvalidAppwidgetId);
        var pending = GoAsync();

        _ = Task.Run(async () =>
        {
            try
            {
                AndroidPlatformHooks.Register();
                var manager = AppWidgetManager.GetInstance(appCtx);
                if (manager is null) return;

                if (action == AndroidWidgetUpdater.ActionMidnightRollover)
                {
                    ResetAllDayOffsets(appCtx);
                    await AndroidWidgetUpdater.RefreshAllAsync(appCtx).ConfigureAwait(false);
                    return;
                }

                if (action == ActionToggleDay && widgetId != AppWidgetManager.InvalidAppwidgetId)
                {
                    var current = GetDayOffset(appCtx, widgetId);
                    SetDayOffset(appCtx, widgetId, current == 0 ? 1 : 0);
                    await RenderWidgetsAsync(appCtx, manager, [widgetId]).ConfigureAwait(false);
                    return;
                }

                var targetIds = widgetId != AppWidgetManager.InvalidAppwidgetId
                    ? [widgetId]
                    : AndroidWidgetUpdater.GetWidgetIds(appCtx, manager, typeof(ScheduleWidgetProvider));
                if (targetIds.Length > 0)
                    await RenderWidgetsAsync(appCtx, manager, targetIds).ConfigureAwait(false);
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
        if (context is null || appWidgetIds is null) return;
        try
        {
            var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            var editor = prefs?.Edit();
            if (editor is not null)
            {
                foreach (var id in appWidgetIds)
                    editor.Remove(DayOffsetKey(id));
                editor.Apply();
            }
            AndroidWidgetUpdater.SyncMidnightAlarm(context);
        }
        catch (Exception) { }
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
        ScheduleFile? preloadedSchedule = null,
        AppSettings? preloadedSettings = null,
        DateTimeOffset? nowOverride = null)
    {
        if (widgetIds.Length == 0) return;

        var now = nowOverride ?? DateTimeOffset.Now;
        var schedule = preloadedSchedule ?? await new ScheduleStore().LoadAsync().ConfigureAwait(false);
        var settings = preloadedSettings ?? AppSettings.Current;
        ScheduleWidgetSnapshot? todaySnap = null;
        ScheduleWidgetSnapshot? tomorrowSnap = null;

        foreach (var widgetId in widgetIds)
        {
            var dayOffset = GetDayOffset(context, widgetId);
            ScheduleWidgetSnapshot snapshot;
            if (dayOffset == 1)
            {
                tomorrowSnap ??= AndroidWidgetDataBuilder.BuildScheduleSnapshot(schedule, settings, now, dayOffset: 1);
                snapshot = tomorrowSnap;
            }
            else
            {
                todaySnap ??= AndroidWidgetDataBuilder.BuildScheduleSnapshot(schedule, settings, now, dayOffset: 0);
                snapshot = todaySnap;
            }

            var views = BuildRemoteViews(context, widgetId, snapshot);
            manager.UpdateAppWidget(widgetId, views);
        }
    }

    private static RemoteViews BuildRemoteViews(Context context, int widgetId, ScheduleWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_schedule);

        views.SetTextViewText(Resource.Id.widget_title, snapshot.Title);
        views.SetTextViewText(Resource.Id.widget_subtitle, snapshot.HeaderSubtitle);
        views.SetTextViewText(Resource.Id.widget_toggle_day, snapshot.ToggleButtonText);
        views.SetTextViewText(Resource.Id.widget_footer, snapshot.FooterText);

        var openTimetablePi = AndroidWidgetUpdater.BuildLaunchPendingIntent(
            context, AndroidWidgetUpdater.TargetTimetable, 40000 + widgetId);
        if (openTimetablePi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_root, openTimetablePi);

        var togglePi = BuildSelfBroadcast(context, ActionToggleDay, widgetId, 41000 + widgetId);
        if (togglePi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_toggle_day, togglePi);

        var refreshPi = BuildSelfBroadcast(context, ActionRefresh, widgetId, 42000 + widgetId);
        if (refreshPi is not null)
            views.SetOnClickPendingIntent(Resource.Id.widget_refresh, refreshPi);

        var mutedColor = new Color(ContextCompat.GetColor(context, Resource.Color.widget_text_muted));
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
                views.SetTextViewText(StartIds[i], row.StartTime);
                views.SetTextViewText(EndIds[i], row.EndTime);
                views.SetTextViewText(NameIds[i], row.Name);

                var finished = row.State == WidgetClassState.Finished;
                AndroidWidgetUpdater.SetDynamicTextColor(
                    views, context, StartIds[i],
                    finished ? Resource.Color.widget_text_muted : Resource.Color.widget_text_primary);
                AndroidWidgetUpdater.SetDynamicTextColor(
                    views, context, NameIds[i],
                    finished ? Resource.Color.widget_text_muted : Resource.Color.widget_text_primary);
                AndroidWidgetUpdater.SetDynamicTextColor(
                    views, context, EndIds[i],
                    finished ? Resource.Color.widget_text_muted : Resource.Color.widget_text_secondary);

                if (string.IsNullOrWhiteSpace(row.Location))
                {
                    views.SetViewVisibility(LocIds[i], ViewStates.Gone);
                }
                else
                {
                    views.SetViewVisibility(LocIds[i], ViewStates.Visible);
                    views.SetTextViewText(LocIds[i], row.Location);
                    AndroidWidgetUpdater.SetDynamicTextColor(
                        views, context, LocIds[i],
                        finished ? Resource.Color.widget_text_muted : Resource.Color.widget_text_secondary);
                }

                var barColor = finished
                    ? mutedColor
                    : AndroidWidgetUpdater.ParseHexColor(row.AccentHex, defaultAccent);
                views.SetInt(BarIds[i], "setColorFilter", barColor.ToArgb());

                if (string.IsNullOrWhiteSpace(row.StateBadge))
                {
                    views.SetViewVisibility(BadgeIds[i], ViewStates.Gone);
                }
                else
                {
                    views.SetViewVisibility(BadgeIds[i], ViewStates.Visible);
                    views.SetTextViewText(BadgeIds[i], row.StateBadge);
                    var (bgRes, fgRes) = row.State switch
                    {
                        WidgetClassState.Ongoing => (Resource.Drawable.widget_badge_ongoing_bg, Resource.Color.widget_badge_ongoing_text),
                        WidgetClassState.Finished => (Resource.Drawable.widget_badge_done_bg, Resource.Color.widget_badge_done_text),
                        _ => (Resource.Drawable.widget_badge_next_bg, Resource.Color.widget_badge_next_text),
                    };
                    views.SetInt(BadgeIds[i], "setBackgroundResource", bgRes);
                    AndroidWidgetUpdater.SetDynamicTextColor(views, context, BadgeIds[i], fgRes);
                }
            }
        }

        return views;
    }

    private static PendingIntent? BuildSelfBroadcast(Context context, string action, int widgetId, int requestCode)
    {
        var intent = new Intent(context, typeof(ScheduleWidgetProvider));
        intent.SetAction(action);
        intent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
        return PendingIntent.GetBroadcast(
            context,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    private static string DayOffsetKey(int widgetId) => $"sched_day_{widgetId}";

    private static int GetDayOffset(Context context, int widgetId)
    {
        try
        {
            var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            return prefs?.GetInt(DayOffsetKey(widgetId), 0) == 1 ? 1 : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void SetDayOffset(Context context, int widgetId, int offset)
    {
        try
        {
            var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            prefs?.Edit()?.PutInt(DayOffsetKey(widgetId), offset == 1 ? 1 : 0)?.Apply();
        }
        catch (Exception) { }
    }

    private static void ResetAllDayOffsets(Context context)
    {
        try
        {
            var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
            if (prefs?.All is null) return;
            var editor = prefs.Edit();
            if (editor is null) return;
            foreach (var key in prefs.All.Keys)
            {
                if (key.StartsWith("sched_day_", StringComparison.Ordinal))
                    editor.PutInt(key, 0);
            }
            editor.Apply();
        }
        catch (Exception) { }
    }
}
