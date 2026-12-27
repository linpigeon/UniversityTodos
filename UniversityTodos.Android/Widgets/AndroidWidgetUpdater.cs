using System;
using System.Threading.Tasks;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.OS;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// Android 原生桌面小组件统一调度与工具类：
/// 负责刷新所有已放置的课表/待办小组件、一键请求固定到桌面、深链启动 Intent 构造与零点自动翻日闹钟。
/// <para>
/// 全程仅依赖 Android 原生 API 与 <c>UniversityTodos.Core</c> 明文 JSON 存储，不触碰任何 Avalonia 类型。
/// </para>
/// </summary>
internal static class AndroidWidgetUpdater
{
    internal const string ExtraLaunchTarget = "utodo_launch_target";
    internal const string TargetTimetable = "timetable";
    internal const string TargetMyDay = "myday";
    internal const string TargetQuickAdd = "quick_add";

    internal const string ActionMidnightRollover =
        "com.CompanyName.UniversityTodos.action.WIDGET_MIDNIGHT_ROLLOVER";

    private const int MidnightAlarmRequestCode = 59001;

    /// <summary>异步刷新桌面上所有已放置的课表与待办小组件，并同步零点翻日闹钟。</summary>
    public static void RefreshAll(Context context)
    {
        var appCtx = context.ApplicationContext ?? context;
        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAllAsync(appCtx).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 后台小组件刷新异常绝不外抛。
            }
        });
    }

    /// <summary>同步/可等待版本：在 <see cref="BroadcastReceiver.GoAsync"/> 或 JobService 内直接调用。</summary>
    public static async Task RefreshAllAsync(Context context)
    {
        var appCtx = context.ApplicationContext ?? context;
        AndroidPlatformHooks.Register();

        var manager = AppWidgetManager.GetInstance(appCtx);
        if (manager is null) return;

        var schedIds = GetWidgetIds(appCtx, manager, typeof(ScheduleWidgetProvider));
        var todoIds = GetWidgetIds(appCtx, manager, typeof(TodoWidgetProvider));
        var nextClassIds = GetWidgetIds(appCtx, manager, typeof(NextClassWidgetProvider));
        var todoMiniIds = GetWidgetIds(appCtx, manager, typeof(TodoMiniWidgetProvider));

        var now = DateTimeOffset.Now;

        // 共享读取课表和待办快照：4 种小组件全部放置在桌面时，JSON 文件各自最多读盘一次。
        if (schedIds.Length > 0 || nextClassIds.Length > 0)
        {
            var schedule = await new Services.ScheduleStore().LoadAsync().ConfigureAwait(false);
            var settings = Services.AppSettings.Current;
            if (schedIds.Length > 0)
                await ScheduleWidgetProvider.RenderWidgetsAsync(appCtx, manager, schedIds, schedule, settings, now).ConfigureAwait(false);
            if (nextClassIds.Length > 0)
                await NextClassWidgetProvider.RenderWidgetsAsync(appCtx, manager, nextClassIds, schedule, settings, now).ConfigureAwait(false);
        }

        if (todoIds.Length > 0 || todoMiniIds.Length > 0)
        {
            var todoSnapshot = await Services.AndroidWidgetDataBuilder
                .LoadTodoSnapshotAsync(now, maxRows: Services.AndroidWidgetDataBuilder.MaxScrollableTodoRows)
                .ConfigureAwait(false);
            if (todoIds.Length > 0)
                await TodoWidgetProvider.RenderWidgetsAsync(appCtx, manager, todoIds, todoSnapshot).ConfigureAwait(false);
            if (todoMiniIds.Length > 0)
                await TodoMiniWidgetProvider.RenderWidgetsAsync(appCtx, manager, todoMiniIds, todoSnapshot).ConfigureAwait(false);
        }

        SyncMidnightAlarm(
            appCtx,
            hasAnyWidget: schedIds.Length > 0 || todoIds.Length > 0 || nextClassIds.Length > 0 || todoMiniIds.Length > 0);
    }

    /// <summary>
    /// 设置支持深浅色模式动态跟随的文字颜色：
    /// Android 12+ (API 31+) 通过 <c>RemoteViews.SetColor(id, "setTextColor", resId)</c> 绑定颜色资源 ID，
    /// 桌面切换深/浅色主题时自动重解色值；低版本回退为静态解析后的 ARGB。
    /// </summary>
    internal static void SetDynamicTextColor(
        global::Android.Widget.RemoteViews views, Context context, int viewId, int colorResId)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            views.SetColor(viewId, "setTextColor", colorResId);
        else
            views.SetTextColor(viewId, new Color(AndroidX.Core.Content.ContextCompat.GetColor(context, colorResId)));
    }

    /// <summary>
    /// 为 2×2 小组件按桌面实际槽位动态设置透明外框居中留白，使卡片呈现与鸿蒙/原生 2×2 系统卡片一致的 1:1 紧凑方卡比例；
    /// 当用户手动将 2×2 卡片拖拽拉大到非 2×2 尺寸（如 3×2 / 2×3 / 4×2）时自动收窄留白，充分利用额外空间。
    /// </summary>
    internal static void ApplyCompactSquarePadding(
        Context context,
        AppWidgetManager? manager,
        int widgetId,
        global::Android.Widget.RemoteViews views,
        Bundle? optionsOverride = null)
    {
        try
        {
            var options = optionsOverride ?? manager?.GetAppWidgetOptions(widgetId);
            if (options is null) return;

            var minW = options.GetInt(AppWidgetManager.OptionAppwidgetMinWidth, 0);
            var maxW = options.GetInt(AppWidgetManager.OptionAppwidgetMaxWidth, 0);
            var minH = options.GetInt(AppWidgetManager.OptionAppwidgetMinHeight, 0);
            var maxH = options.GetInt(AppWidgetManager.OptionAppwidgetMaxHeight, 0);

            var w = minW > 0 ? minW : maxW;
            var h = maxH > 0 ? maxH : minH;
            if (w <= 0 || h <= 0) return;

            int padXDp;
            int padYDp;
            if (w <= 210 && h <= 235)
            {
                // 2×2 槽位：收紧至接近系统 2×2 卡片的紧凑 1:1 方形（约 150-152dp）并垂直/水平居中。
                padXDp = w >= 144 ? Math.Clamp((w - 138) / 2, 5, 12) : 3;
                var targetHeightDp = Math.Clamp(w + 2, 134, 152);
                padYDp = h > targetHeightDp
                    ? Math.Clamp((h - targetHeightDp) / 2, 4, 26)
                    : 4;
            }
            else
            {
                // 用户手动拖拽放大到更大格数时，保留克制的统一外边距。
                padXDp = 4;
                padYDp = 4;
            }

            var density = context.Resources?.DisplayMetrics?.Density ?? 2.5f;
            var padXPx = Math.Max(0, (int)MathF.Round(padXDp * density));
            var padYPx = Math.Max(0, (int)MathF.Round(padYDp * density));
            views.SetViewPadding(Resource.Id.widget_outer_frame, padXPx, padYPx, padXPx, padYPx);
        }
        catch (Exception)
        {
            // 回退使用布局 XML 中的默认外框留白。
        }
    }

    /// <summary>请求系统桌面将指定小组件固定到主屏幕（Android 8.0+ 且桌面支持时弹出系统确认框）。</summary>
    public static string? RequestPin(Context context, string widgetKind)
    {
        var appCtx = context.ApplicationContext ?? context;
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return "当前安卓版本低于 8.0，请长按手机桌面空白处 → 添加小组件 → 找到「大学事项综合待办」。";

        try
        {
            var manager = AppWidgetManager.GetInstance(appCtx);
            if (manager is null || !manager.IsRequestPinAppWidgetSupported)
                return "当前手机桌面暂不支持应用内一键添加，请长按桌面空白处 → 添加小组件 → 找到「大学事项综合待办」。";

            var providerType = widgetKind.Trim().ToLowerInvariant() switch
            {
                "todo" => typeof(TodoWidgetProvider),
                "next_class" => typeof(NextClassWidgetProvider),
                "todo_mini" => typeof(TodoMiniWidgetProvider),
                _ => typeof(ScheduleWidgetProvider),
            };
            var provider = new ComponentName(appCtx, Java.Lang.Class.FromType(providerType));
            var accepted = manager.RequestPinAppWidget(provider, null, null);
            return accepted
                ? null
                : "桌面未受理一键添加请求，请长按手机桌面空白处 → 添加小组件 → 找到「大学事项综合待办」。";
        }
        catch (Exception ex)
        {
            return $"请求添加小组件失败：{ex.Message}（可改为长按手机桌面手动添加）";
        }
    }

    /// <summary>检查当前是否有任意小组件被放置在桌面上，并据此维护每日 00:01 的零点翻日闹钟。</summary>
    public static void SyncMidnightAlarm(Context context, bool? hasAnyWidget = null)
    {
        var appCtx = context.ApplicationContext ?? context;
        try
        {
            var active = hasAnyWidget ?? HasAnyPlacedWidget(appCtx);
            var alarmManager = appCtx.GetSystemService(Context.AlarmService) as AlarmManager;
            if (alarmManager is null) return;

            var intent = new Intent(appCtx, typeof(ScheduleWidgetProvider));
            intent.SetAction(ActionMidnightRollover);
            var pi = PendingIntent.GetBroadcast(
                appCtx,
                MidnightAlarmRequestCode,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            if (pi is null) return;

            alarmManager.Cancel(pi);
            if (!active) return;

            var now = DateTimeOffset.Now;
            var nextMidnight = new DateTimeOffset(
                now.Year, now.Month, now.Day, 0, 1, 0, now.Offset).AddDays(1);
            alarmManager.Set(AlarmType.Rtc, nextMidnight.ToUnixTimeMilliseconds(), pi);
        }
        catch (Exception)
        {
            // 闹钟调度受限时仍可依赖 updatePeriodMillis 与打开应用自动刷新。
        }
    }

    internal static bool HasAnyPlacedWidget(Context context)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null) return false;
        return GetWidgetIds(context, manager, typeof(ScheduleWidgetProvider)).Length > 0
               || GetWidgetIds(context, manager, typeof(TodoWidgetProvider)).Length > 0
               || GetWidgetIds(context, manager, typeof(NextClassWidgetProvider)).Length > 0
               || GetWidgetIds(context, manager, typeof(TodoMiniWidgetProvider)).Length > 0;
    }

    internal static int[] GetWidgetIds(Context context, AppWidgetManager manager, Type providerType)
    {
        var component = new ComponentName(context, Java.Lang.Class.FromType(providerType));
        return manager.GetAppWidgetIds(component) ?? [];
    }

    internal static PendingIntent? BuildLaunchPendingIntent(Context context, string target, int requestCode)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction($"com.CompanyName.UniversityTodos.widget.launch.{target}");
        intent.PutExtra(ExtraLaunchTarget, target);
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        return PendingIntent.GetActivity(
            context,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    internal static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            return Color.ParseColor(hex.Trim());
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
