using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Widget;
using AndroidX.Core.Content;
using UniversityTodos.Services;

namespace UniversityTodos.Android.Widgets;

/// <summary>
/// 「待办清单 (4×2)」桌面小组件的可滚动列表数据源服务（<see cref="RemoteViewsService"/>）。
/// 支持在多条待办下原生上下滑动浏览，并支持每行独立点左侧圆圈勾选完成或点正文打开应用。
/// </summary>
[Service(
    Name = "com.CompanyName.UniversityTodos.TodoWidgetRemoteViewsService",
    Permission = "android.permission.BIND_REMOTEVIEWS",
    Exported = false)]
public sealed class TodoWidgetRemoteViewsService : RemoteViewsService
{
    public override IRemoteViewsFactory OnGetViewFactory(Intent? intent) =>
        new TodoWidgetViewsFactory(ApplicationContext ?? this);

    private sealed class TodoWidgetViewsFactory(Context context) : Java.Lang.Object, IRemoteViewsFactory
    {
        private IReadOnlyList<TodoWidgetRow> _rows = Array.Empty<TodoWidgetRow>();

        public int Count => _rows.Count;

        public bool HasStableIds => true;

        public RemoteViews? LoadingView => null;

        public int ViewTypeCount => 1;

        public void OnCreate()
        {
        }

        public void OnDataSetChanged()
        {
            var token = Binder.ClearCallingIdentity();
            try
            {
                AndroidPlatformHooks.Register();
                var snapshot = AndroidWidgetDataBuilder
                    .LoadTodoSnapshotAsync(DateTimeOffset.Now, maxRows: AndroidWidgetDataBuilder.MaxScrollableTodoRows)
                    .GetAwaiter()
                    .GetResult();
                _rows = snapshot.Rows;
            }
            catch (Exception)
            {
                _rows = Array.Empty<TodoWidgetRow>();
            }
            finally
            {
                Binder.RestoreCallingIdentity(token);
            }
        }

        public void OnDestroy()
        {
            _rows = Array.Empty<TodoWidgetRow>();
        }

        public long GetItemId(int position)
        {
            if (position < 0 || position >= _rows.Count) return position;
            return StringComparer.Ordinal.GetHashCode(_rows[position].Id);
        }

        public RemoteViews GetViewAt(int position)
        {
            var views = new RemoteViews(context.PackageName, Resource.Layout.widget_todo_item);
            if (position < 0 || position >= _rows.Count)
                return views;

            var row = _rows[position];
            var defaultAccent = new Color(ContextCompat.GetColor(context, Resource.Color.widget_accent));

            views.SetTextViewText(Resource.Id.widget_item_title, row.DisplayTitle);
            views.SetTextViewText(Resource.Id.widget_item_meta, row.MetaText);
            AndroidWidgetUpdater.SetDynamicTextColor(
                views, context, Resource.Id.widget_item_meta,
                row.IsOverdue ? Resource.Color.widget_danger_text : Resource.Color.widget_text_secondary);

            var barColor = AndroidWidgetUpdater.ParseHexColor(row.AccentHex, defaultAccent);
            views.SetInt(Resource.Id.widget_item_bar, "setColorFilter", barColor.ToArgb());

            var completeFillIn = new Intent();
            completeFillIn.PutExtra(TodoWidgetProvider.ExtraItemAction, TodoWidgetProvider.ItemActionComplete);
            completeFillIn.PutExtra(TodoWidgetProvider.ExtraItemId, row.Id);
            views.SetOnClickFillInIntent(Resource.Id.widget_item_check, completeFillIn);

            var openFillIn = new Intent();
            openFillIn.PutExtra(TodoWidgetProvider.ExtraItemAction, TodoWidgetProvider.ItemActionOpen);
            views.SetOnClickFillInIntent(Resource.Id.widget_item_body, openFillIn);

            return views;
        }
    }
}
